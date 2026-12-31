using System.Runtime.CompilerServices;
using System.Text.Json;
using AshServer.AI;
using AshServer.Mcp;
using AshServer.Models;
using AshServer.Plugins;

namespace AshServer.Agent;

public record AgentEvent(
    string Type,            // tool_call | tool_result | stream_token | final | error
    string? ToolName = null,
    JsonElement? ToolArgs = null,
    string? ToolResult = null,
    string? Content = null,
    int Iteration = 0
);

public class AgentRunner
{
    private const int MaxIterations = 8;

    private readonly IAiBackend _backend;
    private readonly string _model;
    private readonly PluginManager? _plugins;
    private readonly McpManager?    _mcp;
    private readonly RagService?    _rag;
    private readonly HavenDiffusionService? _diffusion;
    private readonly HavenHmbService?       _hmb;
    private readonly int _maxIterations;
    private readonly HashSet<string>? _toolAllowlist;
    private readonly int? _ownerUserId;
    private readonly bool _isAdmin;

    public AgentRunner(
        IAiBackend backend,
        string model,
        PluginManager? plugins = null,
        McpManager? mcp = null,
        RagService? rag = null,
        int maxIterations = MaxIterations,
        HavenDiffusionService? diffusion = null,
        HavenHmbService? hmb = null,
        IEnumerable<string>? toolAllowlist = null,
        int? ownerUserId = null,
        bool isAdmin = true)
    {
        _backend = backend;
        _model   = model;
        _plugins = plugins;
        _mcp     = mcp;
        _rag     = rag;
        _diffusion = diffusion;
        _hmb     = hmb;
        _maxIterations = Math.Max(1, maxIterations);
        var cleanAllow = toolAllowlist?
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .Select(s => s.Trim())
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        _toolAllowlist = cleanAllow is { Count: > 0 } ? cleanAllow : null;
        _ownerUserId = ownerUserId;
        _isAdmin = isAdmin;
    }

    private bool IsToolPermitted(string toolName) =>
        _toolAllowlist == null || _toolAllowlist.Contains(toolName);

    /// Merge built-in tool definitions with enabled plugin tools and MCP tools.
    private JsonElement BuildToolDefinitions()
    {
        var builtins = JsonSerializer.Deserialize<List<JsonElement>>(
            AgentTools.ToolDefinitions.GetRawText())!;

        if (_isAdmin)
        {
            var adminLocalTools = JsonSerializer.Deserialize<List<JsonElement>>(
                AgentTools.AdminLocalToolDefinitions.GetRawText())!;
            builtins.AddRange(adminLocalTools);
        }

        if (_rag != null)
        {
            var searchDocTool = JsonSerializer.Deserialize<JsonElement>("""
                {
                  "type": "function",
                  "function": {
                    "name": "search_documents",
                    "description": "Search through your uploaded documents and files for relevant information using semantic search.",
                    "parameters": {
                      "type": "object",
                      "properties": {
                        "query": { "type": "string", "description": "The search query" },
                        "filename": { "type": "string", "description": "Optional filename to restrict search to" }
                      },
                      "required": ["query"]
                    }
                  }
                }
                """);
            builtins.Add(searchDocTool);
        }

        if (_diffusion != null)
        {
            builtins.Add(JsonSerializer.Deserialize<JsonElement>("""
                {
                  "type": "function",
                  "function": {
                    "name": "generate_image",
                    "description": "Generate a local image using Haven Diffusion (clean-room ISO C++20 engine supporting SD1.5, SDXL, FLUX, Diffusion Forge HavenBundle checkpoints, and live Multi-LoRA).",
                    "parameters": {
                      "type": "object",
                      "properties": {
                        "prompt": { "type": "string", "description": "Detailed visual prompt describing the image to generate" },
                        "negative_prompt": { "type": "string", "description": "Optional negative prompt of elements to avoid" },
                        "width": { "type": "integer", "description": "Image width in pixels (default 512)" },
                        "height": { "type": "integer", "description": "Image height in pixels (default 512)" },
                        "steps": { "type": "integer", "description": "Denoising steps (default 8 for LCM/Turbo, 20 for standard)" },
                        "model": { "type": "string", "description": "Optional checkpoint filename from /api/diffusion/models" },
                        "lora": { "type": "string", "description": "Optional LoRA filename from /api/diffusion/loras" }
                      },
                      "required": ["prompt"]
                    }
                  }
                }
                """));
        }

        if (_hmb != null)
        {
            builtins.Add(JsonSerializer.Deserialize<JsonElement>("""
                {
                  "type": "function",
                  "function": {
                    "name": "recall_memory",
                    "description": "Search the shared 64-bit Hierarchical Memory Buffer (HMB) vault for persistent facts, user preferences, and past project milestones.",
                    "parameters": {
                      "type": "object",
                      "properties": {
                        "query": { "type": "string", "description": "Search keywords or topic to recall from HMB" }
                      },
                      "required": ["query"]
                    }
                  }
                }
                """));
            if (_isAdmin)
            {
                builtins.Add(JsonSerializer.Deserialize<JsonElement>("""
                    {
                      "type": "function",
                      "function": {
                        "name": "save_memory",
                        "description": "Commit a permanent memory anchor into the shared 64-bit Hierarchical Memory Buffer (HMB) vault.",
                        "parameters": {
                          "type": "object",
                          "properties": {
                            "concept": { "type": "string", "description": "Short concept title for the memory anchor" },
                            "content": { "type": "string", "description": "Content to preserve permanently in the vault" },
                            "category": { "type": "string", "description": "Partition: CORE_IDENTITY, EPISODIC, SEMANTIC, or EMOTIONAL" }
                          },
                          "required": ["concept", "content"]
                        }
                      }
                    }
                    """));
            }
        }

        if (_plugins != null)
        {
            var pluginTools = _plugins.GetToolDefinitions();
            if (pluginTools.ValueKind == JsonValueKind.Array)
            {
                // Skip builtin-type tools from plugin manifests (already in AgentTools)
                var external = pluginTools.EnumerateArray()
                    .Where(t =>
                    {
                        var name = t.TryGetProperty("function", out var f) &&
                                   f.TryGetProperty("name", out var n) ? n.GetString() : null;
                        return name != null && !AgentTools.IsBuiltinTool(name);
                    });
                builtins.AddRange(external);
            }
        }

        if (_mcp != null)
        {
            var mcpTools = _mcp.GetToolDefinitions();
            if (mcpTools.ValueKind == JsonValueKind.Array)
            {
                foreach (var t in mcpTools.EnumerateArray())
                {
                    var name = t.TryGetProperty("function", out var f) &&
                               f.TryGetProperty("name", out var n) ? n.GetString() : null;
                    if (name != null && !builtins.Any(b =>
                        b.TryGetProperty("function", out var bf) &&
                        bf.TryGetProperty("name", out var bn) &&
                        bn.GetString() == name))
                        builtins.Add(t);
                }
            }
        }

        if (_toolAllowlist != null)
        {
            builtins = builtins.Where(b =>
                b.TryGetProperty("function", out var bf) &&
                bf.TryGetProperty("name", out var bn) &&
                bn.GetString() is string toolName &&
                _toolAllowlist.Contains(toolName)).ToList();
        }

        return JsonSerializer.Deserialize<JsonElement>(JsonSerializer.Serialize(builtins));
    }

