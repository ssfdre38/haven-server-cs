using System.Diagnostics;
using System.Net.Http.Headers;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace AshServer.AI;

public sealed record VoiceTranscribeResult(bool Ok, string Text, string Engine, string? Error = null);
public sealed record VoiceSpeakResult(bool Ok, byte[]? AudioBytes, string MimeType, string Engine, string? Error = null);

/// <summary>
/// 100% Local-First Speech-to-Text (STT) &amp; Text-to-Speech (TTS) engine for haven-server-cs.
/// - STT priority: configured OpenAI-compatible Voice:SttUrl -> local whisper-cli / whisper binary (auto-transcoding via ffmpeg)
/// - TTS priority: configured Voice:TtsUrl -> live local Vocal Forge Studio (Kokoro-82M ONNX / custom companion voice blends on :18940)
///   -> local piper binary -> OS built-in native synthesizer (Windows SAPI, macOS say, Linux espeak-ng),
///   with optional ffmpeg WAV->OGG/Opus conversion for WhatsApp PTT voice notes.
/// </summary>
public sealed class VoiceService
{
    private static readonly Regex MarkdownStripRegex = new(@"[`*_~#>]+", RegexOptions.Compiled);
    private static readonly Regex UrlStripRegex = new(@"https?://\S+", RegexOptions.Compiled);

    private readonly IConfiguration _config;
    private readonly ILogger<VoiceService> _log;
    private readonly HttpClient _http;
    private readonly SemaphoreSlim _vfProbeLock = new(1, 1);
    private DateTime _vfProbeCheckedUtc = DateTime.MinValue;
    private bool _vfOnline;
    private readonly SemaphoreSlim _hvProbeLock = new(1, 1);
    private DateTime _hvProbeCheckedUtc = DateTime.MinValue;
    private bool _hvOnline;

    public string? FfmpegPath { get; }
    public string? WhisperCliPath { get; }
    public string? WhisperModelPath { get; }
    public string? PiperPath { get; }
    public string? PiperModelPath { get; }
    public string SttUrl => _config["Voice:SttUrl"]?.Trim() ?? "";
    public string TtsUrl => _config["Voice:TtsUrl"]?.Trim() ?? "";
    public string DefaultTtsVoice => _config["Voice:TtsVoice"]?.Trim() is { Length: > 0 } v ? v : "ash";

