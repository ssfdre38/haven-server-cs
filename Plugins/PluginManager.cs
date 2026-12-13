using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AshServer.Agent;
using AshServer.Auth;

namespace AshServer.Plugins;

public class PluginManager
{
    private readonly string _pluginsDir;
    private readonly bool _allowLocalhostHttp;
    private volatile List<PluginManifest> _plugins = [];
    private static readonly HttpClient HttpStrict = SafeHttpClient.CreateClient(TimeSpan.FromSeconds(30), allowLoopback: false);
    private static readonly HttpClient HttpWithLoopback = SafeHttpClient.CreateClient(TimeSpan.FromSeconds(30), allowLoopback: true);
    private static readonly JsonSerializerOptions Opts = new() { PropertyNameCaseInsensitive = true };

    public IReadOnlyList<PluginManifest> Plugins => _plugins;

    public int LoadedCount  => _plugins.Count;
    public int EnabledCount => _plugins.Count(p => p.Enabled);

    public PluginManager(IConfiguration config, IWebHostEnvironment env)
    {
        _pluginsDir = config["PluginsDir"] ?? Path.Combine(env.ContentRootPath, "plugins");
        _allowLocalhostHttp = config.GetValue("Plugins:AllowLocalhostHttp", false);
        Reload();
    }

    public void Reload()
    {
        var loaded = new List<PluginManifest>();

        // Pre-built zips ship "Plugins" (capital P); resolve the actual path with a
        // case-insensitive fallback so Linux case-sensitive filesystems work OOTB.
        var pluginsDir = _pluginsDir;
        if (!Directory.Exists(pluginsDir))
        {
            var parent = Path.GetDirectoryName(pluginsDir) ?? pluginsDir;
            var altCasing = Directory.Exists(parent)
                ? Directory.EnumerateDirectories(parent)
                    .FirstOrDefault(d => string.Equals(Path.GetFileName(d), "plugins",
                        StringComparison.OrdinalIgnoreCase))
                : null;

            if (altCasing != null)
            {
                Console.WriteLine($"[plugins] using directory with alternate casing: {altCasing}");
                pluginsDir = altCasing;
            }
            else
            {
                _plugins = loaded;
                Console.WriteLine($"[plugins] directory not found: {pluginsDir}");
                return;
            }
        }

        foreach (var dir in Directory.GetDirectories(pluginsDir).OrderBy(d => d))
        {
            var manifestPath = Path.Combine(dir, "plugin.json");
            if (!File.Exists(manifestPath)) continue;
            try
            {
                var manifest = JsonSerializer.Deserialize<PluginManifest>(
                    File.ReadAllText(manifestPath), Opts);
                if (manifest != null)
                {
                    manifest.DirectoryPath = dir;
                    loaded.Add(manifest);
                }
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[plugins] failed to load '{Path.GetFileName(dir)}': {ex.Message}");
            }
        }

        _plugins = loaded;
        Console.WriteLine($"[plugins] loaded {loaded.Count} plugin(s) ({loaded.Count(p => p.Enabled)} enabled)");
    }

    /// <summary>Returns all plugin tools merged into a JsonElement array (for ChatWithTools).</summary>
    public JsonElement GetToolDefinitions()
    {
        var snapshot = _plugins;
        var tools = new List<object>();
        foreach (var plugin in snapshot.Where(p => p.Enabled && !p.Builtin))
        {
            foreach (var tool in plugin.Tools.Where(t => !string.Equals(t.Handler.Type, "builtin", StringComparison.OrdinalIgnoreCase)))
            {
                tools.Add(new
                {
                    type = "function",
                    function = new
                    {
                        name        = tool.Name,
                        description = tool.Description,
                        parameters  = tool.Parameters.ValueKind != JsonValueKind.Undefined
                            ? tool.Parameters
                            : JsonSerializer.Deserialize<JsonElement>("""{"type":"object","properties":{}}""")
                    }
                });
            }
        }
        return JsonSerializer.Deserialize<JsonElement>(JsonSerializer.Serialize(tools));
    }

    public bool IsPluginTool(string toolName) =>
        _plugins.Any(p => p.Enabled && !p.Builtin &&
            p.Tools.Any(t => t.Name == toolName && !string.Equals(t.Handler.Type, "builtin", StringComparison.OrdinalIgnoreCase)));

    public async Task<string> ExecuteTool(string toolName, JsonElement args, CancellationToken ct = default)
    {
        var snapshot = _plugins;
        var match = snapshot
            .Where(p => p.Enabled)
            .SelectMany(p => p.Tools.Select(t => (Plugin: p, Tool: t)))
            .FirstOrDefault(x => x.Tool.Name == toolName);

        if (match == default)
        {
            if (AgentTools.IsBuiltinTool(toolName))
                return await AgentTools.Execute(toolName, args, ct);
            return $"Plugin tool '{toolName}' not found";
        }

        return match.Tool.Handler.Type.ToLowerInvariant() switch
        {
            "builtin" => await AgentTools.Execute(toolName, args, ct),
            "http"    => await ExecuteHttp(match.Tool, args, ct),
            "process" => await ExecuteProcess(match.Plugin, match.Tool, args, ct),
            _         => $"Unknown handler type: '{match.Tool.Handler.Type}'"
        };
    }

