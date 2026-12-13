using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace AshServer.Chat.WhatsApp;

/// <summary>
/// Manages the optional personal WhatsApp QR Linked-Device Bridge (`scripts/whatsapp-bridge`)
/// directly from haven-server-cs so users can pair via a live QR code inside Admin UI
/// without touching a terminal, and sends proactive outbound text/image/voice messages over stdin.
/// </summary>
public sealed class WhatsAppBridgeSupervisor : IDisposable
{
    private const string EventPrefix = "HAVEN_WA_EVENT:";

    private readonly IConfiguration _config;
    private readonly ILogger<WhatsAppBridgeSupervisor> _log;
    private readonly object _lock = new();
    private readonly SemaphoreSlim _startLock = new(1, 1);
    private readonly SemaphoreSlim _stdinLock = new(1, 1);
    private readonly ConcurrentQueue<string> _recentLogs = new();

    private Process? _proc;
    private StreamWriter? _stdin;
    private volatile string _state = "stopped"; // stopped | installing | starting | qr_ready | connected | logged_out | error
    private volatile string? _qrDataUrl;
    private volatile string? _connectedJid;
    private volatile string? _lastError;
    private bool _disposed;

    public string? NodePath { get; }
    public string? NpmPath { get; }
    public string? BridgeDir { get; }
    public bool IsNodeDetected => !string.IsNullOrWhiteSpace(NodePath);
    public bool IsBridgeScriptFound => !string.IsNullOrWhiteSpace(BridgeDir) && File.Exists(Path.Combine(BridgeDir, "index.js"));
    public bool IsConnected => _state == "connected" && TryGetAlivePid() != null;

    private int? TryGetAlivePid()
    {
        lock (_lock)
        {
            if (_proc == null) return null;
            try { return _proc.HasExited ? null : _proc.Id; }
            catch { return null; }
        }
    }

    public WhatsAppBridgeSupervisor(IConfiguration config, ILogger<WhatsAppBridgeSupervisor> log)
    {
        _config = config;
        _log = log;
        NodePath = FindExecutable(RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ? ["node.exe"] : ["node"]);
        NpmPath = FindExecutable(RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ? ["npm.cmd", "npm.exe"] : ["npm"]);
        BridgeDir = ResolveBridgeDir();
    }

