using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using AshServer.Data;
using AshServer.Models;

namespace AshServer.AI;

// ── Model descriptor ──────────────────────────────────────────────────────────

public record ModelDescriptor(
    string Id,          // "{backendId}:{modelName}" or "agy:{baseModel}"
    string Name,
    int BackendId,
    string BackendName,
    string BackendType,
    List<string>? Efforts = null,
    bool IsActive = false,
    bool IsCloud = false
);

// ── Backend interface ─────────────────────────────────────────────────────────

public interface IAiBackend
{
    Task<List<string>> ListModels(CancellationToken ct = default);
    IAsyncEnumerable<string> StreamChat(string model, List<ChatMessage> messages, CancellationToken ct = default);
    Task<JsonElement> ChatWithTools(string model, List<ChatMessage> messages, JsonElement tools, CancellationToken ct = default);
}

// ── Ollama backend ────────────────────────────────────────────────────────────

public class OllamaBackend : IAiBackend
{
    private readonly string _baseUrl;
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromMinutes(5) };

    public OllamaBackend(string baseUrl)
    {
        _baseUrl = baseUrl.TrimEnd('/');
    }

    public string BaseUrl => _baseUrl;

    public async Task<List<string>> ListModels(CancellationToken ct = default)
    {
        using var resp = await Http.GetAsync($"{_baseUrl}/api/tags", ct);
        resp.EnsureSuccessStatusCode();
        await using var stream = await resp.Content.ReadAsStreamAsync(ct);
        using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
        return doc.RootElement.GetProperty("models")
            .EnumerateArray()
            .Select(m => m.GetProperty("name").GetString()!)
            .ToList();
    }

    public virtual async IAsyncEnumerable<string> StreamChat(
        string model, List<ChatMessage> messages,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        var payload = JsonSerializer.Serialize(new
        {
            model,
            messages = messages.Select(m => m.Images?.Count > 0
                ? (object)new { role = m.Role, content = m.Content, images = m.Images }
                : new { role = m.Role, content = m.Content }),
            stream = true
        });

        using var req = new HttpRequestMessage(HttpMethod.Post, $"{_baseUrl}/api/chat")
        {
            Content = new StringContent(payload, Encoding.UTF8, "application/json")
        };

        using var resp = await Http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
        resp.EnsureSuccessStatusCode();

        using var stream = await resp.Content.ReadAsStreamAsync(ct);
        using var reader = new StreamReader(stream);

        string? line;
        while ((line = await reader.ReadLineAsync(ct)) != null && !ct.IsCancellationRequested)
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            JsonDocument doc;
            try { doc = JsonDocument.Parse(line); }
            catch { continue; }
            using (doc)
            {
                if (doc.RootElement.TryGetProperty("message", out var msg) &&
                    msg.TryGetProperty("content", out var c))
                {
                    var text = c.GetString();
                    if (!string.IsNullOrEmpty(text)) yield return text;
                }
                if (doc.RootElement.TryGetProperty("done", out var done) && done.GetBoolean())
                    yield break;
            }
        }
    }

    public virtual async Task<JsonElement> ChatWithTools(string model, List<ChatMessage> messages, JsonElement tools, CancellationToken ct = default)
    {
        var payload = JsonSerializer.Serialize(new
        {
            model,
            messages = messages.Select(m => new { role = m.Role, content = m.Content }),
            tools,
            stream = false
        });

        using var content = new StringContent(payload, Encoding.UTF8, "application/json");
        using var resp = await Http.PostAsync($"{_baseUrl}/api/chat", content, ct);
        resp.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
        return doc.RootElement.GetProperty("message").Clone();
    }
}

// ── OpenAI-compatible backend ─────────────────────────────────────────────────

public class OpenAiCompatBackend : IAiBackend
{
    protected readonly string _baseUrl;
    protected readonly string _apiKey;
    protected volatile string? _activeModel;
    protected readonly HttpClient _http;
    protected static readonly HttpClient Http = new() { Timeout = TimeSpan.FromMinutes(5) };

    public OpenAiCompatBackend(string baseUrl, string? apiKey, HttpClient? httpClient = null)
    {
        _baseUrl = baseUrl.TrimEnd('/');
        _apiKey = apiKey ?? "none";
        _http = httpClient ?? Http;
    }

    public string? ActiveModel => _activeModel;
    public string BaseUrl => _baseUrl;

    protected virtual string BuildEndpointUrl(string v1RelativePath)
    {
        // Avoid doubling /v1/v1/... when users paste https://api.openai.com/v1 or https://openrouter.ai/api/v1
        if (_baseUrl.EndsWith("/v1", StringComparison.OrdinalIgnoreCase))
            return $"{_baseUrl}{v1RelativePath}";
        return $"{_baseUrl}/v1{v1RelativePath}";
    }

    protected virtual void ApplyAuthHeaders(HttpRequestMessage req)
    {
        if (_apiKey != "none" && !string.IsNullOrWhiteSpace(_apiKey))
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _apiKey);

