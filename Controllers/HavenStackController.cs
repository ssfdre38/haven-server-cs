using System;
using System.Collections.Generic;
using System.Security.Claims;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using AshServer.AI;
using AshServer.Chat;
using AshServer.Personality;
using AshServer.Service;

namespace AshServer.Controllers;

/// <summary>
/// Unified Haven Full-Stack Control Plane endpoints bridging:
///   - haven-server-cs (C# .NET 10 Control Plane)
///   - haven-cpp (Bare-metal C++20 LLM + Vision + 64-bit HMB Vault)
///   - haven-diffusion (Bare-metal C++20 Diffusion + Multi-LoRA + ESRGAN)
///   - Built-in Sovereign Model Hub (1-Click Barrer Software / Hugging Face downloader)
///   - Dynamic AI Companion Personality customization (/api/companion)
/// </summary>
[ApiController]
[Route("api")]
public class HavenStackController : ControllerBase
{
    private readonly HardwareProfiler _profiler;
    private readonly BackendManager _backends;
    private readonly HavenDiffusionService _diffusion;
    private readonly HavenHmbService _hmb;
    private readonly HavenModelHubService _modelHub;
    private readonly PersonalityLoader _personality;
    private readonly PromptGuard _promptGuard;
    private readonly AgyCliSubsystem _agy;

    private bool IsAdmin => User.FindFirstValue("is_admin") == "true";

    public HavenStackController(
        HardwareProfiler profiler,
        BackendManager backends,
        HavenDiffusionService diffusion,
        HavenHmbService hmb,
        HavenModelHubService modelHub,
        PersonalityLoader personality,
        PromptGuard promptGuard,
        AgyCliSubsystem agy)
    {
        _profiler = profiler;
        _backends = backends;
        _diffusion = diffusion;
        _hmb = hmb;
        _modelHub = modelHub;
        _personality = personality;
        _promptGuard = promptGuard;
        _agy = agy;
    }

    private static async Task<T> SafeProbeAsync<T>(Func<Task<T>> probe, T fallback)
    {
        try { return await probe(); }
        catch { return fallback; }
    }

