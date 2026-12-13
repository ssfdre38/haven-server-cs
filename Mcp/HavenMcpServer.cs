using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using AshServer.AI;
using AshServer.Data;
using AshServer.Personality;
using AshServer.Plugins;
using AshServer.Service;
using Microsoft.Extensions.Configuration;

namespace AshServer.Mcp;

public sealed record HavenMcpCallContext(
    int UserId,
    bool IsAdmin,
    bool IsInternalAcp,
    string? SessionId = null
);

public sealed record HavenMcpHttpResult(
    int StatusCode,
    string? JsonBody,
    string? SessionId = null
);

/// <summary>
/// Built-in Streamable HTTP Model Context Protocol (MCP) Server hosted directly inside haven-server-cs (/mcp).
/// Automatically attached to every resident Antigravity CLI (agy acp) worker via loopback + ephemeral per-boot
/// Bearer token, and also accessible to external MCP clients using a valid Haven JWT.
///
/// Gives agy-cli (and external MCP agents) live, structured visibility into the entire Haven stack:
///   - Stack health &amp; topology (haven-cpp, haven-diffusion, 64-bit HMB, hardware profile, uptime)
///   - Unified model catalog (Local GGUF/Ollama, Compute Grid GPU workers, Diffusion checkpoints/LoRAs, AGY)
///   - Shared 64-bit HMB persistent memory vault (search, stats, remember)
///   - Local bare-metal ISO C++20 Haven Diffusion image generation &amp; gallery
///   - Hybrid Vector+BM25 RAG knowledge base (list &amp; search indexed documents)
///   - Compute Grid GPU worker pool &amp; Multi-Provider Mesh VPN telemetry
///   - Channels (WhatsApp, Discord, Telegram, Slack), Proactive Reminders, Conversation FTS5 search, Companion profile
///   - Dynamic forwarding of Haven's enabled Plugins and connected external MCP server tools
/// </summary>
public sealed class HavenMcpServer
{
    public const string ServerName = "haven-server";
    public const string DefaultProtocolVersion = "2025-03-26";
    private static readonly HashSet<string> SupportedProtocolVersions = new(StringComparer.Ordinal)
    {
        "2024-11-05",
        "2025-03-26",
        "2025-06-18",
        "2025-11-25"
    };

    private static readonly JsonSerializerOptions PrettyJson = new() { WriteIndented = true };
    private static readonly JsonSerializerOptions CompactJson = new() { WriteIndented = false };
    private static readonly Regex SafeToolNameRegex = new(@"[^a-zA-Z0-9_-]", RegexOptions.Compiled);

    private readonly Database _db;
    private readonly IConfiguration _config;
    private readonly BackendManager? _backends;
    private readonly HardwareProfiler? _profiler;
    private readonly HavenDiffusionService? _diffusion;
    private readonly HavenHmbService? _hmb;
    private readonly RagService? _rag;
    private readonly GridManager? _grid;
    private readonly MeshNetworkService? _mesh;
    private readonly PersonalityLoader? _personality;
    private readonly PluginManager? _plugins;
    private readonly McpManager? _externalMcp;
    private readonly AgyCliSubsystem? _agy;
    private readonly AshServer.Chat.WhatsApp.WhatsAppBot? _whatsapp;
    private readonly AshServer.Chat.Slack.SlackBot? _slack;

    /// <summary>
    /// Ephemeral 256-bit loopback token generated per server boot for Haven's resident ACP workers.
    /// Never written to disk and rotated automatically on restart.
    /// </summary>
    public string InternalAcpToken { get; } =
        "hv_mcp_" + Convert.ToHexString(RandomNumberGenerator.GetBytes(24)).ToLowerInvariant();

    /// <summary>
    /// Per-worker scoped ACP tokens binding each resident worker to its authoritative server-side (UserId, IsAdmin) identity.
    /// </summary>
    private readonly ConcurrentDictionary<string, (int UserId, bool IsAdmin)> _workerTokens = new(StringComparer.Ordinal);

    private static readonly HashSet<string> AdminOnlyTools = new(StringComparer.OrdinalIgnoreCase)
    {
        "haven_mesh_status",
        "haven_grid_status",
        "haven_channels_status",
        "haven_hmb_remember"
    };

    public HavenMcpServer(
        Database db,
        IConfiguration config,
        BackendManager? backends = null,
        HardwareProfiler? profiler = null,
        HavenDiffusionService? diffusion = null,
        HavenHmbService? hmb = null,
        RagService? rag = null,
        GridManager? grid = null,
        MeshNetworkService? mesh = null,
        PersonalityLoader? personality = null,
        PluginManager? plugins = null,
        McpManager? externalMcp = null,
        AgyCliSubsystem? agy = null,
        AshServer.Chat.WhatsApp.WhatsAppBot? whatsapp = null,
        AshServer.Chat.Slack.SlackBot? slack = null)
    {
        _db = db;
        _config = config;
        _backends = backends;
        _profiler = profiler;
        _diffusion = diffusion;
        _hmb = hmb;
        _rag = rag;
        _grid = grid;
        _mesh = mesh;
        _personality = personality;
        _plugins = plugins;
        _externalMcp = externalMcp;
        _agy = agy;
        _whatsapp = whatsapp;
        _slack = slack;
    }

    public bool VerifyInternalToken(string? token)
    {
        if (string.IsNullOrWhiteSpace(token)) return false;
        var a = Encoding.UTF8.GetBytes(InternalAcpToken);
        var b = Encoding.UTF8.GetBytes(token.Trim());
        return a.Length == b.Length && CryptographicOperations.FixedTimeEquals(a, b);
    }

    public string IssueWorkerToken(int userId, bool isAdmin)
    {
        var token = "hv_mcpw_" + Convert.ToHexString(RandomNumberGenerator.GetBytes(24)).ToLowerInvariant();
        _workerTokens[token] = (Math.Max(0, userId), isAdmin);
        return token;
    }

    public void RevokeWorkerToken(string? token)
    {
        if (!string.IsNullOrWhiteSpace(token))
            _workerTokens.TryRemove(token.Trim(), out _);
    }

    public bool TryValidateWorkerToken(string? token, out int userId, out bool isAdmin)
    {
        userId = 0;
        isAdmin = false;
        if (string.IsNullOrWhiteSpace(token)) return false;
        var trimmed = token.Trim();
        if (_workerTokens.TryGetValue(trimmed, out var scope))
        {
            userId = scope.UserId;
            isAdmin = scope.IsAdmin;
            return true;
        }
        return false;
    }

    public static IReadOnlyList<string> ReadOnlyToolNames { get; } =
    [
        "haven_get_stack_status",
        "haven_list_models",
        "haven_hmb_search",
        "haven_hmb_stats",
        "haven_list_gallery",
        "haven_rag_list_documents",
        "haven_rag_search",
        "haven_grid_status",
        "haven_mesh_status",
        "haven_channels_status",
        "haven_reminders_list",
        "haven_search_conversations",
        "haven_get_companion_profile"
    ];

