using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net.WebSockets;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.AspNetCore.Http;
using AshServer.Data;
using AshServer.Models;

namespace AshServer.AI;

public readonly record struct GridStreamEvent(string Type, string Content);

public sealed class ConnectedWorker
{
    public string Id { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string RemoteIp { get; set; } = string.Empty;
    public WebSocket WebSocket { get; set; } = null!;
    public SemaphoreSlim SendLock { get; } = new(1, 1);
    public HardwareProfile Hardware
    {
        get => _hardware;
        set => _hardware = value;
    }
    private volatile HardwareProfile _hardware = new();

    public List<string> Models
    {
        get => _models;
        set => _models = value;
    }
    private volatile List<string> _models = [];

    public bool DiffusionOnline
    {
        get => _diffusionOnline;
        set => _diffusionOnline = value;
    }
    private volatile bool _diffusionOnline;

    public string LlmEngine
    {
        get => _llmEngine;
        set => _llmEngine = value;
    }
    private volatile string _llmEngine = "unknown";

    public string Version
    {
        get => _version;
        set => _version = value;
    }
    private volatile string _version = "";

    public double? LatencyMs { get; set; }
    public DateTime ConnectedAt { get; set; } = DateTime.UtcNow;

    private long _lastHeartbeatTicks = DateTime.UtcNow.Ticks;
    public DateTime LastHeartbeat
    {
        get => new(Interlocked.Read(ref _lastHeartbeatTicks), DateTimeKind.Utc);
        set => Interlocked.Exchange(ref _lastHeartbeatTicks, value.Ticks);
    }
    public int ActiveConnections;
    public long TotalRequestsServed;

    public ConcurrentDictionary<string, Channel<GridStreamEvent>> PendingStreams { get; } = new();
    public ConcurrentDictionary<string, TaskCompletionSource<string>> PendingToolCalls { get; } = new();
    public ConcurrentDictionary<string, (TaskCompletionSource<double> Tcs, Stopwatch Sw)> PendingPings { get; } = new();

    public async Task SendJsonAsync(object payload, CancellationToken ct = default)
    {
        if (WebSocket.State != WebSocketState.Open)
            throw new WebSocketException("Worker WebSocket is not open.");

        var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(payload));
        await SendLock.WaitAsync(ct);
        try
        {
            if (WebSocket.State != WebSocketState.Open)
                throw new WebSocketException("Worker WebSocket closed while waiting to send.");
            await WebSocket.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text, true, ct);
        }
        finally
        {
            SendLock.Release();
        }
    }

    public void FailAllPending(string reason)
    {
        foreach (var kv in PendingStreams)
        {
            if (PendingStreams.TryRemove(kv.Key, out var ch))
            {
                ch.Writer.TryWrite(new GridStreamEvent("error", reason));
                ch.Writer.TryComplete();
            }
        }
        foreach (var kv in PendingToolCalls)
        {
            if (PendingToolCalls.TryRemove(kv.Key, out var tcs))
                tcs.TrySetException(new InvalidOperationException(reason));
        }
        foreach (var kv in PendingPings)
        {
            if (PendingPings.TryRemove(kv.Key, out var entry))
                entry.Tcs.TrySetException(new InvalidOperationException(reason));
        }
    }
}

/// <summary>
/// Multiplexed, model-aware Compute Grid Coordinator for haven-server-cs.
/// Manages outbound WebSocket worker tunnels over Mesh VPN/LAN with thread-safe framing,
/// full multi-frame reassembly, Channel-backed zero-drop token streaming, remote cancellation,
/// live hardware/model/diffusion heartbeats, ping latency measurement, and GPU/model-aware routing.
/// </summary>
public class GridManager
{
    public const int MaxWsMessageBytes = 8 * 1024 * 1024; // 8 MB safe frame assembly cap
    private static readonly JsonSerializerOptions FlexJsonOpts = new() { PropertyNameCaseInsensitive = true };

    private readonly Database _db;
    private readonly ConcurrentDictionary<string, ConnectedWorker> _activeWorkers = new();

    public GridManager(Database db)
    {
        _db = db;
    }