    [AllowAnonymous]
    [HttpGet("stack/status")]
    public async Task<IActionResult> GetStackStatus(CancellationToken ct)
    {
        var llmEngineTask = SafeProbeAsync(() => _profiler.ProbeHealthEngineAsync(_profiler.ActiveLlmUrl, ct), null);
        var diffHealthTask = SafeProbeAsync(() => _diffusion.GetHealthAsync(ct), null);
        var voiceEngineTask = SafeProbeAsync(() => _profiler.ProbeHealthEngineAsync(_profiler.ActiveVoiceUrl, ct), null);
        var hmbStatsTask = SafeProbeAsync(() => _hmb.GetStatsAsync(ct), null);
        var llmModelCountTask = SafeProbeAsync(async () => (await _backends.ListAllModels(perBackendTimeoutMs: 1200, wakeAgy: false)).Count, 0);
        var diffModelsTask = SafeProbeAsync(() => _diffusion.ListModelsAsync(ct), new List<string>());
        var diffLorasTask = SafeProbeAsync(() => _diffusion.ListLorasAsync(ct), new List<string>());

        await Task.WhenAll(llmEngineTask, diffHealthTask, voiceEngineTask, hmbStatsTask, llmModelCountTask, diffModelsTask, diffLorasTask);

        var llmOnline = llmEngineTask.Result != null;
        var diffOnline = diffHealthTask.Result != null;
        var voiceOnline = voiceEngineTask.Result != null;
        var hmbOnline = hmbStatsTask.Result != null;
        var llmBinPath = _profiler.FindHavenCppBinary();
        var diffBinPath = _profiler.FindHavenDiffusionBinary();
        var voiceBinPath = _profiler.FindHavenVoiceBinary();
        var llmInstalled = !string.IsNullOrEmpty(llmBinPath);
        var diffInstalled = !string.IsNullOrEmpty(diffBinPath);
        var voiceInstalled = !string.IsNullOrEmpty(voiceBinPath);

        return Ok(new
        {
            stack = "Haven Sovereign Full-Stack AI Suite",
            control_plane = new
            {
                name = "haven-server-cs",
                version = UpdateManager.CurrentVersion,
                runtime = ".NET 10"
            },
            llm = new
            {
                online = llmOnline,
                installed = llmInstalled,
                can_start = !llmOnline && llmInstalled,
                managed = _profiler.IsLlmManagedRunning,
                engine = llmEngineTask.Result ?? _profiler.ActiveLlmEngine,
                url = IsAdmin ? _profiler.ActiveLlmUrl : "",
                binary_path = IsAdmin ? llmBinPath : null,
                download_url = "https://github.com/ssfdre38/haven-cpp/releases",
                model_count = llmModelCountTask.Result
            },
            diffusion = new
            {
                online = diffOnline,
                installed = diffInstalled,
                can_start = !diffOnline && diffInstalled,
                managed = _profiler.IsDiffusionManagedRunning,
                engine = diffOnline ? "haven-diffusion" : _profiler.ActiveDiffusionEngine,
                url = IsAdmin ? _profiler.ActiveDiffusionUrl : "",
                binary_path = IsAdmin ? diffBinPath : null,
                download_url = "https://github.com/ssfdre38/haven-diffusion-cpp/releases",
                model_count = diffModelsTask.Result.Count,
                lora_count = diffLorasTask.Result.Count,
                health = IsAdmin ? diffHealthTask.Result : null
            },
            voice = new
            {
                online = voiceOnline,
                installed = voiceInstalled,
                can_start = !voiceOnline && voiceInstalled,
                managed = _profiler.IsVoiceManagedRunning,
                engine = voiceEngineTask.Result ?? _profiler.ActiveVoiceEngine,
                url = IsAdmin ? _profiler.ActiveVoiceUrl : "",
                binary_path = IsAdmin ? voiceBinPath : null,
                download_url = "https://github.com/ssfdre38/haven-voice-cpp/releases"
            },
            hmb = new
            {
                online = hmbOnline,
                stats = IsAdmin ? hmbStatsTask.Result : null
            },
            agy = IsAdmin ? _agy.GetStatusSnapshot() : _agy.GetPublicStatusSnapshot()
        });
    }

    [Authorize]
    [HttpPost("stack/engines/{engine}/start")]
    public async Task<IActionResult> StartStackEngine(string engine, CancellationToken ct)
    {
        if (!IsAdmin)
            return StatusCode(403, new { ok = false, error = "Administrator privileges are required to start local AI engines." });

        var key = (engine ?? "").Trim().ToLowerInvariant();
        EngineControlResult result = key switch
        {
            "llm" or "haven-cpp" or "haven_cpp" or "haven-server" => await _profiler.StartLlmEngineAsync(ct),
            "diffusion" or "haven-diffusion" or "haven_diffusion" or "haven-diff-server" => await _profiler.StartDiffusionEngineAsync(ct),
            "voice" or "haven-voice" or "haven_voice" or "haven-voice-server" => await _profiler.StartVoiceEngineAsync(ct),
            _ => new EngineControlResult(false, false, false, false, false, key, "", null,
                $"Unknown engine '{engine}'. Expected 'llm' (haven-cpp), 'diffusion' (haven-diffusion), or 'voice' (haven-voice).")
        };

        bool known = key is "llm" or "haven-cpp" or "haven_cpp" or "haven-server"
            or "diffusion" or "haven-diffusion" or "haven_diffusion" or "haven-diff-server"
            or "voice" or "haven-voice" or "haven_voice" or "haven-voice-server";
        var statusCode = result.Ok ? 200 : (!result.Installed && known ? 404 : 400);
        return StatusCode(statusCode, new
        {
            ok = result.Ok,
            online = result.Online,
            installed = result.Installed,
            already_running = result.AlreadyRunning,
            managed = result.Managed,
            engine = result.Engine,
            url = result.Url,
            binary_path = result.BinaryPath,
            message = result.Message,
            error = result.Ok ? null : result.Message
        });
    }

