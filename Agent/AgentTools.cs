using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using AshServer.AI;
using AshServer.Auth;

namespace AshServer.Agent;

// ── Tool definitions ──────────────────────────────────────────────────────────

public static class AgentTools
{
    private static readonly HttpClient Http = SafeHttpClient.CreateClient(TimeSpan.FromSeconds(15), allowLoopback: false);

    public static readonly JsonElement ToolDefinitions = JsonSerializer.Deserialize<JsonElement>("""
        [
          {
            "type": "function",
            "function": {
              "name": "web_search",
              "description": "Search the web for current information. Returns a list of results with titles, URLs, and snippets.",
              "parameters": {
                "type": "object",
                "properties": {
                  "query": { "type": "string", "description": "The search query" }
                },
                "required": ["query"]
              }
            }
          },
          {
            "type": "function",
            "function": {
              "name": "fetch_url",
              "description": "Fetch and read the content of a URL. Returns the page text.",
              "parameters": {
                "type": "object",
                "properties": {
                  "url": { "type": "string", "description": "The URL to fetch" }
                },
                "required": ["url"]
              }
            }
          },
          {
            "type": "function",
            "function": {
              "name": "calculate",
              "description": "Evaluate a mathematical expression and return the result.",
              "parameters": {
                "type": "object",
                "properties": {
                  "expression": { "type": "string", "description": "Math expression to evaluate, e.g. '2 + 2 * 10'" }
                },
                "required": ["expression"]
              }
            }
          },
          {
            "type": "function",
            "function": {
              "name": "get_time",
              "description": "Get the current date and time.",
              "parameters": { "type": "object", "properties": {} }
            }
          }
        ]
        """);

    public static readonly JsonElement AdminLocalToolDefinitions = JsonSerializer.Deserialize<JsonElement>("""
        [
          {
            "type": "function",
            "function": {
              "name": "inspect_gguf",
              "description": "Inspect a local GGUF model file's binary header, architecture, custom math/RoPE/SWA/KV metadata, tensor quantization mix, and optional side-by-side comparison with a second GGUF file.",
              "parameters": {
                "type": "object",
                "properties": {
                  "path": { "type": "string", "description": "Full path or filename of the .gguf file (e.g. C:\\Users\\admin\\gemma4-turbo-family\\gemma4.5-e4b-iq4xs-mmproj.gguf)" },
                  "compare_with": { "type": "string", "description": "Optional second .gguf path or filename to diff metadata and quantization mix against" }
                },
                "required": ["path"]
              }
            }
          },
          {
            "type": "function",
            "function": {
              "name": "read_local_file",
              "description": "Read a local text, source code, markdown, or configuration file from this host machine. For binary .gguf models, automatically delegates to inspect_gguf.",
              "parameters": {
                "type": "object",
                "properties": {
                  "path": { "type": "string", "description": "Full path to the local file to read" },
                  "start_line": { "type": "integer", "description": "Optional 1-indexed start line (default 1)" },
                  "max_lines": { "type": "integer", "description": "Optional max lines to return (default 150, max 300)" }
                },
                "required": ["path"]
              }
            }
          },
          {
            "type": "function",
            "function": {
              "name": "list_local_dir",
              "description": "List files and folders inside a local directory on this host machine with sizes and timestamps.",
              "parameters": {
                "type": "object",
                "properties": {
                  "path": { "type": "string", "description": "Directory path on this machine (e.g. C:\\Users\\admin\\gemma4-turbo-family)" },
                  "pattern": { "type": "string", "description": "Optional wildcard filter such as '*.gguf' or '*.cs' (default '*')" }
                },
                "required": ["path"]
              }
            }
          }
        ]
        """);

    private static readonly HashSet<string> BuiltinToolNames =
        ["web_search", "fetch_url", "calculate", "get_time", "inspect_gguf", "read_local_file", "list_local_dir"];

    private static readonly HashSet<string> AdminOnlyToolNames =
        ["inspect_gguf", "read_local_file", "list_local_dir"];

