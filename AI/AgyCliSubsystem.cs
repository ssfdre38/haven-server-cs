using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using AshServer.Models;

namespace AshServer.AI;

public sealed record AgyModelEntry(string Id, string Label);

public sealed record AgyStreamEvent(
    string Kind, // "delta" | "tool_call" | "error"
    string Text,
    string? ToolName = null,
    string? ToolArgs = null
);

public sealed record AgyWorkerSnapshot(
    string Key,
    int Pid,
    string Model,
    string? AgyConversationId,
    string PermissionMode,
    bool IsBusy,
    int TurnCount,
    double IdleSeconds
);

/// <summary>
/// Auto-detecting Antigravity CLI (agy) Subsystem for haven-server-cs.
/// When agy / agy.exe is detected on the host machine, activates a warm persistent
/// stream-json worker pool and exposes all authenticated AGY models through
/// BackendManager, Web UI, Haven AI Studio (Android), /v1/chat/completions, and bots.
/// Stays completely dormant (zero overhead) on machines without agy installed.
/// </summary>
public sealed class AgyCliSubsystem : IDisposable
{
    public const string ModelPrefix = "agy:";
    public const int VirtualBackendId = -100;

    private static readonly AgyModelEntry[] FallbackModels =
    [
        new("gemini-4-neon-high", "Gemini 4 Neon (High)"),
        new("gemini-4-neon-medium", "Gemini 4 Neon (Medium)"),
        new("gemini-4-carbon-high", "Gemini 4 Carbon (High)"),
        new("gemini-4-carbon-medium", "Gemini 4 Carbon (Medium)"),
        new("gemini-4-hydrogen-high", "Gemini 4 Hydrogen (High)"),
        new("gemini-4-hydrogen-medium", "Gemini 4 Hydrogen (Medium)"),
        new("gemini-pro-orchestrator", "Orchestrator (Carbon)"),
        new("claude-opus-5-5-high", "Claude Opus 5.5 (High)"),
        new("claude-sonnet-5-5-high", "Claude Sonnet 5.5 (High)")
    ];

    private static readonly HashSet<string> ValidPermissionModes = new(StringComparer.OrdinalIgnoreCase)
    {
        "sandbox", "plan", "accept-edits", "auto", "full"
    };

    private static readonly HashSet<string> ValidEfforts = new(StringComparer.OrdinalIgnoreCase)
    {
        "default", "none", "low", "medium", "high", "xhigh", "max"
    };

    private readonly IConfiguration _config;
    private readonly ConcurrentDictionary<string, AgyResidentWorker> _workers = new(StringComparer.Ordinal);
    private readonly Timer _sweepTimer;
    private readonly SemaphoreSlim _refreshLock = new(1, 1);
    private Task<List<AgyModelEntry>>? _inFlightRefresh;
    private readonly object _refreshSync = new();

    private volatile List<AgyModelEntry> _cachedModels = [.. FallbackModels];
    private DateTimeOffset _lastModelRefreshUtc = DateTimeOffset.MinValue;
    private bool _disposed;

    public bool IsDetected { get; private set; }
    public string? BinaryPath { get; private set; }
    public bool Enabled { get; private set; }
    public string PermissionMode { get; private set; } = "sandbox";
    public string DefaultEffort { get; private set; } = "default";
    public string WorkspaceDir { get; private set; } = AppContext.BaseDirectory;
    public bool AdminOnly { get; private set; } = true;
    public int MaxWorkers { get; private set; } = 4;
    public int IdleTimeoutMinutes { get; private set; } = 15;

    public bool IsActive => IsDetected && Enabled && !string.IsNullOrWhiteSpace(BinaryPath);
    public IAiBackend Backend { get; }

    public AgyCliSubsystem(IConfiguration config)
    {
        _config = config;
        Backend = new AgyCliBackend(this);
        LoadSettingsFromConfig();
        _sweepTimer = new Timer(_ => SweepIdleWorkers(), null, TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(1));
    }