        if (_baseUrl.Contains("openrouter.ai", StringComparison.OrdinalIgnoreCase))
        {
            req.Headers.TryAddWithoutValidation("HTTP-Referer", "https://haven.barrersoftware.com");
            req.Headers.TryAddWithoutValidation("X-Title", "Haven AI Suite");
        }
    }

    public virtual async Task<List<string>> ListModels(CancellationToken ct = default)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, BuildEndpointUrl("/models"));
        ApplyAuthHeaders(req);
        using var resp = await _http.SendAsync(req, ct);
        resp.EnsureSuccessStatusCode();
        await using var stream = await resp.Content.ReadAsStreamAsync(ct);
        using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
        if (!doc.RootElement.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array)
            return new List<string>();
        var list = new List<string>();
        foreach (var m in data.EnumerateArray())
        {
            if (!m.TryGetProperty("id", out var idEl)) continue;
            var id = idEl.GetString();
            if (string.IsNullOrWhiteSpace(id)) continue;
            list.Add(id);
            if (m.TryGetProperty("active", out var actEl) && actEl.ValueKind == JsonValueKind.True)
                _activeModel = id;
        }
        return list;
    }

    internal static (bool IsUrl, string MimeType, string DataOrUrl) ParseImageInput(string raw)
    {
        var trimmed = raw.Trim();
        if (trimmed.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
            trimmed.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            return (true, "", trimmed);

        if (trimmed.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
        {
            var comma = trimmed.IndexOf(',');
            if (comma > 5)
            {
                var header = trimmed[5..comma];
                var semi = header.IndexOf(';');
                var mime = (semi > 0 ? header[..semi] : header).Trim();
                if (string.IsNullOrEmpty(mime)) mime = "image/png";
                return (false, mime, trimmed[(comma + 1)..].Trim());
            }
        }

        var detectedMime = trimmed.StartsWith("/9j/") ? "image/jpeg"
            : trimmed.StartsWith("R0lGOD") ? "image/gif"
            : trimmed.StartsWith("UklGR") ? "image/webp"
            : "image/png";
        return (false, detectedMime, trimmed);
    }

    private static string NormalizeImageDataUrl(string raw)
    {
        var parsed = ParseImageInput(raw);
        return parsed.IsUrl ? parsed.DataOrUrl : $"data:{parsed.MimeType};base64,{parsed.DataOrUrl}";
    }

    private static List<object> BuildOpenAiMessages(List<ChatMessage> messages)
    {
        var result = new List<object>(messages.Count);
        foreach (var m in messages)
        {
            if (m.ToolCalls.HasValue && m.ToolCalls.Value.ValueKind == JsonValueKind.Array)
            {
                result.Add(new
                {
                    role = m.Role,
                    content = string.IsNullOrEmpty(m.Content) ? null : m.Content,
                    tool_calls = m.ToolCalls.Value
                });
            }
            else if (string.Equals(m.Role, "tool", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrEmpty(m.ToolCallId))
            {
                result.Add(new
                {
                    role = "tool",
                    tool_call_id = m.ToolCallId,
                    content = m.Content
                });
            }
            else if (m.Images is { Count: > 0 })
            {
                var parts = new List<object>();
                if (!string.IsNullOrEmpty(m.Content))
                    parts.Add(new { type = "text", text = m.Content });
                foreach (var img in m.Images)
                {
                    if (string.IsNullOrWhiteSpace(img)) continue;
                    parts.Add(new { type = "image_url", image_url = new { url = NormalizeImageDataUrl(img) } });
                }
                result.Add(new { role = m.Role, content = parts });
            }
            else
            {
                result.Add(new { role = m.Role, content = m.Content });
            }
        }
        return result;
    }

    public virtual async IAsyncEnumerable<string> StreamChat(
        string model, List<ChatMessage> messages,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        var payload = JsonSerializer.Serialize(new
        {
            model,
            messages = BuildOpenAiMessages(messages),
            stream = true
        });

        using var req = new HttpRequestMessage(HttpMethod.Post, BuildEndpointUrl("/chat/completions"))
        {
            Content = new StringContent(payload, Encoding.UTF8, "application/json")
        };
        ApplyAuthHeaders(req);

        var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
        if (resp.StatusCode == System.Net.HttpStatusCode.ServiceUnavailable &&
            !string.IsNullOrWhiteSpace(model) &&
            !model.Equals("default", StringComparison.OrdinalIgnoreCase))
        {
            // Auto-recover haven-cpp instances registered as openai_compat if no model is currently loaded
            resp.Dispose();
            try
            {
                var loadPayload = JsonSerializer.Serialize(new { model });
                using var loadReq = new HttpRequestMessage(HttpMethod.Post, BuildEndpointUrl("/models/load"))
                {
                    Content = new StringContent(loadPayload, Encoding.UTF8, "application/json")
                };
                ApplyAuthHeaders(loadReq);
                using var loadResp = await _http.SendAsync(loadReq, ct);
                if (loadResp.IsSuccessStatusCode)
                    _activeModel = model;
            }
            catch { }

            using var retryReq = new HttpRequestMessage(HttpMethod.Post, BuildEndpointUrl("/chat/completions"))
            {
                Content = new StringContent(payload, Encoding.UTF8, "application/json")
            };
            ApplyAuthHeaders(retryReq);
            resp = await _http.SendAsync(retryReq, HttpCompletionOption.ResponseHeadersRead, ct);
        }

        using (resp)
        {
            resp.EnsureSuccessStatusCode();

            using var stream = await resp.Content.ReadAsStreamAsync(ct);
            using var reader = new StreamReader(stream);

            string? line;
            while ((line = await reader.ReadLineAsync(ct)) != null && !ct.IsCancellationRequested)
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                if (line.StartsWith("data: "))
                {
                    var data = line[6..].Trim();
                    if (data == "[DONE]") yield break;
                    JsonDocument doc;
                    try { doc = JsonDocument.Parse(data); }
                    catch { continue; }
                    using (doc)
                    {
                        if (!doc.RootElement.TryGetProperty("choices", out var choices) ||
                            choices.ValueKind != JsonValueKind.Array ||
                            choices.GetArrayLength() == 0)
                            continue;

                        if (!choices[0].TryGetProperty("delta", out var delta) ||
                            delta.ValueKind != JsonValueKind.Object)
                            continue;

                        var text = delta.TryGetProperty("content", out var c) && c.ValueKind == JsonValueKind.String
                            ? c.GetString()
                            : null;
                        if (!string.IsNullOrEmpty(text)) yield return text;
                    }
                }
            }
        }
    }

    public virtual async Task<JsonElement> ChatWithTools(string model, List<ChatMessage> messages, JsonElement tools, CancellationToken ct = default)
    {
        var payload = JsonSerializer.Serialize(new
        {
            model,
            messages = BuildOpenAiMessages(messages),
            tools,
            stream = false
        });

        using var req = new HttpRequestMessage(HttpMethod.Post, BuildEndpointUrl("/chat/completions"))
        {
            Content = new StringContent(payload, Encoding.UTF8, "application/json")
        };
        ApplyAuthHeaders(req);

        using var resp = await _http.SendAsync(req, ct);
        resp.EnsureSuccessStatusCode();

        var jsonStr = await resp.Content.ReadAsStringAsync(ct);
        using var doc = JsonDocument.Parse(jsonStr);
        return doc.RootElement.GetProperty("choices")[0].GetProperty("message").Clone();
    }
}

// ── Azure OpenAI / Azure AI Foundry backend ───────────────────────────────────

public class AzureOpenAiBackend : OpenAiCompatBackend
{
    private const string DefaultApiVersion = "2024-10-21";

    public AzureOpenAiBackend(string baseUrl, string? apiKey, HttpClient? httpClient = null)
        : base(baseUrl, apiKey, httpClient) { }

    protected override void ApplyAuthHeaders(HttpRequestMessage req)
    {
        if (_apiKey != "none" && !string.IsNullOrWhiteSpace(_apiKey))
            req.Headers.TryAddWithoutValidation("api-key", _apiKey);
    }

    protected override string BuildEndpointUrl(string v1RelativePath)
    {
        // Classic Azure deployment URL: https://{resource}.openai.azure.com/openai/deployments/{deployment}?api-version=...
        var qIdx = _baseUrl.IndexOf('?');
        var basePart = (qIdx >= 0 ? _baseUrl[..qIdx] : _baseUrl).TrimEnd('/');
        var queryPart = qIdx >= 0 ? _baseUrl[qIdx..] : "";

        if (basePart.Contains("/openai/deployments/", StringComparison.OrdinalIgnoreCase))
        {
            var effectiveQuery = string.IsNullOrEmpty(queryPart) ? $"?api-version={DefaultApiVersion}" : queryPart;
            return $"{basePart}{v1RelativePath}{effectiveQuery}";
        }

        // Modern Azure AI Foundry OpenAI v1 endpoint: https://{resource}.openai.azure.com/openai/v1
        if (basePart.EndsWith("/openai/v1", StringComparison.OrdinalIgnoreCase) ||
            basePart.EndsWith("/v1", StringComparison.OrdinalIgnoreCase))
            return $"{basePart}{v1RelativePath}{queryPart}";

        return $"{basePart}/openai/v1{v1RelativePath}{queryPart}";
    }

    public override async Task<List<string>> ListModels(CancellationToken ct = default)
    {
        var qIdx = _baseUrl.IndexOf('?');
        var basePart = (qIdx >= 0 ? _baseUrl[..qIdx] : _baseUrl).TrimEnd('/');
        const string marker = "/openai/deployments/";
        var depIdx = basePart.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
        if (depIdx >= 0)
        {
            var depName = basePart[(depIdx + marker.Length)..].Split('/', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
            if (!string.IsNullOrWhiteSpace(depName))
                return [depName];
        }

        return await base.ListModels(ct);
    }
}

// ── Sovereign Haven C++ backend (OpenAI + Vision + Live Model Hot-Swap) ───────

public sealed record HavenCppRuntimeInfo(
    string Engine,
    string HardwareBackend,
    bool VisionEnabled,
    string? ActiveModelId,
    string? ActiveModelFilename,
    long ActiveModelSizeBytes,
    string BaseUrl,
    bool CudaNative = false,
    bool TpuOnChip = false);

public sealed record ParsedPromptToolCall(
    string Name,
    string ArgumentsJson);

public class HavenCppBackend : OpenAiCompatBackend
{
    private readonly SemaphoreSlim _swapLock = new(1, 1);
    private HavenCppRuntimeInfo? _cachedRuntimeInfo;
    private DateTime _runtimeInfoExpiresUtc = DateTime.MinValue;

    private static readonly Regex TagToolCallRegex = new(
        @"(?:<tool_call>|<\|tool_call\|?>)\s*(?<body>[\s\S]*?)\s*(?:</tool_call>|<\|/tool_call\|?>|</\|tool_call\|>|<tool_call\|>|<\|tool_call\|>)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex UnclosedTagToolCallRegex = new(
        @"<\|?tool_call\|?>\s*(?<body>\{[\s\S]*\})\s*$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex GemmaNativeCallRegex = new(
        @"(?:<\|tool_call>)?\s*call:(?<name>[A-Za-z_][A-Za-z0-9_.-]*)\s*\{(?<args>[^}]*)\}\s*(?:<tool_call\|>)?",
        RegexOptions.Compiled);

    private static readonly Regex FencedToolCallRegex = new(
        @"```(?<lang>tool_call|json)?\s*\r?\n(?<body>\{[\s\S]*?\})\s*\r?\n```",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex BadJsonEscapeRegex = new(
        @"(?<!\\)\\(?![\\""/bfnrt]|u[0-9a-fA-F]{4})",
        RegexOptions.Compiled);

    // Matches a JSON string literal containing an unescaped Windows drive path like "C:\Users\admin\temp.gguf"
    // Does NOT match properly JSON-escaped paths like "C:\\Users\\admin\\temp.gguf".
    private static readonly Regex UnescapedWinPathJsonStringRegex = new(
        @"""(?<path>[A-Za-z]:\\(?!\\)[^""\r\n]*)""",
        RegexOptions.Compiled);

    private static string RepairUnescapedWindowsPathsInJson(string json)
    {
        return UnescapedWinPathJsonStringRegex.Replace(json, m =>
        {
            var rawPath = m.Groups["path"].Value;
            // Double any single backslashes (leave already-doubled \\ intact)
            var fixedPath = Regex.Replace(rawPath, @"(?<!\\)\\(?!\\)", @"\\");
            return "\"" + fixedPath + "\"";
        });
    }

    public HavenCppBackend(string baseUrl, string? apiKey, HttpClient? httpClient = null)
        : base(baseUrl, apiKey, httpClient) { }

    private string BuildRootUrl(string relativePath)
    {
        var root = _baseUrl.EndsWith("/v1", StringComparison.OrdinalIgnoreCase)
            ? _baseUrl[..^3].TrimEnd('/')
            : _baseUrl;
        return $"{root}{relativePath}";
    }

    public async Task<HavenCppRuntimeInfo?> ProbeRuntimeInfoAsync(CancellationToken ct = default, bool forceRefresh = false)
    {
        var cached = _cachedRuntimeInfo;
        if (!forceRefresh && cached != null && DateTime.UtcNow < _runtimeInfoExpiresUtc)
            return cached;

        using var probeCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        probeCts.CancelAfter(TimeSpan.FromMilliseconds(2500));

        string? engine = null;
        string? hwBackend = null;
        bool vision = false;
        bool cudaNative = false;
        bool tpuOnChip = false;
        string? activeId = _activeModel;
        string? activeFilename = null;
        long activeSizeBytes = 0;
        bool anySuccess = false;

        var healthTask = Task.Run(async () =>
        {
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, BuildRootUrl("/health"));
                ApplyAuthHeaders(req);
                using var resp = await _http.SendAsync(req, probeCts.Token);
                if (!resp.IsSuccessStatusCode) return;
                var json = await resp.Content.ReadAsStringAsync(probeCts.Token);
                using var doc = JsonDocument.Parse(json);
                var root = doc.RootElement;
                if (root.TryGetProperty("engine", out var engEl) && engEl.ValueKind == JsonValueKind.String)
                    engine = engEl.GetString();
                if (root.TryGetProperty("backend", out var beEl) && beEl.ValueKind == JsonValueKind.String)
                    hwBackend = beEl.GetString();
                if (root.TryGetProperty("vision", out var visEl))
                    vision = visEl.ValueKind == JsonValueKind.True;
                if (root.TryGetProperty("cuda_native", out var cudaEl))
                    cudaNative = cudaEl.ValueKind == JsonValueKind.True;
                if (root.TryGetProperty("tpu_onchip", out var tpuEl))
                    tpuOnChip = tpuEl.ValueKind == JsonValueKind.True;
                anySuccess = true;
            }
            catch { }
        }, probeCts.Token);

        var modelsTask = Task.Run(async () =>
        {
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, BuildEndpointUrl("/models"));
                ApplyAuthHeaders(req);
                using var resp = await _http.SendAsync(req, probeCts.Token);
                if (!resp.IsSuccessStatusCode) return;
                var json = await resp.Content.ReadAsStringAsync(probeCts.Token);
                using var doc = JsonDocument.Parse(json);
                if (!doc.RootElement.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array)
                    return;

                anySuccess = true;
                JsonElement? fallbackFirst = null;
                foreach (var item in data.EnumerateArray())
                {
                    fallbackFirst ??= item;
                    if (item.TryGetProperty("active", out var actEl) && actEl.ValueKind == JsonValueKind.True)
                    {
                        ExtractModelMeta(item, ref activeId, ref activeFilename, ref activeSizeBytes);
                        if (!string.IsNullOrWhiteSpace(activeId))
                            _activeModel = activeId;
                        return;
                    }
                }
                if (string.IsNullOrWhiteSpace(activeId) && fallbackFirst.HasValue)
                    ExtractModelMeta(fallbackFirst.Value, ref activeId, ref activeFilename, ref activeSizeBytes);
            }
            catch { }
        }, probeCts.Token);

        try { await Task.WhenAll(healthTask, modelsTask); } catch { }

        if (!anySuccess)
            return cached;

        var info = new HavenCppRuntimeInfo(
            Engine: string.IsNullOrWhiteSpace(engine) ? "haven-cpp" : engine,
            HardwareBackend: string.IsNullOrWhiteSpace(hwBackend) ? "local_cpu" : hwBackend,
            VisionEnabled: vision,
            ActiveModelId: activeId,
            ActiveModelFilename: activeFilename,
            ActiveModelSizeBytes: activeSizeBytes,
            BaseUrl: _baseUrl,
            CudaNative: cudaNative,
            TpuOnChip: tpuOnChip);

        _cachedRuntimeInfo = info;
        _runtimeInfoExpiresUtc = DateTime.UtcNow.AddSeconds(15);
        return info;
    }

    private static void ExtractModelMeta(JsonElement item, ref string? id, ref string? filename, ref long sizeBytes)
    {
        if (item.TryGetProperty("id", out var idEl) && idEl.ValueKind == JsonValueKind.String)
            id = idEl.GetString();
        if (item.TryGetProperty("filename", out var fnEl) && fnEl.ValueKind == JsonValueKind.String)
            filename = fnEl.GetString();
        if (item.TryGetProperty("size_bytes", out var szEl) && szEl.ValueKind == JsonValueKind.Number)
            szEl.TryGetInt64(out sizeBytes);
    }

    public override async Task<List<string>> ListModels(CancellationToken ct = default)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, BuildEndpointUrl("/models"));
        ApplyAuthHeaders(req);
        using var resp = await _http.SendAsync(req, ct);
        resp.EnsureSuccessStatusCode();
        await using var stream = await resp.Content.ReadAsStreamAsync(ct);
        using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
        if (!doc.RootElement.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array)
            return new List<string>();

        var models = new List<string>();
        foreach (var item in data.EnumerateArray())
        {
            if (!item.TryGetProperty("id", out var idEl)) continue;
            var id = idEl.GetString();
            if (string.IsNullOrWhiteSpace(id)) continue;
            models.Add(id);
            if (item.TryGetProperty("active", out var actEl) && actEl.ValueKind == JsonValueKind.True)
                _activeModel = id;
        }
        return models;
    }

    public async Task<(bool Ok, string Message)> LoadModelAsync(string model, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(model) || model.Equals("default", StringComparison.OrdinalIgnoreCase))
            return (true, _activeModel ?? "default");

        await _swapLock.WaitAsync(ct);
        try
        {
            if (string.Equals(_activeModel, model, StringComparison.OrdinalIgnoreCase))
                return (true, _activeModel!);

            var payload = JsonSerializer.Serialize(new { model });
            using var req = new HttpRequestMessage(HttpMethod.Post, BuildEndpointUrl("/models/load"))
            {
                Content = new StringContent(payload, Encoding.UTF8, "application/json")
            };
            ApplyAuthHeaders(req);

            using var resp = await _http.SendAsync(req, ct);
            var body = await resp.Content.ReadAsStringAsync(ct);
            if (resp.IsSuccessStatusCode)
            {
                _activeModel = model;
                _cachedRuntimeInfo = null;
                _runtimeInfoExpiresUtc = DateTime.MinValue;
                Console.WriteLine($"[haven-cpp] Hot-swapped active model -> {model}");
                return (true, body);
            }
            return (false, body);
        }
        finally
        {
            _swapLock.Release();
        }
    }

    public override async IAsyncEnumerable<string> StreamChat(
        string model, List<ChatMessage> messages,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        if (!string.IsNullOrWhiteSpace(model) && !model.Equals("default", StringComparison.OrdinalIgnoreCase))
        {
            // Refresh active model once if unknown
            if (_activeModel == null)
            {
                try { await ListModels(ct); } catch { }
            }
            if (!string.Equals(_activeModel, model, StringComparison.OrdinalIgnoreCase))
            {
                try { await LoadModelAsync(model, ct); }
                catch (Exception ex) { Console.Error.WriteLine($"[haven-cpp] Hot-swap warning for '{model}': {ex.Message}"); }
            }
        }

        await foreach (var tok in base.StreamChat(model, messages, ct))
            yield return tok;
    }

    internal static (string PromptBlock, HashSet<string> AllowedNames) BuildPromptToolInstructions(JsonElement tools)
    {
        var allowed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var sb = new StringBuilder();
        sb.AppendLine("[LOCAL TOOL EXECUTION PROTOCOL]");
        sb.AppendLine("You have live, executable local tools on this host machine. When asked to inspect a .gguf model, compare GGUF headers, read a local file, list a directory, recall/save memory, search the web, calculate, or check the time, DO NOT guess and DO NOT claim you lack file access — invoke the tool immediately.");
        sb.AppendLine("To call a tool, respond ONLY with a <tool_call> tag containing valid JSON (escape Windows backslashes as \\\\):");
        sb.AppendLine("<tool_call>{\"name\": \"tool_name\", \"arguments\": {\"param\": \"value\"}}</tool_call>");
        sb.AppendLine("Wait for the [Tool Result] message before writing your final answer. If no tool is needed, reply normally without <tool_call> tags.");
        sb.AppendLine();
        sb.AppendLine("Available tools (* = required parameter):");

        if (tools.ValueKind == JsonValueKind.Array)
        {
            foreach (var tool in tools.EnumerateArray())
            {
                if (!tool.TryGetProperty("function", out var func)) continue;
                var name = func.TryGetProperty("name", out var nEl) ? nEl.GetString() : null;
                if (string.IsNullOrWhiteSpace(name)) continue;
                allowed.Add(name);

                var desc = func.TryGetProperty("description", out var dEl) ? dEl.GetString() ?? "" : "";
                if (desc.Length > 200) desc = desc[..200] + "...";

                var reqSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var paramNames = new List<string>();
                if (func.TryGetProperty("parameters", out var pEl) && pEl.ValueKind == JsonValueKind.Object)
                {
                    if (pEl.TryGetProperty("required", out var reqEl) && reqEl.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var r in reqEl.EnumerateArray())
                            if (r.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(r.GetString()))
                                reqSet.Add(r.GetString()!);
                    }
                    if (pEl.TryGetProperty("properties", out var propsEl) && propsEl.ValueKind == JsonValueKind.Object)
                    {
                        foreach (var prop in propsEl.EnumerateObject())
                            paramNames.Add(reqSet.Contains(prop.Name) ? $"{prop.Name}*" : prop.Name);
                    }
                }

                sb.AppendLine($"- {name}({string.Join(", ", paramNames)}): {desc}");
            }
        }

        return (sb.ToString().TrimEnd(), allowed);
    }

    internal static List<object> BuildPromptToolMessages(List<ChatMessage> messages, string toolBlock)
    {
        var systemParts = new List<string>();
        var rawTurns = new List<(string Role, string Text, List<string>? Images)>();

        foreach (var m in messages)
        {
            if (string.Equals(m.Role, "system", StringComparison.OrdinalIgnoreCase))
            {
                if (!string.IsNullOrWhiteSpace(m.Content))
                    systemParts.Add(m.Content.Trim());
                continue;
            }

            if (string.Equals(m.Role, "tool", StringComparison.OrdinalIgnoreCase))
            {
                var toolBody = $"[Tool Result]\n{m.Content}\n\nUse the real tool output above to answer the user directly and accurately. Only emit another <tool_call> if you still need additional information.";
                rawTurns.Add(("user", toolBody, null));
                continue;
            }

            if (m.ToolCalls.HasValue && m.ToolCalls.Value.ValueKind == JsonValueKind.Array)
            {
                var sb = new StringBuilder();
                if (!string.IsNullOrWhiteSpace(m.Content))
                    sb.AppendLine(m.Content.Trim());

                foreach (var tc in m.ToolCalls.Value.EnumerateArray())
                {
                    if (!tc.TryGetProperty("function", out var fn)) continue;
                    var fnName = fn.TryGetProperty("name", out var nEl) ? nEl.GetString() ?? "unknown" : "unknown";
                    var argsRaw = "{}";
                    if (fn.TryGetProperty("arguments", out var aEl))
                    {
                        if (aEl.ValueKind == JsonValueKind.String)
                            argsRaw = string.IsNullOrWhiteSpace(aEl.GetString()) ? "{}" : aEl.GetString()!;
                        else if (aEl.ValueKind != JsonValueKind.Null && aEl.ValueKind != JsonValueKind.Undefined)
                            argsRaw = aEl.GetRawText();
                    }
                    // Render in the exact tag format the model was prompted to emit
                    sb.Append("<tool_call>{\"name\":");
                    sb.Append(JsonSerializer.Serialize(fnName));
                    sb.Append(",\"arguments\":");
                    sb.Append(argsRaw);
                    sb.AppendLine("}</tool_call>");
                }

                rawTurns.Add(("assistant", sb.ToString().Trim(), null));
                continue;
            }

            var role = string.Equals(m.Role, "assistant", StringComparison.OrdinalIgnoreCase) ? "assistant" : "user";
            var text = m.Content ?? "";
            if (string.IsNullOrWhiteSpace(text) && (m.Images == null || m.Images.Count == 0))
                continue;
            rawTurns.Add((role, text, m.Images));
        }

        if (!string.IsNullOrWhiteSpace(toolBlock))
            systemParts.Add(toolBlock);

        // Merge consecutive same-role text turns (e.g., multiple [Tool Result] turns) for clean Gemma alternation
        var merged = new List<(string Role, string Text, List<string>? Images)>();
        foreach (var turn in rawTurns)
        {
            if (merged.Count > 0 &&
                merged[^1].Role == turn.Role &&
                (merged[^1].Images == null || merged[^1].Images!.Count == 0) &&
                (turn.Images == null || turn.Images.Count == 0))
            {
                merged[^1] = (turn.Role, $"{merged[^1].Text}\n\n{turn.Text}", null);
            }
            else
            {
                merged.Add(turn);
            }
        }

        var output = new List<object>(merged.Count + 1);
        if (systemParts.Count > 0)
            output.Add(new { role = "system", content = string.Join("\n\n", systemParts) });

        foreach (var t in merged)
        {
            if (t.Images is { Count: > 0 })
            {
                var parts = new List<object>();
                if (!string.IsNullOrEmpty(t.Text))
                    parts.Add(new { type = "text", text = t.Text });
                foreach (var img in t.Images)
                {
                    if (string.IsNullOrWhiteSpace(img)) continue;
                    var parsed = ParseImageInput(img);
                    var url = parsed.IsUrl ? parsed.DataOrUrl : $"data:{parsed.MimeType};base64,{parsed.DataOrUrl}";
                    parts.Add(new { type = "image_url", image_url = new { url } });
                }
                output.Add(new { role = t.Role, content = parts });
            }
            else
            {
                output.Add(new { role = t.Role, content = t.Text });
            }
        }

        return output;
    }

    public static (string CleanContent, List<ParsedPromptToolCall> ToolCalls) ParsePromptToolCalls(
        string? rawContent,
        IReadOnlySet<string>? allowedToolNames = null)
    {
        if (string.IsNullOrWhiteSpace(rawContent))
            return ("", new List<ParsedPromptToolCall>());

        var calls = new List<ParsedPromptToolCall>();
        var spansToStrip = new List<(int Start, int Length)>();

        // 1. Explicit <tool_call>...</tool_call> or <|tool_call|>...<|/tool_call|> tags
        foreach (Match m in TagToolCallRegex.Matches(rawContent))
        {
            var body = m.Groups["body"].Value.Trim();
            if (TryParseToolCallBody(body, allowedToolNames, requireAllowedName: false, out var call))
            {
                calls.Add(call);
                spansToStrip.Add((m.Index, m.Length));
            }
        }

        // 2. Unclosed <tool_call>{...} truncated by stop token at end of generation
        if (calls.Count == 0)
        {
            var unclosed = UnclosedTagToolCallRegex.Match(rawContent);
            if (unclosed.Success &&
                TryParseToolCallBody(unclosed.Groups["body"].Value.Trim(), allowedToolNames, requireAllowedName: false, out var call))
            {
                calls.Add(call);
                spansToStrip.Add((unclosed.Index, unclosed.Length));
            }
        }

        // 3. Gemma 4 native call:tool_name{key:"val"} syntax
        if (calls.Count == 0)
        {
            foreach (Match m in GemmaNativeCallRegex.Matches(rawContent))
            {
                var fnName = m.Groups["name"].Value.Trim();
                if (allowedToolNames != null && !allowedToolNames.Contains(fnName))
                    continue;
                var argsJson = ConvertGemmaCallArgsToJson(m.Groups["args"].Value);
                calls.Add(new ParsedPromptToolCall(fnName, argsJson));
                spansToStrip.Add((m.Index, m.Length));
            }
        }

        // 4. Fenced ```tool_call or ```json blocks (strictly guarded by allowedToolNames for plain ```json)
        if (calls.Count == 0)
        {
            foreach (Match m in FencedToolCallRegex.Matches(rawContent))
            {
                var lang = m.Groups["lang"].Value.Trim();
                var isExplicitToolFence = lang.Equals("tool_call", StringComparison.OrdinalIgnoreCase);
                var body = m.Groups["body"].Value.Trim();
                if (TryParseToolCallBody(body, allowedToolNames, requireAllowedName: !isExplicitToolFence, out var call))
                {
                    calls.Add(call);
                    spansToStrip.Add((m.Index, m.Length));
                }
            }
        }

        if (spansToStrip.Count == 0)
            return (rawContent.Trim(), calls);

        var sb = new StringBuilder(rawContent.Length);
        int cursor = 0;
        foreach (var (start, len) in spansToStrip.OrderBy(s => s.Start))
        {
            if (start < cursor) continue;
            if (start > cursor)
                sb.Append(rawContent, cursor, start - cursor);
            cursor = start + len;
        }
        if (cursor < rawContent.Length)
            sb.Append(rawContent, cursor, rawContent.Length - cursor);

        return (sb.ToString().Trim(), calls);
    }

    private static bool TryParseToolCallBody(
        string body,
        IReadOnlySet<string>? allowedToolNames,
        bool requireAllowedName,
        out ParsedPromptToolCall call)
    {
        call = default!;
        if (string.IsNullOrWhiteSpace(body)) return false;

        // Also handle Gemma call:name{...} wrapped inside <tool_call>...</tool_call>
        var nativeMatch = GemmaNativeCallRegex.Match(body);
        if (nativeMatch.Success && !body.TrimStart().StartsWith('{'))
        {
            var fn = nativeMatch.Groups["name"].Value.Trim();
            if (requireAllowedName && allowedToolNames != null && !allowedToolNames.Contains(fn))
                return false;
            call = new ParsedPromptToolCall(fn, ConvertGemmaCallArgsToJson(nativeMatch.Groups["args"].Value));
            return true;
        }

        // Extract JSON object bounds in case of minor surrounding noise
        var firstBrace = body.IndexOf('{');
        var lastBrace = body.LastIndexOf('}');
        if (firstBrace < 0 || lastBrace <= firstBrace) return false;
        var jsonCandidate = RepairUnescapedWindowsPathsInJson(body[firstBrace..(lastBrace + 1)]);

        JsonDocument? doc = null;
        try
        {
            doc = JsonDocument.Parse(jsonCandidate);
        }
        catch
        {
            // Repair any remaining unescaped backslashes in relative paths
            try
            {
                var repaired = BadJsonEscapeRegex.Replace(jsonCandidate, @"\\");
                doc = JsonDocument.Parse(repaired);
            }
            catch
            {
                return false;
            }
        }

        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return false;

            string? name = null;
            if (root.TryGetProperty("name", out var nEl) && nEl.ValueKind == JsonValueKind.String)
                name = nEl.GetString()?.Trim();
            else if (root.TryGetProperty("tool", out var tEl) && tEl.ValueKind == JsonValueKind.String)
                name = tEl.GetString()?.Trim();

            if (string.IsNullOrWhiteSpace(name)) return false;
            if (requireAllowedName && (allowedToolNames == null || !allowedToolNames.Contains(name)))
                return false;
            if (allowedToolNames != null && allowedToolNames.Count > 0 && !allowedToolNames.Contains(name))
                return false;

            string argsJson = "{}";
            if (root.TryGetProperty("arguments", out var argsEl) || root.TryGetProperty("parameters", out argsEl) || root.TryGetProperty("args", out argsEl))
            {
                if (argsEl.ValueKind == JsonValueKind.Object)
                    argsJson = argsEl.GetRawText();
                else if (argsEl.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(argsEl.GetString()))
                    argsJson = argsEl.GetString()!;
            }
            else if (requireAllowedName)
            {
                // Avoid false positives on plain JSON objects that only happen to have a "name" field
                return false;
            }

            call = new ParsedPromptToolCall(name, argsJson);
            return true;
        }
    }

    private static string ConvertGemmaCallArgsToJson(string rawArgs)
    {
        if (string.IsNullOrWhiteSpace(rawArgs)) return "{}";
        var cleaned = rawArgs.Replace("<|\"|>", "\"").Trim();
        // Quote unquoted object keys: key:"val" -> "key":"val"
        var jsonCandidate = RepairUnescapedWindowsPathsInJson(
            "{" + Regex.Replace(cleaned, @"(^|,)\s*([A-Za-z_][A-Za-z0-9_]*)\s*:", "$1\"$2\":") + "}");
        try
        {
            using var doc = JsonDocument.Parse(jsonCandidate);
            return doc.RootElement.GetRawText();
        }
        catch
        {
            try
            {
                var repaired = BadJsonEscapeRegex.Replace(jsonCandidate, @"\\");
                using var doc = JsonDocument.Parse(repaired);
                return doc.RootElement.GetRawText();
            }
            catch
            {
                return "{}";
            }
        }
    }

    public override async Task<JsonElement> ChatWithTools(string model, List<ChatMessage> messages, JsonElement tools, CancellationToken ct = default)
    {
        if (!string.IsNullOrWhiteSpace(model) && !model.Equals("default", StringComparison.OrdinalIgnoreCase))
        {
            if (_activeModel == null)
            {
                try { await ListModels(ct); } catch { }
            }
            if (!string.Equals(_activeModel, model, StringComparison.OrdinalIgnoreCase))
            {
                try { await LoadModelAsync(model, ct); }
                catch (Exception ex) { Console.Error.WriteLine($"[haven-cpp] Hot-swap warning for '{model}': {ex.Message}"); }
            }
        }

        if (tools.ValueKind != JsonValueKind.Array || tools.GetArrayLength() == 0)
            return await base.ChatWithTools(model, messages, tools, ct);

        var (toolPromptBlock, allowedToolNames) = BuildPromptToolInstructions(tools);
        var promptMessages = BuildPromptToolMessages(messages, toolPromptBlock);

        var payload = JsonSerializer.Serialize(new
        {
            model,
            messages = promptMessages,
            stream = false,
            enable_tools = false
        });

        using var req = new HttpRequestMessage(HttpMethod.Post, BuildEndpointUrl("/chat/completions"))
        {
            Content = new StringContent(payload, Encoding.UTF8, "application/json")
        };
        ApplyAuthHeaders(req);

        using var resp = await _http.SendAsync(req, ct);
        resp.EnsureSuccessStatusCode();

        var jsonStr = await resp.Content.ReadAsStringAsync(ct);
        using var doc = JsonDocument.Parse(jsonStr);
        var messageEl = doc.RootElement.GetProperty("choices")[0].GetProperty("message");

        // If haven-cpp ever returns native OpenAI tool_calls directly, honor them verbatim
        if (messageEl.TryGetProperty("tool_calls", out var nativeCalls) &&
            nativeCalls.ValueKind == JsonValueKind.Array &&
            nativeCalls.GetArrayLength() > 0)
        {
            return messageEl.Clone();
        }

        var rawContent = messageEl.TryGetProperty("content", out var contentEl) && contentEl.ValueKind == JsonValueKind.String
            ? contentEl.GetString() ?? ""
            : "";

        var (cleanContent, parsedCalls) = ParsePromptToolCalls(rawContent, allowedToolNames);
        if (parsedCalls.Count == 0)
            return messageEl.Clone();

        var toolCallsOut = parsedCalls.Select(tc => new
        {
            id = $"call_{Guid.NewGuid().ToString("N")[..8]}",
            type = "function",
            function = new
            {
                name = tc.Name,
                arguments = tc.ArgumentsJson
            }
        }).ToList();

        var synthetic = JsonSerializer.Serialize(new
        {
            role = "assistant",
            content = cleanContent,
            tool_calls = toolCallsOut
        });
        using var outDoc = JsonDocument.Parse(synthetic);
        return outDoc.RootElement.Clone();
    }
}

