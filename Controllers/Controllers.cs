using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using AshServer.AI;
using AshServer.Auth;
using AshServer.Data;
using AshServer.Mcp;
using AshServer.Models;
using AshServer.Service;
using System.Diagnostics;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace AshServer.Controllers;

[ApiController]
[Route("api/auth")]
public class AuthController : ControllerBase
{
    private readonly AuthService _auth;
    private readonly Database _db;
    private readonly IConfiguration _config;

    public AuthController(AuthService auth, Database db, IConfiguration config)
    {
        _auth = auth;
        _db = db;
        _config = config;
    }

    [HttpGet("config")]
    public async Task<IActionResult> GetConfig() => Ok(new
    {
        require_auth = _config.GetValue("RequireAuth", true),
        allow_registration = _config.GetValue("AllowRegistration", true),
        has_users = (await _db.CountUsers()) > 0,
        version = UpdateManager.CurrentVersion
    });

    [EnableRateLimiting("auth")]
    [HttpPost("register")]
    public async Task<IActionResult> Register([FromForm] RegisterRequest req)
    {
        if (!_config.GetValue("AllowRegistration", true))
            return BadRequest(new { error = "Registration is disabled" });

        // Prevent remote first-user Admin takeover on fresh 0.0.0.0 installs
        if ((await _db.CountUsers()) == 0)
        {
            var remoteIp = HttpContext.Connection.RemoteIpAddress;
            if (remoteIp != null && remoteIp.IsIPv4MappedToIPv6)
                remoteIp = remoteIp.MapToIPv4();
            var isLoopback = remoteIp != null && System.Net.IPAddress.IsLoopback(remoteIp);
            var expectedToken = Environment.GetEnvironmentVariable("HAVEN_BOOTSTRAP_TOKEN")
                ?? _config["BootstrapToken"]
                ?? "";
            var suppliedToken = Request.Headers["X-Bootstrap-Token"].FirstOrDefault() ?? "";
            var tokenValid = !string.IsNullOrWhiteSpace(expectedToken)
                && expectedToken.Length == suppliedToken.Length
                && CryptographicOperations.FixedTimeEquals(
                    Encoding.UTF8.GetBytes(expectedToken),
                    Encoding.UTF8.GetBytes(suppliedToken));

            if (!isLoopback && !tokenValid)
            {
                return StatusCode(StatusCodes.Status403Forbidden, new
                {
                    error = "Initial administrator setup must come from localhost or provide a valid X-Bootstrap-Token (or use --create-admin CLI)."
                });
            }
        }

        var (user, error) = await _auth.Register(req.Username, req.Password, req.Email);
        if (error != null) return BadRequest(new { error });

        var token = _auth.GenerateToken(user!);
        return Ok(new LoginResponse(token, await _auth.ToInfoWithPerms(user!)));
    }

    [EnableRateLimiting("auth")]
    [HttpPost("login")]
    public async Task<IActionResult> Login([FromForm] LoginRequest req)
    {
        var (user, error) = await _auth.Login(req.Username, req.Password);
        if (error != null) return Unauthorized(new { error });

        var token = _auth.GenerateToken(user!);
        return Ok(new LoginResponse(token, await _auth.ToInfoWithPerms(user!)));
    }

    [HttpGet("me")]
    [Authorize]
    public async Task<IActionResult> Me()
    {
        var userId = int.Parse(User.FindFirstValue(ClaimTypes.NameIdentifier)!);
        var user = await _db.GetUserById(userId);
        if (user == null) return Unauthorized();
        return Ok(new { user = await _auth.ToInfoWithPerms(user) });
    }

    [HttpGet("me/permissions")]
    [Authorize]
    public async Task<IActionResult> MyPermissions()
    {
        var userId = int.Parse(User.FindFirstValue(ClaimTypes.NameIdentifier)!);
        var user = await _db.GetUserById(userId);
        if (user == null) return Unauthorized();
        var perms = user.IsAdmin
            ? AshServer.Auth.Permissions.All.ToList()
            : [.. (await _db.GetUserPermissions(userId))];
        var roles = await _db.GetUserRoleNames(userId);
        return Ok(new { permissions = perms, roles, is_admin = user.IsAdmin });
    }

    [HttpPatch("me/email")]
    [Authorize]
    public async Task<IActionResult> UpdateEmail([FromBody] ChangeEmailRequest req)
    {
        var userId = int.Parse(User.FindFirstValue(ClaimTypes.NameIdentifier)!);
        await _db.UpdateUserEmail(userId, req.Email);
        return Ok(new { ok = true });
    }

    [HttpPatch("me/password")]
    [Authorize]
    public async Task<IActionResult> UpdatePassword([FromBody] ChangePasswordRequest req)
    {
        var userId = int.Parse(User.FindFirstValue(ClaimTypes.NameIdentifier)!);
        var user = await _db.GetUserById(userId);
        if (user == null) return Unauthorized();
        if (!_auth.VerifyPassword(req.CurrentPassword, user.PasswordHash))
            return BadRequest(new { error = "Current password is incorrect" });
        var hash = _auth.HashPassword(req.NewPassword);
        await _db.UpdateUserPassword(userId, hash);
        return Ok(new { ok = true });
    }
}

[ApiController]
[Route("api/conversations")]
[Authorize]
public class ConversationsController : ControllerBase
{
    private readonly Database _db;

    public ConversationsController(Database db) { _db = db; }

    private int UserId => int.Parse(User.FindFirstValue(ClaimTypes.NameIdentifier)!);
    private bool IsAdmin => User.FindFirstValue("is_admin") == "true";

    [HttpGet]
    public async Task<IActionResult> List() =>
        Ok(await _db.GetConversations(UserId));

    [HttpPost]
    public async Task<IActionResult> Create([FromBody] Dictionary<string, string>? body)
    {
        var title = body?.GetValueOrDefault("title") ?? "New Conversation";
        var id = await _db.CreateConversation(UserId, title);
        return Ok(new { id, title });
    }

    [HttpGet("{id}")]
    public async Task<IActionResult> Get(string id)
    {
        var conv = await _db.GetConversation(id, UserId);
        return conv == null ? NotFound() : Ok(conv);
    }

    [HttpGet("{id}/messages")]
    public async Task<IActionResult> GetMessages(string id)
    {
        var conv = await _db.GetConversation(id, UserId);
        if (conv == null) return NotFound();
        return Ok(await _db.GetMessages(id));
    }

    [HttpDelete("{id}")]
    public async Task<IActionResult> Delete(string id)
    {
        await _db.DeleteConversation(id, UserId);
        return Ok(new { ok = true });
    }

    [HttpPatch("{id}")]
    public async Task<IActionResult> Rename(string id, [FromBody] Dictionary<string, string> body)
    {
        var title = body.GetValueOrDefault("title") ?? "";
        if (string.IsNullOrEmpty(title)) return BadRequest(new { error = "title required" });
        await _db.RenameConversation(id, UserId, title);
        return Ok(new { ok = true });
    }

    [HttpGet("{id}/export")]
    public async Task<IActionResult> Export(string id, [FromQuery] string format = "json")
    {
        if (!IsAdmin && !await _db.UserHasPermission(UserId, AshServer.Auth.Permissions.HistoryExport))
            return StatusCode(403, new { error = "You do not have permission to export conversation history." });

        var conv = await _db.GetConversation(id, UserId);
        if (conv == null) return NotFound();
        var messages = await _db.GetMessages(id);
        var safeTitle = string.Join("_", (conv.Title ?? "conversation").Split(System.IO.Path.GetInvalidFileNameChars()));

        return format.ToLower() switch
        {
            "md" => File(System.Text.Encoding.UTF8.GetBytes(ToMarkdown(conv, messages)), "text/markdown", $"{safeTitle}.md"),
            "txt" => File(System.Text.Encoding.UTF8.GetBytes(ToPlainText(conv, messages)), "text/plain", $"{safeTitle}.txt"),
            _ => File(System.Text.Encoding.UTF8.GetBytes(System.Text.Json.JsonSerializer.Serialize(
                    new { conversation = conv, messages },
                    new System.Text.Json.JsonSerializerOptions { WriteIndented = true })),
                "application/json", $"{safeTitle}.json")
        };
    }

    [HttpGet("search")]
    public async Task<IActionResult> Search([FromQuery] string q, [FromQuery] int limit = 20)
    {
        if (string.IsNullOrWhiteSpace(q)) return BadRequest(new { error = "q required" });
        var results = await _db.SearchConversations(UserId, q, Math.Min(limit, 100));
        return Ok(results.Select(r => new
        {
            conversation = r.Conv,
            match = new { r.Msg.Role, r.Msg.Content, r.Msg.CreatedAt }
        }));
    }

    private static string ToMarkdown(Conversation conv, List<Message> messages)
    {
        var sb = new System.Text.StringBuilder();
        sb.AppendLine($"# {conv.Title}");
        sb.AppendLine($"> Exported from Haven Server CS — {conv.CreatedAt}");
        sb.AppendLine();
        foreach (var m in messages)
        {
            sb.AppendLine(m.Role == "user" ? "**You:**" : "**Assistant:**");
            sb.AppendLine();
            sb.AppendLine(m.Content);
            sb.AppendLine();
        }
        return sb.ToString();
    }

    private static string ToPlainText(Conversation conv, List<Message> messages)
    {
        var sb = new System.Text.StringBuilder();
        sb.AppendLine(conv.Title);
        sb.AppendLine(new string('-', (conv.Title ?? "").Length));
        sb.AppendLine();
        foreach (var m in messages)
        {
            sb.AppendLine($"{(m.Role == "user" ? "You" : "Assistant")}: {m.Content}");
            sb.AppendLine();
        }
        return sb.ToString();
    }
}

[ApiController]
[Route("api")]
public class ModelsController : ControllerBase
{
    private readonly AshServer.AI.BackendManager _backends;
    private readonly IConfiguration _config;
    private readonly IWebHostEnvironment _env;
    private readonly Database _db;
    private readonly AshServer.Plugins.PluginManager _plugins;
    private readonly AshServer.Personality.PersonalityLoader _personality;
    private readonly AshServer.AI.RagService _ragService;
    private readonly AshServer.AI.AgyCliSubsystem _agy;
    private readonly AshServer.AI.SmartAutoRouter _autoRouter;
    private readonly AshServer.AI.VoiceService _voice;