    private void LoadSettingsFromConfig()
    {
        var perm = _config["AgySubsystem:PermissionMode"]?.Trim().ToLowerInvariant();
        if (!string.IsNullOrEmpty(perm) && ValidPermissionModes.Contains(perm))
            PermissionMode = perm;

        var effort = _config["AgySubsystem:Effort"]?.Trim().ToLowerInvariant();
        if (!string.IsNullOrEmpty(effort) && ValidEfforts.Contains(effort))
            DefaultEffort = effort;

        var ws = _config["AgySubsystem:WorkspaceDir"]?.Trim();
        if (!string.IsNullOrWhiteSpace(ws) && Directory.Exists(ws))
            WorkspaceDir = ws;

        AdminOnly = _config.GetValue("AgySubsystem:AdminOnly", true);
        MaxWorkers = Math.Clamp(_config.GetValue("AgySubsystem:MaxWorkers", 4), 1, 16);
        IdleTimeoutMinutes = Math.Clamp(_config.GetValue("AgySubsystem:IdleTimeoutMinutes", 15), 2, 120);
    }

    public Task InitializeAsync(CancellationToken ct = default)
    {
        var configuredMode = (_config["AgySubsystem:Enabled"] ?? "auto").Trim().ToLowerInvariant();
        BinaryPath = DetectAgyBinary(_config["AgySubsystem:BinaryPath"]);
        IsDetected = !string.IsNullOrWhiteSpace(BinaryPath);

        if (!IsDetected)
        {
            Enabled = false;
            Console.WriteLine("[agy-subsystem] agy CLI not detected on host — Antigravity subsystem dormant.");
            return Task.CompletedTask;
        }

        Enabled = configuredMode != "false" && configuredMode != "0" && configuredMode != "off";

        Console.ForegroundColor = ConsoleColor.Cyan;
        Console.WriteLine($"[agy-subsystem] Detected Antigravity CLI: {BinaryPath}");
        Console.WriteLine($"[agy-subsystem] Subsystem {(Enabled ? "ACTIVE" : "PAUSED (disabled in config)")} · mode={PermissionMode} · admin_only={AdminOnly} · max_workers={MaxWorkers}");
        Console.ResetColor();

        if (Enabled)
        {
            // Non-blocking background live model catalog fetch so server startup stays instant
            _ = Task.Run(() => RefreshModelsAsync(CancellationToken.None));
        }

        return Task.CompletedTask;
    }

    public static string? DetectAgyBinary(string? configuredPath = null)
    {
        if (!string.IsNullOrWhiteSpace(configuredPath))
        {
            var expanded = Environment.ExpandEnvironmentVariables(configuredPath.Trim());
            if (File.Exists(expanded)) return Path.GetFullPath(expanded);
        }

        var isWin = RuntimeInformation.IsOSPlatform(OSPlatform.Windows);
        var names = isWin ? new[] { "agy.exe", "agy.cmd" } : new[] { "agy" };

        // 1. Search PATH
        var pathEnv = Environment.GetEnvironmentVariable("PATH") ?? "";
        foreach (var dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            foreach (var name in names)
            {
                try
                {
                    var candidate = Path.Combine(dir, name);
                    if (File.Exists(candidate)) return Path.GetFullPath(candidate);
                }
                catch { }
            }
        }

        // 2. Search standard install locations
        var candidates = new List<string>();
        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (isWin)
        {
            var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (!string.IsNullOrEmpty(localAppData))
                candidates.Add(Path.Combine(localAppData, "agy", "bin", "agy.exe"));
            if (!string.IsNullOrEmpty(userProfile))
            {
                candidates.Add(Path.Combine(userProfile, ".local", "bin", "agy.exe"));
                candidates.Add(Path.Combine(userProfile, "AppData", "Local", "agy", "bin", "agy.exe"));
            }
            candidates.Add(@"C:\Program Files\agy\bin\agy.exe");
        }
        else
        {
            if (!string.IsNullOrEmpty(userProfile))
            {
                candidates.Add(Path.Combine(userProfile, ".local", "bin", "agy"));
                candidates.Add(Path.Combine(userProfile, ".agy", "bin", "agy"));
            }
            candidates.Add("/usr/local/bin/agy");
            candidates.Add("/opt/homebrew/bin/agy");
            candidates.Add("/usr/bin/agy");
        }

        foreach (var c in candidates)
        {
            try
            {
                if (File.Exists(c)) return Path.GetFullPath(c);
            }
            catch { }
        }

        return null;
    }

    public IReadOnlyList<AgyModelEntry> GetModelsSnapshot() => _cachedModels;

