using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using AshServer.Agent;
using AshServer.AI;
using AshServer.Auth;
using AshServer.Data;
using AshServer.Mcp;
using AshServer.Models;
using AshServer.Personality;
using AshServer.Plugins;

namespace AshServer.Chat;

/// <summary>
/// Handles raw WebSocket connections for chat.
/// Protocol matches the Python ash-server frontend exactly.
/// </summary>
public class ChatHandler
{
    private static readonly TimeSpan CacheTtl = TimeSpan.FromHours(2);
    private const int MaxHistoryMessages = 40;

    private readonly Database _db;
    private readonly BackendManager _backends;
    private readonly PersonalityLoader _personality;
    private readonly IConfiguration _config;
    private readonly PluginManager _plugins;
    private readonly McpManager    _mcp;
    private readonly IMemoryCache  _convCache;
    private readonly ILogger<ChatHandler> _log;
    private readonly RagService _rag;
    private readonly HavenDiffusionService? _diffusion;
    private readonly HavenHmbService? _hmb;
    private readonly AgyCliSubsystem? _agy;
    private readonly SmartAutoRouter? _autoRouter;
    private const int MaxWsPayloadBytes = 20 * 1024 * 1024; // 20 MB cap (supports up to 4 base64 vision images safely)
    private sealed record ActiveSocketEntry(int UserId, SemaphoreSlim SendLock);
    private readonly ConcurrentDictionary<WebSocket, ActiveSocketEntry> _activeSockets = new();

    private static readonly Regex WindowsPathRegex = new(
        @"(?<![A-Za-z0-9_])[A-Za-z]:[\\/][^\s""'<>|]{2,}",
        RegexOptions.Compiled);

