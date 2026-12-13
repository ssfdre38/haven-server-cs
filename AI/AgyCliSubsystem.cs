using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using AshServer.Models;

namespace AshServer.AI;

public sealed record AgyModelEntry(string Id, string Label);

public sealed record AgyModelGroup(
    string Id,
    string Label,
    List<string> Efforts,
    Dictionary<string, string> Variants // effort (lowercase) -> exact raw agy model ID
);

public sealed record AgyQuotaEntry(
    string Family,
    string Window,
    string Remaining,
    string? ResetsAtUtc
);

public sealed record AgyCatalogDiff(
    List<string> Added,
    List<string> Removed,
    DateTimeOffset SyncedAtUtc,
    string Reason,
    string CatalogVersion,
    int TotalModels
);

public sealed record AgyStreamEvent(
    string Kind, // "delta" | "tool_call" | "warning" | "error" | "permission_request" | "permission_resolved"
    string Text,
    string? ToolName = null,
    string? ToolArgs = null,
    AgyPermissionRequest? Permission = null
);

public sealed record AgyWorkerSnapshot(
    string Key,
    int Pid,
    string Model,
    string? AgyConversationId,
    string PermissionMode,
    bool IsBusy,
    int TurnCount,
    double IdleSeconds,
    string Transport = "acp"
);

/// <summary>
/// Auto-detecting Antigravity CLI (agy) Subsystem for haven-server-cs.
/// - Auto-detects agy / agy.exe on host boot (dormant with zero overhead if absent).
/// - On startup: checks binary, verifies login/auth & quota (`agy usage`), syncs grouped models
///   (`agy models`), and immediately enters SLEEP mode with zero background polling timers.
/// - Wakes automatically on demand when active on the UI or backend (model listing, WebSocket,
///   tab focus, AGY chat turn, or manual wake), re-verifying auth & models only when stale,
///   unauthenticated, or binary/settings changed, then returns to sleep after idle timeout.
/// - Groups raw effort-suffixed CLI models (e.g. gemini-4-neon-low/medium/high/xhigh) into clean
///   base models with a per-turn Thinking Effort picker while keeping 100% raw-ID compatibility.
/// </summary>
public sealed class AgyCliSubsystem : IDisposable
{
    public const string ModelPrefix = "agy:";
    public const int VirtualBackendId = -100;