    public IReadOnlyCollection<ConnectedWorker> ActiveWorkers => _activeWorkers.Values.ToList();

    public ConnectedWorker? GetWorkerById(string id)
    {
        if (string.IsNullOrWhiteSpace(id)) return null;
        return _activeWorkers.TryGetValue(id, out var w) && IsHealthy(w) ? w : null;
    }

    private static bool IsHealthy(ConnectedWorker w) =>
        w.WebSocket.State == WebSocketState.Open &&
        (DateTime.UtcNow - w.LastHeartbeat).TotalSeconds < 30;

    // ── Pairing & Auth ────────────────────────────────────────────────────────

    public async Task<string> GeneratePairingTokenAsync()
    {
        var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
        await Task.Run(() =>
        {
            using var conn = _db.Open();
            using var prune = conn.CreateCommand();
            prune.CommandText = "DELETE FROM grid_tokens WHERE expires_at <= datetime('now')";
            prune.ExecuteNonQuery();

            using var cmd = conn.CreateCommand();
            cmd.CommandText = "INSERT INTO grid_tokens (token, expires_at) VALUES ($t, datetime('now', '+15 minutes'))";
            cmd.Parameters.AddWithValue("$t", token);
            cmd.ExecuteNonQuery();
        });
        return token;
    }

    private async Task<bool> ValidatePairingTokenAsync(string token)
    {
        if (string.IsNullOrWhiteSpace(token)) return false;
        return await Task.Run(() =>
        {
            using var conn = _db.Open();
            using var consumeCmd = conn.CreateCommand();
            consumeCmd.CommandText = "DELETE FROM grid_tokens WHERE token = $t AND expires_at > datetime('now')";
            consumeCmd.Parameters.AddWithValue("$t", token.Trim().ToUpperInvariant());
            return consumeCmd.ExecuteNonQuery() > 0;
        });
    }

    private async Task RegisterWorkerNodeAsync(string id, string name, string secret)
    {
        await Task.Run(() =>
        {
            using var conn = _db.Open();
            using var cmd = conn.CreateCommand();
            var storedSecret = _db.Secrets.Protect(secret) ?? secret;
            cmd.CommandText = "INSERT OR REPLACE INTO grid_workers (id, name, secret, created_at) VALUES ($i, $n, $s, datetime('now'))";
            cmd.Parameters.AddWithValue("$i", id);
            cmd.Parameters.AddWithValue("$n", name);
            cmd.Parameters.AddWithValue("$s", storedSecret);
            cmd.ExecuteNonQuery();
        });
    }

