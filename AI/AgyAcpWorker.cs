using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;

namespace AshServer.AI;

public sealed record AgyPermissionOption(
    string OptionId,
    string Name,
    string Kind
);

public sealed record AgyPromptImage(string MimeType, string Base64Data)
{
    public static AgyPromptImage? ParseDataUrl(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var clean = raw.Trim();
        var mime = "image/png";

        var commaIdx = clean.IndexOf("base64,", StringComparison.OrdinalIgnoreCase);
        if (commaIdx >= 0)
        {
            var header = clean[..commaIdx].ToLowerInvariant();
            if (header.Contains("jpeg") || header.Contains("jpg")) mime = "image/jpeg";
            else if (header.Contains("webp")) mime = "image/webp";
            else if (header.Contains("gif")) mime = "image/gif";
            else if (header.Contains("png")) mime = "image/png";
            clean = clean[(commaIdx + 7)..].Trim();
        }
        else if (clean.StartsWith("/9j/", StringComparison.Ordinal)) mime = "image/jpeg";
        else if (clean.StartsWith("R0lGOD", StringComparison.Ordinal)) mime = "image/gif";
        else if (clean.StartsWith("UklGR", StringComparison.Ordinal)) mime = "image/webp";

        if (string.IsNullOrEmpty(clean)) return null;
        try
        {
            _ = Convert.FromBase64String(clean);
            return new AgyPromptImage(mime, clean);
        }
        catch
        {
            return null;
        }
    }

    public static List<AgyPromptImage> ParseAll(IEnumerable<string>? rawImages, int maxCount = 4)
    {
        var list = new List<AgyPromptImage>();
        if (rawImages == null) return list;
        foreach (var raw in rawImages)
        {
            if (list.Count >= maxCount) break;
            var parsed = ParseDataUrl(raw);
            if (parsed != null) list.Add(parsed);
        }
        return list;
    }
}

public sealed record AgyPermissionRequest(
    string ApprovalId,
    string ConversationId,
    int OwnerUserId,
    string ToolCallId,
    string ToolName,
    string Kind,
    string Title,
    string? Path,
    string? DiffOld,
    string? DiffNew,
    string? ArgsJson,
    List<AgyPermissionOption> Options,
    DateTimeOffset CreatedAtUtc
);

/// <summary>
/// Builds isolated, fine-grained Antigravity CLI settings.json policies for Haven Server CS.
/// Writes strictly to ~/.gemini/antigravity-cli/haven-policy/settings.json so Haven's policy
/// never overwrites or inherits unsafe overrides from the host user's personal CLI settings.
/// </summary>
public static class AgyPolicyBuilder
{
    public const string HavenCliDirName = "haven-policy";