    public object GetSummarySnapshot()
    {
        var builtinCount = BuildBuiltinToolDefs().Count;
        var pluginCount = BuildPluginToolMappings().Count;
        var extMcpCount = BuildExternalMcpToolMappings().Count;
        return new
        {
            enabled = true,
            server_name = ServerName,
            endpoint = "/mcp",
            protocol = "Streamable HTTP MCP (JSON-RPC 2.0)",
            tool_count = builtinCount + pluginCount + extMcpCount,
            builtin_tool_count = builtinCount,
            plugin_tool_count = pluginCount,
            external_mcp_tool_count = extMcpCount,
            resource_count = 4
        };
    }

    /// <summary>
    /// Builds concise Haven runtime context injected into agy acp via `_meta.antigravity.systemPrompt.append`
    /// so every AGY session knows immediately which Haven instance, subsystems, and MCP tools it is connected to.
    /// </summary>
    public string BuildAgySystemPromptAppend(
        string localBaseUrl,
        string workspaceDir,
        string permissionMode,
        bool protectHavenFiles,
        IEnumerable<string>? additionalDirs = null)
    {
        var compName = _personality?.AiName ?? PersonalityLoader.DefaultName;
        var compTagline = _personality?.AiTagline ?? PersonalityLoader.DefaultTagline;
        var llmEngine = _profiler?.ActiveLlmEngine ?? "configured";
        var diffEngine = _profiler?.ActiveDiffusionEngine ?? "configured";
        var gridCount = _grid?.ActiveWorkers.Count ?? 0;
        var pluginCount = _plugins?.EnabledCount ?? 0;
        var extMcpCount = _externalMcp?.GetServerInfos().Count(s => s.Connected) ?? 0;
        var extraDirsList = (additionalDirs ?? [])
            .Where(d => !string.IsNullOrWhiteSpace(d))
            .ToList();

        var sb = new StringBuilder();
        sb.AppendLine("[Haven Server CS Live Integration]");
        sb.AppendLine($"You are running inside Haven Server CS v{UpdateManager.CurrentVersion} ({localBaseUrl}) as the frontier AGY subsystem.");
        sb.AppendLine($"Active Companion Identity: {compName} — {compTagline}");
        sb.AppendLine($"Connected Engines: LLM={llmEngine}, Diffusion={diffEngine}, ComputeGridWorkers={gridCount}, EnabledPlugins={pluginCount}, ConnectedExternalMCPs={extMcpCount}.");
        sb.AppendLine($"Workspace: {workspaceDir} | PermissionMode: {permissionMode} | HavenSelfProtection: {(protectHavenFiles ? "enabled (config.json / *.db / .env protected)" : "disabled")}");
        if (extraDirsList.Count > 0)
            sb.AppendLine($"Additional Allowed Directories: {string.Join(", ", extraDirsList)}");
        sb.AppendLine();
        sb.AppendLine("Attached MCP Server `haven-server` gives you direct live access to Haven's subsystems and tools:");
        sb.AppendLine("- Stack & Models: `haven_get_stack_status`, `haven_list_models`, `haven_grid_status`, `haven_mesh_status`, `haven_channels_status`, `haven_get_companion_profile`");
        sb.AppendLine("- 64-Bit HMB Memory Vault: `haven_hmb_search`, `haven_hmb_remember`, `haven_hmb_stats`");
        sb.AppendLine("- Local Haven Diffusion Image Studio: `haven_generate_image`, `haven_list_gallery` (include returned `![Generated Image](/api/diffusion/gallery/...)` markdown so Haven's Chat UI renders images inline)");
        sb.AppendLine("- RAG Knowledge Base & History: `haven_rag_list_documents`, `haven_rag_search`, `haven_search_conversations`");
        sb.AppendLine("- Proactive Reminders: `haven_reminders_list`, `haven_reminders_create`, `haven_reminders_cancel`");
        if (pluginCount > 0 || extMcpCount > 0)
            sb.AppendLine("- Bridged Haven Plugins & External MCP Tools: automatically exposed under `haven_plugin_*` and `haven_mcp_*` on `haven-server`.");
        sb.AppendLine("Use these `haven-server` MCP tools whenever the user asks about Haven's status, models, memory, documents, images, grid, mesh VPN, channels, plugins, or reminders.");
        sb.AppendLine("[End Haven Server CS Live Integration]");
        return sb.ToString().TrimEnd();
    }