    [Authorize]
    [HttpPost("stack/engines/{engine}/stop")]
    public IActionResult StopStackEngine(string engine)
    {
        if (!IsAdmin)
            return StatusCode(403, new { ok = false, error = "Administrator privileges are required to stop local AI engines." });

        var key = (engine ?? "").Trim().ToLowerInvariant();
        EngineControlResult result = key switch
        {
            "llm" or "haven-cpp" or "haven_cpp" or "haven-server" => _profiler.StopLlmEngine(),
            "diffusion" or "haven-diffusion" or "haven_diffusion" or "haven-diff-server" => _profiler.StopDiffusionEngine(),
            "voice" or "haven-voice" or "haven_voice" or "haven-voice-server" => _profiler.StopVoiceEngine(),
            _ => new EngineControlResult(false, false, false, false, false, key, "", null,
                $"Unknown engine '{engine}'. Expected 'llm' (haven-cpp), 'diffusion' (haven-diffusion), or 'voice' (haven-voice).")
        };

        return StatusCode(result.Ok ? 200 : 409, new
        {
            ok = result.Ok,
            online = result.Online,
            installed = result.Installed,
            managed = result.Managed,
            engine = result.Engine,
            url = result.Url,
            message = result.Message,
            error = result.Ok ? null : result.Message
        });
    }

    // ── Auto-Detected Antigravity CLI (agy) Subsystem Routes ─────────────────

    [AllowAnonymous]
    [HttpGet("agy/status")]
    public IActionResult GetAgyStatus()
    {
        return Ok(IsAdmin ? _agy.GetStatusSnapshot() : _agy.GetPublicStatusSnapshot());
    }

    [Authorize]
    [HttpPut("agy/config")]
    public IActionResult UpdateAgyConfig([FromBody] JsonElement body)
    {
        if (!IsAdmin)
            return StatusCode(403, new { ok = false, error = "Administrator privileges are required to configure the Antigravity CLI subsystem." });

        static string? Str(JsonElement el, params string[] keys)
        {
            if (el.ValueKind != JsonValueKind.Object) return null;
            foreach (var k in keys)
                if (el.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.String)
                    return v.GetString();
            return null;
        }
        static bool? Bool(JsonElement el, params string[] keys)
        {
            if (el.ValueKind != JsonValueKind.Object) return null;
            foreach (var k in keys)
                if (el.TryGetProperty(k, out var v) && (v.ValueKind == JsonValueKind.True || v.ValueKind == JsonValueKind.False))
                    return v.GetBoolean();
            return null;
        }
        static int? Int(JsonElement el, params string[] keys)
        {
            if (el.ValueKind != JsonValueKind.Object) return null;
            foreach (var k in keys)
                if (el.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var n))
                    return n;
            return null;
        }
        static List<string>? StrList(JsonElement el, params string[] keys)
        {
            if (el.ValueKind != JsonValueKind.Object) return null;
            foreach (var k in keys)
            {
                if (!el.TryGetProperty(k, out var v)) continue;
                if (v.ValueKind == JsonValueKind.Array)
                {
                    var list = new List<string>();
                    foreach (var item in v.EnumerateArray())
                        if (item.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(item.GetString()))
                            list.Add(item.GetString()!.Trim());
                    return list;
                }
                if (v.ValueKind == JsonValueKind.String)
                {
                    var raw = v.GetString() ?? "";
                    return raw.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
                }
            }
            return null;
        }

        var (ok, message) = _agy.UpdateConfig(
            enabled: Bool(body, "enabled"),
            permissionMode: Str(body, "permission_mode", "permissionMode"),
            effort: Str(body, "effort"),
            workspaceDir: Str(body, "workspace_dir", "workspaceDir"),
            adminOnly: Bool(body, "admin_only", "adminOnly"),
            maxWorkers: Int(body, "max_workers", "maxWorkers"),
            syncIntervalMinutes: Int(body, "sync_interval_minutes", "syncIntervalMinutes"),
            transportMode: Str(body, "transport_mode", "transportMode"),
            protectHavenFiles: Bool(body, "protect_haven_files", "protectHavenFiles"),
            additionalDirs: StrList(body, "additional_dirs", "additionalDirs"),
            allowRules: StrList(body, "allow_rules", "allowRules"),
            askRules: StrList(body, "ask_rules", "askRules"),
            denyRules: StrList(body, "deny_rules", "denyRules"));

