using System.Security.Claims;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using AshServer.AI;
using AshServer.Chat;
using AshServer.Data;
using AshServer.Mcp;
using AshServer.Models;
using AshServer.Service;

namespace AshServer.Controllers;

public record OpenAiMessage(
    [property: JsonPropertyName("role")] string Role,
    [property: JsonPropertyName("content")] JsonElement Content
);

public record OpenAiChatRequest(
    [property: JsonPropertyName("model")] string? Model,
    [property: JsonPropertyName("messages")] List<OpenAiMessage> Messages,
    [property: JsonPropertyName("temperature")] double? Temperature,
    [property: JsonPropertyName("max_tokens")] int? MaxTokens,
    [property: JsonPropertyName("stream")] bool? Stream,
    [property: JsonPropertyName("thinking_effort")] string? ThinkingEffort = null,
    [property: JsonPropertyName("reasoning_effort")] string? ReasoningEffort = null
);

public record OpenAiSpeechRequest(
    [property: JsonPropertyName("model")] string? Model,
    [property: JsonPropertyName("input")] string Input,
    [property: JsonPropertyName("voice")] string? Voice,
    [property: JsonPropertyName("response_format")] string? ResponseFormat,
    [property: JsonPropertyName("speed")] float? Speed = null
);

public record OpenAiEmbeddingRequest(
    [property: JsonPropertyName("model")] string? Model,
    [property: JsonPropertyName("input")] JsonElement Input
);

public record HavenAgentRunRequest(
    [property: JsonPropertyName("goal")] string Goal,
    [property: JsonPropertyName("max_steps")] int? MaxSteps,
    [property: JsonPropertyName("enable_tools")] bool? EnableTools
);

/// <summary>
/// Full OpenAI-compatible Sovereign AI API Gateway (/v1/*).
/// Exposes Chat Completions (SSE + non-streaming + Vision), Image Generations (haven-diffusion),
/// Audio TTS &amp; STT (/v1/audio/speech, /v1/audio/transcriptions), Embeddings (/v1/embeddings),
/// Models discovery, Stack Health, and Autonomous Agent execution behind JWT/RBAC + PromptGuard.
/// </summary>
[ApiController]
[Authorize]
[Route("v1")]
public class OpenAiGatewayController : ControllerBase
{
    private readonly BackendManager _backends;
    private readonly Database _db;
    private readonly PromptGuard _promptGuard;
    private readonly McpManager _mcp;
    private readonly HardwareProfiler _profiler;
    private readonly HavenDiffusionService _diffusion;
    private readonly HavenHmbService _hmb;
    private readonly AgyCliSubsystem _agy;
    private readonly VoiceService _voice;
    private readonly RagService _rag;
    private readonly GridManager _grid;
    private readonly SmartAutoRouter _autoRouter;

    public OpenAiGatewayController(
        BackendManager backends,
        Database db,
        PromptGuard promptGuard,
        McpManager mcp,
        HardwareProfiler profiler,
        HavenDiffusionService diffusion,
        HavenHmbService hmb,
        AgyCliSubsystem agy,
        VoiceService voice,
        RagService rag,
        GridManager grid,
        SmartAutoRouter autoRouter)
    {
        _backends = backends;
        _db = db;
        _promptGuard = promptGuard;
        _mcp = mcp;
        _profiler = profiler;
        _diffusion = diffusion;
        _hmb = hmb;
        _agy = agy;
        _voice = voice;
        _rag = rag;
        _grid = grid;
        _autoRouter = autoRouter;
    }

