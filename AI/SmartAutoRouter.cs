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
    bool IsGrid = false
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
        @"^/(think|deep|frontier|code)\b\s*",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex GridPrefixRegex = new(
        @"^/grid\b\s*",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex LocalPrefixRegex = new(
        @"^/local\b\s*",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex ComplexKeywordRegex = new(
        @"\b(architect|architecture|refactor|debug|stack\s*trace|implement|algorithm|optimize|benchmark|security\s+audit|design\s+doc|sql\s+query|regex|compile\s+error|exception|c\+\+|csharp|kotlin|python|typescript|dockerfile|kubernetes|systemd)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex ParamSizeRegex = new(
        @"(?:^|[^a-z0-9])(?:e)?(\d+(?:\.\d+)?)b(?:[^a-z0-9]|$)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private readonly BackendManager _backends;
    private readonly AgyCliSubsystem _agy;
    private readonly IConfiguration _config;
    private readonly GridManager? _grid;

    [Microsoft.Extensions.DependencyInjection.ActivatorUtilitiesConstructor]
    public SmartAutoRouter(
        BackendManager backends,
        AgyCliSubsystem agy,
        IConfiguration config,
        GridManager? grid = null)
    {
        _backends = backends;
        _agy = agy;
        _config = config;
        _grid = grid;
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
        bool enabled = true)
    {
        if (!enabled)
            return (false, "");

        bool hasLocal = localModelCount > 0;
        bool hasGrid = gridModelCount > 0;

        if (hasLocal && hasGrid && agyAvailable)
            return (true, "🧭 Haven Auto (Local + Grid + AGY Frontier)");
        if (hasLocal && agyAvailable)
            return (true, "🧭 Haven Auto (Local-First + AGY Frontier)");
        if (hasGrid && agyAvailable)
            return (true, "🧭 Haven Auto (Compute Grid + AGY Frontier)");
        if (hasLocal && hasGrid)
            return (true, "🧭 Haven Auto (Local-First + Compute Grid)");
        if (localModelCount >= 2)
            return (true, "🧭 Haven Auto (Fast + Heavy Local)");
        if (gridModelCount >= 2)
            return (true, "🧭 Haven Auto (Compute Grid Auto)");

        // Single local model (or zero models) with no AGY and no Grid -> nothing to route between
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
        CancellationToken ct = default)
    {
        // Discover local & Compute Grid models WITHOUT waking AGY
        var allDiscovered = await _backends.ListAllModels(perBackendTimeoutMs: 1200, wakeAgy: false);

        var localModels = allDiscovered
            .Where(m => !BackendManager.IsAgyModel(m.Id)
                        && !IsAutoModel(m.Id)
                        && !m.Id.StartsWith(BackendManager.GridModelPrefix, StringComparison.OrdinalIgnoreCase))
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

        return RouteWithCandidates(
            prompt,
            localModels,
            bestGridTarget,
            bestAgyModel,
            agyPermitted,
            agyQuotaHealthy,
            _config["DefaultModel"]);
    }

    public static AutoRouteDecision RouteWithCandidates(
        string prompt,
        List<ModelDescriptor> localModels,
        (string ModelId, string Label)? bestGridTarget,
        string? bestAgyModel,
        bool agyPermitted,
        bool agyQuotaHealthy,
        string? configuredDefault)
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

        var preferredLocal = PickBestLocalModel(localModels, configuredDefault);
        var heavyLocal = PickHeaviestLocalModel(localModels);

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

        bool looksComplex = !forceLocal && IsComplexFrontierPrompt(cleanPrompt);
        bool wantEscalation = forceFrontier || looksComplex;

        // 1. Escalate to AGY Frontier if requested or complex, permitted, and healthy
        if (wantEscalation && agyPermitted && !string.IsNullOrEmpty(bestAgyModel) && (forceFrontier || agyQuotaHealthy))
        {
            var effort = explicitEffort ?? (cleanPrompt.Length > 800 ? "high" : "medium");
            var why = forceFrontier ? "explicit_frontier_prefix" : "complex_prompt_auto_escalation";
            return new AutoRouteDecision(
                TargetModelId: bestAgyModel,
                Effort: effort,
                EngineLabel: $"AGY Frontier ({AgyCliSubsystem.StripPrefix(bestAgyModel)})",
                Reason: why,
                CleanPrompt: cleanPrompt,
                IsAgy: true,
                IsGrid: false);
        }

        // 2. Escalate to Compute Grid GPU worker when complex (or /think fallback when AGY unavailable/low quota)
        if (wantEscalation && bestGridTarget.HasValue)
        {
            var why = forceFrontier
                ? "frontier_fallback_compute_grid"
                : (agyPermitted && !agyQuotaHealthy ? "grid_fallback_agy_quota_low" : "complex_prompt_grid_escalation");
            return new AutoRouteDecision(
                TargetModelId: bestGridTarget.Value.ModelId,
                Effort: null,
                EngineLabel: bestGridTarget.Value.Label,
                Reason: why,
                CleanPrompt: cleanPrompt,
                IsAgy: false,
                IsGrid: true);
        }

        // 3. Escalate to heavier local model when multiple local models exist and complex prompt warrants it
        if (wantEscalation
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

        // 4. Local-First (haven-cpp / Ollama) — zero cloud cost, zero AGY wake-up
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

        // 5. No local model loaded -> prefer private Compute Grid worker first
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

        // 6. Fallback to AGY if no local or Grid models are available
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

        // 7. Last resort: pass configured default model
        var def = configuredDefault?.Trim() ?? "";
        return new AutoRouteDecision(
            TargetModelId: def,
            Effort: null,
            EngineLabel: string.IsNullOrEmpty(def) ? "Default Backend" : def,
            Reason: "default_fallback",
            CleanPrompt: cleanPrompt,
            IsAgy: BackendManager.IsAgyModel(def),
            IsGrid: def.StartsWith(BackendManager.GridModelPrefix, StringComparison.OrdinalIgnoreCase));
    }

    private static bool IsChatCapableLocalModel(ModelDescriptor m)
    {
        if (BackendManager.IsNonChatHelperModel(m.Name)) return false;
        var lower = (m.Name ?? "").ToLowerInvariant();
        if (lower.Contains("embed") || lower.StartsWith("bge-") || lower.StartsWith("e5-") || lower.Contains("rerank"))
            return false;
        return true;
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

    private static ModelDescriptor? PickBestLocalModel(List<ModelDescriptor> localModels, string? configuredDefault)
    {
        if (localModels.Count == 0) return null;
        var chatPool = localModels.Where(IsChatCapableLocalModel).ToList();
        if (chatPool.Count == 0) chatPool = localModels;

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
            if (int.TryParse(numStr, out var pct) && pct <= minPct)
                return false;
        }
        return true;
    }

    internal static bool IsComplexFrontierPrompt(string prompt)
    {
        if (string.IsNullOrWhiteSpace(prompt)) return false;
        if (prompt.Contains("```", StringComparison.Ordinal)) return true;
        if (prompt.Length >= 550) return true;
        if (prompt.Length >= 100 && ComplexKeywordRegex.IsMatch(prompt)) return true;
        return false;
    }
}
