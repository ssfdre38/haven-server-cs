using System.Text.Json;
using AshServer.AI;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace AshServer.Controllers;

[ApiController]
[Route("api/voice")]
public sealed class VoiceController : ControllerBase
{
    private readonly VoiceService _voice;

    public VoiceController(VoiceService voice)
    {
        _voice = voice;
    }

    [AllowAnonymous]
    [HttpGet("status")]
    public async Task<IActionResult> GetStatus(CancellationToken ct) => Ok(await _voice.GetStatusSnapshotAsync(ct));

    [AllowAnonymous]
    [HttpGet("voices")]
    public async Task<IActionResult> GetVoices(CancellationToken ct) => Ok(await _voice.GetAvailableVoicesAsync(ct));

    [Authorize]
    [HttpPost("transcribe")]
    [RequestSizeLimit(15 * 1024 * 1024)]
    public async Task<IActionResult> Transcribe(CancellationToken ct)
    {
        byte[]? bytes = null;
        string mime = "audio/webm";

        if (Request.HasFormContentType)
        {
            var form = await Request.ReadFormAsync(ct);
            var file = form.Files.FirstOrDefault();
            if (file == null || file.Length == 0)
                return BadRequest(new { ok = false, error = "Audio file is required." });
            using var ms = new MemoryStream();
            await file.CopyToAsync(ms, ct);
            bytes = ms.ToArray();
            mime = string.IsNullOrWhiteSpace(file.ContentType) ? "audio/webm" : file.ContentType;
        }
        else
        {
            using var doc = await JsonDocument.ParseAsync(Request.Body, cancellationToken: ct);
            var root = doc.RootElement;
            var b64 = root.TryGetProperty("audio_base64", out var bEl) ? bEl.GetString() : null;
            mime = root.TryGetProperty("mime_type", out var mEl) ? mEl.GetString() ?? "audio/webm" : "audio/webm";
            if (string.IsNullOrWhiteSpace(b64))
                return BadRequest(new { ok = false, error = "audio_base64 is required." });
            var comma = b64.IndexOf("base64,", StringComparison.OrdinalIgnoreCase);
            if (comma >= 0) b64 = b64[(comma + 7)..];
            bytes = Convert.FromBase64String(b64);
        }

        var res = await _voice.TranscribeAsync(bytes, mime, ct);
        if (!res.Ok)
            return StatusCode(503, new { ok = false, engine = res.Engine, error = res.Error });
        return Ok(new { ok = true, text = res.Text, engine = res.Engine });
    }

    public sealed record SpeakRequest(string Text, string? Format = "wav", string? Voice = null, float? Speed = null);

    [Authorize]
    [HttpPost("speak")]
    public async Task<IActionResult> Speak([FromBody] SpeakRequest req, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(req.Text))
            return BadRequest(new { ok = false, error = "Text is required." });

        var wantOpus = string.Equals(req.Format, "ogg", StringComparison.OrdinalIgnoreCase) ||
                       string.Equals(req.Format, "opus", StringComparison.OrdinalIgnoreCase);

        var res = await _voice.SynthesizeAsync(req.Text, preferOpusOgg: wantOpus, ct, voice: req.Voice, speed: req.Speed);
        if (!res.Ok || res.AudioBytes == null)
            return StatusCode(503, new { ok = false, engine = res.Engine, error = res.Error ?? "TTS unavailable." });

        Response.Headers["X-Haven-Voice-Engine"] = res.Engine;
        return File(res.AudioBytes, res.MimeType);
    }
}