    private static readonly Regex GgufFilenameRegex = new(
        @"\b[A-Za-z0-9_.\-]+\.gguf\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex LocalInspectIntentRegex = new(
        @"\b(inspect|read|check|compare|diff|open|look\s+at|look\s+inside|list|browse|scan|examine|show\s+me)\b[^\n]{0,55}\b(gguf|local\s+files?|folder|directory|hard\s+drive|file\s*system|your\s+headers?|your\s+math|your\s+own\s+model|model\s+files?|weights|tensors?)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static bool ShouldAutoEnableLocalAgent(string? prompt)
    {
        if (string.IsNullOrWhiteSpace(prompt)) return false;
        return WindowsPathRegex.IsMatch(prompt)
            || GgufFilenameRegex.IsMatch(prompt)
            || LocalInspectIntentRegex.IsMatch(prompt);
    }

    public ChatHandler(Database db, BackendManager backends, PersonalityLoader personality,
        IConfiguration config, PluginManager plugins, McpManager mcp, IMemoryCache convCache,
        ILogger<ChatHandler> log, RagService rag,
        HavenDiffusionService? diffusion = null, HavenHmbService? hmb = null,
        AgyCliSubsystem? agy = null, SmartAutoRouter? autoRouter = null)
    {
        _db = db;
        _backends = backends;
        _personality = personality;
        _config = config;
        _plugins = plugins;
        _mcp = mcp;
        _convCache = convCache;
        _log = log;
        _rag = rag;
        _diffusion = diffusion;
        _hmb = hmb;
        _agy = agy;
        _autoRouter = autoRouter;

        if (_agy != null)
        {
            _agy.CatalogChanged += diff => _ = BroadcastAsync(new
            {
                type = "models_updated",
                source = "agy_cli",
                added = diff.Added,
                removed = diff.Removed,
                catalog_version = diff.CatalogVersion,
                total_models = diff.TotalModels,
                reason = diff.Reason
            });
        }
    }

    public Task BroadcastNotificationAsync(object payload) => BroadcastAsync(payload);

    public async Task<int> SendToUserAsync(int userId, object payload)
    {
        if (userId <= 0) return 0;
        var targets = _activeSockets.ToArray()
            .Where(kv => kv.Value.UserId == userId && kv.Key.State == WebSocketState.Open)
            .ToArray();
        if (targets.Length == 0) return 0;

        int sent = 0;
        var tasks = targets.Select(async kv =>
        {
            try
            {
                using var sendCts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                await SendJsonLocked(kv.Key, kv.Value.SendLock, payload, sendCts.Token);
                Interlocked.Increment(ref sent);
            }
            catch { }
        });
        await Task.WhenAll(tasks);
        return sent;
    }

    public int CountOpenSockets(int? userId = null) =>
        _activeSockets.Count(kv =>
            kv.Key.State == WebSocketState.Open &&
            (!userId.HasValue || kv.Value.UserId == userId.Value));

    private async Task BroadcastAsync(object payload)
    {
        var targets = _activeSockets.ToArray()
            .Where(kv => kv.Key.State == WebSocketState.Open)
            .ToArray();
        if (targets.Length == 0) return;

        var tasks = targets.Select(async kv =>
        {
            try
            {
                using var sendCts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                await SendJsonLocked(kv.Key, kv.Value.SendLock, payload, sendCts.Token);
            }
            catch { }
        });
        await Task.WhenAll(tasks);
    }

    public async Task Handle(HttpContext context, WebSocket ws, int userId, string username, bool isAdmin = false, HashSet<string>? permissions = null)
    {
        string? conversationId = null;
        var appStopping = context.RequestServices.GetService<Microsoft.Extensions.Hosting.IHostApplicationLifetime>()?.ApplicationStopping ?? CancellationToken.None;
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted, appStopping);

        // Permission helper — admins bypass all checks; deny-by-default when permissions unknown
        bool HasPerm(string perm) => isAdmin || (permissions?.Contains(perm) ?? false);

        var sendLock = new SemaphoreSlim(1, 1);
        _activeSockets[ws] = new ActiveSocketEntry(userId, sendLock);

        try
        {
            // Gate: api_access — if user has no chat access, reject immediately
            if (!HasPerm(AshServer.Auth.Permissions.ApiAccess))
            {
                await SendJsonLocked(ws, sendLock, new { type = "error", content = "Your account does not have chat access. Contact an administrator." }, cts.Token);
                await ws.CloseAsync(WebSocketCloseStatus.PolicyViolation, "forbidden", cts.Token);
                return;
            }

            await SendJsonLocked(ws, sendLock, new { type = "auth_ok", user = username }, cts.Token);
            _agy?.NotifyActivity("ws_connect");

            var buf = new byte[64 * 1024];
            while (ws.State == WebSocketState.Open)
            {
                using var ms = new MemoryStream();
                WebSocketReceiveResult result;
                bool messageTooBig = false;
                do
                {
                    result = await ws.ReceiveAsync(buf, cts.Token);
                    if (result.MessageType == WebSocketMessageType.Close) return;
                    if (ms.Length + result.Count > MaxWsPayloadBytes)
                    {
                        messageTooBig = true;
                        break;
                    }
                    ms.Write(buf, 0, result.Count);
                } while (!result.EndOfMessage);

                if (messageTooBig)
                {
                    await sendLock.WaitAsync(CancellationToken.None);
                    try
                    {
                        if (ws.State == WebSocketState.Open)
                            await ws.CloseAsync(WebSocketCloseStatus.MessageTooBig, "Payload exceeds 20 MB limit", CancellationToken.None);
                    }
                    catch { }
                    finally { sendLock.Release(); }
                    return;
                }

                JsonDocument doc;
                try { doc = JsonDocument.Parse(ms.ToArray()); }
                catch { continue; }

                using (doc)
                {
                    var root = doc.RootElement;
                    if (root.ValueKind != JsonValueKind.Object) continue;

                    var userMessage = "";
                    if (root.TryGetProperty("content", out var c) && c.ValueKind == JsonValueKind.String)
                        userMessage = c.GetString()?.Trim() ?? "";
                    else if (root.TryGetProperty("message", out var mg) && mg.ValueKind == JsonValueKind.String)
                        userMessage = mg.GetString()?.Trim() ?? "";
                    var modelId = (root.TryGetProperty("model", out var m) && m.ValueKind == JsonValueKind.String ? m.GetString() : null) ?? _config["DefaultModel"] ?? "";
                    var effort = root.TryGetProperty("effort", out var ef) && ef.ValueKind == JsonValueKind.String ? ef.GetString()?.Trim() : null;

                    // Gate: agent_mode
                    var agentMode = root.TryGetProperty("agent_mode", out var am) && am.ValueKind == JsonValueKind.True;
                    if (agentMode && !HasPerm(AshServer.Auth.Permissions.AgentMode))
                    {
                        agentMode = false;
                        await SendJsonLocked(ws, sendLock, new { type = "warning", content = "Agent mode is not available for your account." }, cts.Token);
                    }

                    // Images: base64 strings for vision models
                    List<string>? images = null;
                    if (root.TryGetProperty("images", out var imgsEl) && imgsEl.ValueKind == JsonValueKind.Array)
                    {
                        images = imgsEl.EnumerateArray()
                            .Where(i => i.ValueKind == JsonValueKind.String)
                            .Select(i => i.GetString()).Where(s => !string.IsNullOrEmpty(s))
                            .Select(s => s!).ToList();
                        if (images.Count == 0) images = null;
                    }

                    if (root.TryGetProperty("new_conversation", out var nc) && nc.ValueKind == JsonValueKind.True)
                    {
                        conversationId = null;
                    }
                    else if (root.TryGetProperty("conversation_id", out var cid))
                    {
                        var reqId = cid.ValueKind == JsonValueKind.String ? cid.GetString() : null;
                        if (string.IsNullOrEmpty(reqId))
                        {
                            conversationId = null;
                        }
                        else if (reqId != conversationId)
                        {
                            var conv = await _db.GetConversation(reqId, userId);
                            if (conv != null)
                            {
                                conversationId = reqId;
                                if (!_convCache.TryGetValue(conversationId, out List<ChatMessage>? _))
                                    await LoadConvToCache(conversationId);
                            }
                        }
                    }

                    if (string.IsNullOrEmpty(userMessage))
                    {
                        if (images is { Count: > 0 })
                            userMessage = "Analyze this image.";
                        else
                            continue;
                    }

                    // Quick inline /remind & /reminders commands right from Web UI & Android chat
                    if (userMessage.Equals("/reminders", StringComparison.OrdinalIgnoreCase) ||
                        userMessage.StartsWith("/remind", StringComparison.OrdinalIgnoreCase))
                    {
                        try
                        {
                            string reply;
                            if (userMessage.Equals("/reminders", StringComparison.OrdinalIgnoreCase))
                            {
                                var pending = await _db.GetPendingReminders(isAdmin ? null : userId);
                                reply = pending.Count == 0
                                    ? "⏰ No pending reminders. Create one with `/remind in 30m check training` or `/remind at 08:30 morning sync`."
                                    : "**⏰ Pending Reminders**\n" + string.Join("\n", pending.Select(r =>
                                        $"- **#{r.Id}** — {r.Message} _(due {r.DueAtUtc.ToLocalTime():MMM d, h:mm tt}{(r.IntervalSeconds > 0 ? ", recurring" : "")})_")) +
                                      "\n\nCancel with `/remind cancel <id>`.";
                            }
                            else
                            {
                                var arg = userMessage.Length > 7 ? userMessage[7..].Trim() : "";
                                if (arg.StartsWith("cancel ", StringComparison.OrdinalIgnoreCase) &&
                                    int.TryParse(arg[7..].Trim().TrimStart('#'), out var cancelId))
                                {
                                    var removed = await _db.CancelReminder(cancelId, isAdmin ? null : userId);
                                    reply = removed ? $"✅ Cancelled reminder #{cancelId}." : $"❌ Reminder #{cancelId} not found.";
                                }
                                else
                                {
                                    var spec = AshServer.Service.ReminderSchedulerService.ParseReminderCommand(userMessage);
                                    if (spec is null)
                                    {
                                        reply = "Usage: `/remind in 30m check build`, `/remind at 08:30 standup`, or `/remind every 6h check vitals`.";
                                    }
                                    else
                                    {
                                        var linkedWa = userId > 0 ? await _db.GetExternalIdForUser(userId, "whatsapp") : null;
                                        var created = await _db.CreateReminder(userId, "all", linkedWa ?? "", spec.Message, spec.DueAtUtc, spec.IntervalSeconds);
                                        reply = $"⏰ Reminder **#{created.Id}** scheduled {spec.HumanSummary}: _{created.Message}_ (delivers to Web UI & WhatsApp if enabled).";
                                    }
                                }
                            }
                            await SendJsonLocked(ws, sendLock, new { type = "token", content = reply }, cts.Token);
                            await SendJsonLocked(ws, sendLock, new { type = "done" }, cts.Token);
                        }
                        catch (Exception ex)
                        {
                            _log.LogWarning(ex, "[chat] Inline reminder command failed");
                            await SendJsonLocked(ws, sendLock, new { type = "error", content = "Could not process reminder command." }, cts.Token);
                        }
                        continue;
                    }

                    if (conversationId == null)
                    {
                        conversationId = await _db.CreateConversation(userId);
                        _convCache.Set(conversationId, new List<ChatMessage>(), CacheTtl);
                        await SendJsonLocked(ws, sendLock, new { type = "conversation_id", content = conversationId }, cts.Token);
                    }

                    try
                    {
                        await _db.AddMessage(conversationId, "user", userMessage);
                    }
                    catch (Microsoft.Data.Sqlite.SqliteException ex) when (ex.SqliteErrorCode == 19)
                    {
                        // Conversation was deleted mid-session — evict old cache entry, create a fresh one and retry
                        var oldId = conversationId;
                        _convCache.Remove(oldId);
                        conversationId = await _db.CreateConversation(userId);
                        _convCache.Set(conversationId, new List<ChatMessage>(), CacheTtl);
                        await SendJsonLocked(ws, sendLock, new { type = "conversation_id", content = conversationId }, cts.Token);
                        await _db.AddMessage(conversationId, "user", userMessage);
                    }

                    var history = _convCache.GetOrCreate(conversationId, e =>
                    {
                        e.SlidingExpiration = CacheTtl;
                        return new List<ChatMessage>();
                    })!;
                    int conversationChars;
                    lock (history)
                    {
                        history.Add(new ChatMessage("user", userMessage, images));
                        if (history.Count > MaxHistoryMessages)
                            history.RemoveRange(0, history.Count - MaxHistoryMessages);
                        conversationChars = history.Sum(m => m.Content?.Length ?? 0);
                    }

                    await SendJsonLocked(ws, sendLock, new { type = "typing", content = true }, cts.Token);

                    // Smart Local-First + On-Demand Frontier Auto-Routing
                    var effectiveModelId = modelId;
                    var effectiveEffort = effort;
                    var effectivePrompt = userMessage;
                    var hasImages = images is { Count: > 0 };
                    AutoRouteDecision? activeAutoRoute = null;
                    if (_autoRouter != null && SmartAutoRouter.IsAutoModel(modelId))
                    {
                        activeAutoRoute = await _autoRouter.RouteAsync(
                            userMessage,
                            hasImages,
                            isAdmin,
                            permissions ?? [],
                            cts.Token,
                            conversationChars);
                        effectiveModelId = activeAutoRoute.TargetModelId;
                        if (string.IsNullOrWhiteSpace(effectiveEffort) && !string.IsNullOrWhiteSpace(activeAutoRoute.Effort))
                            effectiveEffort = activeAutoRoute.Effort;
                        effectivePrompt = activeAutoRoute.CleanPrompt;
                        await SendJsonLocked(ws, sendLock, new
                        {
                            type = "route_info",
                            engine = activeAutoRoute.EngineLabel,
                            target_model = activeAutoRoute.TargetModelId,
                            reason = activeAutoRoute.Reason,
                            is_agy = activeAutoRoute.IsAgy,
                            is_grid = activeAutoRoute.IsGrid
                        }, cts.Token);
                    }

                    // Smart Admin Auto-Agent promotion: when an admin references a local file path,
                    // .gguf model, or local header inspection in regular chat, automatically activate
                    // Agent Mode for this turn so Haven can invoke inspect_gguf / read_local_file / list_local_dir.
                    if (!agentMode &&
                        isAdmin &&
                        HasPerm(AshServer.Auth.Permissions.AgentMode) &&
                        !BackendManager.IsAgyModel(effectiveModelId) &&
                        ShouldAutoEnableLocalAgent(effectivePrompt))
                    {
                        agentMode = true;
                        _log.LogInformation("[chat] Auto-enabled local Agent Mode for admin {User} (local file/GGUF reference detected)", username);
                    }

                    // Live runtime self-awareness + Shared 64-bit HMB Memory Auto-Recall across all channels
                    var systemPrompt = _personality.GetSystemPrompt(username);
                    var runtimeBlock = await BuildRuntimeContextBlockAsync(effectiveModelId, isAdmin, agentMode, cts.Token);
                    if (!string.IsNullOrWhiteSpace(runtimeBlock))
                        systemPrompt = $"{systemPrompt}\n\n{runtimeBlock}";

                    if (_hmb != null && _config.GetValue("HavenStack:HmbAutoRecall", true))
                    {
                        var recallBlock = await _hmb.BuildRecallPromptBlockAsync(effectivePrompt, 4, cts.Token);
                        if (!string.IsNullOrWhiteSpace(recallBlock))
                            systemPrompt = $"{systemPrompt}\n\n{recallBlock}";
                    }

                    var messages = new List<ChatMessage> { new("system", systemPrompt) };
                    // Don't pass images on history replay — only the current message
                    lock (history)
                    {
                        for (int i = 0; i < history.Count; i++)
                        {
                            var h = history[i];
                            if (i == history.Count - 1 && effectivePrompt != userMessage)
                                messages.Add(new ChatMessage(h.Role, effectivePrompt, h.Images));
                            else
                                messages.Add(h);
                        }
                    }

                    var responseText = "";
                    var localFirstTokenTimeoutSec = Math.Clamp(_config.GetValue("AutoRouter:LocalFirstTokenTimeoutSeconds", 60), 10, 300);
                    try
                    {
                        bool attemptedFailover = false;
                        bool emittedAnyOutput = false;

                        while (true)
                        {
                            // When Auto routes to a local engine (and is not /local-locked), enforce a first-token
                            // deadline so slow CPU prefill or hung local loads fail over cleanly instead of stalling for 5+ min.
                            bool useFirstTokenDeadline = activeAutoRoute != null
                                && !activeAutoRoute.IsAgy
                                && !activeAutoRoute.IsGrid
                                && !activeAutoRoute.IsCloud
                                && !attemptedFailover
                                && !string.Equals(activeAutoRoute.Reason, "explicit_local_prefix", StringComparison.OrdinalIgnoreCase);

                            using var turnCts = CancellationTokenSource.CreateLinkedTokenSource(cts.Token);
                            if (useFirstTokenDeadline)
                                turnCts.CancelAfter(TimeSpan.FromSeconds(localFirstTokenTimeoutSec));

                            void MarkOutputEmitted()
                            {
                                if (!emittedAnyOutput)
                                {
                                    emittedAnyOutput = true;
                                    if (useFirstTokenDeadline)
                                    {
                                        try { turnCts.CancelAfter(Timeout.InfiniteTimeSpan); } catch { }
                                    }
                                }
                            }

                            try
                            {
                                if (BackendManager.IsAgyModel(effectiveModelId))
                                {
                                    if (_agy?.IsActive != true)
                                        throw new InvalidOperationException("Antigravity CLI (agy) subsystem is not active on this server.");
                                    if (_agy.AdminOnly && !isAdmin && !HasPerm(AshServer.Auth.Permissions.AgyAccess))
                                        throw new InvalidOperationException("Antigravity CLI (agy) models require Administrator privileges or the 'agy_access' permission.");

                                    int agyToolIter = 0;
                                    await foreach (var evt in _agy.StreamTurnAsync(conversationId, effectiveModelId, messages, effectiveEffort, interactiveApprovals: true, ownerUserId: userId, ownerIsAdmin: isAdmin, turnCts.Token).WithCancellation(turnCts.Token))
                                    {
                                        if (evt.Kind == "delta" && !string.IsNullOrEmpty(evt.Text))
                                        {
                                            MarkOutputEmitted();
                                            responseText += evt.Text;
                                            await SendJsonLocked(ws, sendLock, new { type = "token", content = evt.Text }, cts.Token);
                                        }
                                        else if (evt.Kind == "warning" && !string.IsNullOrEmpty(evt.Text))
                                        {
                                            await SendJsonLocked(ws, sendLock, new { type = "warning", content = evt.Text }, cts.Token);
                                        }
                                        else if (evt.Kind == "tool_call" && !string.IsNullOrEmpty(evt.ToolName))
                                        {
                                            MarkOutputEmitted();
                                            await SendJsonLocked(ws, sendLock, new { type = "agent_tool_call", tool = $"agy:{evt.ToolName}", args = evt.ToolArgs ?? "", iteration = ++agyToolIter }, cts.Token);
                                        }
                                        else if (evt.Kind == "permission_request" && evt.Permission != null)
                                        {
                                            MarkOutputEmitted();
                                            var pr = evt.Permission;
                                            await SendJsonLocked(ws, sendLock, new
                                            {
                                                type = "agy_permission_request",
                                                approval_id = pr.ApprovalId,
                                                tool_name = pr.ToolName,
                                                kind = pr.Kind,
                                                title = pr.Title,
                                                path = pr.Path,
                                                diff_old = pr.DiffOld,
                                                diff_new = pr.DiffNew,
                                                args = pr.ArgsJson,
                                                suggested_rule = AgyPolicyBuilder.SuggestRuleForRequest(pr),
                                                options = pr.Options.Select(o => new { option_id = o.OptionId, name = o.Name, kind = o.Kind }).ToList()
                                            }, cts.Token);
                                        }
                                        else if (evt.Kind == "permission_resolved" && evt.Permission != null)
                                        {
                                            await SendJsonLocked(ws, sendLock, new
                                            {
                                                type = "agy_permission_resolved",
                                                approval_id = evt.Permission.ApprovalId,
                                                decision = evt.Text,
                                                option_id = evt.ToolArgs
                                            }, cts.Token);
                                        }
                                        else if (evt.Kind == "error")
                                        {
                                            throw new InvalidOperationException(evt.Text);
                                        }
                                    }
                                }
                                else if (agentMode)
                                {
                                    var (backend, modelName) = await _backends.Resolve(effectiveModelId);
                                    var runner = new AgentRunner(
                                        backend,
                                        modelName,
                                        _plugins,
                                        _mcp,
                                        _rag,
                                        diffusion: _diffusion,
                                        hmb: _hmb,
                                        ownerUserId: userId > 0 ? userId : null,
                                        isAdmin: isAdmin);
                                    await foreach (var evt in runner.Run(messages, turnCts.Token).WithCancellation(turnCts.Token))
                                    {
                                        switch (evt.Type)
                                        {
                                            case "stream_token":
                                                MarkOutputEmitted();
                                                responseText += evt.Content ?? "";
                                                await SendJsonLocked(ws, sendLock, new { type = "token", content = evt.Content }, cts.Token);
                                                break;
                                            case "tool_call":
                                                MarkOutputEmitted();
                                                await SendJsonLocked(ws, sendLock, new { type = "agent_tool_call", tool = evt.ToolName, args = evt.ToolArgs, iteration = evt.Iteration }, cts.Token);
                                                break;
                                            case "tool_result":
                                                MarkOutputEmitted();
                                                await SendJsonLocked(ws, sendLock, new { type = "agent_tool_result", tool = evt.ToolName, result = evt.ToolResult, iteration = evt.Iteration }, cts.Token);
                                                break;
                                            case "final":
                                                // responseText already accumulated from stream_token events
                                                break;
                                            case "error":
                                                if (!emittedAnyOutput && activeAutoRoute != null && !attemptedFailover)
                                                    throw new InvalidOperationException(evt.Content ?? "Local agent backend failed.");
                                                await SendJsonLocked(ws, sendLock, new { type = "error", content = evt.Content }, cts.Token);
                                                break;
                                        }
                                    }
                                }
                                else
                                {
                                    await foreach (var token in _backends.StreamChat(effectiveModelId, messages, turnCts.Token).WithCancellation(turnCts.Token))
                                    {
                                        MarkOutputEmitted();
                                        responseText += token;
                                        await SendJsonLocked(ws, sendLock, new { type = "token", content = token }, cts.Token);
                                    }
                                }

                                break;
                            }
                            catch (Exception ex) when (!cts.Token.IsCancellationRequested && activeAutoRoute != null && !attemptedFailover && !emittedAnyOutput)
                            {
                                attemptedFailover = true;
                                var failover = await _autoRouter!.ResolveFailoverAsync(
                                    activeAutoRoute,
                                    hasImages,
                                    isAdmin,
                                    permissions ?? [],
                                    cts.Token);
                                if (failover == null)
                                    throw;

                                var timedOut = ex is OperationCanceledException;
                                _log.LogWarning(ex,
                                    "[auto-router] Primary route '{Engine}' ({Model}) {FailureKind} before output; failing over to '{FallbackEngine}' ({FallbackModel})",
                                    activeAutoRoute.EngineLabel, activeAutoRoute.TargetModelId, timedOut ? "timed out" : "failed", failover.EngineLabel, failover.TargetModelId);

                                await SendJsonLocked(ws, sendLock, new
                                {
                                    type = "warning",
                                    content = timedOut
                                        ? $"⚡ {activeAutoRoute.EngineLabel} took too long to respond — failing over to {failover.EngineLabel}."
                                        : $"⚡ {activeAutoRoute.EngineLabel} unavailable — failing over to {failover.EngineLabel}."
                                }, cts.Token);

                                activeAutoRoute = failover;
                                effectiveModelId = failover.TargetModelId;
                                effectiveEffort = !string.IsNullOrWhiteSpace(effort) ? effort : failover.Effort;

                                await SendJsonLocked(ws, sendLock, new
                                {
                                    type = "route_info",
                                    engine = failover.EngineLabel,
                                    target_model = failover.TargetModelId,
                                    reason = failover.Reason,
                                    is_agy = failover.IsAgy,
                                    is_grid = failover.IsGrid
                                }, cts.Token);
                            }
                        }

                        await SendJsonLocked(ws, sendLock, new { type = "typing", content = false }, cts.Token);
                        await SendJsonLocked(ws, sendLock, new { type = "done" }, cts.Token);

                        if (!string.IsNullOrEmpty(responseText))
                        {
                            // Autonomically commit any [REMEMBER: ...] tags to shared 64-bit HMB vault (admins only)
                            if (_hmb != null && isAdmin && _config.GetValue("HavenStack:HmbAutoRecall", true))
                            {
                                var textCopy = responseText;
                                _ = Task.Run(async () =>
                                {
                                    try { await _hmb.CommitRememberTagsAsync(textCopy); }
                                    catch (Exception ex) { _log.LogDebug(ex, "[hmb] Background remember tag commit failed"); }
                                });
                            }

                            await _db.AddMessage(conversationId, "assistant", responseText);
                            lock (history) { history.Add(new ChatMessage("assistant", responseText)); }
                        }
                    }
                    catch (OperationCanceledException) when (cts.Token.IsCancellationRequested) { break; }
                    catch (OperationCanceledException ex)
                    {
                        // Backend HTTP timeout (TaskCanceledException) while WebSocket is still alive — never silently drop the socket!
                        _log.LogWarning(ex, "[chat] Backend request timed out for user {User} on model {Model}", username, effectiveModelId);
                        await SendJsonLocked(ws, sendLock, new { type = "error", content = $"Backend timed out waiting for '{effectiveModelId}'. Try a shorter chat or select AGY Frontier for long conversations." }, cts.Token);
                        await SendJsonLocked(ws, sendLock, new { type = "typing", content = false }, cts.Token);
                    }
                    catch (InvalidOperationException ex)
                    {
                        // Configuration errors (e.g. no backend configured) — surface the message directly.
                        _log.LogWarning("[chat] Configuration error for user {User}: {Message}", username, ex.Message);
                        await SendJsonLocked(ws, sendLock, new { type = "error", content = ex.Message }, cts.Token);
                        await SendJsonLocked(ws, sendLock, new { type = "typing", content = false }, cts.Token);
                    }
                    catch (Exception ex)
                    {
                        _log.LogError(ex, "[chat] Error processing message for user {User}", username);
                        await SendJsonLocked(ws, sendLock, new { type = "error", content = "An error occurred while processing your message." }, cts.Token);
                        await SendJsonLocked(ws, sendLock, new { type = "typing", content = false }, cts.Token);
                    }
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (WebSocketException) { }
        catch (IOException) { }
        finally
        {
            _activeSockets.TryRemove(ws, out _);
            if (ws.State == WebSocketState.Open || ws.State == WebSocketState.CloseReceived)
            {
                try
                {
                    await sendLock.WaitAsync(TimeSpan.FromMilliseconds(500));
                    try
                    {
                        if (ws.State == WebSocketState.Open || ws.State == WebSocketState.CloseReceived)
                        {
                            using var closeCts = new CancellationTokenSource(TimeSpan.FromMilliseconds(500));
                            await ws.CloseOutputAsync(
                                appStopping.IsCancellationRequested ? WebSocketCloseStatus.EndpointUnavailable : WebSocketCloseStatus.NormalClosure,
                                appStopping.IsCancellationRequested ? "Server shutting down" : "bye",
                                closeCts.Token);
                        }
                    }
                    finally { sendLock.Release(); }
                }
                catch { }
            }
            sendLock.Dispose();
        }
    }

    private async Task<string?> BuildRuntimeContextBlockAsync(
        string effectiveModelId,
        bool isAdmin,
        bool agentMode,
        CancellationToken ct)
    {
        if (BackendManager.IsAgyModel(effectiveModelId))
            return null;

        try
        {
            using var resolveCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            resolveCts.CancelAfter(TimeSpan.FromSeconds(3));
            var (backend, modelName) = await _backends.Resolve(effectiveModelId, resolveCts.Token);

            var sb = new StringBuilder();
            var hostName = Environment.MachineName;

            if (backend is HavenCppBackend havenCpp)
            {
                var info = await havenCpp.ProbeRuntimeInfoAsync(resolveCts.Token);
                var engineName = info?.Engine ?? "haven-cpp";
                var hwBackend = info?.HardwareBackend ?? "local";
                var visionStr = info?.VisionEnabled == true ? "Enabled" : "Disabled";
                var activeModelLabel = !string.IsNullOrWhiteSpace(info?.ActiveModelId) ? info!.ActiveModelId! : modelName;
                var fileCandidate = !string.IsNullOrWhiteSpace(info?.ActiveModelFilename) ? info!.ActiveModelFilename : activeModelLabel;

                sb.AppendLine("[Live Sovereign Runtime Context]");
                sb.AppendLine($"- Deployment: 100% LOCAL on host machine '{hostName}' via Haven Server (haven-server-cs) -> {engineName} ({havenCpp.BaseUrl}).");
                sb.AppendLine("- IMPORTANT: You are running locally on the user's own machine right alongside their local model files. You are NOT running on remote Google servers or a cloud API. Never claim to be hosted remotely.");
                sb.AppendLine($"- Compute Backend: {hwBackend} | Native Vision: {visionStr} | Active Loaded Model: {activeModelLabel}");

                var ggufPath = GgufInspector.FindModelFile(fileCandidate)
                    ?? GgufInspector.FindModelFile(modelName);
                if (ggufPath != null)
                {
                    try
                    {
                        sb.AppendLine(GgufInspector.FormatCompactSelfAwarenessBlock(ggufPath));
                    }
                    catch (Exception ex)
                    {
                        _log.LogDebug(ex, "[chat] Could not inspect active GGUF header at {Path}", ggufPath);
                    }
                }

                if (isAdmin)
                {
                    sb.AppendLine(agentMode
                        ? "- Admin Local Tools Active: inspect_gguf (inspect/diff binary .gguf headers, custom math/RoPE/SWA/KV tags, and tensor quantizations), read_local_file (read local files/code), list_local_dir (browse local folders). Use these tools directly whenever asked about local files or models."
                        : "- Admin Local Access: Your own loaded GGUF header specs are already injected above. When the user references another local file path or .gguf file, Haven Server automatically activates local inspection tools for that turn.");
                }
                return sb.ToString().TrimEnd();
            }

            bool isLocalBackend = backend is OllamaBackend ||
                (backend is OpenAiCompatBackend oai && !BackendManager.IsCloudBackend("openai_compat", oai.BaseUrl));

            if (isLocalBackend)
            {
                var endpoint = backend is OllamaBackend ol ? ol.BaseUrl : ((OpenAiCompatBackend)backend).BaseUrl;
                var engineLabel = backend is OllamaBackend ? "Ollama (Local)" : "Local OpenAI-Compatible Engine";
                sb.AppendLine("[Live Sovereign Runtime Context]");
                sb.AppendLine($"- Deployment: 100% LOCAL on host machine '{hostName}' via Haven Server (haven-server-cs) -> {engineLabel} ({endpoint}).");
                sb.AppendLine("- IMPORTANT: You are running locally on the user's own hardware, NOT on remote cloud servers.");
                sb.AppendLine($"- Active Model: {modelName}");

                var ggufPath = GgufInspector.FindModelFile(modelName);
                if (ggufPath != null)
                {
                    try { sb.AppendLine(GgufInspector.FormatCompactSelfAwarenessBlock(ggufPath)); }
                    catch { }
                }

                if (isAdmin && agentMode)
                    sb.AppendLine("- Admin Local Tools Active: inspect_gguf, read_local_file, list_local_dir. Use them directly for local file or GGUF inspection requests.");

                return sb.ToString().TrimEnd();
            }

            if (isAdmin && agentMode)
            {
                sb.AppendLine("[Haven Server Local Tools Context]");
                sb.AppendLine($"- Connected to Haven Server (haven-server-cs) on host machine '{hostName}' with Admin Local Tools enabled: inspect_gguf, read_local_file, list_local_dir.");
                return sb.ToString().TrimEnd();
            }
        }
        catch (Exception ex)
        {
            _log.LogDebug(ex, "[chat] Runtime context probe skipped for model {Model}", effectiveModelId);
        }
        return null;
    }

    private async Task LoadConvToCache(string conversationId)
    {
        var msgs = await _db.GetMessages(conversationId);
        var history = msgs
            .Select(m => new ChatMessage(m.Role, m.Content))
            .TakeLast(MaxHistoryMessages)
            .ToList();
        _convCache.Set(conversationId, history, CacheTtl);
    }

    private static async Task SendJsonLocked(WebSocket ws, SemaphoreSlim sendLock, object data, CancellationToken ct = default)
    {
        await sendLock.WaitAsync(ct);
        try
        {
            await SendJson(ws, data, ct);
        }
        finally
        {
            sendLock.Release();
        }
    }

    internal static async Task SendJson(WebSocket ws, object data, CancellationToken ct = default)
    {
        var json = JsonSerializer.Serialize(data, new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase
        });
        var bytes = Encoding.UTF8.GetBytes(json);
        if (ws.State == WebSocketState.Open)
            await ws.SendAsync(bytes, WebSocketMessageType.Text, true, ct);
    }
}
