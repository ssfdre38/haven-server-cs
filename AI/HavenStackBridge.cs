using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace AshServer.AI;

/// <summary>
/// Clean HTTP client bridging haven-server-cs to the bare-metal ISO C++20
/// haven-diffusion runtime (haven-diff-server).
/// </summary>
public class HavenDiffusionService
{
    private readonly HardwareProfiler _profiler;
    private readonly IConfiguration _config;
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromMinutes(10) };
    private static readonly HttpClient QuickHttp = new() { Timeout = TimeSpan.FromSeconds(4) };

    public HavenDiffusionService(HardwareProfiler profiler, IConfiguration config)
    {
        _profiler = profiler;
        _config = config;
    }

    public string BaseUrl => _profiler.ActiveDiffusionUrl.TrimEnd('/');

    public async Task<JsonElement?> GetHealthAsync(CancellationToken ct = default)
    {
        try
        {
            using var resp = await QuickHttp.GetAsync($"{BaseUrl}/health", ct);
            if (!resp.IsSuccessStatusCode) return null;
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
            return doc.RootElement.Clone();
        }
        catch
        {
            return null;
        }
    }

    public async Task<List<string>> ListModelsAsync(CancellationToken ct = default)
    {
        try
        {
            using var resp = await QuickHttp.GetAsync($"{BaseUrl}/api/models", ct);
            if (!resp.IsSuccessStatusCode) return new List<string>();
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
            if (doc.RootElement.TryGetProperty("models", out var arr) && arr.ValueKind == JsonValueKind.Array)
                return arr.EnumerateArray().Select(e => e.GetString() ?? "").Where(s => !string.IsNullOrWhiteSpace(s)).ToList();
        }
        catch { }
        return new List<string>();
    }

    public async Task<List<string>> ListLorasAsync(CancellationToken ct = default)
    {
        try
        {
            using var resp = await QuickHttp.GetAsync($"{BaseUrl}/api/loras", ct);
            if (!resp.IsSuccessStatusCode) return new List<string>();
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
            if (doc.RootElement.TryGetProperty("loras", out var arr) && arr.ValueKind == JsonValueKind.Array)
                return arr.EnumerateArray().Select(e => e.GetString() ?? "").Where(s => !string.IsNullOrWhiteSpace(s)).ToList();
        }
        catch { }
        return new List<string>();
    }

    public async Task<List<string>> ListGalleryAsync(CancellationToken ct = default)
    {
        try
        {
            using var resp = await QuickHttp.GetAsync($"{BaseUrl}/api/gallery", ct);
            if (!resp.IsSuccessStatusCode) return new List<string>();
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
            if (doc.RootElement.TryGetProperty("images", out var arr) && arr.ValueKind == JsonValueKind.Array)
                return arr.EnumerateArray().Select(e => e.GetString() ?? "").Where(s => !string.IsNullOrWhiteSpace(s)).ToList();
        }
        catch { }
        return new List<string>();
    }

    public async Task<(byte[]? Bytes, string ContentType)> GetGalleryImageAsync(string filename, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(filename) ||
            filename.Contains("..") ||
            filename.Contains('/') ||
            filename.Contains('\\'))
            return (null, "application/octet-stream");

        try
        {
            using var resp = await QuickHttp.GetAsync($"{BaseUrl}/gallery/{Uri.EscapeDataString(filename)}", ct);
            if (!resp.IsSuccessStatusCode) return (null, "application/octet-stream");
            var bytes = await resp.Content.ReadAsByteArrayAsync(ct);
            var ctHeader = resp.Content.Headers.ContentType?.MediaType ?? "image/png";
            return (bytes, ctHeader);
        }
        catch
        {
            return (null, "application/octet-stream");
        }
    }

    public async Task<(int StatusCode, string RawJson)> GenerateRawAsync(
        JsonElement requestBody,
        bool useNanoBanana = false,
        CancellationToken ct = default)
    {
        var endpoint = useNanoBanana ? "/v1/nb/generate" : "/v1/images/generations";
        using var content = new StringContent(requestBody.GetRawText(), Encoding.UTF8, "application/json");
        using var resp = await Http.PostAsync($"{BaseUrl}{endpoint}", content, ct);
        var body = await resp.Content.ReadAsStringAsync(ct);
        var status = (int)resp.StatusCode;
        if (status is >= 200 and < 300)
            body = RewriteGalleryUrlsForControlPlane(body);
        return (status, body);
    }

    /// <summary>
    /// Rewrites upstream "/gallery/<file>" paths from haven-diff-server into
    /// Control Plane proxied "/api/diffusion/gallery/<file>" URLs so clients
    /// talking only to haven-server-cs receive directly fetchable image links.
    /// </summary>
    private static string RewriteGalleryUrlsForControlPlane(string rawJson)
    {
        try
        {
            var node = System.Text.Json.Nodes.JsonNode.Parse(rawJson);
            if (node is System.Text.Json.Nodes.JsonObject root &&
                root["data"] is System.Text.Json.Nodes.JsonArray arr)
            {
                foreach (var item in arr)
                {
                    if (item is System.Text.Json.Nodes.JsonObject obj &&
                        obj["url"]?.GetValue<string>() is string u &&
                        u.StartsWith("/gallery/", StringComparison.Ordinal))
                    {
                        var fname = Path.GetFileName(u);
                        if (!string.IsNullOrWhiteSpace(fname))
                            obj["url"] = $"/api/diffusion/gallery/{Uri.EscapeDataString(fname)}";
                    }
                }
                return root.ToJsonString();
            }
        }
        catch { }
        return rawJson;
    }

    public async Task<(int StatusCode, string RawJson)> UpscaleRawAsync(JsonElement requestBody, CancellationToken ct = default)
    {
        using var content = new StringContent(requestBody.GetRawText(), Encoding.UTF8, "application/json");
        using var resp = await Http.PostAsync($"{BaseUrl}/api/upscale", content, ct);
        var body = await resp.Content.ReadAsStringAsync(ct);
        return ((int)resp.StatusCode, body);
    }

    /// <summary>
    /// Tool-friendly wrapper for AgentRunner / Discord / MCP calls.
    /// Avoids dumping megabytes of base64 into the LLM context window by returning
    /// the gallery proxy URL and generation metadata.
    /// </summary>
    public async Task<string> GenerateForAgentAsync(
        string prompt,
        string? negativePrompt = null,
        int width = 512,
        int height = 512,
        int steps = 8,
        string? model = null,
        string? lora = null,
        bool useAutoCap = false,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(prompt))
            return "Image generation failed: prompt is required.";

        var payload = new Dictionary<string, object>
        {
            ["prompt"] = prompt,
            ["width"] = Math.Clamp(width, 256, 1536),
            ["height"] = Math.Clamp(height, 256, 1536),
            ["steps"] = Math.Clamp(steps, 1, 60)
        };
        if (!string.IsNullOrWhiteSpace(negativePrompt)) payload["negative_prompt"] = negativePrompt;
        if (!string.IsNullOrWhiteSpace(model)) payload["model"] = model;
        if (!string.IsNullOrWhiteSpace(lora))
            payload["loras"] = new[] { new { name = lora, weight = 0.85 } };

        try
        {
            var json = JsonSerializer.Serialize(payload);
            using var docReq = JsonDocument.Parse(json);
            var (status, raw) = await GenerateRawAsync(docReq.RootElement, useAutoCap, ct);
            if (status < 200 || status >= 300)
                return $"Haven Diffusion error (HTTP {status}): {Truncate(raw, 400)}";

            using var doc = JsonDocument.Parse(raw);
            string? galleryUrl = null;
            if (doc.RootElement.TryGetProperty("data", out var data) &&
                data.ValueKind == JsonValueKind.Array &&
                data.GetArrayLength() > 0 &&
                data[0].TryGetProperty("url", out var urlEl))
            {
                var rel = urlEl.GetString() ?? "";
                var rawFname = Path.GetFileName(rel);
                var fname = !string.IsNullOrWhiteSpace(rawFname) ? Uri.UnescapeDataString(rawFname) : "";
                if (!string.IsNullOrWhiteSpace(fname))
                    galleryUrl = $"/api/diffusion/gallery/{Uri.EscapeDataString(fname)}";
            }

            return galleryUrl != null
                ? $"Image generated successfully via Haven Diffusion ({payload["width"]}x{payload["height"]}, {payload["steps"]} steps).\nPreview URL: {galleryUrl}\nMarkdown: ![Generated Image]({galleryUrl})"
                : $"Image generated successfully via Haven Diffusion ({payload["width"]}x{payload["height"]}).";
        }
        catch (Exception ex)
        {
            return $"Haven Diffusion unreachable at {BaseUrl}: {ex.Message}";
        }
    }

    private static string Truncate(string s, int max) => s.Length <= max ? s : s[..max] + "...";
}