    private async Task<string> DispatchTool(string name, JsonElement args, CancellationToken ct)
    {
        if (!IsToolPermitted(name))
            return $"Tool '{name}' is not permitted in this channel.";

        if (name == "search_documents" && _rag != null)
        {
            var query = args.TryGetProperty("query", out var q) ? q.GetString() ?? "" : "";
            var filename = args.TryGetProperty("filename", out var f) ? f.GetString() : null;
            
            if (string.IsNullOrWhiteSpace(query)) return "No query provided.";
            
            var results = await _rag.SearchAsync(query, filename, limit: 4, ct: ct, ownerUserId: _ownerUserId, isAdmin: _isAdmin);
            if (results.Count == 0) return "No matching document snippets found.";
            
            var sb = new System.Text.StringBuilder();
            sb.AppendLine($"Semantic search results for \"{query}\":\n");
            foreach (var r in results)
            {
                sb.AppendLine($"--- Snippet from {r.Filename} (Similarity: {r.Similarity:F2}) ---");
                sb.AppendLine(r.Content);
                sb.AppendLine();
            }
            return sb.ToString();
        }

        if (name == "generate_image" && _diffusion != null)
        {
            var prompt = args.TryGetProperty("prompt", out var p) ? p.GetString() ?? "" : "";
            var neg = args.TryGetProperty("negative_prompt", out var np) ? np.GetString() : null;
            var w = args.TryGetProperty("width", out var we) && we.ValueKind == JsonValueKind.Number ? we.GetInt32() : 512;
            var h = args.TryGetProperty("height", out var he) && he.ValueKind == JsonValueKind.Number ? he.GetInt32() : 512;
            var steps = args.TryGetProperty("steps", out var se) && se.ValueKind == JsonValueKind.Number ? se.GetInt32() : 8;
            var model = args.TryGetProperty("model", out var me) ? me.GetString() : null;
            var lora = args.TryGetProperty("lora", out var le) ? le.GetString() : null;
            return await _diffusion.GenerateForAgentAsync(prompt, neg, w, h, steps, model, lora, useAutoCap: false, ct);
        }

        if (name == "recall_memory" && _hmb != null)
        {
            var query = args.TryGetProperty("query", out var q) ? q.GetString() ?? "" : "";
            return await _hmb.SearchForAgentAsync(query, ct);
        }

        if (name == "save_memory" && _hmb != null)
        {
            if (!_isAdmin) return "Administrator privileges are required to commit shared HMB memories.";
            var concept = args.TryGetProperty("concept", out var c) ? c.GetString() ?? "Memory Anchor" : "Memory Anchor";
            var content = args.TryGetProperty("content", out var ctEl) ? ctEl.GetString() ?? "" : "";
            var category = args.TryGetProperty("category", out var cat) ? cat.GetString() ?? "EPISODIC" : "EPISODIC";
            return await _hmb.SaveForAgentAsync(concept, content, category, ct);
        }

        // MCP tools first (external protocol servers)
        if (_mcp != null && _mcp.IsMcpTool(name))
            return await _mcp.ExecuteToolAsync(name, args, ct);

        // Plugin tools (non-builtin) take priority if PluginManager knows them
        if (_plugins != null && _plugins.IsPluginTool(name))
            return await _plugins.ExecuteTool(name, args);

        return await AgentTools.Execute(name, args, ct, isAdmin: _isAdmin);
    }