    public string HavenVoiceUrl
    {
        get
        {
            var raw = (_config["Voice:HavenVoiceUrl"] ?? _config["HavenStack:VoiceUrl"])?.Trim();
            if (string.Equals(raw, "off", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(raw, "disabled", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(raw, "none", StringComparison.OrdinalIgnoreCase))
                return "";
            return string.IsNullOrWhiteSpace(raw) ? "http://127.0.0.1:11440" : raw.TrimEnd('/');
        }
    }

    public string VocalForgeUrl
    {
        get
        {
            var raw = _config["Voice:VocalForgeUrl"]?.Trim();
            if (string.Equals(raw, "off", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(raw, "disabled", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(raw, "none", StringComparison.OrdinalIgnoreCase))
                return "";
            return string.IsNullOrWhiteSpace(raw) ? "http://127.0.0.1:18940" : raw.TrimEnd('/');
        }
    }

    public bool HasLocalStt => !string.IsNullOrWhiteSpace(SttUrl) || (!string.IsNullOrWhiteSpace(WhisperCliPath) && !string.IsNullOrWhiteSpace(WhisperModelPath));
    public bool HasLocalTts => !string.IsNullOrWhiteSpace(TtsUrl) || _hvOnline || _vfOnline || (!string.IsNullOrWhiteSpace(PiperPath) && !string.IsNullOrWhiteSpace(PiperModelPath)) || HasNativeOsTts;

    private bool HasNativeOsTts =>
        RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ||
        RuntimeInformation.IsOSPlatform(OSPlatform.OSX) ||
        !string.IsNullOrWhiteSpace(FindExecutable(["espeak-ng", "espeak"]));

    public string ActiveSttEngine =>
        !string.IsNullOrWhiteSpace(SttUrl) ? "http_stt"
        : (!string.IsNullOrWhiteSpace(WhisperCliPath) && !string.IsNullOrWhiteSpace(WhisperModelPath)) ? "whisper_cli"
        : "browser_web_speech";

    public string ActiveTtsEngine =>
        !string.IsNullOrWhiteSpace(TtsUrl) ? "http_tts"
        : _hvOnline ? "haven_voice"
        : _vfOnline ? "vocal_forge"
        : (!string.IsNullOrWhiteSpace(PiperPath) && !string.IsNullOrWhiteSpace(PiperModelPath)) ? "piper"
        : RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ? "windows_sapi"
        : RuntimeInformation.IsOSPlatform(OSPlatform.OSX) ? "macos_say"
        : !string.IsNullOrWhiteSpace(FindExecutable(["espeak-ng", "espeak"])) ? "espeak"
        : "none";

    public VoiceService(IConfiguration config, ILogger<VoiceService> log, IHttpClientFactory httpFactory)
    {
        _config = config;
        _log = log;
        _http = httpFactory.CreateClient("voice");
        _http.Timeout = TimeSpan.FromSeconds(180);

        var isWin = RuntimeInformation.IsOSPlatform(OSPlatform.Windows);
        FfmpegPath = FindExecutable(isWin ? ["ffmpeg.exe"] : ["ffmpeg"]);
        WhisperCliPath = FindConfiguredOrPath(config["Voice:WhisperCliPath"], isWin ? ["whisper-cli.exe", "whisper.exe", "main.exe"] : ["whisper-cli", "whisper"]);
        WhisperModelPath = FindWhisperModel(config["Voice:WhisperModelPath"]);
        PiperPath = FindConfiguredOrPath(config["Voice:PiperPath"], isWin ? ["piper.exe"] : ["piper"]);
        PiperModelPath = FindConfiguredFile(config["Voice:PiperModelPath"]);
    }

    private static string? FindConfiguredOrPath(string? configured, string[] names)
    {
        var f = FindConfiguredFile(configured);
        return f ?? FindExecutable(names);
    }

    private static string? FindConfiguredFile(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        var exp = Environment.ExpandEnvironmentVariables(path.Trim());
        return File.Exists(exp) ? Path.GetFullPath(exp) : null;
    }

    private static string? FindWhisperModel(string? configured)
    {
        var direct = FindConfiguredFile(configured);
        if (direct != null) return direct;

        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var dirs = new[]
        {
            Path.Combine(home, "HavenSuite", "models", "whisper"),
            Path.Combine(home, ".cache", "whisper"),
            Path.Combine(AppContext.BaseDirectory, "models", "whisper")
        };
        foreach (var d in dirs)
        {
            if (!Directory.Exists(d)) continue;
            var bin = Directory.GetFiles(d, "ggml-*.bin").FirstOrDefault() ?? Directory.GetFiles(d, "*.bin").FirstOrDefault();
            if (bin != null) return bin;
        }
        return null;
    }

    private static string? FindExecutable(string[] names)
    {
        var pathEnv = Environment.GetEnvironmentVariable("PATH") ?? "";
        foreach (var dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            foreach (var name in names)
            {
                try
                {
                    var full = Path.Combine(dir, name);
                    if (File.Exists(full)) return Path.GetFullPath(full);
                }
                catch { }
            }
        }
        return null;
    }

    public async Task<bool> IsHavenVoiceOnlineAsync(CancellationToken ct = default, bool forceRefresh = false)
    {
        var baseUrl = HavenVoiceUrl;
        if (string.IsNullOrWhiteSpace(baseUrl))
        {
            _hvOnline = false;
            return false;
        }

        if (!forceRefresh && (DateTime.UtcNow - _hvProbeCheckedUtc) < TimeSpan.FromSeconds(10))
            return _hvOnline;

        await _hvProbeLock.WaitAsync(ct);
        try
        {
            if (!forceRefresh && (DateTime.UtcNow - _hvProbeCheckedUtc) < TimeSpan.FromSeconds(10))
                return _hvOnline;

            bool reachable = false;
            try
            {
                using var probeCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                probeCts.CancelAfter(TimeSpan.FromMilliseconds(1800));
                using var req = new HttpRequestMessage(HttpMethod.Get, $"{baseUrl}/health");
                AttachHavenVoiceAuth(req);
                using var resp = await _http.SendAsync(req, probeCts.Token);
                if (resp.IsSuccessStatusCode)
                {
                    var body = await resp.Content.ReadAsStringAsync(probeCts.Token);
                    reachable = body.Contains("haven-voice", StringComparison.OrdinalIgnoreCase);
                }
            }
            catch
            {
                reachable = false;
            }

            _hvOnline = reachable;
            _hvProbeCheckedUtc = DateTime.UtcNow;
            return reachable;
        }
        finally
        {
            _hvProbeLock.Release();
        }
    }

    private void AttachHavenVoiceAuth(HttpRequestMessage req)
    {
        var apiKey = _config["Voice:HavenVoiceApiKey"]?.Trim();
        if (!string.IsNullOrWhiteSpace(apiKey))
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
    }

    public async Task<bool> IsVocalForgeOnlineAsync(CancellationToken ct = default, bool forceRefresh = false)
    {
        var baseUrl = VocalForgeUrl;
        if (string.IsNullOrWhiteSpace(baseUrl))
        {
            _vfOnline = false;
            return false;
        }

        if (!forceRefresh && (DateTime.UtcNow - _vfProbeCheckedUtc) < TimeSpan.FromSeconds(15))
            return _vfOnline;

        await _vfProbeLock.WaitAsync(ct);
        try
        {
            if (!forceRefresh && (DateTime.UtcNow - _vfProbeCheckedUtc) < TimeSpan.FromSeconds(15))
                return _vfOnline;

            bool reachable = false;
            try
            {
                using var probeCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                probeCts.CancelAfter(TimeSpan.FromMilliseconds(1800));
                using var req = new HttpRequestMessage(HttpMethod.Get, $"{baseUrl}/api/health");
                AttachVocalForgeAuth(req);
                using var resp = await _http.SendAsync(req, probeCts.Token);
                if (resp.IsSuccessStatusCode)
                {
                    var body = await resp.Content.ReadAsStringAsync(probeCts.Token);
                    reachable = body.Contains("vocal-forge", StringComparison.OrdinalIgnoreCase);
                }
            }
            catch
            {
                reachable = false;
            }

            _vfOnline = reachable;
            _vfProbeCheckedUtc = DateTime.UtcNow;
            return reachable;
        }
        finally
        {
            _vfProbeLock.Release();
        }
    }

    private void AttachVocalForgeAuth(HttpRequestMessage req)
    {
        var apiKey = _config["Voice:VocalForgeApiKey"]?.Trim();
        if (!string.IsNullOrWhiteSpace(apiKey))
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
    }

    public object GetStatusSnapshot() => new
    {
        stt_available = HasLocalStt,
        stt_engine = ActiveSttEngine,
        tts_available = HasLocalTts,
        tts_engine = ActiveTtsEngine,
        default_voice = DefaultTtsVoice,
        haven_voice_url = HavenVoiceUrl,
        haven_voice_online = _hvOnline,
        vocal_forge_url = VocalForgeUrl,
        vocal_forge_online = _vfOnline,
        ffmpeg_available = !string.IsNullOrWhiteSpace(FfmpegPath),
        whisper_cli = WhisperCliPath ?? "",
        whisper_model = WhisperModelPath ?? "",
        piper = PiperPath ?? ""
    };

    public async Task<object> GetStatusSnapshotAsync(CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(TtsUrl))
        {
            await IsHavenVoiceOnlineAsync(ct);
            if (!_hvOnline) await IsVocalForgeOnlineAsync(ct);
        }
        return GetStatusSnapshot();
    }

    public async Task<object> GetAvailableVoicesAsync(CancellationToken ct = default)
    {
        // Priority 1: Bare-metal standalone haven-voice-server (:11440)
        bool hvOnline = string.IsNullOrWhiteSpace(TtsUrl) && await IsHavenVoiceOnlineAsync(ct);
        if (hvOnline)
        {
            try
            {
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                cts.CancelAfter(TimeSpan.FromSeconds(3));
                using var req = new HttpRequestMessage(HttpMethod.Get, $"{HavenVoiceUrl}/v1/audio/voices");
                AttachHavenVoiceAuth(req);
                using var resp = await _http.SendAsync(req, cts.Token);
                if (resp.IsSuccessStatusCode)
                {
                    var raw = await resp.Content.ReadAsStringAsync(cts.Token);
                    using var doc = JsonDocument.Parse(raw);
                    var voices = new List<string>();
                    if (doc.RootElement.TryGetProperty("voices", out var vArr) && vArr.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var el in vArr.EnumerateArray())
                        {
                            var s = el.GetString();
                            if (!string.IsNullOrWhiteSpace(s)) voices.Add(s);
                        }
                    }
                    var presets = new List<object>();
                    if (doc.RootElement.TryGetProperty("presets", out var pArr) && pArr.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var el in pArr.EnumerateArray())
                        {
                            var name = el.TryGetProperty("name", out var nEl) ? nEl.GetString() : null;
                            if (string.IsNullOrWhiteSpace(name)) continue;
                            var recipe = el.TryGetProperty("recipe", out var rEl) ? rEl.GetString() : "";
                            var notes = el.TryGetProperty("notes", out var ntEl) ? ntEl.GetString() : "";
                            presets.Add(new { name, recipe = recipe ?? "", notes = notes ?? "" });
                        }
                    }
                    return new
                    {
                        ok = true,
                        tts_engine = "haven_voice",
                        haven_voice_online = true,
                        haven_voice_url = HavenVoiceUrl,
                        vocal_forge_online = _vfOnline,
                        vocal_forge_url = VocalForgeUrl,
                        neural_installed = true,
                        default_voice = DefaultTtsVoice,
                        voices = voices.Count > 0 ? voices : new List<string> { DefaultTtsVoice },
                        presets
                    };
                }
            }
            catch (Exception ex)
            {
                _log.LogDebug(ex, "[voice] Failed to list voices from haven-voice at {Url}", HavenVoiceUrl);
            }
        }

        bool vfOnline = string.IsNullOrWhiteSpace(TtsUrl) && await IsVocalForgeOnlineAsync(ct);
        if (vfOnline)
        {
            try
            {
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                cts.CancelAfter(TimeSpan.FromSeconds(3));
                using var req = new HttpRequestMessage(HttpMethod.Get, $"{VocalForgeUrl}/v1/audio/voices");
                AttachVocalForgeAuth(req);
                using var resp = await _http.SendAsync(req, cts.Token);
                if (resp.IsSuccessStatusCode)
                {
                    var raw = await resp.Content.ReadAsStringAsync(cts.Token);
                    using var doc = JsonDocument.Parse(raw);
                    var voices = new List<string>();
                    if (doc.RootElement.TryGetProperty("voices", out var vArr) && vArr.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var el in vArr.EnumerateArray())
                        {
                            var s = el.GetString();
                            if (!string.IsNullOrWhiteSpace(s)) voices.Add(s);
                        }
                    }

                    var presets = new List<object>();
                    if (doc.RootElement.TryGetProperty("presets", out var pArr) && pArr.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var el in pArr.EnumerateArray())
                        {
                            var name = el.TryGetProperty("Name", out var nEl) ? nEl.GetString()
                                : (el.TryGetProperty("name", out var n2El) ? n2El.GetString() : null);
                            if (string.IsNullOrWhiteSpace(name)) continue;
                            var recipe = el.TryGetProperty("Recipe", out var rEl) ? rEl.GetString()
                                : (el.TryGetProperty("recipe", out var r2El) ? r2El.GetString() : "");
                            var notes = el.TryGetProperty("Notes", out var ntEl) ? ntEl.GetString()
                                : (el.TryGetProperty("notes", out var nt2El) ? nt2El.GetString() : "");
                            presets.Add(new { name, recipe = recipe ?? "", notes = notes ?? "" });
                        }
                    }

                    bool neuralInstalled = doc.RootElement.TryGetProperty("neural_installed", out var ni) && ni.ValueKind == JsonValueKind.True;
                    return new
                    {
                        ok = true,
                        tts_engine = "vocal_forge",
                        vocal_forge_online = true,
                        vocal_forge_url = VocalForgeUrl,
                        neural_installed = neuralInstalled,
                        default_voice = DefaultTtsVoice,
                        voices = voices.Count > 0 ? voices : new List<string> { DefaultTtsVoice },
                        presets
                    };
                }
            }
            catch (Exception ex)
            {
                _log.LogDebug(ex, "[voice] Failed to list voices from Vocal Forge at {Url}", VocalForgeUrl);
            }
        }