/// <summary>
/// Clean HTTP client bridging haven-server-cs to haven-cpp's 64-bit Hierarchical
/// Memory Buffer (.hmb) API (/api/memories/*).
/// </summary>
public class HavenHmbService
{
    private readonly HardwareProfiler _profiler;
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(10) };
    private static readonly HttpClient LoadHttp = new() { Timeout = TimeSpan.FromMinutes(3) };

    public HavenHmbService(HardwareProfiler profiler)
    {
        _profiler = profiler;
    }

    public string BaseUrl => _profiler.ActiveLlmUrl.TrimEnd('/');

    private HttpRequestMessage CreateReq(HttpMethod method, string path, HttpContent? content = null)
    {
        var req = new HttpRequestMessage(method, $"{BaseUrl}{path}") { Content = content };
        if (!string.IsNullOrEmpty(_profiler.InternalApiKey))
            req.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", _profiler.InternalApiKey);
        return req;
    }

    public async Task<(int StatusCode, string RawJson)> LoadLlmModelAsync(string model, CancellationToken ct = default)
    {
        var payload = JsonSerializer.Serialize(new { model });
        using var req = CreateReq(HttpMethod.Post, "/v1/models/load", new StringContent(payload, Encoding.UTF8, "application/json"));
        using var resp = await LoadHttp.SendAsync(req, ct);
        return ((int)resp.StatusCode, await resp.Content.ReadAsStringAsync(ct));
    }

    public async Task<(int StatusCode, string RawJson)> RegisterModelDirectoryAsync(string directory, CancellationToken ct = default)
    {
        var payload = JsonSerializer.Serialize(new { directory });
        using var req = CreateReq(HttpMethod.Post, "/api/models/directory", new StringContent(payload, Encoding.UTF8, "application/json"));
        using var resp = await Http.SendAsync(req, ct);
        return ((int)resp.StatusCode, await resp.Content.ReadAsStringAsync(ct));
    }

    public async Task<JsonElement?> GetStatsAsync(CancellationToken ct = default)
    {
        try
        {
            using var req = CreateReq(HttpMethod.Get, "/api/memories/stats");
            using var resp = await Http.SendAsync(req, ct);
            if (!resp.IsSuccessStatusCode) return null;
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
            return doc.RootElement.Clone();
        }
        catch
        {
            return null;
        }
    }

    public async Task<(int StatusCode, string RawJson)> SearchRawAsync(string query, CancellationToken ct = default)
    {
        var q = Uri.EscapeDataString(query ?? "");
        using var req = CreateReq(HttpMethod.Get, $"/api/memories/search?q={q}");
        using var resp = await Http.SendAsync(req, ct);
        var body = await resp.Content.ReadAsStringAsync(ct);
        return ((int)resp.StatusCode, body);
    }

    public async Task<(int StatusCode, string RawJson)> SaveRawAsync(
        string concept,
        string content,
        string category = "EPISODIC",
        CancellationToken ct = default)
    {
        var payload = JsonSerializer.Serialize(new
        {
            concept = string.IsNullOrWhiteSpace(concept) ? "Memory Anchor" : concept.Trim(),
            content = content.Trim(),
            category = string.IsNullOrWhiteSpace(category) ? "EPISODIC" : category.Trim().ToUpperInvariant()
        });
        using var req = CreateReq(HttpMethod.Post, "/api/memories", new StringContent(payload, Encoding.UTF8, "application/json"));
        using var resp = await Http.SendAsync(req, ct);
        var body = await resp.Content.ReadAsStringAsync(ct);
        return ((int)resp.StatusCode, body);
    }

    public async Task<string> SearchForAgentAsync(string query, CancellationToken ct = default)
    {
        try
        {
            var (status, raw) = await SearchRawAsync(query, ct);
            if (status < 200 || status >= 300)
                return $"HMB memory recall failed (HTTP {status}).";

            using var doc = JsonDocument.Parse(raw);
            if (!doc.RootElement.TryGetProperty("matches", out var matches) ||
                matches.ValueKind != JsonValueKind.Array ||
                matches.GetArrayLength() == 0)
                return $"No matching memories found in the 64-bit HMB vault for \"{query}\".";

            var sb = new StringBuilder();
            sb.AppendLine($"64-bit HMB Vault Recall for \"{query}\":");
            int count = 0;
            foreach (var m in matches.EnumerateArray())
            {
                if (++count > 8) break;
                var cat = m.TryGetProperty("category", out var c) ? c.GetString() : "MEMORY";
                var concept = m.TryGetProperty("concept", out var cn) ? cn.GetString() : "Anchor";
                var text = m.TryGetProperty("content", out var ctEl) ? ctEl.GetString() : "";
                sb.AppendLine($"- [{cat}] {concept}: {text}");
            }
            return sb.ToString().TrimEnd();
        }
        catch (Exception ex)
        {
            return $"64-bit HMB vault unreachable at {BaseUrl}: {ex.Message}";
        }
    }

    private static readonly Regex RememberTagRegex = new(
        @"\[REMEMBER:\s*([^|\]]+)\|\s*([^|\]]+)\|\s*([^\]]+)\]",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>
    /// Fast, non-blocking HMB recall across Web UI, Android, WhatsApp, Discord, Slack, and Telegram.
    /// Caps lookup at 900ms so chat never stalls if haven-cpp is offline.
    /// </summary>
    public async Task<string?> BuildRecallPromptBlockAsync(string query, int maxMatches = 4, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(query)) return null;
        try
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
            linked.CancelAfter(TimeSpan.FromMilliseconds(900));

            var cleanQuery = query.Length > 200 ? query[..200] : query;
            var (status, raw) = await SearchRawAsync(cleanQuery, linked.Token);
            if (status < 200 || status >= 300) return null;

            using var doc = JsonDocument.Parse(raw);
            if (!doc.RootElement.TryGetProperty("matches", out var matches) ||
                matches.ValueKind != JsonValueKind.Array ||
                matches.GetArrayLength() == 0)
                return null;

            var sb = new StringBuilder();
            sb.AppendLine("[Shared 64-Bit HMB Companion Memory Recall]:");
            int added = 0;
            foreach (var m in matches.EnumerateArray())
            {
                if (added >= maxMatches) break;
                var cat = m.TryGetProperty("category", out var c) ? c.GetString() : "EPISODIC";
                var concept = m.TryGetProperty("concept", out var cn) ? cn.GetString() : "Anchor";
                var text = m.TryGetProperty("content", out var ctEl) ? ctEl.GetString() : "";
                if (!string.IsNullOrWhiteSpace(text))
                {
                    sb.AppendLine($"• [{cat}] {concept}: {text}");
                    added++;
                }
            }
            if (added == 0) return null;
            sb.AppendLine("[End Shared Memory Context — You may save important new long-term facts with [REMEMBER: CATEGORY | Title | Content]]");
            return sb.ToString().TrimEnd();
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Extracts and commits any [REMEMBER: Category | Title | Content] tags from an assistant reply
    /// into the shared 64-bit HMB vault so every channel remembers them.
    /// </summary>
    public async Task<(string CleanedText, int CommittedCount)> CommitRememberTagsAsync(string? reply, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(reply)) return (reply ?? "", 0);
        var matches = RememberTagRegex.Matches(reply);
        if (matches.Count == 0) return (reply, 0);

        int saved = 0;
        foreach (Match m in matches)
        {
            var cat = m.Groups[1].Value.Trim().ToUpperInvariant();
            var title = m.Groups[2].Value.Trim();
            var body = m.Groups[3].Value.Trim();
            if (string.IsNullOrWhiteSpace(body)) continue;
            if (cat is not ("CORE_IDENTITY" or "EPISODIC" or "SEMANTIC" or "EMOTIONAL"))
                cat = "EPISODIC";
            try
            {
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                cts.CancelAfter(TimeSpan.FromSeconds(3));
                var (status, _) = await SaveRawAsync(title, body, cat, cts.Token);
                if (status is >= 200 and < 300) saved++;
            }
            catch { }
        }

        var cleaned = RememberTagRegex.Replace(reply, "").Trim();
        return (cleaned, saved);
    }

    public async Task<string> SaveForAgentAsync(
        string concept,
        string content,
        string category = "EPISODIC",
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(content))
            return "Cannot save an empty memory anchor.";
        try
        {
            var (status, _) = await SaveRawAsync(concept, content, category, ct);
            return status is >= 200 and < 300
                ? $"Committed [{category.ToUpperInvariant()}] '{concept}' to the shared 64-bit HMB vault."
                : $"Failed to commit memory anchor (HTTP {status}).";
        }
        catch (Exception ex)
        {
            return $"64-bit HMB vault unreachable at {BaseUrl}: {ex.Message}";
        }
    }
}