    public Task<List<AgyModelEntry>> RefreshModelsAsync(CancellationToken ct = default)
    {
        if (!IsDetected || string.IsNullOrWhiteSpace(BinaryPath))
            return Task.FromResult<List<AgyModelEntry>>([.. _cachedModels]);

        Task<List<AgyModelEntry>> task;
        lock (_refreshSync)
        {
            if (_inFlightRefresh == null || _inFlightRefresh.IsCompleted)
            {
                _inFlightRefresh = RefreshModelsCoreAsync();
            }
            task = _inFlightRefresh;
        }
        return task.WaitAsync(ct);
    }

    private async Task<List<AgyModelEntry>> RefreshModelsCoreAsync()
    {
        await _refreshLock.WaitAsync();
        try
        {
            using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(30));

            var psi = new ProcessStartInfo
            {
                FileName = BinaryPath!,
                Arguments = "models",
                WorkingDirectory = Directory.Exists(WorkspaceDir) ? WorkspaceDir : AppContext.BaseDirectory,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8
            };

            using var proc = Process.Start(psi);
            if (proc == null) return [.. _cachedModels];

            var stdoutTask = proc.StandardOutput.ReadToEndAsync(timeoutCts.Token);
            var stderrTask = proc.StandardError.ReadToEndAsync(timeoutCts.Token);
            await proc.WaitForExitAsync(timeoutCts.Token);

            var stdout = await stdoutTask;
            _ = await stderrTask;

            var parsed = new List<AgyModelEntry>();
            foreach (var rawLine in stdout.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
            {
                var line = rawLine.Trim();
                if (line.Length == 0 || line.StartsWith("Fetching", StringComparison.OrdinalIgnoreCase))
                    continue;

                var tabIdx = line.IndexOf('\t');
                if (tabIdx > 0)
                {
                    var id = line[..tabIdx].Trim();
                    var label = line[(tabIdx + 1)..].Trim();
                    if (!string.IsNullOrWhiteSpace(id) && !id.Contains(' '))
                        parsed.Add(new AgyModelEntry(id, string.IsNullOrWhiteSpace(label) ? id : label));
                }
            }

            if (parsed.Count > 0)
            {
                _cachedModels = parsed;
                _lastModelRefreshUtc = DateTimeOffset.UtcNow;
                Console.WriteLine($"[agy-subsystem] Loaded {parsed.Count} live models from agy CLI.");
            }
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[agy-subsystem] Model refresh warning (using cached list): {ex.Message}");
        }
        finally
        {
            _refreshLock.Release();
        }

        return [.. _cachedModels];
    }

    public object GetStatusSnapshot()
    {
        var workers = _workers.Values
            .Select(w => w.GetSnapshot())
            .OrderByDescending(w => w.IsBusy)
            .ThenBy(w => w.IdleSeconds)
            .ToList();

        return new
        {
            detected = IsDetected,
            active = IsActive,
            enabled = Enabled,
            binary_path = BinaryPath ?? "",
            permission_mode = PermissionMode,
            effort = DefaultEffort,
            workspace_dir = WorkspaceDir,
            admin_only = AdminOnly,
            max_workers = MaxWorkers,
            idle_timeout_minutes = IdleTimeoutMinutes,
            model_count = IsActive ? _cachedModels.Count : 0,
            last_model_refresh_utc = _lastModelRefreshUtc == DateTimeOffset.MinValue ? null : _lastModelRefreshUtc.ToString("o"),
            active_workers = workers.Count,
            workers = workers.Select(w => new
            {
                key = w.Key,
                pid = w.Pid,
                model = w.Model,
                agy_conversation_id = w.AgyConversationId,
                permission_mode = w.PermissionMode,
                is_busy = w.IsBusy,
                turn_count = w.TurnCount,
                idle_seconds = Math.Round(w.IdleSeconds, 1)
            }).ToList(),
            models = IsActive
                ? _cachedModels.Select(m => new { id = ModelPrefix + m.Id, raw_id = m.Id, label = m.Label }).ToList()
                : []
        };
    }