        if (!ok) return BadRequest(new { ok = false, error = message });
        return Ok(new { ok = true, message, status = _agy.GetStatusSnapshot() });
    }

    [Authorize]
    [HttpGet("agy/approvals")]
    public IActionResult GetPendingAgyApprovals()
    {
        int.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier), out var uid);
        return Ok(new
        {
            ok = true,
            approvals = _agy.GetPendingApprovalsSnapshot(uid, IsAdmin)
        });
    }

    [Authorize]
    [HttpPost("agy/approvals/{approvalId}")]
    public IActionResult ResolveAgyApproval(string approvalId, [FromBody] JsonElement body)
    {
        int.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier), out var uid);
        bool approve = false;
        string? optionId = null;
        bool rememberRule = false;

        if (body.ValueKind == JsonValueKind.Object)
        {
            if (body.TryGetProperty("approve", out var aEl) && (aEl.ValueKind == JsonValueKind.True || aEl.ValueKind == JsonValueKind.False))
                approve = aEl.GetBoolean();
            if (body.TryGetProperty("option_id", out var oEl) && oEl.ValueKind == JsonValueKind.String)
                optionId = oEl.GetString();
            else if (body.TryGetProperty("optionId", out var oEl2) && oEl2.ValueKind == JsonValueKind.String)
                optionId = oEl2.GetString();
            if (body.TryGetProperty("remember_rule", out var rEl) && (rEl.ValueKind == JsonValueKind.True || rEl.ValueKind == JsonValueKind.False))
                rememberRule = rEl.GetBoolean();
            else if (body.TryGetProperty("rememberRule", out var rEl2) && (rEl2.ValueKind == JsonValueKind.True || rEl2.ValueKind == JsonValueKind.False))
                rememberRule = rEl2.GetBoolean();
        }

        if (string.Equals(optionId, "allow", StringComparison.OrdinalIgnoreCase))
            approve = true;

        var (ok, message, savedRule) = _agy.ResolvePermission(approvalId, optionId, approve, uid, IsAdmin, rememberRule);
        if (!ok) return BadRequest(new { ok = false, error = message });
        return Ok(new { ok = true, message, saved_rule = savedRule });
    }

    [Authorize]
    [HttpPost("agy/wake")]
    public async Task<IActionResult> WakeAgy([FromQuery] bool force = false, CancellationToken ct = default)
    {
        if (!_agy.IsActive)
            return Ok(new { ok = false, woken = false, status = _agy.GetStatusSnapshot() });
        var woken = await _agy.WakeAsync("ui_wake", forceRecheck: force && IsAdmin, ct);
        return Ok(new { ok = true, woken, status = _agy.GetStatusSnapshot() });
    }

    [Authorize]
    [HttpPost("agy/sleep")]
    public IActionResult SleepAgy()
    {
        if (!IsAdmin)
            return StatusCode(403, new { ok = false, error = "Administrator privileges required." });
        var (sleeping, recycled, busy) = _agy.SleepNow("manual");
        return Ok(new { ok = true, sleeping, recycled, busy, status = _agy.GetStatusSnapshot() });
    }

    [Authorize]
    [HttpPost("agy/refresh-models")]
    public async Task<IActionResult> RefreshAgyModels(CancellationToken ct)
    {
        if (!IsAdmin)
            return StatusCode(403, new { ok = false, error = "Administrator privileges required." });
        await _agy.WakeAsync("admin_refresh", forceRecheck: true, ct);
        return Ok(new { ok = true, count = _agy.GetModelGroupsSnapshot().Count, status = _agy.GetStatusSnapshot() });
    }

    [Authorize]
    [HttpPost("agy/workers/recycle")]
    public IActionResult RecycleAgyWorkers()
    {
        if (!IsAdmin)
            return StatusCode(403, new { ok = false, error = "Administrator privileges required." });
        var recycled = _agy.RecycleAllWorkers();
        return Ok(new { ok = true, recycled, status = _agy.GetStatusSnapshot() });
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
        if (!IsAdmin)
            return StatusCode(403, new { ok = false, error = "Administrator privileges are required to load LLM models." });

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
        if (!IsAdmin)
            return StatusCode(403, new { ok = false, error = "Administrator privileges are required to write to the shared 64-bit HMB vault." });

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

    // ── Built-In Sovereign Model Hub (1-Click Downloader) ─────────────────────

    [Authorize]
    [HttpGet("models/hub")]
    public IActionResult GetModelHub()
    {
        return Ok(_modelHub.GetHubOverview(includeHostPaths: IsAdmin));
    }

    [Authorize]
    [HttpGet("models/hub/downloads")]
    public IActionResult GetModelHubDownloads()
    {
        return Ok(new { downloads = _modelHub.GetDownloadsSnapshot() });
    }

    [Authorize]
    [HttpPost("models/hub/download")]
    public IActionResult StartModelDownload([FromBody] JsonElement body)
    {
        if (!IsAdmin)
            return StatusCode(403, new { ok = false, error = "Administrator privileges are required to download models to the server." });

        static string? GetStr(JsonElement el, params string[] keys)
        {
            if (el.ValueKind != JsonValueKind.Object) return null;
            foreach (var k in keys)
                if (el.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.String)
                    return v.GetString();
            return null;
        }
        static bool? GetBool(JsonElement el, params string[] keys)
        {
            if (el.ValueKind != JsonValueKind.Object) return null;
            foreach (var k in keys)
                if (el.TryGetProperty(k, out var v) && (v.ValueKind == JsonValueKind.True || v.ValueKind == JsonValueKind.False))
                    return v.GetBoolean();
            return null;
        }

        var autoLoad = GetBool(body, "auto_load", "autoLoad") ?? true;
        var starterPack = GetBool(body, "starter_pack", "starterPack") ?? false;
        var modelId = GetStr(body, "model_id", "modelId");
        var url = GetStr(body, "url");
        var category = GetStr(body, "category") ?? "llm";

        if (starterPack)
        {
            var profile = _profiler.LastProfile ?? _profiler.ProfileSystem();
            var ramGb = profile.TotalRamGb;
            var llmId = ramGb >= 24 ? "ava-4.5-26b-vision"
                      : ramGb >= 10 ? "gemma4.5-e4b-vision"
                      : ramGb >= 8  ? "gemma4.5-e2b-vision"
                      : "gemma4.5-e2b-haven-turbo";

            var r1 = _modelHub.StartCuratedDownload(llmId, autoLoad: true);
            var r2 = _modelHub.StartCuratedDownload("dreamshaper8-lcm-safetensors", autoLoad: false);
            return Ok(new
            {
                ok = r1.Ok && r2.Ok,
                jobs = new[] { r1.Job, r2.Job },
                message = $"Started Sovereign Starter Pack ({r1.Job?.Name} + {r2.Job?.Name})."
            });
        }

        if (!string.IsNullOrWhiteSpace(modelId))
        {
            var (ok, err, job) = _modelHub.StartCuratedDownload(modelId, autoLoad);
            if (!ok) return BadRequest(new { ok = false, error = err });
            return Ok(new { ok = true, job });
        }

        if (!string.IsNullOrWhiteSpace(url))
        {
            var (ok, err, job) = _modelHub.StartCustomDownload(url, category, autoLoad);
            if (!ok) return BadRequest(new { ok = false, error = err });
            return Ok(new { ok = true, job });
        }

        return BadRequest(new { ok = false, error = "Provide 'model_id', 'url', or 'starter_pack: true'." });
    }

    [Authorize]
    [HttpPost("models/hub/cancel/{jobId}")]
    public IActionResult CancelModelDownload(string jobId)
    {
        if (!IsAdmin)
            return StatusCode(403, new { ok = false, error = "Administrator privileges required." });

        var cancelled = _modelHub.CancelDownload(jobId);
        return Ok(new { ok = cancelled, job_id = jobId });
    }

    public record ActivateModelRequest(string Model);

    [Authorize]
    [HttpPost("models/hub/activate")]
    public async Task<IActionResult> ActivateInstalledModel([FromBody] ActivateModelRequest req, CancellationToken ct)
    {
        if (!IsAdmin)
            return StatusCode(403, new { ok = false, error = "Administrator privileges required." });

        if (string.IsNullOrWhiteSpace(req.Model))
            return BadRequest(new { ok = false, error = "Field 'model' is required." });

        var (ok, message) = await _modelHub.ActivateInstalledModelAsync(req.Model, ct);
        return ok ? Ok(new { ok = true, message }) : StatusCode(400, new { ok = false, error = message });
    }

    [Authorize]
    [HttpDelete("models/hub/local")]
    public IActionResult DeleteInstalledModel([FromQuery] string model)
    {
        if (!IsAdmin)
            return StatusCode(403, new { ok = false, error = "Administrator privileges required." });

        var (ok, message) = _modelHub.DeleteInstalledModel(model);
        return ok ? Ok(new { ok = true, message }) : StatusCode(400, new { ok = false, error = message });
    }

    // ── Dynamic AI Companion Identity & Personality ───────────────────────────

    [AllowAnonymous]
    [HttpGet("companion")]
    public IActionResult GetCompanion()
    {
        var p = _personality.GetProfile();
        if (User?.Identity?.IsAuthenticated != true)
        {
            return Ok(new
            {
                name = p.Name,
                avatar = p.Avatar,
                tagline = p.Tagline
            });
        }

        return Ok(new
        {
            name = p.Name,
            avatar = p.Avatar,
            tagline = p.Tagline,
            personality = p.Personality,
            traits = p.Traits ?? new List<string>(),
            system_prompt = p.SystemPrompt
        });
    }

    [Authorize]
    [HttpPut("companion")]
    public IActionResult UpdateCompanion([FromBody] JsonElement body)
    {
        if (!IsAdmin)
            return StatusCode(403, new { ok = false, error = "Administrator privileges are required to update companion personality." });

        static string? Str(JsonElement el, params string[] keys)
        {
            if (el.ValueKind != JsonValueKind.Object) return null;
            foreach (var k in keys)
                if (el.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.String)
                    return v.GetString();
            return null;
        }

        var current = _personality.GetProfile();
        var traits = current.Traits ?? new List<string>();
        if (body.ValueKind == JsonValueKind.Object && body.TryGetProperty("traits", out var traitsEl))
        {
            if (traitsEl.ValueKind == JsonValueKind.Array)
            {
                traits = traitsEl.EnumerateArray()
                    .Where(x => x.ValueKind == JsonValueKind.String)
                    .Select(x => x.GetString() ?? "")
                    .Where(s => !string.IsNullOrWhiteSpace(s))
                    .ToList();
            }
            else if (traitsEl.ValueKind == JsonValueKind.String)
            {
                traits = (traitsEl.GetString() ?? "")
                    .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .ToList();
            }
        }

        var updated = new SoulConfig
        {
            Name = Str(body, "name") ?? current.Name,
            Avatar = Str(body, "avatar") ?? current.Avatar,
            Tagline = Str(body, "tagline") ?? current.Tagline,
            Personality = Str(body, "personality") ?? current.Personality,
            Traits = traits,
            SystemPrompt = Str(body, "system_prompt", "systemPrompt") ?? current.SystemPrompt
        };

        _personality.Save(updated);
        _agy.RecycleIdleWorkers("companion_updated");
        var saved = _personality.GetProfile();
        return Ok(new
        {
            ok = true,
            companion = new
            {
                name = saved.Name,
                avatar = saved.Avatar,
                tagline = saved.Tagline,
                personality = saved.Personality,
                traits = saved.Traits ?? new List<string>(),
                system_prompt = saved.SystemPrompt
            }
        });
    }
}