    private async Task<bool> ValidateWorkerCredentialsAsync(string id, string secret)
    {
        if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(secret)) return false;
        return await Task.Run(() =>
        {
            using var conn = _db.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT secret FROM grid_workers WHERE id = $i";
            cmd.Parameters.AddWithValue("$i", id);
            var stored = cmd.ExecuteScalar() as string;
            if (string.IsNullOrEmpty(stored)) return false;
            if (!_db.Secrets.TryUnprotect(stored, out var plain) || string.IsNullOrEmpty(plain))
                return false;
            var a = Encoding.UTF8.GetBytes(plain);
            var b = Encoding.UTF8.GetBytes(secret);
            return a.Length == b.Length && CryptographicOperations.FixedTimeEquals(a, b);
        });
    }

    public async Task DisconnectWorkerAsync(string id, string reason = "Removed by administrator")
    {
        if (_activeWorkers.TryRemove(id, out var worker))
        {
            worker.FailAllPending(reason);
            try
            {
                await worker.SendLock.WaitAsync(TimeSpan.FromSeconds(2));
                try
                {
                    if (worker.WebSocket.State == WebSocketState.Open || worker.WebSocket.State == WebSocketState.CloseReceived)
                    {
                        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                        await worker.WebSocket.CloseAsync(WebSocketCloseStatus.PolicyViolation, reason, cts.Token);
                    }
                }
                finally { worker.SendLock.Release(); }
            }
            catch { }
        }
    }

    // ── WebSocket Message Reassembly ──────────────────────────────────────────

    public static async Task<(WebSocketMessageType Type, string? Text)> ReadFullTextMessageAsync(
        WebSocket ws, CancellationToken ct)
    {
        var buffer = new byte[16 * 1024];
        using var ms = new MemoryStream();
        WebSocketReceiveResult result;
        do
        {
            result = await ws.ReceiveAsync(new ArraySegment<byte>(buffer), ct);
            if (result.MessageType == WebSocketMessageType.Close)
                return (WebSocketMessageType.Close, null);

            if (ms.Length + result.Count > MaxWsMessageBytes)
                throw new InvalidOperationException($"WebSocket message exceeded maximum size of {MaxWsMessageBytes} bytes.");

            ms.Write(buffer, 0, result.Count);
        } while (!result.EndOfMessage);

        return (result.MessageType, Encoding.UTF8.GetString(ms.ToArray()));
    }

    // ── WebSocket Handler ─────────────────────────────────────────────────────

    public async Task HandleWorkerConnectionAsync(WebSocket ws, HttpContext ctx)
    {
        var token = ctx.Request.Query["token"].ToString();
        var id = ctx.Request.Query["id"].ToString();
        var secret = ctx.Request.Query["secret"].ToString();
        var name = ctx.Request.Query["name"].ToString();
        var remoteIp = ctx.Connection.RemoteIpAddress?.ToString() ?? "";

        ConnectedWorker? worker = null;

        try
        {
            if (!string.IsNullOrEmpty(token))
            {
                if (!await ValidatePairingTokenAsync(token))
                {
                    try { await ws.CloseAsync(WebSocketCloseStatus.PolicyViolation, "Invalid or expired pairing token", CancellationToken.None); } catch { }
                    return;
                }

                var newId = Guid.NewGuid().ToString("N");
                var newSecret = Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N");
                name = string.IsNullOrWhiteSpace(name) ? $"Worker-{newId[..4]}" : name.Trim();

                await RegisterWorkerNodeAsync(newId, name, newSecret);

                worker = new ConnectedWorker
                {
                    Id = newId,
                    Name = name,
                    RemoteIp = remoteIp,
                    WebSocket = ws
                };
                RegisterActiveWorker(worker);

                await worker.SendJsonAsync(new { type = "paired", id = newId, secret = newSecret, name });
            }
            else if (!string.IsNullOrEmpty(id) && !string.IsNullOrEmpty(secret))
            {
                if (!await ValidateWorkerCredentialsAsync(id, secret))
                {
                    try { await ws.CloseAsync(WebSocketCloseStatus.PolicyViolation, "Invalid worker credentials", CancellationToken.None); } catch { }
                    return;
                }

                worker = new ConnectedWorker
                {
                    Id = id,
                    Name = string.IsNullOrWhiteSpace(name) ? $"Worker-{id[..4]}" : name.Trim(),
                    RemoteIp = remoteIp,
                    WebSocket = ws
                };
                RegisterActiveWorker(worker);
            }
            else
            {
                try { await ws.CloseAsync(WebSocketCloseStatus.PolicyViolation, "Missing authentication parameters", CancellationToken.None); } catch { }
                return;
            }

            Console.WriteLine($"[grid] Worker '{worker.Name}' ({worker.Id[..8]}) connected from {remoteIp}.");

            var appStopping = ctx.RequestServices.GetService<Microsoft.Extensions.Hosting.IHostApplicationLifetime>()?.ApplicationStopping ?? CancellationToken.None;
            using var loopCts = CancellationTokenSource.CreateLinkedTokenSource(ctx.RequestAborted, appStopping);

            while (ws.State == WebSocketState.Open && !loopCts.IsCancellationRequested)
            {
                var (msgType, raw) = await ReadFullTextMessageAsync(ws, loopCts.Token);
                if (msgType == WebSocketMessageType.Close || raw == null)
                    break;

                JsonDocument doc;
                try { doc = JsonDocument.Parse(raw); }
                catch (JsonException jex)
                {
                    Console.Error.WriteLine($"[grid] Ignoring malformed JSON frame from worker '{worker.Name}': {jex.Message}");
                    continue;
                }
                using (doc)
                {
                var root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object) continue;

                if (!root.TryGetProperty("type", out var typeEl)) continue;
                var type = typeEl.GetString();

                if (type == "heartbeat")
                {
                    worker.LastHeartbeat = DateTime.UtcNow;
                    if (root.TryGetProperty("hardware", out var hwEl))
                    {
                        worker.Hardware = JsonSerializer.Deserialize<HardwareProfile>(hwEl.GetRawText(), FlexJsonOpts) ?? worker.Hardware;
                    }
                    if (root.TryGetProperty("models", out var modelsEl) && modelsEl.ValueKind == JsonValueKind.Array)
                    {
                        worker.Models = modelsEl.EnumerateArray()
                            .Where(x => x.ValueKind == JsonValueKind.String)
                            .Select(x => x.GetString()!)
                            .Where(x => !string.IsNullOrWhiteSpace(x))
                            .Distinct(StringComparer.OrdinalIgnoreCase)
                            .ToList();
                    }
                    if (root.TryGetProperty("diffusion_online", out var diffEl) &&
                        (diffEl.ValueKind == JsonValueKind.True || diffEl.ValueKind == JsonValueKind.False))
                    {
                        worker.DiffusionOnline = diffEl.GetBoolean();
                    }
                    if (root.TryGetProperty("llm_engine", out var engEl) && engEl.ValueKind == JsonValueKind.String)
                        worker.LlmEngine = engEl.GetString() ?? worker.LlmEngine;
                    if (root.TryGetProperty("version", out var verEl) && verEl.ValueKind == JsonValueKind.String)
                        worker.Version = verEl.GetString() ?? worker.Version;
                }
                else if (type == "pong")
                {
                    var pingId = root.TryGetProperty("ping_id", out var pEl) ? pEl.GetString() ?? "" : "";
                    if (!string.IsNullOrEmpty(pingId) && worker.PendingPings.TryRemove(pingId, out var pending))
                    {
                        pending.Sw.Stop();
                        var ms = Math.Round(pending.Sw.Elapsed.TotalMilliseconds, 1);
                        worker.LatencyMs = ms;
                        pending.Tcs.TrySetResult(ms);
                    }
                }
                else if (type is "token" or "done" or "error")
                {
                    var requestId = root.TryGetProperty("request_id", out var rEl) ? rEl.GetString() ?? "" : "";
                    if (string.IsNullOrEmpty(requestId)) continue;

                    var content = root.TryGetProperty("content", out var cEl) && cEl.ValueKind == JsonValueKind.String
                        ? cEl.GetString() ?? ""
                        : "";

                    if (worker.PendingStreams.TryGetValue(requestId, out var ch))
                    {
                        ch.Writer.TryWrite(new GridStreamEvent(type, content));
                        if (type is "done" or "error")
                        {
                            ch.Writer.TryComplete();
                            worker.PendingStreams.TryRemove(requestId, out _);
                        }
                    }
                    else if (type == "error" && worker.PendingToolCalls.TryRemove(requestId, out var toolTcs))
                    {
                        toolTcs.TrySetException(new InvalidOperationException(string.IsNullOrEmpty(content) ? "Worker error" : content));
                    }
                }
                else if (type == "tool_response")
                {
                    var requestId = root.TryGetProperty("request_id", out var rEl) ? rEl.GetString() ?? "" : "";
                    if (!string.IsNullOrEmpty(requestId) && worker.PendingToolCalls.TryRemove(requestId, out var toolTcs))
                    {
                        toolTcs.TrySetResult(raw);
                    }
                }
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (WebSocketException ex)
        {
            var wName = worker?.Name ?? (string.IsNullOrEmpty(name) ? "Unknown" : name);
            Console.Error.WriteLine($"[grid] WebSocket closed on worker '{wName}': {ex.Message}");
        }
        catch (Exception ex)
        {
            var wName = worker?.Name ?? (string.IsNullOrEmpty(name) ? "Unknown" : name);
            Console.Error.WriteLine($"[grid] Connection error on worker '{wName}': {ex.Message}");
        }
        finally
        {
            if (worker != null)
            {
                worker.FailAllPending($"Grid worker '{worker.Name}' disconnected.");
                if (_activeWorkers.TryGetValue(worker.Id, out var current) && ReferenceEquals(current, worker))
                    _activeWorkers.TryRemove(worker.Id, out _);
                Console.WriteLine($"[grid] Worker '{worker.Name}' disconnected.");
            }
            if (ws.State == WebSocketState.Open || ws.State == WebSocketState.CloseReceived)
            {
                try
                {
                    if (worker != null)
                    {
                        await worker.SendLock.WaitAsync(TimeSpan.FromMilliseconds(500));
                        try
                        {
                            if (ws.State == WebSocketState.Open || ws.State == WebSocketState.CloseReceived)
                            {
                                using var closeCts = new CancellationTokenSource(TimeSpan.FromMilliseconds(500));
                                await ws.CloseOutputAsync(WebSocketCloseStatus.EndpointUnavailable, "Server shutting down", closeCts.Token);
                            }
                        }
                        finally { worker.SendLock.Release(); }
                    }
                    else
                    {
                        using var closeCts = new CancellationTokenSource(TimeSpan.FromMilliseconds(500));
                        await ws.CloseOutputAsync(WebSocketCloseStatus.EndpointUnavailable, "Server shutting down", closeCts.Token);
                    }
                }
                catch { }
            }
            if (worker != null)
            {
                try { worker.SendLock.Dispose(); } catch { }
            }
        }
    }

    private void RegisterActiveWorker(ConnectedWorker worker)
    {
        if (_activeWorkers.TryGetValue(worker.Id, out var stale) && !ReferenceEquals(stale, worker))
        {
            stale.FailAllPending("Worker reconnected on a new session.");
            try { stale.WebSocket.Abort(); } catch { }
        }
        _activeWorkers[worker.Id] = worker;
    }

    // ── Ping / Health Probe ───────────────────────────────────────────────────

    public async Task<double> PingWorkerAsync(string workerId, CancellationToken ct = default)
    {
        var worker = GetWorkerById(workerId)
            ?? throw new InvalidOperationException("Worker is not currently online.");

        var pingId = Guid.NewGuid().ToString("N")[..12];
        var tcs = new TaskCompletionSource<double>(TaskCreationOptions.RunContinuationsAsynchronously);
        var sw = Stopwatch.StartNew();
        worker.PendingPings[pingId] = (tcs, sw);

        try
        {
            await worker.SendJsonAsync(new { type = "ping", ping_id = pingId, sent_utc = DateTime.UtcNow.ToString("o") }, ct);
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(5));
            using var reg = timeoutCts.Token.Register(() => tcs.TrySetCanceled(timeoutCts.Token));
            return await tcs.Task;
        }
        finally
        {
            worker.PendingPings.TryRemove(pingId, out _);
        }
    }

    // ── Model-Aware & GPU-Aware Load Balancing ────────────────────────────────

    public ConnectedWorker? GetOptimalWorker(string? requestedModel = null)
    {
        var online = _activeWorkers.Values.Where(IsHealthy).ToList();
        if (online.Count == 0) return null;

        bool hasSpecificModel = !string.IsNullOrWhiteSpace(requestedModel) &&
                                !requestedModel.Equals("default", StringComparison.OrdinalIgnoreCase);

        if (hasSpecificModel)
        {
            var exact = online
                .Where(w => w.Models.Any(m => m.Equals(requestedModel, StringComparison.OrdinalIgnoreCase)))
                .OrderByDescending(w => w.Hardware.HasCuda)
                .ThenByDescending(w => w.Hardware.GpuVramGb)
                .ThenBy(w => w.ActiveConnections)
                .ThenBy(w => w.LatencyMs ?? 9999)
                .FirstOrDefault();
            return exact;
        }

        return online
            .OrderByDescending(w => w.Models.Count > 0)
            .ThenByDescending(w => w.Hardware.HasCuda)
            .ThenByDescending(w => w.Hardware.GpuVramGb)
            .ThenBy(w => w.ActiveConnections)
            .ThenBy(w => w.LatencyMs ?? 9999)
            .FirstOrDefault();
    }

    // ── Remote Inference Tunnel (Channel-Backed, Zero-Drop, Cancel-Aware) ────

    public async IAsyncEnumerable<string> StreamRemoteChatAsync(
        ConnectedWorker worker,
        string model,
        List<ChatMessage> messages,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        var requestId = Guid.NewGuid().ToString("N");
        var channel = Channel.CreateUnbounded<GridStreamEvent>(new UnboundedChannelOptions
        {
            SingleReader = true,
            SingleWriter = false
        });
        worker.PendingStreams[requestId] = channel;

        Interlocked.Increment(ref worker.ActiveConnections);
        Interlocked.Increment(ref worker.TotalRequestsServed);

        // Propagate user Stop/Cancel to the remote GPU worker immediately
        using var cancelReg = ct.Register(() =>
        {
            _ = Task.Run(async () =>
            {
                try { await worker.SendJsonAsync(new { type = "cancel", request_id = requestId }); } catch { }
            });
            channel.Writer.TryComplete();
        });

        bool completedNormally = false;
        try
        {
            await worker.SendJsonAsync(new
            {
                type = "chat",
                request_id = requestId,
                model,
                messages = messages.Select(m => new { role = m.Role, content = m.Content, images = m.Images })
            }, ct);

            await foreach (var ev in channel.Reader.ReadAllAsync(ct))
            {
                if (ev.Type == "token")
                {
                    if (!string.IsNullOrEmpty(ev.Content))
                        yield return ev.Content;
                }
                else if (ev.Type == "done")
                {
                    completedNormally = true;
                    yield break;
                }
                else if (ev.Type == "error")
                {
                    completedNormally = true;
                    throw new InvalidOperationException(string.IsNullOrEmpty(ev.Content) ? "Remote worker inference failed." : ev.Content);
                }
            }
            completedNormally = true;
        }
        finally
        {
            if (!completedNormally && !ct.IsCancellationRequested)
            {
                _ = Task.Run(async () =>
                {
                    try { await worker.SendJsonAsync(new { type = "cancel", request_id = requestId }); } catch { }
                });
            }
            Interlocked.Decrement(ref worker.ActiveConnections);
            worker.PendingStreams.TryRemove(requestId, out _);
            channel.Writer.TryComplete();
        }
    }

    public async Task<JsonElement> ChatWithToolsRemoteAsync(
        ConnectedWorker worker,
        string model,
        List<ChatMessage> messages,
        JsonElement tools,
        CancellationToken ct = default)
    {
        var requestId = Guid.NewGuid().ToString("N");
        var tcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        worker.PendingToolCalls[requestId] = tcs;

        Interlocked.Increment(ref worker.ActiveConnections);
        Interlocked.Increment(ref worker.TotalRequestsServed);

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(180));
        using var reg = timeoutCts.Token.Register(() =>
        {
            _ = Task.Run(async () =>
            {
                try { await worker.SendJsonAsync(new { type = "cancel", request_id = requestId }); } catch { }
            });
            tcs.TrySetCanceled(timeoutCts.Token);
        });

        try
        {
            await worker.SendJsonAsync(new
            {
                type = "chat_with_tools",
                request_id = requestId,
                model,
                messages = messages.Select(m => new { role = m.Role, content = m.Content, images = m.Images }),
                tools
            }, ct);

            var rawResult = await tcs.Task;
            using var doc = JsonDocument.Parse(rawResult);
            var root = doc.RootElement;
            var type = root.TryGetProperty("type", out var tEl) ? tEl.GetString() : "";

            if (type == "tool_response" && root.TryGetProperty("content", out var contentEl))
                return contentEl.Clone();
            if (type == "error")
                throw new InvalidOperationException(root.TryGetProperty("content", out var errEl) ? errEl.GetString() : "Worker tool error");

            throw new InvalidOperationException($"Unexpected response type '{type}' from grid worker.");
        }
        finally
        {
            Interlocked.Decrement(ref worker.ActiveConnections);
            worker.PendingToolCalls.TryRemove(requestId, out _);
        }
    }
}
