using System.Text;
using System.Text.Json;
using AshServer.Chat.WhatsApp;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using System.Security.Claims;

namespace AshServer.Controllers;

/// <summary>
/// Receives WhatsApp webhooks from BOTH:
///   1. Official Meta WhatsApp Cloud API: GET/POST /whatsapp/webhook
///   2. Self-Hosted QR Linked-Device Bridges (Haven Bridge, WAHA, Evolution API): POST /whatsapp/bridge/webhook
/// Plus admin telemetry &amp; live test endpoints under /api/admin/whatsapp/*.
/// </summary>
[ApiController]
public sealed class WhatsAppController : ControllerBase
{
    private readonly WhatsAppBot _bot;
    private readonly WhatsAppBridgeSupervisor _bridge;
    private readonly ILogger<WhatsAppController> _log;

    public WhatsAppController(WhatsAppBot bot, WhatsAppBridgeSupervisor bridge, ILogger<WhatsAppController> log)
    {
        _bot = bot;
        _bridge = bridge;
        _log = log;
    }

    private bool IsAdmin => User.FindFirstValue("is_admin") == "true";

    // ── Official Meta WhatsApp Cloud API Webhook Verification ───────────────

    [AllowAnonymous]
    [HttpGet("whatsapp/webhook")]
    public IActionResult VerifyCloudWebhook(
        [FromQuery(Name = "hub.mode")] string? mode,
        [FromQuery(Name = "hub.verify_token")] string? verifyToken,
        [FromQuery(Name = "hub.challenge")] string? challenge)
    {
        if (!_bot.AcceptsCloudApi)
            return StatusCode(503, "WhatsApp Cloud API integration is disabled.");

        if (_bot.VerifyWebhookChallenge(mode, verifyToken))
        {
            _log.LogInformation("[whatsapp] Meta webhook challenge verified.");
            return Content(challenge ?? "", "text/plain", Encoding.UTF8);
        }

        _log.LogWarning("[whatsapp] Rejected invalid Meta webhook verification token.");
        return Forbid();
    }

    // ── Official Meta WhatsApp Cloud API Inbound Events ─────────────────────

    [AllowAnonymous]
    [HttpPost("whatsapp/webhook")]
    public async Task<IActionResult> ReceiveCloudWebhook()
    {
        if (!_bot.AcceptsCloudApi)
            return StatusCode(503, new { error = "WhatsApp Cloud API integration is disabled." });

        Request.EnableBuffering();
        using var reader = new StreamReader(Request.Body, Encoding.UTF8, leaveOpen: true);
        var rawBody = await reader.ReadToEndAsync();
        Request.Body.Position = 0;

        var sig = Request.Headers["X-Hub-Signature-256"].ToString();
        if (!_bot.VerifyCloudApiSignature(rawBody, sig))
        {
            _log.LogWarning("[whatsapp] Invalid X-Hub-Signature-256 on /whatsapp/webhook");
            return Unauthorized(new { error = "Invalid Meta webhook signature." });
        }

        var messages = ParseCloudApiMessages(rawBody);
        foreach (var msg in messages)
        {
            var captured = msg;
            _ = Task.Run(() => _bot.HandleIncomingAsync(captured, sendReply: true));
        }

        // Meta requires a fast 200 OK within a few seconds to avoid retries
        return Ok(new { ok = true, queued = messages.Count });
    }

    // ── Self-Hosted QR Linked-Device Bridge Webhook ─────────────────────────
    // Supports Haven native bridge JSON, WAHA, and Evolution API webhook payloads.

    [AllowAnonymous]
    [HttpPost("whatsapp/bridge/webhook")]
    public async Task<IActionResult> ReceiveBridgeWebhook(CancellationToken ct)
    {
        if (!_bot.AcceptsBridge)
            return StatusCode(503, new { error = "WhatsApp Bridge integration is disabled." });

        var providedSecret = Request.Headers["X-Haven-WhatsApp-Secret"].FirstOrDefault()
            ?? Request.Headers["X-Webhook-Secret"].FirstOrDefault()
            ?? Request.Headers["Authorization"].FirstOrDefault();

        if (!_bot.VerifyBridgeSecret(providedSecret))
        {
            _log.LogWarning("[whatsapp] Unauthorized request to /whatsapp/bridge/webhook");
            return Unauthorized(new { error = "Invalid WhatsApp bridge secret." });
        }

        using var reader = new StreamReader(Request.Body, Encoding.UTF8);
        var rawBody = await reader.ReadToEndAsync(ct);

        var (msg, syncReply) = ParseBridgeMessage(rawBody);
        if (msg is null)
            return Ok(new { ok = true, handled = false, ignored = true, reason = "no_actionable_message" });

        if (syncReply || string.IsNullOrWhiteSpace(_bot.BridgeUrl))
        {
            var res = await _bot.HandleIncomingAsync(msg, sendReply: !syncReply && !string.IsNullOrWhiteSpace(_bot.BridgeUrl), ct);
            return Ok(new
            {
                ok = true,
                handled = res.Handled,
                ignored = res.Ignored,
                reply = res.ReplyText,
                image_base64 = res.ImageBase64,
                image_mime = res.ImageMimeType,
                image_caption = res.ImageCaption,
                audio_base64 = res.AudioBase64,
                audio_mime = res.AudioMimeType,
                reason = res.Reason
            });
        }

        _ = Task.Run(() => _bot.HandleIncomingAsync(msg, sendReply: true));
        return Ok(new { ok = true, queued = true });
    }

