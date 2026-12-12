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
}