    private static readonly Regex ValidRuleRegex = new(
        @"^(read_file|write_file|command|read_url|execute_url|download_url|mcp|unsandboxed)\(.+\)$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly string[] ProtectedRelativeFiles =
    [
        "config.json",
        "appsettings.json",
        "appsettings.Development.json",
        ".env",
        "haven_server.db",
        "haven_server.db-wal",
        "haven_server.db-shm",
        "haven_server_backup_*.db",
        "ash_server.db",
        "ash_server.db-wal",
        "ash_server.db-shm",
        "ash_server_backup_*.db",
        ".haven_master.key",
        "google_oauth.json",
        "google_oauth_tokens.json",
        "google_oauth_config.json",
        "google_client_secret.json",
        "client_secret.json"
    ];

    private static readonly HashSet<string> UnsafeAutoAllowCommandExecutables = new(StringComparer.OrdinalIgnoreCase)
    {
        "cmd", "cmd.exe", "powershell", "powershell.exe", "pwsh", "pwsh.exe",
        "sh", "bash", "zsh", "dash", "fish", "ksh",
        "python", "python3", "python.exe", "python3.exe", "py", "py.exe",
        "node", "node.exe", "deno", "bun", "perl", "ruby", "php",
        "wscript", "wscript.exe", "cscript", "cscript.exe", "mshta", "mshta.exe",
        "rundll32", "rundll32.exe", "regsvr32", "regsvr32.exe", "curl", "wget", "Invoke-Expression", "iex"
    };

    public static bool IsValidRule(string? rule) =>
        !string.IsNullOrWhiteSpace(rule) && ValidRuleRegex.IsMatch(rule.Trim());

    public static List<string> NormalizeRules(IEnumerable<string>? rules)
    {
        if (rules == null) return [];
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var clean = new List<string>();
        foreach (var r in rules)
        {
            var trimmed = r?.Trim() ?? "";
            if (IsValidRule(trimmed) && seen.Add(trimmed))
                clean.Add(trimmed);
        }
        return clean;
    }

    public static string NormalizeRulePath(string path) =>
        Path.GetFullPath(path).Replace('\\', '/');

    public static List<string> BuildHavenSelfProtectionDenyRules(IEnumerable<string>? extraProtectedRoots = null)
    {
        var roots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!string.IsNullOrWhiteSpace(AppContext.BaseDirectory))
            roots.Add(Path.GetFullPath(AppContext.BaseDirectory));
        try
        {
            var cwd = Directory.GetCurrentDirectory();
            if (!string.IsNullOrWhiteSpace(cwd))
                roots.Add(Path.GetFullPath(cwd));
        }
        catch { }

        if (extraProtectedRoots != null)
        {
            foreach (var r in extraProtectedRoots)
            {
                if (!string.IsNullOrWhiteSpace(r))
                {
                    try { roots.Add(Path.GetFullPath(r.Trim())); } catch { }
                }
            }
        }

        var rules = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var root in roots)
        {
            foreach (var rel in ProtectedRelativeFiles)
            {
                var full = NormalizeRulePath(Path.Combine(root, rel));
                var rRead = $"read_file({full})";
                var rWrite = $"write_file({full})";
                if (seen.Add(rRead)) rules.Add(rRead);
                if (seen.Add(rWrite)) rules.Add(rWrite);
            }
        }
        return rules;
    }

    public static string GetDefaultWorkspaceDir()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var fallback = string.IsNullOrWhiteSpace(home)
            ? Path.Combine(AppContext.BaseDirectory, "agy-workspace")
            : Path.Combine(home, "HavenSuite", "agy-workspace");
        try { Directory.CreateDirectory(fallback); } catch { }
        return fallback;
    }

    public static string GetPolicySettingsPath()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrWhiteSpace(home))
        {
            return Path.Combine(home, ".gemini", "antigravity-cli", HavenCliDirName, "settings.json");
        }
        return Path.Combine(AppContext.BaseDirectory, "data", HavenCliDirName, "settings.json");
    }

    public static string BuildPolicySettingsJson(
        string permissionMode,
        bool protectHavenFiles,
        IEnumerable<string>? allowRules = null,
        IEnumerable<string>? askRules = null,
        IEnumerable<string>? denyRules = null,
        IEnumerable<string>? extraProtectedRoots = null)
    {
        var mode = (permissionMode ?? "sandbox").Trim().ToLowerInvariant();
        string toolPermission;
        string agentMode;
        bool enableSandbox;
        bool allowNonWorkspace;
        var defaultAsk = new List<string>();

        switch (mode)
        {
            case "ask":
                toolPermission = "request-review";
                agentMode = "";
                enableSandbox = true;
                allowNonWorkspace = false;
                defaultAsk.Add("write_file(*)");
                defaultAsk.Add("command(*)");
                break;
            case "plan":
                toolPermission = "request-review";
                agentMode = "plan";
                enableSandbox = true;
                allowNonWorkspace = false;
                break;
            case "accept-edits":
                toolPermission = "request-review";
                agentMode = "accept-edits";
                enableSandbox = true;
                allowNonWorkspace = false;
                defaultAsk.Add("command(*)");
                break;
            case "auto":
                toolPermission = "proceed-in-sandbox";
                agentMode = "auto";
                enableSandbox = true;
                allowNonWorkspace = false;
                break;
            case "full":
                toolPermission = "always-proceed";
                agentMode = "auto";
                enableSandbox = false;
                allowNonWorkspace = true;
                break;
            case "sandbox":
            default:
                toolPermission = "proceed-in-sandbox";
                agentMode = "";
                enableSandbox = true;
                allowNonWorkspace = false;
                break;
        }

        var defaultAllow = AshServer.Mcp.HavenMcpServer.ReadOnlyToolNames
            .Select(t => $"mcp({AshServer.Mcp.HavenMcpServer.ServerName}/{t})")
            .ToList();

        var mergedAllow = NormalizeRules(defaultAllow.Concat(allowRules ?? []));
        var mergedAsk = NormalizeRules(defaultAsk.Concat(askRules ?? []));
        var mergedDeny = NormalizeRules(
            (protectHavenFiles ? BuildHavenSelfProtectionDenyRules(extraProtectedRoots) : [])
            .Concat(denyRules ?? []));

        var allowArr = new JsonArray();
        foreach (var r in mergedAllow) allowArr.Add(r);
        var askArr = new JsonArray();
        foreach (var r in mergedAsk) askArr.Add(r);
        var denyArr = new JsonArray();
        foreach (var r in mergedDeny) denyArr.Add(r);

        var root = new JsonObject
        {
            ["toolPermission"] = toolPermission,
            ["enableTerminalSandbox"] = enableSandbox,
            ["allowNonWorkspaceAccess"] = allowNonWorkspace,
            ["permissions"] = new JsonObject
            {
                ["allow"] = allowArr,
                ["ask"] = askArr,
                ["deny"] = denyArr
            }
        };

        if (!string.IsNullOrEmpty(agentMode))
            root["agentMode"] = agentMode;

        return root.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
    }

    private static readonly object _policyWriteLock = new();

    public static string WriteIsolatedPolicyFile(string policyJson)
    {
        var path = GetPolicySettingsPath();
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrWhiteSpace(dir))
            Directory.CreateDirectory(dir);
        lock (_policyWriteLock)
        {
            var tmp = $"{path}.{Guid.NewGuid():N}.tmp";
            File.WriteAllText(tmp, policyJson, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            File.Move(tmp, path, overwrite: true);
        }
        return path;
    }

    /// <summary>
    /// Derives a tightly scoped allow/deny rule from a live permission request when the user
    /// clicks "Always Allow" or "Always Deny" in the Chat UI.
    /// </summary>
    public static string? SuggestRuleForRequest(AgyPermissionRequest req)
    {
        var tool = (req.ToolName ?? "").Trim().ToLowerInvariant();
        if (!string.IsNullOrWhiteSpace(req.Path))
        {
            try
            {
                var norm = NormalizeRulePath(req.Path);
                if (tool.Contains("write") || tool.Contains("edit") || req.Kind.Equals("edit", StringComparison.OrdinalIgnoreCase))
                    return $"write_file({norm})";
                if (tool.Contains("read") || req.Kind.Equals("read", StringComparison.OrdinalIgnoreCase))
                    return $"read_file({norm})";
            }
            catch { }
        }

        if ((tool.Contains("command") || req.Kind.Equals("execute", StringComparison.OrdinalIgnoreCase))
            && !string.IsNullOrWhiteSpace(req.ArgsJson))
        {
            try
            {
                using var doc = JsonDocument.Parse(req.ArgsJson);
                string? cmd = null;
                foreach (var prop in new[] { "CommandLine", "command", "cmd" })
                {
                    if (doc.RootElement.TryGetProperty(prop, out var el) && el.ValueKind == JsonValueKind.String)
                    {
                        cmd = el.GetString()?.Trim();
                        break;
                    }
                }
                if (!string.IsNullOrWhiteSpace(cmd))
                {
                    var firstToken = cmd.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.Trim('"', '\'');
                    if (!string.IsNullOrWhiteSpace(firstToken) && !firstToken.Contains(')') && !firstToken.Contains('('))
                    {
                        var exeName = Path.GetFileName(firstToken);
                        if (UnsafeAutoAllowCommandExecutables.Contains(exeName) || UnsafeAutoAllowCommandExecutables.Contains(firstToken))
                            return null;
                        return $"command({firstToken})";
                    }
                }
            }
            catch { }
        }

        if (tool.Equals("call_mcp_tool", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(req.ArgsJson))
        {
            try
            {
                using var doc = JsonDocument.Parse(req.ArgsJson);
                string? srv = null;
                string? tname = null;
                foreach (var k in new[] { "ServerName", "serverName", "server_name", "server" })
                {
                    if (doc.RootElement.TryGetProperty(k, out var el) && el.ValueKind == JsonValueKind.String)
                    {
                        srv = el.GetString()?.Trim();
                        break;
                    }
                }
                foreach (var k in new[] { "ToolName", "toolName", "tool_name", "tool", "name" })
                {
                    if (doc.RootElement.TryGetProperty(k, out var el) && el.ValueKind == JsonValueKind.String)
                    {
                        tname = el.GetString()?.Trim();
                        break;
                    }
                }
                if (!string.IsNullOrWhiteSpace(srv) && !srv.Contains(')') && !srv.Contains('('))
                {
                    if (!string.IsNullOrWhiteSpace(tname) && !tname.Contains(')') && !tname.Contains('('))
                        return $"mcp({srv}/{tname})";
                    return $"mcp({srv}/*)";
                }
            }
            catch { }
        }

        if (tool.StartsWith("mcp_", StringComparison.OrdinalIgnoreCase) && !tool.Contains(')'))
        {
            var rest = tool[4..];
            var idx = rest.IndexOf('_');
            if (idx > 0 && idx < rest.Length - 1)
                return $"mcp({rest[..idx]}/{rest[(idx + 1)..]})";
            return $"mcp({rest}/*)";
        }

        return null;
    }
}