    public async Task<HavenMcpHttpResult> HandleJsonRpcAsync(
        string rawBody,
        HavenMcpCallContext ctx,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(rawBody))
            return JsonRpcError(null, -32700, "Empty JSON-RPC request body.", statusCode: 400);

        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(rawBody);
        }
        catch (Exception ex)
        {
            return JsonRpcError(null, -32700, $"Parse error: {ex.Message}", statusCode: 400);
        }

        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return JsonRpcError(null, -32600, "Invalid Request: expected JSON object.", statusCode: 400);

            var hasId = root.TryGetProperty("id", out var idEl) && idEl.ValueKind != JsonValueKind.Undefined;
            var idRaw = hasId ? idEl.GetRawText() : null;
            var method = root.TryGetProperty("method", out var mEl) && mEl.ValueKind == JsonValueKind.String
                ? mEl.GetString() ?? ""
                : "";
            var hasParams = root.TryGetProperty("params", out var paramsEl) && paramsEl.ValueKind == JsonValueKind.Object;

            // JSON-RPC Notification (no id) -> 202 Accepted
            if (!hasId || method.StartsWith("notifications/", StringComparison.Ordinal))
            {
                return new HavenMcpHttpResult(202, null, ctx.SessionId);
            }

            if (string.IsNullOrWhiteSpace(method))
                return JsonRpcError(idRaw, -32600, "Invalid Request: missing method.");

            try
            {
                switch (method)
                {
                    case "server/discover":
                        // Optional draft discovery method; return Method Not Found so clients use standard initialize.
                        return JsonRpcError(idRaw, -32601, "Method not found: server/discover");

                    case "initialize":
                    {
                        var requestedVersion = hasParams &&
                            paramsEl.TryGetProperty("protocolVersion", out var pvEl) &&
                            pvEl.ValueKind == JsonValueKind.String
                            ? pvEl.GetString()
                            : null;
                        var negotiated = !string.IsNullOrWhiteSpace(requestedVersion) &&
                            SupportedProtocolVersions.Contains(requestedVersion!)
                            ? requestedVersion!
                            : DefaultProtocolVersion;

                        var sessionId = string.IsNullOrWhiteSpace(ctx.SessionId)
                            ? "hv_sess_" + Guid.NewGuid().ToString("N")[..16]
                            : ctx.SessionId;

                        var result = new
                        {
                            protocolVersion = negotiated,
                            capabilities = new
                            {
                                tools = new { listChanged = true },
                                resources = new { listChanged = false }
                            },
                            serverInfo = new
                            {
                                name = ServerName,
                                version = UpdateManager.CurrentVersion
                            },
                            instructions =
                                $"Connected to Haven Server CS v{UpdateManager.CurrentVersion} ({_personality?.AiName ?? PersonalityLoader.DefaultName}). " +
                                "Use haven_* tools to inspect stack health, models, Compute Grid, Mesh VPN, channels, plugins, external MCPs, RAG docs, reminders, conversation history, 64-bit HMB memory, and local Haven Diffusion image generation."
                        };
                        return JsonRpcOk(idRaw!, result, sessionId);
                    }

                    case "ping":
                        return JsonRpcOk(idRaw!, new { }, ctx.SessionId);

                    case "tools/list":
                    {
                        var tools = await BuildAllToolDefinitionsAsync(ctx);
                        return JsonRpcOk(idRaw!, new { tools }, ctx.SessionId);
                    }

                    case "tools/call":
                    {
                        if (!hasParams || !paramsEl.TryGetProperty("name", out var nameEl) || nameEl.ValueKind != JsonValueKind.String)
                            return JsonRpcError(idRaw, -32602, "Invalid params: 'name' is required.");

                        var toolName = nameEl.GetString()!.Trim();
                        var argsEl = paramsEl.TryGetProperty("arguments", out var aEl) && aEl.ValueKind == JsonValueKind.Object
                            ? aEl
                            : EmptyObject();

                        var (text, isError) = await DispatchToolAsync(toolName, argsEl, ctx, ct);
                        return JsonRpcOk(idRaw!, new
                        {
                            content = new object[]
                            {
                                new { type = "text", text }
                            },
                            isError
                        }, ctx.SessionId);
                    }

                    case "resources/list":
                    {
                        var resources = new object[]
                        {
                            new
                            {
                                uri = "haven://status",
                                name = "Haven Stack Status",
                                description = "Live health and topology of haven-server-cs, haven-cpp, haven-diffusion, 64-bit HMB, Compute Grid, and AGY.",
                                mimeType = "application/json"
                            },
                            new
                            {
                                uri = "haven://companion",
                                name = "Active Companion Profile",
                                description = "Configured Haven AI companion persona, name, tagline, and traits.",
                                mimeType = "application/json"
                            },
                            new
                            {
                                uri = "haven://models",
                                name = "Unified Model Catalog",
                                description = "All discovered local GGUF/Ollama, Compute Grid, AGY, and Haven Diffusion models.",
                                mimeType = "application/json"
                            },
                            new
                            {
                                uri = "haven://capabilities",
                                name = "Channels, Plugins & External MCPs",
                                description = "Live inventory of messaging bots, loaded plugins, external MCP servers, and RAG documents.",
                                mimeType = "application/json"
                            }
                        };
                        return JsonRpcOk(idRaw!, new { resources }, ctx.SessionId);
                    }

                    case "resources/read":
                    {
                        if (!hasParams || !paramsEl.TryGetProperty("uri", out var uriEl) || uriEl.ValueKind != JsonValueKind.String)
                            return JsonRpcError(idRaw, -32602, "Invalid params: 'uri' is required.");

                        var uri = uriEl.GetString()!.Trim();
                        var (json, found) = await ReadResourceAsync(uri, ctx, ct);
                        if (!found)
                            return JsonRpcError(idRaw, -32002, $"Resource not found: {uri}");

                        return JsonRpcOk(idRaw!, new
                        {
                            contents = new object[]
                            {
                                new
                                {
                                    uri,
                                    mimeType = "application/json",
                                    text = json
                                }
                            }
                        }, ctx.SessionId);
                    }

                    case "prompts/list":
                        return JsonRpcOk(idRaw!, new { prompts = Array.Empty<object>() }, ctx.SessionId);

                    default:
                        return JsonRpcError(idRaw, -32601, $"Method not found: {method}");
                }
            }
            catch (OperationCanceledException)
            {
                return JsonRpcError(idRaw, -32000, "Request cancelled.");
            }
            catch (Exception ex)
            {
                return JsonRpcError(idRaw, -32603, $"Internal error: {ex.Message}");
            }
        }
    }

    // ── Tool Definitions ──────────────────────────────────────────────────────

    private async Task<List<object>> BuildAllToolDefinitionsAsync(HavenMcpCallContext ctx)
    {
        var list = new List<object>();
        foreach (var def in BuildBuiltinToolDefs())
        {
            var nameProp = def.GetType().GetProperty("name")?.GetValue(def) as string;
            if (!ctx.IsAdmin && nameProp != null && AdminOnlyTools.Contains(nameProp))
                continue;
            list.Add(def);
        }

        var canRunAgentTools = ctx.IsAdmin ||
            (ctx.UserId > 0 && await _db.UserHasPermission(ctx.UserId, AshServer.Auth.Permissions.AgentMode));
        if (!canRunAgentTools)
            return list;

        foreach (var pm in BuildPluginToolMappings())
        {
            list.Add(new
            {
                name = pm.McpName,
                description = $"[Haven Plugin: {pm.PluginName}] {pm.Description}",
                inputSchema = pm.InputSchema
            });
        }

        foreach (var em in BuildExternalMcpToolMappings())
        {
            list.Add(new
            {
                name = em.McpName,
                description = $"[Haven External MCP: {em.ServerName}] {em.Description}",
                inputSchema = em.InputSchema
            });
        }

        return list;
    }

    private static List<object> BuildBuiltinToolDefs() =>
    [
        ToolDef(
            "haven_get_stack_status",
            "Get live full-stack status of Haven Server CS: version, uptime, hardware profile (CPU/RAM/CUDA GPU), haven-cpp LLM status, haven-diffusion status, 64-bit HMB vault status, Compute Grid worker count, active companion, and AGY subsystem status.",
            EmptySchema()),
        ToolDef(
            "haven_list_models",
            "List all AI models available on Haven Server CS grouped by tier: local GGUF/haven-cpp/Ollama chat models, Compute Grid GPU worker models, AGY frontier models, Haven Diffusion image checkpoints & LoRAs, and Smart Auto-Router status.",
            EmptySchema()),
        ToolDef(
            "haven_hmb_search",
            "Search the shared 64-bit Hierarchical Memory Buffer (.hmb) vault for persistent long-term memories across all Haven channels.",
            ObjSchema(
                new Dictionary<string, object>
                {
                    ["query"] = Prop("string", "Search query or topic to recall from the 64-bit HMB vault."),
                    ["limit"] = Prop("integer", "Maximum matches to return (1-15, default 8).")
                },
                ["query"])),
        ToolDef(
            "haven_hmb_remember",
            "Commit a permanent memory anchor into Haven's shared 64-bit HMB (.hmb) vault.",
            ObjSchema(
                new Dictionary<string, object>
                {
                    ["concept"] = Prop("string", "Short concept title for the memory anchor."),
                    ["content"] = Prop("string", "Detailed truth, fact, or milestone to preserve permanently."),
                    ["category"] = new
                    {
                        type = "string",
                        description = "Memory partition category.",
                        @enum = new[] { "CORE_IDENTITY", "EPISODIC", "SEMANTIC", "EMOTIONAL" }
                    }
                },
                ["concept", "content"])),
        ToolDef(
            "haven_hmb_stats",
            "Get live statistics and health of Haven's shared 64-bit HMB memory vault.",
            EmptySchema()),
        ToolDef(
            "haven_generate_image",
            "Generate an image locally using Haven's bare-metal ISO C++20 haven-diffusion engine. Returns a Control Plane gallery URL and markdown snippet `![Generated Image](/api/diffusion/gallery/...)` that renders inline in Haven Chat UI. On CPU-only hosts, defaults to 4 steps and works fastest with LCM/Turbo full checkpoints (with baked VAE).",
            ObjSchema(
                new Dictionary<string, object>
                {
                    ["prompt"] = Prop("string", "Detailed visual description of the image to generate."),
                    ["negative_prompt"] = Prop("string", "Optional elements to avoid."),
                    ["width"] = Prop("integer", "Image width in pixels (256-1536, default 512)."),
                    ["height"] = Prop("integer", "Image height in pixels (256-1536, default 512)."),
                    ["steps"] = Prop("integer", "Denoising steps (1-60; defaults to 4 on CPU or 8 on CUDA GPU)."),
                    ["model"] = Prop("string", "Optional diffusion checkpoint filename."),
                    ["lora"] = Prop("string", "Optional LoRA filename to apply.")
                },
                ["prompt"])),
        ToolDef(
            "haven_list_gallery",
            "List recently generated images in Haven Diffusion's gallery with preview URLs.",
            ObjSchema(
                new Dictionary<string, object>
                {
                    ["limit"] = Prop("integer", "Maximum number of filenames to return (default 20).")
                })),
        ToolDef(
            "haven_rag_list_documents",
            "List all documents currently indexed in Haven's Hybrid Vector + BM25 RAG knowledge base.",
            EmptySchema()),
        ToolDef(
            "haven_rag_search",
            "Search Haven's uploaded RAG knowledge base documents and return top matching passages.",
            ObjSchema(
                new Dictionary<string, object>
                {
                    ["query"] = Prop("string", "Search query to look up across indexed documents."),
                    ["filename"] = Prop("string", "Optional exact filename filter."),
                    ["limit"] = Prop("integer", "Maximum chunks to return (1-20, default 5).")
                },
                ["query"])),
        ToolDef(
            "haven_grid_status",
            "Inspect all connected Haven Compute Grid GPU worker nodes (name, CUDA GPU/VRAM, latency, hosted models, diffusion status, active jobs, requests served).",
            EmptySchema()),
        ToolDef(
            "haven_mesh_status",
            "Inspect Haven's Multi-Provider Mesh VPN status (NetBird, Tailscale, ZeroTier, WireGuard), active mesh IP/FQDN, access URL, and discovered peers.",
            EmptySchema()),
        ToolDef(
            "haven_channels_status",
            "Inspect connected messaging channels (WhatsApp, Discord, Telegram, Slack), loaded Haven plugins, and external MCP servers configured in Haven.",
            EmptySchema()),
        ToolDef(
            "haven_reminders_list",
            "List pending proactive scheduled reminders in Haven.",
            EmptySchema()),
        ToolDef(
            "haven_reminders_create",
            "Schedule a proactive Haven reminder (delivers to Web UI and WhatsApp when enabled). Provide `when` (e.g. 'in 30m', 'at 08:30', 'every 6h') and `message`, OR an ISO-8601 `due_at_utc`.",
            ObjSchema(
                new Dictionary<string, object>
                {
                    ["message"] = Prop("string", "Reminder text to deliver."),
                    ["when"] = Prop("string", "Natural schedule such as 'in 30m', 'at 14:30', or 'every 6h'."),
                    ["due_at_utc"] = Prop("string", "Optional ISO-8601 UTC timestamp if not using 'when'.")
                },
                ["message"])),
        ToolDef(
            "haven_reminders_cancel",
            "Cancel a pending Haven reminder by its numeric ID.",
            ObjSchema(
                new Dictionary<string, object>
                {
                    ["id"] = Prop("integer", "Numeric reminder ID to cancel.")
                },
                ["id"])),
        ToolDef(
            "haven_search_conversations",
            "Full-text FTS5 search across the current user's past Haven conversations and messages.",
            ObjSchema(
                new Dictionary<string, object>
                {
                    ["query"] = Prop("string", "Keyword or phrase to search in past chat history."),
                    ["limit"] = Prop("integer", "Maximum matches to return (1-20, default 10).")
                },
                ["query"])),
        ToolDef(
            "haven_get_companion_profile",
            "Get the active Haven AI companion profile (name, avatar, tagline, personality, and traits).",
            EmptySchema())
    ];

    private sealed record BridgedPluginTool(string McpName, string OriginalName, string PluginName, string Description, JsonElement InputSchema);
    private sealed record BridgedExternalMcpTool(string McpName, string OriginalName, string ServerName, string Description, JsonElement InputSchema);

    private List<BridgedPluginTool> BuildPluginToolMappings()
    {
        var result = new List<BridgedPluginTool>();
        if (_plugins == null) return result;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var plugin in _plugins.Plugins.Where(p => p.Enabled))
        {
            foreach (var tool in plugin.Tools)
            {
                if (string.IsNullOrWhiteSpace(tool.Name)) continue;
                var safe = SafeToolNameRegex.Replace(tool.Name, "_");
                var mcpName = $"haven_plugin_{safe}";
                if (!seen.Add(mcpName)) continue;
                var schema = tool.Parameters.ValueKind == JsonValueKind.Object
                    ? tool.Parameters
                    : EmptySchemaElement();
                result.Add(new BridgedPluginTool(mcpName, tool.Name, plugin.Name, tool.Description ?? "", schema));
            }
        }
        return result;
    }

    private List<BridgedExternalMcpTool> BuildExternalMcpToolMappings()
    {
        var result = new List<BridgedExternalMcpTool>();
        if (_externalMcp == null) return result;

        var rawTools = _externalMcp.GetToolDefinitions();
        if (rawTools.ValueKind != JsonValueKind.Array) return result;

        var serverInfos = _externalMcp.GetServerInfos();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var item in rawTools.EnumerateArray())
        {
            if (!item.TryGetProperty("function", out var fn) || fn.ValueKind != JsonValueKind.Object) continue;
            var origName = fn.TryGetProperty("name", out var nEl) && nEl.ValueKind == JsonValueKind.String ? nEl.GetString() : null;
            if (string.IsNullOrWhiteSpace(origName)) continue;
            var desc = fn.TryGetProperty("description", out var dEl) && dEl.ValueKind == JsonValueKind.String ? dEl.GetString() ?? "" : "";
            var schema = fn.TryGetProperty("parameters", out var pEl) && pEl.ValueKind == JsonValueKind.Object ? pEl : EmptySchemaElement();

            var ownerServer = serverInfos.FirstOrDefault(s => s.Connected && s.Tools.Contains(origName))?.Name ?? "external";
            var safe = SafeToolNameRegex.Replace(origName, "_");
            var mcpName = $"haven_mcp_{safe}";
            if (!seen.Add(mcpName)) continue;
            result.Add(new BridgedExternalMcpTool(mcpName, origName, ownerServer, desc, schema));
        }
        return result;
    }

    // ── Tool Dispatch ─────────────────────────────────────────────────────────

    private async Task<(string Text, bool IsError)> DispatchToolAsync(
        string toolName,
        JsonElement args,
        HavenMcpCallContext ctx,
        CancellationToken ct)
    {
        switch (toolName)
        {
            case "haven_get_stack_status":
                return (JsonSerializer.Serialize(await BuildStackStatusObjectAsync(ctx, ct), PrettyJson), false);

            case "haven_list_models":
                return (JsonSerializer.Serialize(await BuildModelsObjectAsync(ct), PrettyJson), false);

            case "haven_hmb_search":
            {
                if (_hmb == null) return ("64-bit HMB service is not configured on this server.", true);
                var query = StrArg(args, "query");
                if (string.IsNullOrWhiteSpace(query)) return ("'query' parameter is required.", true);
                var limit = Math.Clamp(IntArg(args, "limit", 8), 1, 15);
                var (status, raw) = await _hmb.SearchRawAsync(query, ct);
                if (status < 200 || status >= 300)
                    return ($"64-bit HMB search failed (HTTP {status}): {Truncate(raw, 400)}", true);
                try
                {
                    using var doc = JsonDocument.Parse(raw);
                    if (!doc.RootElement.TryGetProperty("matches", out var matches) ||
                        matches.ValueKind != JsonValueKind.Array ||
                        matches.GetArrayLength() == 0)
                        return ($"No memories found in the 64-bit HMB vault matching \"{query}\".", false);

                    var sb = new StringBuilder();
                    sb.AppendLine($"64-bit HMB Recall for \"{query}\":");
                    int n = 0;
                    foreach (var m in matches.EnumerateArray())
                    {
                        if (++n > limit) break;
                        var cat = m.TryGetProperty("category", out var c) ? c.GetString() : "MEMORY";
                        var concept = m.TryGetProperty("concept", out var cn) ? cn.GetString() : "Anchor";
                        var content = m.TryGetProperty("content", out var ctEl) ? ctEl.GetString() : "";
                        sb.AppendLine($"- [{cat}] {concept}: {content}");
                    }
                    return (sb.ToString().TrimEnd(), false);
                }
                catch
                {
                    return (Truncate(raw, 4000), false);
                }
            }

            case "haven_hmb_remember":
            {
                if (!ctx.IsAdmin) return ("Administrator privileges are required to write to the shared 64-bit HMB vault.", true);
                if (_hmb == null) return ("64-bit HMB service is not configured on this server.", true);
                var concept = StrArg(args, "concept");
                var content = StrArg(args, "content");
                var category = StrArg(args, "category") ?? "EPISODIC";
                if (string.IsNullOrWhiteSpace(concept) || string.IsNullOrWhiteSpace(content))
                    return ("Both 'concept' and 'content' are required.", true);
                var text = await _hmb.SaveForAgentAsync(concept, content, category, ct);
                var err = text.StartsWith("Failed", StringComparison.OrdinalIgnoreCase) ||
                          text.Contains("unreachable", StringComparison.OrdinalIgnoreCase);
                return (text, err);
            }

            case "haven_hmb_stats":
            {
                if (_hmb == null) return ("64-bit HMB service is not configured on this server.", true);
                var stats = await _hmb.GetStatsAsync(ct);
                if (stats == null) return ("64-bit HMB vault is currently offline or unreachable.", true);
                return (JsonSerializer.Serialize(new
                {
                    online = true,
                    vault_path = ctx.IsAdmin ? (_profiler?.SharedHmbVaultPath ?? "") : "",
                    stats
                }, PrettyJson), false);
            }

            case "haven_generate_image":
            {
                if (_diffusion == null) return ("Haven Diffusion service is not configured on this server.", true);
                var prompt = StrArg(args, "prompt");
                if (string.IsNullOrWhiteSpace(prompt)) return ("'prompt' is required.", true);
                var neg = StrArg(args, "negative_prompt");
                var width = IntArg(args, "width", 512);
                var height = IntArg(args, "height", 512);
                var hasCuda = (_profiler?.LastProfile ?? _profiler?.ProfileSystem())?.HasCuda ?? false;
                var steps = IntArg(args, "steps", hasCuda ? 8 : 4);
                var model = StrArg(args, "model");
                var lora = StrArg(args, "lora");
                var res = await _diffusion.GenerateForAgentAsync(prompt, neg, width, height, steps, model, lora, useAutoCap: false, ct);
                var isErr = res.StartsWith("Haven Diffusion error", StringComparison.OrdinalIgnoreCase) ||
                            res.StartsWith("Haven Diffusion unreachable", StringComparison.OrdinalIgnoreCase) ||
                            res.StartsWith("Image generation failed", StringComparison.OrdinalIgnoreCase);
                return (res, isErr);
            }

            case "haven_list_gallery":
            {
                if (_diffusion == null) return ("Haven Diffusion service is not configured on this server.", true);
                var limit = Math.Clamp(IntArg(args, "limit", 20), 1, 100);
                var items = await _diffusion.ListGalleryAsync(ct);
                var payload = new
                {
                    total = items.Count,
                    images = items.Take(limit).Select(f => new
                    {
                        filename = f,
                        url = $"/api/diffusion/gallery/{Uri.EscapeDataString(f)}"
                    }).ToList()
                };
                return (JsonSerializer.Serialize(payload, PrettyJson), false);
            }

            case "haven_rag_list_documents":
            {
                if (_rag == null) return ("RAG service is not configured on this server.", true);
                var docs = await _rag.ListDocumentsAsync(ctx.UserId > 0 ? ctx.UserId : null, ctx.IsAdmin);
                return (JsonSerializer.Serialize(new
                {
                    count = docs.Count,
                    documents = docs.Select(d => new
                    {
                        document_id = d.DocumentId,
                        filename = d.Filename,
                        chunk_count = d.ChunkCount,
                        embedded_chunk_count = d.EmbeddedChunkCount,
                        total_chars = d.TotalChars
                    }).ToList()
                }, PrettyJson), false);
            }

            case "haven_rag_search":
            {
                if (_rag == null) return ("RAG service is not configured on this server.", true);
                var query = StrArg(args, "query");
                if (string.IsNullOrWhiteSpace(query)) return ("'query' is required.", true);
                var filename = StrArg(args, "filename");
                var limit = Math.Clamp(IntArg(args, "limit", 5), 1, 20);
                var hits = await _rag.SearchAsync(query, filename, limit, ct, ctx.UserId > 0 ? ctx.UserId : null, ctx.IsAdmin);
                if (hits.Count == 0)
                    return ($"No RAG document chunks matched \"{query}\".", false);
                return (JsonSerializer.Serialize(new
                {
                    query,
                    count = hits.Count,
                    matches = hits.Select(h => new
                    {
                        document_id = h.DocumentId,
                        filename = h.Filename,
                        similarity = Math.Round(h.Similarity, 4),
                        content = h.Content
                    }).ToList()
                }, PrettyJson), false);
            }

            case "haven_grid_status":
            {
                if (!ctx.IsAdmin) return ("Administrator privileges are required to inspect Compute Grid workers.", true);
                var workers = _grid?.ActiveWorkers ?? [];
                return (JsonSerializer.Serialize(new
                {
                    worker_count = workers.Count,
                    workers = workers.Select(w => new
                    {
                        id = w.Id,
                        name = w.Name,
                        llm_engine = w.LlmEngine,
                        version = w.Version,
                        diffusion_online = w.DiffusionOnline,
                        latency_ms = w.LatencyMs.HasValue ? Math.Round(w.LatencyMs.Value, 1) : (double?)null,
                        active_connections = w.ActiveConnections,
                        total_requests_served = w.TotalRequestsServed,
                        models = w.Models,
                        hardware = new
                        {
                            cpu_cores = w.Hardware.CpuCores,
                            total_ram_gb = w.Hardware.TotalRamGb,
                            has_cuda = w.Hardware.HasCuda,
                            gpu_name = w.Hardware.GpuName,
                            gpu_vram_gb = w.Hardware.GpuVramGb
                        }
                    }).ToList()
                }, PrettyJson), false);
            }

            case "haven_mesh_status":
            {
                if (!ctx.IsAdmin) return ("Administrator privileges are required to inspect Mesh VPN topology.", true);
                if (_mesh == null) return ("Mesh VPN service is not configured on this server.", true);
                var snap = await _mesh.GetStatusAsync(ct);
                return (JsonSerializer.Serialize(new
                {
                    active = snap.Active,
                    provider = snap.Provider,
                    display_name = snap.DisplayName,
                    ip = snap.Ip,
                    fqdn = snap.Fqdn,
                    device_name = snap.DeviceName,
                    port = snap.Port,
                    access_url = snap.AccessUrl,
                    mesh_only = snap.MeshOnly,
                    providers = snap.Providers.Select(p => new
                    {
                        provider = p.Provider,
                        display_name = p.DisplayName,
                        installed = p.Installed,
                        active = p.Active,
                        status = p.Status,
                        ip = p.Ip,
                        fqdn = p.Fqdn,
                        peers_connected = p.PeersConnected,
                        peers_total = p.PeersTotal
                    }).ToList(),
                    peers = snap.Peers.Take(25).Select(p => new
                    {
                        name = p.Name,
                        fqdn = p.Fqdn,
                        ip = p.Ip,
                        provider = p.Provider,
                        status = p.Status,
                        connection_type = p.ConnectionType,
                        latency_ms = p.LatencyMs
                    }).ToList()
                }, PrettyJson), false);
            }

            case "haven_channels_status":
                if (!ctx.IsAdmin) return ("Administrator privileges are required to inspect messaging channels and MCP inventory.", true);
                return (JsonSerializer.Serialize(await BuildCapabilitiesObjectAsync(ctx), PrettyJson), false);

            case "haven_reminders_list":
            {
                if (!ctx.IsAdmin && ctx.UserId <= 0)
                    return ("An authenticated Haven user account is required to list reminders.", true);
                int? filterUid = ctx.IsAdmin ? null : ctx.UserId;
                var pending = await _db.GetPendingReminders(filterUid);
                return (JsonSerializer.Serialize(new
                {
                    count = pending.Count,
                    reminders = pending.Select(r => new
                    {
                        id = r.Id,
                        user_id = r.UserId,
                        message = r.Message,
                        due_at_utc = r.DueAtUtc.ToString("o"),
                        due_local = r.DueAtUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm"),
                        interval_seconds = r.IntervalSeconds,
                        channel_provider = r.ChannelProvider
                    }).ToList()
                }, PrettyJson), false);
            }

            case "haven_reminders_create":
            {
                if (ctx.UserId <= 0)
                    return ("An authenticated Haven user account is required to create reminders.", true);
                var message = StrArg(args, "message")?.Trim();
                var when = StrArg(args, "when")?.Trim();
                var dueRaw = StrArg(args, "due_at_utc")?.Trim();
                if (string.IsNullOrWhiteSpace(message)) return ("'message' is required.", true);

                DateTimeOffset dueAtUtc;
                int intervalSeconds = 0;
                string summary;

                if (!string.IsNullOrWhiteSpace(when))
                {
                    var spec = ReminderSchedulerService.ParseReminderCommand($"{when} {message}");
                    if (spec == null)
                        return ($"Could not parse schedule '{when}'. Try e.g. 'in 30m', 'at 08:30', or 'every 6h'.", true);
                    dueAtUtc = spec.DueAtUtc;
                    intervalSeconds = spec.IntervalSeconds;
                    summary = spec.HumanSummary;
                }
                else if (!string.IsNullOrWhiteSpace(dueRaw) && DateTimeOffset.TryParse(dueRaw, out var parsedDue))
                {
                    dueAtUtc = parsedDue.ToUniversalTime();
                    summary = $"at {dueAtUtc.ToLocalTime():MMM d, h:mm tt}";
                }
                else
                {
                    return ("Provide either 'when' (e.g. 'in 30m', 'at 14:30') or ISO-8601 'due_at_utc'.", true);
                }

                var linkedWa = await _db.GetExternalIdForUser(ctx.UserId, "whatsapp");
                var created = await _db.CreateReminder(ctx.UserId, "all", linkedWa ?? "", message, dueAtUtc, intervalSeconds);
                return (JsonSerializer.Serialize(new
                {
                    ok = true,
                    id = created.Id,
                    message = created.Message,
                    due_at_utc = created.DueAtUtc.ToString("o"),
                    interval_seconds = created.IntervalSeconds,
                    summary
                }, PrettyJson), false);
            }

            case "haven_reminders_cancel":
            {
                if (!ctx.IsAdmin && ctx.UserId <= 0)
                    return ("An authenticated Haven user account is required to cancel reminders.", true);
                var id = IntArg(args, "id", 0);
                if (id <= 0) return ("Valid positive 'id' is required.", true);
                int? scopeUid = ctx.IsAdmin ? null : ctx.UserId;
                var ok = await _db.CancelReminder(id, scopeUid);
                return (ok ? $"Cancelled reminder #{id}." : $"Reminder #{id} not found or not pending.", !ok);
            }

            case "haven_search_conversations":
            {
                if (ctx.UserId <= 0)
                    return ("An authenticated Haven user account is required to search conversation history.", true);
                var query = StrArg(args, "query")?.Trim();
                if (string.IsNullOrWhiteSpace(query)) return ("'query' is required.", true);
                var limit = Math.Clamp(IntArg(args, "limit", 10), 1, 20);
                var hits = await _db.SearchConversations(ctx.UserId, query, limit);
                return (JsonSerializer.Serialize(new
                {
                    query,
                    count = hits.Count,
                    matches = hits.Select(h => new
                    {
                        conversation_id = h.Conv.Id,
                        conversation_title = h.Conv.Title,
                        role = h.Msg.Role,
                        timestamp = h.Msg.CreatedAt,
                        snippet = Truncate(h.Msg.Content, 320)
                    }).ToList()
                }, PrettyJson), false);
            }

            case "haven_get_companion_profile":
            {
                var p = _personality?.GetProfile();
                return (JsonSerializer.Serialize(new
                {
                    name = p?.Name ?? PersonalityLoader.DefaultName,
                    avatar = p?.Avatar ?? PersonalityLoader.DefaultAvatar,
                    tagline = p?.Tagline ?? PersonalityLoader.DefaultTagline,
                    personality = p?.Personality ?? "",
                    traits = p?.Traits ?? []
                }, PrettyJson), false);
            }
        }

        // Dynamic Haven Plugin bridge (including built-in core-tools plugin handlers)
        if (toolName.StartsWith("haven_plugin_", StringComparison.OrdinalIgnoreCase) && _plugins != null)
        {
            var canRunTools = ctx.IsAdmin ||
                (ctx.UserId > 0 && await _db.UserHasPermission(ctx.UserId, AshServer.Auth.Permissions.AgentMode));
            if (!canRunTools)
                return ("Agent mode permission is required to execute Haven plugin tools.", true);

            var mapping = BuildPluginToolMappings().FirstOrDefault(m => m.McpName.Equals(toolName, StringComparison.OrdinalIgnoreCase));
            if (mapping != null)
            {
                var output = AshServer.Agent.AgentTools.IsBuiltinTool(mapping.OriginalName)
                    ? await AshServer.Agent.AgentTools.Execute(mapping.OriginalName, args, ct)
                    : await _plugins.ExecuteTool(mapping.OriginalName, args);
                return (output, false);
            }
        }

        // Dynamic External MCP Server bridge
        if (toolName.StartsWith("haven_mcp_", StringComparison.OrdinalIgnoreCase) && _externalMcp != null)
        {
            var canRunTools = ctx.IsAdmin ||
                (ctx.UserId > 0 && await _db.UserHasPermission(ctx.UserId, AshServer.Auth.Permissions.AgentMode));
            if (!canRunTools)
                return ("Agent mode permission is required to execute external MCP server tools.", true);

            var mapping = BuildExternalMcpToolMappings().FirstOrDefault(m => m.McpName.Equals(toolName, StringComparison.OrdinalIgnoreCase));
            if (mapping != null)
            {
                var output = await _externalMcp.ExecuteToolAsync(mapping.OriginalName, args, ct);
                return (output, false);
            }
        }

        return ($"Unknown Haven MCP tool: '{toolName}'.", true);
    }

    // ── Shared Data Builders (Tools + Resources) ──────────────────────────────

    private async Task<object> BuildStackStatusObjectAsync(HavenMcpCallContext ctx, CancellationToken ct)
    {
        var llmProbe = _profiler != null
            ? SafeAsync(() => _profiler.ProbeHealthEngineAsync(_profiler.ActiveLlmUrl, ct), null)
            : Task.FromResult<string?>(null);
        var diffHealth = _diffusion != null
            ? SafeAsync(() => _diffusion.GetHealthAsync(ct), null)
            : Task.FromResult<JsonElement?>(null);
        var hmbStats = _hmb != null
            ? SafeAsync(() => _hmb.GetStatsAsync(ct), null)
            : Task.FromResult<JsonElement?>(null);
        var allModels = _backends != null
            ? SafeAsync(() => _backends.ListAllModels(perBackendTimeoutMs: 1200, wakeAgy: false), new List<ModelDescriptor>())
            : Task.FromResult(new List<ModelDescriptor>());
        var diffModels = _diffusion != null
            ? SafeAsync(() => _diffusion.ListModelsAsync(ct), new List<string>())
            : Task.FromResult(new List<string>());
        var diffLoras = _diffusion != null
            ? SafeAsync(() => _diffusion.ListLorasAsync(ct), new List<string>())
            : Task.FromResult(new List<string>());
        var backendsDb = SafeAsync(() => _db.GetAllBackends(), new List<AshServer.Models.AiBackend>());
        var ragDocs = _rag != null
            ? SafeAsync(() => _rag.ListDocumentsAsync(ctx.UserId > 0 ? ctx.UserId : null, ctx.IsAdmin), new List<IndexedDocumentSummary>())
            : Task.FromResult(new List<IndexedDocumentSummary>());

        await Task.WhenAll(llmProbe, diffHealth, hmbStats, allModels, diffModels, diffLoras, backendsDb, ragDocs);

        var hw = _profiler?.ProfileSystem();
        var comp = _personality?.GetProfile();
        var uptimeSeconds = Math.Max(0, Math.Round((DateTimeOffset.UtcNow - Program.StartedAtUtc).TotalSeconds, 1));

        return new
        {
            control_plane = new
            {
                name = "haven-server-cs",
                version = UpdateManager.CurrentVersion,
                runtime = ".NET 10",
                bound = ctx.IsAdmin ? Program.StartupBoundSummary : "configured",
                local_url = ctx.IsAdmin ? Program.StartupLocalBaseUrl : "",
                uptime_seconds = uptimeSeconds,
                mcp_endpoint = "/mcp"
            },
            companion = new
            {
                name = comp?.Name ?? PersonalityLoader.DefaultName,
                avatar = comp?.Avatar ?? PersonalityLoader.DefaultAvatar,
                tagline = comp?.Tagline ?? PersonalityLoader.DefaultTagline
            },
            hardware = hw == null ? null : new
            {
                cpu_cores = hw.CpuCores,
                total_ram_gb = hw.TotalRamGb,
                has_cuda = hw.HasCuda,
                gpu_name = hw.GpuName,
                gpu_vram_gb = hw.GpuVramGb,
                recommended_model_size = hw.RecommendedModelSize
            },
            llm = new
            {
                online = llmProbe.Result != null,
                engine = llmProbe.Result ?? _profiler?.ActiveLlmEngine ?? "offline",
                url = ctx.IsAdmin ? (_profiler?.ActiveLlmUrl ?? "") : "",
                configured_backends = ctx.IsAdmin
                    ? backendsDb.Result.Select(b => new
                    {
                        id = b.Id,
                        name = b.Name,
                        type = b.Type,
                        enabled = b.Enabled
                    }).ToList()
                    : [],
                discovered_model_count = allModels.Result.Count
            },
            diffusion = new
            {
                online = diffHealth.Result != null,
                engine = diffHealth.Result != null ? "haven-diffusion" : (_profiler?.ActiveDiffusionEngine ?? "offline"),
                url = ctx.IsAdmin ? (_profiler?.ActiveDiffusionUrl ?? "") : "",
                model_count = diffModels.Result.Count,
                lora_count = diffLoras.Result.Count
            },
            hmb = new
            {
                online = hmbStats.Result != null,
                vault_path = ctx.IsAdmin ? (_profiler?.SharedHmbVaultPath ?? "") : "",
                stats = hmbStats.Result
            },
            rag = new
            {
                indexed_documents = ragDocs.Result.Count,
                total_chunks = ragDocs.Result.Sum(d => d.ChunkCount)
            },
            compute_grid = new
            {
                active_workers = _grid?.ActiveWorkers.Count ?? 0
            },
            agy_subsystem = ctx.IsAdmin ? _agy?.GetStatusSnapshot() : _agy?.GetPublicStatusSnapshot(),
            plugins_enabled = _plugins?.EnabledCount ?? 0,
            external_mcp_connected = _externalMcp?.GetServerInfos().Count(s => s.Connected) ?? 0
        };
    }

    private async Task<object> BuildModelsObjectAsync(CancellationToken ct)
    {
        var allModels = _backends != null
            ? await SafeAsync(() => _backends.ListAllModels(perBackendTimeoutMs: 1500, wakeAgy: false), new List<ModelDescriptor>())
            : new List<ModelDescriptor>();
        var diffModels = _diffusion != null
            ? await SafeAsync(() => _diffusion.ListModelsAsync(ct), new List<string>())
            : new List<string>();
        var diffLoras = _diffusion != null
            ? await SafeAsync(() => _diffusion.ListLorasAsync(ct), new List<string>())
            : new List<string>();

        var auto = allModels.FirstOrDefault(m => SmartAutoRouter.IsAutoModel(m.Id));
        var local = allModels.Where(m =>
            !SmartAutoRouter.IsAutoModel(m.Id) &&
            !BackendManager.IsAgyModel(m.Id) &&
            !m.Id.StartsWith(BackendManager.GridModelPrefix, StringComparison.OrdinalIgnoreCase)).ToList();
        var grid = allModels.Where(m => m.Id.StartsWith(BackendManager.GridModelPrefix, StringComparison.OrdinalIgnoreCase)).ToList();
        var agy = allModels.Where(m => BackendManager.IsAgyModel(m.Id)).ToList();

        return new
        {
            auto_router = auto == null ? null : new { id = auto.Id, name = auto.Name },
            local_models = local.Select(m => new { id = m.Id, name = m.Name, backend = m.BackendName, type = m.BackendType }).ToList(),
            compute_grid_models = grid.Select(m => new { id = m.Id, name = m.Name, backend = m.BackendName }).ToList(),
            agy_models = agy.Select(m => new { id = m.Id, name = m.Name, efforts = m.Efforts }).ToList(),
            diffusion_checkpoints = diffModels,
            diffusion_loras = diffLoras
        };
    }

    private async Task<object> BuildCapabilitiesObjectAsync(HavenMcpCallContext ctx)
    {
        var ragDocs = _rag != null
            ? await SafeAsync(() => _rag.ListDocumentsAsync(ctx.UserId > 0 ? ctx.UserId : null, ctx.IsAdmin), new List<IndexedDocumentSummary>())
            : new List<IndexedDocumentSummary>();
        var plugins = _plugins?.Plugins ?? [];
        var extMcp = _externalMcp?.GetServerInfos() ?? [];

        return new
        {
            channels = ctx.IsAdmin ? new
            {
                whatsapp = new
                {
                    enabled = _whatsapp?.Enabled ?? false,
                    mode = _whatsapp?.Mode ?? "disabled",
                    cloud_api_configured = _whatsapp?.IsCloudApiConfigured ?? false,
                    bridge_configured = _whatsapp?.IsBridgeConfigured ?? false
                },
                discord = new
                {
                    enabled = _config.GetValue("ThirdPartyChat:Discord:Enabled", false)
                },
                telegram = new
                {
                    enabled = _config.GetValue("ThirdPartyChat:Telegram:Enabled", false)
                },
                slack = new
                {
                    enabled = _slack?.Enabled ?? false
                }
            } : null,
            plugins = plugins.Where(p => ctx.IsAdmin || p.Enabled).Select(p => new
            {
                id = p.Id,
                name = p.Name,
                version = p.Version,
                enabled = p.Enabled,
                tools = p.Tools.Select(t => t.Name).ToList()
            }).ToList(),
            external_mcp_servers = ctx.IsAdmin
                ? extMcp.Select(s => new
                {
                    id = s.Id,
                    name = s.Name,
                    type = s.Type,
                    connected = s.Connected,
                    tool_count = s.ToolCount,
                    tools = s.Tools
                }).ToList()
                : [],
            rag_documents = ragDocs.Select(d => new
            {
                document_id = d.DocumentId,
                filename = d.Filename,
                chunks = d.ChunkCount
            }).ToList()
        };
    }

    private async Task<(string Json, bool Found)> ReadResourceAsync(string uri, HavenMcpCallContext ctx, CancellationToken ct)
    {
        return uri switch
        {
            "haven://status" => (JsonSerializer.Serialize(await BuildStackStatusObjectAsync(ctx, ct), PrettyJson), true),
            "haven://companion" => (JsonSerializer.Serialize(_personality?.GetProfile() ?? new SoulConfig(), PrettyJson), true),
            "haven://models" => (JsonSerializer.Serialize(await BuildModelsObjectAsync(ct), PrettyJson), true),
            "haven://capabilities" => (JsonSerializer.Serialize(await BuildCapabilitiesObjectAsync(ctx), PrettyJson), true),
            _ => ("", false)
        };
    }

    // ── JSON-RPC Helpers ──────────────────────────────────────────────────────

    private static HavenMcpHttpResult JsonRpcOk(string idRaw, object result, string? sessionId)
    {
        var resultJson = JsonSerializer.Serialize(result, CompactJson);
        return new HavenMcpHttpResult(200, $"{{\"jsonrpc\":\"2.0\",\"id\":{idRaw},\"result\":{resultJson}}}", sessionId);
    }

    private static HavenMcpHttpResult JsonRpcError(string? idRaw, int code, string message, int statusCode = 200)
    {
        var idToken = string.IsNullOrWhiteSpace(idRaw) ? "null" : idRaw;
        var errJson = JsonSerializer.Serialize(new { code, message }, CompactJson);
        return new HavenMcpHttpResult(statusCode, $"{{\"jsonrpc\":\"2.0\",\"id\":{idToken},\"error\":{errJson}}}");
    }

    private static object ToolDef(string name, string description, object inputSchema) => new
    {
        name,
        description,
        inputSchema
    };

    private static object EmptySchema() => new
    {
        type = "object",
        properties = new Dictionary<string, object>()
    };

    private static JsonElement EmptySchemaElement() =>
        JsonDocument.Parse("""{"type":"object","properties":{}}""").RootElement.Clone();

    private static JsonElement EmptyObject() =>
        JsonDocument.Parse("{}").RootElement.Clone();

    private static object ObjSchema(Dictionary<string, object> properties, string[]? required = null)
    {
        if (required is { Length: > 0 })
            return new { type = "object", properties, required };
        return new { type = "object", properties };
    }

    private static object Prop(string type, string description) => new { type, description };

    private static string? StrArg(JsonElement args, string key) =>
        args.ValueKind == JsonValueKind.Object &&
        args.TryGetProperty(key, out var el) &&
        el.ValueKind == JsonValueKind.String
            ? el.GetString()
            : null;

    private static int IntArg(JsonElement args, string key, int fallback)
    {
        if (args.ValueKind != JsonValueKind.Object || !args.TryGetProperty(key, out var el))
            return fallback;
        if (el.ValueKind == JsonValueKind.Number && el.TryGetInt32(out var n))
            return n;
        if (el.ValueKind == JsonValueKind.String && int.TryParse(el.GetString(), out var parsed))
            return parsed;
        return fallback;
    }

    private static string Truncate(string? s, int max)
    {
        if (string.IsNullOrEmpty(s)) return "";
        return s.Length <= max ? s : s[..max] + "…";
    }

    private static async Task<T> SafeAsync<T>(Func<Task<T>> op, T fallback)
    {
        try { return await op(); }
        catch { return fallback; }
    }
}