    public (bool Ok, string Message) UpdateConfig(
        bool? enabled,
        string? permissionMode,
        string? effort,
        string? workspaceDir,
        bool? adminOnly,
        int? maxWorkers)
    {
        bool recycleNeeded = false;

        if (permissionMode != null)
        {
            var pm = permissionMode.Trim().ToLowerInvariant();
            if (!ValidPermissionModes.Contains(pm))
                return (false, $"Invalid permission_mode '{permissionMode}'. Allowed: sandbox, plan, accept-edits, auto, full.");
            if (!string.Equals(PermissionMode, pm, StringComparison.OrdinalIgnoreCase))
            {
                PermissionMode = pm;
                recycleNeeded = true;
            }
        }

        if (effort != null)
        {
            var ef = effort.Trim().ToLowerInvariant();
            if (!ValidEfforts.Contains(ef))
                return (false, $"Invalid effort '{effort}'. Allowed: default, none, low, medium, high, xhigh, max.");
            if (!string.Equals(DefaultEffort, ef, StringComparison.OrdinalIgnoreCase))
            {
                DefaultEffort = ef;
                recycleNeeded = true;
            }
        }

        if (workspaceDir != null)
        {
            var ws = workspaceDir.Trim();
            if (!string.IsNullOrEmpty(ws))
            {
                if (!Directory.Exists(ws))
                    return (false, $"Workspace directory does not exist: '{ws}'.");
                if (!string.Equals(WorkspaceDir, ws, StringComparison.OrdinalIgnoreCase))
                {
                    WorkspaceDir = ws;
                    recycleNeeded = true;
                }
            }
        }

        if (adminOnly.HasValue) AdminOnly = adminOnly.Value;
        if (maxWorkers.HasValue) MaxWorkers = Math.Clamp(maxWorkers.Value, 1, 16);

        if (enabled.HasValue)
        {
            if (enabled.Value && !IsDetected)
            {
                // Re-probe in case user just installed agy
                BinaryPath = DetectAgyBinary(_config["AgySubsystem:BinaryPath"]);
                IsDetected = !string.IsNullOrWhiteSpace(BinaryPath);
                if (!IsDetected)
                    return (false, "Cannot enable AGY Subsystem: agy CLI was not found on PATH or standard install folders.");
            }
            Enabled = enabled.Value;
            if (!Enabled) recycleNeeded = true;
            else _ = Task.Run(() => RefreshModelsAsync(CancellationToken.None));
        }

        if (recycleNeeded) RecycleAllWorkers();
        PersistSettingsToConfigJson();

        return (true, $"AGY Subsystem updated (active={IsActive}, mode={PermissionMode}, effort={DefaultEffort}, admin_only={AdminOnly}).");
    }