    private static readonly HashSet<string> AllowedUploadExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".jpg", ".jpeg", ".png", ".gif", ".webp",
        ".txt", ".md", ".csv", ".json", ".yaml", ".yml", ".log", ".pdf",
        ".cs", ".py", ".ts", ".tsx", ".jsx", ".cpp", ".c", ".h", ".hpp",
        ".go", ".rs", ".java", ".kt", ".rb", ".sh", ".ps1", ".sql", ".css",
        ".ini", ".toml", ".cfg", ".conf", ".wav", ".mp3", ".ogg", ".m4a"
    };

    public ModelsController(
        AshServer.AI.BackendManager backends, 
        IConfiguration config, 
        IWebHostEnvironment env, 
        Database db, 
        AshServer.Plugins.PluginManager plugins,
        AshServer.Personality.PersonalityLoader personality,
        AshServer.AI.RagService ragService,
        AshServer.AI.AgyCliSubsystem agy,
        AshServer.AI.SmartAutoRouter autoRouter,
        AshServer.AI.VoiceService voice)
    {
        _backends = backends;
        _config = config;
        _env = env;
        _db = db;
        _plugins = plugins;
        _personality = personality;
        _ragService = ragService;
        _agy = agy;
        _autoRouter = autoRouter;
        _voice = voice;
    }

    private string ResolvePrivateUploadsDir()
    {
        var configured = _config["UploadsDir"] ?? _config["Uploads:Directory"];
        if (!string.IsNullOrWhiteSpace(configured))
            return Path.IsPathRooted(configured) ? configured : Path.Combine(AppContext.BaseDirectory, configured);
        var dbDir = Path.GetDirectoryName(Path.GetFullPath(_db.DbPath));
        return Path.Combine(string.IsNullOrEmpty(dbDir) ? AppContext.BaseDirectory : dbDir, "data", "uploads");
    }

    private int UserId => int.Parse(User.FindFirstValue(ClaimTypes.NameIdentifier)!);
    private bool IsAdmin => User.FindFirstValue("is_admin") == "true";

    [HttpGet("models")]
    public async Task<IActionResult> ListModels() =>
        Ok(await _backends.ListAllModels());

    [HttpGet("config")]
    public IActionResult GetConfig() => Ok(new
    {
        default_model = _config["DefaultModel"] ?? ""
    });

    [HttpPost("chat")]
    [Authorize]
    public async Task Chat([FromBody] ChatRequest req, CancellationToken ct)
    {
        var permissions = await _db.GetUserPermissions(UserId);
        if (!IsAdmin && !permissions.Contains(AshServer.Auth.Permissions.ApiAccess))
        {
            Response.StatusCode = 403;
            await Response.WriteAsync("[ERROR] Your account does not have chat access.\n", ct);
            return;
        }

        var modelId = req.Model ?? _config["DefaultModel"] ?? "";
        var effectivePrompt = req.Prompt;
        string? effectiveEffort = null;
        var hasImages = !string.IsNullOrEmpty(req.Image);
        AshServer.AI.AutoRouteDecision? activeAutoRoute = null;

        if (AshServer.AI.SmartAutoRouter.IsAutoModel(modelId))
        {
            activeAutoRoute = await _autoRouter.RouteAsync(req.Prompt, hasImages, IsAdmin, permissions, ct, req.Prompt.Length);
            modelId = activeAutoRoute.TargetModelId;
            effectivePrompt = activeAutoRoute.CleanPrompt;
            effectiveEffort = activeAutoRoute.Effort;
            Response.Headers["X-Haven-Route-Engine"] = activeAutoRoute.EngineLabel;
            Response.Headers["X-Haven-Route-Model"] = activeAutoRoute.TargetModelId;
            Response.Headers["X-Haven-Route-Reason"] = activeAutoRoute.Reason;
        }

        if (AshServer.AI.BackendManager.IsAgyModel(modelId) && _agy.AdminOnly && !IsAdmin && !permissions.Contains(AshServer.Auth.Permissions.AgyAccess))
        {
            Response.StatusCode = 403;
            await Response.WriteAsync("[ERROR] Antigravity CLI (agy) models require Administrator privileges or the 'agy_access' permission.\n");
            return;
        }
        
        Response.ContentType = "text/plain";
        Response.Headers["Cache-Control"] = "no-cache";
        Response.Headers["Connection"] = "keep-alive";

        var username = User.FindFirstValue(ClaimTypes.Name) ?? "User";
        var systemPrompt = _personality.GetSystemPrompt(username);
        
        var messages = new List<ChatMessage>
        {
            new ChatMessage("system", systemPrompt),
            new ChatMessage("user", effectivePrompt, req.Image != null ? new List<string>{ req.Image } : null)
        };

        var responseText = new System.Text.StringBuilder();
        try
        {
            bool attemptedFailover = false;
            while (true)
            {
                try
                {
                    if (AshServer.AI.BackendManager.IsAgyModel(modelId))
                    {
                        // Stateless /api/chat calls use conversationKey: null so ephemeral AGY workers
                        // dispose cleanly after the turn and carry the authenticated user's MCP scope.
                        await foreach (var evt in _agy.StreamTurnAsync(
                            conversationKey: null,
                            rawModel: modelId,
                            messages: messages,
                            requestedEffort: effectiveEffort,
                            interactiveApprovals: false,
                            ownerUserId: UserId,
                            ownerIsAdmin: IsAdmin,
                            ct: ct))
                        {
                            if (evt.Kind == "delta" && !string.IsNullOrEmpty(evt.Text))
                            {
                                responseText.Append(evt.Text);
                                await Response.WriteAsync(evt.Text + "\n", ct);
                                await Response.Body.FlushAsync(ct);
                            }
                            else if (evt.Kind == "error")
                            {
                                throw new InvalidOperationException(evt.Text);
                            }
                        }
                    }
                    else
                    {
                        await foreach (var token in _backends.StreamChat(modelId, messages, ct))
                        {
                            responseText.Append(token);
                            // Write token + newline so streaming clients read smoothly
                            await Response.WriteAsync(token + "\n", ct);
                            await Response.Body.FlushAsync(ct);
                        }
                    }
                    break;
                }
                catch (Exception) when (responseText.Length == 0 && activeAutoRoute != null && !attemptedFailover && !ct.IsCancellationRequested)
                {
                    attemptedFailover = true;
                    var failover = await _autoRouter.ResolveFailoverAsync(activeAutoRoute, hasImages, IsAdmin, permissions, ct);
                    if (failover == null) throw;

                    activeAutoRoute = failover;
                    modelId = failover.TargetModelId;
                    effectiveEffort = failover.Effort;
                    if (!Response.HasStarted)
                    {
                        Response.Headers["X-Haven-Route-Engine"] = failover.EngineLabel;
                        Response.Headers["X-Haven-Route-Model"] = failover.TargetModelId;
                        Response.Headers["X-Haven-Route-Reason"] = failover.Reason;
                    }
                }
            }

            if (responseText.Length > 0)
            {
                var userId = UserId;
                var conversationId = await _db.CreateConversation(userId);
                await _db.AddMessage(conversationId, "user", req.Prompt);
                await _db.AddMessage(conversationId, "assistant", responseText.ToString());
            }
        }
        catch (Exception ex)
        {
            await Response.WriteAsync($"\n[ERROR] {ex.Message}\n");
            await Response.Body.FlushAsync();
        }
    }

    [HttpGet("plugins")]
    [Authorize]
    public IActionResult ListPlugins() => Ok(new
    {
        plugins = _plugins.Plugins
            .Where(p => p.Enabled)
            .Select(p => new { p.Id, p.Name, p.Description, tool_count = p.Tools.Count })
    });

    public class ExecuteToolRequest
    {
        [System.Text.Json.Serialization.JsonPropertyName("tool")]
        public string Tool { get; set; } = "";
        
        [System.Text.Json.Serialization.JsonPropertyName("arguments")]
        public System.Text.Json.JsonElement Arguments { get; set; }
    }

    [HttpPost("tools/execute")]
    [Authorize]
    public async Task<IActionResult> ExecuteToolEndpoint([FromBody] ExecuteToolRequest req)
    {
        if (!IsAdmin && !await _db.UserHasPermission(UserId, AshServer.Auth.Permissions.AgentMode))
            return StatusCode(403, new { error = "Agent mode permission is required to execute tools." });

        if (string.IsNullOrWhiteSpace(req.Tool))
            return BadRequest(new { error = "tool is required" });
            
        try
        {
            var result = await _plugins.ExecuteTool(req.Tool, req.Arguments);
            return Ok(new { result });
        }
        catch (Exception ex)
        {
            return StatusCode(500, new { error = ex.Message });
        }
    }

    public class TtsRequest
    {
        [System.Text.Json.Serialization.JsonPropertyName("text")]
        public string Text { get; set; } = "";

        [System.Text.Json.Serialization.JsonPropertyName("voice")]
        public string Voice { get; set; } = "en_US-amy-medium";
    }

    [HttpPost("tts")]
    [Authorize]
    public async Task<IActionResult> GenerateTts([FromBody] TtsRequest req, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(req.Text))
            return BadRequest(new { error = "Text is required" });

        // Delegate safely to VoiceService (zero shell invocation / zero hardcoded host paths)
        var requestedVoice = !string.IsNullOrWhiteSpace(req.Voice) && !string.Equals(req.Voice, "en_US-amy-medium", StringComparison.OrdinalIgnoreCase)
            ? req.Voice.Trim()
            : null;
        var result = await _voice.SynthesizeAsync(req.Text, preferOpusOgg: false, ct, voice: requestedVoice);
        if (!result.Ok || result.AudioBytes == null || result.AudioBytes.Length == 0)
            return StatusCode(503, new { error = result.Error ?? "TTS engine unavailable." });

        var uploadsDir = ResolvePrivateUploadsDir();
        Directory.CreateDirectory(uploadsDir);
        var ext = result.MimeType.Contains("ogg", StringComparison.OrdinalIgnoreCase) ? ".ogg" : ".wav";
        var filename = $"tts_{Guid.NewGuid().ToString("N")[..12]}{ext}";
        var outputPath = Path.Combine(uploadsDir, filename);
        await System.IO.File.WriteAllBytesAsync(outputPath, result.AudioBytes, ct);
        return Ok(new { url = $"/api/uploads/{filename}", engine = result.Engine });
    }

    [HttpGet("uploads/{filename}")]
    [Authorize]
    public IActionResult GetUploadedFile(string filename)
    {
        if (string.IsNullOrWhiteSpace(filename) ||
            filename.Contains("..", StringComparison.Ordinal) ||
            filename.Contains('/') ||
            filename.Contains('\\') ||
            filename.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            return BadRequest(new { error = "Invalid filename." });

        var uploadsDir = Path.GetFullPath(ResolvePrivateUploadsDir());
        var fullPath = Path.GetFullPath(Path.Combine(uploadsDir, filename));
        var cmp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (!fullPath.StartsWith(uploadsDir + Path.DirectorySeparatorChar, cmp) || !System.IO.File.Exists(fullPath))
            return NotFound(new { error = "File not found." });

        var ext = Path.GetExtension(filename).ToLowerInvariant();
        var (mime, allowInline) = ext switch
        {
            ".png"  => ("image/png", true),
            ".jpg" or ".jpeg" => ("image/jpeg", true),
            ".gif"  => ("image/gif", true),
            ".webp" => ("image/webp", true),
            ".wav"  => ("audio/wav", true),
            ".mp3"  => ("audio/mpeg", true),
            ".ogg"  => ("audio/ogg", true),
            ".m4a"  => ("audio/mp4", true),
            _       => ("application/octet-stream", false)
        };

        Response.Headers["X-Content-Type-Options"] = "nosniff";
        Response.Headers["Content-Security-Policy"] = "sandbox";
        if (!allowInline)
            Response.Headers["Content-Disposition"] = $"attachment; filename=\"{filename}\"";

        return PhysicalFile(fullPath, mime);
    }

    [HttpPost("upload")]
    [Authorize]
    [RequestSizeLimit(50 * 1024 * 1024)] // 50 MB
    public async Task<IActionResult> Upload(IFormFile file)
    {
        // Permission gate — admins always bypass
        if (!IsAdmin && !await _db.UserHasPermission(UserId, AshServer.Auth.Permissions.FileUpload))
            return StatusCode(403, new { error = "You do not have permission to upload files." });

        if (file == null || file.Length == 0)
            return BadRequest(new { error = "No file provided" });

        var ext = Path.GetExtension(file.FileName).ToLowerInvariant();
        if (string.IsNullOrEmpty(ext) || !AllowedUploadExtensions.Contains(ext))
            return BadRequest(new { error = $"File type '{ext}' is not permitted for upload." });

        var uploadsDir = ResolvePrivateUploadsDir();
        Directory.CreateDirectory(uploadsDir);

        var safeName = $"{Guid.NewGuid()}{ext}";
        var fullPath = Path.Combine(uploadsDir, safeName);

        using (var stream = System.IO.File.Create(fullPath))
            await file.CopyToAsync(stream);

        var isImage = ext is ".jpg" or ".jpeg" or ".png" or ".gif" or ".webp";
        var url = $"/api/uploads/{safeName}";

        string? base64 = null;
        string? textContent = null;

        if (isImage)
        {
            var bytes = await System.IO.File.ReadAllBytesAsync(fullPath);
            base64 = Convert.ToBase64String(bytes);
        }
        else if (IsTextFile(ext))
        {
            const int maxTextBytes = 100 * 1024;
            using var fs = System.IO.File.OpenRead(fullPath);
            var buffer = new byte[Math.Min(maxTextBytes, (int)fs.Length)];
            var read = await fs.ReadAsync(buffer);
            textContent = System.Text.Encoding.UTF8.GetString(buffer, 0, read);
            if (fs.Length > maxTextBytes)
                textContent += $"\n\n[... file truncated at 100 KB, {fs.Length:N0} bytes total ...]";

            // Trigger background semantic indexing for RAG scoped to the uploading user
            var ownerUid = UserId;
            var uploadedName = file.FileName;
            var contentCopy = textContent;
            _ = Task.Run(async () =>
            {
                try { await _ragService.IndexDocumentAsync(uploadedName, contentCopy, CancellationToken.None, ownerUserId: ownerUid); }
                catch { }
            });
        }

        return Ok(new
        {
            url,
            filename = file.FileName,
            size = file.Length,
            is_image = isImage,
            base64,
            text_content = textContent
        });
    }

    // ── RAG Knowledge Document Endpoints ─────────────────────────────────────

    [HttpGet("rag/documents")]
    [Authorize]
    public async Task<IActionResult> ListRagDocuments()
    {
        var docs = await _ragService.ListDocumentsAsync(UserId, IsAdmin);
        return Ok(new { ok = true, count = docs.Count, documents = docs });
    }

    [HttpPost("rag/index")]
    [Authorize]
    public async Task<IActionResult> IndexRagDocument([FromBody] JsonElement body, CancellationToken ct)
    {
        if (body.ValueKind != JsonValueKind.Object)
            return BadRequest(new { error = "JSON body required" });
        var filename = body.TryGetProperty("filename", out var fEl) && fEl.ValueKind == JsonValueKind.String
            ? (fEl.GetString() ?? "").Trim() : "";
        var content = body.TryGetProperty("content", out var cEl) && cEl.ValueKind == JsonValueKind.String
            ? cEl.GetString() ?? "" : "";

        if (string.IsNullOrWhiteSpace(filename) || string.IsNullOrWhiteSpace(content))
            return BadRequest(new { error = "Both 'filename' and 'content' are required." });

        var (docId, chunks, embedded) = await _ragService.IndexDocumentAsync(filename, content, ct, ownerUserId: UserId);
        return Ok(new { ok = true, document_id = docId, filename, chunk_count = chunks, embedded_count = embedded });
    }

    [HttpPost("rag/search")]
    [Authorize]
    public async Task<IActionResult> SearchRag([FromBody] JsonElement body, CancellationToken ct)
    {
        if (body.ValueKind != JsonValueKind.Object)
            return BadRequest(new { error = "JSON body required" });
        var query = body.TryGetProperty("query", out var qEl) && qEl.ValueKind == JsonValueKind.String
            ? (qEl.GetString() ?? "").Trim() : "";
        var filename = body.TryGetProperty("filename", out var fEl) && fEl.ValueKind == JsonValueKind.String
            ? fEl.GetString() : null;
        var limit = body.TryGetProperty("limit", out var lEl) && lEl.TryGetInt32(out var l) ? l : 5;

        if (string.IsNullOrWhiteSpace(query))
            return BadRequest(new { error = "'query' is required." });

        var hits = await _ragService.SearchAsync(query, filename, limit, ct, ownerUserId: UserId, isAdmin: IsAdmin);
        return Ok(new
        {
            ok = true,
            count = hits.Count,
            results = hits.Select(h => new
            {
                id = h.Id,
                document_id = h.DocumentId,
                filename = h.Filename,
                content = h.Content,
                similarity = Math.Round(h.Similarity, 4),
                has_embedding = h.Embedding is { Length: > 0 }
            })
        });
    }

    [HttpDelete("rag/documents/{id}")]
    [Authorize]
    public async Task<IActionResult> DeleteRagDocument(string id)
    {
        var deleted = await _ragService.DeleteDocumentAsync(id, ownerUserId: UserId, isAdmin: IsAdmin);
        return Ok(new { ok = true, deleted_chunks = deleted });
    }

    private static bool IsTextFile(string ext) =>
        ext is ".txt" or ".md" or ".csv" or ".json" or ".yaml" or ".yml"
            or ".py" or ".js" or ".ts" or ".jsx" or ".tsx"
            or ".cs" or ".java" or ".go" or ".rs" or ".cpp" or ".c" or ".h"
            or ".html" or ".css" or ".scss" or ".xml" or ".toml" or ".ini"
            or ".sh" or ".bat" or ".ps1" or ".sql" or ".log" or ".env";
}


