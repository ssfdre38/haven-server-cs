using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AshServer.Data;
using AshServer.Service;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace AshServer.Controllers;

[ApiController]
public sealed class RemindersController : ControllerBase
{
    private readonly Database _db;
    private readonly ReminderSchedulerService _scheduler;
    private readonly IConfiguration _config;

    public RemindersController(Database db, ReminderSchedulerService scheduler, IConfiguration config)
    {
        _db = db;
        _scheduler = scheduler;
        _config = config;
    }

    private int UserId => int.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier), out var id) ? id : 0;
    private bool IsAdmin => User.FindFirstValue("is_admin") == "true";

    [Authorize]
    [HttpGet("api/reminders")]
    public async Task<IActionResult> ListReminders()
    {
        var items = await _db.GetPendingReminders(IsAdmin ? null : UserId);
        return Ok(new
        {
            ok = true,
            reminders = items.Select(r => new
            {
                id = r.Id,
                user_id = r.UserId,
                channel = r.ChannelProvider,
                target = r.ChannelTarget,
                message = r.Message,
                due_at_utc = r.DueAtUtc.ToString("o"),
                interval_seconds = r.IntervalSeconds,
                status = r.Status,
                created_at = r.CreatedAt
            })
        });
    }

    public sealed record CreateReminderRequest(
        string? Command,
        string? Message,
        double? InMinutes,
        string? DueAtUtc,
        int? IntervalMinutes,
        string? Channel,
        string? Target
    );

    [Authorize]
    [HttpPost("api/reminders")]
    public async Task<IActionResult> CreateReminder([FromBody] CreateReminderRequest req)
    {
        DateTimeOffset dueUtc;
        int intervalSec = Math.Max(0, (req.IntervalMinutes ?? 0) * 60);
        string msg;

        if (!string.IsNullOrWhiteSpace(req.Command))
        {
            var parsed = ReminderSchedulerService.ParseReminderCommand(req.Command);
            if (parsed is null)
                return BadRequest(new { ok = false, error = "Could not parse reminder. Try: 'in 15m check training', 'at 08:30 morning sync', or 'every 6h check vitals'." });
            dueUtc = parsed.DueAtUtc;
            intervalSec = parsed.IntervalSeconds;
            msg = parsed.Message;
        }
        else
        {
            if (string.IsNullOrWhiteSpace(req.Message))
                return BadRequest(new { ok = false, error = "Field 'message' or 'command' is required." });
            msg = req.Message.Trim();

            if (!string.IsNullOrWhiteSpace(req.DueAtUtc) && DateTimeOffset.TryParse(req.DueAtUtc, out var parsedTs))
                dueUtc = parsedTs.ToUniversalTime();
            else if (req.InMinutes.HasValue && req.InMinutes.Value > 0)
                dueUtc = DateTimeOffset.UtcNow.AddMinutes(req.InMinutes.Value);
            else
                return BadRequest(new { ok = false, error = "Provide 'in_minutes', 'due_at_utc', or natural-language 'command'." });
        }

        var channel = string.IsNullOrWhiteSpace(req.Channel) ? "all" : req.Channel.Trim().ToLowerInvariant();
        string effectiveTarget;
        if (IsAdmin)
        {
            effectiveTarget = req.Target?.Trim() ?? "";
        }
        else
        {
            // Non-admin users may only target their own linked WhatsApp number (prevents SMS/WhatsApp relay abuse)
            effectiveTarget = (await _db.GetExternalIdForUser(UserId, "whatsapp")) ?? "";
        }
        var row = await _db.CreateReminder(UserId, channel, effectiveTarget, msg, dueUtc, intervalSec);
        return Ok(new
        {
            ok = true,
            reminder = new
            {
                id = row.Id,
                channel = row.ChannelProvider,
                target = row.ChannelTarget,
                message = row.Message,
                due_at_utc = row.DueAtUtc.ToString("o"),
                interval_seconds = row.IntervalSeconds
            }
        });
    }

    [Authorize]
    [HttpDelete("api/reminders/{id:int}")]
    public async Task<IActionResult> DeleteReminder(int id)
    {
        var ok = await _db.CancelReminder(id, IsAdmin ? null : UserId);
        if (!ok) return NotFound(new { ok = false, error = $"Pending reminder #{id} not found." });
        return Ok(new { ok = true, id });
    }

    /// <summary>
    /// Proactive Notification Webhook for external scripts (Diffusion-Forge milestones,
    /// GitHub Actions, monitoring scripts). Authenticates via Admin JWT OR X-Bot-Secret.
    /// </summary>
    [AllowAnonymous]
    [HttpPost("api/proactive/notify")]
    public async Task<IActionResult> ProactiveNotify([FromBody] JsonElement body, CancellationToken ct)
    {
        if (!IsAuthorizedForProactive())
            return Unauthorized(new { ok = false, error = "Admin JWT or valid X-Bot-Secret header required." });

        static string Str(JsonElement el, params string[] keys)
        {
            if (el.ValueKind != JsonValueKind.Object) return "";
            foreach (var k in keys)
                if (el.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.String)
                    return v.GetString() ?? "";
            return "";
        }

        var message = Str(body, "message", "text", "content");
        if (string.IsNullOrWhiteSpace(message))
            return BadRequest(new { ok = false, error = "Field 'message' is required." });

        var title = Str(body, "title");
        if (string.IsNullOrWhiteSpace(title)) title = "🔔 Haven Alert";
        var channel = Str(body, "channel");
        if (string.IsNullOrWhiteSpace(channel)) channel = "all";
        var target = Str(body, "target", "to", "phone");
        var imageB64 = Str(body, "image_base64", "image");

        var (webSent, waSent, detail) = await _scheduler.DeliverNotificationAsync(
            title,
            message.Trim(),
            channel,
            string.IsNullOrWhiteSpace(target) ? null : target.Trim(),
            string.IsNullOrWhiteSpace(imageB64) ? null : imageB64,
            null,
            ct);

        return Ok(new { ok = true, web_sent = webSent, whatsapp_sent = waSent, detail });
    }

    private bool IsAuthorizedForProactive()
    {
        if (User.Identity?.IsAuthenticated == true && IsAdmin) return true;
        var secret = _config["ThirdPartyChat:BotLinkSecret"] ?? _config["Bot:Secret"];
        if (string.IsNullOrWhiteSpace(secret)) return false;
        var provided = Request.Headers["X-Bot-Secret"].FirstOrDefault() ?? "";
        var a = Encoding.UTF8.GetBytes(secret);
        var b = Encoding.UTF8.GetBytes(provided);
        return a.Length == b.Length && CryptographicOperations.FixedTimeEquals(a, b);
    }
}