    public async IAsyncEnumerable<AgentEvent> Run(
        List<ChatMessage> messages,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        var working = new List<ChatMessage>(messages);

        for (int iteration = 1; iteration <= _maxIterations; iteration++)
        {
            // Separate the AI call so we can yield inside the error path
            JsonElement response = default;
            string? callError = null;
            try
            {
                response = await _backend.ChatWithTools(_model, working, BuildToolDefinitions(), ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                callError = ex.Message;
            }

            if (callError != null)
            {
                yield return new AgentEvent("error", Content: callError, Iteration: iteration);
                yield break;
            }

            var hasToolCalls = response.TryGetProperty("tool_calls", out var toolCallsEl) &&
                               toolCallsEl.ValueKind == JsonValueKind.Array &&
                               toolCallsEl.GetArrayLength() > 0;

            var content = response.TryGetProperty("content", out var contentEl)
                ? contentEl.GetString()?.Trim() ?? ""
                : "";

            if (!hasToolCalls)
            {
                if (!string.IsNullOrEmpty(content))
                {
                    // Reuse the model's already-generated final answer instead of issuing a redundant 2nd LLM call
                    yield return new AgentEvent("stream_token", Content: content, Iteration: iteration);
                }
                else
                {
                    await foreach (var token in _backend.StreamChat(_model, working, ct))
                        yield return new AgentEvent("stream_token", Content: token, Iteration: iteration);
                }
                yield return new AgentEvent("final", Iteration: iteration);
                yield break;
            }

            working.Add(new ChatMessage("assistant", content, ToolCalls: toolCallsEl.Clone()));

            foreach (var tc in toolCallsEl.EnumerateArray())
            {
                if (ct.IsCancellationRequested) yield break;

                var toolCallId = tc.TryGetProperty("id", out var idEl) && idEl.ValueKind == JsonValueKind.String
                    ? idEl.GetString()
                    : null;
                var func = tc.TryGetProperty("function", out var f) ? f : default;
                var name = func.TryGetProperty("name", out var n) ? n.GetString() ?? "unknown" : "unknown";

                JsonElement args = default;
                if (func.TryGetProperty("arguments", out var argsEl))
                {
                    if (argsEl.ValueKind == JsonValueKind.String)
                    {
                        try
                        {
                            using var parsedDoc = JsonDocument.Parse(argsEl.GetString()!);
                            args = parsedDoc.RootElement.Clone();
                        }
                        catch { args = argsEl; }
                    }
                    else { args = argsEl; }
                }

                yield return new AgentEvent("tool_call", ToolName: name, ToolArgs: args, Iteration: iteration);

                string result;
                string? toolError = null;
                try { result = await DispatchTool(name, args, ct); }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch (Exception ex) { result = ""; toolError = ex.Message; }

                if (toolError != null)
                {
                    yield return new AgentEvent("error", ToolName: name, Content: toolError, Iteration: iteration);
                    yield break;
                }

                yield return new AgentEvent("tool_result", ToolName: name, ToolResult: result, Iteration: iteration);
                working.Add(new ChatMessage("tool", result, ToolCallId: toolCallId));
            }
        }

        // Hit cap — collect tokens first (can't yield inside try/catch), then stream
        working.Add(new ChatMessage("user",
            "[System: You have reached the maximum tool calls. Please give your best answer now.]"));

        var capTokens = new List<string>();
        string? capError = null;
        try
        {
            await foreach (var token in _backend.StreamChat(_model, working, ct))
                capTokens.Add(token);
        }
        catch (Exception ex) { capError = ex.Message; }

        if (capError != null)
        {
            yield return new AgentEvent("error", Content: $"Agent hit iteration cap: {capError}", Iteration: MaxIterations);
            yield break;
        }

        foreach (var token in capTokens)
            yield return new AgentEvent("stream_token", Content: token, Iteration: MaxIterations);

        yield return new AgentEvent("final", Iteration: MaxIterations);
    }
}

