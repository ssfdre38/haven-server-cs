using System.Collections.Generic;
using System.Linq;
using AshServer.AI;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace HavenServer.Tests;

public sealed class AgyAndRoutingTests
{
    [Fact]
    public void BuildModelGroups_CollapsesEffortVariantsAndPreservesStandaloneModels()
    {
        var raw = new List<AgyModelEntry>
        {
            new("gemini-4-neon-xhigh", "Gemini 4 Neon (XHigh)"),
            new("gemini-4-neon-low", "Gemini 4 Neon (Low)"),
            new("gemini-4-neon-high", "Gemini 4 Neon (High)"),
            new("gemini-4-neon-medium", "Gemini 4 Neon (Medium)"),
            new("gemini-pro-orchestrator", "Orchestrator (Carbon)"),
            new("claude-opus-5-5-high", "Claude Opus 5.5 (High)"),
            new("claude-opus-5-5-medium", "Claude Opus 5.5 (Medium)")
        };

        var groups = AgyCliSubsystem.BuildModelGroups(raw);

        Assert.Equal(3, groups.Count);

        var neon = groups.Single(g => g.Id == "gemini-4-neon");
        Assert.Equal("Gemini 4 Neon", neon.Label);
        Assert.Equal(["low", "medium", "high", "xhigh"], neon.Efforts);
        Assert.Equal("gemini-4-neon-high", neon.Variants["high"]);

        var orch = groups.Single(g => g.Id == "gemini-pro-orchestrator");
        Assert.Empty(orch.Efforts);
        Assert.True(AgyCliSubsystem.IsOrchestratorModel(orch.Id));
    }

    [Fact]
    public void ParseModelsOutput_ParsesTabAndSpaceDelimitedLinesAndSkipsHeaders()
    {
        var cliOutput = """
            Fetching available models...
            Available models:
            ----------------------------------------
            gemini-4-neon-low	Gemini 4 Neon (Low)
            gemini-4-neon-high   Gemini 4 Neon (High)
            gemini-4-neon-high   Gemini 4 Neon (High)
            gemini-pro-orchestrator
            """;

        var parsed = AgyCliSubsystem.ParseModelsOutput(cliOutput);

        Assert.Equal(3, parsed.Count);
        Assert.Contains(parsed, m => m.Id == "gemini-4-neon-low" && m.Label == "Gemini 4 Neon (Low)");
        Assert.Contains(parsed, m => m.Id == "gemini-4-neon-high" && m.Label == "Gemini 4 Neon (High)");
        Assert.Contains(parsed, m => m.Id == "gemini-pro-orchestrator");
    }

    [Fact]
    public void ParseUsageOutput_ExtractsQuotaFamiliesAndWindows()
    {
        var usageOutput = """
            Gemini Models	Weekly Limit Remaining	82%	2026-12-18T00:00:00Z
            Gemini Models	Five Hour Limit Remaining	95%	2026-12-12T05:00:00Z
            Claude and GPT models	Weekly Limit Remaining	100%
            """;

        var quotas = AgyCliSubsystem.ParseUsageOutput(usageOutput);

        Assert.Equal(3, quotas.Count);
        Assert.Equal("Gemini Models", quotas[0].Family);
        Assert.Equal("82%", quotas[0].Remaining);
        Assert.Equal("2026-12-18T00:00:00Z", quotas[0].ResetsAtUtc);
        Assert.Null(quotas[2].ResetsAtUtc);
    }