        return new
        {
            ok = true,
            tts_engine = ActiveTtsEngine,
            vocal_forge_online = false,
            vocal_forge_url = VocalForgeUrl,
            neural_installed = false,
            default_voice = DefaultTtsVoice,
            voices = new[] { DefaultTtsVoice },
            presets = Array.Empty<object>()
        };
    }

    public async Task<VoiceTranscribeResult> TranscribeAsync(byte[] audioBytes, string mimeType, CancellationToken ct = default)
    {
        if (audioBytes == null || audioBytes.Length == 0)
            return new VoiceTranscribeResult(false, "", ActiveSttEngine, "Empty audio payload.");

        // 1. Local OpenAI-compatible STT HTTP endpoint (e.g. whisper.cpp server / faster-whisper)
        if (!string.IsNullOrWhiteSpace(SttUrl))
        {
            try
            {
                var ext = GuessAudioExtension(mimeType);
                using var form = new MultipartFormDataContent();
                var content = new ByteArrayContent(audioBytes);
                content.Headers.ContentType = new MediaTypeHeaderValue(string.IsNullOrWhiteSpace(mimeType) ? "audio/ogg" : mimeType.Split(';')[0].Trim());
                form.Add(content, "file", $"voice{ext}");
                form.Add(new StringContent(_config["Voice:SttModel"] ?? "whisper-1"), "model");

                using var resp = await _http.PostAsync(SttUrl, form, ct);
                var raw = await resp.Content.ReadAsStringAsync(ct);
                if (!resp.IsSuccessStatusCode)
                    return new VoiceTranscribeResult(false, "", "http_stt", $"STT HTTP {(int)resp.StatusCode}: {raw}");

                using var doc = JsonDocument.Parse(raw);
                var text = doc.RootElement.TryGetProperty("text", out var tEl) ? tEl.GetString()?.Trim() ?? "" : raw.Trim();
                return new VoiceTranscribeResult(!string.IsNullOrWhiteSpace(text), text, "http_stt");
            }
            catch (Exception ex)
            {
                return new VoiceTranscribeResult(false, "", "http_stt", ex.Message);
            }
        }

        // 2. Local whisper-cli binary + ggml model
        if (!string.IsNullOrWhiteSpace(WhisperCliPath) && !string.IsNullOrWhiteSpace(WhisperModelPath))
        {
            var workDir = Path.Combine(Path.GetTempPath(), $"haven_stt_{Guid.NewGuid():N}");
            Directory.CreateDirectory(workDir);
            try
            {
                var inPath = Path.Combine(workDir, "input" + GuessAudioExtension(mimeType));
                var wavPath = Path.Combine(workDir, "input_16k.wav");
                await File.WriteAllBytesAsync(inPath, audioBytes, ct);

                string targetAudio = inPath;
                if (!inPath.EndsWith(".wav", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(FfmpegPath))
                {
                    if (await RunProcessAsync(FfmpegPath, $"-y -i \"{inPath}\" -ar 16000 -ac 1 -c:a pcm_s16le \"{wavPath}\"", ct))
                        targetAudio = wavPath;
                }

                var psi = new ProcessStartInfo
                {
                    FileName = WhisperCliPath,
                    Arguments = $"-m \"{WhisperModelPath}\" -f \"{targetAudio}\" --no-timestamps -nt",
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    StandardOutputEncoding = Encoding.UTF8
                };
                using var proc = Process.Start(psi);
                if (proc == null) return new VoiceTranscribeResult(false, "", "whisper_cli", "Failed to start whisper-cli.");
                using var sttTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                sttTimeout.CancelAfter(TimeSpan.FromSeconds(60));
                string stdout;
                try
                {
                    var stdoutTask = proc.StandardOutput.ReadToEndAsync(sttTimeout.Token);
                    var stderrTask = proc.StandardError.ReadToEndAsync(sttTimeout.Token);
                    await Task.WhenAll(stdoutTask, stderrTask);
                    await proc.WaitForExitAsync(sttTimeout.Token);
                    stdout = stdoutTask.Result;
                }
                catch
                {
                    try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
                    throw;
                }

                var cleaned = string.Join(" ", stdout.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).Select(l => l.Trim()));
                return new VoiceTranscribeResult(!string.IsNullOrWhiteSpace(cleaned), cleaned, "whisper_cli",
                    string.IsNullOrWhiteSpace(cleaned) ? "No speech recognized." : null);
            }
            catch (Exception ex)
            {
                return new VoiceTranscribeResult(false, "", "whisper_cli", ex.Message);
            }
            finally
            {
                try { Directory.Delete(workDir, true); } catch { }
            }
        }

        return new VoiceTranscribeResult(
            false,
            "",
            "none",
            "No local STT server configured. Set Voice:SttUrl (e.g. whisper.cpp server) or install whisper-cli + ggml model in ~/HavenSuite/models/whisper.");
    }

    public async Task<VoiceSpeakResult> SynthesizeAsync(
        string text,
        bool preferOpusOgg = false,
        CancellationToken ct = default,
        string? voice = null,
        float? speed = null)
    {
        var clean = CleanTextForSpeech(text);
        if (string.IsNullOrWhiteSpace(clean))
            return new VoiceSpeakResult(false, null, "audio/wav", ActiveTtsEngine, "Empty text.");

        var effectiveVoice = !string.IsNullOrWhiteSpace(voice) ? voice.Trim() : DefaultTtsVoice;
        var effectiveSpeed = speed.HasValue && float.IsFinite(speed.Value) ? Math.Clamp(speed.Value, 0.5f, 2.0f) : 1.0f;

        // 1. Explicit OpenAI-compatible local TTS HTTP endpoint (e.g. Voice:TtsUrl override)
        if (!string.IsNullOrWhiteSpace(TtsUrl))
        {
            try
            {
                var fmt = preferOpusOgg ? "opus" : "wav";
                var payload = JsonSerializer.Serialize(new
                {
                    model = _config["Voice:TtsModel"] ?? "tts-1",
                    voice = effectiveVoice,
                    input = clean,
                    speed = effectiveSpeed,
                    response_format = fmt
                });
                using var resp = await _http.PostAsync(TtsUrl, new StringContent(payload, Encoding.UTF8, "application/json"), ct);
                if (!resp.IsSuccessStatusCode)
                    return new VoiceSpeakResult(false, null, "audio/wav", "http_tts", $"TTS HTTP {(int)resp.StatusCode}");
                var bytes = await resp.Content.ReadAsByteArrayAsync(ct);
                var mime = preferOpusOgg ? "audio/ogg; codecs=opus" : "audio/wav";
                return new VoiceSpeakResult(bytes.Length > 0, bytes, mime, "http_tts");
            }
            catch (Exception ex)
            {
                return new VoiceSpeakResult(false, null, "audio/wav", "http_tts", ex.Message);
            }
        }

        // 2. Bare-metal standalone haven-voice-server (:11440, ISO C++20 Phonon + Kokoro-82M + Piper VITS)
        if (!string.IsNullOrWhiteSpace(HavenVoiceUrl) && await IsHavenVoiceOnlineAsync(ct))
        {
            try
            {
                var payload = JsonSerializer.Serialize(new
                {
                    model = "auto",
                    voice = effectiveVoice,
                    input = clean,
                    speed = effectiveSpeed,
                    response_format = "wav"
                });
                using var req = new HttpRequestMessage(HttpMethod.Post, $"{HavenVoiceUrl}/v1/audio/speech")
                {
                    Content = new StringContent(payload, Encoding.UTF8, "application/json")
                };
                AttachHavenVoiceAuth(req);
                using var resp = await _http.SendAsync(req, ct);
                if (resp.IsSuccessStatusCode)
                {
                    var wavBytes = await resp.Content.ReadAsByteArrayAsync(ct);
                    if (wavBytes.Length > 44)
                    {
                        if (preferOpusOgg && !string.IsNullOrWhiteSpace(FfmpegPath))
                        {
                            var oggBytes = await TryTranscodeWavToOpusAsync(wavBytes, ct);
                            if (oggBytes is { Length: > 0 })
                                return new VoiceSpeakResult(true, oggBytes, "audio/ogg; codecs=opus", "haven_voice");
                        }
                        return new VoiceSpeakResult(true, wavBytes, "audio/wav", "haven_voice");
                    }
                }
                else
                {
                    _log.LogWarning("[voice] haven-voice returned HTTP {Status} for voice '{Voice}'; falling back.", (int)resp.StatusCode, effectiveVoice);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return new VoiceSpeakResult(false, null, "audio/wav", "haven_voice", "Canceled");
            }
            catch (Exception ex)
            {
                _hvOnline = false;
                _hvProbeCheckedUtc = DateTime.UtcNow;
                _log.LogWarning(ex, "[voice] haven-voice unreachable during synthesis; falling back.");
            }
        }

        // 3. Auto-detected local Vocal Forge Studio (Kokoro-82M ONNX + saved companion voice blends)
        if (!string.IsNullOrWhiteSpace(VocalForgeUrl) && await IsVocalForgeOnlineAsync(ct))
        {
            try
            {
                var payload = JsonSerializer.Serialize(new
                {
                    model = "vocal-forge-default",
                    voice = effectiveVoice,
                    input = clean,
                    speed = effectiveSpeed,
                    response_format = "wav"
                });
                using var req = new HttpRequestMessage(HttpMethod.Post, $"{VocalForgeUrl}/v1/audio/speech")
                {
                    Content = new StringContent(payload, Encoding.UTF8, "application/json")
                };
                AttachVocalForgeAuth(req);
                using var resp = await _http.SendAsync(req, ct);
                if (resp.IsSuccessStatusCode)
                {
                    var wavBytes = await resp.Content.ReadAsByteArrayAsync(ct);
                    if (wavBytes.Length > 44)
                    {
                        if (preferOpusOgg && !string.IsNullOrWhiteSpace(FfmpegPath))
                        {
                            var oggBytes = await TryTranscodeWavToOpusAsync(wavBytes, ct);
                            if (oggBytes is { Length: > 0 })
                                return new VoiceSpeakResult(true, oggBytes, "audio/ogg; codecs=opus", "vocal_forge");
                        }
                        return new VoiceSpeakResult(true, wavBytes, "audio/wav", "vocal_forge");
                    }
                }
                else
                {
                    _log.LogWarning("[voice] Vocal Forge returned HTTP {Status}; falling back to local OS/Piper TTS.", (int)resp.StatusCode);
                }
            }
            catch (Exception ex)
            {
                _vfOnline = false;
                _vfProbeCheckedUtc = DateTime.UtcNow;
                _log.LogWarning(ex, "[voice] Vocal Forge unreachable during synthesis; falling back to local OS/Piper TTS.");
            }
        }

        var workDir = Path.Combine(Path.GetTempPath(), $"haven_tts_{Guid.NewGuid():N}");
        Directory.CreateDirectory(workDir);
        try
        {
            var wavPath = Path.Combine(workDir, "reply.wav");
            string engine = ActiveTtsEngine;
            bool ok = false;

            if (!string.IsNullOrWhiteSpace(PiperPath) && !string.IsNullOrWhiteSpace(PiperModelPath))
            {
                engine = "piper";
                ok = await RunPiperAsync(clean, wavPath, ct);
            }
            else if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            {
                engine = "windows_sapi";
                ok = await RunWindowsSapiAsync(clean, wavPath, ct);
            }
            else if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
            {
                engine = "macos_say";
                var aiff = Path.Combine(workDir, "reply.aiff");
                var txtPath = Path.Combine(workDir, "reply.txt");
                await File.WriteAllTextAsync(txtPath, clean, ct);
                if (await RunProcessAsync("say", $"-f \"{txtPath}\" -o \"{aiff}\"", ct))
                    ok = await RunProcessAsync("afconvert", $"-f WAVE -d LEI16 \"{aiff}\" \"{wavPath}\"", ct);
            }
            else
            {
                var espeak = FindExecutable(["espeak-ng", "espeak"]);
                if (espeak != null)
                {
                    engine = "espeak";
                    var txtPath = Path.Combine(workDir, "reply.txt");
                    await File.WriteAllTextAsync(txtPath, clean, ct);
                    ok = await RunProcessAsync(espeak, $"-f \"{txtPath}\" -w \"{wavPath}\"", ct);
                }
            }

            if (!ok || !File.Exists(wavPath))
                return new VoiceSpeakResult(false, null, "audio/wav", engine, "Local TTS failed to render audio.");

            if (preferOpusOgg && !string.IsNullOrWhiteSpace(FfmpegPath))
            {
                var oggPath = Path.Combine(workDir, "reply.ogg");
                if (await RunProcessAsync(FfmpegPath, $"-y -i \"{wavPath}\" -c:a libopus -b:a 32k -vbr on \"{oggPath}\"", ct) && File.Exists(oggPath))
                {
                    return new VoiceSpeakResult(true, await File.ReadAllBytesAsync(oggPath, ct), "audio/ogg; codecs=opus", engine);
                }
            }

            return new VoiceSpeakResult(true, await File.ReadAllBytesAsync(wavPath, ct), "audio/wav", engine);
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "[voice] TTS error");
            return new VoiceSpeakResult(false, null, "audio/wav", ActiveTtsEngine, ex.Message);
        }
        finally
        {
            try { Directory.Delete(workDir, true); } catch { }
        }
    }

    private async Task<byte[]?> TryTranscodeWavToOpusAsync(byte[] wavBytes, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(FfmpegPath)) return null;
        var workDir = Path.Combine(Path.GetTempPath(), $"haven_opus_{Guid.NewGuid():N}");
        Directory.CreateDirectory(workDir);
        try
        {
            var wavPath = Path.Combine(workDir, "in.wav");
            var oggPath = Path.Combine(workDir, "out.ogg");
            await File.WriteAllBytesAsync(wavPath, wavBytes, ct);
            if (await RunProcessAsync(FfmpegPath, $"-y -i \"{wavPath}\" -c:a libopus -b:a 32k -vbr on \"{oggPath}\"", ct) && File.Exists(oggPath))
                return await File.ReadAllBytesAsync(oggPath, ct);
            return null;
        }
        catch
        {
            return null;
        }
        finally
        {
            try { Directory.Delete(workDir, true); } catch { }
        }
    }

    private async Task<bool> RunPiperAsync(string text, string wavPath, CancellationToken ct)
    {
        var psi = new ProcessStartInfo
        {
            FileName = PiperPath!,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        psi.ArgumentList.Add("--model");
        psi.ArgumentList.Add(PiperModelPath!);
        psi.ArgumentList.Add("--output_file");
        psi.ArgumentList.Add(wavPath);

        using var p = Process.Start(psi);
        if (p == null) return false;
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(45));
        try
        {
            var outDrain = p.StandardOutput.ReadToEndAsync(timeoutCts.Token);
            var errDrain = p.StandardError.ReadToEndAsync(timeoutCts.Token);
            await p.StandardInput.WriteLineAsync(text);
            p.StandardInput.Close();
            await Task.WhenAll(outDrain, errDrain);
            await p.WaitForExitAsync(timeoutCts.Token);
            return p.ExitCode == 0;
        }
        catch
        {
            try { if (!p.HasExited) p.Kill(entireProcessTree: true); } catch { }
            return false;
        }
    }

    private async Task<bool> RunWindowsSapiAsync(string text, string wavPath, CancellationToken ct)
    {
        var txtPath = Path.ChangeExtension(wavPath, ".txt");
        await File.WriteAllTextAsync(txtPath, text, Encoding.UTF8, ct);
        var script = $"Add-Type -AssemblyName System.Speech; $s = New-Object System.Speech.Synthesis.SpeechSynthesizer; $s.Rate = 1; $s.SetOutputToWaveFile('{wavPath.Replace("'", "''")}'); $s.Speak([IO.File]::ReadAllText('{txtPath.Replace("'", "''")}')); $s.Dispose()";
        var encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(script));
        return await RunProcessAsync("powershell.exe", $"-NoProfile -NonInteractive -EncodedCommand {encoded}", ct);
    }

    private static async Task<bool> RunProcessAsync(string fileName, string args, CancellationToken ct)
    {
        Process? p = null;
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = fileName,
                Arguments = args,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            p = Process.Start(psi);
            if (p == null) return false;
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(30));
            var outDrain = p.StandardOutput.ReadToEndAsync(timeoutCts.Token);
            var errDrain = p.StandardError.ReadToEndAsync(timeoutCts.Token);
            await Task.WhenAll(outDrain, errDrain);
            await p.WaitForExitAsync(timeoutCts.Token);
            return p.ExitCode == 0;
        }
        catch
        {
            try { if (p is { HasExited: false }) p.Kill(entireProcessTree: true); } catch { }
            return false;
        }
        finally
        {
            p?.Dispose();
        }
    }

    private static string CleanTextForSpeech(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";
        var s = UrlStripRegex.Replace(raw, "link");
        s = MarkdownStripRegex.Replace(s, "");
        s = Regex.Replace(s, @"\s+", " ").Trim();
        return s.Length > 1200 ? s[..1200] : s;
    }

    private static string GuessAudioExtension(string? mime)
    {
        var m = (mime ?? "").ToLowerInvariant();
        if (m.Contains("wav")) return ".wav";
        if (m.Contains("webm")) return ".webm";
        if (m.Contains("mp4") || m.Contains("m4a")) return ".m4a";
        if (m.Contains("mpeg") || m.Contains("mp3")) return ".mp3";
        return ".ogg";
    }
}
