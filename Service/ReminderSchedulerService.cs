using System.Globalization;
using System.Text.RegularExpressions;
using AshServer.Chat;
using AshServer.Chat.WhatsApp;
using AshServer.Data;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace AshServer.Service;

public sealed record ParsedReminderSpec(
    DateTimeOffset DueAtUtc,
    int IntervalSeconds,
    string Message,
    string HumanSummary
);

/// <summary>
/// Proactive Companion Scheduler &amp; Reminder Engine.
/// Polls SQLite every 15s (zero heavy work when idle) and delivers due reminders &amp;
/// external proactive alerts directly to connected Web UI / Android WebSockets and WhatsApp.
/// </summary>
public sealed class ReminderSchedulerService : BackgroundService
{
    private static readonly Regex InDurationRegex = new(
        @"^in\s+(\d+)\s*(s|sec|secs|second|seconds|m|min|mins|minute|minutes|h|hr|hrs|hour|hours|d|day|days)\s+(.+)$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex EveryDurationRegex = new(
        @"^every\s+(\d+)\s*(m|min|mins|minute|minutes|h|hr|hrs|hour|hours|d|day|days)\s+(.+)$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex AtTimeRegex = new(
        @"^at\s+(\d{1,2}):(\d{2})(?:\s*(am|pm))?\s+(.+)$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private readonly Database _db;
    private readonly ChatHandler _chat;
    private readonly WhatsAppBot _whatsapp;
    private readonly ILogger<ReminderSchedulerService> _log;
    private readonly SemaphoreSlim _tickLock = new(1, 1);

    public ReminderSchedulerService(
        Database db,
        ChatHandler chat,
        WhatsAppBot whatsapp,
        ILogger<ReminderSchedulerService> log)
    {
        _db = db;
        _chat = chat;
        _whatsapp = whatsapp;
        _log = log;
    }

    public static ParsedReminderSpec? ParseReminderCommand(string rawInput)
    {
        var text = rawInput?.Trim() ?? "";
        if (text.StartsWith("/remind", StringComparison.OrdinalIgnoreCase))
            text = text[7..].Trim();
        if (text.StartsWith("me ", StringComparison.OrdinalIgnoreCase))
            text = text[3..].Trim();
        if (string.IsNullOrWhiteSpace(text)) return null;

        var mIn = InDurationRegex.Match(text);
        if (mIn.Success && int.TryParse(mIn.Groups[1].Value, out var n) && n > 0)
        {
            var span = ToSpan(n, mIn.Groups[2].Value);
            var msg = mIn.Groups[3].Value.Trim();
            if (span > TimeSpan.Zero && !string.IsNullOrWhiteSpace(msg))
            {
                var due = DateTimeOffset.UtcNow.Add(span);
                return new ParsedReminderSpec(due, 0, msg, $"in {n}{ShortUnit(mIn.Groups[2].Value)} ({due.ToLocalTime():t})");
            }
        }

        var mEv = EveryDurationRegex.Match(text);
        if (mEv.Success && int.TryParse(mEv.Groups[1].Value, out var en) && en > 0)
        {
            var span = ToSpan(en, mEv.Groups[2].Value);
            var msg = mEv.Groups[3].Value.Trim();
            if (span >= TimeSpan.FromMinutes(1) && !string.IsNullOrWhiteSpace(msg))
            {
                var due = DateTimeOffset.UtcNow.Add(span);
                return new ParsedReminderSpec(due, (int)span.TotalSeconds, msg, $"every {en}{ShortUnit(mEv.Groups[2].Value)} (next at {due.ToLocalTime():t})");
            }
        }

        var mAt = AtTimeRegex.Match(text);
        if (mAt.Success &&
            int.TryParse(mAt.Groups[1].Value, out var hh) &&
            int.TryParse(mAt.Groups[2].Value, out var mm) &&
            mm is >= 0 and <= 59)
        {
            var ampm = mAt.Groups[3].Value.ToLowerInvariant();
            if (ampm == "pm" && hh < 12) hh += 12;
            else if (ampm == "am" && hh == 12) hh = 0;

            if (hh is >= 0 and <= 23)
            {
                var nowLocal = DateTimeOffset.Now;
                var targetDateTime = new DateTime(nowLocal.Year, nowLocal.Month, nowLocal.Day, hh, mm, 0, DateTimeKind.Unspecified);
                var targetLocal = new DateTimeOffset(targetDateTime, TimeZoneInfo.Local.GetUtcOffset(targetDateTime));
                if (targetLocal <= nowLocal)
                {
                    targetDateTime = targetDateTime.AddDays(1);
                    targetLocal = new DateTimeOffset(targetDateTime, TimeZoneInfo.Local.GetUtcOffset(targetDateTime));
                }
                var msg = mAt.Groups[4].Value.Trim();
                if (!string.IsNullOrWhiteSpace(msg))
                {
                    return new ParsedReminderSpec(targetLocal.ToUniversalTime(), 0, msg, $"at {targetLocal:MMM d, h:mm tt}");
                }
            }
        }

        return null;
    }

    private static readonly TimeSpan MaxReminderSpan = TimeSpan.FromDays(365);

    private static TimeSpan ToSpan(int amount, string unit)
    {
        if (amount <= 0) return TimeSpan.Zero;
        double seconds = unit.ToLowerInvariant()[0] switch
        {
            's' => amount,
            'm' => amount * 60.0,
            'h' => amount * 3600.0,
            'd' => amount * 86400.0,
            _ => 0
        };
        if (seconds <= 0 || seconds > MaxReminderSpan.TotalSeconds)
            return TimeSpan.Zero;
        return TimeSpan.FromSeconds(seconds);
    }

    private static string ShortUnit(string unit) => unit.ToLowerInvariant()[0] switch
    {
        's' => "s",
        'm' => "m",
        'h' => "h",
        'd' => "d",
        _ => unit
    };

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _log.LogInformation("[reminders] Proactive reminder scheduler online (15s tick).");
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await ProcessDueRemindersAsync(stoppingToken);
            }
            catch (OperationCanceledException) { break; }
            catch (Exception ex)
            {
                _log.LogError(ex, "[reminders] Scheduler tick error");
            }