    // ── Admin Telemetry & Test Send ─────────────────────────────────────────

    [Authorize]
    [HttpGet("api/admin/whatsapp/status")]
    public IActionResult GetAdminStatus()
    {
        if (!IsAdmin) return Forbid();
        return Ok(new { bot = _bot.GetStatusSnapshot(), managed_bridge = _bridge.GetSnapshot() });
    }

    // ── Managed Personal WhatsApp QR Bridge (In-Admin Pairing) ──────────────

    [Authorize]
    [HttpGet("api/admin/whatsapp/bridge/status")]
    public IActionResult GetManagedBridgeStatus()
    {
        if (!IsAdmin) return Forbid();
        return Ok(_bridge.GetSnapshot());
    }

    [Authorize]
    [HttpPost("api/admin/whatsapp/bridge/start")]
    public async Task<IActionResult> StartManagedBridge(CancellationToken ct)
    {
        if (!IsAdmin) return Forbid();
        var (ok, message) = await _bridge.StartAsync(_bot, ct);
        if (!ok) return BadRequest(new { ok = false, error = message, bridge = _bridge.GetSnapshot() });
        return Ok(new { ok = true, message, bridge = _bridge.GetSnapshot() });
    }

    [Authorize]
    [HttpPost("api/admin/whatsapp/bridge/stop")]
    public IActionResult StopManagedBridge()
    {
        if (!IsAdmin) return Forbid();
        var (ok, message) = _bridge.Stop();
        return Ok(new { ok, message, bridge = _bridge.GetSnapshot() });
    }

    [Authorize]
    [HttpPost("api/admin/whatsapp/bridge/logout")]
    public IActionResult LogoutManagedBridge()
    {
        if (!IsAdmin) return Forbid();
        var (ok, message) = _bridge.LogoutAndResetAuth();
        if (!ok) return BadRequest(new { ok = false, error = message, bridge = _bridge.GetSnapshot() });
        return Ok(new { ok = true, message, bridge = _bridge.GetSnapshot() });
    }

    [Authorize]
    [HttpPost("api/admin/whatsapp/test")]
    public async Task<IActionResult> SendTestMessage([FromBody] JsonElement body, CancellationToken ct)
    {
        if (!IsAdmin) return Forbid();
        var to = body.TryGetProperty("to", out var tEl) ? tEl.GetString() : null;
        var text = body.TryGetProperty("message", out var mEl) ? mEl.GetString() : null;
        if (string.IsNullOrWhiteSpace(to))
            return BadRequest(new { ok = false, error = "Recipient phone number ('to') is required." });

        var msgText = string.IsNullOrWhiteSpace(text)
            ? "👋 Hello from Haven AI Server! Your WhatsApp connection is working."
            : text.Trim();

        var (ok, detail) = await _bot.SendTestMessageAsync(to, msgText, ct);
        if (!ok) return BadRequest(new { ok = false, error = detail });
        return Ok(new { ok = true, message = detail });
    }

    // ── Payload Parsers ─────────────────────────────────────────────────────

