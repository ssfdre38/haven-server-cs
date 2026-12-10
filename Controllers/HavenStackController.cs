using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using AshServer.AI;
using AshServer.Chat;

namespace AshServer.Controllers;

/// <summary>
/// Unified Haven Full-Stack Control Plane endpoints bridging:
///   - haven-server-cs (C# .NET 10 Control Plane)
///   - haven-cpp (Bare-metal C++20 LLM + Vision + 64-bit HMB Vault)
///   - haven-diffusion (Bare-metal C++20 Diffusion + Multi-LoRA + ESRGAN)
/// </summary>
[ApiController]
[Route("api")]
public class HavenStackController : ControllerBase
{
    private readonly HardwareProfiler _profiler;
    private readonly BackendManager _backends;
    private readonly HavenDiffusionService _diffusion;
    private readonly HavenHmbService _hmb;
    private readonly PromptGuard _promptGuard;

    public HavenStackController(
        HardwareProfiler profiler,
        BackendManager backends,
        HavenDiffusionService diffusion,
        HavenHmbService hmb,
        PromptGuard promptGuard)
    {
        _profiler = profiler;
        _backends = backends;
        _diffusion = diffusion;
        _hmb = hmb;
        _promptGuard = promptGuard;
    }

    [AllowAnonymous]
    [HttpGet("stack/status")]
    public async Task<IActionResult> GetStackStatus(CancellationToken ct)
    {
        var llmEngineTask = _profiler.ProbeHealthEngineAsync(_profiler.ActiveLlmUrl, ct);
        var diffHealthTask = _diffusion.GetHealthAsync(ct);
        var hmbStatsTask = _hmb.GetStatsAsync(ct);
        var llmModelsTask = _backends.ListAllModels(perBackendTimeoutMs: 1200);
        var diffModelsTask = _diffusion.ListModelsAsync(ct);
        var diffLorasTask = _diffusion.ListLorasAsync(ct);

        await Task.WhenAll(llmEngineTask, diffHealthTask, hmbStatsTask, llmModelsTask, diffModelsTask, diffLorasTask);

        var llmOnline = llmEngineTask.Result != null;
        var diffOnline = diffHealthTask.Result != null;
        var hmbOnline = hmbStatsTask.Result != null;

        return Ok(new
        {
            stack = "Haven Sovereign Full-Stack AI Suite",
            control_plane = new
            {
                name = "haven-server-cs",
                version = "2.0.0",
                runtime = ".NET 10"
            },
            llm = new
            {
                online = llmOnline,
                engine = llmEngineTask.Result ?? _profiler.ActiveLlmEngine,
                url = _profiler.ActiveLlmUrl,
                model_count = llmModelsTask.Result.Count
            },
            diffusion = new
            {
                online = diffOnline,
                engine = diffOnline ? "haven-diffusion" : _profiler.ActiveDiffusionEngine,
                url = _profiler.ActiveDiffusionUrl,
                model_count = diffModelsTask.Result.Count,
                lora_count = diffLorasTask.Result.Count,
                health = diffHealthTask.Result
            },
            hmb = new
            {
                online = hmbOnline,
                stats = hmbStatsTask.Result
            }
        });
    }

    // ── Diffusion Proxy Routes ────────────────────────────────────────────────

    [AllowAnonymous]
    [HttpGet("diffusion/models")]
    public async Task<IActionResult> GetDiffusionModels(CancellationToken ct)
    {
        var models = await _diffusion.ListModelsAsync(ct);
        return Ok(new { models, url = _diffusion.BaseUrl });
    }

    [AllowAnonymous]
    [HttpGet("diffusion/loras")]
    public async Task<IActionResult> GetDiffusionLoras(CancellationToken ct)
    {
        var loras = await _diffusion.ListLorasAsync(ct);
        return Ok(new { loras, url = _diffusion.BaseUrl });
    }

    [Authorize]
    [HttpGet("diffusion/gallery")]
    public async Task<IActionResult> GetDiffusionGallery(CancellationToken ct)
    {
        var images = await _diffusion.ListGalleryAsync(ct);
        return Ok(new { images });
    }

