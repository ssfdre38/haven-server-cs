using System.Collections.Concurrent;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using AshServer.AI;
using AshServer.Auth;
using AshServer.Chat.Discord;
using AshServer.Data;
using AshServer.Middleware;
using AshServer.Service;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace AshServer.Chat.WhatsApp;

public sealed record WhatsAppIncomingMessage(
    string MessageId,
    string SenderPhone,
    string ChatId,
    string? SenderName,
    string Text,
    bool IsGroup,
    string Source, // "cloud_api" | "bridge"
    string? MediaId = null,
    string? MediaMimeType = null,
    string? ImageBase64 = null,
    string? AudioMediaId = null,
    string? AudioBase64 = null,
    string? AudioMimeType = null
);

public sealed record WhatsAppReplyResult(
    bool Handled,
    bool Ignored,
    string? ReplyText = null,
    string? ImageBase64 = null,
    string? ImageMimeType = null,
    string? ImageCaption = null,
    string? AudioBase64 = null,
    string? AudioMimeType = null,
    string? Reason = null
);

/// <summary>
/// Dual-mode WhatsApp connector for haven-server-cs:
///   1. Official Meta WhatsApp Cloud API (GET/POST /whatsapp/webhook, Graph API replies &amp; media)
///   2. Self-Hosted QR Linked-Device Bridge (POST /whatsapp/bridge/webhook — Haven QR bridge, WAHA, Evolution API)
/// Integrates directly with IdentityResolver, PromptGuard, ExternalRateLimiter, DiscordMessageRouter
/// (local haven-cpp, AGY CLI, Ollama, AgentRunner), and HavenDiffusionService (/imagine).
/// </summary>
public sealed class WhatsAppBot : IHostedService
{
    private const int MaxDedupEntries = 2000;
    private const int MaxInboundImageBytes = 10 * 1024 * 1024;
    private static readonly Regex NonDigitsRegex = new(@"\D+", RegexOptions.Compiled);

    private readonly IConfiguration _config;
    private readonly ILogger<WhatsAppBot> _log;
    private readonly DiscordMessageRouter _router;
    private readonly Database _db;
    private readonly ExternalRateLimiter _rateLimiter;
    private readonly PromptGuard _guard;
    private readonly HttpClient _http;
    private readonly IdentityResolver _identityResolver;
    private readonly BackendManager _backends;
    private readonly HavenDiffusionService? _diffusion;
    private readonly VoiceService? _voice;
    private readonly WhatsAppBridgeSupervisor? _bridgeSupervisor;

    // chatKey -> DB conversationId
    private readonly ConcurrentDictionary<string, string> _conversations = new(StringComparer.Ordinal);
    // chatKey -> per-chat model override (e.g. "agy:gemini-4-neon")
    private readonly ConcurrentDictionary<string, string> _modelOverrides = new(StringComparer.Ordinal);
    // Bounded inbound message deduplication cache (prevents Meta webhook retry / bridge reconnect duplicates)
    private readonly ConcurrentDictionary<string, byte> _seenMessageIds = new(StringComparer.Ordinal);
    private readonly ConcurrentQueue<string> _seenOrder = new();

    private readonly object _configReloadLock = new();
    private long _messagesReceived;
    private long _messagesReplied;
    private DateTimeOffset _lastMessageUtc = DateTimeOffset.MinValue;
    private volatile string? _lastError;

    // Live configuration state (hot-reloadable without server restart)
    public bool Enabled { get; private set; }
    public string Mode { get; private set; } = "cloud_api"; // "cloud_api" | "bridge" | "both"
    public string PhoneNumberId { get; private set; } = "";
    public string AccessToken { get; private set; } = "";
    public string VerifyToken { get; private set; } = "";
    public string AppSecret { get; private set; } = "";
    public string ApiVersion { get; private set; } = "v22.0";
    public string BridgeUrl { get; private set; } = "";
    public string BridgeSecret { get; private set; } = "";
    public string BridgeApiKey { get; private set; } = "";
    public string BridgeFlavor { get; private set; } = "auto"; // "auto" | "haven" | "waha" | "evolution"
    public string BridgeInstance { get; private set; } = "default";
    public bool AllowGroups { get; private set; }
    public string GroupTriggerPrefix { get; private set; } = "!haven";
    public string DefaultModelOverride { get; private set; } = "";
    public HashSet<string> AllowedNumbers { get; private set; } = new(StringComparer.Ordinal);

    public bool IsCloudApiConfigured => !string.IsNullOrWhiteSpace(PhoneNumberId) && !string.IsNullOrWhiteSpace(AccessToken);
    public bool IsBridgeConfigured => !string.IsNullOrWhiteSpace(BridgeUrl) || !string.IsNullOrWhiteSpace(BridgeSecret);
    public bool AcceptsCloudApi => Enabled && (Mode == "cloud_api" || Mode == "both");
    public bool AcceptsBridge => Enabled && (Mode == "bridge" || Mode == "both");

    public WhatsAppBot(
        IConfiguration config,
        ILogger<WhatsAppBot> log,
        DiscordMessageRouter router,
        Database db,
        ExternalRateLimiter rateLimiter,
        PromptGuard guard,
        IHttpClientFactory httpFactory,
        IdentityResolver identityResolver,
        BackendManager backends,
        HavenDiffusionService? diffusion = null,
        VoiceService? voice = null,
        WhatsAppBridgeSupervisor? bridgeSupervisor = null)
    {
        _config = config;
        _log = log;
        _router = router;
        _db = db;
        _rateLimiter = rateLimiter;
        _guard = guard;
        _http = httpFactory.CreateClient("whatsapp");
        _http.Timeout = TimeSpan.FromSeconds(45);
        _identityResolver = identityResolver;
        _backends = backends;
        _diffusion = diffusion;
        _voice = voice;
        _bridgeSupervisor = bridgeSupervisor;
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        ReloadConfig();
        if (!Enabled)
        {
            _log.LogInformation("[whatsapp] Disabled — enable ThirdPartyChat:WhatsApp in Admin UI or config.json");
            return Task.CompletedTask;
        }

        _log.LogInformation(
            "[whatsapp] Ready (mode={Mode}, cloud_api={Cloud}, bridge={Bridge}, allowlist={AllowCount}, groups={Groups})",
            Mode, IsCloudApiConfigured, IsBridgeConfigured, AllowedNumbers.Count, AllowGroups);
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        _log.LogInformation("[whatsapp] Stopped");
        return Task.CompletedTask;
    }