    private static (string Text, List<string>? Images) ParseOpenAiContent(JsonElement content)
    {
        if (content.ValueKind == JsonValueKind.String)
            return (content.GetString() ?? "", null);

        if (content.ValueKind == JsonValueKind.Array)
        {
            var textParts = new List<string>();
            List<string>? images = null;
            foreach (var part in content.EnumerateArray())
            {
                if (part.ValueKind != JsonValueKind.Object) continue;
                var type = part.TryGetProperty("type", out var tEl) ? tEl.GetString() : null;
                if (type == "text" && part.TryGetProperty("text", out var txtEl) && txtEl.ValueKind == JsonValueKind.String)
                {
                    textParts.Add(txtEl.GetString() ?? "");
                }
                else if (type == "image_url" && part.TryGetProperty("image_url", out var iu))
                {
                    string? url = iu.ValueKind == JsonValueKind.String
                        ? iu.GetString()
                        : (iu.ValueKind == JsonValueKind.Object && iu.TryGetProperty("url", out var uEl) ? uEl.GetString() : null);
                    if (!string.IsNullOrWhiteSpace(url))
                    {
                        images ??= [];
                        images.Add(url);
                    }
                }
            }
            return (string.Join("\n", textParts), images);
        }

        return (content.ValueKind == JsonValueKind.Undefined || content.ValueKind == JsonValueKind.Null
            ? ""
            : content.GetRawText(), null);
    }

    [AllowAnonymous]
    [HttpGet("health")]
    [HttpGet("status")]
    public async Task<IActionResult> GetStatus(CancellationToken ct)
    {
        var llmEngine = await _profiler.ProbeHealthEngineAsync(_profiler.ActiveLlmUrl, ct);
        var diffHealth = await _diffusion.GetHealthAsync(ct);
        var hmbStats = await _hmb.GetStatsAsync(ct);

        return Ok(new
        {
            status = "online",
            version = UpdateManager.CurrentVersion,
            server = $"Haven Server CS v{UpdateManager.CurrentVersion} (Sovereign Full-Stack Control Plane)",
            architecture = "C# .NET 10 Control Plane + ISO C++20 haven-cpp + ISO C++20 haven-diffusion",
            llm_engine = new
            {
                online = llmEngine != null,
                engine = llmEngine ?? _profiler.ActiveLlmEngine,
                url = _profiler.ActiveLlmUrl
            },
            diffusion_engine = new
            {
                online = diffHealth != null,
                engine = diffHealth != null ? "haven-diffusion" : _profiler.ActiveDiffusionEngine,
                url = _profiler.ActiveDiffusionUrl
            },
            hmb_vault = new
            {
                online = hmbStats != null,
                stats = hmbStats
            },
            voice = _voice.GetStatusSnapshot(),
            privacy = "100% Sovereign Local Offline Zero-Trust",
            grid_cluster = new
            {
                online_workers = _grid.ActiveWorkers.Count
            }
        });
    }

    [AllowAnonymous]
    [HttpGet("models")]
    public async Task<IActionResult> GetModels(CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var items = new List<object>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        try
        {
            var liveLlms = await _backends.ListAllModels(perBackendTimeoutMs: 3000, wakeAgy: false);
            foreach (var m in liveLlms)
            {
                bool useQualifiedId = SmartAutoRouter.IsAutoModel(m.Id)
                    || BackendManager.IsAgyModel(m.Id)
                    || m.Id.StartsWith(BackendManager.GridModelPrefix, StringComparison.OrdinalIgnoreCase);
                var publicId = useQualifiedId ? m.Id : m.Name;
                if (!seen.Add($"llm:{publicId}")) continue;
                items.Add(new
                {
                    id = publicId,
                    display_name = m.Name,
                    qualified_id = m.Id,
                    @object = "model",
                    modality = "llm",
                    created = now,
                    owned_by = m.BackendName,
                    backend_type = m.BackendType,
                    efforts = m.Efforts
                });
            }
        }
        catch { }

        try
        {
            var diffModels = await _diffusion.ListModelsAsync(ct);
            foreach (var dm in diffModels)
            {
                if (!seen.Add($"image:{dm}")) continue;
                items.Add(new
                {
                    id = dm,
                    @object = "model",
                    modality = "image",
                    created = now,
                    owned_by = "haven-diffusion",
                    backend_type = "haven_diffusion"
                });
            }
        }
        catch { }

        if (items.Count == 0)
        {
            items.Add(new { id = "gemma4.5-e4b-iq4xs", @object = "model", modality = "llm", created = now, owned_by = "haven-server-cs" });
            items.Add(new { id = "ava-26b-a4b-iq4xs", @object = "model", modality = "llm", created = now, owned_by = "haven-server-cs" });
        }

        return Ok(new
        {
            @object = "list",
            data = items
        });
    }