[ApiController]
[Route("api/admin")]
[Authorize]
public class AdminController : ControllerBase
{
    private readonly Database _db;
    private readonly AshServer.AI.BackendManager _backends;
    private readonly IConfiguration _config;
    private readonly AshServer.Personality.PersonalityLoader _personality;
    private readonly AshServer.Plugins.PluginManager _plugins;
    private readonly ILogger<AdminController> _log;
    private readonly IWebHostEnvironment _env;
    private readonly UpdateManager _updateManager;
    private readonly AshServer.AI.GridManager _grid;
    private readonly AshServer.AI.GridWorkerService _gridWorker;
    private readonly AshServer.AI.GoogleOAuthService _oauth;
    private readonly MeshNetworkService _mesh;
    private readonly AshServer.AI.AgyCliSubsystem? _agy;

    public AdminController(Database db, AshServer.AI.BackendManager backends, IConfiguration config,
        AshServer.Personality.PersonalityLoader personality, AshServer.Plugins.PluginManager plugins,
        ILogger<AdminController> log, IWebHostEnvironment env, UpdateManager updateManager,
        AshServer.AI.GridManager grid, AshServer.AI.GridWorkerService gridWorker,
        AshServer.AI.GoogleOAuthService oauth, MeshNetworkService mesh,
        AshServer.AI.AgyCliSubsystem? agy = null)
    {
        _db = db;
        _backends = backends;
        _config = config;
        _personality = personality;
        _plugins = plugins;
        _log = log;
        _env = env;
        _updateManager = updateManager;
        _grid = grid;
        _gridWorker = gridWorker;
        _oauth = oauth;
        _mesh = mesh;
        _agy = agy;
    }

    private static string AppConfigPath => Path.Combine(AppContext.BaseDirectory, "config.json");
    private string ConfigPath => AppConfigPath;

    private bool IsAdmin => User.FindFirstValue("is_admin") == "true";

    [HttpGet("tailscale")]
    public IActionResult GetTailscaleStatus()
    {
        if (!IsAdmin) return Forbid();

        var meshOnly = _config.GetValue("MeshOnly", false) || _config.GetValue("TailscaleOnly", false);
        var preferred = _config["MeshProvider"] ?? "auto";
        var (meshIp, provider) = MeshNetworkService.DiscoverPrimaryMeshIp(preferred);

        return Ok(new
        {
            tailscale_only = meshOnly,
            tailscale_ip = meshIp?.ToString(),
            mesh_only = meshOnly,
            mesh_provider = provider,
            preferred_provider = preferred,
            mesh_ip = meshIp?.ToString()
        });
    }

    [HttpPost("tailscale")]
    public async Task<IActionResult> SaveTailscaleSettings([FromBody] Dictionary<string, bool> body)
    {
        if (!IsAdmin) return Forbid();
        if (!body.TryGetValue("tailscale_only", out var tailscaleOnly))
            return BadRequest(new { error = "tailscale_only field is required" });

        await PersistMeshConfigAsync(tailscaleOnly, null);
        return Ok(new { ok = true, note = "Mesh-only binding saved. Restart server to apply network binding changes." });
    }

    private static async Task PersistMeshConfigAsync(bool? meshOnly, string? preferredProvider)
    {
        var path = AppConfigPath;
        System.Text.Json.Nodes.JsonObject root;
        if (System.IO.File.Exists(path))
        {
            try { root = System.Text.Json.Nodes.JsonNode.Parse(await System.IO.File.ReadAllTextAsync(path))!.AsObject(); }
            catch { root = new System.Text.Json.Nodes.JsonObject(); }
        }
        else
        {
            root = new System.Text.Json.Nodes.JsonObject();
        }

        if (meshOnly.HasValue)
        {
            root["MeshOnly"] = meshOnly.Value;
            root["TailscaleOnly"] = meshOnly.Value;
        }
        if (!string.IsNullOrWhiteSpace(preferredProvider))
        {
            root["MeshProvider"] = preferredProvider.Trim().ToLowerInvariant();
        }

        var opts = new System.Text.Json.JsonSerializerOptions { WriteIndented = true };
        await System.IO.File.WriteAllTextAsync(path, root.ToJsonString(opts));
    }

    [HttpGet("grid/nodes")]
    public async Task<IActionResult> GetGridNodes(CancellationToken ct)
    {
        if (!IsAdmin) return Forbid();

        var onlineById = _grid.ActiveWorkers.ToDictionary(w => w.Id, StringComparer.OrdinalIgnoreCase);

        var registered = await Task.Run(() =>
        {
            using var conn = _db.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT id, name, created_at FROM grid_workers ORDER BY name";
            using var r = cmd.ExecuteReader();
            var list = new List<object>();
            while (r.Read())
            {
                var rid = r.GetString(0);
                var dbName = r.GetString(1);
                var createdAt = r.GetString(2);
                onlineById.TryGetValue(rid, out var live);
                var isOnline = live != null && live.WebSocket.State == System.Net.WebSockets.WebSocketState.Open;

                list.Add(new
                {
                    id = rid,
                    name = isOnline && !string.IsNullOrWhiteSpace(live!.Name) ? live.Name : dbName,
                    status = isOnline ? "online" : "offline",
                    created_at = createdAt,
                    hardware = isOnline ? live!.Hardware : null,
                    models = isOnline ? live!.Models : new List<string>(),
                    diffusion_online = isOnline && live!.DiffusionOnline,
                    llm_engine = isOnline ? live!.LlmEngine : "offline",
                    version = isOnline ? live!.Version : "",
                    remote_ip = isOnline ? live!.RemoteIp : "",
                    latency_ms = isOnline ? live!.LatencyMs : (double?)null,
                    active_connections = isOnline ? live!.ActiveConnections : 0,
                    total_requests_served = isOnline ? Interlocked.Read(ref live!.TotalRequestsServed) : 0L,
                    connected_at = isOnline ? live!.ConnectedAt.ToString("o") : null,
                    last_heartbeat = isOnline ? live!.LastHeartbeat.ToString("o") : null
                });
            }
            return list;
        }, ct);

        var activeList = _grid.ActiveWorkers
            .Where(w => w.WebSocket.State == System.Net.WebSockets.WebSocketState.Open)
            .ToList();

        var recommendedMasterUrl = await ResolveRecommendedMasterUrlAsync(ct);

        return Ok(new
        {
            online_count = activeList.Count,
            registered_count = registered.Count,
            nodes = registered,
            cluster_summary = new
            {
                online_count = activeList.Count,
                registered_count = registered.Count,
                total_cpu_cores = activeList.Sum(w => w.Hardware.CpuCores),
                total_ram_gb = Math.Round(activeList.Sum(w => w.Hardware.TotalRamGb), 1),
                gpu_nodes = activeList.Count(w => w.Hardware.HasCuda),
                total_vram_gb = Math.Round(activeList.Sum(w => w.Hardware.GpuVramGb), 1),
                total_models = activeList.SelectMany(w => w.Models).Distinct(StringComparer.OrdinalIgnoreCase).Count(),
                diffusion_nodes = activeList.Count(w => w.DiffusionOnline),
                active_jobs = activeList.Sum(w => w.ActiveConnections),
                recommended_master_url = recommendedMasterUrl
            },
            worker_status = _gridWorker.GetStatusSnapshot()
        });
    }

    private async Task<string> ResolveRecommendedMasterUrlAsync(CancellationToken ct)
    {
        var port = _config.GetValue("Port", 18799);
        try
        {
            var mesh = await _mesh.GetStatusAsync(ct);
            if (mesh.Active)
            {
                if (!string.IsNullOrWhiteSpace(mesh.AccessUrl)) return mesh.AccessUrl;
                if (!string.IsNullOrWhiteSpace(mesh.Ip)) return $"http://{mesh.Ip}:{port}";
            }
        }
        catch { }
        return $"{Request.Scheme}://{Request.Host}";
    }

    [HttpPost("grid/nodes/add")]
    public async Task<IActionResult> AddGridNode(CancellationToken ct)
    {
        if (!IsAdmin) return Forbid();

        var token = await _grid.GeneratePairingTokenAsync();
        var masterUrl = await ResolveRecommendedMasterUrlAsync(ct);
        var cliCommand = $"haven-server-cs --worker --master {masterUrl} --token {token}";

        return Ok(new
        {
            token,
            expires_in_minutes = 15,
            master_url = masterUrl,
            cli_command = cliCommand
        });
    }

    [HttpPost("grid/nodes/{id}/ping")]
    public async Task<IActionResult> PingGridNode(string id, CancellationToken ct)
    {
        if (!IsAdmin) return Forbid();
        try
        {
            var latencyMs = await _grid.PingWorkerAsync(id, ct);
            return Ok(new { ok = true, id, latency_ms = latencyMs });
        }
        catch (Exception ex)
        {
            return BadRequest(new { ok = false, error = ex.Message });
        }
    }

    [HttpDelete("grid/nodes/{id}")]
    public async Task<IActionResult> DeleteGridNode(string id)
    {
        if (!IsAdmin) return Forbid();

        // Force-close active WebSocket immediately before removing from DB
        await _grid.DisconnectWorkerAsync(id, "Worker node removed by administrator.");

        await Task.Run(() =>
        {
            using var conn = _db.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM grid_workers WHERE id = $i";
            cmd.Parameters.AddWithValue("$i", id);
            cmd.ExecuteNonQuery();
        });

        return Ok(new { ok = true, disconnected = true });
    }

    [HttpGet("grid/worker/status")]
    public IActionResult GetGridWorkerStatus()
    {
        if (!IsAdmin) return Forbid();
        return Ok(_gridWorker.GetStatusSnapshot());
    }

    [HttpPost("grid/join")]
    public async Task<IActionResult> JoinGrid([FromBody] JsonElement body)
    {
        if (!IsAdmin) return Forbid();
        if (body.ValueKind != JsonValueKind.Object)
            return BadRequest(new { error = "JSON body required" });

        static string Str(JsonElement el, string k) =>
            el.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.String ? (v.GetString() ?? "").Trim() : "";

        var masterUrl = Str(body, "master_url");
        var pairingToken = Str(body, "pairing_token");
        var name = Str(body, "name");

        if (string.IsNullOrWhiteSpace(masterUrl))
            return BadRequest(new { error = "master_url is required" });
        if (string.IsNullOrWhiteSpace(pairingToken))
            return BadRequest(new { error = "pairing_token is required" });

        await _gridWorker.ConfigureAndConnectAsync(masterUrl, pairingToken, name);

        return Ok(new
        {
            ok = true,
            note = "Worker Mode activated and connecting live to Master (no restart required).",
            worker_status = _gridWorker.GetStatusSnapshot()
        });
    }

    [HttpPost("grid/leave")]
    public async Task<IActionResult> LeaveGrid()
    {
        if (!IsAdmin) return Forbid();
        await _gridWorker.LeaveGridAsync();
        return Ok(new
        {
            ok = true,
            note = "Disconnected from Compute Grid and returned to Coordinator Mode.",
            worker_status = _gridWorker.GetStatusSnapshot()
        });
    }