    private static readonly string[] EffortOrder = ["none", "low", "medium", "high", "xhigh", "max"];
    private static readonly Regex EffortIdSuffixRegex = new(@"-(none|low|medium|high|xhigh|max)$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex EffortLabelSuffixRegex = new(@"\s*\((none|low|medium|high|xhigh|max)\)\s*$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly AgyModelEntry[] BootstrapFallbackModels =
    [
        new("gemini-4-neon-low", "Gemini 4 Neon (Low)"),
        new("gemini-4-neon-medium", "Gemini 4 Neon (Medium)"),
        new("gemini-4-neon-high", "Gemini 4 Neon (High)"),
        new("gemini-4-neon-xhigh", "Gemini 4 Neon (XHigh)"),
        new("gemini-4-carbon-low", "Gemini 4 Carbon (Low)"),
        new("gemini-4-carbon-medium", "Gemini 4 Carbon (Medium)"),
        new("gemini-4-carbon-high", "Gemini 4 Carbon (High)"),
        new("gemini-4-hydrogen-low", "Gemini 4 Hydrogen (Low)"),
        new("gemini-4-hydrogen-medium", "Gemini 4 Hydrogen (Medium)"),
        new("gemini-4-hydrogen-high", "Gemini 4 Hydrogen (High)"),
        new("gemini-pro-orchestrator", "Orchestrator (Carbon)"),
        new("claude-opus-5-5-medium", "Claude Opus 5.5 (Medium)"),
        new("claude-opus-5-5-high", "Claude Opus 5.5 (High)"),
        new("claude-sonnet-5-5-medium", "Claude Sonnet 5.5 (Medium)"),
        new("claude-sonnet-5-5-high", "Claude Sonnet 5.5 (High)")
    ];

    private static readonly HashSet<string> ValidPermissionModes = new(StringComparer.OrdinalIgnoreCase)
    {
        "ask", "sandbox", "plan", "accept-edits", "auto", "full"
    };

    private static readonly HashSet<string> ValidTransportModes = new(StringComparer.OrdinalIgnoreCase)
    {
        "acp", "print"
    };

    private static readonly HashSet<string> ValidEfforts = new(StringComparer.OrdinalIgnoreCase)
    {
        "default", "none", "low", "medium", "high", "xhigh", "max"
    };

    private static readonly Regex DiscontinuedErrorRegex = new(
        @"(model[^\n]*(not found|unknown|invalid|deprecated|discontinued|unsupported|unavailable|retired)|no longer available|unsupported model)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex AuthErrorRegex = new(
        @"(not\s+logged\s+in|not\s+authenticated|unauthenticated|unauthorized|login\s+required|please\s+login|run\s+.*agy\s+login|sign\s+in\s+to|auth(?:entication)?\s+(failed|expired|required)|invalid\s+credentials|\b401\b)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private readonly IConfiguration _config;
    private AshServer.Mcp.HavenMcpServer? _havenMcpServer;
    private Func<string>? _havenLocalBaseUrlProvider;
    private readonly SemaphoreSlim _workerCreateLock = new(1, 1);
    private readonly ConcurrentDictionary<string, IAgyWorker> _workers = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, (AgyPermissionRequest Request, TaskCompletionSource<string> Tcs)> _pendingApprovals = new(StringComparer.Ordinal);
    private readonly Timer _maintenanceTimer;
    private readonly SemaphoreSlim _refreshLock = new(1, 1);
    private readonly object _refreshSync = new();
    private readonly object _lifecycleLock = new();
    private Task<List<AgyModelEntry>>? _inFlightRefresh;

    private volatile List<AgyModelEntry> _cachedModels = [.. BootstrapFallbackModels];
    private volatile List<AgyModelGroup> _cachedGroups = BuildModelGroups([.. BootstrapFallbackModels]);
    private volatile List<AgyQuotaEntry> _quotaEntries = [];
    private volatile string _catalogSource = "fallback"; // "live" | "disk_cache" | "fallback"
    private volatile string _catalogVersion = "";
    private volatile string _lifecycleState = "dormant"; // "dormant" | "paused" | "checking" | "sleeping" | "awake"
    private volatile bool _isChecking;
    private volatile string _authState = "unknown";      // "unknown" | "authenticated" | "unauthenticated" | "error"
    private volatile string _authMessage = "Pending startup check";
    private volatile string? _lastSyncError;
    private volatile string? _lastWakeReason;
    private volatile AgyCatalogDiff? _lastChangeDiff;
    private DateTimeOffset _lastModelRefreshUtc = DateTimeOffset.MinValue;
    private DateTimeOffset _lastAuthCheckUtc = DateTimeOffset.MinValue;
    private DateTimeOffset _lastProbeUtc = DateTimeOffset.MinValue;
    private DateTimeOffset _lastActivityUtc = DateTimeOffset.MinValue;
    private DateTimeOffset _lastSleepUtc = DateTimeOffset.MinValue;
    private DateTime _lastKnownBinaryWriteUtc = DateTime.MinValue;
    private DateTime _lastKnownSettingsWriteUtc = DateTime.MinValue;
    private bool _hasCompletedLiveSync;
    private bool _timerArmed;
    private bool _disposed;

    public event Action<AgyCatalogDiff>? CatalogChanged;

    public bool IsDetected { get; private set; }
    public string? BinaryPath { get; private set; }
    public bool Enabled { get; private set; }
    public string TransportMode { get; private set; } = "acp";
    public string PermissionMode { get; private set; } = "sandbox";
    public string DefaultEffort { get; private set; } = "default";
    public string WorkspaceDir { get; private set; } = AgyPolicyBuilder.GetDefaultWorkspaceDir();
    public bool AdminOnly { get; private set; } = true;
    public bool ProtectHavenFiles { get; private set; } = true;
    public List<string> AdditionalDirs { get; private set; } = [];
    public List<string> AllowRules { get; private set; } = [];
    public List<string> AskRules { get; private set; } = [];
    public List<string> DenyRules { get; private set; } = [];
    public string PolicySettingsPath { get; private set; } = AgyPolicyBuilder.GetPolicySettingsPath();
    public int MaxWorkers { get; private set; } = 4;
    public int IdleTimeoutMinutes { get; private set; } = 15;
    public int ModelSyncIntervalMinutes { get; private set; } = 30;
    public string CacheFilePath { get; private set; }
    public string UploadsDirPath { get; private set; }

    public bool IsActive => IsDetected && Enabled && !string.IsNullOrWhiteSpace(BinaryPath);
    public bool IsHavenMcpAttached => _havenMcpServer != null && _havenLocalBaseUrlProvider != null;
    public string? HavenMcpUrl
    {
        get
        {
            var baseUrl = _havenLocalBaseUrlProvider?.Invoke()?.TrimEnd('/');
            return _havenMcpServer != null && !string.IsNullOrWhiteSpace(baseUrl) ? $"{baseUrl}/mcp" : null;
        }
    }
    public string LifecycleState => _lifecycleState;
    public bool IsChecking => _isChecking;
    public bool IsSleeping => _lifecycleState == "sleeping";
    public string AuthState => _authState;
    public bool IsAuthenticated => _authState == "authenticated";
    public bool CanServeModels => IsActive && _authState != "unauthenticated";
    public bool IsReady => CanServeModels && (_hasCompletedLiveSync || _cachedGroups.Count > 0);
    public string AuthMessage => _authMessage;
    public IReadOnlyList<AgyQuotaEntry> QuotaSnapshot => _quotaEntries;
    public IAiBackend Backend { get; }

    public AgyCliSubsystem(IConfiguration config)
    {
        _config = config;
        Backend = new AgyCliBackend(this);
        CacheFilePath = ResolveCacheFilePath(config);
        UploadsDirPath = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(CacheFilePath)) ?? AppContext.BaseDirectory, "agy_uploads");
        LoadSettingsFromConfig();
        LoadDiskCacheIfPresent();
        _cachedGroups = BuildModelGroups(_cachedModels);
        _catalogVersion = ComputeCatalogVersion(_cachedModels);
        // Idle timer starts PARKED (zero ticks while dormant or sleeping).
        _maintenanceTimer = new Timer(_ => OnIdleMonitorTick(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
    }

    private static string ResolveCacheFilePath(IConfiguration config)
    {
        var configured = config["AgySubsystem:ModelCachePath"]?.Trim();
        if (!string.IsNullOrWhiteSpace(configured))
            return configured;

        var dbPath = config["DatabasePath"]?.Trim();
        if (!string.IsNullOrWhiteSpace(dbPath))
        {
            var dir = Path.GetDirectoryName(Path.GetFullPath(dbPath));
            if (!string.IsNullOrWhiteSpace(dir))
                return Path.Combine(dir, "agy_models_cache.json");
        }

        return Path.Combine(AppContext.BaseDirectory, "data", "agy_models_cache.json");
    }

    private static string GetAgySettingsFilePath()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return string.IsNullOrWhiteSpace(home)
            ? ""
            : Path.Combine(home, ".gemini", "antigravity-cli", "settings.json");
    }

    private void LoadSettingsFromConfig()
    {
        var transport = _config["AgySubsystem:TransportMode"]?.Trim().ToLowerInvariant();
        if (!string.IsNullOrEmpty(transport) && ValidTransportModes.Contains(transport))
            TransportMode = transport;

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
        ProtectHavenFiles = _config.GetValue("AgySubsystem:ProtectHavenFiles", true);
        MaxWorkers = Math.Clamp(_config.GetValue("AgySubsystem:MaxWorkers", 4), 1, 16);
        IdleTimeoutMinutes = Math.Clamp(_config.GetValue("AgySubsystem:IdleTimeoutMinutes", 15), 2, 120);
        ModelSyncIntervalMinutes = Math.Clamp(_config.GetValue("AgySubsystem:ModelSyncIntervalMinutes", 30), 5, 1440);

        AdditionalDirs = ReadConfigStringList("AgySubsystem:AdditionalDirs")
            .Where(d => !string.IsNullOrWhiteSpace(d))
            .Select(d => d.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        AllowRules = AgyPolicyBuilder.NormalizeRules(ReadConfigStringList("AgySubsystem:AllowRules"));
        AskRules = AgyPolicyBuilder.NormalizeRules(ReadConfigStringList("AgySubsystem:AskRules"));
        DenyRules = AgyPolicyBuilder.NormalizeRules(ReadConfigStringList("AgySubsystem:DenyRules"));

        SyncIsolatedPolicyFile();
    }

    private List<string> ReadConfigStringList(string key)
    {
        var sec = _config.GetSection(key);
        var vals = sec.GetChildren().Select(c => c.Value).Where(v => !string.IsNullOrWhiteSpace(v)).Cast<string>().ToList();
        if (vals.Count > 0) return vals;
        var raw = _config[key];
        if (!string.IsNullOrWhiteSpace(raw))
            return raw.Split(['\r', '\n', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
        return [];
    }

    public void AttachHavenMcp(AshServer.Mcp.HavenMcpServer mcpServer, string localBaseUrl) =>
        AttachHavenMcp(mcpServer, () => localBaseUrl);

    public void AttachHavenMcp(AshServer.Mcp.HavenMcpServer mcpServer, Func<string> localBaseUrlProvider)
    {
        _havenMcpServer = mcpServer;
        _havenLocalBaseUrlProvider = localBaseUrlProvider;
        Console.WriteLine($"[agy-subsystem] Attached native Haven MCP bridge ({HavenMcpUrl}) for resident ACP workers.");
    }

    public void SyncIsolatedPolicyFile()
    {
        try
        {
            var extraRoots = new List<string>();
            var dbPath = _config["DatabasePath"]?.Trim();
            if (!string.IsNullOrWhiteSpace(dbPath))
            {
                try
                {
                    var dbDir = Path.GetDirectoryName(Path.GetFullPath(dbPath));
                    if (!string.IsNullOrWhiteSpace(dbDir)) extraRoots.Add(dbDir);
                }
                catch { }
            }
            var oauthDir = _config["GoogleOAuth:DataDir"]?.Trim();
            if (!string.IsNullOrWhiteSpace(oauthDir))
            {
                try { extraRoots.Add(Path.GetFullPath(oauthDir)); } catch { }
            }
            var uploadsDir = _config["UploadsDir"] ?? _config["Uploads:Directory"];
            if (!string.IsNullOrWhiteSpace(uploadsDir))
            {
                try { extraRoots.Add(Path.GetFullPath(uploadsDir.Trim())); } catch { }
            }

            var json = AgyPolicyBuilder.BuildPolicySettingsJson(
                PermissionMode,
                ProtectHavenFiles,
                AllowRules,
                AskRules,
                DenyRules,
                extraRoots);
            PolicySettingsPath = AgyPolicyBuilder.WriteIsolatedPolicyFile(json);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[agy-subsystem] Failed writing isolated policy file: {ex.Message}");
        }
    }

    public List<object> GetPendingApprovalsSnapshot(int? ownerUserId = null, bool isAdmin = false)
    {
        return _pendingApprovals.Values
            .Select(v => v.Request)
            .Where(r => isAdmin || (ownerUserId.HasValue && r.OwnerUserId == ownerUserId.Value))
            .OrderBy(r => r.CreatedAtUtc)
            .Select(r => (object)new
            {
                approval_id = r.ApprovalId,
                conversation_id = r.ConversationId,
                owner_user_id = r.OwnerUserId,
                tool_call_id = r.ToolCallId,
                tool_name = r.ToolName,
                kind = r.Kind,
                title = r.Title,
                path = r.Path,
                diff_old = r.DiffOld,
                diff_new = r.DiffNew,
                args = r.ArgsJson,
                suggested_rule = AgyPolicyBuilder.SuggestRuleForRequest(r),
                options = r.Options.Select(o => new { option_id = o.OptionId, name = o.Name, kind = o.Kind }).ToList(),
                created_at_utc = r.CreatedAtUtc.ToString("o")
            })
            .ToList();
    }

    public (bool Ok, string Message, string? SavedRule) ResolvePermission(
        string approvalId,
        string? optionId,
        bool approve,
        int actorUserId,
        bool actorIsAdmin,
        bool rememberRule = false)
    {
        if (!_pendingApprovals.TryGetValue(approvalId, out var entry))
            return (false, $"Pending approval '{approvalId}' was not found or already resolved.", null);

        if (!actorIsAdmin && entry.Request.OwnerUserId != actorUserId)
            return (false, "You are not authorized to resolve this permission request.", null);

        if (rememberRule && !actorIsAdmin)
            return (false, "Administrator privileges are required to save persistent AGY allow/deny rules.", null);

        if (!_pendingApprovals.TryRemove(approvalId, out entry))
            return (false, $"Pending approval '{approvalId}' was already resolved.", null);

        var req = entry.Request;
        string chosen;
        if (!string.IsNullOrWhiteSpace(optionId) &&
            req.Options.Any(o => o.OptionId.Equals(optionId, StringComparison.OrdinalIgnoreCase)))
        {
            chosen = req.Options.First(o => o.OptionId.Equals(optionId, StringComparison.OrdinalIgnoreCase)).OptionId;
        }
        else if (approve)
        {
            chosen = req.Options.FirstOrDefault(o => o.Kind.Contains("allow", StringComparison.OrdinalIgnoreCase))?.OptionId
                ?? req.Options.FirstOrDefault()?.OptionId ?? "allow";
        }
        else
        {
            chosen = req.Options.FirstOrDefault(o => o.Kind.Contains("reject", StringComparison.OrdinalIgnoreCase) || o.OptionId.Equals("deny", StringComparison.OrdinalIgnoreCase))?.OptionId
                ?? req.Options.LastOrDefault()?.OptionId ?? "deny";
        }

        string? savedRule = null;
        if (rememberRule)
        {
            var suggested = AgyPolicyBuilder.SuggestRuleForRequest(req);
            if (!string.IsNullOrEmpty(suggested))
            {
                if (approve)
                {
                    AllowRules = AgyPolicyBuilder.NormalizeRules(AllowRules.Append(suggested));
                }
                else
                {
                    DenyRules = AgyPolicyBuilder.NormalizeRules(DenyRules.Append(suggested));
                }
                SyncIsolatedPolicyFile();
                PersistSettingsToConfigJson();
                savedRule = suggested;
            }
        }

        entry.Tcs.TrySetResult(chosen);
        return (true, approve ? $"Approved '{req.ToolName}' ({chosen})." : $"Denied '{req.ToolName}' ({chosen}).", savedRule);
    }

    /// <summary>
    /// Collapses effort-suffixed raw CLI models (e.g. gemini-4-neon-low/medium/high/xhigh) into
    /// unified base model groups with ordered supported thinking levels.
    /// </summary>
    public static List<AgyModelGroup> BuildModelGroups(IReadOnlyList<AgyModelEntry> rawModels)
    {
        var order = new List<string>();
        var groupMap = new Dictionary<string, (string BaseId, string BaseLabel, Dictionary<string, string> Variants, AgyModelEntry FirstRaw)>(StringComparer.OrdinalIgnoreCase);

        foreach (var entry in rawModels)
        {
            var m = EffortIdSuffixRegex.Match(entry.Id);
            if (m.Success)
            {
                var effort = m.Groups[1].Value.ToLowerInvariant();
                var baseId = entry.Id[..m.Index];
                var baseLabel = EffortLabelSuffixRegex.Replace(entry.Label, "").Trim();
                if (string.IsNullOrWhiteSpace(baseLabel)) baseLabel = baseId;

                if (!groupMap.TryGetValue(baseId, out var grp))
                {
                    grp = (baseId, baseLabel, new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase), entry);
                    groupMap[baseId] = grp;
                    order.Add(baseId);
                }
                grp.Variants[effort] = entry.Id;
            }
            else
            {
                if (!groupMap.ContainsKey(entry.Id))
                {
                    groupMap[entry.Id] = (entry.Id, entry.Label, new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase), entry);
                    order.Add(entry.Id);
                }
            }
        }

        var result = new List<AgyModelGroup>(order.Count);
        foreach (var key in order)
        {
            var g = groupMap[key];
            if (g.Variants.Count >= 1)
            {
                var orderedEfforts = EffortOrder.Where(e => g.Variants.ContainsKey(e)).ToList();
                // Keep standalone single-effort models clean if only 1 effort exists, otherwise expose all efforts
                result.Add(new AgyModelGroup(
                    Id: g.BaseId,
                    Label: g.BaseLabel,
                    Efforts: orderedEfforts,
                    Variants: g.Variants
                ));
            }
            else
            {
                result.Add(new AgyModelGroup(
                    Id: g.BaseId,
                    Label: g.BaseLabel,
                    Efforts: [],
                    Variants: new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                ));
            }
        }
        return result;
    }

    private void LoadDiskCacheIfPresent()
    {
        try
        {
            if (!File.Exists(CacheFilePath)) return;
            using var doc = JsonDocument.Parse(File.ReadAllText(CacheFilePath));
            var root = doc.RootElement;
            if (!root.TryGetProperty("models", out var arr) || arr.ValueKind != JsonValueKind.Array)
                return;

            var loaded = new List<AgyModelEntry>();
            foreach (var item in arr.EnumerateArray())
            {
                var id = item.TryGetProperty("id", out var idEl) ? idEl.GetString()?.Trim() : null;
                var label = item.TryGetProperty("label", out var lbEl) ? lbEl.GetString()?.Trim() : null;
                if (!string.IsNullOrWhiteSpace(id))
                    loaded.Add(new AgyModelEntry(id, string.IsNullOrWhiteSpace(label) ? id : label));
            }

            if (loaded.Count > 0)
            {
                _cachedModels = loaded;
                _cachedGroups = BuildModelGroups(loaded);
                _catalogSource = "disk_cache";
                if (root.TryGetProperty("synced_at_utc", out var tsEl) &&
                    DateTimeOffset.TryParse(tsEl.GetString(), out var parsedTs))
                {
                    _lastModelRefreshUtc = parsedTs;
                }
            }
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[agy-subsystem] Could not read model cache '{CacheFilePath}': {ex.Message}");
        }
    }

    private void SaveDiskCache(List<AgyModelEntry> models, AgyCatalogDiff? diff)
    {
        try
        {
            var dir = Path.GetDirectoryName(Path.GetFullPath(CacheFilePath));
            if (!string.IsNullOrWhiteSpace(dir)) Directory.CreateDirectory(dir);

            var payload = new
            {
                catalog_version = _catalogVersion,
                synced_at_utc = _lastModelRefreshUtc.ToString("o"),
                binary_path = BinaryPath ?? "",
                models = models.Select(m => new { id = m.Id, label = m.Label }).ToList(),
                last_diff = diff == null ? null : new
                {
                    added = diff.Added,
                    removed = diff.Removed,
                    synced_at_utc = diff.SyncedAtUtc.ToString("o"),
                    reason = diff.Reason
                }
            };

            var tmpPath = CacheFilePath + ".tmp";
            File.WriteAllText(tmpPath, JsonSerializer.Serialize(payload, new JsonSerializerOptions { WriteIndented = true }));
            File.Move(tmpPath, CacheFilePath, overwrite: true);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[agy-subsystem] Failed to write model cache '{CacheFilePath}': {ex.Message}");
        }
    }

    private static string ComputeCatalogVersion(IEnumerable<AgyModelEntry> models)
    {
        var joined = string.Join("|", models.Select(m => m.Id).OrderBy(x => x, StringComparer.OrdinalIgnoreCase));
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(joined));
        return Convert.ToHexString(hash)[..12].ToLowerInvariant();
    }

    public Task InitializeAsync(CancellationToken ct = default)
    {
        var configuredMode = (_config["AgySubsystem:Enabled"] ?? "auto").Trim().ToLowerInvariant();
        BinaryPath = DetectAgyBinary(_config["AgySubsystem:BinaryPath"]);
        IsDetected = !string.IsNullOrWhiteSpace(BinaryPath);

        if (!IsDetected)
        {
            Enabled = false;
            _lifecycleState = "dormant";
            _authState = "unknown";
            _authMessage = "agy CLI not installed";
            Console.WriteLine("[agy-subsystem] agy CLI not detected on host — Antigravity subsystem dormant.");
            return Task.CompletedTask;
        }

        Enabled = configuredMode != "false" && configuredMode != "0" && configuredMode != "off";
        SnapshotWatchedFileTimestamps();

        Console.ForegroundColor = ConsoleColor.Cyan;
        Console.WriteLine($"[agy-subsystem] Detected Antigravity CLI: {BinaryPath}");
        Console.WriteLine($"[agy-subsystem] Subsystem {(Enabled ? "BOOT CHECK -> SLEEP" : "PAUSED (disabled in config)")} · mode={PermissionMode} · wake_ttl={ModelSyncIntervalMinutes}m · idle_sleep={IdleTimeoutMinutes}m · admin_only={AdminOnly}");
        Console.ResetColor();

        if (Enabled)
        {
            _isChecking = true;
            _lifecycleState = "checking";
            _ = Task.Run(() => RunStartupCheckAndSleepAsync());
        }
        else
        {
            _isChecking = false;
            _lifecycleState = "paused";
            _authMessage = "Subsystem paused in config";
        }

        return Task.CompletedTask;
    }

    private void ArmIdleTimer()
    {
        lock (_lifecycleLock)
        {
            if (_disposed || _timerArmed) return;
            _maintenanceTimer.Change(TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(1));
            _timerArmed = true;
        }
    }

    private void ParkIdleTimer()
    {
        lock (_lifecycleLock)
        {
            if (_disposed || !_timerArmed) return;
            _maintenanceTimer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            _timerArmed = false;
        }
    }

    private void EnterSleep(string reason)
    {
        bool transitioned;
        lock (_lifecycleLock)
        {
            if (_disposed || !IsActive || !_workers.IsEmpty) return;
            transitioned = _lifecycleState != "sleeping" || _lastSleepUtc == DateTimeOffset.MinValue;
            _lifecycleState = "sleeping";
            _lastSleepUtc = DateTimeOffset.UtcNow;
            if (_timerArmed)
            {
                _maintenanceTimer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
                _timerArmed = false;
            }
        }

        if (transitioned)
        {
            Console.WriteLine($"[agy-subsystem] Sleeping ({reason}) — auth={_authState}, {_cachedGroups.Count} model(s) cached. Zero background polling until UI/backend wakes it.");
        }
    }

    private async Task RunStartupCheckAndSleepAsync()
    {
        try
        {
            await RefreshModelsAsync("startup", CancellationToken.None);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[agy-subsystem] Startup check error: {ex.Message}");
        }
        finally
        {
            _isChecking = false;
            // Go straight to sleep unless UI/backend activity already woke us while the boot check was running
            if (!IsActive)
            {
                lock (_lifecycleLock)
                {
                    _lifecycleState = IsDetected ? "paused" : "dormant";
                }
            }
            else if (_lastActivityUtc == DateTimeOffset.MinValue && _workers.IsEmpty)
            {
                EnterSleep("startup_complete");
            }
            else
            {
                lock (_lifecycleLock)
                {
                    if (_lifecycleState == "checking" || _lifecycleState == "paused")
                        _lifecycleState = "awake";
                }
                ArmIdleTimer();
            }
        }
    }

    private bool ShouldRecheckOnWake(bool forceRecheck, out string reason)
    {
        if (forceRecheck)
        {
            reason = "manual_wake";
            return true;
        }

        try
        {
            if (!string.IsNullOrWhiteSpace(BinaryPath) && File.Exists(BinaryPath))
            {
                var binWrite = File.GetLastWriteTimeUtc(BinaryPath);
                if (binWrite != _lastKnownBinaryWriteUtc && _lastKnownBinaryWriteUtc != DateTime.MinValue)
                {
                    reason = "binary_updated";
                    return true;
                }
            }
        }
        catch { }

        try
        {
            var settingsPath = GetAgySettingsFilePath();
            if (!string.IsNullOrWhiteSpace(settingsPath) && File.Exists(settingsPath))
            {
                var stWrite = File.GetLastWriteTimeUtc(settingsPath);
                if (stWrite != _lastKnownSettingsWriteUtc && _lastKnownSettingsWriteUtc != DateTime.MinValue)
                {
                    reason = "settings_updated";
                    return true;
                }
            }
        }
        catch { }

        var now = DateTimeOffset.UtcNow;
        if ((_authState == "unauthenticated" || _authState == "error") &&
            (now - _lastAuthCheckUtc) >= TimeSpan.FromSeconds(30))
        {
            reason = "auth_recheck";
            return true;
        }

        if (!_hasCompletedLiveSync && _authState != "unauthenticated")
        {
            reason = "initial_wake_sync";
            return true;
        }

        if (_lastProbeUtc == DateTimeOffset.MinValue ||
            (now - _lastProbeUtc) >= TimeSpan.FromMinutes(ModelSyncIntervalMinutes))
        {
            reason = "wake_ttl_refresh";
            return true;
        }

        reason = "";
        return false;
    }

    /// <summary>
    /// Non-blocking signal from UI/backend activity (e.g. loading models, WebSocket connect).
    /// Wakes the subsystem from sleep, arms the idle sleep timer, and refreshes auth+models
    /// asynchronously ONLY if stale, unauthenticated, or binary/settings changed.
    /// </summary>
    public void NotifyActivity(string source)
    {
        if (_disposed || !IsActive) return;

        bool wokeFromSleep;
        lock (_lifecycleLock)
        {
            _lastActivityUtc = DateTimeOffset.UtcNow;
            _lastWakeReason = source;
            wokeFromSleep = _lifecycleState == "sleeping" || _lifecycleState == "paused";
            if (wokeFromSleep)
                _lifecycleState = "awake";
        }

        ArmIdleTimer();

        if (wokeFromSleep)
            Console.WriteLine($"[agy-subsystem] Woke up on activity ({source}).");

        if (ShouldRecheckOnWake(forceRecheck: false, out var checkReason))
        {
            var r = $"{source}:{checkReason}";
            _ = Task.Run(() => RefreshModelsAsync(r, CancellationToken.None));
        }
    }

    /// <summary>
    /// Awaited wake-up from UI focus, explicit Wake API, or before starting an AGY chat turn.
    /// Ensures auth &amp; models are fresh when stale/unauthenticated, then returns ready.
    /// </summary>
    public async Task<bool> WakeAsync(string source, bool forceRecheck = false, CancellationToken ct = default)
    {
        if (_disposed || !IsActive) return false;

        bool wokeFromSleep;
        lock (_lifecycleLock)
        {
            _lastActivityUtc = DateTimeOffset.UtcNow;
            _lastWakeReason = source;
            wokeFromSleep = _lifecycleState == "sleeping" || _lifecycleState == "paused";
            if (wokeFromSleep)
                _lifecycleState = "awake";
        }

        ArmIdleTimer();

        if (wokeFromSleep)
            Console.WriteLine($"[agy-subsystem] Woke up ({source}).");

        if (ShouldRecheckOnWake(forceRecheck, out var checkReason))
        {
            await RefreshModelsAsync($"{source}:{checkReason}", ct);
            return true;
        }

        return wokeFromSleep;
    }

    /// <summary>
    /// Explicitly puts the subsystem back to sleep immediately after recycling idle workers.
    /// </summary>
    public (bool Sleeping, int RecycledWorkers, int BusyWorkers) SleepNow(string reason = "manual")
    {
        int recycled = 0;
        int busy = 0;
        foreach (var kv in _workers.ToArray())
        {
            if (kv.Value.IsBusy)
            {
                busy++;
                continue;
            }
            if (_workers.TryRemove(kv.Key, out var worker))
            {
                worker.Dispose();
                recycled++;
            }
        }

        if (busy == 0 && IsActive)
        {
            EnterSleep(reason);
        }

        return (_lifecycleState == "sleeping", recycled, busy);
    }

    private void SnapshotWatchedFileTimestamps()
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(BinaryPath) && File.Exists(BinaryPath))
                _lastKnownBinaryWriteUtc = File.GetLastWriteTimeUtc(BinaryPath);
        }
        catch { }

        try
        {
            var settingsPath = GetAgySettingsFilePath();
            if (!string.IsNullOrWhiteSpace(settingsPath) && File.Exists(settingsPath))
                _lastKnownSettingsWriteUtc = File.GetLastWriteTimeUtc(settingsPath);
        }
        catch { }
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
    public IReadOnlyList<AgyModelGroup> GetModelGroupsSnapshot() => _cachedGroups;

    public Task<List<AgyModelEntry>> RefreshModelsAsync(CancellationToken ct = default) =>
        RefreshModelsAsync("manual", ct);

    public Task<List<AgyModelEntry>> RefreshModelsAsync(string reason, CancellationToken ct = default)
    {
        if (!IsDetected || string.IsNullOrWhiteSpace(BinaryPath))
            return Task.FromResult<List<AgyModelEntry>>([.. _cachedModels]);

        Task<List<AgyModelEntry>> task;
        lock (_refreshSync)
        {
            if (_inFlightRefresh == null || _inFlightRefresh.IsCompleted)
            {
                _inFlightRefresh = RefreshModelsCoreAsync(reason);
            }
            task = _inFlightRefresh;
        }
        return task.WaitAsync(ct);
    }

    private async Task<List<AgyModelEntry>> RefreshModelsCoreAsync(string reason)
    {
        await _refreshLock.WaitAsync();
        string prevState;
        bool isInitialColdCheck;
        lock (_lifecycleLock)
        {
            prevState = _lifecycleState;
            _isChecking = true;
            // Only display lifecycle_state="checking" before the first live sync finishes
            // (or when transitioning from dormant/paused); once active & synced, stay "awake"
            // with checking=true so the UI never regresses to a stuck "CHECKING" badge.
            isInitialColdCheck = !_hasCompletedLiveSync && _lastProbeUtc == DateTimeOffset.MinValue;
            if (IsActive && (isInitialColdCheck || _lifecycleState == "dormant" || _lifecycleState == "paused"))
                _lifecycleState = "checking";
        }

        try
        {
            var prevAuthState = _authState;

            // Run `agy usage` (auth & quota) and `agy models` (catalog) in parallel so boot/wake
            // checks finish in ~half the wall-clock time instead of blocking sequentially.
            var authTask = CheckAuthAndUsageAsync(reason);
            var modelsTask = ProbeModelsCliAsync(reason);
            await Task.WhenAll(authTask, modelsTask);

            var modelsProbe = modelsTask.Result;
            _lastProbeUtc = DateTimeOffset.UtcNow;

            if (_authState == "unauthenticated" || modelsProbe.Unauthenticated)
            {
                _authState = "unauthenticated";
                _authMessage = "Not signed in — run 'agy login' on this host";
                _quotaEntries = [];
                _lastSyncError = _authMessage;
                SnapshotWatchedFileTimestamps();

                if (prevAuthState == "authenticated")
                {
                    var authDropDiff = new AgyCatalogDiff(
                        Added: [],
                        Removed: _cachedModels.Select(m => ModelPrefix + m.Id).ToList(),
                        SyncedAtUtc: _lastProbeUtc,
                        Reason: $"{reason}:unauthenticated",
                        CatalogVersion: _catalogVersion,
                        TotalModels: 0);
                    try { CatalogChanged?.Invoke(authDropDiff); }
                    catch { }
                }

                return [];
            }

            if (modelsProbe.Error != null)
            {
                _lastSyncError = modelsProbe.Error;
                Console.Error.WriteLine($"[agy-subsystem] {_lastSyncError} (keeping {_cachedModels.Count} cached models)");
                return [.. _cachedModels];
            }

            if (modelsProbe.Models.Count == 0)
            {
                _lastSyncError = "agy models returned 0 parseable models (keeping cached catalog).";
                Console.Error.WriteLine($"[agy-subsystem] {_lastSyncError}");
                return [.. _cachedModels];
            }

            // If `agy models` succeeded while `agy usage` had a transient issue, confirm auth is working
            if (_authState != "authenticated")
            {
                _authState = "authenticated";
                _authMessage = "Authenticated (verified via agy models)";
                _lastAuthCheckUtc = DateTimeOffset.UtcNow;
            }

            var authRecovered = prevAuthState == "unauthenticated" && _authState == "authenticated";
            ApplyDiscoveredModels(modelsProbe.Models, reason, forceNotify: authRecovered);
        }
        catch (Exception ex)
        {
            _lastSyncError = ex.Message;
            _lastProbeUtc = DateTimeOffset.UtcNow;
            Console.Error.WriteLine($"[agy-subsystem] Probe/sync warning (keeping cached catalog): {ex.Message}");
        }
        finally
        {
            lock (_lifecycleLock)
            {
                _isChecking = false;
                if (_lifecycleState == "checking")
                {
                    if (!IsActive)
                        _lifecycleState = IsDetected ? "paused" : "dormant";
                    else if (reason == "startup" && _lastActivityUtc == DateTimeOffset.MinValue && _workers.IsEmpty)
                        _lifecycleState = "sleeping";
                    else
                        _lifecycleState = prevState == "sleeping" && _lastActivityUtc == DateTimeOffset.MinValue ? "sleeping" : "awake";
                }
            }
            _refreshLock.Release();
        }

        return [.. _cachedModels];
    }

    private sealed record ModelsCliProbeResult(List<AgyModelEntry> Models, bool Unauthenticated, string? Error);

    private async Task<ModelsCliProbeResult> ProbeModelsCliAsync(string reason)
    {
        Process? proc = null;
        try
        {
            using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(25));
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

            proc = Process.Start(psi);
            if (proc == null)
                return new ModelsCliProbeResult([], false, "Failed to spawn agy models process.");

            var stdoutTask = proc.StandardOutput.ReadToEndAsync(timeoutCts.Token);
            var stderrTask = proc.StandardError.ReadToEndAsync(timeoutCts.Token);
            await proc.WaitForExitAsync(timeoutCts.Token);

            var stdout = await stdoutTask;
            var stderr = await stderrTask;

            if (proc.ExitCode != 0)
            {
                var combined = $"{stderr}\n{stdout}".Trim();
                if (AuthErrorRegex.IsMatch(combined))
                {
                    Console.WriteLine($"[agy-subsystem] Not signed in — run 'agy login' on this host ({reason}).");
                    return new ModelsCliProbeResult([], true, "Not signed in — run 'agy login' on this host");
                }
                return new ModelsCliProbeResult([], false, $"agy models exited with code {proc.ExitCode}: {stderr.Trim()}");
            }

            return new ModelsCliProbeResult(ParseModelsOutput(stdout), false, null);
        }
        catch (OperationCanceledException)
        {
            TryKillProcessTree(proc);
            return new ModelsCliProbeResult([], false, "agy models timed out after 25s");
        }
        catch (Exception ex)
        {
            TryKillProcessTree(proc);
            return new ModelsCliProbeResult([], false, ex.Message);
        }
        finally
        {
            try { proc?.Dispose(); } catch { }
        }
    }

    private static void TryKillProcessTree(Process? proc)
    {
        if (proc == null) return;
        try
        {
            if (!proc.HasExited)
                proc.Kill(entireProcessTree: true);
        }
        catch { }
    }

    private async Task CheckAuthAndUsageAsync(string reason)
    {
        Process? proc = null;
        try
        {
            using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var psi = new ProcessStartInfo
            {
                FileName = BinaryPath!,
                Arguments = "usage",
                WorkingDirectory = Directory.Exists(WorkspaceDir) ? WorkspaceDir : AppContext.BaseDirectory,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8
            };

            proc = Process.Start(psi);
            if (proc == null)
            {
                _authState = "error";
                _authMessage = "Failed to spawn agy usage check";
                _lastAuthCheckUtc = DateTimeOffset.UtcNow;
                return;
            }

            var stdoutTask = proc.StandardOutput.ReadToEndAsync(timeoutCts.Token);
            var stderrTask = proc.StandardError.ReadToEndAsync(timeoutCts.Token);
            await proc.WaitForExitAsync(timeoutCts.Token);

            var stdout = await stdoutTask;
            var stderr = await stderrTask;
            var combined = $"{stdout}\n{stderr}".Trim();
            _lastAuthCheckUtc = DateTimeOffset.UtcNow;

            if (proc.ExitCode != 0 || AuthErrorRegex.IsMatch(combined))
            {
                if (AuthErrorRegex.IsMatch(combined))
                {
                    _authState = "unauthenticated";
                    _authMessage = "Not signed in — run 'agy login' on this host";
                    _quotaEntries = [];
                    _lastSyncError = _authMessage;
                    Console.WriteLine($"[agy-subsystem] Login check ({reason}): NOT SIGNED IN — run 'agy login' on this host.");
                }
                else
                {
                    _authState = "error";
                    var errText = string.IsNullOrWhiteSpace(stderr) ? $"agy usage exited with code {proc.ExitCode}" : stderr.Trim();
                    _authMessage = $"Auth probe warning: {errText}";
                    Console.Error.WriteLine($"[agy-subsystem] Auth probe warning ({reason}): {errText}");
                }
                return;
            }

            var quotas = ParseUsageOutput(stdout);
            _quotaEntries = quotas;
            _authState = "authenticated";
            _authMessage = FormatAuthQuotaSummary(quotas);
            Console.WriteLine($"[agy-subsystem] Login check ({reason}): {_authMessage}");
        }
        catch (OperationCanceledException)
        {
            TryKillProcessTree(proc);
            _lastAuthCheckUtc = DateTimeOffset.UtcNow;
            _authState = "error";
            _authMessage = "Auth check timed out (15s)";
            Console.Error.WriteLine($"[agy-subsystem] Auth check warning ({reason}): timed out after 15s");
        }
        catch (Exception ex)
        {
            TryKillProcessTree(proc);
            _lastAuthCheckUtc = DateTimeOffset.UtcNow;
            _authState = "error";
            _authMessage = $"Auth check error: {ex.Message}";
            Console.Error.WriteLine($"[agy-subsystem] Auth check warning ({reason}): {ex.Message}");
        }
        finally
        {
            try { proc?.Dispose(); } catch { }
        }
    }

    public static List<AgyQuotaEntry> ParseUsageOutput(string stdout)
    {
        var entries = new List<AgyQuotaEntry>();
        foreach (var rawLine in stdout.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            var line = rawLine.Trim();
            if (line.Length == 0) continue;

            string[] parts = line.Contains('\t')
                ? line.Split('\t')
                : Regex.Split(line, @"\s{2,}");

            if (parts.Length >= 3)
            {
                var family = parts[0].Trim();
                var window = parts[1].Trim();
                var remaining = parts[2].Trim();
                var resets = parts.Length >= 4 && !string.IsNullOrWhiteSpace(parts[3]) ? parts[3].Trim() : null;
                if (!string.IsNullOrWhiteSpace(family) && !string.IsNullOrWhiteSpace(remaining))
                    entries.Add(new AgyQuotaEntry(family, window, remaining, resets));
            }
        }
        return entries;
    }

    private static string FormatAuthQuotaSummary(List<AgyQuotaEntry> quotas)
    {
        if (quotas.Count == 0) return "Authenticated";
        var bits = new List<string>();
        foreach (var grp in quotas.GroupBy(q => q.Family, StringComparer.OrdinalIgnoreCase))
        {
            var shortName = grp.Key
                .Replace(" Models", "", StringComparison.OrdinalIgnoreCase)
                .Replace(" models", "", StringComparison.OrdinalIgnoreCase)
                .Trim();
            var winBits = grp.Select(q =>
            {
                var w = q.Window.Contains("Five Hour", StringComparison.OrdinalIgnoreCase) ? "5h"
                    : q.Window.Contains("Weekly", StringComparison.OrdinalIgnoreCase) ? "7d"
                    : q.Window;
                return $"{w}: {q.Remaining}";
            });
            bits.Add($"{shortName} ({string.Join(", ", winBits)})");
        }
        return "Authenticated · " + string.Join(" · ", bits);
    }

    public static List<AgyModelEntry> ParseModelsOutput(string stdout)
    {
        var parsed = new List<AgyModelEntry>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var rawLine in stdout.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            var line = rawLine.Trim();
            if (line.Length == 0 ||
                line.StartsWith("Fetching", StringComparison.OrdinalIgnoreCase) ||
                line.StartsWith("Available", StringComparison.OrdinalIgnoreCase) ||
                line.StartsWith("---"))
                continue;

            string? id = null;
            string? label = null;

            var tabIdx = line.IndexOf('\t');
            if (tabIdx > 0)
            {
                id = line[..tabIdx].Trim();
                label = line[(tabIdx + 1)..].Trim();
            }
            else
            {
                var parts = Regex.Split(line, @"\s{2,}");
                if (parts.Length >= 2 && !parts[0].Contains(' '))
                {
                    id = parts[0].Trim();
                    label = parts[1].Trim();
                }
                else if (parts.Length == 1 && !line.Contains(' ') && line.Contains('-'))
                {
                    id = line;
                    label = line;
                }
            }

            if (!string.IsNullOrWhiteSpace(id) && !id.Contains(' ') && seen.Add(id))
            {
                parsed.Add(new AgyModelEntry(id, string.IsNullOrWhiteSpace(label) ? id : label));
            }
        }

        return parsed;
    }

    private void ApplyDiscoveredModels(List<AgyModelEntry> fresh, string reason, bool forceNotify = false)
    {
        var previous = _cachedModels;
        var prevSet = previous.Select(m => m.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var freshSet = fresh.Select(m => m.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);

        var added = fresh.Where(m => !prevSet.Contains(m.Id)).Select(m => ModelPrefix + m.Id).ToList();
        var removed = previous.Where(m => !freshSet.Contains(m.Id)).Select(m => ModelPrefix + m.Id).ToList();

        var freshGroups = BuildModelGroups(fresh);
        var wasFallbackBootstrap = !_hasCompletedLiveSync && _catalogSource == "fallback";
        _hasCompletedLiveSync = true;
        _cachedModels = fresh;
        _cachedGroups = freshGroups;
        _catalogSource = "live";
        _lastSyncError = null;
        _lastModelRefreshUtc = DateTimeOffset.UtcNow;
        _catalogVersion = ComputeCatalogVersion(fresh);
        SnapshotWatchedFileTimestamps();

        int evictedDiscontinued = 0;
        if (removed.Count > 0)
        {
            foreach (var kv in _workers.ToArray())
            {
                if (!freshSet.Contains(kv.Value.Model))
                {
                    if (_workers.TryRemove(kv.Key, out var staleWorker))
                    {
                        staleWorker.Dispose();
                        evictedDiscontinued++;
                    }
                }
            }
        }

        AgyCatalogDiff? diff = null;
        if (added.Count > 0 || removed.Count > 0)
        {
            diff = new AgyCatalogDiff(
                Added: added,
                Removed: removed,
                SyncedAtUtc: _lastModelRefreshUtc,
                Reason: reason,
                CatalogVersion: _catalogVersion,
                TotalModels: freshGroups.Count
            );
            _lastChangeDiff = diff;

            if (!wasFallbackBootstrap)
            {
                if (added.Count > 0)
                    Console.WriteLine($"[agy-subsystem] + Discovered {added.Count} new AGY model variant(s) ({reason}): {string.Join(", ", added)}");
                if (removed.Count > 0)
                    Console.WriteLine($"[agy-subsystem] - Removed {removed.Count} discontinued AGY model variant(s) ({reason}): {string.Join(", ", removed)}" +
                                      (evictedDiscontinued > 0 ? $" (recycled {evictedDiscontinued} worker(s))" : ""));
            }
            else
            {
                Console.WriteLine($"[agy-subsystem] Synced {freshGroups.Count} grouped AGY models ({fresh.Count} effort variants) on {reason} (catalog v{_catalogVersion}).");
            }
        }
        else
        {
            Console.WriteLine($"[agy-subsystem] Verified {freshGroups.Count} grouped AGY models ({fresh.Count} variants) ({reason}) — no catalog changes.");
        }

        SaveDiskCache(fresh, diff ?? _lastChangeDiff);

        if (diff != null || forceNotify)
        {
            var notifyDiff = diff ?? new AgyCatalogDiff(
                Added: [],
                Removed: [],
                SyncedAtUtc: _lastModelRefreshUtc,
                Reason: reason,
                CatalogVersion: _catalogVersion,
                TotalModels: freshGroups.Count);
            try { CatalogChanged?.Invoke(notifyDiff); }
            catch (Exception ex) { Console.Error.WriteLine($"[agy-subsystem] CatalogChanged listener error: {ex.Message}"); }
        }
    }

    private string PickVariantForGroup(AgyModelGroup group, string? requestedEffort)
    {
        if (group.Variants.Count == 0)
            return group.Id;

        var preferred = !string.IsNullOrWhiteSpace(requestedEffort) && !requestedEffort.Equals("default", StringComparison.OrdinalIgnoreCase)
            ? requestedEffort.Trim().ToLowerInvariant()
            : (!DefaultEffort.Equals("default", StringComparison.OrdinalIgnoreCase) ? DefaultEffort.ToLowerInvariant() : "high");

        if (group.Variants.TryGetValue(preferred, out var exact))
            return exact;

        // Closest fallback effort preference order
        foreach (var fallback in new[] { "high", "medium", "low", "xhigh", "max", "none" })
        {
            if (group.Variants.TryGetValue(fallback, out var found))
                return found;
        }
        return group.Variants.Values.First();
    }

    /// <summary>
    /// Resolves either a grouped base model ID (e.g. `agy:gemini-4-neon` + effort `high`) OR an explicit
    /// raw CLI variant ID (`agy:gemini-4-neon-xhigh`) to the exact live `agy --model` ID.
    /// If discontinued, selects the closest living family successor and returns a friendly notice.
    /// </summary>
    public (string ResolvedRawModel, bool PassEffortFlag, string? DiscontinuedNotice) ResolveModelWithFallback(
        string rawModel,
        string? requestedEffort = null)
    {
        var requested = StripPrefix(rawModel).Trim();
        var groups = _cachedGroups;
        var live = _cachedModels;

        if (live.Count == 0)
            return (string.IsNullOrEmpty(requested) ? "gemini-4-carbon-medium" : requested, false, null);

        if (string.IsNullOrEmpty(requested))
            return (PickVariantForGroup(groups[0], requestedEffort), groups[0].Variants.Count == 0, null);

        // 1. Exact grouped base model match (e.g. "gemini-4-neon" + effort="high" -> "gemini-4-neon-high")
        var exactGroup = groups.FirstOrDefault(g => g.Id.Equals(requested, StringComparison.OrdinalIgnoreCase));
        if (exactGroup != null)
        {
            if (exactGroup.Variants.Count > 0)
                return (PickVariantForGroup(exactGroup, requestedEffort), false, null);
            return (exactGroup.Id, !IsOrchestratorModel(exactGroup.Id), null);
        }

        // 2. Exact raw CLI variant match (backward compatibility for /v1/chat/completions & bookmarks)
        var exactRaw = live.FirstOrDefault(m => m.Id.Equals(requested, StringComparison.OrdinalIgnoreCase));
        if (exactRaw != null)
        {
            // If user explicitly asked for a different effort level on that variant's group, honor it
            if (!string.IsNullOrWhiteSpace(requestedEffort) && !requestedEffort.Equals("default", StringComparison.OrdinalIgnoreCase))
            {
                var parentGroup = groups.FirstOrDefault(g => g.Variants.Values.Any(v => v.Equals(exactRaw.Id, StringComparison.OrdinalIgnoreCase)));
                if (parentGroup != null)
                    return (PickVariantForGroup(parentGroup, requestedEffort), false, null);
            }
            return (exactRaw.Id, false, null);
        }

        // Before first live sync completes, trust requested ID directly
        if (!_hasCompletedLiveSync)
            return (requested, !EffortIdSuffixRegex.IsMatch(requested) && !IsOrchestratorModel(requested), null);

        // 3. Discontinued model -> score living raw models by vendor/family/tier/effort token overlap
        var reqTokens = requested.ToLowerInvariant().Split(['-', '_', '.'], StringSplitOptions.RemoveEmptyEntries);
        var reqVendor = reqTokens.FirstOrDefault() ?? "";
        var reqSet = reqTokens.ToHashSet(StringComparer.OrdinalIgnoreCase);

        AgyModelEntry best = live[0];
        int bestScore = -1;
        foreach (var candidate in live)
        {
            var candTokens = candidate.Id.ToLowerInvariant().Split(['-', '_', '.'], StringSplitOptions.RemoveEmptyEntries);
            int score = 0;
            if (candTokens.FirstOrDefault() == reqVendor) score += 100;
            foreach (var t in candTokens)
            {
                if (reqSet.Contains(t))
                    score += int.TryParse(t, out _) ? 5 : 25;
            }
            if (score > bestScore)
            {
                bestScore = score;
                best = candidate;
            }
        }

        var notice = $"Model '{ModelPrefix}{requested}' is no longer in your agy-cli catalog (discontinued/renamed) — automatically routed to '{ModelPrefix}{best.Id}'.";
        Console.WriteLine($"[agy-subsystem] {notice}");
        return (best.Id, false, notice);
    }

    public object GetStatusSnapshot()
    {
        var workers = _workers.Values
            .Select(w => w.GetSnapshot())
            .OrderByDescending(w => w.IsBusy)
            .ThenBy(w => w.IdleSeconds)
            .ToList();

        var lastDiff = _lastChangeDiff;
        var groups = _cachedGroups;
        var quotas = _quotaEntries;
        var canServe = CanServeModels;
        var busyWorkers = workers.Count(w => w.IsBusy);

        return new
        {
            detected = IsDetected,
            active = IsActive,
            enabled = Enabled,
            ready = IsReady,
            checking = _isChecking,
            lifecycle_state = _lifecycleState,
            sleeping = IsSleeping,
            auth_state = _authState,
            authenticated = IsAuthenticated,
            auth_message = _authMessage,
            sync_mode = "on_demand_wake",
            transport_mode = TransportMode,
            binary_path = BinaryPath ?? "",
            permission_mode = PermissionMode,
            effort = DefaultEffort,
            workspace_dir = WorkspaceDir,
            admin_only = AdminOnly,
            protect_haven_files = ProtectHavenFiles,
            policy_settings_path = PolicySettingsPath,
            haven_mcp_attached = IsHavenMcpAttached,
            haven_mcp_url = HavenMcpUrl ?? "",
            haven_mcp = _havenMcpServer?.GetSummarySnapshot(),
            additional_dirs = AdditionalDirs,
            allow_rules = AllowRules,
            ask_rules = AskRules,
            deny_rules = DenyRules,
            pending_approvals = _pendingApprovals.Count,
            max_workers = MaxWorkers,
            idle_timeout_minutes = IdleTimeoutMinutes,
            sync_interval_minutes = ModelSyncIntervalMinutes,
            catalog_source = _catalogSource,
            catalog_version = _catalogVersion,
            model_count = canServe ? groups.Count : 0,
            raw_model_count = canServe ? _cachedModels.Count : 0,
            last_auth_check_utc = _lastAuthCheckUtc == DateTimeOffset.MinValue ? null : _lastAuthCheckUtc.ToString("o"),
            last_model_refresh_utc = _lastModelRefreshUtc == DateTimeOffset.MinValue ? null : _lastModelRefreshUtc.ToString("o"),
            last_activity_utc = _lastActivityUtc == DateTimeOffset.MinValue ? null : _lastActivityUtc.ToString("o"),
            last_sleep_utc = _lastSleepUtc == DateTimeOffset.MinValue ? null : _lastSleepUtc.ToString("o"),
            last_wake_reason = _lastWakeReason,
            last_sync_error = _lastSyncError,
            quota = quotas.Select(q => new
            {
                family = q.Family,
                window = q.Window,
                remaining = q.Remaining,
                resets_at_utc = q.ResetsAtUtc
            }).ToList(),
            recent_changes = lastDiff == null ? null : new
            {
                added = lastDiff.Added,
                removed = lastDiff.Removed,
                synced_at_utc = lastDiff.SyncedAtUtc.ToString("o"),
                reason = lastDiff.Reason
            },
            active_workers = workers.Count,
            busy_workers = busyWorkers,
            workers = workers.Select(w => new
            {
                key = w.Key,
                pid = w.Pid,
                model = w.Model,
                agy_conversation_id = w.AgyConversationId,
                permission_mode = w.PermissionMode,
                transport = w.Transport,
                is_busy = w.IsBusy,
                turn_count = w.TurnCount,
                idle_seconds = Math.Round(w.IdleSeconds, 1)
            }).ToList(),
            models = canServe
                ? groups.Select(g => new
                {
                    id = ModelPrefix + g.Id,
                    raw_id = g.Id,
                    label = g.Label,
                    efforts = g.Efforts,
                    variant_count = Math.Max(1, g.Variants.Count)
                }).ToList()
                : []
        };
    }

    /// <summary>
    /// Redacted status snapshot for unauthenticated or non-admin callers (omits host filesystem paths,
    /// worker PIDs/keys, internal URLs, and allow/deny policy rules).
    /// </summary>
    public object GetPublicStatusSnapshot()
    {
        var groups = _cachedGroups;
        var canServe = CanServeModels;
        return new
        {
            detected = IsDetected,
            active = IsActive,
            enabled = Enabled,
            ready = IsReady,
            checking = _isChecking,
            lifecycle_state = _lifecycleState,
            sleeping = IsSleeping,
            authenticated = IsAuthenticated,
            model_count = canServe ? groups.Count : 0
        };
    }

    public (bool Ok, string Message) UpdateConfig(
        bool? enabled,
        string? permissionMode,
        string? effort,
        string? workspaceDir,
        bool? adminOnly,
        int? maxWorkers,
        int? syncIntervalMinutes = null,
        string? transportMode = null,
        bool? protectHavenFiles = null,
        List<string>? additionalDirs = null,
        List<string>? allowRules = null,
        List<string>? askRules = null,
        List<string>? denyRules = null)
    {
        bool recycleNeeded = false;
        bool policyChanged = false;

        // Validate ALL inputs before mutating any state so partial failures never corrupt config
        string? newTransport = null;
        if (transportMode != null)
        {
            var tm = transportMode.Trim().ToLowerInvariant();
            if (!ValidTransportModes.Contains(tm))
                return (false, $"Invalid transport_mode '{transportMode}'. Allowed: acp, print.");
            newTransport = tm;
        }

        string? newPerm = null;
        if (permissionMode != null)
        {
            var pm = permissionMode.Trim().ToLowerInvariant();
            if (!ValidPermissionModes.Contains(pm))
                return (false, $"Invalid permission_mode '{permissionMode}'. Allowed: ask, sandbox, plan, accept-edits, auto, full.");
            newPerm = pm;
        }

        string? newEffort = null;
        if (effort != null)
        {
            var ef = effort.Trim().ToLowerInvariant();
            if (!ValidEfforts.Contains(ef))
                return (false, $"Invalid effort '{effort}'. Allowed: default, none, low, medium, high, xhigh, max.");
            newEffort = ef;
        }

        string? newWorkspace = null;
        if (workspaceDir != null)
        {
            var ws = workspaceDir.Trim();
            if (!string.IsNullOrEmpty(ws))
            {
                if (!Directory.Exists(ws))
                    return (false, $"Workspace directory does not exist: '{ws}'.");
                newWorkspace = ws;
            }
        }

        List<string>? newAdditionalDirs = null;
        if (additionalDirs != null)
        {
            var cleanDirs = additionalDirs
                .Where(d => !string.IsNullOrWhiteSpace(d))
                .Select(d => d.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            foreach (var d in cleanDirs)
            {
                if (!Directory.Exists(d))
                    return (false, $"Additional directory does not exist: '{d}'.");
            }
            newAdditionalDirs = cleanDirs;
        }

        List<string>? newAllow = null;
        if (allowRules != null)
        {
            foreach (var r in allowRules.Where(x => !string.IsNullOrWhiteSpace(x)))
                if (!AgyPolicyBuilder.IsValidRule(r))
                    return (false, $"Invalid Allow rule '{r}'. Expected action(target) e.g. command(git), write_file(C:/src).");
            newAllow = AgyPolicyBuilder.NormalizeRules(allowRules);
        }

        List<string>? newAsk = null;
        if (askRules != null)
        {
            foreach (var r in askRules.Where(x => !string.IsNullOrWhiteSpace(x)))
                if (!AgyPolicyBuilder.IsValidRule(r))
                    return (false, $"Invalid Ask rule '{r}'. Expected action(target) e.g. command(*), write_file(*).");
            newAsk = AgyPolicyBuilder.NormalizeRules(askRules);
        }

        List<string>? newDeny = null;
        if (denyRules != null)
        {
            foreach (var r in denyRules.Where(x => !string.IsNullOrWhiteSpace(x)))
                if (!AgyPolicyBuilder.IsValidRule(r))
                    return (false, $"Invalid Deny rule '{r}'. Expected action(target) e.g. command(rm -rf), read_file(C:/secrets).");
            newDeny = AgyPolicyBuilder.NormalizeRules(denyRules);
        }

        string? detectedBinaryForEnable = null;
        if (enabled == true && !IsDetected)
        {
            detectedBinaryForEnable = DetectAgyBinary(_config["AgySubsystem:BinaryPath"]);
            if (string.IsNullOrWhiteSpace(detectedBinaryForEnable))
                return (false, "Cannot enable AGY Subsystem: agy CLI was not found on PATH or standard install folders.");
        }

        // All validations succeeded — apply mutations atomically
        if (newTransport != null && !string.Equals(TransportMode, newTransport, StringComparison.OrdinalIgnoreCase))
        {
            TransportMode = newTransport;
            recycleNeeded = true;
        }
        if (newPerm != null && !string.Equals(PermissionMode, newPerm, StringComparison.OrdinalIgnoreCase))
        {
            PermissionMode = newPerm;
            recycleNeeded = true;
            policyChanged = true;
        }
        if (newEffort != null && !string.Equals(DefaultEffort, newEffort, StringComparison.OrdinalIgnoreCase))
        {
            DefaultEffort = newEffort;
            recycleNeeded = true;
        }
        if (newWorkspace != null && !string.Equals(WorkspaceDir, newWorkspace, StringComparison.OrdinalIgnoreCase))
        {
            WorkspaceDir = newWorkspace;
            recycleNeeded = true;
        }
        if (protectHavenFiles.HasValue && ProtectHavenFiles != protectHavenFiles.Value)
        {
            ProtectHavenFiles = protectHavenFiles.Value;
            policyChanged = true;
            recycleNeeded = true;
        }
        if (newAdditionalDirs != null)
        {
            AdditionalDirs = newAdditionalDirs;
            recycleNeeded = true;
        }
        if (newAllow != null)
        {
            AllowRules = newAllow;
            policyChanged = true;
            recycleNeeded = true;
        }
        if (newAsk != null)
        {
            AskRules = newAsk;
            policyChanged = true;
            recycleNeeded = true;
        }
        if (newDeny != null)
        {
            DenyRules = newDeny;
            policyChanged = true;
            recycleNeeded = true;
        }
        if (adminOnly.HasValue) AdminOnly = adminOnly.Value;
        if (maxWorkers.HasValue) MaxWorkers = Math.Clamp(maxWorkers.Value, 1, 16);
        if (syncIntervalMinutes.HasValue) ModelSyncIntervalMinutes = Math.Clamp(syncIntervalMinutes.Value, 5, 1440);

        if (enabled.HasValue)
        {
            if (enabled.Value && !IsDetected && !string.IsNullOrWhiteSpace(detectedBinaryForEnable))
            {
                BinaryPath = detectedBinaryForEnable;
                IsDetected = true;
            }
            Enabled = enabled.Value;
            if (!Enabled)
            {
                recycleNeeded = true;
                lock (_lifecycleLock)
                {
                    _isChecking = false;
                    _lifecycleState = "paused";
                }
                ParkIdleTimer();
            }
            else
            {
                lock (_lifecycleLock)
                {
                    _isChecking = true;
                    _lifecycleState = _hasCompletedLiveSync ? "awake" : "checking";
                }
                _ = Task.Run(() => WakeAsync("enabled", forceRecheck: true, CancellationToken.None));
            }
        }

        if (policyChanged) SyncIsolatedPolicyFile();
        if (recycleNeeded) RecycleAllWorkers();
        PersistSettingsToConfigJson();

        return (true, $"AGY Subsystem updated (active={IsActive}, transport={TransportMode}, mode={PermissionMode}, protect={ProtectHavenFiles}, allow={AllowRules.Count}, ask={AskRules.Count}, deny={DenyRules.Count}).");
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

            static JsonArray ToJsonArr(IEnumerable<string> items)
            {
                var arr = new JsonArray();
                foreach (var it in items) arr.Add(it);
                return arr;
            }

            root["AgySubsystem"] = new JsonObject
            {
                ["Enabled"] = Enabled ? "true" : "false",
                ["BinaryPath"] = BinaryPath ?? "",
                ["TransportMode"] = TransportMode,
                ["PermissionMode"] = PermissionMode,
                ["Effort"] = DefaultEffort,
                ["WorkspaceDir"] = WorkspaceDir,
                ["AdminOnly"] = AdminOnly,
                ["ProtectHavenFiles"] = ProtectHavenFiles,
                ["AdditionalDirs"] = ToJsonArr(AdditionalDirs),
                ["AllowRules"] = ToJsonArr(AllowRules),
                ["AskRules"] = ToJsonArr(AskRules),
                ["DenyRules"] = ToJsonArr(DenyRules),
                ["MaxWorkers"] = MaxWorkers,
                ["IdleTimeoutMinutes"] = IdleTimeoutMinutes,
                ["ModelSyncIntervalMinutes"] = ModelSyncIntervalMinutes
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

    /// <summary>
    /// Recycles only idle (non-busy) resident workers so config changes (Companion profile,
    /// Plugins, external MCP servers) take effect immediately on the next turn without
    /// interrupting any in-flight conversation.
    /// </summary>
    public int RecycleIdleWorkers(string reason = "config_change")
    {
        int count = 0;
        foreach (var kv in _workers.ToArray())
        {
            if (kv.Value.IsBusy) continue;
            if (_workers.TryRemove(kv.Key, out var worker))
            {
                worker.Dispose();
                count++;
            }
        }
        if (count > 0)
            Console.WriteLine($"[agy-subsystem] Recycled {count} idle resident agy worker(s) ({reason}).");
        return count;
    }

    private void SweepOldUploads()
    {
        var dirs = new List<string> { UploadsDirPath };
        if (!string.IsNullOrWhiteSpace(WorkspaceDir))
            dirs.Add(Path.Combine(WorkspaceDir, ".haven_uploads"));

        var cutoff = DateTime.UtcNow.AddHours(-1);
        foreach (var dir in dirs.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            try
            {
                if (!Directory.Exists(dir)) continue;
                foreach (var file in Directory.GetFiles(dir))
                {
                    try
                    {
                        if (File.GetLastWriteTimeUtc(file) < cutoff)
                            File.Delete(file);
                    }
                    catch { }
                }
            }
            catch { }
        }
    }

    private List<string> StageAttachedImages(List<string>? base64Images, string? workspaceDir = null)
    {
        var saved = new List<string>();
        if (base64Images == null || base64Images.Count == 0) return saved;

        var targetDir = !string.IsNullOrWhiteSpace(workspaceDir) && Directory.Exists(workspaceDir)
            ? Path.Combine(workspaceDir, ".haven_uploads")
            : UploadsDirPath;

        try
        {
            Directory.CreateDirectory(targetDir);
            foreach (var raw in base64Images.Take(4))
            {
                var parsed = AgyPromptImage.ParseDataUrl(raw);
                if (parsed == null) continue;
                var ext = parsed.MimeType switch
                {
                    "image/jpeg" => ".jpg",
                    "image/webp" => ".webp",
                    "image/gif" => ".gif",
                    _ => ".png"
                };
                var bytes = Convert.FromBase64String(parsed.Base64Data);
                var path = Path.Combine(targetDir, $"img_{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}_{Guid.NewGuid().ToString("N")[..6]}{ext}");
                File.WriteAllBytes(path, bytes);
                saved.Add(Path.GetFullPath(path));
            }
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[agy-subsystem] Failed to stage image attachment: {ex.Message}");
        }

        return saved;
    }

    /// <summary>
    /// Runs ONLY while the subsystem is AWAKE. Evicts idle/closed workers, sweeps old uploads,
    /// and puts the subsystem back to SLEEP (parking the timer with zero background ticks)
    /// once no workers or UI/backend activity remain for IdleTimeoutMinutes.
    /// </summary>
    private void OnIdleMonitorTick()
    {
        if (_disposed) return;

        SweepOldUploads();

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

        if (!IsActive)
        {
            ParkIdleTimer();
            return;
        }

        if (_workers.IsEmpty &&
            _lifecycleState == "awake" &&
            _lastActivityUtc != DateTimeOffset.MinValue &&
            (DateTimeOffset.UtcNow - _lastActivityUtc) >= TimeSpan.FromMinutes(IdleTimeoutMinutes))
        {
            EnterSleep($"idle_{IdleTimeoutMinutes}m");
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

    public IAsyncEnumerable<AgyStreamEvent> StreamTurnAsync(
        string? conversationKey,
        string rawModel,
        List<ChatMessage> messages,
        CancellationToken ct = default) =>
        StreamTurnAsync(conversationKey, rawModel, messages, null, ct);

    public IAsyncEnumerable<AgyStreamEvent> StreamTurnAsync(
        string? conversationKey,
        string rawModel,
        List<ChatMessage> messages,
        string? requestedEffort,
        CancellationToken ct = default) =>
        StreamTurnAsync(conversationKey, rawModel, messages, requestedEffort, interactiveApprovals: false, ownerUserId: 0, ownerIsAdmin: false, ct);

    /// <summary>
    /// Streams a chat turn through a warm persistent agy worker bound to (conversationKey, resolvedRawModel).
    /// Supports ACP interactive Approve/Deny permission callbacks, isolated fine-grained settings.json policies,
    /// attached native Haven MCP server tools, grouped base models + per-turn thinking effort, image attachments,
    /// and self-healing catalog sync.
    /// </summary>
    public async IAsyncEnumerable<AgyStreamEvent> StreamTurnAsync(
        string? conversationKey,
        string rawModel,
        List<ChatMessage> messages,
        string? requestedEffort,
        bool interactiveApprovals,
        int ownerUserId,
        bool ownerIsAdmin = false,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        if (!IsActive || string.IsNullOrWhiteSpace(BinaryPath))
            throw new InvalidOperationException("Antigravity CLI (agy) subsystem is not active on this server.");

        // Wake subsystem on backend demand and verify auth/models if stale or unauthenticated
        await WakeAsync("chat_turn", forceRecheck: _authState == "unauthenticated", ct);
        if (_authState == "unauthenticated")
            throw new InvalidOperationException("Antigravity CLI (agy) is not signed in on this host. Run 'agy login' in a terminal, then try again.");

        SyncIsolatedPolicyFile();

        var (model, passEffortFlag, discontinuedNotice) = ResolveModelWithFallback(rawModel, requestedEffort);
        if (!string.IsNullOrEmpty(discontinuedNotice))
        {
            yield return new AgyStreamEvent("warning", discontinuedNotice);
        }

        var effectiveEffort = passEffortFlag
            ? (!string.IsNullOrWhiteSpace(requestedEffort) ? requestedEffort.Trim().ToLowerInvariant() : DefaultEffort)
            : "default";

        var useAcp = string.Equals(TransportMode, "acp", StringComparison.OrdinalIgnoreCase);
        var isPersistent = !string.IsNullOrWhiteSpace(conversationKey);
        var workerKey = isPersistent
            ? $"{TransportMode}::{conversationKey}::{model}::u{ownerUserId}{(ownerIsAdmin ? "a" : "")}"
            : $"ephemeral::{TransportMode}::{Guid.NewGuid():N}::{model}";

        IAgyWorker? worker = null;
        bool createdFresh = false;

        await _workerCreateLock.WaitAsync(ct);
        try
        {
            if (isPersistent && _workers.TryGetValue(workerKey, out var existing) && !existing.IsClosed)
            {
                worker = existing;
            }
            else
            {
                if (isPersistent && _workers.TryRemove(workerKey, out var stale))
                    stale.Dispose();

                EvictIfOverCapacity(workerKey);

                var resolvedWs = Directory.Exists(WorkspaceDir) ? WorkspaceDir : AgyPolicyBuilder.GetDefaultWorkspaceDir();
                var localBase = _havenLocalBaseUrlProvider?.Invoke()?.TrimEnd('/');
                var systemPromptAppend = _havenMcpServer != null && !string.IsNullOrWhiteSpace(localBase)
                    ? _havenMcpServer.BuildAgySystemPromptAppend(
                        localBase!,
                        resolvedWs,
                        PermissionMode,
                        ProtectHavenFiles,
                        AdditionalDirs)
                    : null;

                var workerMcpToken = useAcp && _havenMcpServer != null
                    ? _havenMcpServer.IssueWorkerToken(ownerUserId, ownerIsAdmin)
                    : null;

                try
                {
                    worker = useAcp
                        ? new AgyAcpWorker(
                            key: workerKey,
                            binaryPath: BinaryPath!,
                            model: model,
                            effort: effectiveEffort,
                            permissionMode: PermissionMode,
                            workspaceDir: resolvedWs,
                            additionalDirs: AdditionalDirs,
                            havenMcpUrl: HavenMcpUrl,
                            havenMcpToken: workerMcpToken,
                            ownerUserId: ownerUserId,
                            ownerIsAdmin: ownerIsAdmin,
                            systemPromptAppend: systemPromptAppend,
                            onDispose: workerMcpToken != null ? () => _havenMcpServer?.RevokeWorkerToken(workerMcpToken) : null)
                        : new AgyResidentWorker(
                            key: workerKey,
                            binaryPath: BinaryPath!,
                            model: model,
                            effort: effectiveEffort,
                            permissionMode: PermissionMode,
                            workspaceDir: resolvedWs,
                            policySettingsPath: PolicySettingsPath,
                            additionalDirs: AdditionalDirs);
                }
                catch
                {
                    if (workerMcpToken != null) _havenMcpServer?.RevokeWorkerToken(workerMcpToken);
                    throw;
                }

                if (isPersistent)
                    _workers[workerKey] = worker;

                createdFresh = true;
            }
        }
        finally
        {
            _workerCreateLock.Release();
        }

        Func<AgyPermissionRequest, Action, CancellationToken, Task<string>>? approvalHandler = null;
        if (interactiveApprovals && useAcp)
        {
            approvalHandler = async (req, emitEvent, turnCt) =>
            {
                var tcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
                _pendingApprovals[req.ApprovalId] = (req, tcs);
                emitEvent();
                try
                {
                    using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(turnCt);
                    timeoutCts.CancelAfter(TimeSpan.FromSeconds(180));
                    using var reg = timeoutCts.Token.Register(() => tcs.TrySetResult("deny"));
                    return await tcs.Task;
                }
                finally
                {
                    _pendingApprovals.TryRemove(req.ApprovalId, out _);
                }
            };
        }

        var lastUser = messages.LastOrDefault(m => m.Role.Equals("user", StringComparison.OrdinalIgnoreCase));
        var inlineAcpImages = useAcp ? AgyPromptImage.ParseAll(lastUser?.Images) : null;
        var resolvedWsForUploads = Directory.Exists(WorkspaceDir) ? WorkspaceDir : AgyPolicyBuilder.GetDefaultWorkspaceDir();
        var stagedImagePaths = useAcp ? new List<string>() : StageAttachedImages(lastUser?.Images, resolvedWsForUploads);
        var prompt = BuildPromptForWorker(messages, stagedImagePaths, includeSystemAndHistory: createdFresh || worker.TurnCount == 0);

        try
        {
            await foreach (var evt in worker.ExecuteTurnAsync(prompt, approvalHandler, conversationKey, ownerUserId, inlineAcpImages, ct).WithCancellation(ct))
            {
                if (evt.Kind == "error")
                {
                    if (AuthErrorRegex.IsMatch(evt.Text))
                    {
                        _authState = "unauthenticated";
                        _authMessage = "Session expired or signed out — run 'agy login' on this host";
                    }
                    else if (DiscontinuedErrorRegex.IsMatch(evt.Text))
                    {
                        _ = Task.Run(() => RefreshModelsAsync("model_error_self_heal", CancellationToken.None));
                    }
                }
                yield return evt;
            }
        }
        finally
        {
            lock (_lifecycleLock) { _lastActivityUtc = DateTimeOffset.UtcNow; }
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

    private static string BuildPromptForWorker(
        List<ChatMessage> messages,
        List<string> stagedImagePaths,
        bool includeSystemAndHistory)
    {
        var lastUser = messages.LastOrDefault(m => m.Role.Equals("user", StringComparison.OrdinalIgnoreCase));
        var userText = lastUser?.Content?.Trim() ?? "";

        var sb = new StringBuilder();
        if (includeSystemAndHistory)
        {
            var sys = messages.FirstOrDefault(m => m.Role.Equals("system", StringComparison.OrdinalIgnoreCase))?.Content?.Trim();
            if (!string.IsNullOrEmpty(sys))
            {
                sb.AppendLine("[Haven Companion Persona & Context]");
                sb.AppendLine(sys);
                sb.AppendLine("[End Context]");
                sb.AppendLine();
            }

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
        }

        if (stagedImagePaths.Count > 0)
        {
            sb.AppendLine("[User Attached Image(s) — inspect these local file paths with read_file]:");
            foreach (var imgPath in stagedImagePaths)
                sb.AppendLine($"- {imgPath}");
            sb.AppendLine();
        }

        sb.Append(userText);
        return sb.ToString();
    }

    public void Dispose()
    {
        lock (_lifecycleLock)
        {
            if (_disposed) return;
            _disposed = true;
            _timerArmed = false;
        }

        // Unblock any pending interactive approvals immediately
        foreach (var kv in _pendingApprovals.ToArray())
        {
            if (_pendingApprovals.TryRemove(kv.Key, out var pending))
                pending.Tcs.TrySetResult("deny");
        }

        try { _maintenanceTimer.Dispose(); } catch { }
        RecycleAllWorkers();
        try { _refreshLock.Dispose(); } catch { }
        try { _workerCreateLock.Dispose(); } catch { }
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

    public Task<List<string>> ListModels(CancellationToken ct = default)
    {
        if (!_subsystem.CanServeModels) return Task.FromResult(new List<string>());
        return Task.FromResult(_subsystem.GetModelGroupsSnapshot().Select(g => g.Id).ToList());
    }

    public async IAsyncEnumerable<string> StreamChat(
        string model,
        List<ChatMessage> messages,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        await foreach (var evt in _subsystem.StreamTurnAsync(null, model, messages, null, ct).WithCancellation(ct))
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
internal sealed class AgyResidentWorker : IAgyWorker
{
    private readonly string _key;
    private readonly string _binaryPath;
    private readonly string _model;
    private readonly string _effort;
    private readonly string _permissionMode;
    private readonly string _workspaceDir;
    private readonly string? _policySettingsPath;
    private readonly List<string> _additionalDirs;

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
    private int _disposedFlag;

    public string Key => _key;
    public int Pid { get; private set; }
    public string Model => _model;
    public string? AgyConversationId { get; private set; }
    public string PermissionMode => _permissionMode;
    public string Transport => "print";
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
    public bool IsBusy => _isBusy;
    public int TurnCount => _turnCount;
    public double IdleSeconds => (DateTimeOffset.UtcNow - _lastActivityUtc).TotalSeconds;

    public AgyResidentWorker(
        string key,
        string binaryPath,
        string model,
        string effort,
        string permissionMode,
        string workspaceDir,
        string? policySettingsPath = null,
        IEnumerable<string>? additionalDirs = null)
    {
        _key = key;
        _binaryPath = binaryPath;
        _model = model;
        _effort = effort;
        _permissionMode = permissionMode;
        _workspaceDir = workspaceDir;
        _policySettingsPath = policySettingsPath;
        _additionalDirs = (additionalDirs ?? [])
            .Where(d => !string.IsNullOrWhiteSpace(d) && Directory.Exists(d.Trim()))
            .Select(d => d.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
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

        psi.ArgumentList.Add("--print=");
        psi.ArgumentList.Add("--input-format");
        psi.ArgumentList.Add("stream-json");
        psi.ArgumentList.Add("--output-format");
        psi.ArgumentList.Add("stream-json");
        psi.ArgumentList.Add("--model");
        psi.ArgumentList.Add(_model);

        if (!string.IsNullOrWhiteSpace(_policySettingsPath) && File.Exists(_policySettingsPath))
        {
            psi.ArgumentList.Add("--settings");
            psi.ArgumentList.Add(_policySettingsPath);
        }

        foreach (var dir in _additionalDirs)
        {
            psi.ArgumentList.Add("--add-dir");
            psi.ArgumentList.Add(dir);
        }

        if (!string.IsNullOrEmpty(_effort) && !_effort.Equals("default", StringComparison.OrdinalIgnoreCase))
        {
            psi.ArgumentList.Add("--effort");
            psi.ArgumentList.Add(_effort);
        }

        switch (_permissionMode.ToLowerInvariant())
        {
            case "ask":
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
                catch { }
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

    public IAsyncEnumerable<AgyStreamEvent> ExecuteTurnAsync(
        string prompt,
        Func<AgyPermissionRequest, Action, CancellationToken, Task<string>>? approvalHandler,
        string? conversationId,
        int ownerUserId,
        IReadOnlyList<AgyPromptImage>? images = null,
        CancellationToken ct = default) =>
        ExecuteTurnAsync(prompt, ct);

    public async IAsyncEnumerable<AgyStreamEvent> ExecuteTurnAsync(
        string prompt,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        await _turnLock.WaitAsync(ct);
        _isBusy = true;
        try
        {
            try
            {
                using var initTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                initTimeout.CancelAfter(TimeSpan.FromSeconds(30));
                await _initTcs.Task.WaitAsync(initTimeout.Token);
            }
            catch
            {
                Dispose();
                throw;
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
        if (Interlocked.Exchange(ref _disposedFlag, 1) != 0) return;
        _isClosed = true;
        FailActiveTurn("Worker disposed.");
        try { _stdin?.Dispose(); } catch { }
        var p = Interlocked.Exchange(ref _proc, null);
        if (p != null)
        {
            try { if (!p.HasExited) p.Kill(entireProcessTree: true); } catch { }
            try { p.Dispose(); } catch { }
        }
    }
}