internal interface IAgyWorker : IDisposable
{
    string Key { get; }
    int Pid { get; }
    string Model { get; }
    string? AgyConversationId { get; }
    string PermissionMode { get; }
    string Transport { get; }
    bool IsBusy { get; }
    int TurnCount { get; }
    bool IsClosed { get; }
    double IdleSeconds { get; }

    AgyWorkerSnapshot GetSnapshot();

    IAsyncEnumerable<AgyStreamEvent> ExecuteTurnAsync(
        string prompt,
        Func<AgyPermissionRequest, Action, CancellationToken, Task<string>>? approvalHandler,
        string? conversationId,
        int ownerUserId,
        IReadOnlyList<AgyPromptImage>? images = null,
        CancellationToken ct = default);
}

/// <summary>
/// Persistent Agent Client Protocol (ACP) worker (`agy acp --stdio --cli_dir_name haven-policy`).
/// Supports live model &amp; mode selection, isolated fine-grained settings.json policies,
/// streaming deltas/tool calls, and interactive `session/request_permission` Approve/Deny callbacks.
/// </summary>
internal sealed class AgyAcpWorker : IAgyWorker
{
    private readonly string _key;
    private readonly string _binaryPath;
    private readonly string _model;
    private readonly string _effort;
    private readonly string _permissionMode;
    private readonly string _workspaceDir;
    private readonly List<string> _additionalDirs;
    private readonly string? _havenMcpUrl;
    private readonly string? _havenMcpToken;
    private readonly Action? _onDispose;
    private readonly int _sessionOwnerUserId;
    private readonly bool _sessionOwnerIsAdmin;
    private readonly string? _systemPromptAppend;
    private readonly SemaphoreSlim _turnLock = new(1, 1);
    private readonly SemaphoreSlim _stdinLock = new(1, 1);
    private readonly object _stateLock = new();
    private readonly ConcurrentDictionary<long, TaskCompletionSource<JsonElement>> _pendingRpc = new();
    private readonly ConcurrentQueue<string> _stderrRing = new();