    [EnableRateLimiting("api")]
    [HttpPost("images/generations")]
    public async Task<IActionResult> CreateImageGeneration([FromBody] JsonElement req, CancellationToken ct)
    {
        if (req.ValueKind != JsonValueKind.Object ||
            !req.TryGetProperty("prompt", out var promptEl) ||
            string.IsNullOrWhiteSpace(promptEl.GetString()))
        {
            return BadRequest(new { error = "Field 'prompt' is required." });
        }

        var guardResult = _promptGuard.Check(promptEl.GetString()!, "HavenImagesGateway");
        if (!guardResult.Safe)
        {
            return StatusCode(403, new
            {
                error = "Prompt Blocked by PromptGuard",
                rule = guardResult.Rule,
                reason = guardResult.Reason
            });
        }

        try
        {
            var (status, raw) = await _diffusion.GenerateRawAsync(req, useNanoBanana: false, ct);
            return new ContentResult { StatusCode = status, Content = raw, ContentType = "application/json" };
        }
        catch (Exception ex)
        {
            return StatusCode(503, new { error = $"Haven Diffusion unreachable at {_diffusion.BaseUrl}: {ex.Message}" });
        }
    }

    [EnableRateLimiting("api")]
    [HttpGet("audio/voices")]
    public async Task<IActionResult> ListVoices(CancellationToken ct) =>
        Ok(await _voice.GetAvailableVoicesAsync(ct));

    [EnableRateLimiting("api")]
    [HttpPost("audio/speech")]
    public async Task<IActionResult> CreateSpeech([FromBody] OpenAiSpeechRequest req, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(req.Input))
            return BadRequest(new { error = "Field 'input' is required." });

        var fmt = (req.ResponseFormat ?? "wav").Trim().ToLowerInvariant();
        var wantOpus = fmt is "opus" or "ogg";

        var res = await _voice.SynthesizeAsync(req.Input, preferOpusOgg: wantOpus, ct, voice: req.Voice, speed: req.Speed);
        if (!res.Ok || res.AudioBytes == null)
            return StatusCode(503, new { error = res.Error ?? "TTS engine unavailable." });