    public static List<WhatsAppIncomingMessage> ParseCloudApiMessages(string rawJson)
    {
        var list = new List<WhatsAppIncomingMessage>();
        if (string.IsNullOrWhiteSpace(rawJson)) return list;

        try
        {
            using var doc = JsonDocument.Parse(rawJson);
            var root = doc.RootElement;
            if (!root.TryGetProperty("entry", out var entries) || entries.ValueKind != JsonValueKind.Array)
                return list;

            foreach (var entry in entries.EnumerateArray())
            {
                if (!entry.TryGetProperty("changes", out var changes) || changes.ValueKind != JsonValueKind.Array)
                    continue;

                foreach (var change in changes.EnumerateArray())
                {
                    if (!change.TryGetProperty("value", out var val) || val.ValueKind != JsonValueKind.Object)
                        continue;

                    // Map wa_id -> profile.name
                    var contactNames = new Dictionary<string, string>(StringComparer.Ordinal);
                    if (val.TryGetProperty("contacts", out var contacts) && contacts.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var c in contacts.EnumerateArray())
                        {
                            var waId = c.TryGetProperty("wa_id", out var w) ? w.GetString() : null;
                            string? name = null;
                            if (c.TryGetProperty("profile", out var prof) && prof.ValueKind == JsonValueKind.Object &&
                                prof.TryGetProperty("name", out var n))
                                name = n.GetString();
                            if (!string.IsNullOrWhiteSpace(waId) && !string.IsNullOrWhiteSpace(name))
                                contactNames[waId] = name;
                        }
                    }

                    if (!val.TryGetProperty("messages", out var msgs) || msgs.ValueKind != JsonValueKind.Array)
                        continue;

                    foreach (var m in msgs.EnumerateArray())
                    {
                        var id = m.TryGetProperty("id", out var idEl) ? idEl.GetString() ?? "" : "";
                        var from = m.TryGetProperty("from", out var fromEl) ? fromEl.GetString() ?? "" : "";
                        var type = m.TryGetProperty("type", out var typeEl) ? typeEl.GetString() ?? "" : "";
                        if (string.IsNullOrWhiteSpace(from)) continue;

                        contactNames.TryGetValue(from, out var senderName);

                        string text = "";
                        string? mediaId = null;
                        string? mediaMime = null;
                        string? audioMediaId = null;
                        string? audioMime = null;

                        if (type == "text" && m.TryGetProperty("text", out var tObj) && tObj.TryGetProperty("body", out var bEl))
                        {
                            text = bEl.GetString() ?? "";
                        }
                        else if (type == "image" && m.TryGetProperty("image", out var imgObj))
                        {
                            mediaId = imgObj.TryGetProperty("id", out var midEl) ? midEl.GetString() : null;
                            mediaMime = imgObj.TryGetProperty("mime_type", out var mmEl) ? mmEl.GetString() : "image/jpeg";
                            text = imgObj.TryGetProperty("caption", out var capEl) ? capEl.GetString() ?? "" : "";
                        }
                        else if (type == "audio" && m.TryGetProperty("audio", out var audObj))
                        {
                            audioMediaId = audObj.TryGetProperty("id", out var aidEl) ? aidEl.GetString() : null;
                            audioMime = audObj.TryGetProperty("mime_type", out var amEl) ? amEl.GetString() : "audio/ogg";
                        }
                        else if (type == "button" && m.TryGetProperty("button", out var btnObj) && btnObj.TryGetProperty("text", out var btEl))
                        {
                            text = btEl.GetString() ?? "";
                        }
                        else if (type == "interactive" && m.TryGetProperty("interactive", out var intObj))
                        {
                            if (intObj.TryGetProperty("button_reply", out var br) && br.TryGetProperty("title", out var brt))
                                text = brt.GetString() ?? "";
                            else if (intObj.TryGetProperty("list_reply", out var lr) && lr.TryGetProperty("title", out var lrt))
                                text = lrt.GetString() ?? "";
                        }
                        else
                        {
                            continue;
                        }

                        list.Add(new WhatsAppIncomingMessage(
                            MessageId: id,
                            SenderPhone: from,
                            ChatId: from,
                            SenderName: senderName,
                            Text: text,
                            IsGroup: false,
                            Source: "cloud_api",
                            MediaId: mediaId,
                            MediaMimeType: mediaMime,
                            AudioMediaId: audioMediaId,
                            AudioMimeType: audioMime));
                    }
                }
            }
        }
        catch { }

