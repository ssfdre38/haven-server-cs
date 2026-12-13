using System.Text.RegularExpressions;
using AshServer.Auth;

namespace AshServer.AI;

public sealed record AutoRouteDecision(
    string TargetModelId,
    string? Effort,
    string EngineLabel,
    string Reason,
    string CleanPrompt,
    bool IsAgy,
    bool IsGrid = false,
    bool IsCloud = false
);

/// <summary>
/// Smart Local-First + Compute Grid + On-Demand Frontier Auto-Router ("auto" virtual model).
/// - Only advertised in model lists when multiple tiers or models exist to route across
///   (e.g. Local + AGY, Local + Compute Grid, or Fast + Heavy Local models).
/// - Keeps fast/private everyday chat on local haven-cpp / Ollama with zero AGY wake-up or quota burn.
/// - Escalates automatically for explicit /think, /deep, /code, /frontier, /grid prefixes or complex
///   multi-step engineering prompts across tiers: AGY Frontier -> Compute Grid GPU -> Heavy Local -> Local.
/// - Seamlessly falls back if AGY is unauthenticated, offline, disabled, or low on quota.
/// </summary>
public sealed class SmartAutoRouter
{
    public const string AutoModelId = "auto";
    public const int VirtualBackendId = -101;

    private static readonly Regex FrontierPrefixRegex = new(
        @"^/(think|deep|frontier|code|agy|agent)\b\s*",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex GridPrefixRegex = new(
        @"^/grid\b\s*",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex LocalPrefixRegex = new(
        @"^/local\b\s*",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    // Explicit natural-language request to escalate/hand off to AGY / Antigravity / Frontier models
    private static readonly Regex ExplicitFrontierRequestRegex = new(
        @"\b(use|switch\s+to|escalate\s+to|hand\s*(?:this|it)?\s*(?:off|over)\s+to|route\s+(?:this|it)?\s*to|push\s+(?:this|it)?\s*(?:over\s+)?to|ask|run\s+(?:this|it)\s+(?:on|with|in|via))\s+(?:the\s+)?(agy(?:-?cli)?|antigravity|frontier(?:\s+model)?|gemini\s*(?:4|pro|ultra)?|claude(?:\s+(?:opus|sonnet))?)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    // Agentic / Haven MCP / workspace / image / web tasks that require AGY tool calling
    private static readonly Regex AgenticToolIntentRegex = new(
        @"\b((?:generate|create|make|draw|render|paint)\s+(?:me\s+)?(?:an?\s+)?(?:image|picture|photo|illustration|artwork|wallpaper|logo|icon)|search\s+the\s+web|web\s+search|look\s+up\s+online|browse\s+(?:to|the\s+web)|(?:read|edit|modify|inspect|open|check|list|search)\s+(?:the\s+|my\s+)?(?:files?|folder|directory|workspace|repo|repository|codebase)|run\s+(?:the\s+|a\s+)?(?:command|shell|tests?|build|script)|git\s+(?:status|diff|log|commit|push|branch)|(?:check|show|list|search|inspect|query|get)\s+(?:my\s+|the\s+)?(?:haven\s+)?(?:stack\s+status|hmb|memory\s+vault|memories|reminders?|compute\s+grid|mesh\s+network|gallery|installed\s+models|loaded\s+models)|(?:set|create|add|schedule)\s+(?:me\s+)?a\s+reminder|(?:save|remember|commit)\s+(?:this\s+)?(?:to|in)\s+(?:hmb|memory|vault))\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    // Deep reasoning / explicit engineering deliverable prompts even when concise
    private static readonly Regex DeepReasoningRegex = new(
        @"\b(think\s+(?:harder|deeper|deeply|carefully|step\s+by\s+step)|dig\s+deeper|deep\s+dive|in[\s-]depth|comprehensive\s+analysis|step[\s-]by[\s-]step\s+(?:proof|derivation|analysis|breakdown)|root\s+cause|troubleshoot|diagnose|trade[\s-]?offs?|compare\s+and\s+contrast|write\s+(?:a\s+|an\s+|me\s+a\s+)?(?:script|program|function|class|unit\s+test|test\s+suite|sql\s+query|regex|shader|kernel|patch|migration|api\s+endpoint))\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex EngineeringVerbRegex = new(
        @"\b(write|build|implement|refactor|debug|fix|optimize|architect|design|audit|benchmark|review|analyze|compare|prove|derive|explain|port|migrate)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex ComplexKeywordRegex = new(
        @"\b(architect|architecture|refactor|debug|stack\s*trace|implement|algorithm|optimize|benchmark|security\s+audit|design\s+doc|sql\s+query|regex|compile\s+error|exception|c\+\+|c#|csharp|kotlin|python|typescript|javascript|rust|golang|dockerfile|kubernetes|systemd|nginx|database|schema|concurrency|memory\s+leak|unit\s+test|async|deadlock)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex ParamSizeRegex = new(
        @"(?:^|[^a-z0-9])(?:e)?(\d+(?:\.\d+)?)b(?:[^a-z0-9]|$)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private readonly BackendManager _backends;
    private readonly AgyCliSubsystem _agy;
    private readonly IConfiguration _config;
    private readonly GridManager? _grid;
    private readonly HardwareProfiler? _profiler;

    public const int DefaultCpuLocalMaxContextChars = 6000;
    public const int DefaultGpuLocalMaxContextChars = 24000;

    [Microsoft.Extensions.DependencyInjection.ActivatorUtilitiesConstructor]
    public SmartAutoRouter(
        BackendManager backends,
        AgyCliSubsystem agy,
        IConfiguration config,
        GridManager? grid = null,
        HardwareProfiler? profiler = null)
    {
        _backends = backends;
        _agy = agy;
        _config = config;
        _grid = grid;
        _profiler = profiler;
    }

    public static bool IsAutoModel(string? modelId) =>
        string.Equals(modelId?.Trim(), AutoModelId, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Decides whether "auto" should be exposed in model lists and computes an honest display name
    /// reflecting only the tiers actually detected and enabled on this server.
    /// </summary>
    public static (bool ShouldExpose, string DisplayName) DescribeAutoMode(
        int localModelCount,
        int gridModelCount,
        bool agyAvailable,
        bool enabled = true,
        int cloudModelCount = 0)
    {
        if (!enabled)
            return (false, "");

        bool hasLocal = localModelCount > 0;
        bool hasGrid = gridModelCount > 0;
        bool hasCloud = cloudModelCount > 0;

        if (hasLocal && hasGrid && agyAvailable)
            return (true, "🧭 Haven Auto (Local + Grid + AGY Frontier)");
        if (hasLocal && agyAvailable)
            return (true, "🧭 Haven Auto (Local-First + AGY Frontier)");
        if (hasGrid && agyAvailable)
            return (true, "🧭 Haven Auto (Compute Grid + AGY Frontier)");
        if (hasLocal && hasGrid && hasCloud)
            return (true, "🧭 Haven Auto (Local + Grid + Cloud API)");
        if (hasLocal && hasCloud)
            return (true, "🧭 Haven Auto (Local-First + Cloud API)");
        if (hasGrid && hasCloud)
            return (true, "🧭 Haven Auto (Compute Grid + Cloud API)");
        if (hasLocal && hasGrid)
            return (true, "🧭 Haven Auto (Local-First + Compute Grid)");
        if (localModelCount >= 2)
            return (true, "🧭 Haven Auto (Fast + Heavy Local)");
        if (gridModelCount >= 2)
            return (true, "🧭 Haven Auto (Compute Grid Auto)");
        if (cloudModelCount >= 2)
            return (true, "🧭 Haven Auto (Cloud API Auto)");

        // Single model (or zero models) with no secondary tier -> nothing to route between
        return (false, "");
    }

    /// <summary>
    /// Heuristic size score for distinguishing lightweight/fast vs larger/heavier local models
    /// (e.g., e2b=2, e4b=4, 8b=8, 26b=26, 31b=31, 70b=70).
    /// </summary>
    public static double EstimateModelSizeScore(string? modelName)
    {
        if (string.IsNullOrWhiteSpace(modelName)) return 0;
        var s = modelName.ToLowerInvariant();
        double best = 0;

        foreach (Match m in ParamSizeRegex.Matches(s))
        {
            if (double.TryParse(m.Groups[1].Value, System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out var val) && val > best)
            {
                best = val;
            }
        }

        if (best > 0) return best;

        if (s.Contains("ultra") || s.Contains("max") || s.Contains("opus")) return 40;
        if (s.Contains("pro") || s.Contains("large") || s.Contains("sonnet")) return 20;
        if (s.Contains("medium") || s.Contains("turbo")) return 8;
        if (s.Contains("mini") || s.Contains("nano") || s.Contains("lite") || s.Contains("flash")) return 2;
        return 5;
    }

    public async Task<AutoRouteDecision> RouteAsync(
        string prompt,
        bool hasImages,
        bool isAdmin,
        HashSet<string> permissions,
        CancellationToken ct = default,
        int conversationChars = 0)
    {
        // Discover local & Compute Grid models WITHOUT waking AGY
        var allDiscovered = await _backends.ListAllModels(perBackendTimeoutMs: 1200, wakeAgy: false, ct: ct);

        var localModels = allDiscovered
            .Where(m => !BackendManager.IsAgyModel(m.Id)
                        && !IsAutoModel(m.Id)
                        && !m.Id.StartsWith(BackendManager.GridModelPrefix, StringComparison.OrdinalIgnoreCase)
                        && !m.IsCloud)
            .ToList();

        var cloudModels = allDiscovered
            .Where(m => !BackendManager.IsAgyModel(m.Id)
                        && !IsAutoModel(m.Id)
                        && !m.Id.StartsWith(BackendManager.GridModelPrefix, StringComparison.OrdinalIgnoreCase)
                        && m.IsCloud)
            .ToList();

        var gridModels = allDiscovered
            .Where(m => m.Id.StartsWith(BackendManager.GridModelPrefix, StringComparison.OrdinalIgnoreCase))
            .ToList();

        bool agyPermitted = _agy.IsActive &&
                            _agy.CanServeModels &&
                            (!_agy.AdminOnly || isAdmin || permissions.Contains(Permissions.AgyAccess));

        bool agyQuotaHealthy = HasHealthyAgyQuota();
        var bestAgyModel = agyPermitted ? PickBestAgyModel() : null;
        var bestGridTarget = PickBestGridTarget(gridModels);

        var configuredMaxCtx = _config.GetValue("AutoRouter:LocalMaxContextChars", 0);
        int localMaxContextChars = configuredMaxCtx > 0
            ? configuredMaxCtx
            : (_profiler?.LastProfile?.HasCuda == true ? DefaultGpuLocalMaxContextChars : DefaultCpuLocalMaxContextChars);

        return RouteWithCandidates(
            prompt,
            localModels,
            bestGridTarget,
            bestAgyModel,
            agyPermitted,
            agyQuotaHealthy,
            _config["DefaultModel"],
            hasImages,
            conversationChars,
            localMaxContextChars,
            cloudModels);
    }

    /// <summary>
    /// Computes an automatic single-hop failover target when the primary Auto-routed backend
    /// fails before emitting any output (e.g., local haven-cpp offline/503 -> Grid/AGY/Cloud, or AGY failure -> Grid/Local/Cloud).
    /// Respects explicit /local privacy locks by never escalating /local prompts to cloud AGY or Cloud APIs.
    /// </summary>
    public async Task<AutoRouteDecision?> ResolveFailoverAsync(
        AutoRouteDecision failedDecision,
        bool hasImages,
        bool isAdmin,
        HashSet<string> permissions,
        CancellationToken ct = default)
    {
        var allDiscovered = await _backends.ListAllModels(perBackendTimeoutMs: 1200, wakeAgy: false, ct: ct);

        var localModels = allDiscovered
            .Where(m => !BackendManager.IsAgyModel(m.Id)
                        && !IsAutoModel(m.Id)
                        && !m.Id.StartsWith(BackendManager.GridModelPrefix, StringComparison.OrdinalIgnoreCase)
                        && !m.IsCloud)
            .ToList();

        var cloudModels = allDiscovered
            .Where(m => !BackendManager.IsAgyModel(m.Id)
                        && !IsAutoModel(m.Id)
                        && !m.Id.StartsWith(BackendManager.GridModelPrefix, StringComparison.OrdinalIgnoreCase)
                        && m.IsCloud)
            .ToList();

        var gridModels = allDiscovered
            .Where(m => m.Id.StartsWith(BackendManager.GridModelPrefix, StringComparison.OrdinalIgnoreCase))
            .ToList();

        bool agyPermitted = _agy.IsActive &&
                            _agy.CanServeModels &&
                            (!_agy.AdminOnly || isAdmin || permissions.Contains(Permissions.AgyAccess));

        var bestAgyModel = agyPermitted ? PickBestAgyModel() : null;
        var bestGridTarget = PickBestGridTarget(gridModels);

        return ResolveFailoverWithCandidates(
            failedDecision,
            localModels,
            bestGridTarget,
            bestAgyModel,
            agyPermitted,
            _config["DefaultModel"],
            hasImages,
            cloudModels);
    }

    public static AutoRouteDecision? ResolveFailoverWithCandidates(
        AutoRouteDecision failedDecision,
        List<ModelDescriptor> localModels,
        (string ModelId, string Label)? bestGridTarget,
        string? bestAgyModel,
        bool agyPermitted,
        string? configuredDefault,
        bool hasImages = false,
        List<ModelDescriptor>? cloudModels = null)
    {
        var pureLocals = localModels.Where(m => !m.IsCloud).ToList();
        var mergedClouds = new List<ModelDescriptor>();
        mergedClouds.AddRange(localModels.Where(m => m.IsCloud));
        if (cloudModels != null) mergedClouds.AddRange(cloudModels);

        bool hasFailedBackendId = TryParseLocalBackendId(failedDecision.TargetModelId, out var failedBackendId);
        var altLocalModels = pureLocals
            .Where(m => !string.Equals(m.Id, failedDecision.TargetModelId, StringComparison.OrdinalIgnoreCase)
                        && (!hasFailedBackendId || m.BackendId != failedBackendId))
            .ToList();

        var altLocal = PickBestLocalModel(altLocalModels, configuredDefault, hasImages);
        var anyLocal = PickBestLocalModel(
            pureLocals.Where(m => !string.Equals(m.Id, failedDecision.TargetModelId, StringComparison.OrdinalIgnoreCase)).ToList(),
            configuredDefault,
            hasImages);

        var altCloudModels = mergedClouds
            .Where(m => !string.Equals(m.Id, failedDecision.TargetModelId, StringComparison.OrdinalIgnoreCase)
                        && (!hasFailedBackendId || m.BackendId != failedBackendId))
            .ToList();
        var bestCloud = PickBestCloudModel(altCloudModels);

        var validGrid = bestGridTarget.HasValue &&
                        !string.Equals(bestGridTarget.Value.ModelId, failedDecision.TargetModelId, StringComparison.OrdinalIgnoreCase)
            ? bestGridTarget
            : null;

        var validAgy = agyPermitted &&
                       !string.IsNullOrEmpty(bestAgyModel) &&
                       !string.Equals(bestAgyModel, failedDecision.TargetModelId, StringComparison.OrdinalIgnoreCase)
            ? bestAgyModel
            : null;

        // 1. Local failed -> Grid (private) -> AGY Frontier -> Cloud API -> alternate local backend
        if (!failedDecision.IsAgy && !failedDecision.IsGrid && !failedDecision.IsCloud)
        {
            // Respect explicit /local privacy lock: only fail over to another local backend, never cloud AGY or Cloud API
            if (string.Equals(failedDecision.Reason, "explicit_local_prefix", StringComparison.OrdinalIgnoreCase))
            {
                if (altLocal == null) return null;
                return new AutoRouteDecision(
                    TargetModelId: altLocal.Id,
                    Effort: null,
                    EngineLabel: $"Local Failover ({altLocal.Name})",
                    Reason: "local_failover_alt_local",
                    CleanPrompt: failedDecision.CleanPrompt,
                    IsAgy: false,
                    IsGrid: false);
            }

            if (validGrid.HasValue)
            {
                return new AutoRouteDecision(
                    TargetModelId: validGrid.Value.ModelId,
                    Effort: null,
                    EngineLabel: $"Failover → {validGrid.Value.Label}",
                    Reason: "local_failover_compute_grid",
                    CleanPrompt: failedDecision.CleanPrompt,
                    IsAgy: false,
                    IsGrid: true);
            }

            if (!string.IsNullOrEmpty(validAgy))
            {
                return new AutoRouteDecision(
                    TargetModelId: validAgy,
                    Effort: failedDecision.Effort ?? "medium",
                    EngineLabel: $"AGY Frontier Failover ({AgyCliSubsystem.StripPrefix(validAgy)})",
                    Reason: "local_failover_agy",
                    CleanPrompt: failedDecision.CleanPrompt,
                    IsAgy: true,
                    IsGrid: false);
            }

            if (bestCloud != null)
            {
                return new AutoRouteDecision(
                    TargetModelId: bestCloud.Id,
                    Effort: null,
                    EngineLabel: $"Cloud API Failover ({bestCloud.BackendName} · {bestCloud.Name})",
                    Reason: "local_failover_cloud",
                    CleanPrompt: failedDecision.CleanPrompt,
                    IsAgy: false,
                    IsGrid: false,
                    IsCloud: true);
            }

            if (altLocal != null)
            {
                return new AutoRouteDecision(
                    TargetModelId: altLocal.Id,
                    Effort: null,
                    EngineLabel: $"Local Failover ({altLocal.Name})",
                    Reason: "local_failover_alt_local",
                    CleanPrompt: failedDecision.CleanPrompt,
                    IsAgy: false,
                    IsGrid: false);
            }

            return null;
        }

        // 2. Cloud API failed -> Grid -> AGY -> Local -> alternate Cloud API
        if (failedDecision.IsCloud)
        {
            if (validGrid.HasValue)
            {
                return new AutoRouteDecision(
                    TargetModelId: validGrid.Value.ModelId,
                    Effort: null,
                    EngineLabel: $"Failover → {validGrid.Value.Label}",
                    Reason: "cloud_failover_compute_grid",
                    CleanPrompt: failedDecision.CleanPrompt,
                    IsAgy: false,
                    IsGrid: true);
            }

            if (!string.IsNullOrEmpty(validAgy))
            {
                return new AutoRouteDecision(
                    TargetModelId: validAgy,
                    Effort: failedDecision.Effort ?? "medium",
                    EngineLabel: $"AGY Frontier Failover ({AgyCliSubsystem.StripPrefix(validAgy)})",
                    Reason: "cloud_failover_agy",
                    CleanPrompt: failedDecision.CleanPrompt,
                    IsAgy: true,
                    IsGrid: false);
            }

            if (anyLocal != null)
            {
                return new AutoRouteDecision(
                    TargetModelId: anyLocal.Id,
                    Effort: null,
                    EngineLabel: $"Local Failover ({anyLocal.Name})",
                    Reason: "cloud_failover_local",
                    CleanPrompt: failedDecision.CleanPrompt,
                    IsAgy: false,
                    IsGrid: false);
            }

            if (bestCloud != null)
            {
                return new AutoRouteDecision(
                    TargetModelId: bestCloud.Id,
                    Effort: null,
                    EngineLabel: $"Cloud API Failover ({bestCloud.BackendName} · {bestCloud.Name})",
                    Reason: "cloud_failover_alt_cloud",
                    CleanPrompt: failedDecision.CleanPrompt,
                    IsAgy: false,
                    IsGrid: false,
                    IsCloud: true);
            }

            return null;
        }

        // 3. Compute Grid failed -> Local -> AGY Frontier -> Cloud API
        if (failedDecision.IsGrid)
        {
            if (anyLocal != null)
            {
                return new AutoRouteDecision(
                    TargetModelId: anyLocal.Id,
                    Effort: null,
                    EngineLabel: $"Local Failover ({anyLocal.Name})",
                    Reason: "grid_failover_local",
                    CleanPrompt: failedDecision.CleanPrompt,
                    IsAgy: false,
                    IsGrid: false);
            }

            if (!string.IsNullOrEmpty(validAgy))
            {
                return new AutoRouteDecision(
                    TargetModelId: validAgy,
                    Effort: failedDecision.Effort ?? "medium",
                    EngineLabel: $"AGY Frontier Failover ({AgyCliSubsystem.StripPrefix(validAgy)})",
                    Reason: "grid_failover_agy",
                    CleanPrompt: failedDecision.CleanPrompt,
                    IsAgy: true,
                    IsGrid: false);
            }

            if (bestCloud != null)
            {
                return new AutoRouteDecision(
                    TargetModelId: bestCloud.Id,
                    Effort: null,
                    EngineLabel: $"Cloud API Failover ({bestCloud.BackendName} · {bestCloud.Name})",
                    Reason: "grid_failover_cloud",
                    CleanPrompt: failedDecision.CleanPrompt,
                    IsAgy: false,
                    IsGrid: false,
                    IsCloud: true);
            }

            return null;
        }

        // 4. AGY Frontier failed -> Compute Grid -> Local -> Cloud API
        if (validGrid.HasValue)
        {
            return new AutoRouteDecision(
                TargetModelId: validGrid.Value.ModelId,
                Effort: null,
                EngineLabel: $"Failover → {validGrid.Value.Label}",
                Reason: "agy_failover_compute_grid",
                CleanPrompt: failedDecision.CleanPrompt,
                IsAgy: false,
                IsGrid: true);
        }

        if (anyLocal != null)
        {
            return new AutoRouteDecision(
                TargetModelId: anyLocal.Id,
                Effort: null,
                EngineLabel: $"Local Failover ({anyLocal.Name})",
                Reason: "agy_failover_local",
                CleanPrompt: failedDecision.CleanPrompt,
                IsAgy: false,
                IsGrid: false);
        }

        if (bestCloud != null)
        {
            return new AutoRouteDecision(
                TargetModelId: bestCloud.Id,
                Effort: null,
                EngineLabel: $"Cloud API Failover ({bestCloud.BackendName} · {bestCloud.Name})",
                Reason: "agy_failover_cloud",
                CleanPrompt: failedDecision.CleanPrompt,
                IsAgy: false,
                IsGrid: false,
                IsCloud: true);
        }

        return null;
    }

    private static bool TryParseLocalBackendId(string? modelId, out int backendId)
    {
        backendId = 0;
        if (string.IsNullOrWhiteSpace(modelId)) return false;
        var colon = modelId.IndexOf(':');
        return colon > 0 && int.TryParse(modelId[..colon], out backendId) && backendId > 0;
    }

    public static AutoRouteDecision RouteWithCandidates(
        string prompt,
        List<ModelDescriptor> localModels,
        (string ModelId, string Label)? bestGridTarget,
        string? bestAgyModel,
        bool agyPermitted,
        bool agyQuotaHealthy,
        string? configuredDefault,
        bool hasImages = false,
        int conversationChars = 0,
        int localMaxContextChars = 0,
        List<ModelDescriptor>? cloudModels = null)
    {
        var cleanPrompt = prompt?.Trim() ?? "";
        bool forceFrontier = false;
        bool forceGrid = false;
        bool forceLocal = false;
        string? explicitEffort = null;

        var fm = FrontierPrefixRegex.Match(cleanPrompt);
        if (fm.Success)
        {
            forceFrontier = true;
            var cmd = fm.Groups[1].Value.ToLowerInvariant();
            explicitEffort = cmd is "think" or "deep" ? "high" : "medium";
            cleanPrompt = cleanPrompt[fm.Length..].Trim();
            if (string.IsNullOrEmpty(cleanPrompt)) cleanPrompt = prompt?.Trim() ?? "";
        }
        else
        {
            var gm = GridPrefixRegex.Match(cleanPrompt);
            if (gm.Success)
            {
                forceGrid = true;
                cleanPrompt = cleanPrompt[gm.Length..].Trim();
                if (string.IsNullOrEmpty(cleanPrompt)) cleanPrompt = prompt?.Trim() ?? "";
            }
            else
            {
                var lm = LocalPrefixRegex.Match(cleanPrompt);
                if (lm.Success)
                {
                    forceLocal = true;
                    cleanPrompt = cleanPrompt[lm.Length..].Trim();
                    if (string.IsNullOrEmpty(cleanPrompt)) cleanPrompt = prompt?.Trim() ?? "";
                }
            }
        }

        // Defensively guarantee paid Cloud API models never leak into the local-first pool
        var pureLocals = localModels.Where(m => !m.IsCloud).ToList();
        var mergedClouds = new List<ModelDescriptor>();
        mergedClouds.AddRange(localModels.Where(m => m.IsCloud));
        if (cloudModels != null) mergedClouds.AddRange(cloudModels);

        var preferredLocal = PickBestLocalModel(pureLocals, configuredDefault, hasImages);
        var heavyLocal = PickHeaviestLocalModel(pureLocals);
        var preferredCloud = PickBestCloudModel(mergedClouds);

        // 0. Explicit /grid override
        if (forceGrid && bestGridTarget.HasValue)
        {
            return new AutoRouteDecision(
                TargetModelId: bestGridTarget.Value.ModelId,
                Effort: null,
                EngineLabel: bestGridTarget.Value.Label,
                Reason: "explicit_grid_prefix",
                CleanPrompt: cleanPrompt,
                IsAgy: false,
                IsGrid: true);
        }

        bool explicitFrontierRequest = !forceLocal && !forceFrontier && ExplicitFrontierRequestRegex.IsMatch(cleanPrompt);
        bool agenticToolIntent = !forceLocal && !forceFrontier && AgenticToolIntentRegex.IsMatch(cleanPrompt);
        bool looksComplex = !forceLocal && IsComplexFrontierPrompt(cleanPrompt);
        bool largeContext = !forceLocal && localMaxContextChars > 0 && conversationChars >= localMaxContextChars;
        bool visionNeedsFrontier = hasImages && !forceLocal && (preferredLocal == null || !IsVisionCapableLocalModel(preferredLocal.Name));

        bool wantFrontierDirect = forceFrontier || explicitFrontierRequest;
        bool wantEscalation = wantFrontierDirect || looksComplex || largeContext;
        bool wantAgy = wantEscalation || agenticToolIntent || visionNeedsFrontier;

        // 1. Escalate to AGY Frontier if explicitly requested, tool/MCP/vision/large-context-driven, or complex
        if (wantAgy && agyPermitted && !string.IsNullOrEmpty(bestAgyModel) && (wantFrontierDirect || agyQuotaHealthy))
        {
            var effort = explicitEffort ?? (cleanPrompt.Length > 800 || DeepReasoningRegex.IsMatch(cleanPrompt) ? "high" : "medium");
            var why = forceFrontier ? "explicit_frontier_prefix"
                : explicitFrontierRequest ? "explicit_frontier_request"
                : agenticToolIntent ? "agentic_tool_auto_escalation"
                : (visionNeedsFrontier && !looksComplex && !largeContext) ? "vision_auto_escalation"
                : (largeContext && !looksComplex) ? "large_context_auto_escalation"
                : "complex_prompt_auto_escalation";
            return new AutoRouteDecision(
                TargetModelId: bestAgyModel,
                Effort: effort,
                EngineLabel: $"AGY Frontier ({AgyCliSubsystem.StripPrefix(bestAgyModel)})",
                Reason: why,
                CleanPrompt: cleanPrompt,
                IsAgy: true,
                IsGrid: false);
        }

        // 2. Escalate to Compute Grid GPU worker when complex or large-context (private free GPU before paid Cloud APIs)
        if (wantEscalation && bestGridTarget.HasValue)
        {
            var why = wantFrontierDirect
                ? "frontier_fallback_compute_grid"
                : (agyPermitted && !agyQuotaHealthy ? "grid_fallback_agy_quota_low"
                    : (largeContext && !looksComplex ? "large_context_grid_escalation" : "complex_prompt_grid_escalation"));
            return new AutoRouteDecision(
                TargetModelId: bestGridTarget.Value.ModelId,
                Effort: null,
                EngineLabel: bestGridTarget.Value.Label,
                Reason: why,
                CleanPrompt: cleanPrompt,
                IsAgy: false,
                IsGrid: true);
        }

        // 3. Escalate to configured Cloud API (OpenAI / Anthropic / Gemini / Azure / OpenRouter) when AGY & Grid are unavailable
        if ((wantEscalation || visionNeedsFrontier) && preferredCloud != null)
        {
            var why = wantFrontierDirect ? "explicit_frontier_cloud"
                : (agyPermitted && !agyQuotaHealthy ? "cloud_fallback_agy_quota_low"
                    : (visionNeedsFrontier && !looksComplex && !largeContext ? "vision_cloud_escalation"
                        : (largeContext && !looksComplex ? "large_context_cloud_escalation" : "complex_prompt_cloud_escalation")));
            return new AutoRouteDecision(
                TargetModelId: preferredCloud.Id,
                Effort: null,
                EngineLabel: $"Cloud API ({preferredCloud.BackendName} · {preferredCloud.Name})",
                Reason: why,
                CleanPrompt: cleanPrompt,
                IsAgy: false,
                IsGrid: false,
                IsCloud: true);
        }

        // 4. Escalate to heavier local model when multiple local models exist and complex prompt warrants it
        // (skip swapping to a larger local model purely for largeContext — a bigger local model prefills even slower!)
        if ((wantFrontierDirect || looksComplex)
            && heavyLocal != null
            && preferredLocal != null
            && !string.Equals(heavyLocal.Id, preferredLocal.Id, StringComparison.OrdinalIgnoreCase)
            && EstimateModelSizeScore(heavyLocal.Name) > EstimateModelSizeScore(preferredLocal.Name) + 1.0)
        {
            return new AutoRouteDecision(
                TargetModelId: heavyLocal.Id,
                Effort: null,
                EngineLabel: $"Local Heavy ({heavyLocal.Name})",
                Reason: "complex_prompt_heavy_local",
                CleanPrompt: cleanPrompt,
                IsAgy: false,
                IsGrid: false);
        }

        // 5. Local-First (haven-cpp / Ollama / LAN) — zero cloud cost, zero AGY wake-up
        if (preferredLocal != null)
        {
            var why = forceLocal ? "explicit_local_prefix"
                : (looksComplex && agyPermitted && !agyQuotaHealthy ? "local_fallback_agy_quota_low" : "local_first_default");
            return new AutoRouteDecision(
                TargetModelId: preferredLocal.Id,
                Effort: null,
                EngineLabel: $"Local ({preferredLocal.Name})",
                Reason: why,
                CleanPrompt: cleanPrompt,
                IsAgy: false,
                IsGrid: false);
        }

        // 6. No local model loaded -> prefer private Compute Grid worker first
        if (bestGridTarget.HasValue)
        {
            return new AutoRouteDecision(
                TargetModelId: bestGridTarget.Value.ModelId,
                Effort: null,
                EngineLabel: bestGridTarget.Value.Label,
                Reason: "no_local_model_grid_fallback",
                CleanPrompt: cleanPrompt,
                IsAgy: false,
                IsGrid: true);
        }

        // 7. Fallback to AGY if no local or Grid models are available
        if (agyPermitted && !string.IsNullOrEmpty(bestAgyModel))
        {
            return new AutoRouteDecision(
                TargetModelId: bestAgyModel,
                Effort: explicitEffort ?? "medium",
                EngineLabel: $"AGY Fallback ({AgyCliSubsystem.StripPrefix(bestAgyModel)})",
                Reason: "no_local_model_loaded",
                CleanPrompt: cleanPrompt,
                IsAgy: true,
                IsGrid: false);
        }

        // 8. Fallback to configured Cloud API when neither Local, Grid, nor AGY is available
        if (preferredCloud != null)
        {
            return new AutoRouteDecision(
                TargetModelId: preferredCloud.Id,
                Effort: null,
                EngineLabel: $"Cloud API ({preferredCloud.BackendName} · {preferredCloud.Name})",
                Reason: "no_local_model_cloud_fallback",
                CleanPrompt: cleanPrompt,
                IsAgy: false,
                IsGrid: false,
                IsCloud: true);
        }

        // 9. Last resort: pass configured default model (never loop back onto virtual "auto")
        var def = configuredDefault?.Trim() ?? "";
        if (IsAutoModel(def)) def = "";
        return new AutoRouteDecision(
            TargetModelId: def,
            Effort: null,
            EngineLabel: string.IsNullOrEmpty(def) ? "Default Backend" : def,
            Reason: "default_fallback",
            CleanPrompt: cleanPrompt,
            IsAgy: BackendManager.IsAgyModel(def),
            IsGrid: def.StartsWith(BackendManager.GridModelPrefix, StringComparison.OrdinalIgnoreCase));
    }

    private static ModelDescriptor? PickBestCloudModel(List<ModelDescriptor> cloudModels)
    {
        if (cloudModels.Count == 0) return null;
        var chatPool = cloudModels.Where(IsChatCapableLocalModel).ToList();
        if (chatPool.Count == 0) chatPool = cloudModels;

        static int CloudScore(string? name)
        {
            var lower = (name ?? "").ToLowerInvariant();
            if (lower.Contains("claude-opus") || lower.Contains("gemini-2.5-pro") || lower.Contains("gemini-3") || lower.Contains("gemini-4")) return 100;
            if (lower.Contains("claude-sonnet") || lower.Contains("gpt-5") || lower.Contains("o3") || lower.Contains("gpt-4.1")) return 90;
            if (lower.Contains("gpt-4o") && !lower.Contains("mini")) return 85;
            if (lower.Contains("gemini-2.5-flash") || lower.Contains("o4-mini") || lower.Contains("deepseek-r1")) return 80;
            if (lower.Contains("claude-haiku") || lower.Contains("gpt-4o-mini") || lower.Contains("gemini-2.0-flash")) return 70;
            if (lower.Contains("pro") || lower.Contains("large") || lower.Contains("sonnet")) return 65;
            if (lower.Contains("mini") || lower.Contains("nano") || lower.Contains("haiku")) return 40;
            return 50;
        }

        return chatPool
            .OrderByDescending(m => CloudScore(m.Name))
            .ThenByDescending(m => EstimateModelSizeScore(m.Name))
            .First();
    }

    private static bool IsChatCapableLocalModel(ModelDescriptor m)
    {
        if (BackendManager.IsNonChatHelperModel(m.Name)) return false;
        var lower = (m.Name ?? "").ToLowerInvariant();
        if (lower.Contains("embed") || lower.StartsWith("bge-") || lower.StartsWith("e5-") || lower.Contains("rerank"))
            return false;
        return true;
    }

    public static bool IsVisionCapableLocalModel(string? modelName)
    {
        if (string.IsNullOrWhiteSpace(modelName)) return false;
        var lower = modelName.Trim().ToLowerInvariant();
        return lower.Contains("mmproj")
            || lower.Contains("vision")
            || lower.Contains("-vl")
            || lower.Contains("_vl")
            || lower.Contains("llava")
            || lower.Contains("pixtral")
            || lower.Contains("minicpm-v")
            || lower.Contains("internvl")
            || lower.Contains("multimodal");
    }

    /// <summary>
    /// Scores local model reliability/suitability for everyday Smart Auto-Routing so experimental
    /// test builds, ablations, and ultra-low-bit 2-bit quants (which can emit garbage tokens)
    /// are never chosen over proven 4-bit/3-bit production chat models. Lower score = better.
    /// </summary>
    public static int EstimateLocalReliabilityPenalty(string? modelName)
    {
        if (string.IsNullOrWhiteSpace(modelName)) return 1000;
        var lower = modelName.Trim().ToLowerInvariant();

        // Experimental test / dryrun / ablation / NSFW weights — avoid unless nothing else exists
        if (lower.Contains("dryrun") ||
            lower.StartsWith("test_", StringComparison.Ordinal) ||
            lower.StartsWith("test-", StringComparison.Ordinal) ||
            lower.Contains("-test-") ||
            lower.Contains("swa-only") ||
            lower.Contains("deswa") ||
            lower.Contains("nsfw"))
            return 1000;

        // Ultra-low-bit experimental 2-bit / micro / sub3 quants — prone to degenerate output
        if (lower.Contains("iq2") ||
            lower.Contains("q2k") ||
            lower.Contains("q2_k") ||
            lower.Contains("q2m") ||
            lower.Contains("micro") ||
            lower.Contains("sub3") ||
            lower.Contains("-mom-"))
            return 200;

        // Unquantized giant weights — slow on CPU / heavy VRAM
        if (lower.Contains("fp32") || lower.Contains("f32")) return 35;
        if (lower.Contains("bf16") || lower.Contains("fp16") || lower.Contains("f16")) return 30;
        if (lower.Contains("q8")) return 8;
        if (lower.Contains("q6") || lower.Contains("q5")) return 2;

        // Proven production chat checkpoints (IQ4_XS / Q4_K / Haven Chat / Turbo / Instruct)
        if (lower.Contains("haven-chat") || lower.Contains("iq4xs") || lower.Contains("iq4_xs") ||
            lower.Contains("q4_k") || lower.Contains("turbo") || lower.Contains("-it"))
            return -5;

        return 0;
    }

    private static ModelDescriptor? PickBestLocalModel(List<ModelDescriptor> localModels, string? configuredDefault, bool hasImages = false)
    {
        if (localModels.Count == 0) return null;
        var chatPool = localModels.Where(IsChatCapableLocalModel).ToList();
        if (chatPool.Count == 0) chatPool = localModels;

        // When images are attached, strongly prefer reliable multimodal/vision-capable local checkpoints
        if (hasImages)
        {
            var visionPool = chatPool.Where(m => IsVisionCapableLocalModel(m.Name) && EstimateLocalReliabilityPenalty(m.Name) < 100).ToList();
            if (visionPool.Count > 0)
            {
                var hotVision = visionPool.FirstOrDefault(m => m.IsActive);
                if (hotVision != null) return hotVision;
                return visionPool
                    .OrderBy(m => EstimateLocalReliabilityPenalty(m.Name))
                    .ThenBy(m => EstimateModelSizeScore(m.Name))
                    .First();
            }
        }

        var def = configuredDefault?.Trim() ?? "";
        if (!string.IsNullOrEmpty(def) &&
            !IsAutoModel(def) &&
            !BackendManager.IsAgyModel(def) &&
            !def.StartsWith(BackendManager.GridModelPrefix, StringComparison.OrdinalIgnoreCase))
        {
            var match = chatPool.FirstOrDefault(m =>
                m.Id.Equals(def, StringComparison.OrdinalIgnoreCase) ||
                m.Name.Equals(def, StringComparison.OrdinalIgnoreCase));
            if (match != null) return match;
        }

        // Prefer a reliable model that is ALREADY hot-loaded in RAM/VRAM to avoid cold hot-swaps
        var hotLoaded = chatPool.FirstOrDefault(m => m.IsActive && EstimateLocalReliabilityPenalty(m.Name) < 100);
        if (hotLoaded != null) return hotLoaded;

        // Otherwise pick the fastest reliable quantized production chat model
        return chatPool
            .OrderBy(m => EstimateLocalReliabilityPenalty(m.Name))
            .ThenBy(m => EstimateModelSizeScore(m.Name))
            .First();
    }

    private static ModelDescriptor? PickHeaviestLocalModel(List<ModelDescriptor> localModels)
    {
        var chatPool = localModels.Where(IsChatCapableLocalModel).ToList();
        var reliablePool = chatPool.Where(m => EstimateLocalReliabilityPenalty(m.Name) < 100).ToList();
        if (reliablePool.Count >= 2) chatPool = reliablePool;
        if (chatPool.Count < 2) return null;
        return chatPool
            .OrderByDescending(m => EstimateModelSizeScore(m.Name))
            .ThenBy(m => EstimateLocalReliabilityPenalty(m.Name))
            .First();
    }

    private (string ModelId, string Label)? PickBestGridTarget(List<ModelDescriptor> gridModels)
    {
        if (_grid != null)
        {
            var optimal = _grid.GetOptimalWorker();
            if (optimal != null)
            {
                var bestModel = optimal.Models.Count > 0
                    ? optimal.Models.OrderByDescending(EstimateModelSizeScore).First()
                    : "default";
                var id = $"{BackendManager.GridModelPrefix}{optimal.Id}/{bestModel}";
                var gpuSuffix = optimal.Hardware.HasCuda && optimal.Hardware.GpuVramGb > 0
                    ? $" · {optimal.Hardware.GpuVramGb:F0}GB GPU"
                    : "";
                return (id, $"Compute Grid ({optimal.Name}{gpuSuffix} · {bestModel})");
            }
        }

        if (gridModels.Count > 0)
        {
            var top = gridModels.OrderByDescending(m => EstimateModelSizeScore(m.Name)).First();
            return (top.Id, $"Compute Grid ({top.Name})");
        }

        return null;
    }

    private string? PickBestAgyModel()
    {
        var groups = _agy.GetModelGroupsSnapshot();
        if (groups.Count == 0) return null;

        // Prefer configured AutoRouter frontier model if present
        var pref = _config["AutoRouter:FrontierModel"]?.Trim();
        if (!string.IsNullOrWhiteSpace(pref))
        {
            var stripped = AgyCliSubsystem.StripPrefix(pref);
            var exact = groups.FirstOrDefault(g => g.Id.Equals(stripped, StringComparison.OrdinalIgnoreCase));
            if (exact != null) return AgyCliSubsystem.ModelPrefix + exact.Id;
        }

        // Prefer Gemini 4 Neon or Carbon, else first available
        var preferred = groups.FirstOrDefault(g => g.Id.Contains("neon", StringComparison.OrdinalIgnoreCase))
            ?? groups.FirstOrDefault(g => g.Id.Contains("carbon", StringComparison.OrdinalIgnoreCase))
            ?? groups[0];
        return AgyCliSubsystem.ModelPrefix + preferred.Id;
    }

    private bool HasHealthyAgyQuota()
    {
        var quotas = _agy.QuotaSnapshot;
        if (quotas.Count == 0) return true; // unknown quota -> allow

        var minPct = Math.Clamp(_config.GetValue("AutoRouter:MinAgyQuotaPercent", 5), 0, 50);
        var geminiQuotas = quotas.Where(q => q.Family.Contains("Gemini", StringComparison.OrdinalIgnoreCase)).ToList();
        if (geminiQuotas.Count == 0) return true;

        foreach (var q in geminiQuotas)
        {
            var numStr = q.Remaining.Trim().TrimEnd('%');
            if (double.TryParse(numStr, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var pct) && pct <= minPct)
                return false;
        }
        return true;
    }

    internal static bool IsComplexFrontierPrompt(string prompt)
    {
        if (string.IsNullOrWhiteSpace(prompt)) return false;
        if (prompt.Contains("```", StringComparison.Ordinal)) return true;
        if (prompt.Length >= 450) return true;
        if (DeepReasoningRegex.IsMatch(prompt)) return true;
        if (prompt.Length >= 25 && EngineeringVerbRegex.IsMatch(prompt) && ComplexKeywordRegex.IsMatch(prompt)) return true;
        if (prompt.Length >= 80 && ComplexKeywordRegex.IsMatch(prompt)) return true;
        return false;
    }
}