    [HttpGet("stats")]
    public async Task<IActionResult> Stats()
    {
        if (!IsAdmin) return Forbid();
        var totalUsers   = await _db.CountUsers();
        var totalConvs   = await _db.CountConversations();
        var totalMsgs    = await _db.CountMessages();
        var recentSignups = await _db.CountRecentUsers(7);

        var personalityDir    = _config["PersonalityDir"] ?? "personality";
        var aiName            = _personality.AiName;

        // Pull the active model from the backend (same fallback logic as chat)
        var allModels    = await _backends.ListAllModels(wakeAgy: false);
        var activeModel  = allModels.Count > 0 ? allModels[0].Name : (_config["DefaultModel"] ?? "");
        var backendName  = allModels.Count > 0 ? allModels[0].BackendName : "none";

        return Ok(new
        {
            total_users          = totalUsers,
            total_conversations  = totalConvs,
            total_messages       = totalMsgs,
            recent_signups       = recentSignups,
            server = new
            {
                ai_name          = aiName,
                model            = activeModel,
                backend          = backendName,
                personality_path = personalityDir,
                plugins_loaded   = _plugins.LoadedCount,
                plugins_enabled  = _plugins.EnabledCount
            }
        });
    }

    [HttpGet("users")]
    public async Task<IActionResult> GetUsers()
    {
        if (!IsAdmin) return Forbid();
        var users = await _db.GetAllUsers();
        var result = new List<object>();
        foreach (var u in users)
        {
            var roles = await _db.GetUserRoleNames(u.Id);
            var perms = u.IsAdmin ? new List<string>(AshServer.Auth.Permissions.All) : new List<string>(await _db.GetUserPermissions(u.Id));
            result.Add(new { user = AuthService.ToInfo(u, roles, perms.ToList()) });
        }
        return Ok(new { users = result.Select(x => ((dynamic)x).user) });
    }

    [HttpDelete("users/{userId}")]
    public async Task<IActionResult> DeleteUser(int userId)
    {
        if (!IsAdmin) return Forbid();
        await _db.DeleteUser(userId);
        return Ok(new { ok = true });
    }

    [HttpPost("users")]
    public async Task<IActionResult> CreateUser([FromBody] AdminCreateUserRequest req)
    {
        if (!IsAdmin) return Forbid();
        if (string.IsNullOrWhiteSpace(req.Username) || string.IsNullOrWhiteSpace(req.Email) || string.IsNullOrWhiteSpace(req.Password))
            return BadRequest(new { error = "username, email, and password are required" });

        var existing = await _db.GetUserByUsername(req.Username);
        if (existing != null)
            return Conflict(new { error = $"Username '{req.Username}' is already taken" });

        var hash = BCrypt.Net.BCrypt.HashPassword(req.Password);
        var user = await _db.CreateUser(req.Username, hash, req.Email, req.IsAdmin);
        return Ok(new { ok = true, id = user.Id, username = req.Username });
    }

    [HttpPost("users/{userId}/toggle-admin")]
    public async Task<IActionResult> ToggleAdmin(int userId, [FromBody] Dictionary<string, bool> body)
    {
        if (!IsAdmin) return Forbid();
        await _db.ToggleAdmin(userId, body.GetValueOrDefault("is_admin"));
        return Ok(new { ok = true });
    }

    private static object MapBackendSummary(AiBackend b) => new
    {
        b.Id,
        b.Name,
        b.Type,
        b.BaseUrl,
        ApiKeySet = !string.IsNullOrEmpty(b.ApiKey),
        b.Enabled,
        b.CreatedAt
    };

    [HttpGet("backends")]
    public async Task<IActionResult> GetBackends()
    {
        if (!IsAdmin) return Forbid();
        var list = await _db.GetAllBackends();
        return Ok(list.Select(MapBackendSummary));
    }

    [HttpPost("backends")]
    public async Task<IActionResult> CreateBackend([FromBody] BackendCreateRequest req)
    {
        if (!IsAdmin) return Forbid();
        var backend = await _db.CreateBackend(req.Name, req.Type, req.BaseUrl, req.ApiKey);
        _backends.Invalidate();
        return Ok(MapBackendSummary(backend));
    }

    [HttpPatch("backends/{id}")]
    public async Task<IActionResult> UpdateBackend(int id, [FromBody] BackendUpdateRequest req)
    {
        if (!IsAdmin) return Forbid();
        await _db.UpdateBackend(id, req.Name, req.BaseUrl, req.ApiKey);
        _backends.Invalidate();
        return Ok(new { ok = true });
    }

    [HttpDelete("backends/{id}")]
    public async Task<IActionResult> DeleteBackend(int id)
    {
        if (!IsAdmin) return Forbid();
        await _db.DeleteBackend(id);
        _backends.Invalidate();
        return Ok(new { ok = true });
    }

    [HttpPost("backends/{id}/toggle")]
    public async Task<IActionResult> ToggleBackend(int id, [FromBody] Dictionary<string, bool> body)
    {
        if (!IsAdmin) return Forbid();
        await _db.ToggleBackend(id, body.GetValueOrDefault("enabled", true));
        _backends.Invalidate();
        return Ok(new { ok = true });
    }

    [HttpPost("backends/{id}/test")]
    public async Task<IActionResult> TestBackend(int id)
    {
        if (!IsAdmin) return Forbid();
        var all = await _db.GetAllBackends();
        var row = all.FirstOrDefault(b => b.Id == id);
        if (row == null) return NotFound();
        try
        {
            var backend = AshServer.AI.BackendManager.MakeBackend(row, _oauth);
            var models = await backend.ListModels();
            return Ok(new { ok = true, model_count = models.Count, models });
        }
        catch (Exception ex)
        {
            _log.LogWarning("[backend-test] Connection test failed for backend {Id}: {Message}", id, ex.Message);
            return Ok(new { ok = false, error = $"Backend connection failed: {ex.Message}" });
        }
    }

    [HttpGet("google-oauth/status")]
    public IActionResult GetGoogleOAuthStatus()
    {
        if (!IsAdmin) return Forbid();
        return Ok(_oauth.GetStatus());
    }

    [HttpPost("google-oauth/config")]
    public IActionResult SaveGoogleOAuthConfig([FromBody] GoogleOAuthConfigRequest req)
    {
        if (!IsAdmin) return Forbid();
        try
        {
            _oauth.SaveConfig(req.ProjectId, req.Scopes, req.ClientSecretJson, req.ClientId, req.ClientSecret, req.ClientType);
            _backends.Invalidate();
            return Ok(new { ok = true, status = _oauth.GetStatus() });
        }
        catch (Exception ex)
        {
            return BadRequest(new { error = ex.Message });
        }
    }

    [HttpPost("google-oauth/start")]
    public IActionResult StartGoogleOAuth([FromBody] GoogleOAuthStartRequest? req)
    {
        if (!IsAdmin) return Forbid();
        try
        {
            var callbackUrl = $"{Request.Scheme}://{Request.Host}/api/admin/google-oauth/callback";
            var started = _oauth.StartAuthorization(req?.Scopes, callbackUrl, req?.UseLoopback ?? true);
            return Ok(started);
        }
        catch (Exception ex)
        {
            return BadRequest(new { error = ex.Message });
        }
    }

    [HttpPost("google-oauth/exchange")]
    public async Task<IActionResult> ExchangeGoogleOAuth([FromBody] GoogleOAuthExchangeRequest req, CancellationToken ct)
    {
        if (!IsAdmin) return Forbid();
        try
        {
            await _oauth.CompleteAuthorizationAsync(req.CodeOrUrl, req.State, ct);
            _backends.Invalidate();
            return Ok(new { ok = true, status = _oauth.GetStatus() });
        }
        catch (Exception ex)
        {
            return BadRequest(new { error = ex.Message });
        }
    }

    [AllowAnonymous]
    [HttpGet("google-oauth/callback")]
    public async Task<IActionResult> GoogleOAuthCallback(
        [FromQuery] string? code,
        [FromQuery] string? state,
        [FromQuery] string? error,
        CancellationToken ct)
    {
        if (!string.IsNullOrWhiteSpace(error))
            return Content(AshServer.AI.GoogleOAuthService.BuildResultHtml(false, $"Google OAuth error: {error}"), "text/html");

        try
        {
            await _oauth.CompleteAuthorizationAsync(code, state, ct);
            _backends.Invalidate();
            return Content(AshServer.AI.GoogleOAuthService.BuildResultHtml(
                true, "Google OAuth connected cleanly to Haven Server CS. You can close this window."), "text/html");
        }
        catch (Exception ex)
        {
            return Content(AshServer.AI.GoogleOAuthService.BuildResultHtml(false, ex.Message), "text/html");
        }
    }

    [HttpPost("google-oauth/revoke")]
    public async Task<IActionResult> RevokeGoogleOAuth(CancellationToken ct)
    {
        if (!IsAdmin) return Forbid();
        await _oauth.RevokeLocalTokensAsync(ct);
        _backends.Invalidate();
        return Ok(new { ok = true, status = _oauth.GetStatus() });
    }

    [HttpGet("analytics")]
    public async Task<IActionResult> Analytics()
    {
        if (!IsAdmin) return Forbid();
        return Ok(new
        {
            total_messages = await _db.CountMessages(),
            total_conversations = await _db.CountConversations(),
            total_users = await _db.CountUsers(),
            messages_today = await _db.CountMessagesToday(),
            active_users_week = await _db.CountActiveUsersInDays(7),
            active_users = await _db.GetTopActiveUsers(10),
            recent_activity = await _db.GetDailyMessageActivity(7)
        });
    }

    [HttpGet("config")]
    public async Task<IActionResult> GetAdminConfig()
    {
        if (!IsAdmin) return Forbid();
        
        // Build a complete configuration representation by combining IConfiguration settings
        // (which naturally includes appsettings.json, environment variables, and config.json overlays)
        var mergedConfig = new
        {
            server = new
            {
                host = _config["Host"] ?? _config["Server:Host"] ?? "0.0.0.0",
                port = _config.GetValue("Port", _config.GetValue("Server:Port", 18799)),
                require_auth = _config.GetValue("RequireAuth", _config.GetValue("Server:RequireAuth", true)),
                allow_registration = _config.GetValue("AllowRegistration", _config.GetValue("Server:AllowRegistration", true))
            },
            ai = new
            {
                model = _config["DefaultModel"] ?? _config["Ai:Model"] ?? "",
                temperature = _config.GetValue("DefaultTemperature", _config.GetValue("Ai:Temperature", 0.7))
            },
            database = new
            {
                path = _config["DatabasePath"] ?? _db.DbPath
            },
            uploads = new
            {
                directory = _config["UploadsDir"] ?? _config["Uploads:Directory"] ?? "data/uploads",
                max_size_mb = _config.GetValue("MaxUploadSizeMb", _config.GetValue("Uploads:MaxSizeMb", 10))
            },
            auth = new
            {
                token_expiry_hours = _config.GetValue("TokenExpiryHours", _config.GetValue("Jwt:ExpiryDays", 30) * 24)
            },
            personality = new
            {
                path = _config["PersonalityDir"] ?? _config["Personality:Path"] ?? "personality"
            }
        };

        return Ok(mergedConfig);
    }

    [HttpGet("network/interfaces")]
    public IActionResult GetNetworkInterfaces()
    {
        if (!IsAdmin) return Forbid();
        
        var list = new List<object>
        {
            new { name = "All Interfaces (Wildcard)", ip = "0.0.0.0", type = "Wildcard" },
            new { name = "Local Loopback (Private)", ip = "127.0.0.1", type = "Loopback" }
        };

        try
        {
            foreach (var ni in System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != System.Net.NetworkInformation.OperationalStatus.Up) continue;
                
                var ipProps = ni.GetIPProperties();
                foreach (var addr in ipProps.UnicastAddresses)
                {
                    if (addr.Address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork) // IPv4
                    {
                        var ip = addr.Address.ToString();
                        if (ip == "127.0.0.1" || ip == "0.0.0.0") continue;
                        
                        var name = ni.Name;
                        var desc = ni.Description;
                        var type = ni.NetworkInterfaceType.ToString();
                        
                        // Detect any secure mesh VPN or virtual tunnels
                        if (IsVpnOrVirtual(ni))
                        {
                            type = "VPN";
                        }
                        
                        list.Add(new
                        {
                            name = $"{name} ({desc})",
                            ip = ip,
                            type = type
                        });
                    }
                }
            }
        }
        catch (Exception ex)
        {
            _log.LogError(ex, "Failed to retrieve network interfaces");
        }