    [Authorize]
    [HttpGet("diffusion/gallery/{filename}")]
    public async Task<IActionResult> GetDiffusionGalleryFile(string filename, CancellationToken ct)
    {
        var (bytes, contentType) = await _diffusion.GetGalleryImageAsync(filename, ct);
        if (bytes == null) return NotFound(new { error = "Gallery image not found." });
        return File(bytes, contentType);
    }

    [Authorize]
    [HttpPost("diffusion/generate")]
    public async Task<IActionResult> GenerateImage([FromBody] JsonElement body, [FromQuery] bool nb = false, CancellationToken ct = default)
    {
        if (body.ValueKind != JsonValueKind.Object ||
            !body.TryGetProperty("prompt", out var promptEl) ||
            string.IsNullOrWhiteSpace(promptEl.GetString()))
            return BadRequest(new { error = "Field 'prompt' is required." });

        var guard = _promptGuard.Check(promptEl.GetString()!, "HavenDiffusion");
        if (!guard.Safe)
            return StatusCode(403, new { error = "Prompt blocked by PromptGuard", rule = guard.Rule, reason = guard.Reason });

        try
        {
            var (status, raw) = await _diffusion.GenerateRawAsync(body, nb, ct);
            return new ContentResult { StatusCode = status, Content = raw, ContentType = "application/json" };
        }
        catch (Exception ex)
        {
            return StatusCode(503, new { error = $"Haven Diffusion offline at {_diffusion.BaseUrl}: {ex.Message}" });
        }
    }

    [Authorize]
    [HttpPost("diffusion/upscale")]
    public async Task<IActionResult> UpscaleImage([FromBody] JsonElement body, CancellationToken ct = default)
    {
        try
        {
            var (status, raw) = await _diffusion.UpscaleRawAsync(body, ct);
            return new ContentResult { StatusCode = status, Content = raw, ContentType = "application/json" };
        }
        catch (Exception ex)
        {
            return StatusCode(503, new { error = $"Haven Diffusion offline at {_diffusion.BaseUrl}: {ex.Message}" });
        }
    }

    // ── Live haven-cpp Model Hot-Swap ────────────────────────────────────────

    public record LoadLlmModelRequest(string Model);

    [Authorize]
    [HttpPost("llm/load")]
    public async Task<IActionResult> LoadLlmModel([FromBody] LoadLlmModelRequest req, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(req.Model))
            return BadRequest(new { ok = false, error = "Field 'model' is required." });

        try
        {
            var (status, raw) = await _hmb.LoadLlmModelAsync(req.Model, ct);
            return new ContentResult { StatusCode = status, Content = raw, ContentType = "application/json" };
        }
        catch (Exception ex)
        {
            return StatusCode(503, new { ok = false, error = $"haven-cpp unreachable at {_hmb.BaseUrl}: {ex.Message}" });
        }
    }

    // ── Shared 64-bit HMB Vault Routes ────────────────────────────────────────

    [AllowAnonymous]
    [HttpGet("hmb/stats")]
    public async Task<IActionResult> GetHmbStats(CancellationToken ct)
    {
        var stats = await _hmb.GetStatsAsync(ct);
        if (stats == null)
            return StatusCode(503, new { ok = false, error = "64-bit HMB vault offline." });
        return Ok(stats);
    }

    [Authorize]
    [HttpGet("hmb/search")]
    public async Task<IActionResult> SearchHmb([FromQuery] string q = "", CancellationToken ct = default)
    {
        try
        {
            var (status, raw) = await _hmb.SearchRawAsync(q, ct);
            return new ContentResult { StatusCode = status, Content = raw, ContentType = "application/json" };
        }
        catch (Exception ex)
        {
            return StatusCode(503, new { ok = false, error = $"HMB search failed: {ex.Message}" });
        }
    }

    public record SaveHmbRequest(string Concept, string Content, string? Category);

    [Authorize]
    [HttpPost("hmb/memories")]
    public async Task<IActionResult> SaveHmb([FromBody] SaveHmbRequest req, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(req.Content))
            return BadRequest(new { ok = false, error = "Memory content is required." });

        try
        {
            var (status, raw) = await _hmb.SaveRawAsync(req.Concept, req.Content, req.Category ?? "EPISODIC", ct);
            return new ContentResult { StatusCode = status, Content = raw, ContentType = "application/json" };
        }
        catch (Exception ex)
        {
            return StatusCode(503, new { ok = false, error = $"HMB save failed: {ex.Message}" });
        }
    }
}