    private Process? _proc;
    private StreamWriter? _stdin;
    private long _nextRpcId = 1;
    private string? _sessionId;
    private bool _protocolInitialized;
    private bool _initialized;
    private DateTimeOffset _lastActivityUtc = DateTimeOffset.UtcNow;
    private int _turnCount;
    private volatile bool _isBusy;
    private volatile bool _isClosed;
    private int _disposedFlag;

    private Channel<AgyStreamEvent>? _activeChannel;
    private Func<AgyPermissionRequest, Action, CancellationToken, Task<string>>? _activeApprovalHandler;
    private string _activeConversationId = "";
    private int _activeOwnerUserId;
    private CancellationToken _activeTurnCt;

    public string Key => _key;
    public int Pid { get; private set; }
    public string Model => _model;
    public string? AgyConversationId => _sessionId;
    public string PermissionMode => _permissionMode;
    public string Transport => "acp";
    public bool IsBusy => _isBusy;
    public int TurnCount => _turnCount;
    public bool IsClosed
    {
        get
        {
            if (_isClosed) return true;
            var p = _proc;
            if (p == null) return true;
            try { return p.HasExited; }
            catch { return true; }
        }
    }
    public double IdleSeconds => (DateTimeOffset.UtcNow - _lastActivityUtc).TotalSeconds;

    public AgyAcpWorker(
        string key,
        string binaryPath,
        string model,
        string effort,
        string permissionMode,
        string workspaceDir,
        IEnumerable<string>? additionalDirs = null,
        string? havenMcpUrl = null,
        string? havenMcpToken = null,
        int ownerUserId = 0,
        bool ownerIsAdmin = false,
        string? systemPromptAppend = null,
        Action? onDispose = null)
    {
        _key = key;
        _binaryPath = binaryPath;
        _model = model;
        _effort = effort;
        _permissionMode = permissionMode;
        _workspaceDir = workspaceDir;
        _additionalDirs = (additionalDirs ?? [])
            .Where(d => !string.IsNullOrWhiteSpace(d) && Directory.Exists(d.Trim()))
            .Select(d => d.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        _havenMcpUrl = string.IsNullOrWhiteSpace(havenMcpUrl) ? null : havenMcpUrl.Trim();
        _havenMcpToken = string.IsNullOrWhiteSpace(havenMcpToken) ? null : havenMcpToken.Trim();
        _sessionOwnerUserId = ownerUserId;
        _sessionOwnerIsAdmin = ownerIsAdmin;
        _systemPromptAppend = string.IsNullOrWhiteSpace(systemPromptAppend) ? null : systemPromptAppend.Trim();
        _onDispose = onDispose;

        StartProcess();
    }

    public AgyWorkerSnapshot GetSnapshot() => new(
        Key: _key,
        Pid: Pid,
        Model: _model,
        AgyConversationId: _sessionId,
        PermissionMode: _permissionMode,
        IsBusy: IsBusy,
        TurnCount: _turnCount,
        IdleSeconds: IdleSeconds,
        Transport: Transport
    );

    private void StartProcess()
    {
        var psi = new ProcessStartInfo
        {
            FileName = _binaryPath,
            WorkingDirectory = _workspaceDir,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };

        psi.ArgumentList.Add("acp");
        psi.ArgumentList.Add("--stdio");
        psi.ArgumentList.Add("--cli_dir_name");
        psi.ArgumentList.Add(AgyPolicyBuilder.HavenCliDirName);

        foreach (var dir in _additionalDirs)
        {
            psi.ArgumentList.Add("--add-dir");
            psi.ArgumentList.Add(dir);
        }

        if (_permissionMode.Equals("full", StringComparison.OrdinalIgnoreCase))
        {
            psi.ArgumentList.Add("--dangerously-skip-permissions");
        }
        else
        {
            psi.ArgumentList.Add("--sandbox");
        }

        _proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start agy acp worker.");
        Pid = _proc.Id;
        _stdin = new StreamWriter(_proc.StandardInput.BaseStream, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false))
        {
            AutoFlush = true
        };

        Console.WriteLine($"[agy-subsystem] Spawned resident ACP worker PID={Pid} model={_model} mode={_permissionMode} mcp={(_havenMcpUrl != null ? "haven-server" : "none")} ws={_workspaceDir}");

        _ = Task.Run(ReadStdoutLoopAsync);
        _ = Task.Run(ReadStderrLoopAsync);
    }