    /// <summary>
    /// Reloads WhatsApp settings immediately from config.json (if present) falling back to IConfiguration.
    /// </summary>
    public void ReloadConfig()
    {
        lock (_configReloadLock)
        {
            ReloadConfigInternal();
        }
    }

    private void ReloadConfigInternal()
    {
        JsonObject? fileSection = null;
        try
        {
            var cfgPath = Path.Combine(AppContext.BaseDirectory, "config.json");
            if (File.Exists(cfgPath))
            {
                var root = JsonNode.Parse(File.ReadAllText(cfgPath)) as JsonObject;
                fileSection = root?["ThirdPartyChat"]?["WhatsApp"] as JsonObject;
            }
        }
        catch { }

        string ReadStr(string key, string fallback = "")
        {
            if (fileSection != null && fileSection.TryGetPropertyValue(key, out var node) && node != null)
            {
                try { return node.GetValue<string>()?.Trim() ?? fallback; } catch { }
            }
            return _config[$"ThirdPartyChat:WhatsApp:{key}"]?.Trim() ?? fallback;
        }

        bool ReadBool(string key, bool fallback = false)
        {
            if (fileSection != null && fileSection.TryGetPropertyValue(key, out var node) && node != null)
            {
                try { return node.GetValue<bool>(); } catch { }
            }
            return _config.GetValue($"ThirdPartyChat:WhatsApp:{key}", fallback);
        }

        Enabled = ReadBool("Enabled", false);
        var mode = ReadStr("Mode", "cloud_api").ToLowerInvariant();
        Mode = mode is "cloud_api" or "bridge" or "both" ? mode : "cloud_api";
        PhoneNumberId = ReadStr("PhoneNumberId");
        AccessToken = ReadStr("AccessToken");
        VerifyToken = ReadStr("VerifyToken");
        AppSecret = ReadStr("AppSecret");
        ApiVersion = ReadStr("ApiVersion", "v22.0");
        if (string.IsNullOrWhiteSpace(ApiVersion)) ApiVersion = "v22.0";

        BridgeUrl = ReadStr("BridgeUrl").TrimEnd('/');
        BridgeSecret = ReadStr("BridgeSecret");
        BridgeApiKey = ReadStr("BridgeApiKey");
        var flavor = ReadStr("BridgeFlavor", "auto").ToLowerInvariant();
        BridgeFlavor = flavor is "auto" or "haven" or "waha" or "evolution" ? flavor : "auto";
        BridgeInstance = ReadStr("BridgeInstance", "default");
        if (string.IsNullOrWhiteSpace(BridgeInstance)) BridgeInstance = "default";

        AllowGroups = ReadBool("AllowGroups", false);
        GroupTriggerPrefix = ReadStr("GroupTriggerPrefix", "!haven");
        if (string.IsNullOrWhiteSpace(GroupTriggerPrefix)) GroupTriggerPrefix = "!haven";
        DefaultModelOverride = ReadStr("DefaultModel");

        var allowed = new HashSet<string>(StringComparer.Ordinal);
        var rawList = ReadStr("AllowedNumbers");
        if (!string.IsNullOrWhiteSpace(rawList))
        {
            foreach (var part in rawList.Split([',', ';', '\n', '\r', ' '], StringSplitOptions.RemoveEmptyEntries))
            {
                var norm = NormalizePhone(part);
                if (!string.IsNullOrEmpty(norm)) allowed.Add(norm);
            }
        }
        else if (fileSection != null && fileSection["AllowedNumbers"] is JsonArray arr)
        {
            foreach (var item in arr)
            {
                var norm = NormalizePhone(item?.GetValue<string>());
                if (!string.IsNullOrEmpty(norm)) allowed.Add(norm);
            }
        }
        else
        {
            foreach (var child in _config.GetSection("ThirdPartyChat:WhatsApp:AllowedNumbers").GetChildren())
            {
                var norm = NormalizePhone(child.Value);
                if (!string.IsNullOrEmpty(norm)) allowed.Add(norm);
            }
        }
        AllowedNumbers = allowed;
    }

    public static string NormalizePhone(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";
        var beforeAt = raw.Split('@')[0];
        var beforeColon = beforeAt.Split(':')[0];
        return NonDigitsRegex.Replace(beforeColon, "");
    }

    public bool VerifyWebhookChallenge(string? mode, string? token)
    {
        if (!string.Equals(mode, "subscribe", StringComparison.Ordinal)) return false;
        if (string.IsNullOrWhiteSpace(VerifyToken) || string.IsNullOrWhiteSpace(token)) return false;
        return FixedTimeEqualsUtf8(VerifyToken, token);
    }

    /// <summary>Verifies Meta's X-Hub-Signature-256: sha256=&lt;hex&gt; header. Fails CLOSED if AppSecret is not configured.</summary>
    public bool VerifyCloudApiSignature(string rawBody, string? signatureHeader) =>
        VerifyCloudApiSignature(AppSecret, rawBody, signatureHeader);

