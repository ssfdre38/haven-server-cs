using System.Collections.Concurrent;
using AshServer.Agent;
using AshServer.AI;
using AshServer.Data;
using AshServer.Mcp;
using AshServer.Models;
using AshServer.Personality;
using AshServer.Plugins;

namespace AshServer.Chat.Discord;

/// <summary>
/// Routes a Discord message through the AI pipeline and returns a full response string.
/// Unlike ChatHandler (which streams over WebSocket), this collects all tokens into
/// a single string suitable for posting back to a Discord channel.
/// </summary>
public class DiscordMessageRouter
{
    private const int MaxHistoryMessages = 20;

    private readonly Database          _db;
    private readonly BackendManager    _backends;
    private readonly PersonalityLoader _personality;
    private readonly IConfiguration    _config;
    private readonly PluginManager     _plugins;
    private readonly McpManager        _mcp;
    private readonly RagService?       _rag;
    private readonly HavenDiffusionService? _diffusion;
    private readonly HavenHmbService?       _hmb;
    private readonly AgyCliSubsystem?       _agy;
    private readonly SmartAutoRouter?       _autoRouter;

    // In-memory conversation history cache: conversationId → messages
    private readonly ConcurrentDictionary<string, List<ChatMessage>> _cache = new();

    public DiscordMessageRouter(Database db, BackendManager backends, PersonalityLoader personality,
        IConfiguration config, PluginManager plugins, McpManager mcp,
        RagService? rag = null, HavenDiffusionService? diffusion = null, HavenHmbService? hmb = null,
        AgyCliSubsystem? agy = null, SmartAutoRouter? autoRouter = null)
    {
        _db          = db;
        _backends    = backends;
        _personality = personality;
        _config      = config;
        _plugins     = plugins;
        _mcp         = mcp;
        _rag         = rag;
        _diffusion   = diffusion;
        _hmb         = hmb;
        _agy         = agy;
        _autoRouter  = autoRouter;
    }