            try { await Task.Delay(TimeSpan.FromSeconds(15), stoppingToken); }
            catch (OperationCanceledException) { break; }
        }
    }

    public async Task<int> ProcessDueRemindersAsync(CancellationToken ct = default)
    {
        if (!await _tickLock.WaitAsync(0, ct))
            return 0;

        try
        {
            var now = DateTimeOffset.UtcNow;
            var due = await _db.GetDueReminders(now);
            if (due.Count == 0) return 0;

            int delivered = 0;
            foreach (var rem in due)
            {
                try
                {
                    var (webSent, waSent, detail) = await DeliverNotificationAsync(
                        title: "⏰ Haven Reminder",
                        message: rem.Message,
                        channel: rem.ChannelProvider ?? "all",
                        target: rem.ChannelTarget,
                        imageBase64: null,
                        reminderId: rem.Id,
                        userId: rem.UserId > 0 ? rem.UserId : null,
                        ct: ct);

                    var ch = (rem.ChannelProvider ?? "all").Trim().ToLowerInvariant();
                    var succeeded = ch switch
                    {
                        "whatsapp" => waSent,
                        "web" => webSent,
                        _ => webSent || waSent
                    };

                    if (!succeeded)
                    {
                        _log.LogWarning("[reminders] Deferred reminder #{Id} (no active delivery channel succeeded: {Detail})", rem.Id, detail);
                        continue;
                    }

                    if (rem.IntervalSeconds > 0)
                    {
                        var next = now.AddSeconds(rem.IntervalSeconds);
                        await _db.RescheduleReminder(rem.Id, next);
                    }
                    else
                    {
                        await _db.MarkReminderSent(rem.Id);
                    }
                    delivered++;
                }
                catch (Exception ex)
                {
                    _log.LogError(ex, "[reminders] Failed delivering reminder #{Id}", rem.Id);
                }
            }
            return delivered;
        }
        finally
        {
            _tickLock.Release();
        }
    }

    public async Task<(bool WebSent, bool WhatsAppSent, string Detail)> DeliverNotificationAsync(
        string title,
        string message,
        string channel = "all",
        string? target = null,
        string? imageBase64 = null,
        int? reminderId = null,
        CancellationToken ct = default,
        int? userId = null)
    {
        var ch = (channel ?? "all").Trim().ToLowerInvariant();
        bool webSent = false;
        bool waSent = false;
        var notes = new List<string>();

        // 1. Real-time Web UI & Android WebSocket push (strictly scoped to reminder owner when userId is set)
        if (ch is "web" or "all")
        {
            var payload = new
            {
                type = "reminder",
                id = reminderId,
                title,
                content = message,
                image_base64 = imageBase64,
                timestamp_utc = DateTimeOffset.UtcNow.ToString("o")
            };

            if (userId.HasValue && userId.Value > 0)
            {
                var count = await _chat.SendToUserAsync(userId.Value, payload);
                webSent = count > 0;
                notes.Add(webSent ? $"web_ws(user:{userId.Value},sockets:{count})" : $"web_ws(user:{userId.Value},offline)");
            }
            else
            {
                var openBefore = _chat.CountOpenSockets();
                await _chat.BroadcastNotificationAsync(payload);
                webSent = openBefore > 0;
                notes.Add(webSent ? "web_ws(broadcast)" : "web_ws(no_clients)");
            }
        }

        // 2. WhatsApp proactive delivery (Cloud API, external bridge, or managed QR bridge)
        if (ch is "whatsapp" or "all")
        {
            var dest = target?.Trim();
            if (string.IsNullOrWhiteSpace(dest) && userId.HasValue && userId.Value > 0)
            {
                dest = await _db.GetExternalIdForUser(userId.Value, "whatsapp");
            }
            if (string.IsNullOrWhiteSpace(dest) && (!userId.HasValue || userId.Value <= 0) && _whatsapp.AllowedNumbers.Count > 0)
            {
                dest = _whatsapp.AllowedNumbers.First();
            }

            if (!string.IsNullOrWhiteSpace(dest) && _whatsapp.Enabled)
            {
                var body = string.IsNullOrWhiteSpace(title) ? message : $"*{title}*\n{message}";
                var (ok, waMsg) = await _whatsapp.SendProactiveAsync(dest, body, imageBase64, null, ct);
                waSent = ok;
                notes.Add(ok ? $"whatsapp(+{WhatsAppBot.NormalizePhone(dest)})" : $"whatsapp_failed({waMsg})");
            }
        }

        return (webSent, waSent, string.Join(", ", notes));
    }
}