// ── Anthropic Claude backend ──────────────────────────────────────────────────

public class AnthropicBackend : IAiBackend
{
    private readonly string _baseUrl;
    private readonly string _apiKey;
    private readonly HttpClient _http;
    private const string AnthropicVersion = "2023-06-01";
    private static readonly HttpClient SharedHttp = new() { Timeout = TimeSpan.FromMinutes(5) };

    public AnthropicBackend(string baseUrl, string? apiKey, HttpClient? httpClient = null)
    {
        _baseUrl = baseUrl.TrimEnd('/');
        _apiKey = !string.IsNullOrWhiteSpace(apiKey)
            ? apiKey.Trim()
            : throw new ArgumentException("Anthropic backend requires an API key");
        _http = httpClient ?? SharedHttp;
    }

    private static async Task EnsureSuccessAsync(HttpResponseMessage resp, CancellationToken ct)
    {
        if (resp.IsSuccessStatusCode) return;
        var body = await resp.Content.ReadAsStringAsync(ct);
        var detail = body;
        try
        {
            using var errDoc = JsonDocument.Parse(body);
            if (errDoc.RootElement.TryGetProperty("error", out var err) &&
                err.TryGetProperty("message", out var msg))
            {
                detail = msg.GetString() ?? body;
            }
        }
        catch { }
        if (detail.Length > 400) detail = detail[..400];
        throw new HttpRequestException($"Anthropic API error {(int)resp.StatusCode}: {detail}", null, resp.StatusCode);
    }