        return Ok(list);
    }

    private static bool IsVpnOrVirtual(System.Net.NetworkInformation.NetworkInterface ni)
    {
        if (ni.NetworkInterfaceType == System.Net.NetworkInformation.NetworkInterfaceType.Tunnel ||
            ni.NetworkInterfaceType == System.Net.NetworkInformation.NetworkInterfaceType.Ppp ||
            ni.NetworkInterfaceType == System.Net.NetworkInformation.NetworkInterfaceType.Slip)
        {
            return true;
        }

        var name = ni.Name.ToLowerInvariant();
        var desc = ni.Description.ToLowerInvariant();

        string[] vpnSignatures = new[] {
            "vpn", "wintun", "tun", "tap", "wireguard", "tailscale", "netbird", 
            "zerotier", "hamachi", "forticlient", "anyconnect", "checkpoint", 
            "openvpn", "nordvpn", "proton", "expressvpn", "mullvad", "softether",
            "virtual", "pseudo", "loopback", "bridge", "vmware", "virtualbox", 
            "hyper-v", "docker", "vethernet", "software", "ts0", "wt0", "wg0"
        };

        foreach (var sig in vpnSignatures)
        {
            if (name.Contains(sig) || desc.Contains(sig))
            {
                return true;
            }
        }

        try
        {
            var ipProps = ni.GetIPProperties();
            foreach (var addr in ipProps.UnicastAddresses)
            {
                if (addr.Address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
                {
                    var ipBytes = addr.Address.GetAddressBytes();
                    if (ipBytes[0] == 100 && ipBytes[1] >= 64 && ipBytes[1] <= 127)
                    {
                        return true;
                    }
                }
            }
        }
        catch { }

        return false;
    }

    [HttpPost("config")]
    public async Task<IActionResult> SaveAdminConfig([FromBody] System.Text.Json.Nodes.JsonObject body)
    {
        if (!IsAdmin) return Forbid();
        var path = ConfigPath;
        System.Text.Json.Nodes.JsonObject cfgRoot;
        if (System.IO.File.Exists(path))
        {
            try { cfgRoot = System.Text.Json.Nodes.JsonNode.Parse(await System.IO.File.ReadAllTextAsync(path))!.AsObject(); }
            catch { cfgRoot = new System.Text.Json.Nodes.JsonObject(); }
        }
        else { cfgRoot = new System.Text.Json.Nodes.JsonObject(); }

        // Map structured Admin UI sections onto canonical PascalCase config.json keys read by Program.cs & AuthService
        if (body.TryGetPropertyValue("server", out var srvNode) && srvNode is System.Text.Json.Nodes.JsonObject srv)
        {
            if (srv.TryGetPropertyValue("host", out var h) && h != null) cfgRoot["Host"] = h.DeepClone();
            if (srv.TryGetPropertyValue("port", out var p) && p != null) cfgRoot["Port"] = p.DeepClone();
            if (srv.TryGetPropertyValue("require_auth", out var ra) && ra != null) cfgRoot["RequireAuth"] = ra.DeepClone();
            if (srv.TryGetPropertyValue("allow_registration", out var ar) && ar != null) cfgRoot["AllowRegistration"] = ar.DeepClone();
        }
        if (body.TryGetPropertyValue("ai", out var aiNode) && aiNode is System.Text.Json.Nodes.JsonObject ai)
        {
            if (ai.TryGetPropertyValue("model", out var m) && m != null) cfgRoot["DefaultModel"] = m.DeepClone();
            if (ai.TryGetPropertyValue("temperature", out var t) && t != null) cfgRoot["DefaultTemperature"] = t.DeepClone();
        }
        if (body.TryGetPropertyValue("database", out var dbNode) && dbNode is System.Text.Json.Nodes.JsonObject dbObj)
        {
            if (dbObj.TryGetPropertyValue("path", out var dp) && dp != null) cfgRoot["DatabasePath"] = dp.DeepClone();
        }
        if (body.TryGetPropertyValue("uploads", out var upNode) && upNode is System.Text.Json.Nodes.JsonObject upObj)
        {
            if (upObj.TryGetPropertyValue("directory", out var ud) && ud != null) cfgRoot["UploadsDir"] = ud.DeepClone();
            if (upObj.TryGetPropertyValue("max_size_mb", out var um) && um != null) cfgRoot["MaxUploadSizeMb"] = um.DeepClone();
        }
        if (body.TryGetPropertyValue("auth", out var authNode) && authNode is System.Text.Json.Nodes.JsonObject authObj)
        {
            if (!cfgRoot.ContainsKey("Jwt") || cfgRoot["Jwt"] is not System.Text.Json.Nodes.JsonObject)
                cfgRoot["Jwt"] = new System.Text.Json.Nodes.JsonObject();
            var jwtObj = cfgRoot["Jwt"]!.AsObject();
            if (authObj.TryGetPropertyValue("jwt_secret", out var js) && js != null && !string.IsNullOrWhiteSpace(js.GetValue<string>()))
                jwtObj["Secret"] = js.DeepClone();
            if (authObj.TryGetPropertyValue("token_expiry_hours", out var teh) && teh != null)
            {
                cfgRoot["TokenExpiryHours"] = teh.DeepClone();
                var hours = Math.Max(1, teh.GetValue<int>());
                jwtObj["ExpiryDays"] = Math.Max(1, (int)Math.Ceiling(hours / 24.0));
            }
        }
        if (body.TryGetPropertyValue("personality", out var persNode) && persNode is System.Text.Json.Nodes.JsonObject persObj)
        {
            if (persObj.TryGetPropertyValue("path", out var pp) && pp != null) cfgRoot["PersonalityDir"] = pp.DeepClone();
        }

        // Preserve any top-level custom keys that aren't one of the mapped UI wrapper objects
        var mappedWrappers = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "server", "ai", "database", "uploads", "auth", "personality" };
        foreach (var kvp in body)
        {
            if (!mappedWrappers.Contains(kvp.Key))
                cfgRoot[kvp.Key] = kvp.Value?.DeepClone();
        }

        await System.IO.File.WriteAllTextAsync(path,
            cfgRoot.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
        return Ok(new { ok = true, note = "Saved to config.json — restart server to apply changes." });
    }

    [HttpGet("backends/detect")]
    public async Task<IActionResult> DetectBackends()
    {
        if (!IsAdmin) return Forbid();

        var ollamaUrl = "http://localhost:11434";
        bool ollamaDetected;
        List<string> ollamaModels;

        try
        {
            var ollama = new AshServer.AI.OllamaBackend(ollamaUrl);
            ollamaModels  = await ollama.ListModels();
            ollamaDetected = true;
        }
        catch
        {
            ollamaModels  = [];
            ollamaDetected = false;
        }

        return Ok(new
        {
            any_detected = ollamaDetected,
            backends = new[]
            {
                new { type = "ollama", url = ollamaUrl, detected = ollamaDetected, models = ollamaModels }
            }
        });
    }

    [HttpGet("ollama/models")]
    public async Task<IActionResult> OllamaModels()
    {
        if (!IsAdmin) return Forbid();
        try
        {
            var ollama = new AshServer.AI.OllamaBackend("http://localhost:11434");
            var models = await ollama.ListModels();
            return Ok(new { models });
        }
        catch (Exception ex)
        {
            return Ok(new { models = Array.Empty<string>(), error = ex.Message });
        }
    }

    [HttpGet("plugins")]
    public IActionResult GetPlugins()
    {
        if (!IsAdmin) return Forbid();
        var list = _plugins.Plugins.Select(p => new
        {
            p.Id, p.Name, p.Version, p.Description, p.Enabled, p.Builtin,
            tool_count = p.Tools.Count,
            tools = p.Tools.Select(t => new { t.Name, t.Description, handler_type = t.Handler.Type })
        });
        return Ok(new { plugins = list });
    }

    [HttpPost("plugins/{id}/toggle")]
    public IActionResult TogglePlugin(string id)
    {
        if (!IsAdmin) return Forbid();
        var plugin = _plugins.Plugins.FirstOrDefault(p => p.Id == id);
        if (plugin == null) return NotFound(new { error = "Plugin not found" });
        if (plugin.Builtin) return BadRequest(new { error = "Built-in plugins cannot be toggled" });
        _plugins.SetEnabled(id, !plugin.Enabled);
        _agy?.RecycleIdleWorkers("plugin_toggled");
        return Ok(new { ok = true, id, enabled = plugin.Enabled });
    }

    [HttpPost("plugins/reload")]
    public IActionResult ReloadPlugins()
    {
        if (!IsAdmin) return Forbid();
        _plugins.Reload();
        _agy?.RecycleIdleWorkers("plugins_reloaded");
        return Ok(new { ok = true, loaded = _plugins.LoadedCount, enabled = _plugins.EnabledCount });
    }

    private static bool IsAllowedBackupName(string filename) =>
        !string.IsNullOrEmpty(filename) &&
        !filename.Contains("..") && !filename.Contains('/') && !filename.Contains('\\') &&
        filename.EndsWith(".db", StringComparison.OrdinalIgnoreCase) &&
        (filename.StartsWith("haven_server_backup_", StringComparison.OrdinalIgnoreCase) ||
         filename.StartsWith("ash_server_backup_", StringComparison.OrdinalIgnoreCase));

    [HttpPost("backup")]
    public async Task<IActionResult> Backup()
    {
        if (!IsAdmin) return Forbid();
        var fullPath = Path.GetFullPath(_db.DbPath);
        if (!System.IO.File.Exists(fullPath))
            return NotFound(new { error = $"Database file not found: {fullPath}" });

        var backupName = $"haven_server_backup_{DateTime.UtcNow:yyyyMMdd_HHmmss}.db";
        var dir = Path.GetDirectoryName(fullPath) ?? Directory.GetCurrentDirectory();
        var backupPath = Path.Combine(dir, backupName);

        await _db.CreateOnlineBackupAsync(backupPath);
        var size = new FileInfo(backupPath).Length;

        return Ok(new
        {
            ok = true,
            filename = backupName,
            size,
            method = "sqlite_vacuum_into",
            message = "WAL-safe compacted SQLite backup created successfully."
        });
    }

    [HttpPost("database/compact")]
    public async Task<IActionResult> CompactDatabase()
    {
        if (!IsAdmin) return Forbid();
        var fullPath = Path.GetFullPath(_db.DbPath);
        long beforeSize = System.IO.File.Exists(fullPath) ? new FileInfo(fullPath).Length : 0;
        var walPath = fullPath + "-wal";
        long beforeWal = System.IO.File.Exists(walPath) ? new FileInfo(walPath).Length : 0;

        await _db.CheckpointAndCompactAsync();

        long afterSize = System.IO.File.Exists(fullPath) ? new FileInfo(fullPath).Length : 0;
        long afterWal = System.IO.File.Exists(walPath) ? new FileInfo(walPath).Length : 0;

        return Ok(new
        {
            ok = true,
            before_size = beforeSize,
            after_size = afterSize,
            before_wal_size = beforeWal,
            after_wal_size = afterWal,
            message = "WAL journal checkpointed and database compacted."
        });
    }

    [HttpGet("database/status")]
    public IActionResult GetDatabaseStatus()
    {
        if (!IsAdmin) return Forbid();

        var fullPath = Path.GetFullPath(_db.DbPath);
        long dbSize = System.IO.File.Exists(fullPath) ? new FileInfo(fullPath).Length : 0;
        var walPath = fullPath + "-wal";
        long walSize = System.IO.File.Exists(walPath) ? new FileInfo(walPath).Length : 0;

        var dir = Path.GetDirectoryName(fullPath) ?? Directory.GetCurrentDirectory();
        var backupFiles = new List<object>();
        if (Directory.Exists(dir))
        {
            var files = Directory.GetFiles(dir, "haven_server_backup_*.db")
                .Concat(Directory.GetFiles(dir, "ash_server_backup_*.db"))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Select(f => new FileInfo(f))
                .OrderByDescending(fi => fi.CreationTimeUtc);

            foreach (var fi in files)
            {
                backupFiles.Add(new
                {
                    filename = fi.Name,
                    size = fi.Length,
                    created_at = fi.CreationTimeUtc.ToString("o")
                });
            }
        }

        return Ok(new
        {
            path = _db.DbPath,
            full_path = fullPath,
            size = dbSize,
            wal_size = walSize,
            journal_mode = "WAL",
            backups = backupFiles
        });
    }

    [HttpGet("database/backups/{filename}/download")]
    public IActionResult DownloadBackup(string filename)
    {
        if (!IsAdmin) return Forbid();
        if (!IsAllowedBackupName(filename))
            return BadRequest(new { error = "Invalid backup filename" });

        var dir = Path.GetDirectoryName(Path.GetFullPath(_db.DbPath)) ?? Directory.GetCurrentDirectory();
        var targetFile = Path.Combine(dir, filename);
        if (!System.IO.File.Exists(targetFile))
            return NotFound(new { error = "Backup file not found" });

        return PhysicalFile(targetFile, "application/vnd.sqlite3", filename);
    }

    [HttpDelete("database/backups/{filename}")]
    public IActionResult DeleteBackup(string filename)
    {
        if (!IsAdmin) return Forbid();
        if (!IsAllowedBackupName(filename))
            return BadRequest(new { error = "Invalid backup file format" });

        var dir = Path.GetDirectoryName(Path.GetFullPath(_db.DbPath)) ?? Directory.GetCurrentDirectory();
        var targetFile = Path.Combine(dir, filename);

        if (!System.IO.File.Exists(targetFile))
            return NotFound(new { error = "Backup file not found" });

        try
        {
            System.IO.File.Delete(targetFile);
            return Ok(new { ok = true, message = "Backup deleted successfully" });
        }
        catch (Exception ex)
        {
            return StatusCode(500, new { error = $"Failed to delete backup: {ex.Message}" });
        }
    }

    // ── Roles CRUD ──────────────────────────────────────────────────────────

    [HttpGet("roles")]
    public async Task<IActionResult> GetRoles()
    {
        if (!IsAdmin) return Forbid();
        var roles = await _db.GetRoles();
        return Ok(new { roles });
    }

    [HttpGet("roles/{id:int}")]
    public async Task<IActionResult> GetRole(int id)
    {
        if (!IsAdmin) return Forbid();
        var role = await _db.GetRole(id);
        return role == null ? NotFound() : Ok(role);
    }

    [HttpPost("roles")]
    public async Task<IActionResult> CreateRole([FromBody] RoleCreateRequest req)
    {
        if (!IsAdmin) return Forbid();
        if (string.IsNullOrWhiteSpace(req.Name))
            return BadRequest(new { error = "Role name is required" });

        // Validate permissions
        var validPerms = req.Permissions?.Where(p => AshServer.Auth.Permissions.All.Contains(p)).ToList() ?? [];
        var role = await _db.CreateRole(req.Name.Trim(), req.Description ?? "", req.Color ?? "#6366f1", validPerms);
        return Ok(new { ok = true, role });
    }

    [HttpPut("roles/{id:int}")]
    public async Task<IActionResult> UpdateRole(int id, [FromBody] RoleUpdateRequest req)
    {
        if (!IsAdmin) return Forbid();
        var existing = await _db.GetRole(id);
        if (existing == null) return NotFound();

        var validPerms = req.Permissions?.Where(p => AshServer.Auth.Permissions.All.Contains(p)).ToList();
        await _db.UpdateRole(id, req.Name, req.Description, req.Color, validPerms);
        return Ok(new { ok = true });
    }

    [HttpDelete("roles/{id:int}")]
    public async Task<IActionResult> DeleteRole(int id)
    {
        if (!IsAdmin) return Forbid();
        var existing = await _db.GetRole(id);
        if (existing == null) return NotFound();
        if (existing.IsSystem) return BadRequest(new { error = "System roles cannot be deleted" });
        await _db.DeleteRole(id);
        return Ok(new { ok = true });
    }

    [HttpGet("permissions")]
    public IActionResult ListPermissions()
    {
        if (!IsAdmin) return Forbid();
        var perms = AshServer.Auth.Permissions.All.Select(p => new
        {
            id = p,
            label = AshServer.Auth.Permissions.Labels.GetValueOrDefault(p, p)
        });
        return Ok(new { permissions = perms });
    }

    // ── User ↔ Role assignment ───────────────────────────────────────────────

    [HttpPost("users/{userId:int}/roles")]
    public async Task<IActionResult> AssignRole(int userId, [FromBody] Dictionary<string, int> body)
    {
        if (!IsAdmin) return Forbid();
        if (!body.TryGetValue("role_id", out var roleId))
            return BadRequest(new { error = "role_id required" });
        var role = await _db.GetRole(roleId);
        if (role == null) return NotFound(new { error = "Role not found" });
        await _db.AssignRole(userId, roleId);
        return Ok(new { ok = true });
    }

    [HttpDelete("users/{userId:int}/roles/{roleId:int}")]
    public async Task<IActionResult> RemoveRole(int userId, int roleId)
    {
        if (!IsAdmin) return Forbid();
        if (roleId == 1) return BadRequest(new { error = "Cannot remove the default 'user' role" });
        await _db.RemoveRole(userId, roleId);
        return Ok(new { ok = true });
    }

    [HttpGet("updates/check")]
    public async Task<IActionResult> CheckForUpdates([FromQuery] string? channel = null, [FromQuery] bool force = false, CancellationToken ct = default)
    {
        if (!IsAdmin) return Forbid();
        var resultTask = _updateManager.CheckForUpdatesAsync(channel, force, ct);
        var exposureTask = _mesh.EvaluateNetworkExposureAsync(ct);
        await Task.WhenAll(resultTask, exposureTask);
        var result = resultTask.Result;
        var exposure = exposureTask.Result;

        return Ok(new
        {
            has_update = result.HasUpdate,
            current_version = result.CurrentVersion,
            latest_version = result.LatestVersion,
            release_notes = result.ReleaseNotes,
            download_url = result.DownloadUrl,
            rid = result.Rid,
            install_mode = result.InstallMode,
            is_service = result.IsService,
            can_apply_ota = result.CanApplyOta,
            ota_disabled_reason = result.OtaDisabledReason,
            channel = result.Channel,
            release_url = result.ReleaseUrl,
            published_at = result.PublishedAt,
            asset_name = result.AssetName,
            asset_size_bytes = result.AssetSizeBytes,
            sha256 = result.Sha256,
            suite_download_url = result.SuiteDownloadUrl,
            suite_asset_name = result.SuiteAssetName,
            suite_asset_size_bytes = result.SuiteAssetSizeBytes,
            suite_sha256 = result.SuiteSha256,
            suite_installer_url = result.SuiteInstallerUrl,
            linux_package_url = result.LinuxPackageUrl,
            check_failed = result.CheckFailed,
            ota_status = _updateManager.GetProgressSnapshot(),
            public_exposure_detected = exposure.PublicExposureDetected,
            network_exposure = exposure
        });
    }

    [HttpGet("network/exposure")]
    public async Task<IActionResult> GetNetworkExposure(CancellationToken ct)
    {
        if (!IsAdmin) return Forbid();
        return Ok(await _mesh.EvaluateNetworkExposureAsync(ct));
    }

    [HttpPost("network/exposure/suppress")]
    public async Task<IActionResult> SetExposureWarningSuppression([FromBody] JsonElement body)
    {
        if (!IsAdmin) return Forbid();
        var suppress = true;
        if (body.ValueKind == JsonValueKind.Object &&
            body.TryGetProperty("suppress", out var s) &&
            (s.ValueKind == JsonValueKind.True || s.ValueKind == JsonValueKind.False))
        {
            suppress = s.GetBoolean();
        }

        var path = AppConfigPath;
        System.Text.Json.Nodes.JsonObject root;
        if (System.IO.File.Exists(path))
        {
            try { root = System.Text.Json.Nodes.JsonNode.Parse(await System.IO.File.ReadAllTextAsync(path))!.AsObject(); }
            catch { root = new System.Text.Json.Nodes.JsonObject(); }
        }
        else { root = new System.Text.Json.Nodes.JsonObject(); }

        root["SuppressPublicExposureWarning"] = suppress;
        await System.IO.File.WriteAllTextAsync(path,
            root.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));

        return Ok(new { ok = true, suppressed = suppress });
    }

    [HttpGet("updates/status")]
    public IActionResult GetUpdateStatus()
    {
        if (!IsAdmin) return Forbid();
        return Ok(_updateManager.GetProgressSnapshot());
    }

    [HttpGet("network/mesh")]
    public async Task<IActionResult> GetMeshNetworkStatus(CancellationToken ct)
    {
        if (!IsAdmin) return Forbid();
        var snapshot = await _mesh.GetStatusAsync(ct);
        return Ok(snapshot);
    }

    [HttpPost("network/mesh/scan")]
    public async Task<IActionResult> ScanMeshPeers(CancellationToken ct)
    {
        if (!IsAdmin) return Forbid();
        var peers = await _mesh.ScanPeersForHavenServicesAsync(ct);
        return Ok(new
        {
            ok = true,
            scanned = peers.Count,
            haven_nodes = peers.Count(p => p.HavenServerOnline == true || p.HavenLlmOnline == true || p.HavenDiffusionOnline == true),
            peers
        });
    }

    [HttpPost("network/mesh/config")]
    public async Task<IActionResult> SaveMeshConfig([FromBody] JsonElement body)
    {
        if (!IsAdmin) return Forbid();

        bool? meshOnly = null;
        if (body.ValueKind == JsonValueKind.Object &&
            body.TryGetProperty("mesh_only", out var mo) &&
            (mo.ValueKind == JsonValueKind.True || mo.ValueKind == JsonValueKind.False))
        {
            meshOnly = mo.GetBoolean();
        }

        string? preferred = null;
        if (body.ValueKind == JsonValueKind.Object &&
            body.TryGetProperty("preferred_provider", out var pp) &&
            pp.ValueKind == JsonValueKind.String)
        {
            var val = (pp.GetString() ?? "auto").Trim().ToLowerInvariant();
            string[] allowed = ["auto", "netbird", "tailscale", "zerotier", "wireguard"];
            if (!allowed.Contains(val))
                return BadRequest(new { error = "preferred_provider must be one of: auto, netbird, tailscale, zerotier, wireguard" });
            preferred = val;
        }

        await PersistMeshConfigAsync(meshOnly, preferred);

        return Ok(new
        {
            ok = true,
            mesh_only = meshOnly ?? (_config.GetValue("MeshOnly", false) || _config.GetValue("TailscaleOnly", false)),
            preferred_provider = preferred ?? (_config["MeshProvider"] ?? "auto"),
            note = "Mesh network policy saved to config.json. Restart server to apply Kestrel binding changes."
        });
    }

    [HttpPost("network/mesh/add-backend")]
    public async Task<IActionResult> AddMeshPeerBackend([FromBody] JsonElement body)
    {
        if (!IsAdmin) return Forbid();
        if (body.ValueKind != JsonValueKind.Object)
            return BadRequest(new { error = "JSON body required" });

        var ip = body.TryGetProperty("ip", out var ipEl) && ipEl.ValueKind == JsonValueKind.String
            ? (ipEl.GetString() ?? "").Trim()
            : "";
        if (!System.Net.IPAddress.TryParse(ip, out var parsedIp))
            return BadRequest(new { error = "A valid peer IP address is required." });

        var peerName = body.TryGetProperty("name", out var nameEl) && nameEl.ValueKind == JsonValueKind.String
            ? (nameEl.GetString() ?? "").Trim()
            : ip;
        if (string.IsNullOrWhiteSpace(peerName)) peerName = ip;

        var port = 11436;
        if (body.TryGetProperty("port", out var portEl) && portEl.TryGetInt32(out var p) && p is >= 1 and <= 65535)
            port = p;

        var provider = body.TryGetProperty("provider", out var provEl) && provEl.ValueKind == JsonValueKind.String
            ? (provEl.GetString() ?? "mesh").Trim()
            : "mesh";

        var host = parsedIp.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6 ? $"[{parsedIp}]" : parsedIp.ToString();
        var baseUrl = $"http://{host}:{port}";
        var displayName = $"Mesh Peer · {peerName} ({provider})";

        var existing = (await _db.GetAllBackends())
            .FirstOrDefault(b => b.BaseUrl.TrimEnd('/').Equals(baseUrl, StringComparison.OrdinalIgnoreCase));

        if (existing != null)
        {
            return Ok(new { ok = true, already_exists = true, backend = MapBackendSummary(existing) });
        }

        var created = await _db.CreateBackend(displayName, "haven_cpp", baseUrl, null);
        _backends.Invalidate();
        _log.LogInformation("[mesh] Registered mesh peer LLM backend '{Name}' at {Url}", displayName, baseUrl);

        return Ok(new { ok = true, already_exists = false, backend = MapBackendSummary(created) });
    }

    [HttpPost("updates/apply")]
    public IActionResult ApplyUpdate([FromBody] JsonElement body)
    {
        if (!IsAdmin) return Forbid();
        if (body.ValueKind != JsonValueKind.Object)
            return BadRequest(new { error = "JSON body is required" });

        static string? Str(JsonElement el, string key) =>
            el.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

        var downloadUrl = Str(body, "download_url");
        var packageType = Str(body, "package_type") ?? "server";
        var expectedSha = Str(body, "expected_sha256");
        var targetVer = Str(body, "target_version");

        var (accepted, statusCode, message) = _updateManager.TryStartUpdate(downloadUrl, packageType, expectedSha, targetVer);
        if (!accepted)
            return StatusCode(statusCode, new { ok = false, error = message, status = _updateManager.GetProgressSnapshot() });

        return Ok(new { ok = true, message, status = _updateManager.GetProgressSnapshot() });
    }
}

