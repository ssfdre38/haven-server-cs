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
/// - TTS priority: configured OpenAI-compatible Voice:TtsUrl -> local piper binary -> OS built-in native synthesizer
///   (Windows SAPI System.Speech, macOS say, Linux espeak-ng) with optional ffmpeg WAV->OGG/Opus conversion for WhatsApp PTT voice notes.
/// </summary>
public sealed class VoiceService
{
    private static readonly Regex MarkdownStripRegex = new(@"[`*_~#>]+", RegexOptions.Compiled);
    private static readonly Regex UrlStripRegex = new(@"https?://\S+", RegexOptions.Compiled);

    private readonly IConfiguration _config;
    private readonly ILogger<VoiceService> _log;
    private readonly HttpClient _http;

    public string? FfmpegPath { get; }
    public string? WhisperCliPath { get; }
    public string? WhisperModelPath { get; }
    public string? PiperPath { get; }
    public string? PiperModelPath { get; }
    public string SttUrl => _config["Voice:SttUrl"]?.Trim() ?? "";
    public string TtsUrl => _config["Voice:TtsUrl"]?.Trim() ?? "";

    public bool HasLocalStt => !string.IsNullOrWhiteSpace(SttUrl) || (!string.IsNullOrWhiteSpace(WhisperCliPath) && !string.IsNullOrWhiteSpace(WhisperModelPath));
    public bool HasLocalTts => !string.IsNullOrWhiteSpace(TtsUrl) || (!string.IsNullOrWhiteSpace(PiperPath) && !string.IsNullOrWhiteSpace(PiperModelPath)) || HasNativeOsTts;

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
        _http.Timeout = TimeSpan.FromSeconds(60);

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

    public object GetStatusSnapshot() => new
    {
        stt_available = HasLocalStt,
        stt_engine = ActiveSttEngine,
        tts_available = HasLocalTts,
        tts_engine = ActiveTtsEngine,
        ffmpeg_available = !string.IsNullOrWhiteSpace(FfmpegPath),
        whisper_cli = WhisperCliPath ?? "",
        whisper_model = WhisperModelPath ?? "",
        piper = PiperPath ?? ""
    };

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

    public async Task<VoiceSpeakResult> SynthesizeAsync(string text, bool preferOpusOgg = false, CancellationToken ct = default)
    {
        var clean = CleanTextForSpeech(text);
        if (string.IsNullOrWhiteSpace(clean))
            return new VoiceSpeakResult(false, null, "audio/wav", ActiveTtsEngine, "Empty text.");

        // 1. OpenAI-compatible local TTS HTTP endpoint (e.g. Kokoro-FastAPI)
        if (!string.IsNullOrWhiteSpace(TtsUrl))
        {
            try
            {
                var fmt = preferOpusOgg ? "opus" : "wav";
                var payload = JsonSerializer.Serialize(new
                {
                    model = _config["Voice:TtsModel"] ?? "tts-1",
                    voice = _config["Voice:TtsVoice"] ?? "af_heart",
                    input = clean,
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