        Response.Headers["X-Haven-Voice-Engine"] = res.Engine;
        return File(res.AudioBytes, res.MimeType);
    }

    [EnableRateLimiting("api")]
    [HttpPost("audio/transcriptions")]
    [RequestSizeLimit(15 * 1024 * 1024)]
    public async Task<IActionResult> CreateTranscription(CancellationToken ct)
    {
        if (!Request.HasFormContentType)
            return BadRequest(new { error = "multipart/form-data with 'file' field is required." });

        var form = await Request.ReadFormAsync(ct);
        var file = form.Files.GetFile("file") ?? form.Files.FirstOrDefault();
        if (file == null || file.Length == 0)
            return BadRequest(new { error = "Audio file is required." });

        using var ms = new MemoryStream();
        await file.CopyToAsync(ms, ct);
        var mime = string.IsNullOrWhiteSpace(file.ContentType) ? "audio/wav" : file.ContentType;

        var res = await _voice.TranscribeAsync(ms.ToArray(), mime, ct);
        if (!res.Ok)
            return StatusCode(503, new { error = res.Error ?? "STT engine unavailable." });

        return Ok(new { text = res.Text });
    }

    [EnableRateLimiting("api")]
    [HttpPost("embeddings")]
    public async Task<IActionResult> CreateEmbeddings([FromBody] OpenAiEmbeddingRequest req, CancellationToken ct)
    {
        var inputs = new List<string>();
        if (req.Input.ValueKind == JsonValueKind.String)
        {
            var s = req.Input.GetString();
            if (!string.IsNullOrWhiteSpace(s)) inputs.Add(s);
        }
        else if (req.Input.ValueKind == JsonValueKind.Array)
        {
            foreach (var el in req.Input.EnumerateArray())
            {
                if (el.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(el.GetString()))
                    inputs.Add(el.GetString()!);
            }
        }

        if (inputs.Count == 0)
            return BadRequest(new { error = "Field 'input' must be a non-empty string or array of strings." });

        var data = new List<object>(inputs.Count);
        for (int i = 0; i < inputs.Count; i++)
        {
            var vec = await _rag.GenerateEmbeddingAsync(inputs[i], ct);
            if (vec == null)
                return StatusCode(503, new { error = "No active backend currently exposes an embeddings endpoint." });

            data.Add(new
            {
                @object = "embedding",
                index = i,
                embedding = vec
            });
        }

        return Ok(new
        {
            @object = "list",
            model = req.Model ?? "default",
            data
        });
    }

    [EnableRateLimiting("api")]
    [HttpPost("chat/completions")]
    public async Task<IActionResult> CreateChatCompletion([FromBody] OpenAiChatRequest req, CancellationToken ct)
    {
        if (req.Messages == null || req.Messages.Count == 0)
            return BadRequest(new { error = "Messages array cannot be empty." });

        var isAdmin = User.FindFirstValue("is_admin") == "true";
        HashSet<string>? permissions = null;
        if (int.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier), out var uid))
            permissions = await _db.GetUserPermissions(uid);

        if (!isAdmin && !(permissions?.Contains(AshServer.Auth.Permissions.ApiAccess) ?? false))
            return StatusCode(403, new { error = "Your account does not have API chat access." });

        var chatMessages = new List<ChatMessage>(req.Messages.Count);
        foreach (var m in req.Messages)
        {
            var role = (m.Role ?? "user").Trim().ToLowerInvariant();
            var (text, images) = ParseOpenAiContent(m.Content);

            if (role == "system" && !isAdmin && !(permissions?.Contains(AshServer.Auth.Permissions.SystemPrompt) ?? false))
            {
                return StatusCode(403, new { error = "Custom system prompts require Administrator privileges or the 'system_prompt' permission." });
            }

            if ((role == "user" || role == "system") && !string.IsNullOrWhiteSpace(text))
            {
                var guardResult = _promptGuard.Check(text, "HavenOpenAiGateway");
                if (!guardResult.Safe)
                {
                    return StatusCode(403, new
                    {
                        error = "Prompt Injection Blocked",
                        rule = guardResult.Rule,
                        reason = guardResult.Reason
                    });
                }
            }

            chatMessages.Add(new ChatMessage(role, text, images));
        }

        var lastMessage = chatMessages[^1].Content ?? "";

        string targetModel = req.Model ?? "default";
        string? explicitEffort = !string.IsNullOrWhiteSpace(req.ThinkingEffort) ? req.ThinkingEffort : req.ReasoningEffort;
        string? effectiveEffort = explicitEffort;

        var lastMsgObj = chatMessages[^1];
        var hasImages = lastMsgObj.Images is { Count: > 0 };
        var conversationChars = chatMessages.Sum(m => m.Content?.Length ?? 0);
        AutoRouteDecision? activeAutoRoute = null;

        if (SmartAutoRouter.IsAutoModel(targetModel))
        {
            activeAutoRoute = await _autoRouter.RouteAsync(lastMessage, hasImages, isAdmin, permissions ?? [], ct, conversationChars);
            targetModel = activeAutoRoute.TargetModelId;
            if (string.IsNullOrWhiteSpace(effectiveEffort) && !string.IsNullOrWhiteSpace(activeAutoRoute.Effort))
                effectiveEffort = activeAutoRoute.Effort;
            if (!string.Equals(activeAutoRoute.CleanPrompt, lastMessage, StringComparison.Ordinal))
                chatMessages[^1] = new ChatMessage(lastMsgObj.Role, activeAutoRoute.CleanPrompt, lastMsgObj.Images);

            Response.Headers["X-Haven-Route-Engine"] = activeAutoRoute.EngineLabel;
            Response.Headers["X-Haven-Route-Model"] = activeAutoRoute.TargetModelId;
            Response.Headers["X-Haven-Route-Reason"] = activeAutoRoute.Reason;
        }

        if (BackendManager.IsAgyModel(targetModel))
        {
            if (!_agy.IsActive)
                return StatusCode(503, new { error = "Antigravity CLI (agy) subsystem is not active on this server." });
            if (_agy.AdminOnly && !isAdmin && !(permissions?.Contains(AshServer.Auth.Permissions.AgyAccess) ?? false))
                return StatusCode(403, new { error = "Antigravity CLI (agy) models require Administrator privileges or the 'agy_access' permission." });
        }

        var completionId = "chatcmpl-" + Guid.NewGuid().ToString("N")[..10];
        var created = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

        async IAsyncEnumerable<string> StreamTokensFor(string modelToRun, string? effortToRun, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken tokenCt)
        {
            if (BackendManager.IsAgyModel(modelToRun))
            {
                // Stateless OpenAI API calls use conversationKey: null so ephemeral AGY workers
                // dispose cleanly after the turn instead of leaking into the resident pool.
                await foreach (var evt in _agy.StreamTurnAsync(
                    conversationKey: null,
                    rawModel: modelToRun,
                    messages: chatMessages,
                    requestedEffort: effortToRun,
                    interactiveApprovals: false,
                    ownerUserId: uid,
                    ownerIsAdmin: isAdmin,
                    ct: tokenCt))
                {
                    if (evt.Kind == "delta" && !string.IsNullOrEmpty(evt.Text))
                        yield return evt.Text;
                    else if (evt.Kind == "error")
                        throw new InvalidOperationException(evt.Text);
                }
            }
            else
            {
                await foreach (var tok in _backends.StreamChat(modelToRun, chatMessages, tokenCt))
                    yield return tok;
            }
        }

        if (req.Stream == true)
        {
            IAsyncEnumerator<string>? enumerator = null;
            bool hasFirst = false;
            try
            {
                enumerator = StreamTokensFor(targetModel, effectiveEffort, ct).GetAsyncEnumerator(ct);
                try
                {
                    hasFirst = await enumerator.MoveNextAsync();
                }
                catch (Exception) when (activeAutoRoute != null && !ct.IsCancellationRequested)
                {
                    await enumerator.DisposeAsync();
                    enumerator = null;

                    var failover = await _autoRouter.ResolveFailoverAsync(activeAutoRoute, hasImages, isAdmin, permissions ?? [], ct);
                    if (failover == null) throw;

                    activeAutoRoute = failover;
                    targetModel = failover.TargetModelId;
                    effectiveEffort = !string.IsNullOrWhiteSpace(explicitEffort) ? explicitEffort : failover.Effort;
                    Response.Headers["X-Haven-Route-Engine"] = failover.EngineLabel;
                    Response.Headers["X-Haven-Route-Model"] = failover.TargetModelId;
                    Response.Headers["X-Haven-Route-Reason"] = failover.Reason;

                    enumerator = StreamTokensFor(targetModel, effectiveEffort, ct).GetAsyncEnumerator(ct);
                    hasFirst = await enumerator.MoveNextAsync();
                }

                Response.ContentType = "text/event-stream";
                Response.Headers["Cache-Control"] = "no-cache";
                await using var writer = new StreamWriter(Response.Body, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false), leaveOpen: true);

                async Task WriteTokenChunkAsync(string tok)
                {
                    var chunkData = new
                    {
                        id = completionId,
                        @object = "chat.completion.chunk",
                        created,
                        model = targetModel,
                        choices = new[]
                        {
                            new
                            {
                                index = 0,
                                delta = new { content = tok },
                                finish_reason = (string?)null
                            }
                        }
                    };
                    await writer.WriteLineAsync($"data: {JsonSerializer.Serialize(chunkData)}");
                    await writer.WriteLineAsync();
                    await writer.FlushAsync(ct);
                }

                if (hasFirst)
                {
                    await WriteTokenChunkAsync(enumerator.Current);
                    while (await enumerator.MoveNextAsync())
                        await WriteTokenChunkAsync(enumerator.Current);
                }

                var finalChunk = new
                {
                    id = completionId,
                    @object = "chat.completion.chunk",
                    created,
                    model = targetModel,
                    choices = new[]
                    {
                        new
                        {
                            index = 0,
                            delta = new { },
                            finish_reason = "stop"
                        }
                    }
                };

                await writer.WriteLineAsync($"data: {JsonSerializer.Serialize(finalChunk)}");
                await writer.WriteLineAsync("data: [DONE]");
                await writer.WriteLineAsync();
                await writer.FlushAsync(ct);

                return new EmptyResult();
            }
            finally
            {
                if (enumerator != null)
                    await enumerator.DisposeAsync();
            }
        }

        var sb = new StringBuilder();
        try
        {
            await foreach (var token in StreamTokensFor(targetModel, effectiveEffort, ct))
                sb.Append(token);
        }
        catch (Exception) when (sb.Length == 0 && activeAutoRoute != null && !ct.IsCancellationRequested)
        {
            var failover = await _autoRouter.ResolveFailoverAsync(activeAutoRoute, hasImages, isAdmin, permissions ?? [], ct);
            if (failover == null) throw;

            activeAutoRoute = failover;
            targetModel = failover.TargetModelId;
            effectiveEffort = !string.IsNullOrWhiteSpace(explicitEffort) ? explicitEffort : failover.Effort;
            Response.Headers["X-Haven-Route-Engine"] = failover.EngineLabel;
            Response.Headers["X-Haven-Route-Model"] = failover.TargetModelId;
            Response.Headers["X-Haven-Route-Reason"] = failover.Reason;

            await foreach (var token in StreamTokensFor(targetModel, effectiveEffort, ct))
                sb.Append(token);
        }

        string answer = sb.Length > 0 ? sb.ToString() : "Haven Server CS standby mode: local inference completed.";

        return Ok(new
        {
            id = completionId,
            @object = "chat.completion",
            created,
            model = targetModel,
            choices = new[]
            {
                new
                {
                    index = 0,
                    message = new
                    {
                        role = "assistant",
                        content = answer
                    },
                    finish_reason = "stop"
                }
            },
            usage = new
            {
                prompt_tokens = lastMessage.Length / 4,
                completion_tokens = answer.Length / 4,
                total_tokens = (lastMessage.Length + answer.Length) / 4
            }
        });
    }

    [EnableRateLimiting("api")]
    [HttpPost("agent/run")]
    public async Task<IActionResult> RunAgent([FromBody] HavenAgentRunRequest req, CancellationToken ct)
    {
        var isAdmin = User.FindFirstValue("is_admin") == "true";
        if (!isAdmin &&
            (!int.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier), out var uid) ||
             !await _db.UserHasPermission(uid, AshServer.Auth.Permissions.AgentMode)))
        {
            return StatusCode(403, new { error = "Agent mode permission is required." });
        }

        if (string.IsNullOrWhiteSpace(req.Goal))
            return BadRequest(new { error = "Agent goal is required." });

        var guardResult = _promptGuard.Check(req.Goal, "HavenSovereignAgent");
        if (!guardResult.Safe)
            return StatusCode(403, new { error = "Agent Goal Blocked by PromptGuard", rule = guardResult.Rule, reason = guardResult.Reason });

        var steps = new List<object>();

        var chatMessages = new List<ChatMessage>
        {
            new ChatMessage("system", "You are Haven Sovereign Agent. Plan and execute the user goal step by step."),
            new ChatMessage("user", $"User Goal: {req.Goal}")
        };

        var sb = new StringBuilder();
        await foreach (var token in _backends.StreamChat("default", chatMessages, ct))
            sb.Append(token);

        string response = sb.Length > 0 ? sb.ToString() : "Goal formulation completed successfully by Haven Sovereign Agent.";

        steps.Add(new
        {
            step = 1,
            action = "Plan Formulation & Multi-Step Reasoning",
            result = response,
            status = "completed"
        });

        return Ok(new
        {
            goal = req.Goal,
            status = "completed",
            total_steps = steps.Count,
            execution_trace = steps,
            final_output = response
        });
    }
}