    public static List<object> BuildAnthropicMessages(List<ChatMessage> messages)
    {
        // Anthropic requires strictly alternating user/assistant roles and non-empty content blocks
        var normalized = new List<(string Role, List<object> Blocks)>();

        foreach (var m in messages.Where(m => !string.Equals(m.Role, "system", StringComparison.OrdinalIgnoreCase)))
        {
            var role = string.Equals(m.Role, "assistant", StringComparison.OrdinalIgnoreCase) ? "assistant" : "user";
            var text = m.Content ?? "";
            if (string.Equals(m.Role, "tool", StringComparison.OrdinalIgnoreCase))
                text = $"[Tool Result: {text}]";
            else if (role == "assistant" && string.IsNullOrWhiteSpace(text))
                text = "[Executing tool calls...]";

            var blocks = new List<object>();
            if (m.Images is { Count: > 0 })
            {
                foreach (var img in m.Images)
                {
                    if (string.IsNullOrWhiteSpace(img)) continue;
                    var parsed = OpenAiCompatBackend.ParseImageInput(img);
                    if (parsed.IsUrl)
                    {
                        blocks.Add(new
                        {
                            type = "image",
                            source = new { type = "url", url = parsed.DataOrUrl }
                        });
                    }
                    else
                    {
                        blocks.Add(new
                        {
                            type = "image",
                            source = new { type = "base64", media_type = parsed.MimeType, data = parsed.DataOrUrl }
                        });
                    }
                }
            }

            if (!string.IsNullOrEmpty(text))
                blocks.Add(new { type = "text", text });

            if (blocks.Count == 0) continue;

            if (normalized.Count > 0 && normalized[^1].Role == role)
            {
                normalized[^1].Blocks.AddRange(blocks);
            }
            else
            {
                normalized.Add((role, blocks));
            }
        }

        return normalized.Select(item => (object)new { role = item.Role, content = item.Blocks }).ToList();
    }