    private void PersistSettingsToConfigJson()
    {
        try
        {
            var cfgPath = Path.Combine(AppContext.BaseDirectory, "config.json");
            JsonObject root;
            if (File.Exists(cfgPath))
            {
                try { root = JsonNode.Parse(File.ReadAllText(cfgPath))!.AsObject(); }
                catch { root = new JsonObject(); }
            }
            else
            {
                root = new JsonObject();
            }

            root["AgySubsystem"] = new JsonObject
            {
                ["Enabled"] = Enabled ? "true" : "false",
                ["BinaryPath"] = BinaryPath ?? "",
                ["PermissionMode"] = PermissionMode,
                ["Effort"] = DefaultEffort,
                ["WorkspaceDir"] = WorkspaceDir,
                ["AdminOnly"] = AdminOnly,
                ["MaxWorkers"] = MaxWorkers,
                ["IdleTimeoutMinutes"] = IdleTimeoutMinutes
            };

            File.WriteAllText(cfgPath, root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[agy-subsystem] Failed to persist config.json: {ex.Message}");
        }
    }

    public int RecycleAllWorkers()
    {
        int count = 0;
        foreach (var kv in _workers.ToArray())
        {
            if (_workers.TryRemove(kv.Key, out var worker))
            {
                worker.Dispose();
                count++;
            }
        }
        if (count > 0)
            Console.WriteLine($"[agy-subsystem] Recycled {count} resident agy worker(s).");
        return count;
    }

    private void SweepIdleWorkers()
    {
        if (_disposed) return;
        var maxIdleSeconds = IdleTimeoutMinutes * 60.0;
        foreach (var kv in _workers.ToArray())
        {
            var w = kv.Value;
            if (w.IsClosed || (!w.IsBusy && w.IdleSeconds > maxIdleSeconds))
            {
                if (_workers.TryRemove(kv.Key, out var removed))
                {
                    removed.Dispose();
                    Console.WriteLine($"[agy-subsystem] Evicted idle/closed worker '{kv.Key}' (PID {removed.Pid}).");
                }
            }
        }
    }

    private void EvictIfOverCapacity(string keepKey)
    {
        while (_workers.Count >= MaxWorkers)
        {
            var victim = _workers
                .Where(kv => kv.Key != keepKey && !kv.Value.IsBusy)
                .OrderByDescending(kv => kv.Value.IdleSeconds)
                .FirstOrDefault();

            if (victim.Key == null) break;
            if (_workers.TryRemove(victim.Key, out var w))
            {
                w.Dispose();
                Console.WriteLine($"[agy-subsystem] Pool full ({MaxWorkers}) — evicted LRU worker '{victim.Key}'.");
            }
        }
    }

    public static bool IsOrchestratorModel(string model) =>
        model.StartsWith("gemini-pro-orchestrator", StringComparison.OrdinalIgnoreCase);

    public static string StripPrefix(string modelId)
    {
        if (modelId.StartsWith(ModelPrefix, StringComparison.OrdinalIgnoreCase))
            return modelId[ModelPrefix.Length..];
        var (bid, raw) = BackendManager.ParseModelId(modelId);
        return bid == VirtualBackendId ? raw : modelId;
    }

    /// <summary>
    /// Streams a chat turn through a warm persistent agy worker bound to (conversationKey, model).
    /// On the first turn for a worker, injects Haven's companion soul & any prior conversation history.
    /// On subsequent turns, sends just the new user turn so agy retains native context + subagents + MCP tools.
    /// </summary>
    public async IAsyncEnumerable<AgyStreamEvent> StreamTurnAsync(
        string? conversationKey,
        string rawModel,
        List<ChatMessage> messages,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        if (!IsActive || string.IsNullOrWhiteSpace(BinaryPath))
            throw new InvalidOperationException("Antigravity CLI (agy) subsystem is not active on this server.");

        var model = StripPrefix(rawModel).Trim();
        if (string.IsNullOrEmpty(model))
            model = _cachedModels.FirstOrDefault()?.Id ?? "gemini-4-carbon-medium";

        var isPersistent = !string.IsNullOrWhiteSpace(conversationKey);
        var workerKey = isPersistent
            ? $"{conversationKey}::{model}"
            : $"ephemeral::{Guid.NewGuid():N}::{model}";

        AgyResidentWorker? worker = null;
        bool createdFresh = false;

        if (isPersistent && _workers.TryGetValue(workerKey, out var existing) && !existing.IsClosed)
        {
            worker = existing;
        }
        else
        {
            if (isPersistent && _workers.TryRemove(workerKey, out var stale))
                stale.Dispose();

            EvictIfOverCapacity(workerKey);

            worker = new AgyResidentWorker(
                key: workerKey,
                binaryPath: BinaryPath!,
                model: model,
                effort: IsOrchestratorModel(model) ? "default" : DefaultEffort,
                permissionMode: PermissionMode,
                workspaceDir: Directory.Exists(WorkspaceDir) ? WorkspaceDir : AppContext.BaseDirectory);

            if (isPersistent)
                _workers[workerKey] = worker;

            createdFresh = true;
        }

        var prompt = BuildPromptForWorker(messages, includeSystemAndHistory: createdFresh || worker.TurnCount == 0);

        try
        {
            await foreach (var evt in worker.ExecuteTurnAsync(prompt, ct).WithCancellation(ct))
            {
                yield return evt;
            }
        }
        finally
        {
            if (!isPersistent)
            {
                worker.Dispose();
            }
            else if (worker.IsClosed)
            {
                _workers.TryRemove(workerKey, out _);
                worker.Dispose();
            }
        }
    }

    private static string BuildPromptForWorker(List<ChatMessage> messages, bool includeSystemAndHistory)
    {
        var lastUser = messages.LastOrDefault(m => m.Role.Equals("user", StringComparison.OrdinalIgnoreCase));
        var userText = lastUser?.Content?.Trim() ?? "";

        if (!includeSystemAndHistory)
            return userText;

        var sb = new StringBuilder();
        var sys = messages.FirstOrDefault(m => m.Role.Equals("system", StringComparison.OrdinalIgnoreCase))?.Content?.Trim();
        if (!string.IsNullOrEmpty(sys))
        {
            sb.AppendLine("[Haven Companion Persona & Context]");
            sb.AppendLine(sys);
            sb.AppendLine("[End Context]");
            sb.AppendLine();
        }

        // Include prior turns if user switched mid-conversation from local haven-cpp -> agy
        var prior = messages
            .Where(m => !ReferenceEquals(m, lastUser) &&
                        (m.Role.Equals("user", StringComparison.OrdinalIgnoreCase) ||
                         m.Role.Equals("assistant", StringComparison.OrdinalIgnoreCase)))
            .TakeLast(12)
            .ToList();

        if (prior.Count > 0)
        {
            sb.AppendLine("[Prior Conversation History]");
            foreach (var p in prior)
            {
                var who = p.Role.Equals("user", StringComparison.OrdinalIgnoreCase) ? "User" : "Assistant";
                sb.AppendLine($"{who}: {p.Content}");
            }
            sb.AppendLine("[End History]");
            sb.AppendLine();
        }

        sb.Append(userText);
        return sb.ToString();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _sweepTimer.Dispose();
        RecycleAllWorkers();
        _refreshLock.Dispose();
    }
}

/// <summary>
/// IAiBackend adapter exposing the auto-detected AgyCliSubsystem through BackendManager.
/// </summary>
public sealed class AgyCliBackend : IAiBackend
{
    private readonly AgyCliSubsystem _subsystem;

