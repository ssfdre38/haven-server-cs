using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using AshServer.Models;
using AshServer.Service;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;

namespace AshServer.AI;

public sealed record GridWorkerStatusSnapshot(
    string Mode,           // "coordinator" | "worker"
    bool Enabled,
    bool Connected,
    string State,          // "idle" | "connecting" | "connected" | "reconnecting" | "error"
    string MasterUrl,
    string WorkerId,
    string WorkerName,
    DateTimeOffset? ConnectedSince,
    string? LastError,
    List<string> AdvertisedModels,
    bool DiffusionOnline,
    int ActiveJobs,
    long TotalJobsServed
);

/// <summary>
/// Stateless Compute Grid Worker daemon.
/// Supports live hot-join / hot-leave from the Admin UI without restarting the server,
/// thread-safe WebSocket framing, full multi-frame reassembly, live model/hardware/diffusion
/// heartbeats, exact model resolution, ping/pong health probes, and remote job cancellation.
/// </summary>
public sealed class GridWorkerService : BackgroundService
{
    private readonly IConfiguration _config;
    private readonly BackendManager _backends;
    private readonly HardwareProfiler _profiler;

    private readonly object _cfgLock = new();
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _activeJobs = new();
    private CancellationTokenSource _wakeCts = new();
    private CancellationTokenSource? _sessionCts;

    private bool _workerEnabled;
    private string _masterUrl = "";
    private string _workerId = "";
    private string _workerSecret = "";
    private string _workerName = Environment.MachineName;
    private string _pairingToken = "";

    private string _state = "idle";
    private bool _connected;
    private DateTimeOffset? _connectedSince;
    private string? _lastError;
    private List<string> _advertisedModels = [];
    private DateTimeOffset _lastModelScan = DateTimeOffset.MinValue;
    private long _totalJobsServed;

    public GridWorkerService(
        IConfiguration config,
        BackendManager backends,
        HardwareProfiler profiler)
    {
        _config = config;
        _backends = backends;
        _profiler = profiler;
        LoadFromConfig();
    }

    private void LoadFromConfig()
    {
        lock (_cfgLock)
        {
            _workerEnabled = (_config["Mode"] ?? "server").Equals("worker", StringComparison.OrdinalIgnoreCase);
            _masterUrl = (_config["Grid:MasterUrl"] ?? "").Trim().TrimEnd('/');
            _workerId = (_config["Grid:WorkerId"] ?? "").Trim();
            _workerSecret = (_config["Grid:WorkerSecret"] ?? "").Trim();
            _workerName = string.IsNullOrWhiteSpace(_config["Grid:WorkerName"])
                ? Environment.MachineName
                : _config["Grid:WorkerName"]!.Trim();
            _pairingToken = (_config["Grid:PairingToken"] ?? "").Trim();
        }
    }

    public GridWorkerStatusSnapshot GetStatusSnapshot()
    {
        lock (_cfgLock)
        {
            return new GridWorkerStatusSnapshot(
                Mode: _workerEnabled ? "worker" : "coordinator",
                Enabled: _workerEnabled,
                Connected: _connected,
                State: _state,
                MasterUrl: _masterUrl,
                WorkerId: _workerId,
                WorkerName: _workerName,
                ConnectedSince: _connectedSince,
                LastError: _lastError,
                AdvertisedModels: [.. _advertisedModels],
                DiffusionOnline: !string.Equals(_profiler.ActiveDiffusionEngine, "offline", StringComparison.OrdinalIgnoreCase),
                ActiveJobs: _activeJobs.Count,
                TotalJobsServed: Interlocked.Read(ref _totalJobsServed)
            );
        }
    }