        return list;
    }

    public static (WhatsAppIncomingMessage? Message, bool SyncReply) ParseBridgeMessage(string rawJson)
    {
        if (string.IsNullOrWhiteSpace(rawJson)) return (null, false);

        try
        {
            using var doc = JsonDocument.Parse(rawJson);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return (null, false);

            static string Str(JsonElement el, params string[] keys)
            {
                foreach (var k in keys)
                    if (el.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.String)
                        return v.GetString() ?? "";
                return "";
            }
            static bool Bool(JsonElement el, params string[] keys)
            {
                foreach (var k in keys)
                    if (el.TryGetProperty(k, out var v) && (v.ValueKind == JsonValueKind.True || v.ValueKind == JsonValueKind.False))
                        return v.GetBoolean();
                return false;
            }

            var syncReply = Bool(root, "sync_reply", "syncReply");

            // Shape 1: WAHA webhook { "event": "message", "payload": { "id", "from", "fromMe", "body", ... } }
            if (root.TryGetProperty("payload", out var wahaPayload) && wahaPayload.ValueKind == JsonValueKind.Object)
            {
                var ev = Str(root, "event");
                if (!string.IsNullOrEmpty(ev) && !ev.Equals("message", StringComparison.OrdinalIgnoreCase) &&
                    !ev.Equals("message.any", StringComparison.OrdinalIgnoreCase))
                    return (null, false);

                if (Bool(wahaPayload, "fromMe", "from_me")) return (null, false);

                var from = Str(wahaPayload, "from");
                var participant = Str(wahaPayload, "participant", "author");
                var isGroup = from.EndsWith("@g.us", StringComparison.OrdinalIgnoreCase);
                var sender = isGroup && !string.IsNullOrEmpty(participant) ? participant : from;
                var text = Str(wahaPayload, "body", "text");
                var id = Str(wahaPayload, "id");
                string? name = null;
                if (wahaPayload.TryGetProperty("_data", out var dataEl) && dataEl.ValueKind == JsonValueKind.Object)
                    name = Str(dataEl, "notifyName");

                if (string.IsNullOrWhiteSpace(sender) || string.IsNullOrWhiteSpace(text))
                    return (null, false);

                return (new WhatsAppIncomingMessage(id, sender, from, string.IsNullOrWhiteSpace(name) ? null : name, text, isGroup, "bridge"), syncReply);
            }

            // Shape 2: Evolution API webhook { "event": "messages.upsert", "data": { "key": {...}, "message": {...} } }
            if (root.TryGetProperty("data", out var evoData) && evoData.ValueKind == JsonValueKind.Object &&
                evoData.TryGetProperty("key", out var keyEl) && keyEl.ValueKind == JsonValueKind.Object)
            {
                if (Bool(keyEl, "fromMe")) return (null, false);
                var remoteJid = Str(keyEl, "remoteJid");
                var participant = Str(keyEl, "participant");
                var isGroup = remoteJid.EndsWith("@g.us", StringComparison.OrdinalIgnoreCase);
                var sender = isGroup && !string.IsNullOrEmpty(participant) ? participant : remoteJid;
                var id = Str(keyEl, "id");
                var pushName = Str(evoData, "pushName");

                string text = "";
                if (evoData.TryGetProperty("message", out var msgObj) && msgObj.ValueKind == JsonValueKind.Object)
                {
                    text = Str(msgObj, "conversation");
                    if (string.IsNullOrWhiteSpace(text) && msgObj.TryGetProperty("extendedTextMessage", out var ext) && ext.ValueKind == JsonValueKind.Object)
                        text = Str(ext, "text");
                    if (string.IsNullOrWhiteSpace(text) && msgObj.TryGetProperty("imageMessage", out var img) && img.ValueKind == JsonValueKind.Object)
                        text = Str(img, "caption");
                }

                if (string.IsNullOrWhiteSpace(sender) || string.IsNullOrWhiteSpace(text))
                    return (null, false);

                return (new WhatsAppIncomingMessage(id, sender, remoteJid, string.IsNullOrWhiteSpace(pushName) ? null : pushName, text, isGroup, "bridge"), syncReply);
            }

            // Shape 3: Haven native bridge JSON { "id", "from", "chat_id", "sender_name", "text", "is_group", "image_base64", "sync_reply" }
            if (Bool(root, "from_me", "fromMe")) return (null, syncReply);

            var nativeFrom = Str(root, "from", "sender", "phone");
            var nativeChat = Str(root, "chat_id", "chatId");
            if (string.IsNullOrWhiteSpace(nativeChat)) nativeChat = nativeFrom;
            var nativeGroup = Bool(root, "is_group", "isGroup") || nativeChat.EndsWith("@g.us", StringComparison.OrdinalIgnoreCase);
            var nativeId = Str(root, "id", "message_id", "messageId");
            var nativeName = Str(root, "sender_name", "senderName", "name");
            var nativeText = Str(root, "text", "body", "message");
            var nativeImg = Str(root, "image_base64", "imageBase64", "image");
            var nativeAudio = Str(root, "audio_base64", "audioBase64", "audio");
            var nativeAudioMime = Str(root, "audio_mime", "audioMime");

            if (string.IsNullOrWhiteSpace(nativeFrom) ||
                (string.IsNullOrWhiteSpace(nativeText) && string.IsNullOrWhiteSpace(nativeImg) && string.IsNullOrWhiteSpace(nativeAudio)))
                return (null, syncReply);

            return (new WhatsAppIncomingMessage(
                MessageId: string.IsNullOrWhiteSpace(nativeId) ? Guid.NewGuid().ToString("N") : nativeId,
                SenderPhone: nativeFrom,
                ChatId: nativeChat,
                SenderName: string.IsNullOrWhiteSpace(nativeName) ? null : nativeName,
                Text: nativeText,
                IsGroup: nativeGroup,
                Source: "bridge",
                ImageBase64: string.IsNullOrWhiteSpace(nativeImg) ? null : nativeImg,
                AudioBase64: string.IsNullOrWhiteSpace(nativeAudio) ? null : nativeAudio,
                AudioMimeType: string.IsNullOrWhiteSpace(nativeAudioMime) ? null : nativeAudioMime), syncReply);
        }
        catch
        {
            return (null, false);
        }
    }
}