    public AgyCliBackend(AgyCliSubsystem subsystem)
    {
        _subsystem = subsystem;
    }

    public Task<List<string>> ListModels()
    {
        if (!_subsystem.IsActive) return Task.FromResult(new List<string>());
        return Task.FromResult(_subsystem.GetModelsSnapshot().Select(m => m.Id).ToList());
    }

    public async IAsyncEnumerable<string> StreamChat(
        string model,
        List<ChatMessage> messages,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        await foreach (var evt in _subsystem.StreamTurnAsync(null, model, messages, ct).WithCancellation(ct))
        {
            if (evt.Kind == "delta" && !string.IsNullOrEmpty(evt.Text))
                yield return evt.Text;
            else if (evt.Kind == "error")
                throw new InvalidOperationException(evt.Text);
        }
    }

    public async Task<JsonElement> ChatWithTools(
        string model,
        List<ChatMessage> messages,
        JsonElement tools,
        CancellationToken ct = default)
    {
        var sb = new StringBuilder();
        await foreach (var delta in StreamChat(model, messages, ct).WithCancellation(ct))
            sb.Append(delta);

        var json = JsonSerializer.Serialize(new { role = "assistant", content = sb.ToString() });
        return JsonDocument.Parse(json).RootElement.Clone();
    }
}

/// <summary>
/// Persistent resident `agy --print= --input-format stream-json --output-format stream-json` process.
/// Keeps a warm CLI session alive across turns via stdin/stdout NDJSON.
/// </summary>
internal sealed class AgyResidentWorker : IDisposable
{
    private readonly string _key;
    private readonly string _binaryPath;
    private readonly string _model;
    private readonly string _effort;
    private readonly string _permissionMode;
    private readonly string _workspaceDir;

    private readonly SemaphoreSlim _turnLock = new(1, 1);
    private readonly TaskCompletionSource<bool> _initTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly ConcurrentQueue<string> _stderrRing = new();

    private Process? _proc;
    private StreamWriter? _stdin;
    private Channel<AgyStreamEvent>? _activeChannel;
    private StringBuilder? _activeResponse;
    private bool _activeYieldedAny;
    private TaskCompletionSource<bool>? _activeTurnTcs;
    private readonly object _turnStateLock = new();

    private DateTimeOffset _lastActivityUtc = DateTimeOffset.UtcNow;
    private volatile bool _isClosed;
    private volatile bool _isBusy;
    private int _turnCount;

    public int Pid { get; private set; }
    public string? AgyConversationId { get; private set; }
    public bool IsClosed => _isClosed || (_proc?.HasExited ?? true);
    public bool IsBusy => _isBusy;
    public int TurnCount => _turnCount;
    public double IdleSeconds => (DateTimeOffset.UtcNow - _lastActivityUtc).TotalSeconds;

    public AgyResidentWorker(
        string key,
        string binaryPath,
        string model,
        string effort,
        string permissionMode,
        string workspaceDir)
    {
        _key = key;
        _binaryPath = binaryPath;
        _model = model;
        _effort = effort;
        _permissionMode = permissionMode;
        _workspaceDir = workspaceDir;
        StartProcess();
    }