    [Fact]
    public void ResolveModelWithFallback_ResolvesGroupedEffortAndRawVariants()
    {
        var cfg = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["AgySubsystem:Enabled"] = "false",
                ["AgySubsystem:ModelCachePath"] = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"agy_nonexistent_{System.Guid.NewGuid():N}.json")
            })
            .Build();

        using var agy = new AgyCliSubsystem(cfg);

        var (resolvedHigh, passFlag1, notice1) = agy.ResolveModelWithFallback("agy:gemini-4-neon", "xhigh");
        Assert.Equal("gemini-4-neon-xhigh", resolvedHigh);
        Assert.False(passFlag1);
        Assert.Null(notice1);

        var (resolvedRaw, _, notice2) = agy.ResolveModelWithFallback("agy:gemini-4-carbon-low", null);
        Assert.Equal("gemini-4-carbon-low", resolvedRaw);
        Assert.Null(notice2);

        Assert.Equal("gemini-4-neon", AgyCliSubsystem.StripPrefix("agy:gemini-4-neon"));
    }

    [Theory]
    [InlineData("agy:gemini-4-neon", true)]
    [InlineData("-100:gemini-4-carbon", true)]
    [InlineData("grid:worker-1/gemma4-turbo", false)]
    [InlineData("gemma4-turbo", false)]
    public void BackendManager_IsAgyModel_IdentifiesAgyIds(string modelId, bool expected)
    {
        Assert.Equal(expected, BackendManager.IsAgyModel(modelId));
    }

    [Fact]
    public void BackendManager_TryParseGridModel_ParsesWorkerAndModelCleanly()
    {
        Assert.True(BackendManager.TryParseGridModel("grid:worker-office/ava-26b:q4", out var workerId, out var modelName));
        Assert.Equal("worker-office", workerId);
        Assert.Equal("ava-26b:q4", modelName);

        Assert.False(BackendManager.TryParseGridModel("agy:gemini-4-neon", out _, out _));
        Assert.False(BackendManager.TryParseGridModel("grid:missing-slash", out _, out _));
    }

    [Theory]
    [InlineData(0, 0, false, true, false, "")]
    [InlineData(1, 0, false, true, false, "")]
    [InlineData(1, 0, true,  true, true,  "🧭 Haven Auto (Local-First + AGY Frontier)")]
    [InlineData(1, 1, false, true, true,  "🧭 Haven Auto (Local-First + Compute Grid)")]
    [InlineData(1, 1, true,  true, true,  "🧭 Haven Auto (Local + Grid + AGY Frontier)")]
    [InlineData(0, 1, true,  true, true,  "🧭 Haven Auto (Compute Grid + AGY Frontier)")]
    [InlineData(2, 0, false, true, true,  "🧭 Haven Auto (Fast + Heavy Local)")]
    [InlineData(0, 2, false, true, true,  "🧭 Haven Auto (Compute Grid Auto)")]
    [InlineData(2, 2, true,  false, false, "")]
    public void SmartAutoRouter_DescribeAutoMode_OnlyExposesWhenMultiTierOrMultiModel(
        int localCount, int gridCount, bool agyAvailable, bool enabled, bool expectedExpose, string expectedName)
    {
        var (expose, name) = SmartAutoRouter.DescribeAutoMode(localCount, gridCount, agyAvailable, enabled);
        Assert.Equal(expectedExpose, expose);
        Assert.Equal(expectedName, name);
    }

    [Fact]
    public void SmartAutoRouter_EstimateModelSizeScore_RanksSmallToLargeModels()
    {
        Assert.True(SmartAutoRouter.EstimateModelSizeScore("gemma4.5-e2b-turbo") < SmartAutoRouter.EstimateModelSizeScore("gemma4.5-e4b-vision"));
        Assert.True(SmartAutoRouter.EstimateModelSizeScore("gemma4.5-e4b-vision") < SmartAutoRouter.EstimateModelSizeScore("ava-4.5-26b-a4b"));
        Assert.True(SmartAutoRouter.EstimateModelSizeScore("ava-4.5-26b-a4b") < SmartAutoRouter.EstimateModelSizeScore("gemma4-31b-dense"));
    }

    [Fact]
    public void SmartAutoRouter_RouteWithCandidates_FollowsTieredEscalationAndPrefixes()
    {
        var locals = new List<ModelDescriptor>
        {
            new("1:gemma4.5-e2b-turbo", "gemma4.5-e2b-turbo", 1, "haven-cpp", "haven_cpp"),
            new("1:ava-4.5-26b-a4b", "ava-4.5-26b-a4b", 1, "haven-cpp", "haven_cpp")
        };
        var grid = ("grid:rig-1/ava-26b", "Compute Grid (RTX-Node · 24GB GPU · ava-26b)");
        var agy = "agy:gemini-4-neon";

        // 1. Everyday prompt stays fast local-first even when Grid & AGY are available
        var simple = SmartAutoRouter.RouteWithCandidates("Hey, how's the weather?", locals, grid, agy, agyPermitted: true, agyQuotaHealthy: true, configuredDefault: null);
        Assert.Equal("1:gemma4.5-e2b-turbo", simple.TargetModelId);
        Assert.False(simple.IsAgy);
        Assert.False(simple.IsGrid);
        Assert.Equal("local_first_default", simple.Reason);

        // 2. Complex engineering prompt escalates to AGY Frontier when permitted & quota healthy
        var complexAgy = SmartAutoRouter.RouteWithCandidates("Please debug this C++ stack trace and refactor the algorithm:\n```cpp\nint x = 0;\n```", locals, grid, agy, agyPermitted: true, agyQuotaHealthy: true, configuredDefault: null);
        Assert.Equal(agy, complexAgy.TargetModelId);
        Assert.True(complexAgy.IsAgy);
        Assert.Equal("complex_prompt_auto_escalation", complexAgy.Reason);

        // 3. Complex prompt falls back to Compute Grid GPU when AGY quota is low
        var complexGridFallback = SmartAutoRouter.RouteWithCandidates("```csharp\npublic class X {}\n```", locals, grid, agy, agyPermitted: true, agyQuotaHealthy: false, configuredDefault: null);
        Assert.Equal(grid.Item1, complexGridFallback.TargetModelId);
        Assert.True(complexGridFallback.IsGrid);
        Assert.False(complexGridFallback.IsAgy);
        Assert.Equal("grid_fallback_agy_quota_low", complexGridFallback.Reason);

        // 4. Complex prompt escalates to Heavy Local (26B) when neither AGY nor Grid is present
        var complexHeavyLocal = SmartAutoRouter.RouteWithCandidates("```python\ndef solve(): pass\n```", locals, bestGridTarget: null, bestAgyModel: null, agyPermitted: false, agyQuotaHealthy: false, configuredDefault: null);
        Assert.Equal("1:ava-4.5-26b-a4b", complexHeavyLocal.TargetModelId);
        Assert.Equal("complex_prompt_heavy_local", complexHeavyLocal.Reason);

        // 5. Explicit /grid prefix routes to Compute Grid and strips prefix
        var gridCmd = SmartAutoRouter.RouteWithCandidates("/grid summarize these notes", locals, grid, agy, agyPermitted: true, agyQuotaHealthy: true, configuredDefault: null);
        Assert.Equal(grid.Item1, gridCmd.TargetModelId);
        Assert.True(gridCmd.IsGrid);
        Assert.Equal("summarize these notes", gridCmd.CleanPrompt);
        Assert.Equal("explicit_grid_prefix", gridCmd.Reason);

        // 6. Explicit /local prefix keeps complex code prompt strictly local
        var localCmd = SmartAutoRouter.RouteWithCandidates("/local ```cpp\nint main(){}\n```", locals, grid, agy, agyPermitted: true, agyQuotaHealthy: true, configuredDefault: null);
        Assert.Equal("1:gemma4.5-e2b-turbo", localCmd.TargetModelId);
        Assert.False(localCmd.IsAgy);
        Assert.False(localCmd.IsGrid);
        Assert.Equal("explicit_local_prefix", localCmd.Reason);

        // 7. No local models -> prefers private Compute Grid first before cloud AGY
        var noLocal = SmartAutoRouter.RouteWithCandidates("Hello", [], grid, agy, agyPermitted: true, agyQuotaHealthy: true, configuredDefault: null);
        Assert.Equal(grid.Item1, noLocal.TargetModelId);
        Assert.True(noLocal.IsGrid);
        Assert.Equal("no_local_model_grid_fallback", noLocal.Reason);
    }

    [Theory]
    [InlineData("command(git)", true)]
    [InlineData("write_file(C:/Users/admin/source)", true)]
    [InlineData("read_file(*)", true)]
    [InlineData("mcp(github/*)", true)]
    [InlineData("invalid_action(foo)", false)]
    [InlineData("command()", false)]
    [InlineData("rm -rf /", false)]
    public void AgyPolicyBuilder_IsValidRule_ValidatesAntigravitySyntax(string rule, bool expected)
    {
        Assert.Equal(expected, AgyPolicyBuilder.IsValidRule(rule));
    }

    [Fact]
    public void AgyPolicyBuilder_BuildPolicySettingsJson_EnforcesAskModeAndHavenSelfProtection()
    {
        var tempRoot = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "haven_policy_test_root");
        var json = AgyPolicyBuilder.BuildPolicySettingsJson(
            permissionMode: "ask",
            protectHavenFiles: true,
            allowRules: ["command(git)", "bogus_rule"],
            askRules: ["read_url(*)"],
            denyRules: ["command(rm -rf)"],
            extraProtectedRoots: [tempRoot]);

        using var doc = System.Text.Json.JsonDocument.Parse(json);
        var root = doc.RootElement;

        Assert.Equal("request-review", root.GetProperty("toolPermission").GetString());
        Assert.True(root.GetProperty("enableTerminalSandbox").GetBoolean());
        Assert.False(root.GetProperty("allowNonWorkspaceAccess").GetBoolean());

        var perms = root.GetProperty("permissions");
        var allow = perms.GetProperty("allow").EnumerateArray().Select(e => e.GetString()).ToList();
        var ask = perms.GetProperty("ask").EnumerateArray().Select(e => e.GetString()).ToList();
        var deny = perms.GetProperty("deny").EnumerateArray().Select(e => e.GetString()).ToList();

        Assert.Contains("command(git)", allow);
        Assert.DoesNotContain("bogus_rule", allow);
        Assert.Contains("write_file(*)", ask);
        Assert.Contains("command(*)", ask);
        Assert.Contains("read_url(*)", ask);
        Assert.Contains("command(rm -rf)", deny);
        Assert.Contains(deny, d => d != null && d.StartsWith("read_file(") && d.EndsWith("/config.json)"));
        Assert.Contains(deny, d => d != null && d.StartsWith("write_file(") && d.EndsWith("/haven_server.db)"));
    }

    [Fact]
    public void AgyPolicyBuilder_SuggestRuleForRequest_ScopesWritesAndCommandsSafely()
    {
        var writeReq = new AgyPermissionRequest(
            "apr_1", "conv_1", 1, "call_1", "write_file", "edit", "File app.cs",
            System.IO.Path.Combine(System.IO.Path.GetTempPath(), "app.cs"),
            null, "hello", null, [], System.DateTimeOffset.UtcNow);
        var writeRule = AgyPolicyBuilder.SuggestRuleForRequest(writeReq);
        Assert.NotNull(writeRule);
        Assert.StartsWith("write_file(", writeRule);
        Assert.EndsWith("/app.cs)", writeRule);

        var cmdReq = new AgyPermissionRequest(
            "apr_2", "conv_1", 1, "call_2", "run_command", "execute", "git status",
            null, null, null, """{"CommandLine":"git status --short"}""", [], System.DateTimeOffset.UtcNow);
        Assert.Equal("command(git)", AgyPolicyBuilder.SuggestRuleForRequest(cmdReq));
    }
}