// ── MCP Controller ─────────────────────────────────────────────────────────

[ApiController]
[Route("api/mcp")]
[Authorize]
public class McpController : ControllerBase
{
    private readonly McpManager _mcp;
    private readonly Database   _db;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly AshServer.AI.AgyCliSubsystem? _agy;
    private const string RegistryUrl = "https://raw.githubusercontent.com/ssfdre38/mcp-registry/master/registry.json";

    public McpController(McpManager mcp, Database db, IHttpClientFactory httpClientFactory, AshServer.AI.AgyCliSubsystem? agy = null)
    {
        _mcp = mcp;
        _db = db;
        _httpClientFactory = httpClientFactory;
        _agy = agy;
    }

    private bool IsAdmin => User.FindFirstValue("is_admin") == "true";

    /// <summary>Lists all configured MCP servers and their connection status/tools.</summary>
    [HttpGet("servers")]
    public IActionResult ListServers()
    {
        var servers = _mcp.GetServerInfos();
        return Ok(new
        {
            servers,
            total       = servers.Count,
            connected   = servers.Count(s => s.Connected),
            total_tools = servers.Sum(s => s.ToolCount)
        });
    }

    /// <summary>Returns full editable configuration for a single MCP server (Admin only).</summary>
    [HttpGet("servers/{id}")]
    public async Task<IActionResult> GetServer(string id)
    {
        if (!IsAdmin) return Forbid();
        var server = await _db.GetMcpServer(id);
        if (server is null) return NotFound(new { error = "MCP server not found" });
        return Ok(new { server });
    }