    public async Task<List<string>> ListModels(CancellationToken ct = default)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, $"{_baseUrl}/v1/models");
        req.Headers.Add("x-api-key", _apiKey);
        req.Headers.Add("anthropic-version", AnthropicVersion);
        using var resp = await _http.SendAsync(req, ct);
        await EnsureSuccessAsync(resp, ct);
        await using var stream = await resp.Content.ReadAsStreamAsync(ct);
        using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
        return doc.RootElement.GetProperty("data")
            .EnumerateArray()
            .Select(m => m.GetProperty("id").GetString()!)
            .ToList();
    }

    public virtual async IAsyncEnumerable<string> StreamChat(
        string model, List<ChatMessage> messages,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        var systemMsg = messages.FirstOrDefault(m => string.Equals(m.Role, "system", StringComparison.OrdinalIgnoreCase));
        var chatMsgs = BuildAnthropicMessages(messages);

        var payload = new Dictionary<string, object>
        {
            ["model"]      = model,
            ["max_tokens"] = 8096,
            ["stream"]     = true,
            ["messages"]   = chatMsgs
        };
        if (systemMsg != null && !string.IsNullOrWhiteSpace(systemMsg.Content))
            payload["system"] = systemMsg.Content;

        using var req = new HttpRequestMessage(HttpMethod.Post, $"{_baseUrl}/v1/messages")
        {
            Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json")
        };
        req.Headers.Add("x-api-key", _apiKey);
        req.Headers.Add("anthropic-version", AnthropicVersion);

        using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
        await EnsureSuccessAsync(resp, ct);

        using var stream = await resp.Content.ReadAsStreamAsync(ct);
        using var reader = new StreamReader(stream);

        string? line;
        while ((line = await reader.ReadLineAsync(ct)) != null && !ct.IsCancellationRequested)
        {
            if (!line.StartsWith("data: ")) continue;
            var data = line[6..].Trim();
            JsonDocument doc;
            try { doc = JsonDocument.Parse(data); }
            catch { continue; }
            using (doc)
            {
                if (!doc.RootElement.TryGetProperty("type", out var typeEl)) continue;
                var type = typeEl.GetString();
                if (type == "message_stop") yield break;
                if (type == "content_block_delta" &&
                    doc.RootElement.TryGetProperty("delta", out var delta) &&
                    delta.TryGetProperty("text", out var text))
                {
                    var t = text.GetString();
                    if (!string.IsNullOrEmpty(t)) yield return t;
                }
            }
        }
    }

    public virtual async Task<JsonElement> ChatWithTools(string model, List<ChatMessage> messages, JsonElement tools, CancellationToken ct = default)
    {
        var systemMsg = messages.FirstOrDefault(m => string.Equals(m.Role, "system", StringComparison.OrdinalIgnoreCase));
        var chatMsgs = BuildAnthropicMessages(messages);

        var anthropicTools = new List<object>();
        if (tools.ValueKind == JsonValueKind.Array)
        {
            foreach (var tool in tools.EnumerateArray())
            {
                if (!tool.TryGetProperty("function", out var func)) continue;
                var name = func.TryGetProperty("name", out var nEl) ? nEl.GetString() : null;
                if (string.IsNullOrWhiteSpace(name)) continue;
                var desc = func.TryGetProperty("description", out var dEl) ? dEl.GetString() ?? "" : "";
                object inputSchema = func.TryGetProperty("parameters", out var pEl) && pEl.ValueKind == JsonValueKind.Object
                    ? pEl
                    : new { type = "object", properties = new Dictionary<string, object>() };

                anthropicTools.Add(new
                {
                    name,
                    description = desc,
                    input_schema = inputSchema
                });
            }
        }

        var payload = new Dictionary<string, object>
        {
            ["model"]      = model,
            ["max_tokens"] = 8096,
            ["messages"]   = chatMsgs
        };
        if (systemMsg != null && !string.IsNullOrWhiteSpace(systemMsg.Content))
            payload["system"] = systemMsg.Content;
        if (anthropicTools.Count > 0)
            payload["tools"] = anthropicTools;

        using var req = new HttpRequestMessage(HttpMethod.Post, $"{_baseUrl}/v1/messages")
        {
            Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json")
        };
        req.Headers.Add("x-api-key", _apiKey);
        req.Headers.Add("anthropic-version", AnthropicVersion);

        using var resp = await _http.SendAsync(req, ct);
        await EnsureSuccessAsync(resp, ct);

        var jsonStr = await resp.Content.ReadAsStringAsync(ct);
        using var doc = JsonDocument.Parse(jsonStr);
        var root = doc.RootElement;

        var contentText = new StringBuilder();
        var toolCalls = new List<object>();

        if (root.TryGetProperty("content", out var contentArr) && contentArr.ValueKind == JsonValueKind.Array)
        {
            foreach (var block in contentArr.EnumerateArray())
            {
                var blockType = block.TryGetProperty("type", out var bt) ? bt.GetString() : null;
                if (blockType == "text" && block.TryGetProperty("text", out var txtEl))
                {
                    contentText.Append(txtEl.GetString());
                }
                else if (blockType == "tool_use")
                {
                    var callId = block.TryGetProperty("id", out var idEl) && !string.IsNullOrWhiteSpace(idEl.GetString())
                        ? idEl.GetString()!
                        : $"call_{Guid.NewGuid().ToString("N")[..8]}";
                    var name = block.TryGetProperty("name", out var nEl) ? nEl.GetString() ?? "unknown" : "unknown";
                    var inputJson = block.TryGetProperty("input", out var inEl) ? inEl.GetRawText() : "{}";
                    toolCalls.Add(new
                    {
                        id = callId,
                        type = "function",
                        function = new
                        {
                            name,
                            arguments = inputJson
                        }
                    });
                }
            }
        }

        var resultObj = new Dictionary<string, object>
        {
            ["role"] = "assistant",
            ["content"] = contentText.ToString()
        };
        if (toolCalls.Count > 0)
            resultObj["tool_calls"] = toolCalls;

        using var outDoc = JsonDocument.Parse(JsonSerializer.Serialize(resultObj));
        return outDoc.RootElement.Clone();
    }
}

