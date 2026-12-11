using System.Text.RegularExpressions;
using AshServer.Auth;

namespace AshServer.AI;

public sealed record AutoRouteDecision(
    string TargetModelId,
    string? Effort,
    string EngineLabel,
    string Reason,
    string CleanPrompt,
    bool IsAgy
);

/// <summary>
/// Smart Local-First + On-Demand Frontier Auto-Router ("auto" virtual model).
/// - Keeps fast/private everyday chat on local haven-cpp / Ollama with zero AGY wake-up or quota burn.
/// - Escalates automatically to AGY CLI (waking it on demand) for explicit /think, /deep, /code, /frontier
///   prefixes or complex multi-step engineering prompts — provided user has AGY permission &amp; quota &gt; 5%.
/// - Seamlessly falls back to local haven-cpp if AGY is unauthenticated, offline, or low on quota,
///   or falls back to AGY if no local model is loaded.
/// </summary>
public sealed class SmartAutoRouter
{
    public const string AutoModelId = "auto";
    public const int VirtualBackendId = -101;

    private static readonly Regex FrontierPrefixRegex = new(
        @"^/(think|deep|frontier|code)\b\s*",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex LocalPrefixRegex = new(
        @"^/local\b\s*",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex ComplexKeywordRegex = new(
        @"\b(architect|architecture|refactor|debug|stack\s*trace|implement|algorithm|optimize|benchmark|security\s+audit|design\s+doc|sql\s+query|regex|compile\s+error|exception|c\+\+|csharp|kotlin|python|typescript|dockerfile|kubernetes|systemd)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private readonly BackendManager _backends;
    private readonly AgyCliSubsystem _agy;
    private readonly IConfiguration _config;

    public SmartAutoRouter(BackendManager backends, AgyCliSubsystem agy, IConfiguration config)
    {
        _backends = backends;
        _agy = agy;
        _config = config;
    }

    public static bool IsAutoModel(string? modelId) =>
        string.Equals(modelId?.Trim(), AutoModelId, StringComparison.OrdinalIgnoreCase);

    public async Task<AutoRouteDecision> RouteAsync(
        string prompt,
        bool hasImages,
        bool isAdmin,
        HashSet<string> permissions,
        CancellationToken ct = default)
    {
        var cleanPrompt = prompt?.Trim() ?? "";
        bool forceFrontier = false;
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
            var lm = LocalPrefixRegex.Match(cleanPrompt);
            if (lm.Success)
            {
                forceLocal = true;
                cleanPrompt = cleanPrompt[lm.Length..].Trim();
                if (string.IsNullOrEmpty(cleanPrompt)) cleanPrompt = prompt?.Trim() ?? "";
            }
        }

        // Discover local models WITHOUT waking AGY
        var allLocal = (await _backends.ListAllModels(perBackendTimeoutMs: 1200, wakeAgy: false))
            .Where(m => !BackendManager.IsAgyModel(m.Id) && !IsAutoModel(m.Id))
            .ToList();

        var preferredLocal = PickBestLocalModel(allLocal);

        bool agyPermitted = _agy.IsActive &&
                            _agy.CanServeModels &&
                            (!_agy.AdminOnly || isAdmin || permissions.Contains(Permissions.AgyAccess));

        bool agyQuotaHealthy = HasHealthyAgyQuota();

        bool looksComplex = !forceLocal && IsComplexFrontierPrompt(cleanPrompt);
        bool wantFrontier = forceFrontier || (looksComplex && agyQuotaHealthy);

        // 1. Escalate to AGY Frontier if requested or complex, permitted, and healthy
        if (wantFrontier && agyPermitted && (forceFrontier || agyQuotaHealthy))
        {
            var agyModel = PickBestAgyModel();
            if (!string.IsNullOrEmpty(agyModel))
            {
                var effort = explicitEffort ?? (cleanPrompt.Length > 800 ? "high" : "medium");
                var why = forceFrontier ? "explicit_frontier_prefix" : "complex_prompt_auto_escalation";
                return new AutoRouteDecision(
                    TargetModelId: agyModel,
                    Effort: effort,
                    EngineLabel: $"AGY Frontier ({AgyCliSubsystem.StripPrefix(agyModel)})",
                    Reason: why,
                    CleanPrompt: cleanPrompt,
                    IsAgy: true);
            }
        }

        // 2. Local-First (haven-cpp / Ollama) — zero cloud cost, zero AGY wake-up
        if (!string.IsNullOrEmpty(preferredLocal))
        {
            var why = forceLocal ? "explicit_local_prefix"
                : (looksComplex && !agyQuotaHealthy ? "local_fallback_agy_quota_low" : "local_first_default");
            return new AutoRouteDecision(
                TargetModelId: preferredLocal,
                Effort: null,
                EngineLabel: $"Local ({preferredLocal})",
                Reason: why,
                CleanPrompt: cleanPrompt,
                IsAgy: false);
        }

        // 3. Fallback to AGY if no local models are currently loaded
        if (agyPermitted)
        {
            var agyModel = PickBestAgyModel();
            if (!string.IsNullOrEmpty(agyModel))
            {
                return new AutoRouteDecision(
                    TargetModelId: agyModel,
                    Effort: explicitEffort ?? "medium",
                    EngineLabel: $"AGY Fallback ({AgyCliSubsystem.StripPrefix(agyModel)})",
                    Reason: "no_local_model_loaded",
                    CleanPrompt: cleanPrompt,
                    IsAgy: true);
            }
        }

        // 4. Last resort: pass configured default model
        var def = _config["DefaultModel"] ?? "";
        return new AutoRouteDecision(
            TargetModelId: def,
            Effort: null,
            EngineLabel: string.IsNullOrEmpty(def) ? "Default Backend" : def,
            Reason: "default_fallback",
            CleanPrompt: cleanPrompt,
            IsAgy: BackendManager.IsAgyModel(def));
    }

    private string? PickBestLocalModel(List<ModelDescriptor> localModels)
    {
        if (localModels.Count == 0) return null;
        var configuredDefault = _config["DefaultModel"]?.Trim() ?? "";
        if (!string.IsNullOrEmpty(configuredDefault) &&
            !IsAutoModel(configuredDefault) &&
            !BackendManager.IsAgyModel(configuredDefault))
        {
            var match = localModels.FirstOrDefault(m => m.Id.Equals(configuredDefault, StringComparison.OrdinalIgnoreCase));
            if (match != null) return match.Id;
        }
        return localModels[0].Id;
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

    private static bool IsComplexFrontierPrompt(string prompt)
    {
        if (string.IsNullOrWhiteSpace(prompt)) return false;
        if (prompt.Contains("```", StringComparison.Ordinal)) return true;
        if (prompt.Length >= 550) return true;
        if (prompt.Length >= 100 && ComplexKeywordRegex.IsMatch(prompt)) return true;
        return false;
    }
}