    private static string? ResolveBridgeDir()
    {
        var candidates = new[]
        {
            Path.Combine(AppContext.BaseDirectory, "scripts", "whatsapp-bridge"),
            Path.Combine(Directory.GetCurrentDirectory(), "scripts", "whatsapp-bridge"),
            Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "scripts", "whatsapp-bridge"))
        };
        foreach (var dir in candidates)
        {
            if (File.Exists(Path.Combine(dir, "index.js")))
                return Path.GetFullPath(dir);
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

    private void AppendLog(string line)
    {
        if (string.IsNullOrWhiteSpace(line)) return;
        _recentLogs.Enqueue($"[{DateTimeOffset.Now:HH:mm:ss}] {line.Trim()}");
        while (_recentLogs.Count > 40) _recentLogs.TryDequeue(out _);
    }

    /// <summary>
    /// Ensures bridge mode + secret are active in config.json, installs npm dependencies if missing,
    /// and launches `node index.js` emitting live QR PNG data URLs to Admin UI.
    /// </summary>
    public async Task<(bool Ok, string Message)> StartAsync(WhatsAppBot bot, CancellationToken ct = default)
    {
        if (!IsNodeDetected)
            return (false, "Node.js ('node') was not found on PATH. Install Node.js 20+ to use the built-in personal WhatsApp QR bridge.");
        if (!IsBridgeScriptFound)
            return (false, "Bridge script 'scripts/whatsapp-bridge/index.js' was not found next to the server.");

        await _startLock.WaitAsync(ct);
        try
        {
            if (_disposed)
                return (false, "WhatsApp bridge supervisor is shutting down.");

            if (TryGetAlivePid() != null)
                return (true, $"WhatsApp QR bridge is already running (state={_state}).");

            lock (_lock)
            {
                _state = "starting";
                _qrDataUrl = null;
                _connectedJid = null;
                _lastError = null;
            }

            // Auto-enable bridge mode & ensure a shared secret exists
            var secret = EnsureBridgeSecretAndEnable(bot);

            // Auto-install node_modules on first run
            var nodeModules = Path.Combine(BridgeDir!, "node_modules", "@whiskeysockets", "baileys");
            if (!Directory.Exists(nodeModules))
            {
                if (string.IsNullOrWhiteSpace(NpmPath))
                {
                    _state = "error";
                    _lastError = "npm not found on PATH to install Baileys bridge dependencies.";
                    return (false, _lastError);
                }

                _state = "installing";
                AppendLog("Installing WhatsApp bridge dependencies (npm install)…");
                var installOk = await RunNpmInstallAsync(ct);
                if (!installOk)
                {
                    _state = "error";
                    return (false, _lastError ?? "npm install failed for scripts/whatsapp-bridge.");
                }
            }

            var port = _config.GetValue("Port", 18799);
            var psi = new ProcessStartInfo
            {
                FileName = NodePath!,
                Arguments = "index.js",
                WorkingDirectory = BridgeDir!,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8
            };
            psi.Environment["HAVEN_URL"] = $"http://127.0.0.1:{port}";
            psi.Environment["HAVEN_WA_SECRET"] = secret;
            psi.Environment["HAVEN_WA_EMIT_QR_JSON"] = "1";
            psi.Environment["WA_AUTH_DIR"] = Path.Combine(BridgeDir!, "auth_state");

            try
            {
                var proc = Process.Start(psi);
                if (proc == null)
                {
                    _state = "error";
                    _lastError = "Failed to spawn node WhatsApp bridge process.";
                    return (false, _lastError);
                }

                lock (_lock)
                {
                    _proc = proc;
                    _stdin = new StreamWriter(proc.StandardInput.BaseStream, new UTF8Encoding(false)) { AutoFlush = true };
                    _state = "starting";
                }

                AppendLog($"Started WhatsApp QR bridge (PID {proc.Id}). Waiting for QR or saved session…");
                _ = Task.Run(() => ReadStdoutLoopAsync(proc));
                _ = Task.Run(() => ReadStderrLoopAsync(proc));

                return (true, "WhatsApp QR bridge started — waiting for QR code or session restore.");
            }
            catch (Exception ex)
            {
                _state = "error";
                _lastError = ex.Message;
                return (false, $"Failed to start WhatsApp bridge: {ex.Message}");
            }
        }
        finally
        {
            _startLock.Release();
        }
    }

    private string EnsureBridgeSecretAndEnable(WhatsAppBot bot)
    {
        var secret = bot.BridgeSecret;
        bool needSave = !bot.AcceptsBridge || string.IsNullOrWhiteSpace(secret);
        if (string.IsNullOrWhiteSpace(secret))
            secret = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();

        if (needSave)
        {
            try
            {
                var cfgPath = Path.Combine(AppContext.BaseDirectory, "config.json");
                JsonObject root;
                if (File.Exists(cfgPath))
                {
                    try { root = JsonNode.Parse(File.ReadAllText(cfgPath))!.AsObject(); }
                    catch { root = new JsonObject(); }
                }
                else
                {
                    root = new JsonObject();
                }

                if (!root.ContainsKey("ThirdPartyChat")) root["ThirdPartyChat"] = new JsonObject();
                var tpc = root["ThirdPartyChat"]!.AsObject();
                if (!tpc.ContainsKey("WhatsApp")) tpc["WhatsApp"] = new JsonObject();
                var wa = tpc["WhatsApp"]!.AsObject();

                wa["Enabled"] = true;
                var curMode = wa["Mode"]?.GetValue<string>()?.ToLowerInvariant() ?? "";
                if (curMode != "bridge" && curMode != "both")
                    wa["Mode"] = "both";
                wa["BridgeSecret"] = secret;

                File.WriteAllText(cfgPath, root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
                bot.ReloadConfig();
            }
            catch (Exception ex)
            {
                _log.LogWarning(ex, "[whatsapp-bridge] Could not persist auto-generated bridge secret");
            }
        }
        return secret;
    }

    private async Task<bool> RunNpmInstallAsync(CancellationToken ct)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = NpmPath!,
                Arguments = "install --no-audit --no-fund",
                WorkingDirectory = BridgeDir!,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            using var p = Process.Start(psi);
            if (p == null) { _lastError = "Failed to spawn npm install."; return false; }

            try
            {
                var outTask = p.StandardOutput.ReadToEndAsync(ct);
                var errTask = p.StandardError.ReadToEndAsync(ct);
                await p.WaitForExitAsync(ct);
                var stderr = await errTask;
                await outTask;

                if (p.ExitCode != 0)
                {
                    _lastError = $"npm install exited with code {p.ExitCode}: {stderr.Trim()}";
                    AppendLog(_lastError);
                    return false;
                }
                AppendLog("Dependencies installed successfully.");
                return true;
            }
            catch
            {
                try { if (!p.HasExited) p.Kill(entireProcessTree: true); } catch { }
                throw;
            }
        }
        catch (Exception ex)
        {
            _lastError = ex.Message;
            AppendLog($"npm install error: {ex.Message}");
            return false;
        }
    }

    private async Task ReadStdoutLoopAsync(Process proc)
    {
        try
        {
            string? line;
            while ((line = await proc.StandardOutput.ReadLineAsync()) != null)
            {
                if (line.StartsWith(EventPrefix, StringComparison.Ordinal))
                {
                    HandleBridgeEventJson(line[EventPrefix.Length..]);
                }
                else
                {
                    AppendLog(line);
                }
            }
        }
        catch { }
        finally
        {
            StreamWriter? oldStdin = null;
            lock (_lock)
            {
                if (ReferenceEquals(_proc, proc))
                {
                    if (_state is not ("logged_out" or "stopped"))
                        _state = "stopped";
                    _qrDataUrl = null;
                    oldStdin = _stdin;
                    _stdin = null;
                    _proc = null;
                }
            }
            try { oldStdin?.Dispose(); } catch { }
            try { proc.Dispose(); } catch { }
            AppendLog("Bridge process exited.");
        }
    }

    private async Task ReadStderrLoopAsync(Process proc)
    {
        try
        {
            string? line;
            while ((line = await proc.StandardError.ReadLineAsync()) != null)
            {
                AppendLog("[err] " + line);
            }
        }
        catch { }
    }

    private void HandleBridgeEventJson(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            var type = root.TryGetProperty("type", out var t) ? t.GetString() : null;
            if (type == "qr")
            {
                _qrDataUrl = root.TryGetProperty("data_url", out var du) ? du.GetString() : null;
                _state = "qr_ready";
                AppendLog("QR code ready — scan in WhatsApp -> Settings -> Linked Devices.");
            }
            else if (type == "status")
            {
                var st = root.TryGetProperty("state", out var s) ? s.GetString() : "";
                if (st == "open")
                {
                    _qrDataUrl = null;
                    _connectedJid = root.TryGetProperty("jid", out var j) ? j.GetString() : null;
                    _state = "connected";
                    _lastError = null;
                    AppendLog($"Connected to WhatsApp ({_connectedJid ?? "linked"}).");
                }
                else if (st == "logged_out")
                {
                    _qrDataUrl = null;
                    _connectedJid = null;
                    _state = "logged_out";
                    AppendLog("Logged out from WhatsApp — click Unpair & Reset to scan a fresh QR.");
                }
            }
        }
        catch { }
    }

    public async Task<bool> TrySendProactiveAsync(
        string toPhone,
        string? text,
        string? imageBase64 = null,
        string? audioBase64 = null,
        string? audioMime = null,
        CancellationToken ct = default)
    {
        if (_disposed) return false;

        await _stdinLock.WaitAsync(ct);
        try
        {
            StreamWriter? writer;
            lock (_lock)
            {
                if (_proc == null || _stdin == null || _state != "connected")
                    return false;
                try { if (_proc.HasExited) return false; } catch { return false; }
                writer = _stdin;
            }

            var cmd = JsonSerializer.Serialize(new
            {
                type = "send",
                to = WhatsAppBot.NormalizePhone(toPhone),
                text = text ?? "",
                image_base64 = imageBase64,
                audio_base64 = audioBase64,
                audio_mime = audioMime
            });
            await writer.WriteLineAsync(cmd.AsMemory(), ct);
            return true;
        }
        catch (Exception ex)
        {
            _lastError = ex.Message;
            return false;
        }
        finally
        {
            _stdinLock.Release();
        }
    }

    public (bool Ok, string Message) Stop()
    {
        Process? toKill;
        StreamWriter? oldStdin;
        lock (_lock)
        {
            toKill = _proc;
            oldStdin = _stdin;
            _proc = null;
            _stdin = null;
            _state = "stopped";
            _qrDataUrl = null;
            _connectedJid = null;
        }

        try { oldStdin?.Dispose(); } catch { }

        if (toKill != null)
        {
            try
            {
                if (!toKill.HasExited) toKill.Kill(entireProcessTree: true);
                toKill.Dispose();
            }
            catch { }
            AppendLog("Stopped managed WhatsApp QR bridge.");
            return (true, "WhatsApp QR bridge stopped.");
        }
        return (true, "WhatsApp QR bridge was not running.");
    }

    public (bool Ok, string Message) LogoutAndResetAuth()
    {
        Stop();
        if (!string.IsNullOrWhiteSpace(BridgeDir))
        {
            var authDir = Path.Combine(BridgeDir, "auth_state");
            if (Directory.Exists(authDir))
            {
                try { Directory.Delete(authDir, recursive: true); }
                catch (Exception ex) { return (false, $"Failed to clear auth_state: {ex.Message}"); }
            }
        }
        AppendLog("Cleared saved WhatsApp session (auth_state). Ready for fresh QR scan.");
        return (true, "Cleared WhatsApp pairing state. Click 'Start & Show QR' to link a device.");
    }

    public object GetSnapshot() => new
    {
        node_detected = IsNodeDetected,
        bridge_script_found = IsBridgeScriptFound,
        state = _state,
        connected = IsConnected,
        qr_data_url = _qrDataUrl,
        connected_jid = _connectedJid,
        pid = TryGetAlivePid(),
        last_error = _lastError,
        recent_logs = _recentLogs.ToArray()
    };

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Stop();
        try { _startLock.Dispose(); } catch { }
        try { _stdinLock.Dispose(); } catch { }
    }
}