    public AgyWorkerSnapshot GetSnapshot() => new(
        Key: _key,
        Pid: Pid,
        Model: _model,
        AgyConversationId: AgyConversationId,
        PermissionMode: _permissionMode,
        IsBusy: IsBusy,
        TurnCount: _turnCount,
        IdleSeconds: IdleSeconds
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

        psi.ArgumentList.Add("--print=");
        psi.ArgumentList.Add("--input-format");
        psi.ArgumentList.Add("stream-json");
        psi.ArgumentList.Add("--output-format");
        psi.ArgumentList.Add("stream-json");
        psi.ArgumentList.Add("--model");
        psi.ArgumentList.Add(_model);

        if (!string.IsNullOrEmpty(_effort) && !_effort.Equals("default", StringComparison.OrdinalIgnoreCase))
        {
            psi.ArgumentList.Add("--effort");
            psi.ArgumentList.Add(_effort);
        }

        switch (_permissionMode.ToLowerInvariant())
        {
            case "sandbox":
                psi.ArgumentList.Add("--sandbox");
                break;
            case "plan":
                psi.ArgumentList.Add("--mode");
                psi.ArgumentList.Add("plan");
                break;
            case "accept-edits":
                psi.ArgumentList.Add("--mode");
                psi.ArgumentList.Add("accept-edits");
                break;
            case "auto":
                psi.ArgumentList.Add("--mode");
                psi.ArgumentList.Add("auto");
                break;
            case "full":
                psi.ArgumentList.Add("--dangerously-skip-permissions");
                break;
            default:
                psi.ArgumentList.Add("--sandbox");
                break;
        }

        _proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start agy CLI process.");
        Pid = _proc.Id;
        _stdin = new StreamWriter(_proc.StandardInput.BaseStream, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false))
        {
            AutoFlush = true
        };

        Console.WriteLine($"[agy-subsystem] Spawned resident worker PID={Pid} model={_model} mode={_permissionMode}");

        _ = Task.Run(ReadStdoutLoopAsync);
        _ = Task.Run(ReadStderrLoopAsync);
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
                    var evType = root.TryGetProperty("event", out var evEl) ? evEl.GetString() : null;

                    if (evType == "init")
                    {
                        if (root.TryGetProperty("conversation_id", out var cidEl))
                            AgyConversationId = cidEl.GetString();
                        _initTcs.TrySetResult(true);
                        continue;
                    }