// ── Google Gemini backend ─────────────────────────────────────────────────────

public class GeminiBackend : IAiBackend
{
    private readonly string _baseUrl;
    private readonly string? _apiKey;
    private readonly string _backendType;
    private readonly GoogleOAuthService? _oauth;
    private readonly HttpClient _http;
    private static readonly HttpClient SharedHttp = new() { Timeout = TimeSpan.FromMinutes(5) };

    public GeminiBackend(
        string baseUrl,
        string? apiKey,
        string backendType = "gemini",
        GoogleOAuthService? oauth = null,
        HttpClient? httpClient = null)
    {
        _baseUrl = baseUrl.TrimEnd('/');
        _apiKey = apiKey;
        _backendType = backendType;
        _oauth = oauth;
        _http = httpClient ?? SharedHttp;

        if (_oauth == null && string.IsNullOrWhiteSpace(_apiKey))
            throw new ArgumentException("Gemini backend requires an API key or Google OAuth service");
    }

    private async Task<HttpRequestMessage> CreateRequestAsync(
        HttpMethod method,
        string pathAndQuery,
        HttpContent? content,
        CancellationToken ct)
    {
        GeminiAuthHeader auth = _oauth != null
            ? await _oauth.ResolveAuthAsync(_backendType, _apiKey, ct)
            : new GeminiAuthHeader(false, _apiKey!, null);

        var url = $"{_baseUrl}{pathAndQuery}";
        if (!auth.IsBearer)
        {
            var sep = pathAndQuery.Contains('?') ? "&" : "?";
            url = $"{url}{sep}key={Uri.EscapeDataString(auth.Credential)}";
        }

        var req = new HttpRequestMessage(method, url) { Content = content };
        if (auth.IsBearer)
        {
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", auth.Credential);
            if (!string.IsNullOrWhiteSpace(auth.QuotaProjectId))
                req.Headers.TryAddWithoutValidation("x-goog-user-project", auth.QuotaProjectId);
        }

        return req;
    }

    private static async Task EnsureSuccessAsync(HttpResponseMessage resp, CancellationToken ct)
    {
        if (resp.IsSuccessStatusCode) return;
        var body = await resp.Content.ReadAsStringAsync(ct);
        var detail = body;
        try
        {
            using var errDoc = JsonDocument.Parse(body);
            if (errDoc.RootElement.TryGetProperty("error", out var err) &&
                err.TryGetProperty("message", out var msg))
            {
                detail = msg.GetString() ?? body;
            }
        }
        catch { }
        if (detail.Length > 400) detail = detail[..400];
        throw new HttpRequestException($"Gemini API error {(int)resp.StatusCode}: {detail}", null, resp.StatusCode);
    }

    public async Task<List<string>> ListModels(CancellationToken ct = default)
    {
        using var req = await CreateRequestAsync(HttpMethod.Get, "/v1beta/models", null, ct);
        using var resp = await _http.SendAsync(req, ct);
        await EnsureSuccessAsync(resp, ct);
        await using var stream = await resp.Content.ReadAsStreamAsync(ct);
        using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
        return doc.RootElement.GetProperty("models")
            .EnumerateArray()
            .Select(m => m.GetProperty("name").GetString()!.Replace("models/", ""))
            .Where(n => n.Contains("gemini"))
            .ToList();
    }

    public static List<object> BuildGeminiParts(string? text, List<string>? images)
    {
        var parts = new List<object>();
        if (images is { Count: > 0 })
        {
            foreach (var img in images)
            {
                if (string.IsNullOrWhiteSpace(img)) continue;
                var parsed = OpenAiCompatBackend.ParseImageInput(img);
                if (!parsed.IsUrl && !string.IsNullOrWhiteSpace(parsed.DataOrUrl))
                {
                    parts.Add(new
                    {
                        inlineData = new
                        {
                            mimeType = parsed.MimeType,
                            data = parsed.DataOrUrl
                        }
                    });
                }
            }
        }
        if (!string.IsNullOrEmpty(text) || parts.Count == 0)
            parts.Add(new { text = text ?? "" });
        return parts;
    }

    public virtual async IAsyncEnumerable<string> StreamChat(
        string model, List<ChatMessage> messages,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        var systemMsg = messages.FirstOrDefault(m => m.Role == "system");
        var contents = new List<object>();
        foreach (var m in messages.Where(m => m.Role != "system"))
        {
            var role = m.Role == "assistant" ? "model" : "user";
            var text = m.Role == "tool"
                ? $"[Tool Result: {m.Content}]"
                : (m.Role == "assistant" && string.IsNullOrWhiteSpace(m.Content) ? "[Executing tool calls...]" : m.Content);
            contents.Add(new
            {
                role,
                parts = BuildGeminiParts(text, m.Images)
            });
        }

        var payload = new Dictionary<string, object> { ["contents"] = contents };
        if (systemMsg != null)
            payload["systemInstruction"] = new { parts = new[] { new { text = systemMsg.Content } } };

        var bodyContent = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");
        using var req = await CreateRequestAsync(
            HttpMethod.Post,
            $"/v1beta/models/{model}:streamGenerateContent?alt=sse",
            bodyContent,
            ct);

        using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
        await EnsureSuccessAsync(resp, ct);

        using var stream = await resp.Content.ReadAsStreamAsync(ct);
        using var reader = new StreamReader(stream);

        string? line;
        while ((line = await reader.ReadLineAsync(ct)) != null && !ct.IsCancellationRequested)
        {
            if (!line.StartsWith("data: ")) continue;
            var data = line[6..].Trim();
            if (string.IsNullOrEmpty(data)) continue;
            JsonDocument doc;
            try { doc = JsonDocument.Parse(data); }
            catch { continue; }
            using (doc)
            {
                if (doc.RootElement.TryGetProperty("candidates", out var candidates) &&
                    candidates.GetArrayLength() > 0 &&
                    candidates[0].TryGetProperty("content", out var content) &&
                    content.TryGetProperty("parts", out var parts) &&
                    parts.GetArrayLength() > 0 &&
                    parts[0].TryGetProperty("text", out var text))
                {
                    var t = text.GetString();
                    if (!string.IsNullOrEmpty(t)) yield return t;
                }
            }
        }
    }

    public virtual async Task<JsonElement> ChatWithTools(string model, List<ChatMessage> messages, JsonElement tools, CancellationToken ct = default)
    {
        var systemMsg = messages.FirstOrDefault(m => m.Role == "system");
        var contents = new List<object>();
        
        foreach (var m in messages.Where(m => m.Role != "system"))
        {
            var role = m.Role == "assistant" ? "model" : "user";
            var text = m.Content;
            
            if (m.Role == "tool")
            {
                role = "user";
                text = $"[Tool Result: {m.Content}]";
            }
            else if (m.Role == "assistant" && string.IsNullOrWhiteSpace(text))
            {
                text = "[Executing tool calls...]";
            }
            
            contents.Add(new
            {
                role,
                parts = BuildGeminiParts(text, m.Images)
            });
        }

        var functionDeclarations = new List<object>();
        if (tools.ValueKind == JsonValueKind.Array)
        {
            foreach (var tool in tools.EnumerateArray())
            {
                if (tool.TryGetProperty("function", out var func))
                {
                    var name = func.GetProperty("name").GetString();
                    var desc = func.TryGetProperty("description", out var d) ? d.GetString() : "";
                    var parameters = func.TryGetProperty("parameters", out var p) ? (object)p : null;
                    
                    var decl = new Dictionary<string, object>
                    {
                        ["name"] = name ?? "unknown",
                        ["description"] = desc ?? ""
                    };
                    if (parameters != null)
                    {
                        decl["parameters"] = parameters;
                    }
                    functionDeclarations.Add(decl);
                }
            }
        }

        var payload = new Dictionary<string, object>
        {
            ["contents"] = contents
        };

        if (systemMsg != null)
        {
            payload["systemInstruction"] = new
            {
                parts = new[] { new { text = systemMsg.Content } }
            };
        }

        if (functionDeclarations.Count > 0)
        {
            payload["tools"] = new[]
            {
                new { functionDeclarations }
            };
        }

        var bodyContent = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");
        using var req = await CreateRequestAsync(
            HttpMethod.Post,
            $"/v1beta/models/{model}:generateContent",
            bodyContent,
            ct);

        using var resp = await _http.SendAsync(req, ct);
        await EnsureSuccessAsync(resp, ct);

        var jsonStr = await resp.Content.ReadAsStringAsync(ct);
        using var doc = JsonDocument.Parse(jsonStr);
        var root = doc.RootElement;

        var contentText = "";
        var toolCallsList = new List<object>();

        if (root.TryGetProperty("candidates", out var candidates) &&
            candidates.GetArrayLength() > 0 &&
            candidates[0].TryGetProperty("content", out var contentElement) &&
            contentElement.TryGetProperty("parts", out var parts))
        {
            foreach (var part in parts.EnumerateArray())
            {
                if (part.TryGetProperty("functionCall", out var funcCall))
                {
                    var name = funcCall.GetProperty("name").GetString();
                    var argsJson = funcCall.TryGetProperty("args", out var argsEl) && argsEl.ValueKind != JsonValueKind.Null
                        ? argsEl.GetRawText()
                        : "{}";
                    
                    toolCallsList.Add(new
                    {
                        id = $"call_{Guid.NewGuid().ToString("N")[..8]}",
                        type = "function",
                        function = new
                        {
                            name,
                            arguments = argsJson
                        }
                    });
                }
                else if (part.TryGetProperty("text", out var textEl))
                {
                    contentText += textEl.GetString();
                }
            }
        }

        var resultObj = new Dictionary<string, object>
        {
            ["role"] = "assistant",
            ["content"] = contentText
        };
        
        if (toolCallsList.Count > 0)
        {
            resultObj["tool_calls"] = toolCallsList;
        }

        var serialized = JsonSerializer.Serialize(resultObj);
        using var outDoc = JsonDocument.Parse(serialized);
        return outDoc.RootElement.Clone();
    }
}