    private async Task SendRawJsonAsync(string json, CancellationToken ct = default)
    {
        if (IsClosed || _stdin == null)
            throw new InvalidOperationException($"agy ACP worker (PID {Pid}) is closed.");
        await _stdinLock.WaitAsync(ct);
        try
        {
            if (IsClosed || _stdin == null)
                throw new InvalidOperationException($"agy ACP worker (PID {Pid}) is closed.");
            await _stdin.WriteLineAsync(json);
            await _stdin.FlushAsync(ct);
            _lastActivityUtc = DateTimeOffset.UtcNow;
        }
        finally
        {
            _stdinLock.Release();
        }
    }

    private async Task<JsonElement> SendRpcAsync(string method, object paramObj, CancellationToken ct)
    {
        var id = Interlocked.Increment(ref _nextRpcId);
        var tcs = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pendingRpc[id] = tcs;

        var payload = JsonSerializer.Serialize(new
        {
            jsonrpc = "2.0",
            id,
            method,
            @params = paramObj
        });

        try
        {
            await SendRawJsonAsync(payload, ct);
            using var reg = ct.Register(() => tcs.TrySetCanceled(ct));
            return await tcs.Task;
        }
        finally
        {
            _pendingRpc.TryRemove(id, out _);
        }
    }

    private async Task EnsureSessionInitializedAsync(CancellationToken ct)
    {
        if (_initialized && !string.IsNullOrEmpty(_sessionId)) return;

        using var initCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        initCts.CancelAfter(TimeSpan.FromSeconds(30));

        if (!_protocolInitialized)
        {
            await SendRpcAsync("initialize", new
            {
                protocolVersion = 1,
                clientCapabilities = new
                {
                    fs = new { readTextFile = false, writeTextFile = false },
                    terminal = false
                },
                clientInfo = new { name = "haven-server-cs", version = Service.UpdateManager.CurrentVersion }
            }, initCts.Token);
            _protocolInitialized = true;
        }

        var mcpServers = !string.IsNullOrWhiteSpace(_havenMcpUrl) && !string.IsNullOrWhiteSpace(_havenMcpToken)
            ? new object[]
            {
                new
                {
                    type = "http",
                    name = AshServer.Mcp.HavenMcpServer.ServerName,
                    url = _havenMcpUrl,
                    headers = new object[]
                    {
                        new { name = "Authorization", value = $"Bearer {_havenMcpToken}" }
                    }
                }
            }
            : Array.Empty<object>();

        object sessionNewParams = !string.IsNullOrWhiteSpace(_systemPromptAppend)
            ? new
            {
                cwd = _workspaceDir,
                mcpServers,
                _meta = new
                {
                    antigravity = new
                    {
                        systemPrompt = new
                        {
                            append = _systemPromptAppend
                        }
                    }
                }
            }
            : new
            {
                cwd = _workspaceDir,
                mcpServers
            };

        var sessionRes = await SendRpcAsync("session/new", sessionNewParams, initCts.Token);

        if (!sessionRes.TryGetProperty("sessionId", out var sidEl) || string.IsNullOrWhiteSpace(sidEl.GetString()))
            throw new InvalidOperationException("agy ACP session/new did not return a sessionId.");

        _sessionId = sidEl.GetString()!;

        try
        {
            await SendRpcAsync("session/set_model", new
            {
                sessionId = _sessionId,
                modelId = _model
            }, initCts.Token);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[agy-acp] session/set_model '{_model}' note: {ex.Message}");
        }

        // Map Haven permission mode to ACP session mode
        var acpMode = _permissionMode.ToLowerInvariant() switch
        {
            "plan" => "plan",
            "accept-edits" => "accept-edits",
            _ => "default"
        };

        try
        {
            await SendRpcAsync("session/set_mode", new
            {
                sessionId = _sessionId,
                modeId = acpMode
            }, initCts.Token);
        }
        catch { }

        if (!string.IsNullOrWhiteSpace(_effort) && !_effort.Equals("default", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                await SendRpcAsync("session/set_config_option", new
                {
                    sessionId = _sessionId,
                    configId = "thought_level",
                    value = _effort.ToLowerInvariant()
                }, initCts.Token);
            }
            catch { }
        }

        _initialized = true;
    }