    [HttpPost("servers")]
    public async Task<IActionResult> CreateServer([FromBody] McpServerCreateRequest req)
    {
        if (!IsAdmin) return Forbid();
        if (string.IsNullOrWhiteSpace(req.Name)) return BadRequest(new { error = "Name is required" });

        var id = string.IsNullOrWhiteSpace(req.Id)
            ? Guid.NewGuid().ToString("N")[..8]
            : req.Id.Trim().ToLower().Replace(' ', '-');

        var config = new McpServerConfig
        {
            Id      = id,
            Name    = req.Name.Trim(),
            Type    = req.Type is "http" or "stdio" ? req.Type : "stdio",
            Command = req.Command?.Trim() ?? "",
            Args    = req.Args ?? [],
            Env     = req.Env ?? new(),
            Url     = req.Url?.Trim() ?? "",
            Enabled = req.Enabled,
        };

        var connected = await _mcp.AddServerAsync(config);
        _agy?.RecycleIdleWorkers("external_mcp_added");
        return Ok(new { ok = true, id, connected });
    }

    [HttpPut("servers/{id}")]
    public async Task<IActionResult> UpdateServer(string id, [FromBody] McpServerCreateRequest req)
    {
        if (!IsAdmin) return Forbid();
        var existing = await _db.GetMcpServer(id);
        if (existing is null) return NotFound();

        var resolvedType = req.Type is "http" or "stdio" ? req.Type : existing.Type;
        var resolvedName = !string.IsNullOrWhiteSpace(req.Name) ? req.Name.Trim() : existing.Name;
        var resolvedCmd = !string.IsNullOrWhiteSpace(req.Command)
            ? req.Command.Trim()
            : (resolvedType == "stdio" ? existing.Command : "");
        var resolvedUrl = !string.IsNullOrWhiteSpace(req.Url)
            ? req.Url.Trim()
            : (resolvedType == "http" ? existing.Url : "");

        var config = new McpServerConfig
        {
            Id      = id,
            Name    = resolvedName,
            Type    = resolvedType,
            Command = resolvedCmd,
            Args    = req.Args ?? existing.Args,
            Env     = req.Env ?? existing.Env,
            Url     = resolvedUrl,
            Enabled = req.Enabled,
        };

        var connected = await _mcp.UpdateServerAsync(config);
        _agy?.RecycleIdleWorkers("external_mcp_updated");
        return Ok(new { ok = true, connected });
    }

    [HttpDelete("servers/{id}")]
    public async Task<IActionResult> DeleteServer(string id)
    {
        if (!IsAdmin) return Forbid();
        var existing = await _db.GetMcpServer(id);
        if (existing is null) return NotFound();
        await _mcp.DeleteServerAsync(id);
        _agy?.RecycleIdleWorkers("external_mcp_deleted");
        return Ok(new { ok = true });
    }

    [HttpPost("servers/{id}/toggle")]
    public async Task<IActionResult> ToggleServer(string id, [FromBody] McpToggleRequest req)
    {
        if (!IsAdmin) return Forbid();
        var connected = await _mcp.ToggleServerAsync(id, req.Enabled);
        _agy?.RecycleIdleWorkers("external_mcp_toggled");
        return Ok(new { ok = true, enabled = req.Enabled, connected });
    }

    [HttpPost("servers/{id}/reconnect")]
    public async Task<IActionResult> ReconnectServer(string id)
    {
        if (!IsAdmin) return Forbid();
        var connected = await _mcp.ReconnectAsync(id);
        _agy?.RecycleIdleWorkers("external_mcp_reconnected");
        return Ok(new { ok = true, connected });
    }

    [HttpGet("registry")]
    public async Task<IActionResult> GetRegistry()
    {
        if (!IsAdmin) return Forbid();

        string json = "";
        try
        {
            var client = _httpClientFactory.CreateClient();
            client.DefaultRequestHeaders.UserAgent.ParseAdd("AshServer-Agent/1.0");
            json = await client.GetStringAsync(RegistryUrl);
        }
        catch
        {
            var fallbackPath = @"C:\Users\admin\.gemini\antigravity\scratch\mcp-registry\registry.json";
            if (System.IO.File.Exists(fallbackPath))
            {
                json = await System.IO.File.ReadAllTextAsync(fallbackPath);
            }
        }

        if (string.IsNullOrWhiteSpace(json))
        {
            return BadRequest(new { error = "Failed to fetch MCP registry. Make sure you have internet access." });
        }

        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            var serversEl = root.GetProperty("servers");
            
            var activeServers = _mcp.GetServerInfos();

            var resultList = new List<object>();
            foreach (var item in serversEl.EnumerateArray())
            {
                var id = item.GetProperty("id").GetString() ?? "";
                var active = activeServers.FirstOrDefault(s => string.Equals(s.Id, id, StringComparison.OrdinalIgnoreCase));
                
                resultList.Add(new
                {
                    id = id,
                    name = item.GetProperty("name").GetString() ?? "",
                    description = item.GetProperty("description").GetString() ?? "",
                    type = item.GetProperty("type").GetString() ?? "stdio",
                    command = item.GetProperty("command").GetString() ?? "",
                    args = item.GetProperty("args").Clone(),
                    env_variables = item.GetProperty("env_variables").Clone(),
                    installed = active != null,
                    enabled = active?.Connected ?? false
                });
            }

            return Ok(new { servers = resultList });
        }
        catch (Exception ex)
        {
            return BadRequest(new { error = $"Failed to parse registry data: {ex.Message}" });
        }
    }

    [HttpPost("registry/install")]
    public async Task<IActionResult> InstallApp([FromBody] McpInstallRequest req)
    {
        if (!IsAdmin) return Forbid();
        if (string.IsNullOrWhiteSpace(req.Id) || string.IsNullOrWhiteSpace(req.Name))
            return BadRequest(new { error = "id and name are required" });

        var env = new Dictionary<string, string>();
        if (req.EnvVariables != null)
        {
            foreach (var kvp in req.EnvVariables)
            {
                if (!string.IsNullOrWhiteSpace(kvp.Value))
                {
                    env[kvp.Key] = kvp.Value.Trim();
                }
            }
        }

        var args = new List<string>();
        if (req.Args != null)
        {
            foreach (var arg in req.Args)
            {
                var processed = arg;
                if (req.EnvVariables != null)
                {
                    foreach (var kvp in req.EnvVariables)
                    {
                        processed = processed.Replace($"{{{kvp.Key}}}", kvp.Value ?? "");
                    }
                }
                args.Add(processed);
            }
        }

        var config = new McpServerConfig
        {
            Id = req.Id.Trim().ToLower().Replace(' ', '-'),
            Name = req.Name.Trim(),
            Type = req.Type is "http" or "stdio" ? req.Type : "stdio",
            Command = req.Command?.Trim() ?? "",
            Args = args,
            Env = env,
            Url = req.Url?.Trim() ?? "",
            Enabled = true
        };

        var connected = await _mcp.AddServerAsync(config);
        _agy?.RecycleIdleWorkers("external_mcp_installed");
        return Ok(new { ok = true, id = config.Id, connected });
    }
}

public record McpToggleRequest(bool Enabled);

// ── Identity Controller ─────────────────────────────────────────────────────

[ApiController]
[Route("api/admin")]
[Authorize]
public class IdentityController : ControllerBase
{
    private readonly Database _db;
    private bool IsAdmin => User.FindFirstValue("is_admin") == "true";

    public IdentityController(Database db) => _db = db;

    // ── External identity management ─────────────────────────────────────

    [HttpGet("users/{userId:int}/identities")]
    public async Task<IActionResult> GetIdentities(int userId)
    {
        if (!IsAdmin) return Forbid();
        var identities = await _db.GetIdentitiesForUser(userId);
        return Ok(new { identities });
    }

    [HttpPost("users/{userId:int}/identities")]
    public async Task<IActionResult> LinkIdentity(int userId, [FromBody] AdminLinkRequest req)
    {
        if (!IsAdmin) return Forbid();
        if (string.IsNullOrWhiteSpace(req.Provider) || string.IsNullOrWhiteSpace(req.ExternalId))
            return BadRequest(new { error = "provider and external_id are required" });

        var identity = await _db.AddIdentity(userId, req.Provider.Trim().ToLower(), req.ExternalId.Trim(), req.ExternalUsername?.Trim());
        return Ok(new { ok = true, identity });
    }

    [HttpDelete("identities/{id:int}")]
    public async Task<IActionResult> UnlinkIdentity(int id)
    {
        if (!IsAdmin) return Forbid();
        await _db.RemoveIdentity(id);
        return Ok(new { ok = true });
    }

    // ── Channel configs ───────────────────────────────────────────────────

    [HttpGet("channels")]
    public async Task<IActionResult> GetChannels()
    {
        if (!IsAdmin) return Forbid();
        var channels = await _db.GetChannelConfigs();
        var roles    = await _db.GetRoles();
        return Ok(new { channels, roles });
    }

    [HttpPost("channels")]
    public async Task<IActionResult> UpsertChannel([FromBody] ChannelConfigRequest req)
    {
        if (!IsAdmin) return Forbid();
        if (string.IsNullOrWhiteSpace(req.Provider) || string.IsNullOrWhiteSpace(req.ChannelId))
            return BadRequest(new { error = "provider and channel_id are required" });

        var cfg = new ChannelConfig(0, req.Provider.Trim().ToLower(), req.GuildId?.Trim(),
            req.ChannelId.Trim(), req.Label?.Trim(), req.Enabled, req.AllowUnlinked,
            req.UnlinkedRoleId, req.AgentEnabled, req.MaxTurns,
            req.ToolAllowlist ?? [], "");
        var saved = await _db.UpsertChannelConfig(cfg);
        return Ok(new { ok = true, channel = saved });
    }

    [HttpDelete("channels/{id:int}")]
    public async Task<IActionResult> DeleteChannel(int id)
    {
        if (!IsAdmin) return Forbid();
        await _db.DeleteChannelConfig(id);
        return Ok(new { ok = true });
    }

    // ── Audit log ─────────────────────────────────────────────────────────

    [HttpGet("audit")]
    public async Task<IActionResult> GetAudit([FromQuery] string? provider, [FromQuery] string? channel_id, [FromQuery] int limit = 100)
    {
        if (!IsAdmin) return Forbid();
        var entries = await _db.GetAuditLog(provider, channel_id, Math.Min(limit, 500));
        return Ok(new { entries });
    }
}

// ── Self-Link Controller (authenticated users) ──────────────────────────────

[ApiController]
[Route("api/auth")]
[Authorize]
public class LinkController : ControllerBase
{
    private readonly Database _db;
    private int UserId => int.Parse(User.FindFirstValue(ClaimTypes.NameIdentifier)!);
    private bool IsAdmin => User.FindFirstValue("is_admin") == "true";

    public LinkController(Database db) => _db = db;

    [HttpPost("link/request")]
    public async Task<IActionResult> RequestLinkCode([FromBody] LinkCodeRequest req)
    {
        if (string.IsNullOrWhiteSpace(req.Provider))
            return BadRequest(new { error = "provider is required" });

        var provider   = req.Provider.Trim().ToLower();
        var code       = Guid.NewGuid().ToString("N")[..12].ToUpper();
        var expiresAt  = DateTime.UtcNow.AddMinutes(10);
        await _db.SaveLinkCode(code, UserId, provider, expiresAt);

        var instructions = provider switch {
            "discord"  => $"In Discord, run: /link {code}",
            "slack"    => $"In Slack, run: /ash-link {code}",
            "whatsapp" => $"In WhatsApp, send: /link {code}",
            _          => $"Send this code to the bot: {code}"
        };

        return Ok(new LinkCodeResponse(code, expiresAt.ToString("o"), instructions));
    }

    [HttpGet("identities")]
    public async Task<IActionResult> MyIdentities()
    {
        var identities = await _db.GetIdentitiesForUser(UserId);
        return Ok(new { identities });
    }

    [HttpDelete("identities/{id:int}")]
    public async Task<IActionResult> UnlinkSelf(int id)
    {
        var identities = await _db.GetIdentitiesForUser(UserId);
        if (!identities.Any(i => i.Id == id))
            return NotFound(new { error = "Identity not found or not yours" });
        await _db.RemoveIdentity(id);
        return Ok(new { ok = true });
    }
}

// ── Bot Link Confirm (called by external bots, no user auth) ───────────────

[ApiController]
[Route("api/bot")]
public class BotController : ControllerBase
{
    private readonly Database _db;
    private readonly IConfiguration _config;

    public BotController(Database db, IConfiguration config) { _db = db; _config = config; }

    // Bot authenticates with a shared secret from appsettings (constant-time comparison)
    private bool IsBotAuthorized()
    {
        var secret = _config["ThirdPartyChat:BotLinkSecret"] ?? _config["Bot:Secret"];
        if (string.IsNullOrWhiteSpace(secret)) return false;
        var provided = Request.Headers["X-Bot-Secret"].FirstOrDefault() ?? "";
        var a = Encoding.UTF8.GetBytes(secret);
        var b = Encoding.UTF8.GetBytes(provided);
        return a.Length == b.Length && CryptographicOperations.FixedTimeEquals(a, b);
    }