    /// <summary>
    /// Saves worker join settings to config.json and immediately activates the outbound Grid tunnel (no restart needed).
    /// </summary>
    public async Task ConfigureAndConnectAsync(string masterUrl, string pairingToken, string? workerName = null)
    {
        var cleanUrl = masterUrl.Trim().TrimEnd('/');
        var cleanTok = pairingToken.Trim().ToUpperInvariant();
        var cleanName = string.IsNullOrWhiteSpace(workerName) ? Environment.MachineName : workerName.Trim();

        await PersistWorkerConfigAsync(enabled: true, masterUrl: cleanUrl, workerId: null, workerSecret: null, workerName: cleanName, pairingToken: cleanTok);

        CancellationTokenSource? oldSession;
        CancellationTokenSource oldWake;
        lock (_cfgLock)
        {
            _workerEnabled = true;
            _masterUrl = cleanUrl;
            _pairingToken = cleanTok;
            _workerName = cleanName;
            _workerId = "";
            _workerSecret = "";
            _lastError = null;
            _state = "connecting";
            oldSession = _sessionCts;
            oldWake = _wakeCts;
            _wakeCts = new CancellationTokenSource();
        }

        try { oldSession?.Cancel(); } catch { }
        try { oldWake.Cancel(); } catch { }
    }

    /// <summary>
    /// Immediately disconnects from the Master coordinator and restores Coordinator (Master) mode in config.json.
    /// </summary>
    public async Task LeaveGridAsync()
    {
        await PersistWorkerConfigAsync(enabled: false, masterUrl: null, workerId: null, workerSecret: null, workerName: null, pairingToken: null);

        CancellationTokenSource? oldSession;
        CancellationTokenSource oldWake;
        lock (_cfgLock)
        {
            _workerEnabled = false;
            _connected = false;
            _connectedSince = null;
            _state = "idle";
            _lastError = null;
            _pairingToken = "";
            _workerId = "";
            _workerSecret = "";
            oldSession = _sessionCts;
            oldWake = _wakeCts;
            _wakeCts = new CancellationTokenSource();
        }

        CancelAllActiveJobs();
        try { oldSession?.Cancel(); } catch { }
        try { oldWake.Cancel(); } catch { }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            bool enabled;
            string masterUrl, id, secret, name, token;
            CancellationToken wakeToken;

            lock (_cfgLock)
            {
                enabled = _workerEnabled;
                masterUrl = _masterUrl;
                id = _workerId;
                secret = _workerSecret;
                name = _workerName;
                token = _pairingToken;
                wakeToken = _wakeCts.Token;
            }

            if (!enabled)
            {
                SetStatus(connected: false, state: "idle");
                try
                {
                    using var linked = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken, wakeToken);
                    await Task.Delay(Timeout.Infinite, linked.Token);
                }
                catch (OperationCanceledException) { }
                continue;
            }

            if (string.IsNullOrWhiteSpace(masterUrl))
            {
                SetStatus(connected: false, state: "error", lastError: "Grid:MasterUrl is not configured.");
                await DelayOrWakeAsync(5000, stoppingToken, wakeToken);
                continue;
            }

            string query;
            if (!string.IsNullOrEmpty(id) && !string.IsNullOrEmpty(secret))
                query = $"?id={Uri.EscapeDataString(id)}&secret={Uri.EscapeDataString(secret)}&name={Uri.EscapeDataString(name)}";
            else if (!string.IsNullOrEmpty(token))
                query = $"?token={Uri.EscapeDataString(token)}&name={Uri.EscapeDataString(name)}";
            else
            {
                SetStatus(connected: false, state: "error", lastError: "No worker credentials or pairing token configured.");
                await DelayOrWakeAsync(8000, stoppingToken, wakeToken);
                continue;
            }

            using var sessionCts = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
            lock (_cfgLock) { _sessionCts = sessionCts; }