    private async Task ReadStdoutLoopAsync()
    {
        try
        {
            var reader = _proc!.StandardOutput;
            string? line;
            while ((line = await reader.ReadLineAsync()) != null)
            {
                _lastActivityUtc = DateTimeOffset.UtcNow;
                var trimmed = line.Trim();
                if (trimmed.Length == 0 || !trimmed.StartsWith('{')) continue;

                try
                {
                    using var doc = JsonDocument.Parse(trimmed);
                    var root = doc.RootElement;

                    var hasMethod = root.TryGetProperty("method", out var methodEl) && methodEl.ValueKind == JsonValueKind.String;
                    var method = hasMethod ? methodEl.GetString() : null;
                    var hasId = root.TryGetProperty("id", out var idEl);

                    // 1. Server-initiated JSON-RPC request (e.g. session/request_permission)
                    if (hasMethod && hasId && method == "session/request_permission")
                    {
                        var idRaw = idEl.GetRawText();
                        var paramsClone = root.TryGetProperty("params", out var pEl) ? pEl.Clone() : default;
                        _ = Task.Run(() => HandlePermissionRequestAsync(idRaw, paramsClone));
                        continue;
                    }

                    // 2. Response to our outgoing JSON-RPC request
                    if (!hasMethod && hasId && idEl.ValueKind == JsonValueKind.Number && idEl.TryGetInt64(out var rpcId))
                    {
                        if (_pendingRpc.TryRemove(rpcId, out var tcs))
                        {
                            if (root.TryGetProperty("error", out var errEl))
                            {
                                var msg = errEl.TryGetProperty("message", out var msgEl) ? msgEl.GetString() : errEl.ToString();
                                tcs.TrySetException(new InvalidOperationException(msg ?? "agy ACP RPC error."));
                            }
                            else if (root.TryGetProperty("result", out var resEl))
                            {
                                tcs.TrySetResult(resEl.Clone());
                            }
                            else
                            {
                                tcs.TrySetResult(default);
                            }
                        }
                        continue;
                    }

                    // 3. Server notification (session/update)
                    if (method == "session/update" && root.TryGetProperty("params", out var updParams) &&
                        updParams.TryGetProperty("update", out var upd) && upd.ValueKind == JsonValueKind.Object)
                    {
                        HandleSessionUpdate(upd);
                    }
                }
                catch { }
            }
        }
        catch { }
        finally
        {
            _isClosed = true;
            var stderrSummary = string.Join(" | ", _stderrRing.ToArray().TakeLast(4));
            var errMsg = string.IsNullOrWhiteSpace(stderrSummary)
                ? $"agy ACP worker (PID {Pid}) exited unexpectedly."
                : $"agy ACP worker (PID {Pid}) exited: {stderrSummary}";

            foreach (var kv in _pendingRpc.ToArray())
            {
                if (_pendingRpc.TryRemove(kv.Key, out var tcs))
                    tcs.TrySetException(new InvalidOperationException(errMsg));
            }
            FailActiveTurn(errMsg);
        }
    }

    private async Task ReadStderrLoopAsync()
    {
        try
        {
            var reader = _proc!.StandardError;
            string? line;
            while ((line = await reader.ReadLineAsync()) != null)
            {
                _lastActivityUtc = DateTimeOffset.UtcNow;
                var clean = line.Trim();
                if (clean.Length == 0) continue;
                _stderrRing.Enqueue(clean);
                while (_stderrRing.Count > 20) _stderrRing.TryDequeue(out _);
            }
        }
        catch { }
    }

    private void HandleSessionUpdate(JsonElement upd)
    {
        Channel<AgyStreamEvent>? ch;
        lock (_stateLock) { ch = _activeChannel; }
        if (ch == null) return;

        var su = upd.TryGetProperty("sessionUpdate", out var suEl) ? suEl.GetString() : null;
        if (su == "agent_message_chunk")
        {
            if (upd.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.Object &&
                content.TryGetProperty("text", out var txtEl) && txtEl.ValueKind == JsonValueKind.String)
            {
                var delta = txtEl.GetString() ?? "";
                if (!string.IsNullOrEmpty(delta))
                    ch.Writer.TryWrite(new AgyStreamEvent("delta", delta));
            }
        }
        else if (su == "tool_call")
        {
            var name = upd.TryGetProperty("name", out var nEl) && nEl.ValueKind == JsonValueKind.String ? nEl.GetString() : null;
            var title = upd.TryGetProperty("title", out var tEl) && tEl.ValueKind == JsonValueKind.String ? tEl.GetString() : name;
            string? argsJson = null;
            if (upd.TryGetProperty("args", out var aEl) && aEl.ValueKind != JsonValueKind.Null && aEl.ValueKind != JsonValueKind.Undefined)
                argsJson = aEl.GetRawText();
            else if (upd.TryGetProperty("rawInput", out var riEl) && riEl.ValueKind != JsonValueKind.Null && riEl.ValueKind != JsonValueKind.Undefined)
                argsJson = riEl.GetRawText();

            if (!string.IsNullOrWhiteSpace(name))
                ch.Writer.TryWrite(new AgyStreamEvent("tool_call", title ?? name!, name, argsJson));
        }
    }