    private async Task<string> ExecuteHttp(PluginTool tool, JsonElement args, CancellationToken ct)
    {
        var (allowed, uri, reason) = await SafeHttpClient.ValidateUrlAsync(tool.Handler.Url, _allowLocalhostHttp, ct);
        if (!allowed || uri == null)
            return $"HTTP plugin tool '{tool.Name}' rejected: {reason}";

        try
        {
            var body = JsonSerializer.Serialize(new { tool = tool.Name, args });
            var client = _allowLocalhostHttp ? HttpWithLoopback : HttpStrict;
            using var resp = await SafeHttpClient.SendFollowingSafeRedirectsAsync(client, uri, target =>
                new HttpRequestMessage(HttpMethod.Post, target)
                {
                    Content = new StringContent(body, Encoding.UTF8, "application/json")
                }, allowLoopback: _allowLocalhostHttp, maxRedirects: 2, ct: ct);
            return await resp.Content.ReadAsStringAsync(ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) { return $"HTTP tool error: {ex.Message}"; }
    }

    private static async Task<string> ExecuteProcess(PluginManifest plugin, PluginTool tool, JsonElement args, CancellationToken ct)
    {
        Process? proc = null;
        try
        {
            // Security: command must be a relative path and must resolve inside the plugin directory.
            var command = tool.Handler.Command;
            if (string.IsNullOrWhiteSpace(command) || Path.IsPathRooted(command))
                return $"Plugin tool '{tool.Name}' rejected: command must be a relative path, not absolute.";

            var rootDir = Path.GetFullPath(plugin.DirectoryPath);
            var resolvedCommand = Path.GetFullPath(Path.Combine(rootDir, command));
            var pathCmp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            if (!resolvedCommand.StartsWith(rootDir + Path.DirectorySeparatorChar, pathCmp) &&
                !resolvedCommand.Equals(rootDir, pathCmp))
                return $"Plugin tool '{tool.Name}' rejected: command path escapes plugin directory.";

            if (!File.Exists(resolvedCommand))
                return $"Plugin tool '{tool.Name}' error: executable not found at '{resolvedCommand}'.";

            var psi = new ProcessStartInfo(resolvedCommand)
            {
                WorkingDirectory       = plugin.DirectoryPath,
                RedirectStandardInput  = true,
                RedirectStandardOutput = true,
                RedirectStandardError  = true,
                UseShellExecute        = false,
                CreateNoWindow         = true
            };
            foreach (var arg in tool.Handler.Args)
                psi.ArgumentList.Add(arg);

            proc = Process.Start(psi) ?? throw new Exception("Failed to start process");
            proc.ErrorDataReceived += (sender, e) =>
            {
                if (!string.IsNullOrEmpty(e.Data))
                    Console.Error.WriteLine($"[plugin-process-stderr:{tool.Name}] {e.Data}");
            };
            proc.BeginErrorReadLine();

            // Inject "_tool" so Python/Node/C# SDK process plugins can dispatch multi-tool manifests
            string stdinPayload;
            if (args.ValueKind == JsonValueKind.Object)
            {
                var obj = JsonNode.Parse(args.GetRawText())?.AsObject() ?? new JsonObject();
                obj["_tool"] = tool.Name;
                stdinPayload = obj.ToJsonString();
            }
            else
            {
                stdinPayload = JsonSerializer.Serialize(new { _tool = tool.Name, args });
            }

            await proc.StandardInput.WriteAsync(stdinPayload);
            proc.StandardInput.Close();

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(30));
            var output = await proc.StandardOutput.ReadToEndAsync(cts.Token);
            await proc.WaitForExitAsync(cts.Token);

            return string.IsNullOrWhiteSpace(output) ? "Process returned no output" : output.Trim();
        }
        catch (OperationCanceledException)
        {
            try { if (proc is { HasExited: false }) proc.Kill(entireProcessTree: true); } catch { }
            if (ct.IsCancellationRequested) throw;
            return $"Process tool '{tool.Name}' timed out after 30s.";
        }
        catch (Exception ex)
        {
            try { if (proc is { HasExited: false }) proc.Kill(entireProcessTree: true); } catch { }
            return $"Process tool error: {ex.Message}";
        }
        finally
        {
            proc?.Dispose();
        }
    }

    public void SetEnabled(string pluginId, bool enabled)
    {
        var plugin = _plugins.FirstOrDefault(p => p.Id == pluginId);
        if (plugin == null) return;
        if (plugin.Builtin) return; // built-in plugins cannot be toggled externally

        plugin.Enabled = enabled;

        // Persist to manifest
        var manifestPath = Path.Combine(plugin.DirectoryPath, "plugin.json");
        try
        {
            var raw = File.ReadAllText(manifestPath);
            using var doc = JsonDocument.Parse(raw);
            var dict = doc.RootElement.EnumerateObject()
                .ToDictionary(p => p.Name, p => (object?)p.Value.Clone());
            dict["enabled"] = enabled;
            File.WriteAllText(manifestPath, JsonSerializer.Serialize(dict,
                new JsonSerializerOptions { WriteIndented = true }));
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[plugins] failed to persist enabled state for '{pluginId}': {ex.Message}");
        }
    }
}