// ── Backend manager ───────────────────────────────────────────────────────────

public class BackendManager
{
    private readonly Database _db;
    private readonly GridManager _grid;
    private readonly GoogleOAuthService? _oauth;
    private readonly AgyCliSubsystem? _agy;
    private readonly IConfiguration? _config;
    private volatile List<(AiBackend Row, IAiBackend Instance)>? _cache;
    private readonly SemaphoreSlim _lock = new(1, 1);

    [Microsoft.Extensions.DependencyInjection.ActivatorUtilitiesConstructor]
    public BackendManager(Database db, GridManager grid, GoogleOAuthService? oauth = null, AgyCliSubsystem? agy = null, IConfiguration? config = null)
    {
        _db = db;
        _grid = grid;
        _oauth = oauth;
        _agy = agy;
        _config = config;
    }

    public const int GridVirtualBackendId = -3;
    public const string GridModelPrefix = "grid:";

    public static bool IsAgyModel(string? modelId)
    {
        if (string.IsNullOrWhiteSpace(modelId)) return false;
        if (modelId.StartsWith(AgyCliSubsystem.ModelPrefix, StringComparison.OrdinalIgnoreCase))
            return true;
        var (bid, _) = ParseModelId(modelId);
        return bid == AgyCliSubsystem.VirtualBackendId;
    }

    public static bool TryParseGridModel(string? modelId, out string workerId, out string modelName)
    {
        workerId = "";
        modelName = "";
        if (string.IsNullOrWhiteSpace(modelId) || !modelId.StartsWith(GridModelPrefix, StringComparison.OrdinalIgnoreCase))
            return false;
        var rest = modelId[GridModelPrefix.Length..];
        var slash = rest.IndexOf('/');
        if (slash <= 0 || slash >= rest.Length - 1) return false;
        workerId = rest[..slash].Trim();
        modelName = rest[(slash + 1)..].Trim();
        return !string.IsNullOrEmpty(workerId) && !string.IsNullOrEmpty(modelName);
    }

    public void Invalidate()
    {
        _cache = null;
    }

    private async Task<List<(AiBackend Row, IAiBackend Instance)>> EnsureLoadedAsync()
    {
        var snap = _cache;
        if (snap != null) return snap;
        await _lock.WaitAsync();
        try
        {
            snap = _cache;
            if (snap != null) return snap;
            var rows = await _db.GetEnabledBackends();
            snap = rows.Select(r => (r, MakeBackend(r, _oauth))).ToList();
            _cache = snap;
            return snap;
        }
        finally { _lock.Release(); }
    }

    internal static IAiBackend MakeBackend(AiBackend row, GoogleOAuthService? oauth = null) => row.Type switch
    {
        "haven_cpp" or "haven"         => new HavenCppBackend(row.BaseUrl, row.ApiKey),
        "azure" or "azure_openai"      => new AzureOpenAiBackend(row.BaseUrl, row.ApiKey),
        "openai" or "openai_compat"    => new OpenAiCompatBackend(row.BaseUrl, row.ApiKey),
        "anthropic"                    => new AnthropicBackend(row.BaseUrl, row.ApiKey),
        "gemini" or "gemini_oauth"     => new GeminiBackend(row.BaseUrl, row.ApiKey, row.Type, oauth),
        _                              => new OllamaBackend(row.BaseUrl)
    };

    /// <summary>
    /// Classifies whether a configured backend points to a remote commercial cloud API
    /// (OpenAI, Anthropic, Gemini, Azure, OpenRouter, Groq, etc.) vs local / LAN / Mesh VPN self-hosted hardware.
    /// Used by SmartAutoRouter so paid cloud APIs are never mistaken for local-first engines.
    /// </summary>
    public static bool IsCloudBackend(string? backendType, string? baseUrl)
    {
        var t = (backendType ?? "").Trim().ToLowerInvariant();
        if (t is "openai" or "anthropic" or "gemini" or "gemini_oauth" or "azure" or "azure_openai")
            return true;
        if (t is "haven_cpp" or "haven" or "ollama" or "grid_worker" or "haven_auto")
            return false;

        if (string.IsNullOrWhiteSpace(baseUrl) || !Uri.TryCreate(baseUrl.Trim(), UriKind.Absolute, out var uri))
            return false;

        var host = uri.Host.Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(host)) return false;

        if (host is "localhost" or "127.0.0.1" or "::1" or "0.0.0.0" ||
            host.EndsWith(".local", StringComparison.Ordinal) ||
            host.EndsWith(".lan", StringComparison.Ordinal) ||
            host.EndsWith(".home", StringComparison.Ordinal) ||
            host.EndsWith(".internal", StringComparison.Ordinal) ||
            host.EndsWith(".ts.net", StringComparison.Ordinal) ||
            host.EndsWith(".netbird.cloud", StringComparison.Ordinal) ||
            !host.Contains('.'))
            return false;

        if (System.Net.IPAddress.TryParse(host, out var ip))
        {
            if (System.Net.IPAddress.IsLoopback(ip)) return false;
            var b = ip.GetAddressBytes();
            if (b.Length == 4)
            {
                if (b[0] == 10) return false;                                     // RFC1918 10.0.0.0/8
                if (b[0] == 172 && b[1] >= 16 && b[1] <= 31) return false;        // RFC1918 172.16.0.0/12
                if (b[0] == 192 && b[1] == 168) return false;                     // RFC1918 192.168.0.0/16
                if (b[0] == 169 && b[1] == 254) return false;                     // Link-local
                if (b[0] == 100 && b[1] >= 64 && b[1] <= 127) return false;       // CGNAT / Tailscale / NetBird Mesh
            }
            else if (b.Length == 16)
            {
                if ((b[0] & 0xFE) == 0xFC) return false;                          // IPv6 ULA fc00::/7
                if (b[0] == 0xFE && (b[1] & 0xC0) == 0x80) return false;          // IPv6 link-local fe80::/10
            }
        }