    private async Task HandlePermissionRequestAsync(string idRaw, JsonElement p)
    {
        Channel<AgyStreamEvent>? ch;
        Func<AgyPermissionRequest, Action, CancellationToken, Task<string>>? handler;
        string convId;
        int ownerUserId;
        CancellationToken turnCt;

        lock (_stateLock)
        {
            ch = _activeChannel;
            handler = _activeApprovalHandler;
            convId = _activeConversationId;
            ownerUserId = _activeOwnerUserId;
            turnCt = _activeTurnCt;
        }

        var options = new List<AgyPermissionOption>();
        if (p.ValueKind == JsonValueKind.Object && p.TryGetProperty("options", out var optsEl) && optsEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var o in optsEl.EnumerateArray())
            {
                var oid = o.TryGetProperty("optionId", out var oidEl) ? (oidEl.GetString() ?? "") : "";
                var oname = o.TryGetProperty("name", out var onEl) ? (onEl.GetString() ?? oid) : oid;
                var okind = o.TryGetProperty("kind", out var okEl) ? (okEl.GetString() ?? "") : "";
                if (!string.IsNullOrEmpty(oid))
                    options.Add(new AgyPermissionOption(oid, oname, okind));
            }
        }

        string denyOptionId = options
            .FirstOrDefault(o => o.Kind.Contains("reject", StringComparison.OrdinalIgnoreCase) || o.OptionId.Equals("deny", StringComparison.OrdinalIgnoreCase))
            ?.OptionId ?? options.LastOrDefault()?.OptionId ?? "deny";

        string toolCallId = "";
        string toolName = "tool";
        string kind = "other";
        string title = "Tool Permission Request";
        string? filePath = null;
        string? diffOld = null;
        string? diffNew = null;
        string? argsJson = null;