    /// <summary>
    /// Route a single Discord message through the AI pipeline.
    /// </summary>
    /// <param name="userId">ash-server user ID (0 for unlinked-but-allowed users)</param>
    /// <param name="username">Display name to pass to the personality system</param>
    /// <param name="isAdmin">Whether the user bypasses all permission checks</param>
    /// <param name="permissions">User's resolved permission set</param>
    /// <param name="message">The user's message text</param>
    /// <param name="conversationId">DB conversation ID for this (channel, user) pair</param>
    /// <param name="agentEnabled">Whether the channel allows agent/tool-calling mode</param>
    /// <param name="maxTurns">Max agent loop iterations (from channel config)</param>
    public async Task<string> RouteAsync(
        int    userId,
        string username,
        bool   isAdmin,
        HashSet<string> permissions,
        string message,
        string conversationId,
        bool   agentEnabled,
        int    maxTurns,
        CancellationToken ct = default,
        string? modelOverride = null,
        List<string>? images = null,
        List<string>? toolAllowlist = null)
    {
        bool HasPerm(string p) => isAdmin || permissions.Contains(p);

        // Load history — warm from DB if cache is cold (synchronized check)
        var history = _cache.GetOrAdd(conversationId, _ => []);
        bool isEmpty;
        lock (history) { isEmpty = history.Count == 0; }
        if (isEmpty)
        {
            var dbMsgs = await _db.GetMessages(conversationId);
            lock (history)
            {
                if (history.Count == 0)
                    history.AddRange(dbMsgs
                        .Select(m => new ChatMessage(m.Role, m.Content))
                        .TakeLast(MaxHistoryMessages));
            }
        }

        // Persist + cache the user message (store text in DB; attach images only for this turn)
        await _db.AddMessage(conversationId, "user", message);
        lock (history)
        {
            history.Add(new ChatMessage("user", message));
            if (history.Count > MaxHistoryMessages)
                history.RemoveRange(0, history.Count - MaxHistoryMessages);
        }

        var requestedModelId = !string.IsNullOrWhiteSpace(modelOverride) ? modelOverride.Trim() : (_config["DefaultModel"] ?? "");
        var modelId          = requestedModelId;
        string? autoEffort   = null;
        var effectiveMessage = message;

        if (_autoRouter != null && SmartAutoRouter.IsAutoModel(requestedModelId))
        {
            var route = await _autoRouter.RouteAsync(message, images is { Count: > 0 }, isAdmin, permissions, ct);
            modelId = route.TargetModelId;
            autoEffort = route.Effort;
            effectiveMessage = route.CleanPrompt;
        }

        // Build message list for the AI with automatic shared 64-bit HMB memory recall
        var systemPrompt = _personality.GetSystemPrompt(username);
        if (_hmb != null && _config.GetValue("HavenStack:HmbAutoRecall", true))
        {
            var recallBlock = await _hmb.BuildRecallPromptBlockAsync(effectiveMessage, 4, ct);
            if (!string.IsNullOrWhiteSpace(recallBlock))
                systemPrompt = $"{systemPrompt}\n\n{recallBlock}";
        }

        var aiMessages = new List<ChatMessage> { new("system", systemPrompt) };
        lock (history)
        {
            for (int i = 0; i < history.Count; i++)
            {
                var h = history[i];
                if (i == history.Count - 1)
                    aiMessages.Add(new ChatMessage(h.Role, effectiveMessage, images is { Count: > 0 } ? images : null));
                else
                    aiMessages.Add(h);
            }
        }

        var responseText = "";
        var useAgent     = agentEnabled && HasPerm(AshServer.Auth.Permissions.AgentMode);

        try
        {
            if (BackendManager.IsAgyModel(modelId))
            {
                if (_agy?.IsActive != true)
                    throw new InvalidOperationException("Antigravity CLI (agy) subsystem is not active on this server.");
                if (_agy.AdminOnly && !isAdmin && !HasPerm(AshServer.Auth.Permissions.AgyAccess))
                    throw new InvalidOperationException("Antigravity CLI (agy) models require Administrator privileges or the 'agy_access' permission.");

                await foreach (var evt in _agy.StreamTurnAsync(
                    conversationId,
                    modelId,
                    aiMessages,
                    autoEffort,
                    interactiveApprovals: false,
                    ownerUserId: userId,
                    ownerIsAdmin: isAdmin,
                    ct: ct).WithCancellation(ct))
                {
                    if (evt.Kind == "delta" && !string.IsNullOrEmpty(evt.Text))
                        responseText += evt.Text;
                    else if (evt.Kind == "error")
                        throw new InvalidOperationException(evt.Text);
                }
            }
            else if (useAgent)
            {
                var (backend, modelName) = await _backends.Resolve(modelId);
                var runner = new AgentRunner(
                    backend,
                    modelName,
                    _plugins,
                    _mcp,
                    _rag,
                    maxIterations: maxTurns,
                    diffusion: _diffusion,
                    hmb: _hmb,
                    toolAllowlist: toolAllowlist,
                    ownerUserId: userId > 0 ? userId : null,
                    isAdmin: isAdmin);
                await foreach (var evt in runner.Run(aiMessages).WithCancellation(ct))
                {
                    switch (evt.Type)
                    {
                        case "stream_token":
                            responseText += evt.Content ?? "";
                            break;
                        case "final":
                            if (!string.IsNullOrEmpty(evt.Content))
                                responseText = evt.Content;
                            break;
                        case "error":
                            throw new InvalidOperationException(evt.Content ?? "Agent execution failed.");
                    }
                }
            }
            else
            {
                await foreach (var token in _backends.StreamChat(modelId, aiMessages).WithCancellation(ct))
                    responseText += token;
            }
        }
        catch (OperationCanceledException) { throw; }

        // Commit any [REMEMBER: ...] anchors into shared 64-bit HMB vault and clean tags for chat output (admins only for global vault writes)
        if (!string.IsNullOrEmpty(responseText) && _hmb != null && isAdmin && _config.GetValue("HavenStack:HmbAutoRecall", true))
        {
            var (cleaned, _) = await _hmb.CommitRememberTagsAsync(responseText, ct);
            if (!string.IsNullOrWhiteSpace(cleaned))
                responseText = cleaned;
        }

        // Persist + cache the assistant reply
        if (!string.IsNullOrEmpty(responseText))
        {
            await _db.AddMessage(conversationId, "assistant", responseText);
            lock (history)
            {
                history.Add(new ChatMessage("assistant", responseText));
                if (history.Count > MaxHistoryMessages)
                    history.RemoveRange(0, history.Count - MaxHistoryMessages);
            }
        }

        return string.IsNullOrWhiteSpace(responseText) ? "_(no response)_" : responseText;
    }

    /// <summary>
    /// Evict cached history for a conversation (e.g. after a reset command).
    /// </summary>
    public void InvalidateHistory(string conversationId) =>
        _cache.TryRemove(conversationId, out _);
}