    /// <summary>
    /// Called by the Discord/Slack bot when a user submits their link code.
    /// Confirms identity link: code + external_id → links to the user who generated the code.
    /// </summary>
    [HttpPost("link/confirm")]
    public async Task<IActionResult> ConfirmLink([FromBody] LinkConfirmRequest req)
    {
        if (!IsBotAuthorized()) return Unauthorized(new { error = "Invalid bot secret" });
        if (string.IsNullOrWhiteSpace(req.Code) || string.IsNullOrWhiteSpace(req.ExternalId))
            return BadRequest(new { error = "code and external_id are required" });

        var result = await _db.ConsumeLinkCode(req.Code.Trim().ToUpper());
        if (result is null)
            return BadRequest(new { error = "Code is invalid, expired, or already used" });

        var (userId, provider) = result.Value;
        var identity = await _db.AddIdentity(userId, provider, req.ExternalId.Trim(), req.ExternalUsername?.Trim());
        return Ok(new { ok = true, user_id = userId, provider, identity });
    }
}

// ── Chat Providers Controller ───────────────────────────────────────────────

[ApiController]
[Route("api/admin/chat-providers")]
[Authorize]
public class ChatProvidersController : ControllerBase
{
    private readonly IConfiguration _config;
    private readonly IWebHostEnvironment _env;
    private readonly AshServer.Chat.WhatsApp.WhatsAppBot _whatsapp;
    private bool IsAdmin => User.FindFirstValue("is_admin") == "true";

    private static readonly string MaskPlaceholder = "••••";

    public ChatProvidersController(IConfiguration config, IWebHostEnvironment env, AshServer.Chat.WhatsApp.WhatsAppBot whatsapp)
    {
        _config = config;
        _env = env;
        _whatsapp = whatsapp;
    }

    private string ConfigPath =>
        Path.Combine(AppContext.BaseDirectory, "config.json");

    private static string MaskToken(string? val) =>
        string.IsNullOrEmpty(val) ? "" : MaskPlaceholder + val[^Math.Min(4, val.Length)..];

    private static bool IsMasked(string? val) =>
        val != null && val.StartsWith(MaskPlaceholder);

    [HttpGet]
    public IActionResult GetProviders()
    {
        if (!IsAdmin) return Forbid();

        var s = _config.GetSection("ThirdPartyChat");
        return Ok(new
        {
            bot_link_secret   = MaskToken(s["BotLinkSecret"] ?? _config["Bot:Secret"]),
            discord = new {
                enabled         = s.GetValue("Discord:Enabled", false),
                bot_token       = MaskToken(s["Discord:BotToken"]),
                application_id  = s["Discord:ApplicationId"] ?? "",
                command_prefix  = s["Discord:CommandPrefix"] ?? "!",
                status_text     = s["Discord:StatusText"] ?? "",
            },
            slack = new {
                enabled         = s.GetValue("Slack:Enabled", false),
                bot_token       = MaskToken(s["Slack:BotToken"]),
                app_token       = MaskToken(s["Slack:AppToken"]),
                signing_secret  = MaskToken(s["Slack:SigningSecret"]),
            },
            telegram = new {
                enabled         = s.GetValue("Telegram:Enabled", false),
                bot_token       = MaskToken(s["Telegram:BotToken"]),
                webhook_url     = s["Telegram:WebhookUrl"] ?? "",
            },
            whatsapp = new {
                enabled              = _whatsapp.Enabled,
                mode                 = _whatsapp.Mode,
                phone_number_id      = _whatsapp.PhoneNumberId,
                access_token         = MaskToken(_whatsapp.AccessToken),
                verify_token         = MaskToken(_whatsapp.VerifyToken),
                app_secret           = MaskToken(_whatsapp.AppSecret),
                api_version          = _whatsapp.ApiVersion,
                bridge_url           = _whatsapp.BridgeUrl,
                bridge_secret        = MaskToken(_whatsapp.BridgeSecret),
                bridge_api_key       = MaskToken(_whatsapp.BridgeApiKey),
                bridge_flavor        = _whatsapp.BridgeFlavor,
                bridge_instance      = _whatsapp.BridgeInstance,
                allowed_numbers      = string.Join(", ", _whatsapp.AllowedNumbers.OrderBy(x => x)),
                allow_groups         = _whatsapp.AllowGroups,
                group_trigger_prefix = _whatsapp.GroupTriggerPrefix,
                default_model        = _whatsapp.DefaultModelOverride,
                status               = _whatsapp.GetStatusSnapshot(),
            },
        });
    }

    [HttpPost]
    public async Task<IActionResult> SaveProviders([FromBody] SaveThirdPartyChatRequest req)
    {
        if (!IsAdmin) return Forbid();

        var path = ConfigPath;
        // Bootstrap config.json from appsettings.json if it doesn't exist yet
        if (!System.IO.File.Exists(path))
        {
            var appSettingsPath = Path.Combine(_env.ContentRootPath, "appsettings.json");
            if (System.IO.File.Exists(appSettingsPath))
                System.IO.File.Copy(appSettingsPath, path);
            else
                await System.IO.File.WriteAllTextAsync(path, "{}");
        }

        // Read current file as JsonNode so we can merge without losing other keys
        var raw  = await System.IO.File.ReadAllTextAsync(path);
        var root = System.Text.Json.Nodes.JsonNode.Parse(raw)!.AsObject();

        if (!root.ContainsKey("ThirdPartyChat"))
            root["ThirdPartyChat"] = new System.Text.Json.Nodes.JsonObject();

        var tpc = root["ThirdPartyChat"]!.AsObject();

        // Bot link secret (also keep Bot:Secret in sync for BotController)
        if (!string.IsNullOrEmpty(req.BotLinkSecret) && !IsMasked(req.BotLinkSecret))
        {
            tpc["BotLinkSecret"] = req.BotLinkSecret;
            if (root.ContainsKey("Bot"))
                root["Bot"]!.AsObject()["Secret"] = req.BotLinkSecret;
        }

        // Discord
        if (req.Discord is { } d)
        {
            if (!tpc.ContainsKey("Discord")) tpc["Discord"] = new System.Text.Json.Nodes.JsonObject();
            var disc = tpc["Discord"]!.AsObject();
            disc["Enabled"]       = d.Enabled;
            if (!string.IsNullOrEmpty(d.BotToken) && !IsMasked(d.BotToken)) disc["BotToken"] = d.BotToken.Trim();
            if (!string.IsNullOrEmpty(d.ApplicationId)) disc["ApplicationId"] = d.ApplicationId;
            disc["CommandPrefix"] = d.CommandPrefix ?? "!";
            disc["StatusText"]    = d.StatusText ?? "";
        }

        // Slack
        if (req.Slack is { } sl)
        {
            if (!tpc.ContainsKey("Slack")) tpc["Slack"] = new System.Text.Json.Nodes.JsonObject();
            var slack = tpc["Slack"]!.AsObject();
            slack["Enabled"]       = sl.Enabled;
            if (!string.IsNullOrEmpty(sl.BotToken) && !IsMasked(sl.BotToken))           slack["BotToken"]      = sl.BotToken.Trim();
            if (!string.IsNullOrEmpty(sl.AppToken) && !IsMasked(sl.AppToken))           slack["AppToken"]      = sl.AppToken.Trim();
            if (!string.IsNullOrEmpty(sl.SigningSecret) && !IsMasked(sl.SigningSecret)) slack["SigningSecret"] = sl.SigningSecret.Trim();
        }

        // Telegram
        if (req.Telegram is { } tg)
        {
            if (!tpc.ContainsKey("Telegram")) tpc["Telegram"] = new System.Text.Json.Nodes.JsonObject();
            var tel = tpc["Telegram"]!.AsObject();
            tel["Enabled"]    = tg.Enabled;
            if (!string.IsNullOrEmpty(tg.BotToken) && !IsMasked(tg.BotToken)) tel["BotToken"] = tg.BotToken.Trim();
            tel["WebhookUrl"] = tg.WebhookUrl ?? "";
        }

        // WhatsApp (hot-reloads immediately without server restart)
        if (req.Whatsapp is { } wa)
        {
            if (!tpc.ContainsKey("WhatsApp")) tpc["WhatsApp"] = new System.Text.Json.Nodes.JsonObject();
            var w = tpc["WhatsApp"]!.AsObject();
            w["Enabled"] = wa.Enabled;
            if (!string.IsNullOrWhiteSpace(wa.Mode)) w["Mode"] = wa.Mode.Trim().ToLowerInvariant();
            if (wa.PhoneNumberId != null) w["PhoneNumberId"] = wa.PhoneNumberId.Trim();
            if (!string.IsNullOrEmpty(wa.AccessToken) && !IsMasked(wa.AccessToken)) w["AccessToken"] = wa.AccessToken.Trim();
            if (!string.IsNullOrEmpty(wa.VerifyToken) && !IsMasked(wa.VerifyToken)) w["VerifyToken"] = wa.VerifyToken.Trim();
            if (!string.IsNullOrEmpty(wa.AppSecret) && !IsMasked(wa.AppSecret)) w["AppSecret"] = wa.AppSecret.Trim();
            if (!string.IsNullOrWhiteSpace(wa.ApiVersion)) w["ApiVersion"] = wa.ApiVersion.Trim();
            if (wa.BridgeUrl != null) w["BridgeUrl"] = wa.BridgeUrl.Trim();
            if (!string.IsNullOrEmpty(wa.BridgeSecret) && !IsMasked(wa.BridgeSecret)) w["BridgeSecret"] = wa.BridgeSecret.Trim();
            if (!string.IsNullOrEmpty(wa.BridgeApiKey) && !IsMasked(wa.BridgeApiKey)) w["BridgeApiKey"] = wa.BridgeApiKey.Trim();
            if (!string.IsNullOrWhiteSpace(wa.BridgeFlavor)) w["BridgeFlavor"] = wa.BridgeFlavor.Trim().ToLowerInvariant();
            if (!string.IsNullOrWhiteSpace(wa.BridgeInstance)) w["BridgeInstance"] = wa.BridgeInstance.Trim();
            if (wa.AllowedNumbers != null) w["AllowedNumbers"] = wa.AllowedNumbers.Trim();
            if (wa.AllowGroups.HasValue) w["AllowGroups"] = wa.AllowGroups.Value;
            if (!string.IsNullOrWhiteSpace(wa.GroupTriggerPrefix)) w["GroupTriggerPrefix"] = wa.GroupTriggerPrefix.Trim();
            if (wa.DefaultModel != null) w["DefaultModel"] = wa.DefaultModel.Trim();
        }

        var opts = new System.Text.Json.JsonSerializerOptions { WriteIndented = true };
        await System.IO.File.WriteAllTextAsync(path, root.ToJsonString(opts));
        _whatsapp.ReloadConfig();

        return Ok(new { ok = true, note = "Saved to config.json. WhatsApp hot-reloaded immediately; restart server for Discord/Slack/Telegram changes.", whatsapp = _whatsapp.GetStatusSnapshot() });
    }
}

// ── Health endpoint (public — no auth required) ────────────────────────────

[ApiController]
[Route("health")]
public class HealthController : ControllerBase
{
    private readonly Database _db;
    private readonly BackendManager _backends;
    private readonly IConfiguration _config;
    private readonly AshServer.Chat.WhatsApp.WhatsAppBot _whatsapp;

    public HealthController(Database db, BackendManager backends, IConfiguration config, AshServer.Chat.WhatsApp.WhatsAppBot whatsapp)
    {
        _db = db; _backends = backends; _config = config; _whatsapp = whatsapp;
    }

    [HttpGet]
    [AllowAnonymous]
    public async Task<IActionResult> Get()
    {
        var uptime = Math.Max(0, (DateTimeOffset.UtcNow - Program.StartedAtUtc).TotalSeconds);

        // DB check
        bool dbOk;
        try { await _db.GetUserById(0); dbOk = true; }
        catch { dbOk = false; }

        // Backend summary — only expose count and status, not URLs or keys
        var allBackends = await _db.GetAllBackends();
        var backendList = allBackends.Select(b => (object)new
        {
            name = b.Name,
            type = b.Type
            // url intentionally omitted — do not expose in public health endpoint
        }).ToList();

        // Third-party integration status
        var discordEnabled = _config.GetValue("ThirdPartyChat:Discord:Enabled", false);
        var whatsappEnabled = _whatsapp.Enabled;

        var status = dbOk ? "ok" : "degraded";

        return Ok(new
        {
            status,
            uptime_seconds = (int)uptime,
            database = dbOk ? "ok" : "error",
            backends = new { count = allBackends.Count, items = backendList },
            integrations = new
            {
                discord = new { enabled = discordEnabled },
                whatsapp = new { enabled = whatsappEnabled, mode = _whatsapp.Mode }
            },
            process = new
            {
                ram_mb       = (int)(Process.GetCurrentProcess().WorkingSet64 / 1024 / 1024),
                thread_count = Process.GetCurrentProcess().Threads.Count
            }
        });
    }
}

public record McpInstallRequest(
    string Id,
    string Name,
    string Type,
    string? Command,
    List<string>? Args,
    Dictionary<string, string>? EnvVariables,
    string? Url
);

public class ChatRequest
{
    public string Prompt { get; set; } = string.Empty;
    public string? Image { get; set; }
    public bool Stream { get; set; }
    public string? Model { get; set; }
}