        if (p.ValueKind == JsonValueKind.Object && p.TryGetProperty("toolCall", out var tc) && tc.ValueKind == JsonValueKind.Object)
        {
            if (tc.TryGetProperty("toolCallId", out var tcid) && tcid.ValueKind == JsonValueKind.String) toolCallId = tcid.GetString() ?? "";
            if (tc.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String) toolName = n.GetString() ?? "tool";
            if (tc.TryGetProperty("kind", out var k) && k.ValueKind == JsonValueKind.String) kind = k.GetString() ?? "other";
            if (tc.TryGetProperty("title", out var t) && t.ValueKind == JsonValueKind.String) title = t.GetString() ?? toolName;

            if (tc.TryGetProperty("locations", out var locs) && locs.ValueKind == JsonValueKind.Array)
            {
                foreach (var loc in locs.EnumerateArray())
                {
                    if (loc.TryGetProperty("path", out var lp) && lp.ValueKind == JsonValueKind.String)
                    {
                        filePath = lp.GetString();
                        break;
                    }
                }
            }

            if (tc.TryGetProperty("content", out var contentArr) && contentArr.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in contentArr.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.Object &&
                        item.TryGetProperty("type", out var tp) &&
                        string.Equals(tp.GetString(), "diff", StringComparison.OrdinalIgnoreCase))
                    {
                        if (string.IsNullOrEmpty(filePath) && item.TryGetProperty("path", out var dp) && dp.ValueKind == JsonValueKind.String)
                            filePath = dp.GetString();
                        if (item.TryGetProperty("oldText", out var ot) && ot.ValueKind == JsonValueKind.String)
                            diffOld = TruncatePreview(ot.GetString(), 4000);
                        if (item.TryGetProperty("newText", out var nt) && nt.ValueKind == JsonValueKind.String)
                            diffNew = TruncatePreview(nt.GetString(), 4000);
                        break;
                    }
                }
            }

            if (tc.TryGetProperty("args", out var aEl) && aEl.ValueKind != JsonValueKind.Null && aEl.ValueKind != JsonValueKind.Undefined)
                argsJson = TruncatePreview(aEl.GetRawText(), 2000);
            else if (tc.TryGetProperty("rawInput", out var riEl) && riEl.ValueKind != JsonValueKind.Null && riEl.ValueKind != JsonValueKind.Undefined)
                argsJson = TruncatePreview(riEl.GetRawText(), 2000);
        }

        string chosenOptionId = denyOptionId;
        var req = new AgyPermissionRequest(
            ApprovalId: "apr_" + Guid.NewGuid().ToString("N")[..12],
            ConversationId: convId,
            OwnerUserId: ownerUserId,
            ToolCallId: toolCallId,
            ToolName: toolName,
            Kind: kind,
            Title: title,
            Path: filePath,
            DiffOld: diffOld,
            DiffNew: diffNew,
            ArgsJson: argsJson,
            Options: options,
            CreatedAtUtc: DateTimeOffset.UtcNow);

        if (handler != null)
        {
            Action emitRequest = () => ch?.Writer.TryWrite(new AgyStreamEvent("permission_request", title, toolName, argsJson, req));
            try
            {
                chosenOptionId = await handler(req, emitRequest, turnCt);
                if (string.IsNullOrWhiteSpace(chosenOptionId))
                    chosenOptionId = denyOptionId;
            }
            catch
            {
                chosenOptionId = denyOptionId;
            }

            var chosenObj = options.FirstOrDefault(o => o.OptionId.Equals(chosenOptionId, StringComparison.OrdinalIgnoreCase));
            var approved = chosenObj != null
                ? chosenObj.Kind.Contains("allow", StringComparison.OrdinalIgnoreCase)
                : chosenOptionId.Contains("allow", StringComparison.OrdinalIgnoreCase);

            ch?.Writer.TryWrite(new AgyStreamEvent(
                "permission_resolved",
                approved ? "approved" : "denied",
                toolName,
                chosenOptionId,
                req));
        }
        else
        {
            // Headless caller (e.g. /v1/chat/completions or bot) — auto-deny interactive asks cleanly
            ch?.Writer.TryWrite(new AgyStreamEvent(
                "warning",
                $"AGY permission request for '{toolName}' ({title}) was auto-denied in non-interactive mode. Approve via Chat UI or add an Allow rule in Admin → AGY Subsystem."));
        }

        // Send exact JSON-RPC response preserving raw ID token (string or number)
        var escapedOption = JsonSerializer.Serialize(chosenOptionId);
        var replyJson = $"{{\"jsonrpc\":\"2.0\",\"id\":{idRaw},\"result\":{{\"outcome\":{{\"outcome\":\"selected\",\"optionId\":{escapedOption}}}}}}}";
        try
        {
            await SendRawJsonAsync(replyJson);
        }
        catch { }
    }

    private static string? TruncatePreview(string? s, int max)
    {
        if (string.IsNullOrEmpty(s) || s.Length <= max) return s;
        return s[..max] + "\n… [truncated]";
    }

    private void FailActiveTurn(string message)
    {
        lock (_stateLock)
        {
            if (_activeChannel != null)
            {
                _activeChannel.Writer.TryWrite(new AgyStreamEvent("error", message));
                _activeChannel.Writer.TryComplete();
                _activeChannel = null;
                _activeApprovalHandler = null;
            }
        }
    }

    public async IAsyncEnumerable<AgyStreamEvent> ExecuteTurnAsync(
        string prompt,
        Func<AgyPermissionRequest, Action, CancellationToken, Task<string>>? approvalHandler,
        string? conversationId,
        int ownerUserId,
        IReadOnlyList<AgyPromptImage>? images = null,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        await _turnLock.WaitAsync(ct);
        _isBusy = true;
        try
        {
            await EnsureSessionInitializedAsync(ct);

            var channel = Channel.CreateUnbounded<AgyStreamEvent>(new UnboundedChannelOptions { SingleWriter = false, SingleReader = true });
            lock (_stateLock)
            {
                _activeChannel = channel;
                _activeApprovalHandler = approvalHandler;
                _activeConversationId = conversationId ?? "";
                _activeOwnerUserId = ownerUserId;
                _activeTurnCt = ct;
            }

            Interlocked.Increment(ref _turnCount);

            var promptBlocks = new List<object> { new { type = "text", text = prompt } };
            if (images is { Count: > 0 })
            {
                foreach (var img in images)
                {
                    promptBlocks.Add(new
                    {
                        type = "image",
                        mimeType = img.MimeType,
                        data = img.Base64Data
                    });
                }
            }

            using var turnCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var turnToken = turnCts.Token;
            Task? promptTask = null;

            try
            {
                promptTask = Task.Run(async () =>
                {
                    try
                    {
                        await SendRpcAsync("session/prompt", new
                        {
                            sessionId = _sessionId,
                            prompt = promptBlocks
                        }, turnToken);
                        channel.Writer.TryComplete();
                    }
                    catch (OperationCanceledException)
                    {
                        try
                        {
                            await SendRawJsonAsync(JsonSerializer.Serialize(new
                            {
                                jsonrpc = "2.0",
                                method = "session/cancel",
                                @params = new { sessionId = _sessionId }
                            }));
                        }
                        catch { }
                        channel.Writer.TryComplete();
                    }
                    catch (Exception ex)
                    {
                        channel.Writer.TryWrite(new AgyStreamEvent("error", ex.Message));
                        channel.Writer.TryComplete();
                    }
                    finally
                    {
                        lock (_stateLock)
                        {
                            if (ReferenceEquals(_activeChannel, channel))
                            {
                                _activeChannel = null;
                                _activeApprovalHandler = null;
                            }
                        }
                    }
                }, CancellationToken.None);

                await foreach (var evt in channel.Reader.ReadAllAsync(ct))
                {
                    yield return evt;
                }
            }
            finally
            {
                if (promptTask != null)
                {
                    if (!promptTask.IsCompleted)
                    {
                        try { turnCts.Cancel(); } catch { }
                    }
                    try { await promptTask.WaitAsync(TimeSpan.FromSeconds(5)); } catch { }
                }
            }
        }
        finally
        {
            _isBusy = false;
            _lastActivityUtc = DateTimeOffset.UtcNow;
            _turnLock.Release();
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposedFlag, 1) != 0) return;
        _isClosed = true;
        try { _onDispose?.Invoke(); } catch { }
        try { _stdin?.Dispose(); } catch { }
        var p = Interlocked.Exchange(ref _proc, null);
        if (p != null)
        {
            try { if (!p.HasExited) p.Kill(entireProcessTree: true); } catch { }
            try { p.Dispose(); } catch { }
        }
    }
}