            ClientWebSocket? ws = null;
            Task? hbTask = null;
            try
            {
                var wsBase = ConvertToWsBase(masterUrl);
                var uri = new Uri($"{wsBase}/api/grid/ws{query}");
                SetStatus(connected: false, state: "connecting");
                Console.WriteLine($"[grid-worker] Connecting to Master: {wsBase}/api/grid/ws ...");

                ws = new ClientWebSocket();
                ws.Options.KeepAliveInterval = TimeSpan.FromSeconds(25);
                await ws.ConnectAsync(uri, sessionCts.Token);

                SetStatus(connected: true, state: "connected", lastError: null, connectedSince: DateTimeOffset.UtcNow);
                Console.WriteLine($"[grid-worker] Connected to Master ({wsBase}) as '{name}'.");

                hbTask = RunHeartbeatLoopAsync(ws, sessionCts.Token);
                await RunListenerLoopAsync(ws, sessionCts.Token);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (OperationCanceledException)
            {
                // Live reconfigure or LeaveGridAsync cancelled this session
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[grid-worker] Connection lost: {ex.Message}. Reconnecting in 5 seconds...");
                SetStatus(connected: false, state: "reconnecting", lastError: ex.Message);
            }
            finally
            {
                try { sessionCts.Cancel(); } catch { }
                if (hbTask != null)
                {
                    try { await hbTask.WaitAsync(TimeSpan.FromSeconds(3)); } catch { }
                }
                CancelAllActiveJobs();
                if (ws != null)
                {
                    try { ws.Dispose(); } catch { }
                }
                lock (_cfgLock)
                {
                    if (ReferenceEquals(_sessionCts, sessionCts)) _sessionCts = null;
                }
            }

            // Re-check if still enabled before waiting to reconnect
            bool stillEnabled;
            CancellationToken nextWake;
            lock (_cfgLock) { stillEnabled = _workerEnabled; nextWake = _wakeCts.Token; }
            if (stillEnabled && !stoppingToken.IsCancellationRequested)
                await DelayOrWakeAsync(5000, stoppingToken, nextWake);
        }
    }

    private static string ConvertToWsBase(string masterUrl)
    {
        var trimmed = masterUrl.Trim().TrimEnd('/');
        if (trimmed.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            return "wss://" + trimmed[8..];
        if (trimmed.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
            return "ws://" + trimmed[7..];
        if (trimmed.StartsWith("ws://", StringComparison.OrdinalIgnoreCase) ||
            trimmed.StartsWith("wss://", StringComparison.OrdinalIgnoreCase))
            return trimmed;
        return "ws://" + trimmed;
    }

    private static async Task DelayOrWakeAsync(int ms, CancellationToken stopCt, CancellationToken wakeCt)
    {
        try
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(stopCt, wakeCt);
            await Task.Delay(ms, linked.Token);
        }
        catch (OperationCanceledException) { }
    }

    private async Task SendJsonAsync(ClientWebSocket ws, object payload, CancellationToken ct)
    {
        if (ws.State != WebSocketState.Open) return;
        var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(payload));
        await _sendLock.WaitAsync(ct);
        try
        {
            if (ws.State == WebSocketState.Open)
                await ws.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text, true, ct);
        }
        finally
        {
            _sendLock.Release();
        }
    }

    private async Task RunHeartbeatLoopAsync(ClientWebSocket ws, CancellationToken ct)
    {
        while (ws.State == WebSocketState.Open && !ct.IsCancellationRequested)
        {
            try
            {
                var hwProfile = _profiler.ProfileSystem();
                if ((DateTimeOffset.UtcNow - _lastModelScan) > TimeSpan.FromSeconds(25))
                {
                    var localModels = await _backends.ListLocalModelsForGridAsync();
                    lock (_cfgLock) { _advertisedModels = localModels; }
                    _lastModelScan = DateTimeOffset.UtcNow;
                }

                List<string> modelsCopy;
                lock (_cfgLock) { modelsCopy = [.. _advertisedModels]; }

                await SendJsonAsync(ws, new
                {
                    type = "heartbeat",
                    hardware = hwProfile,
                    models = modelsCopy,
                    diffusion_online = !string.Equals(_profiler.ActiveDiffusionEngine, "offline", StringComparison.OrdinalIgnoreCase),
                    llm_engine = _profiler.ActiveLlmEngine,
                    version = UpdateManager.CurrentVersion
                }, ct);
            }
            catch (OperationCanceledException) { break; }
            catch { }

            try { await Task.Delay(5000, ct); } catch (OperationCanceledException) { break; }
        }
    }

    private async Task RunListenerLoopAsync(ClientWebSocket ws, CancellationToken ct)
    {
        while (ws.State == WebSocketState.Open && !ct.IsCancellationRequested)
        {
            var (msgType, raw) = await GridManager.ReadFullTextMessageAsync(ws, ct);
            if (msgType == WebSocketMessageType.Close || raw == null)
                break;

            using var doc = JsonDocument.Parse(raw);
            var root = doc.RootElement;

            if (!root.TryGetProperty("type", out var typeEl)) continue;
            var type = typeEl.GetString();

            if (type == "paired")
            {
                var newId = root.GetProperty("id").GetString()!;
                var newSecret = root.GetProperty("secret").GetString()!;
                var newName = root.GetProperty("name").GetString()!;

                // Cache credentials in memory immediately so reconnects never reuse the consumed one-time token!
                lock (_cfgLock)
                {
                    _workerId = newId;
                    _workerSecret = newSecret;
                    _workerName = newName;
                    _pairingToken = "";
                }

                await PersistWorkerConfigAsync(true, _masterUrl, newId, newSecret, newName, null);
                Console.WriteLine($"[grid-worker] Paired with Master as '{newName}' (ID: {newId[..Math.Min(8, newId.Length)]}).");
            }
            else if (type == "ping")
            {
                var pingId = root.TryGetProperty("ping_id", out var pEl) ? pEl.GetString() ?? "" : "";
                _ = Task.Run(async () =>
                {
                    try { await SendJsonAsync(ws, new { type = "pong", ping_id = pingId }, ct); } catch { }
                }, ct);
            }
            else if (type == "cancel")
            {
                var requestId = root.TryGetProperty("request_id", out var rEl) ? rEl.GetString() ?? "" : "";
                if (!string.IsNullOrEmpty(requestId) && _activeJobs.TryRemove(requestId, out var jobCts))
                {
                    // Cancel only; the inference task's finally block owns Disposal exclusively.
                    try { jobCts.Cancel(); } catch { }
                }
            }
            else if (type == "chat")
            {
                var requestId = root.GetProperty("request_id").GetString()!;
                var model = root.TryGetProperty("model", out var mEl) ? (mEl.GetString() ?? "default") : "default";
                var messages = ParseMessages(root.GetProperty("messages"));

                var jobCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                _activeJobs[requestId] = jobCts;
                _ = Task.Run(() => RunInferenceAsync(ws, requestId, model, messages, jobCts), ct);
            }
            else if (type == "chat_with_tools")
            {
                var requestId = root.GetProperty("request_id").GetString()!;
                var model = root.TryGetProperty("model", out var mEl) ? (mEl.GetString() ?? "default") : "default";
                var messages = ParseMessages(root.GetProperty("messages"));
                var tools = root.GetProperty("tools").Clone();

                var jobCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                _activeJobs[requestId] = jobCts;
                _ = Task.Run(() => RunInferenceWithToolsAsync(ws, requestId, model, messages, tools, jobCts), ct);
            }
        }
    }

    private static List<ChatMessage> ParseMessages(JsonElement msgsEl)
    {
        var list = new List<ChatMessage>();
        foreach (var m in msgsEl.EnumerateArray())
        {
            var role = m.TryGetProperty("role", out var rEl) ? rEl.GetString() ?? "user" : "user";
            var content = m.TryGetProperty("content", out var cEl) ? cEl.GetString() ?? "" : "";
            List<string>? images = null;
            if (m.TryGetProperty("images", out var imgEl) && imgEl.ValueKind == JsonValueKind.Array)
            {
                images = imgEl.EnumerateArray()
                    .Where(x => x.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(x.GetString()))
                    .Select(x => x.GetString()!)
                    .ToList();
                if (images.Count == 0) images = null;
            }
            list.Add(new ChatMessage(role, content, images));
        }
        return list;
    }

    private async Task RunInferenceAsync(ClientWebSocket ws, string requestId, string model, List<ChatMessage> messages, CancellationTokenSource jobCts)
    {
        Interlocked.Increment(ref _totalJobsServed);
        try
        {
            var (backend, resolvedModel) = await _backends.ResolveLocalOnlyAsync(model);
            await foreach (var token in backend.StreamChat(resolvedModel, messages, jobCts.Token).WithCancellation(jobCts.Token))
            {
                if (ws.State != WebSocketState.Open || jobCts.IsCancellationRequested) return;
                await SendJsonAsync(ws, new { type = "token", request_id = requestId, content = token }, jobCts.Token);
            }

            if (ws.State == WebSocketState.Open && !jobCts.IsCancellationRequested)
                await SendJsonAsync(ws, new { type = "done", request_id = requestId }, jobCts.Token);
        }
        catch (OperationCanceledException)
        {
            // Cancelled cleanly by Master or disconnect
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[grid-worker] Inference failed for {requestId}: {ex.Message}");
            if (ws.State == WebSocketState.Open)
            {
                try { await SendJsonAsync(ws, new { type = "error", request_id = requestId, content = ex.Message }, CancellationToken.None); } catch { }
            }
        }
        finally
        {
            _activeJobs.TryRemove(requestId, out _);
            jobCts.Dispose();
        }
    }

    private async Task RunInferenceWithToolsAsync(ClientWebSocket ws, string requestId, string model, List<ChatMessage> messages, JsonElement tools, CancellationTokenSource jobCts)
    {
        Interlocked.Increment(ref _totalJobsServed);
        try
        {
            var (backend, resolvedModel) = await _backends.ResolveLocalOnlyAsync(model);
            var result = await backend.ChatWithTools(resolvedModel, messages, tools, jobCts.Token);

            if (ws.State == WebSocketState.Open && !jobCts.IsCancellationRequested)
                await SendJsonAsync(ws, new { type = "tool_response", request_id = requestId, content = result }, jobCts.Token);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[grid-worker] Tool inference failed for {requestId}: {ex.Message}");
            if (ws.State == WebSocketState.Open)
            {
                try { await SendJsonAsync(ws, new { type = "error", request_id = requestId, content = ex.Message }, CancellationToken.None); } catch { }
            }
        }
        finally
        {
            _activeJobs.TryRemove(requestId, out _);
            jobCts.Dispose();
        }
    }

    private void CancelAllActiveJobs()
    {
        foreach (var kv in _activeJobs)
        {
            if (_activeJobs.TryRemove(kv.Key, out var cts))
            {
                // Cancel only; each worker task owns Disposal of its CTS in finally.
                try { cts.Cancel(); } catch { }
            }
        }
    }

    private void SetStatus(bool connected, string state, string? lastError = null, DateTimeOffset? connectedSince = null)
    {
        lock (_cfgLock)
        {
            _connected = connected;
            _state = state;
            if (lastError != null || connected) _lastError = lastError;
            _connectedSince = connected ? (connectedSince ?? _connectedSince ?? DateTimeOffset.UtcNow) : null;
        }
    }

    private static async Task PersistWorkerConfigAsync(
        bool enabled,
        string? masterUrl,
        string? workerId,
        string? workerSecret,
        string? workerName,
        string? pairingToken)
    {
        var path = Path.Combine(AppContext.BaseDirectory, "config.json");
        System.Text.Json.Nodes.JsonObject root;
        if (File.Exists(path))
        {
            try { root = System.Text.Json.Nodes.JsonNode.Parse(await File.ReadAllTextAsync(path))!.AsObject(); }
            catch { root = new System.Text.Json.Nodes.JsonObject(); }
        }
        else
        {
            root = new System.Text.Json.Nodes.JsonObject();
        }

        root["Mode"] = enabled ? "worker" : "server";

        if (!root.ContainsKey("Grid") || root["Grid"] is not System.Text.Json.Nodes.JsonObject)
            root["Grid"] = new System.Text.Json.Nodes.JsonObject();

        var gridNode = root["Grid"]!.AsObject();
        if (enabled)
        {
            if (!string.IsNullOrWhiteSpace(masterUrl)) gridNode["MasterUrl"] = masterUrl;
            if (!string.IsNullOrWhiteSpace(workerName)) gridNode["WorkerName"] = workerName;

            if (!string.IsNullOrWhiteSpace(workerId) && !string.IsNullOrWhiteSpace(workerSecret))
            {
                gridNode["WorkerId"] = workerId;
                gridNode["WorkerSecret"] = workerSecret;
                gridNode.Remove("PairingToken");
            }
            else if (!string.IsNullOrWhiteSpace(pairingToken))
            {
                gridNode["PairingToken"] = pairingToken;
                gridNode.Remove("WorkerId");
                gridNode.Remove("WorkerSecret");
            }
        }
        else
        {
            gridNode.Remove("PairingToken");
            gridNode.Remove("WorkerId");
            gridNode.Remove("WorkerSecret");
        }

        var opts = new JsonSerializerOptions { WriteIndented = true };
        await File.WriteAllTextAsync(path, root.ToJsonString(opts));
    }
}