        return true;
    }

    private static readonly System.Text.RegularExpressions.Regex SplitShardRegex = new(
        @"-(\d{5})-of-(\d{5})(?:\.gguf)?$",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Compiled);

    private static readonly System.Text.RegularExpressions.Regex FusedMultimodalLlmRegex = new(
        @"(?:e?\d+(?:\.\d+)?b).*(?:iq[2-4]|q[2-8]|turbo|nano|ultra).*mmproj",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Compiled);

    /// <summary>
    /// Filters out auxiliary GGUF weights and non-chat cloud utility models:
    /// standalone multimodal vision projectors (mmproj-*, *-mmproj-bf16/f16 without baked LLM quants),
    /// importance matrices (*imatrix*), trailing multi-part split shards (*-00002-of-00002),
    /// and non-chat cloud endpoints (whisper, tts, dall-e, gpt-image, text-embedding, moderation, sora).
    /// Preserves fused LLM+SigLIP chat models such as gemma4.5-e4b-iq4xs-mmproj.
    /// </summary>
    public static bool IsNonChatHelperModel(string? modelName)
    {
        if (string.IsNullOrWhiteSpace(modelName)) return true;
        var s = modelName.Trim();
        var lower = s.ToLowerInvariant();
        if (lower.Contains("imatrix", StringComparison.Ordinal))
            return true;

        if (lower.StartsWith("whisper-", StringComparison.Ordinal) ||
            lower.StartsWith("tts-", StringComparison.Ordinal) ||
            lower.StartsWith("dall-e", StringComparison.Ordinal) ||
            lower.StartsWith("gpt-image", StringComparison.Ordinal) ||
            lower.StartsWith("text-embedding", StringComparison.Ordinal) ||
            lower.StartsWith("omni-moderation", StringComparison.Ordinal) ||
            lower.StartsWith("text-moderation", StringComparison.Ordinal) ||
            lower.StartsWith("babbage-", StringComparison.Ordinal) ||
            lower.StartsWith("davinci-", StringComparison.Ordinal) ||
            lower.StartsWith("sora-", StringComparison.Ordinal) ||
            lower.Contains("-transcribe", StringComparison.Ordinal) ||
            lower.Contains("-tts", StringComparison.Ordinal))
            return true;

        if (lower.Contains("mmproj", StringComparison.Ordinal))
        {
            // Keep fused LLM+Vision GGUFs (e.g. gemma4.5-e4b-iq4xs-mmproj, gemma4-26b-iq4xs-mmproj)
            if (lower.StartsWith("mmproj", StringComparison.Ordinal) || !FusedMultimodalLlmRegex.IsMatch(s))
                return true;
        }

        var m = SplitShardRegex.Match(s);
        if (m.Success && int.TryParse(m.Groups[1].Value, out var shardIdx) && shardIdx > 1)
            return true;

        return false;
    }

    public static string MakeModelId(int backendId, string modelName) => $"{backendId}:{modelName}";

    public static (int? backendId, string modelName) ParseModelId(string modelId)
    {
        var idx = modelId.IndexOf(':');
        if (idx > 0 && int.TryParse(modelId[..idx], out var id))
            return (id, modelId[(idx + 1)..]);
        return (null, modelId);
    }

    public async Task<List<ModelDescriptor>> ListAllModels(int perBackendTimeoutMs = 4000, bool wakeAgy = true, CancellationToken ct = default)
    {
        var cache = await EnsureLoadedAsync();
        var results = new List<ModelDescriptor>();

        if (cache.Count > 0)
        {
            var tasks = cache.Select(async entry =>
            {
                var (row, instance) = entry;
                try
                {
                    using var perCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    perCts.CancelAfter(perBackendTimeoutMs);
                    var names = await instance.ListModels(perCts.Token);
                    var activeModel = instance is OpenAiCompatBackend oai ? oai.ActiveModel : null;
                    var isCloud = IsCloudBackend(row.Type, row.BaseUrl);
                    return names
                        .Where(n => !IsNonChatHelperModel(n))
                        .Select(n => new ModelDescriptor(
                            MakeModelId(row.Id, n),
                            n,
                            row.Id,
                            row.Name,
                            row.Type,
                            IsActive: !string.IsNullOrEmpty(activeModel) && string.Equals(activeModel, n, StringComparison.OrdinalIgnoreCase),
                            IsCloud: isCloud)).ToList();
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    Console.Error.WriteLine($"[backends] timed out ({perBackendTimeoutMs}ms) listing from '{row.Name}' ({row.BaseUrl})");
                    return new List<ModelDescriptor>();
                }
                catch (Exception ex)
                {
                    Console.Error.WriteLine($"[backends] failed to list from '{row.Name}': {ex.Message}");
                    return new List<ModelDescriptor>();
                }
            }).ToList();

            var perBackend = await Task.WhenAll(tasks);
            results.AddRange(perBackend.SelectMany(x => x));
        }

        int localCount = results.Count(m => !m.IsCloud);
        int cloudCount = results.Count(m => m.IsCloud);

        bool agyAvailable = false;
        // Wake AGY on demand when UI/clients request models, and append grouped base models when signed in
        if (_agy?.IsActive == true)
        {
            if (wakeAgy)
                _agy.NotifyActivity("list_models");
            if (_agy.CanServeModels)
            {
                var agyGroups = _agy.GetModelGroupsSnapshot();
                agyAvailable = agyGroups.Count > 0;
                foreach (var g in agyGroups)
                {
                    results.Add(new ModelDescriptor(
                        Id: AgyCliSubsystem.ModelPrefix + g.Id,
                        Name: $"⚡ {g.Label}",
                        BackendId: AgyCliSubsystem.VirtualBackendId,
                        BackendName: "Antigravity CLI (AGY)",
                        BackendType: "agy_cli",
                        Efforts: g.Efforts.Count > 0 ? g.Efforts : null));
                }
            }
        }

        int gridCount = 0;
        // Append live models advertised by connected Compute Grid workers
        foreach (var w in _grid.ActiveWorkers)
        {
            if (w.WebSocket.State != System.Net.WebSockets.WebSocketState.Open) continue;
            var wModels = w.Models.Count > 0 ? w.Models : ["default"];
            var gpuTag = w.Hardware.HasCuda
                ? (w.Hardware.GpuVramGb > 0 ? $" · {w.Hardware.GpuVramGb:F0}GB GPU" : " · CUDA")
                : "";
            foreach (var wm in wModels)
            {
                gridCount++;
                results.Add(new ModelDescriptor(
                    Id: $"{GridModelPrefix}{w.Id}/{wm}",
                    Name: $"🌐 {wm} ({w.Name}{gpuTag})",
                    BackendId: GridVirtualBackendId,
                    BackendName: $"Compute Grid · {w.Name}",
                    BackendType: "grid_worker"));
            }
        }

        // Prepend virtual Smart Auto-Router ("auto") only when multiple tiers or models exist to route across
        bool autoEnabled = _config?.GetValue("AutoRouter:Enabled", true) ?? true;
        var (exposeAuto, autoLabel) = SmartAutoRouter.DescribeAutoMode(localCount, gridCount, agyAvailable, autoEnabled, cloudCount);
        if (exposeAuto)
        {
            results.Insert(0, new ModelDescriptor(
                Id: SmartAutoRouter.AutoModelId,
                Name: autoLabel,
                BackendId: SmartAutoRouter.VirtualBackendId,
                BackendName: "Smart Router",
                BackendType: "haven_auto"));
        }

        return results;
    }

    /// <summary>
    /// Lists only locally configured AI backend models (excluding Grid workers and AGY)
    /// so a Grid worker can advertise its real hosted models to its Master without recursion.
    /// </summary>
    public async Task<List<string>> ListLocalModelsForGridAsync(int perBackendTimeoutMs = 2500, CancellationToken ct = default)
    {
        var cache = await EnsureLoadedAsync();
        if (cache.Count == 0) return [];

        var tasks = cache.Select(async entry =>
        {
            try
            {
                using var perCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                perCts.CancelAfter(perBackendTimeoutMs);
                return await entry.Instance.ListModels(perCts.Token);
            }
            catch { return new List<string>(); }
        }).ToList();

        var all = await Task.WhenAll(tasks);
        return all.SelectMany(x => x)
            .Where(m => !string.IsNullOrWhiteSpace(m) && !IsNonChatHelperModel(m))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>
    /// Resolves a model strictly against local configured backends (never recursing into Compute Grid).
    /// Used by GridWorkerService when executing inference jobs sent by the Master.
    /// </summary>
    public async Task<(IAiBackend backend, string modelName)> ResolveLocalOnlyAsync(string modelId, CancellationToken ct = default)
    {
        var cache = await EnsureLoadedAsync();
        if (cache.Count == 0)
            throw new InvalidOperationException("No local AI backends are configured on this worker node.");

        var isDefault = string.IsNullOrWhiteSpace(modelId) ||
                        modelId.Equals("default", StringComparison.OrdinalIgnoreCase);

        if (!isDefault)
        {
            var (backendId, parsedName) = ParseModelId(modelId);
            if (backendId.HasValue)
            {
                var byId = cache.FirstOrDefault(e => e.Row.Id == backendId.Value);
                if (byId != default) return (byId.Instance, parsedName);
            }

            foreach (var entry in cache)
            {
                try
                {
                    using var perCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    perCts.CancelAfter(2500);
                    var models = await entry.Instance.ListModels(perCts.Token);
                    var exact = models.FirstOrDefault(m => m.Equals(parsedName, StringComparison.OrdinalIgnoreCase));
                    if (exact != null) return (entry.Instance, exact);
                }
                catch { }
            }
            return (cache[0].Instance, parsedName);
        }

        // Pick first model advertised by the first responsive local backend
        foreach (var entry in cache)
        {
            try
            {
                using var perCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                perCts.CancelAfter(2500);
                var models = await entry.Instance.ListModels(perCts.Token);
                if (models.Count > 0) return (entry.Instance, models[0]);
            }
            catch { }
        }

        return (cache[0].Instance, "default");
    }

    public async Task<(IAiBackend backend, string modelName)> Resolve(string modelId, CancellationToken ct = default)
    {
        if (IsAgyModel(modelId))
        {
            if (_agy?.IsActive != true)
                throw new InvalidOperationException("Antigravity CLI (agy) subsystem is not active on this server.");
            _agy.NotifyActivity("backend_resolve");
            return (_agy.Backend, AgyCliSubsystem.StripPrefix(modelId));
        }

        // Direct Compute Grid target: grid:<workerId>/<modelName>
        if (TryParseGridModel(modelId, out var targetWorkerId, out var gridModelName))
        {
            var targetWorker = _grid.GetWorkerById(targetWorkerId) ?? _grid.GetOptimalWorker(gridModelName);
            if (targetWorker == null)
                throw new InvalidOperationException($"Compute Grid worker for '{modelId}' is offline.");
            Console.WriteLine($"[grid-router] Routing '{gridModelName}' to Compute Grid worker '{targetWorker.Name}'.");
            return (new GridWorkerBackend(_grid, targetWorker), gridModelName);
        }

        if (string.IsNullOrEmpty(modelId) || modelId.Equals("default", StringComparison.OrdinalIgnoreCase))
        {
            var optimalWorker = _grid.GetOptimalWorker();
            if (optimalWorker != null)
            {
                Console.WriteLine($"[grid-router] Offloading default inference request to worker node '{optimalWorker.Name}' ({optimalWorker.Id[..Math.Min(4, optimalWorker.Id.Length)]}).");
                return (new GridWorkerBackend(_grid, optimalWorker), "default");
            }
        }

        var cache = await EnsureLoadedAsync();
        var (backendId, modelName) = ParseModelId(modelId);

        if (backendId.HasValue)
        {
            var entry = cache.FirstOrDefault(e => e.Row.Id == backendId.Value);
            if (entry != default) return (entry.Instance, modelName);
        }

        // Dynamically find if any local backend explicitly supports/advertises this modelName (parallel with timeout)
        if (!string.IsNullOrEmpty(modelId) && cache.Count > 0)
        {
            var probeTasks = cache.Select(async entry =>
            {
                try
                {
                    using var perCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    perCts.CancelAfter(3000);
                    var models = await entry.Instance.ListModels(perCts.Token);
                    if (models.Any(m => string.Equals(m, modelId, StringComparison.OrdinalIgnoreCase)))
                        return ((IAiBackend?)entry.Instance, (string?)modelId);
                }
                catch { /* Ignore unreachable/non-responsive backends */ }
                return ((IAiBackend?)null, (string?)null);
            }).ToList();

            var matches = await Task.WhenAll(probeTasks);
            var hit = matches.FirstOrDefault(m => m.Item1 != null);
            if (hit.Item1 != null)
                return (hit.Item1, hit.Item2!);
        }

        // If no local backend hosts this exact model, check if a Compute Grid worker advertises it
        var gridMatch = _grid.GetOptimalWorker(modelName);
        if (gridMatch != null)
        {
            Console.WriteLine($"[grid-router] Matched '{modelName}' on Compute Grid worker '{gridMatch.Name}'.");
            return (new GridWorkerBackend(_grid, gridMatch), modelName);
        }

        // Fallback: first available configured backend
        if (cache.Count > 0) return (cache[0].Instance, modelId);

        throw new InvalidOperationException(
            "No AI backends are configured. Add a backend via the admin panel (/admin/backends).");
    }

    public virtual async IAsyncEnumerable<string> StreamChat(
        string modelId, List<ChatMessage> messages,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        var (backend, modelName) = await Resolve(modelId, ct);
        await foreach (var token in backend.StreamChat(modelName, messages, ct).WithCancellation(ct))
            yield return token;
    }
}

public class GridWorkerBackend : IAiBackend
{
    private readonly GridManager _grid;
    private readonly ConnectedWorker _worker;

    public GridWorkerBackend(GridManager grid, ConnectedWorker worker)
    {
        _grid = grid;
        _worker = worker;
    }

    public Task<List<string>> ListModels(CancellationToken ct = default)
    {
        return Task.FromResult(new List<string> { "default" });
    }

    public IAsyncEnumerable<string> StreamChat(string model, List<ChatMessage> messages, CancellationToken ct = default)
    {
        return _grid.StreamRemoteChatAsync(_worker, model, messages, ct);
    }

    public Task<JsonElement> ChatWithTools(string model, List<ChatMessage> messages, JsonElement tools, CancellationToken ct = default)
    {
        return _grid.ChatWithToolsRemoteAsync(_worker, model, messages, tools, ct);
    }
}