    public static bool IsBuiltinTool(string name) => BuiltinToolNames.Contains(name);
    public static bool IsAdminOnlyTool(string name) => AdminOnlyToolNames.Contains(name);

    public static async Task<string> Execute(string toolName, JsonElement args, CancellationToken ct = default, bool isAdmin = false)
    {
        if (IsAdminOnlyTool(toolName) && !isAdmin)
            return $"Tool '{toolName}' requires Administrator privileges.";

        return toolName switch
        {
            "web_search"      => await WebSearch(args.TryGetProperty("query", out var q) && q.ValueKind == JsonValueKind.String ? q.GetString()! : "", ct),
            "fetch_url"       => await FetchUrl(args.TryGetProperty("url", out var u) && u.ValueKind == JsonValueKind.String ? u.GetString()! : "", ct),
            "calculate"       => Calculate(args.TryGetProperty("expression", out var e) && e.ValueKind == JsonValueKind.String ? e.GetString()! : ""),
            "get_time"        => GetTime(),
            "inspect_gguf"    => InspectGgufTool(args),
            "read_local_file" => ReadLocalFileTool(args),
            "list_local_dir"  => ListLocalDirTool(args),
            _                 => $"Unknown tool: {toolName}"
        };
    }

    private static string InspectGgufTool(JsonElement args)
    {
        var path = args.TryGetProperty("path", out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() ?? "" : "";
        var compareWith = args.TryGetProperty("compare_with", out var cw) && cw.ValueKind == JsonValueKind.String ? cw.GetString() : null;
        if (string.IsNullOrWhiteSpace(path)) return "Missing required 'path' argument.";
        try
        {
            if (!string.IsNullOrWhiteSpace(compareWith))
                return GgufInspector.CompareFiles(path, compareWith);
            return GgufInspector.FormatDetailedReport(path);
        }
        catch (Exception ex)
        {
            return $"Failed to inspect GGUF '{path}': {ex.Message}";
        }
    }

    private static string ReadLocalFileTool(JsonElement args)
    {
        var rawPath = args.TryGetProperty("path", out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() ?? "" : "";
        if (string.IsNullOrWhiteSpace(rawPath)) return "Missing required 'path' argument.";

        var cleaned = rawPath.Trim().Trim('"');
        if (cleaned.EndsWith(".gguf", StringComparison.OrdinalIgnoreCase))
        {
            try { return GgufInspector.FormatDetailedReport(cleaned); }
            catch (Exception ex) { return $"Failed to inspect GGUF '{cleaned}': {ex.Message}"; }
        }

        try
        {
            var fullPath = Path.GetFullPath(cleaned);
            if (!File.Exists(fullPath)) return $"File not found: {fullPath}";

            var startLine = args.TryGetProperty("start_line", out var sl) && sl.ValueKind == JsonValueKind.Number ? Math.Max(1, sl.GetInt32()) : 1;
            var maxLines = args.TryGetProperty("max_lines", out var ml) && ml.ValueKind == JsonValueKind.Number ? Math.Clamp(ml.GetInt32(), 1, 300) : 150;

            var fi = new FileInfo(fullPath);
            using var fs = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var probe = new byte[Math.Min(512, (int)Math.Min(fs.Length, 512))];
            var probeRead = fs.Read(probe, 0, probe.Length);
            if (probeRead >= 4 && probe[0] == 'G' && probe[1] == 'G' && probe[2] == 'U' && probe[3] == 'F')
                return GgufInspector.FormatDetailedReport(fullPath);
            if (probe.Take(probeRead).Any(b => b == 0))
                return $"Binary file detected: {fullPath} ({fi.Length:N0} bytes). Cannot display raw binary bytes as text.";

            fs.Position = 0;
            using var sr = new StreamReader(fs, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            var sb = new StringBuilder();
            sb.AppendLine($"File: {fullPath} ({fi.Length:N0} bytes)");
            int lineNo = 0;
            int emitted = 0;
            const int maxChars = 14000;
            string? line;
            while ((line = sr.ReadLine()) != null)
            {
                lineNo++;
                if (lineNo < startLine) continue;
                if (emitted >= maxLines || sb.Length + line.Length > maxChars)
                {
                    sb.AppendLine($"[... truncated at line {lineNo}; pass start_line={lineNo} to continue ...]");
                    break;
                }
                sb.AppendLine($"{lineNo,5}: {line}");
                emitted++;
            }
            return sb.ToString().TrimEnd();
        }
        catch (Exception ex)
        {
            return $"Failed to read file '{rawPath}': {ex.Message}";
        }
    }

    private static string ListLocalDirTool(JsonElement args)
    {
        var rawPath = args.TryGetProperty("path", out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() ?? "" : "";
        var pattern = args.TryGetProperty("pattern", out var pat) && pat.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(pat.GetString())
            ? pat.GetString()!.Trim() : "*";
        if (string.IsNullOrWhiteSpace(rawPath)) return "Missing required 'path' argument.";

        try
        {
            var fullPath = Path.GetFullPath(rawPath.Trim().Trim('"'));
            if (!Directory.Exists(fullPath)) return $"Directory not found: {fullPath}";

            var sb = new StringBuilder();
            sb.AppendLine($"Directory: {fullPath} (filter: {pattern})");

            var dirs = Directory.GetDirectories(fullPath).OrderBy(d => d, StringComparer.OrdinalIgnoreCase).Take(40).ToList();
            foreach (var d in dirs)
                sb.AppendLine($"  [DIR]  {Path.GetFileName(d)}/");

            var files = Directory.GetFiles(fullPath, pattern).OrderBy(f => f, StringComparer.OrdinalIgnoreCase).Take(80).ToList();
            foreach (var f in files)
            {
                var fi = new FileInfo(f);
                var sizeStr = fi.Length >= 1024L * 1024 * 1024
                    ? $"{fi.Length / (1024.0 * 1024 * 1024):F2} GB"
                    : fi.Length >= 1024 * 1024
                        ? $"{fi.Length / (1024.0 * 1024):F1} MB"
                        : $"{fi.Length:N0} B";
                sb.AppendLine($"  [FILE] {fi.Name,-46} {sizeStr,10}  {fi.LastWriteTime:yyyy-MM-dd HH:mm}");
            }
            sb.AppendLine($"Total shown: {dirs.Count} dirs, {files.Count} files.");
            return sb.ToString().TrimEnd();
        }
        catch (Exception ex)
        {
            return $"Failed to list directory '{rawPath}': {ex.Message}";
        }
    }

    private static async Task<string> WebSearch(string query, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(query)) return "No query provided.";
        try
        {
            var url = new Uri($"https://lite.duckduckgo.com/lite/?q={Uri.EscapeDataString(query)}");
            using var resp = await SafeHttpClient.SendFollowingSafeRedirectsAsync(Http, url, target =>
            {
                var req = new HttpRequestMessage(HttpMethod.Get, target);
                req.Headers.Add("User-Agent", "Mozilla/5.0 (compatible; HavenServer/2.1)");
                return req;
            }, allowLoopback: false, maxRedirects: 2, ct: ct);
            var html = await resp.Content.ReadAsStringAsync(ct);

            // Extract result links and snippets via regex
            var links = Regex.Matches(html, @"<a[^>]+class=""result-link""[^>]*href=""([^""]+)""[^>]*>([^<]+)</a>");
            var snippets = Regex.Matches(html, @"<td[^>]+class=""result-snippet""[^>]*>(.*?)</td>", RegexOptions.Singleline);

            var results = new List<string>();
            for (int i = 0; i < Math.Min(links.Count, 5); i++)
            {
                var href = links[i].Groups[1].Value;
                var title = Regex.Replace(links[i].Groups[2].Value, "<[^>]+>", "").Trim();
                var snippet = i < snippets.Count
                    ? Regex.Replace(snippets[i].Groups[1].Value, "<[^>]+>", "").Trim()
                    : "";
                results.Add($"[{i + 1}] {title}\n    URL: {href}\n    {snippet}");
            }

            return results.Count > 0
                ? $"Search results for \"{query}\":\n\n" + string.Join("\n\n", results)
                : $"No results found for \"{query}\"";
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            return $"Search failed: {ex.Message}";
        }
    }

    public static async Task<string> FetchUrl(string url, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(url)) return "No URL provided.";
        var (allowed, uri, reason) = await SafeHttpClient.ValidateUrlAsync(url, allowLoopback: false, ct);
        if (!allowed || uri == null)
            return $"Fetch blocked: {reason}";

        try
        {
            using var resp = await SafeHttpClient.SendFollowingSafeRedirectsAsync(Http, uri, target =>
            {
                var req = new HttpRequestMessage(HttpMethod.Get, target);
                req.Headers.Add("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/120.0.0.0 Safari/537.36");
                req.Headers.Add("Accept", "text/html,application/xhtml+xml,application/xml;q=0.9,*/*;q=0.8");
                return req;
            }, allowLoopback: false, maxRedirects: 3, ct: ct);

            var html = await resp.Content.ReadAsStringAsync(ct);

            // 1. Remove non-content blocks (scripts, styles, head, header, footer, nav)
            html = Regex.Replace(html, @"<(script|style|head|header|footer|nav)\b[^>]*>.*?</\1>", "", RegexOptions.Singleline | RegexOptions.IgnoreCase);
            html = Regex.Replace(html, @"<!--.*?-->", "", RegexOptions.Singleline); // comments

            // 2. Convert structural elements to Markdown
            html = Regex.Replace(html, @"<h1\b[^>]*>(.*?)</h1>", "\n# $1\n", RegexOptions.Singleline | RegexOptions.IgnoreCase);
            html = Regex.Replace(html, @"<h2\b[^>]*>(.*?)</h2>", "\n## $1\n", RegexOptions.Singleline | RegexOptions.IgnoreCase);
            html = Regex.Replace(html, @"<h3\b[^>]*>(.*?)</h3>", "\n### $1\n", RegexOptions.Singleline | RegexOptions.IgnoreCase);
            html = Regex.Replace(html, @"<p\b[^>]*>(.*?)</p>", "\n$1\n", RegexOptions.Singleline | RegexOptions.IgnoreCase);
            html = Regex.Replace(html, @"<li\b[^>]*>(.*?)</li>", "\n* $1", RegexOptions.Singleline | RegexOptions.IgnoreCase);
            
            // Convert links: <a href="url">text</a> -> [text](url)
            html = Regex.Replace(html, @"<a\b[^>]*href=""([^""]+)""[^>]*>(.*?)</a>", "[$2]($1)", RegexOptions.Singleline | RegexOptions.IgnoreCase);

            // 3. Strip remaining HTML tags
            var text = Regex.Replace(html, "<[^>]+>", " ");
            
            // 4. Decode HTML entities and clean whitespace
            text = System.Net.WebUtility.HtmlDecode(text);
            text = Regex.Replace(text, @"[ \t]+", " "); // collapse horizontal spaces
            text = Regex.Replace(text, @"\r\n|\n|\r", "\n"); // normalize newlines
            text = Regex.Replace(text, @"\n{3,}", "\n\n"); // collapse multiple newlines
            text = text.Trim();

            // Return up to 6000 characters for more context, with a truncation note
            return text.Length > 6000 ? text[..6000] + "\n\n[Content truncated for length...]" : text;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            return $"Fetch failed: {ex.Message}";
        }
    }

    private static string Calculate(string expression)
    {
        if (string.IsNullOrWhiteSpace(expression)) return "No expression provided.";
        try
        {
            // Only allow safe math characters
            if (!Regex.IsMatch(expression, @"^[\d\s\+\-\*\/\.\(\)\%\^]+$"))
                return "Expression contains invalid characters.";
            using var dt = new System.Data.DataTable();
            var result = dt.Compute(expression, null);
            return $"{expression} = {result}";
        }
        catch (Exception ex)
        {
            return $"Calculation failed: {ex.Message}";
        }
    }

    private static string GetTime() =>
        $"Current date and time: {DateTime.Now:dddd, MMMM d, yyyy h:mm tt} (local)";
}