    public static bool VerifyCloudApiSignature(string? appSecret, string rawBody, string? signatureHeader)
    {
        if (string.IsNullOrWhiteSpace(appSecret)) return false;
        if (string.IsNullOrWhiteSpace(signatureHeader)) return false;
        if (!signatureHeader.StartsWith("sha256=", StringComparison.OrdinalIgnoreCase)) return false;

        using var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(appSecret));
        var hash = hmac.ComputeHash(Encoding.UTF8.GetBytes(rawBody));
        var expected = "sha256=" + Convert.ToHexString(hash).ToLowerInvariant();
        return FixedTimeEqualsUtf8(expected, signatureHeader.Trim().ToLowerInvariant());
    }

    /// <summary>Verifies shared secret header on /whatsapp/bridge/webhook. Fails CLOSED if BridgeSecret is not configured.</summary>
    public bool VerifyBridgeSecret(string? providedSecret) =>
        VerifyBridgeSecret(BridgeSecret, providedSecret);

    public static bool VerifyBridgeSecret(string? bridgeSecret, string? providedSecret)
    {
        if (string.IsNullOrWhiteSpace(bridgeSecret)) return false;
        if (string.IsNullOrWhiteSpace(providedSecret)) return false;
        var clean = providedSecret.Trim();
        if (clean.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
            clean = clean[7..].Trim();
        return FixedTimeEqualsUtf8(bridgeSecret, clean);
    }

    private static bool FixedTimeEqualsUtf8(string a, string b)
    {
        var ba = Encoding.UTF8.GetBytes(a);
        var bb = Encoding.UTF8.GetBytes(b);
        return ba.Length == bb.Length && CryptographicOperations.FixedTimeEquals(ba, bb);
    }

    private bool TryMarkMessageSeen(string messageId)
    {
        if (string.IsNullOrWhiteSpace(messageId)) return true;
        if (!_seenMessageIds.TryAdd(messageId, 1)) return false;

        _seenOrder.Enqueue(messageId);
        while (_seenOrder.Count > MaxDedupEntries && _seenOrder.TryDequeue(out var oldest))
        {
            _seenMessageIds.TryRemove(oldest, out _);
        }
        return true;
    }

    /// <summary>
    /// Core inbound handler shared by Official Meta Cloud API and QR Linked-Device Bridges.
    /// When sendReplyAsync=true, automatically dispatches text/image replies via Cloud API or BridgeUrl.
    /// Always returns WhatsAppReplyResult so synchronous bridges can reply inline too.
    /// </summary>
    public async Task<WhatsAppReplyResult> HandleIncomingAsync(
        WhatsAppIncomingMessage msg,
        bool sendReply = true,
        CancellationToken ct = default)
    {
        var phone = NormalizePhone(msg.SenderPhone);
        if (string.IsNullOrEmpty(phone))
            return new WhatsAppReplyResult(false, true, Reason: "missing_sender");

        if (!TryMarkMessageSeen(msg.MessageId))
        {
            _log.LogDebug("[whatsapp] Deduplicated repeated message {Id}", msg.MessageId);
            return new WhatsAppReplyResult(false, true, Reason: "duplicate");
        }

        // Enforce optional phone allowlist (essential when linking a personal WhatsApp number)
        if (AllowedNumbers.Count > 0 && !AllowedNumbers.Contains(phone))
        {
            _log.LogDebug("[whatsapp] Ignored message from non-allowlisted number {Phone}", phone);
            return new WhatsAppReplyResult(false, true, Reason: "not_allowlisted");
        }

        var text = msg.Text?.Trim() ?? "";

        // Group chat policy: ignore unless AllowGroups=true and triggered by prefix/command
        if (msg.IsGroup)
        {
            if (!AllowGroups)
                return new WhatsAppReplyResult(false, true, Reason: "groups_disabled");

            var triggered = false;
            foreach (var prefix in new[] { GroupTriggerPrefix, "@haven", "/ask", "/imagine", "/remind", "/reminders", "/new", "/reset", "/model", "/help", "/link" })
            {
                if (!string.IsNullOrWhiteSpace(prefix) && text.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                {
                    triggered = true;
                    if (prefix.Equals(GroupTriggerPrefix, StringComparison.OrdinalIgnoreCase) ||
                        prefix.Equals("@haven", StringComparison.OrdinalIgnoreCase) ||
                        prefix.Equals("/ask", StringComparison.OrdinalIgnoreCase))
                    {
                        text = text[prefix.Length..].Trim();
                    }
                    break;
                }
            }
            if (!triggered)
                return new WhatsAppReplyResult(false, true, Reason: "group_no_trigger");
        }

        bool hasAudioInput = !string.IsNullOrWhiteSpace(msg.AudioBase64) || !string.IsNullOrWhiteSpace(msg.AudioMediaId);
        if (string.IsNullOrWhiteSpace(text) && string.IsNullOrWhiteSpace(msg.MediaId) && string.IsNullOrWhiteSpace(msg.ImageBase64) && !hasAudioInput)
            return new WhatsAppReplyResult(false, true, Reason: "empty");

        Interlocked.Increment(ref _messagesReceived);
        _lastMessageUtc = DateTimeOffset.UtcNow;

        var rateLimitKey = $"whatsapp:{phone}";
        var chatId = string.IsNullOrWhiteSpace(msg.ChatId) ? phone : msg.ChatId.Trim();
        var convKey = $"whatsapp:{chatId}";

        try
        {
            if (!_rateLimiter.TryAcquire(rateLimitKey))
            {
                var wait = (int)_rateLimiter.SecondsUntilReset(rateLimitKey);
                return await EmitTextReplyAsync(msg, $"⏱ Slow down — try again in {wait}s.", sendReply, ct);
            }

            // Mark read on Cloud API (best effort)
            if (sendReply && msg.Source == "cloud_api" && IsCloudApiConfigured && !string.IsNullOrWhiteSpace(msg.MessageId))
                _ = MarkCloudApiReadAsync(msg.MessageId);

            // Built-in /link <CODE> command works BEFORE identity resolution so users can pair smoothly
            if (text.StartsWith("/link ", StringComparison.OrdinalIgnoreCase))
            {
                var code = text[6..].Trim().ToUpperInvariant();
                var consumed = await _db.ConsumeLinkCode(code);
                if (consumed is null)
                    return await EmitTextReplyAsync(msg, "❌ Invalid, expired, or already-used link code. Generate a new code in Haven → Account Link (provider: whatsapp).", sendReply, ct);

                var (linkedUserId, provider) = consumed.Value;
                if (!provider.Equals("whatsapp", StringComparison.OrdinalIgnoreCase))
                    return await EmitTextReplyAsync(msg, $"❌ That code was generated for '{provider}', not WhatsApp.", sendReply, ct);

                await _db.AddIdentity(linkedUserId, "whatsapp", phone, msg.SenderName ?? phone);
                var linkedUser = await _db.GetUserById(linkedUserId);
                return await EmitTextReplyAsync(msg, $"✅ WhatsApp number +{phone} is now linked to Haven account *{linkedUser?.Username ?? $"user#{linkedUserId}"}*!", sendReply, ct);
            }

            if (text.Equals("/help", StringComparison.OrdinalIgnoreCase) || text.Equals("!help", StringComparison.OrdinalIgnoreCase))
            {
                var help =
                    "*Haven AI — WhatsApp Commands*\n" +
                    "• Send any text, photo, or voice note to chat\n" +
                    "• `/new` — start a fresh conversation\n" +
                    "• `/model` — list available models (`auto` = local-first + frontier)\n" +
                    "• `/model <id>` — switch model (e.g. `/model auto` or `/model agy:gemini-4-neon`)\n" +
                    "• `/imagine <prompt>` — generate an image via Haven Diffusion\n" +
                    "• `/remind in 30m <text>` / `/remind at 08:00 <text>` / `/remind every 6h <text>`\n" +
                    "• `/reminders` — list or cancel active reminders\n" +
                    "• `/link <code>` — link your WhatsApp number to your Haven account";
                return await EmitTextReplyAsync(msg, help, sendReply, ct);
            }

            // PromptGuard screening
            if (!string.IsNullOrEmpty(text))
            {
                var guard = _guard.Check(text, rateLimitKey);
                if (!guard.Safe)
                {
                    _log.LogWarning("[whatsapp] Prompt blocked from {Id}: {Reason}", rateLimitKey, guard.Reason);
                    return await EmitTextReplyAsync(msg, "⚠️ That message was blocked by safety filters.", sendReply, ct);
                }
            }

            // Resolve identity via IdentityResolver (provider="whatsapp", channel=chatId, externalId=phone)
            var identity = await _identityResolver.ResolveAsync("whatsapp", chatId, phone, msg.SenderName ?? phone, ct);
            bool isAdmin = false;
            int effectiveUserId = identity.UserId ?? 0;
            string effectiveUsername = identity.Username ?? msg.SenderName ?? $"+{phone}";
            HashSet<string> permissions;
            bool agentAllowed = identity.AgentAllowed;
            int maxTurns = identity.MaxTurns;

            if (identity.IsAllowed)
            {
                permissions = new HashSet<string>(identity.Permissions);
                if (identity.UserId.HasValue)
                {
                    var u = await _db.GetUserById(identity.UserId.Value);
                    isAdmin = u?.IsAdmin ?? false;
                }
            }
            else if (AllowedNumbers.Count > 0 && AllowedNumbers.Contains(phone))
            {
                // Explicitly allowlisted personal WhatsApp number — grant standard chat access even before /link
                permissions = new HashSet<string> { Permissions.ApiAccess };
                agentAllowed = false;
                maxTurns = 3;
            }
            else
            {
                return await EmitTextReplyAsync(
                    msg,
                    $"🔒 {identity.DenyReason}\n\nTip: Ask an admin to add your number to WhatsApp Allowed Numbers, or run `/link <CODE>` from Haven.",
                    sendReply,
                    ct);
            }

            if (!isAdmin && !permissions.Contains(Permissions.ApiAccess))
                return await EmitTextReplyAsync(msg, "🔒 Your account does not have chat access.", sendReply, ct);

            // Conversation reset command
            if (text.Equals("/new", StringComparison.OrdinalIgnoreCase) || text.Equals("/reset", StringComparison.OrdinalIgnoreCase))
            {
                if (_conversations.TryRemove(convKey, out var oldConv))
                    _router.InvalidateHistory(oldConv);
                var freshId = await _db.CreateConversation(effectiveUserId, $"WhatsApp: {effectiveUsername}");
                await _db.CreateExternalConversation("whatsapp", convKey, freshId);
                _conversations[convKey] = freshId;
                return await EmitTextReplyAsync(msg, "✨ Started a fresh conversation thread.", sendReply, ct);
            }

            // Model list / switch command
            if (text.Equals("/model", StringComparison.OrdinalIgnoreCase) || text.StartsWith("/model ", StringComparison.OrdinalIgnoreCase))
            {
                var arg = text.Length > 6 ? text[6..].Trim() : "";
                if (string.IsNullOrEmpty(arg))
                {
                    var all = await _backends.ListAllModels(perBackendTimeoutMs: 2500);
                    var current = _modelOverrides.TryGetValue(convKey, out var ov) ? ov : (string.IsNullOrEmpty(DefaultModelOverride) ? (_config["DefaultModel"] ?? "default") : DefaultModelOverride);
                    var lines = all.Take(12).Select(m => $"• `{m.Id}` — {m.Name}").ToList();
                    var reply = $"*Active model:* `{current}`\n\n*Available models:*\n" +
                                (lines.Count > 0 ? string.Join("\n", lines) : "_(none detected)_") +
                                "\n\nSwitch with `/model <id>` or `/model default`.";
                    return await EmitTextReplyAsync(msg, reply, sendReply, ct);
                }

                if (arg.Equals("default", StringComparison.OrdinalIgnoreCase) || arg.Equals("reset", StringComparison.OrdinalIgnoreCase))
                {
                    _modelOverrides.TryRemove(convKey, out _);
                    return await EmitTextReplyAsync(msg, "✅ Reset to default server model.", sendReply, ct);
                }

                _modelOverrides[convKey] = arg;
                return await EmitTextReplyAsync(msg, $"✅ Switched this chat to model `{arg}`.", sendReply, ct);
            }

            // Reminder commands (/remind, /reminders)
            if (text.Equals("/reminders", StringComparison.OrdinalIgnoreCase))
            {
                var pending = await _db.GetPendingReminders(effectiveUserId > 0 ? effectiveUserId : null, phone);
                if (pending.Count == 0)
                    return await EmitTextReplyAsync(msg, "⏰ You have no pending reminders.\nCreate one with `/remind in 30m check training`.", sendReply, ct);
                var lines = pending.Select(r =>
                    $"• *#{r.Id}* — {r.Message} _(due {r.DueAtUtc.ToLocalTime():MMM d, h:mm tt}{(r.IntervalSeconds > 0 ? ", recurring" : "")})_");
                return await EmitTextReplyAsync(msg, "*⏰ Active Reminders*\n" + string.Join("\n", lines) + "\n\nCancel with `/remind cancel <id>`.", sendReply, ct);
            }

            if (text.StartsWith("/remind", StringComparison.OrdinalIgnoreCase))
            {
                var arg = text.Length > 7 ? text[7..].Trim() : "";
                if (arg.StartsWith("cancel ", StringComparison.OrdinalIgnoreCase) &&
                    int.TryParse(arg[7..].Trim().TrimStart('#'), out var cancelId))
                {
                    int? scopeUid = isAdmin ? null : (effectiveUserId > 0 ? effectiveUserId : null);
                    string? scopeTarget = !isAdmin && effectiveUserId <= 0 ? phone : null;
                    var removed = await _db.CancelReminder(cancelId, scopeUid, scopeTarget);
                    return await EmitTextReplyAsync(msg, removed ? $"✅ Cancelled reminder #{cancelId}." : $"❌ Reminder #{cancelId} not found.", sendReply, ct);
                }

                var spec = ReminderSchedulerService.ParseReminderCommand(text);
                if (spec is null)
                    return await EmitTextReplyAsync(msg, "Usage:\n• `/remind in 30m check Diffusion-Forge`\n• `/remind at 08:30 morning status`\n• `/remind every 6h check server vitals`", sendReply, ct);

                var created = await _db.CreateReminder(effectiveUserId, "whatsapp", phone, spec.Message, spec.DueAtUtc, spec.IntervalSeconds);
                return await EmitTextReplyAsync(msg, $"⏰ Reminder *#{created.Id}* set {spec.HumanSummary}:\n_{created.Message}_", sendReply, ct);
            }

            // Inbound WhatsApp voice note -> transcribe locally via VoiceService
            if (hasAudioInput && string.IsNullOrWhiteSpace(text))
            {
                if (_voice is null)
                    return await EmitTextReplyAsync(msg, "🎙️ Voice service is not initialized on this server.", sendReply, ct);

                byte[]? audioBytes = null;
                string audioMime = msg.AudioMimeType ?? "audio/ogg";
                if (!string.IsNullOrWhiteSpace(msg.AudioBase64))
                {
                    var rawB64 = msg.AudioBase64;
                    var comma = rawB64.IndexOf("base64,", StringComparison.OrdinalIgnoreCase);
                    if (comma >= 0) rawB64 = rawB64[(comma + 7)..];
                    audioBytes = Convert.FromBase64String(rawB64);
                }
                else if (!string.IsNullOrWhiteSpace(msg.AudioMediaId) && msg.Source == "cloud_api" && IsCloudApiConfigured)
                {
                    var dl = await DownloadCloudApiMediaBytesAsync(msg.AudioMediaId, ct);
                    audioBytes = dl.Bytes;
                    if (!string.IsNullOrWhiteSpace(dl.MimeType)) audioMime = dl.MimeType;
                }

                if (audioBytes == null || audioBytes.Length == 0)
                    return await EmitTextReplyAsync(msg, "⚠️ Could not download voice note audio.", sendReply, ct);

                var stt = await _voice.TranscribeAsync(audioBytes, audioMime, ct);
                if (!stt.Ok || string.IsNullOrWhiteSpace(stt.Text))
                    return await EmitTextReplyAsync(msg, $"🎙️ Could not transcribe voice note locally: {stt.Error ?? "no local STT model configured"}.", sendReply, ct);

                text = stt.Text;
            }

            // Image generation command via Haven Diffusion
            if (text.StartsWith("/imagine ", StringComparison.OrdinalIgnoreCase))
            {
                var prompt = text[9..].Trim();
                if (string.IsNullOrWhiteSpace(prompt))
                    return await EmitTextReplyAsync(msg, "Usage: `/imagine a cyberpunk lighthouse at sunset`", sendReply, ct);

                if (_diffusion is null)
                    return await EmitTextReplyAsync(msg, "⚠️ Haven Diffusion is not available on this server.", sendReply, ct);

                return await HandleImagineCommandAsync(msg, prompt, sendReply, ct);
            }

            // Stage inbound photo (if any) for vision / AGY models
            List<string>? images = null;
            if (!string.IsNullOrWhiteSpace(msg.ImageBase64))
            {
                images = [msg.ImageBase64];
            }
            else if (!string.IsNullOrWhiteSpace(msg.MediaId) && msg.Source == "cloud_api" && IsCloudApiConfigured)
            {
                var downloaded = await DownloadCloudApiMediaAsDataUriAsync(msg.MediaId, msg.MediaMimeType, ct);
                if (!string.IsNullOrEmpty(downloaded))
                    images = [downloaded];
            }

            var promptText = string.IsNullOrWhiteSpace(text) ? "Describe this image." : text;
            var conversationId = await GetOrCreateConversationId(convKey, effectiveUsername, effectiveUserId);

            var modelOverride = _modelOverrides.TryGetValue(convKey, out var perChat)
                ? perChat
                : (!string.IsNullOrWhiteSpace(DefaultModelOverride) ? DefaultModelOverride : null);

            var response = await _router.RouteAsync(
                userId: effectiveUserId,
                username: effectiveUsername,
                isAdmin: isAdmin,
                permissions: permissions,
                message: promptText,
                conversationId: conversationId,
                agentEnabled: agentAllowed,
                maxTurns: maxTurns,
                ct: ct,
                modelOverride: modelOverride,
                images: images,
                toolAllowlist: identity.ToolAllowlist);

            if (string.IsNullOrWhiteSpace(response)) response = "…";

            // If user sent a voice note and local TTS is available, synthesize an OGG/Opus voice reply too!
            if (hasAudioInput && _voice is { HasLocalTts: true })
            {
                var tts = await _voice.SynthesizeAsync(response, preferOpusOgg: true, ct);
                if (tts.Ok && tts.AudioBytes is { Length: > 0 })
                {
                    var audioB64 = Convert.ToBase64String(tts.AudioBytes);
                    if (sendReply)
                    {
                        if (msg.Source == "cloud_api" && IsCloudApiConfigured)
                        {
                            foreach (var chunk in SplitMessage(response, 4000))
                                await SendCloudApiTextAsync(msg.SenderPhone, chunk, ct);
                            await SendCloudApiAudioAsync(msg.SenderPhone, tts.AudioBytes, tts.MimeType, ct);
                        }
                        else if (msg.Source == "bridge" && !string.IsNullOrWhiteSpace(BridgeUrl))
                        {
                            foreach (var chunk in SplitMessage(response, 4000))
                                await SendBridgeReplyAsync(msg.ChatId, msg.SenderPhone, chunk, msg.MessageId, null, null, ct);
                        }
                    }
                    Interlocked.Increment(ref _messagesReplied);
                    return new WhatsAppReplyResult(true, false, ReplyText: response, AudioBase64: audioB64, AudioMimeType: tts.MimeType);
                }
            }

            return await EmitTextReplyAsync(msg, response, sendReply, ct);
        }
        catch (OperationCanceledException)
        {
            return new WhatsAppReplyResult(false, true, Reason: "cancelled");
        }
        catch (Exception ex)
        {
            _lastError = ex.Message;
            _log.LogError(ex, "[whatsapp] Error handling message from {Id}", rateLimitKey);
            return await EmitTextReplyAsync(msg, $"⚠️ {ex.Message}", sendReply, ct);
        }
    }

    private async Task<WhatsAppReplyResult> HandleImagineCommandAsync(
        WhatsAppIncomingMessage msg,
        string prompt,
        bool sendReply,
        CancellationToken ct)
    {
        try
        {
            var reqJson = JsonSerializer.Serialize(new
            {
                prompt,
                width = 512,
                height = 512,
                steps = 20,
                response_format = "b64_json"
            });
            using var reqDoc = JsonDocument.Parse(reqJson);
            var (status, raw) = await _diffusion!.GenerateRawAsync(reqDoc.RootElement, useNanoBanana: false, ct);
            if (status is < 200 or >= 300)
                return await EmitTextReplyAsync(msg, $"⚠️ Image generation failed (HTTP {status}). Ensure haven-diffusion is running with a checkpoint loaded.", sendReply, ct);

            using var respDoc = JsonDocument.Parse(raw);
            string? b64 = null;
            if (respDoc.RootElement.TryGetProperty("data", out var dataArr) && dataArr.ValueKind == JsonValueKind.Array && dataArr.GetArrayLength() > 0)
            {
                var first = dataArr[0];
                if (first.TryGetProperty("b64_json", out var b64El) && b64El.ValueKind == JsonValueKind.String)
                    b64 = b64El.GetString();
                else if (first.TryGetProperty("url", out var urlEl) && urlEl.ValueKind == JsonValueKind.String)
                {
                    var fname = Path.GetFileName(urlEl.GetString() ?? "");
                    if (!string.IsNullOrWhiteSpace(fname))
                    {
                        var (bytes, _) = await _diffusion.GetGalleryImageAsync(fname, ct);
                        if (bytes is { Length: > 0 }) b64 = Convert.ToBase64String(bytes);
                    }
                }
            }

            if (string.IsNullOrWhiteSpace(b64))
                return await EmitTextReplyAsync(msg, "⚠️ Image generated, but could not retrieve image bytes.", sendReply, ct);

            var caption = $"🎨 {prompt}";
            if (sendReply)
            {
                if (msg.Source == "cloud_api" && IsCloudApiConfigured)
                    await SendCloudApiImageAsync(msg.SenderPhone, Convert.FromBase64String(b64), "image/png", caption, ct);
                else if (msg.Source == "bridge" && !string.IsNullOrWhiteSpace(BridgeUrl))
                    await SendBridgeReplyAsync(msg.ChatId, msg.SenderPhone, caption, msg.MessageId, b64, "image/png", ct);
            }

            Interlocked.Increment(ref _messagesReplied);
            return new WhatsAppReplyResult(true, false, ReplyText: caption, ImageBase64: b64, ImageMimeType: "image/png", ImageCaption: caption);
        }
        catch (Exception ex)
        {
            _lastError = ex.Message;
            return await EmitTextReplyAsync(msg, $"⚠️ Imagine error: {ex.Message}", sendReply, ct);
        }
    }

    private async Task<WhatsAppReplyResult> EmitTextReplyAsync(
        WhatsAppIncomingMessage msg,
        string text,
        bool sendReply,
        CancellationToken ct)
    {
        bool allSent = true;
        if (sendReply)
        {
            if (msg.Source == "cloud_api" && IsCloudApiConfigured)
            {
                foreach (var chunk in SplitMessage(text, 4000))
                {
                    if (!await SendCloudApiTextAsync(msg.SenderPhone, chunk, ct))
                        allSent = false;
                }
            }
            else if (msg.Source == "bridge" && !string.IsNullOrWhiteSpace(BridgeUrl))
            {
                foreach (var chunk in SplitMessage(text, 4000))
                {
                    if (!await SendBridgeReplyAsync(msg.ChatId, msg.SenderPhone, chunk, msg.MessageId, null, null, ct))
                        allSent = false;
                }
            }
        }

        if (allSent)
            Interlocked.Increment(ref _messagesReplied);
        return new WhatsAppReplyResult(allSent, false, ReplyText: text);
    }

    public Task<(bool Ok, string Detail)> SendTestMessageAsync(string toPhone, string text, CancellationToken ct = default) =>
        SendProactiveAsync(toPhone, text, null, null, ct);

    /// <summary>
    /// Dispatches a proactive WhatsApp message (reminders, alerts, tests) through whichever
    /// transport is currently active: Managed QR Bridge stdin -> Meta Cloud API -> External BridgeUrl.
    /// </summary>
    public async Task<(bool Ok, string Detail)> SendProactiveAsync(
        string toPhone,
        string text,
        string? imageBase64 = null,
        string? audioBase64 = null,
        CancellationToken ct = default)
    {
        var phone = NormalizePhone(toPhone);
        if (string.IsNullOrEmpty(phone))
            return (false, "Phone number is required (E.164 digits, e.g. 15551234567).");

        // 1. Managed QR Bridge (stdin channel — zero extra ports!)
        if (AcceptsBridge && _bridgeSupervisor is { IsConnected: true })
        {
            var sent = await _bridgeSupervisor.TrySendProactiveAsync(phone, text, imageBase64, audioBase64, "audio/ogg; codecs=opus", ct);
            if (sent) return (true, $"Sent to +{phone} via Managed QR Bridge.");
        }

        // 2. Official Meta Cloud API
        if (AcceptsCloudApi && IsCloudApiConfigured)
        {
            bool ok;
            if (!string.IsNullOrWhiteSpace(imageBase64))
            {
                var rawB64 = imageBase64.Contains("base64,", StringComparison.OrdinalIgnoreCase)
                    ? imageBase64[(imageBase64.IndexOf("base64,", StringComparison.OrdinalIgnoreCase) + 7)..]
                    : imageBase64;
                ok = await SendCloudApiImageAsync(phone, Convert.FromBase64String(rawB64), "image/png", text, ct);
            }
            else
            {
                ok = await SendCloudApiTextAsync(phone, text, ct);
            }
            return ok ? (true, $"Sent to +{phone} via Meta Cloud API.") : (false, _lastError ?? "Meta Cloud API send failed.");
        }

        // 3. External BridgeUrl (WAHA / Evolution / custom)
        if (AcceptsBridge && !string.IsNullOrWhiteSpace(BridgeUrl))
        {
            var ok = await SendBridgeReplyAsync($"{phone}@c.us", phone, text, null, imageBase64, string.IsNullOrWhiteSpace(imageBase64) ? null : "image/png", ct);
            return ok ? (true, $"Sent to +{phone} via Bridge ({BridgeUrl}).") : (false, _lastError ?? "Bridge send failed.");
        }

        return (false, "WhatsApp is not enabled or no connected Cloud API / QR Bridge transport is available.");
    }

    // ── Official Meta WhatsApp Cloud API Transport ──────────────────────────

    private async Task<bool> SendCloudApiTextAsync(string toPhone, string body, CancellationToken ct)
    {
        var url = $"https://graph.facebook.com/{ApiVersion}/{PhoneNumberId}/messages";
        var payload = new
        {
            messaging_product = "whatsapp",
            recipient_type = "individual",
            to = toPhone,
            type = "text",
            text = new { preview_url = false, body }
        };

        using var req = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json")
        };
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", AccessToken);

        using var resp = await _http.SendAsync(req, ct);
        if (!resp.IsSuccessStatusCode)
        {
            var err = await resp.Content.ReadAsStringAsync(ct);
            _lastError = $"Cloud API HTTP {(int)resp.StatusCode}: {err}";
            _log.LogWarning("[whatsapp] Cloud API send failed: {Err}", _lastError);
            return false;
        }
        return true;
    }

    private async Task<bool> SendCloudApiImageAsync(string toPhone, byte[] imageBytes, string mimeType, string caption, CancellationToken ct)
    {
        // Step 1: Upload PNG to Graph API /{PhoneNumberId}/media
        var uploadUrl = $"https://graph.facebook.com/{ApiVersion}/{PhoneNumberId}/media";
        using var form = new MultipartFormDataContent();
        form.Add(new StringContent("whatsapp"), "messaging_product");
        form.Add(new StringContent(mimeType), "type");
        var fileContent = new ByteArrayContent(imageBytes);
        fileContent.Headers.ContentType = new MediaTypeHeaderValue(mimeType);
        form.Add(fileContent, "file", "haven_imagine.png");

        using var uploadReq = new HttpRequestMessage(HttpMethod.Post, uploadUrl) { Content = form };
        uploadReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", AccessToken);
        using var uploadResp = await _http.SendAsync(uploadReq, ct);
        var uploadBody = await uploadResp.Content.ReadAsStringAsync(ct);
        if (!uploadResp.IsSuccessStatusCode)
        {
            _lastError = $"Media upload HTTP {(int)uploadResp.StatusCode}: {uploadBody}";
            _log.LogWarning("[whatsapp] Cloud API media upload failed: {Err}", _lastError);
            return false;
        }

        using var doc = JsonDocument.Parse(uploadBody);
        var mediaId = doc.RootElement.TryGetProperty("id", out var idEl) ? idEl.GetString() : null;
        if (string.IsNullOrWhiteSpace(mediaId)) return false;

        // Step 2: Send image message referencing mediaId
        var msgUrl = $"https://graph.facebook.com/{ApiVersion}/{PhoneNumberId}/messages";
        var payload = new
        {
            messaging_product = "whatsapp",
            recipient_type = "individual",
            to = toPhone,
            type = "image",
            image = new { id = mediaId, caption }
        };
        using var msgReq = new HttpRequestMessage(HttpMethod.Post, msgUrl)
        {
            Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json")
        };
        msgReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", AccessToken);
        using var msgResp = await _http.SendAsync(msgReq, ct);
        return msgResp.IsSuccessStatusCode;
    }

    private async Task MarkCloudApiReadAsync(string messageId)
    {
        try
        {
            var url = $"https://graph.facebook.com/{ApiVersion}/{PhoneNumberId}/messages";
            var payload = new { messaging_product = "whatsapp", status = "read", message_id = messageId };
            using var req = new HttpRequestMessage(HttpMethod.Post, url)
            {
                Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json")
            };
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", AccessToken);
            using var _ = await _http.SendAsync(req);
        }
        catch { }
    }

    private async Task<bool> SendCloudApiAudioAsync(string toPhone, byte[] audioBytes, string mimeType, CancellationToken ct)
    {
        var cleanMime = mimeType.Split(';')[0].Trim();
        var uploadUrl = $"https://graph.facebook.com/{ApiVersion}/{PhoneNumberId}/media";
        using var form = new MultipartFormDataContent();
        form.Add(new StringContent("whatsapp"), "messaging_product");
        form.Add(new StringContent(cleanMime), "type");
        var fileContent = new ByteArrayContent(audioBytes);
        fileContent.Headers.ContentType = new MediaTypeHeaderValue(cleanMime);
        form.Add(fileContent, "file", cleanMime.Contains("ogg") ? "haven_voice.ogg" : "haven_voice.wav");

        using var uploadReq = new HttpRequestMessage(HttpMethod.Post, uploadUrl) { Content = form };
        uploadReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", AccessToken);
        using var uploadResp = await _http.SendAsync(uploadReq, ct);
        if (!uploadResp.IsSuccessStatusCode) return false;

        using var doc = JsonDocument.Parse(await uploadResp.Content.ReadAsStringAsync(ct));
        var mediaId = doc.RootElement.TryGetProperty("id", out var idEl) ? idEl.GetString() : null;
        if (string.IsNullOrWhiteSpace(mediaId)) return false;

        var msgUrl = $"https://graph.facebook.com/{ApiVersion}/{PhoneNumberId}/messages";
        var payload = new
        {
            messaging_product = "whatsapp",
            recipient_type = "individual",
            to = toPhone,
            type = "audio",
            audio = new { id = mediaId }
        };
        using var msgReq = new HttpRequestMessage(HttpMethod.Post, msgUrl)
        {
            Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json")
        };
        msgReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", AccessToken);
        using var msgResp = await _http.SendAsync(msgReq, ct);
        return msgResp.IsSuccessStatusCode;
    }

    private async Task<(byte[]? Bytes, string? MimeType)> DownloadCloudApiMediaBytesAsync(string mediaId, CancellationToken ct)
    {
        try
        {
            var metaUrl = $"https://graph.facebook.com/{ApiVersion}/{Uri.EscapeDataString(mediaId)}";
            using var metaReq = new HttpRequestMessage(HttpMethod.Get, metaUrl);
            metaReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", AccessToken);
            using var metaResp = await _http.SendAsync(metaReq, ct);
            if (!metaResp.IsSuccessStatusCode) return (null, null);

            using var metaDoc = JsonDocument.Parse(await metaResp.Content.ReadAsStringAsync(ct));
            var dlUrl = metaDoc.RootElement.TryGetProperty("url", out var uEl) ? uEl.GetString() : null;
            var mime = metaDoc.RootElement.TryGetProperty("mime_type", out var mEl) ? mEl.GetString() : null;
            if (string.IsNullOrWhiteSpace(dlUrl)) return (null, mime);

            using var dlReq = new HttpRequestMessage(HttpMethod.Get, dlUrl);
            dlReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", AccessToken);
            using var dlResp = await _http.SendAsync(dlReq, ct);
            if (!dlResp.IsSuccessStatusCode) return (null, mime);

            var bytes = await dlResp.Content.ReadAsByteArrayAsync(ct);
            return (bytes.Length > 0 && bytes.Length <= MaxInboundImageBytes) ? (bytes, mime) : (null, mime);
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "[whatsapp] Failed to download media {MediaId}", mediaId);
            return (null, null);
        }
    }

    private async Task<string?> DownloadCloudApiMediaAsDataUriAsync(string mediaId, string? fallbackMime, CancellationToken ct)
    {
        var (bytes, mime) = await DownloadCloudApiMediaBytesAsync(mediaId, ct);
        if (bytes == null || bytes.Length == 0) return null;
        return $"data:{(string.IsNullOrWhiteSpace(mime ?? fallbackMime) ? "image/jpeg" : (mime ?? fallbackMime))};base64,{Convert.ToBase64String(bytes)}";
    }

    // ── Self-Hosted QR Bridge Transport (Haven Bridge / WAHA / Evolution) ───

    private async Task<bool> SendBridgeReplyAsync(
        string chatId,
        string phone,
        string text,
        string? replyToId,
        string? imageBase64,
        string? imageMime,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(BridgeUrl)) return false;

        var flavor = BridgeFlavor;
        if (flavor == "auto")
        {
            if (BridgeUrl.Contains(":3000", StringComparison.OrdinalIgnoreCase) || BridgeUrl.Contains("waha", StringComparison.OrdinalIgnoreCase))
                flavor = "waha";
            else if (BridgeUrl.Contains(":8080", StringComparison.OrdinalIgnoreCase) || BridgeUrl.Contains("evolution", StringComparison.OrdinalIgnoreCase))
                flavor = "evolution";
            else
                flavor = "haven";
        }

        string endpoint;
        object payload;

        if (flavor == "waha")
        {
            if (!string.IsNullOrWhiteSpace(imageBase64))
            {
                endpoint = $"{BridgeUrl}/api/sendImage";
                payload = new
                {
                    chatId = chatId.Contains('@') ? chatId : $"{phone}@c.us",
                    file = new { mimetype = imageMime ?? "image/png", filename = "haven.png", data = imageBase64 },
                    caption = text,
                    session = BridgeInstance
                };
            }
            else
            {
                endpoint = $"{BridgeUrl}/api/sendText";
                payload = new
                {
                    chatId = chatId.Contains('@') ? chatId : $"{phone}@c.us",
                    text,
                    session = BridgeInstance
                };
            }
        }
        else if (flavor == "evolution")
        {
            if (!string.IsNullOrWhiteSpace(imageBase64))
            {
                endpoint = $"{BridgeUrl}/message/sendMedia/{Uri.EscapeDataString(BridgeInstance)}";
                payload = new
                {
                    number = phone,
                    mediatype = "image",
                    mimetype = imageMime ?? "image/png",
                    caption = text,
                    media = imageBase64
                };
            }
            else
            {
                endpoint = $"{BridgeUrl}/message/sendText/{Uri.EscapeDataString(BridgeInstance)}";
                payload = new { number = phone, text };
            }
        }
        else
        {
            // Haven generic bridge endpoint
            endpoint = BridgeUrl;
            payload = new
            {
                to = phone,
                chat_id = chatId,
                text,
                reply_to = replyToId,
                image_base64 = imageBase64,
                image_mime = imageMime
            };
        }

        using var req = new HttpRequestMessage(HttpMethod.Post, endpoint)
        {
            Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json")
        };

        if (!string.IsNullOrWhiteSpace(BridgeApiKey))
        {
            req.Headers.TryAddWithoutValidation("apikey", BridgeApiKey);
            req.Headers.TryAddWithoutValidation("X-Api-Key", BridgeApiKey);
        }
        if (!string.IsNullOrWhiteSpace(BridgeSecret))
        {
            req.Headers.TryAddWithoutValidation("X-Haven-WhatsApp-Secret", BridgeSecret);
        }

        using var resp = await _http.SendAsync(req, ct);
        if (!resp.IsSuccessStatusCode)
        {
            var err = await resp.Content.ReadAsStringAsync(ct);
            _lastError = $"Bridge ({flavor}) HTTP {(int)resp.StatusCode}: {err}";
            _log.LogWarning("[whatsapp] Bridge send failed: {Err}", _lastError);
            return false;
        }
        return true;
    }

    private async Task<string> GetOrCreateConversationId(string convKey, string displayName, int linkedUserId)
    {
        if (_conversations.TryGetValue(convKey, out var existing)) return existing;

        var convs = await _db.GetConversationsForExternalChannel("whatsapp", convKey);
        if (convs.Count > 0)
        {
            _conversations[convKey] = convs[0].Id;
            return convs[0].Id;
        }

        var convId = await _db.CreateConversation(linkedUserId, $"WhatsApp: {displayName}");
        await _db.CreateExternalConversation("whatsapp", convKey, convId);
        _conversations[convKey] = convId;
        return convId;
    }

    private static IEnumerable<string> SplitMessage(string text, int maxLen)
    {
        if (text.Length <= maxLen)
        {
            yield return text;
            yield break;
        }

        int pos = 0;
        while (pos < text.Length)
        {
            int remaining = text.Length - pos;
            if (remaining <= maxLen)
            {
                yield return text[pos..];
                break;
            }

            int cut = text.LastIndexOf('\n', pos + maxLen, maxLen / 2);
            if (cut <= pos) cut = text.LastIndexOf(' ', pos + maxLen, maxLen / 4);
            if (cut <= pos) cut = pos + maxLen;

            yield return text[pos..cut].TrimEnd();
            pos = cut;
            while (pos < text.Length && (text[pos] == '\n' || text[pos] == ' ')) pos++;
        }
    }

    public object GetStatusSnapshot() => new
    {
        enabled = Enabled,
        mode = Mode,
        cloud_api_configured = IsCloudApiConfigured,
        bridge_configured = IsBridgeConfigured,
        api_version = ApiVersion,
        bridge_flavor = BridgeFlavor,
        bridge_instance = BridgeInstance,
        allowed_numbers_count = AllowedNumbers.Count,
        allow_groups = AllowGroups,
        group_trigger_prefix = GroupTriggerPrefix,
        default_model = DefaultModelOverride,
        messages_received = Interlocked.Read(ref _messagesReceived),
        messages_replied = Interlocked.Read(ref _messagesReplied),
        last_message_utc = _lastMessageUtc == DateTimeOffset.MinValue ? null : _lastMessageUtc.ToString("o"),
        last_error = _lastError,
        cloud_api_webhook_path = "/whatsapp/webhook",
        bridge_webhook_path = "/whatsapp/bridge/webhook"
    };
}