                    HandleTurnJson(evType, root);
                }
                catch
                {
                    // Ignore non-JSON stdout diagnostic lines
                }
            }
        }
        catch { }
        finally
        {
            _isClosed = true;
            var stderrSummary = string.Join(" | ", _stderrRing.ToArray().TakeLast(4));
            var errMsg = string.IsNullOrWhiteSpace(stderrSummary)
                ? $"agy worker (PID {Pid}) exited unexpectedly."
                : $"agy worker (PID {Pid}) exited: {stderrSummary}";

            _initTcs.TrySetException(new InvalidOperationException(errMsg));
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

    private void HandleTurnJson(string? evType, JsonElement root)
    {
        lock (_turnStateLock)
        {
            var ch = _activeChannel;
            if (ch == null) return;

            if (evType == "step_update" && root.TryGetProperty("step_update", out var upd) && upd.ValueKind == JsonValueKind.Object)
            {
                // Surface live AGY tool calls to Web UI & Haven AI Studio (Android)
                string? toolName = null;
                string? toolArgs = null;
                if (upd.TryGetProperty("tool_name", out var tn) && tn.ValueKind == JsonValueKind.String)
                    toolName = tn.GetString();
                else if (upd.TryGetProperty("tool_call", out var tc) && tc.ValueKind == JsonValueKind.Object)
                {
                    if (tc.TryGetProperty("name", out var tcn)) toolName = tcn.GetString();
                    if (tc.TryGetProperty("args", out var tca)) toolArgs = tca.GetRawText();
                }
                else if (upd.TryGetProperty("call", out var call) && call.ValueKind == JsonValueKind.Object)
                {
                    if (call.TryGetProperty("name", out var cn)) toolName = cn.GetString();
                    if (call.TryGetProperty("args", out var ca)) toolArgs = ca.GetRawText();
                }

                if (!string.IsNullOrWhiteSpace(toolName))
                {
                    ch.Writer.TryWrite(new AgyStreamEvent("tool_call", toolName!, toolName, toolArgs));
                }

                var stepType = upd.TryGetProperty("step_type", out var stEl) ? stEl.GetString() : null;
                if (stepType == "agent_response" && upd.TryGetProperty("text_delta", out var deltaEl) && deltaEl.ValueKind == JsonValueKind.String)
                {
                    var delta = deltaEl.GetString() ?? "";
                    if (!string.IsNullOrEmpty(delta) && !delta.Contains("(Done - no text output)", StringComparison.Ordinal))
                    {
                        _activeYieldedAny = true;
                        _activeResponse?.Append(delta);
                        ch.Writer.TryWrite(new AgyStreamEvent("delta", delta));
                    }
                }
            }
            else if (evType == "result")
            {
                string finalResp = "";
                if (root.TryGetProperty("result", out var resEl) && resEl.ValueKind == JsonValueKind.Object &&
                    resEl.TryGetProperty("response", out var respEl) && respEl.ValueKind == JsonValueKind.String)
                {
                    finalResp = respEl.GetString() ?? "";
                }

                if (finalResp.Trim() == "(Done - no text output)")
                    finalResp = "";

                var accumulated = _activeResponse?.ToString() ?? "";
                if (!_activeYieldedAny && !string.IsNullOrEmpty(finalResp))
                {
                    _activeYieldedAny = true;
                    ch.Writer.TryWrite(new AgyStreamEvent("delta", finalResp));
                }
                else if (_activeYieldedAny && finalResp.Length > accumulated.Length && finalResp.StartsWith(accumulated, StringComparison.Ordinal))
                {
                    var tail = finalResp[accumulated.Length..];
                    if (!string.IsNullOrEmpty(tail))
                        ch.Writer.TryWrite(new AgyStreamEvent("delta", tail));
                }

                ch.Writer.TryComplete();
                _activeTurnTcs?.TrySetResult(true);
                _activeChannel = null;
                _activeResponse = null;
                _activeTurnTcs = null;
            }
            else if (evType == "error")
            {
                var errText = root.TryGetProperty("error", out var eEl) ? eEl.ToString() : "agy CLI reported an error.";
                ch.Writer.TryWrite(new AgyStreamEvent("error", errText));
                ch.Writer.TryComplete();
                _activeTurnTcs?.TrySetResult(false);
                _activeChannel = null;
                _activeResponse = null;
                _activeTurnTcs = null;
            }
        }
    }

    private void FailActiveTurn(string message)
    {
        lock (_turnStateLock)
        {
            if (_activeChannel != null)
            {
                _activeChannel.Writer.TryWrite(new AgyStreamEvent("error", message));
                _activeChannel.Writer.TryComplete();
                _activeTurnTcs?.TrySetResult(false);
                _activeChannel = null;
                _activeResponse = null;
                _activeTurnTcs = null;
            }
        }
    }

    public async IAsyncEnumerable<AgyStreamEvent> ExecuteTurnAsync(
        string prompt,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        await _turnLock.WaitAsync(ct);
        _isBusy = true;
        try
        {
            // Wait for agy init handshake (up to 30s)
            using (var initTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                initTimeout.CancelAfter(TimeSpan.FromSeconds(30));
                await _initTcs.Task.WaitAsync(initTimeout.Token);
            }

            if (IsClosed || _stdin == null)
                throw new InvalidOperationException($"agy worker (PID {Pid}) is closed.");

            var channel = Channel.CreateUnbounded<AgyStreamEvent>(new UnboundedChannelOptions { SingleWriter = false, SingleReader = true });
            var turnTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

            lock (_turnStateLock)
            {
                _activeChannel = channel;
                _activeResponse = new StringBuilder();
                _activeYieldedAny = false;
                _activeTurnTcs = turnTcs;
            }

            var payload = JsonSerializer.Serialize(new
            {
                @event = "user",
                message = new { content = prompt }
            });
            await _stdin.WriteLineAsync(payload);
            await _stdin.FlushAsync(ct);
            _lastActivityUtc = DateTimeOffset.UtcNow;
            Interlocked.Increment(ref _turnCount);

            using var cancelReg = ct.Register(() =>
            {
                FailActiveTurn("Turn cancelled by client.");
                Dispose();
            });

            await foreach (var evt in channel.Reader.ReadAllAsync(ct))
            {
                yield return evt;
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
        _isClosed = true;
        try { _stdin?.Dispose(); } catch { }
        try
        {
            if (_proc != null && !_proc.HasExited)
                _proc.Kill(entireProcessTree: true);
        }
        catch { }
        try { _proc?.Dispose(); } catch { }
    }
}
