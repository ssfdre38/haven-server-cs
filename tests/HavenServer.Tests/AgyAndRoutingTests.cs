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
        Assert.Contains("mcp(haven-server/haven_get_stack_status)", allow);
        Assert.DoesNotContain("mcp(haven-server/haven_reminders_create)", allow);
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

        var mcpReq = new AgyPermissionRequest(
            "apr_3", "conv_1", 1, "call_3", "call_mcp_tool", "execute", "MCP Tool haven_reminders_create",
            null, null, null, """{"ServerName":"haven-server","ToolName":"haven_reminders_create","Arguments":{}}""", [], System.DateTimeOffset.UtcNow);
        Assert.Equal("mcp(haven-server/haven_reminders_create)", AgyPolicyBuilder.SuggestRuleForRequest(mcpReq));
    }

    [Theory]
    [InlineData("gemma4-mmproj-bf16.gguf", true)]
    [InlineData("mmproj-model-f16.gguf", true)]
    [InlineData("ava-imatrix.gguf", true)]
    [InlineData("gemma4-26b-bf16-00002-of-00002.gguf", true)]
    [InlineData("qwen3-72b-00003-of-00004", true)]
    [InlineData("gemma4.5-e4b-iq4xs-mmproj", false)]
    [InlineData("gemma4-26b-iq4xs-mmproj", false)]
    [InlineData("gemma4-e2b-iq4xs-mmproj", false)]
    [InlineData("gemma4-26b-bf16-00001-of-00002.gguf", false)]
    [InlineData("ava-4.5-26b-q4_k_m.gguf", false)]
    [InlineData("gemma4-e2b-it", false)]
    public void BackendManager_IsNonChatHelperModel_FiltersProjectorsImatrixAndTrailingShards(string modelName, bool expected)
    {
        Assert.Equal(expected, BackendManager.IsNonChatHelperModel(modelName));
    }

    [Fact]
    public void SmartAutoRouter_SkipsHelperAndEmbeddingLocalModels()
    {
        var locals = new List<ModelDescriptor>
        {
            new("1:gemma4-mmproj-bf16.gguf", "gemma4-mmproj-bf16.gguf", 1, "haven-cpp", "haven_cpp"),
            new("1:nomic-embed-text-v1.5", "nomic-embed-text-v1.5", 1, "haven-cpp", "haven_cpp"),
            new("1:gemma4-26b-00002-of-00002", "gemma4-26b-00002-of-00002", 1, "haven-cpp", "haven_cpp"),
            new("1:gemma4-e4b-it", "gemma4-e4b-it", 1, "haven-cpp", "haven_cpp"),
            new("1:ava-26b-q4", "ava-26b-q4", 1, "haven-cpp", "haven_cpp")
        };

        var normal = SmartAutoRouter.RouteWithCandidates(
            "hello!", locals, null, null, agyPermitted: false, agyQuotaHealthy: false, configuredDefault: null);
        Assert.Equal("1:gemma4-e4b-it", normal.TargetModelId);

        var complex = SmartAutoRouter.RouteWithCandidates(
            "/think architect a distributed SQL query optimizer with C++ benchmark",
            locals, null, null, agyPermitted: false, agyQuotaHealthy: false, configuredDefault: null);
        Assert.Equal("1:ava-26b-q4", complex.TargetModelId);

        // Prefer already hot-loaded (IsActive) local model over forcing a cold swap
        var withHot = new List<ModelDescriptor>
        {
            new("1:gemma4-e2b-bf16", "gemma4-e2b-bf16", 1, "haven-cpp", "haven_cpp", IsActive: false),
            new("1:gemma4-e2b-iq4xs-turbo", "gemma4-e2b-iq4xs-turbo", 1, "haven-cpp", "haven_cpp", IsActive: false),
            new("1:gemma4-12b-q3ks-nano", "gemma4-12b-q3ks-nano", 1, "haven-cpp", "haven_cpp", IsActive: true)
        };
        var hotPick = SmartAutoRouter.RouteWithCandidates(
            "hi", withHot, null, null, agyPermitted: false, agyQuotaHealthy: false, configuredDefault: null);
        Assert.Equal("1:gemma4-12b-q3ks-nano", hotPick.TargetModelId);

        // When none is hot-loaded, prefer quantized (IQ4) over unquantized BF16 and NEVER pick experimental 2-bit/test/dryrun weights
        var coldOnly = new List<ModelDescriptor>
        {
            new("1:test_single", "test_single", 1, "haven-cpp", "openai_compat", IsActive: false),
            new("1:gemma4-test-dryrun", "gemma4-test-dryrun", 1, "haven-cpp", "openai_compat", IsActive: false),
            new("1:gemma4-e2b-iq2m-micro", "gemma4-e2b-iq2m-micro", 1, "haven-cpp", "openai_compat", IsActive: true),
            new("1:gemma4-e2b-bf16", "gemma4-e2b-bf16", 1, "haven-cpp", "openai_compat", IsActive: false),
            new("1:gemma4-e2b-iq4xs-turbo", "gemma4-e2b-iq4xs-turbo", 1, "haven-cpp", "openai_compat", IsActive: false)
        };
        var quantPick = SmartAutoRouter.RouteWithCandidates(
            "hi", coldOnly, null, null, agyPermitted: false, agyQuotaHealthy: false, configuredDefault: null);
        Assert.Equal("1:gemma4-e2b-iq4xs-turbo", quantPick.TargetModelId);

        // Hot-loaded fused multimodal model (gemma4.5-e4b-iq4xs-mmproj) IS respected and kept warm!
        var fusedHot = new List<ModelDescriptor>
        {
            new("1:gemma4-e2b-iq2m-micro", "gemma4-e2b-iq2m-micro", 1, "haven-cpp", "openai_compat", IsActive: false),
            new("1:gemma4-e2b-iq4xs-turbo", "gemma4-e2b-iq4xs-turbo", 1, "haven-cpp", "openai_compat", IsActive: false),
            new("1:gemma4.5-e4b-iq4xs-mmproj", "gemma4.5-e4b-iq4xs-mmproj", 1, "haven-cpp", "openai_compat", IsActive: true)
        };
        var fusedPick = SmartAutoRouter.RouteWithCandidates(
            "want to try again.", fusedHot, null, null, agyPermitted: false, agyQuotaHealthy: false, configuredDefault: null);
        Assert.Equal("1:gemma4.5-e4b-iq4xs-mmproj", fusedPick.TargetModelId);
    }

    [Fact]
    public async Task HavenMcpServer_HandshakeToolsResourcesAndReminders_WorkEndToEnd()
    {
        var tmpDir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "haven_mcp_test_" + Guid.NewGuid().ToString("N")[..8]);
        System.IO.Directory.CreateDirectory(tmpDir);
        var dbPath = System.IO.Path.Combine(tmpDir, "test.db");

        try
        {
            var db = new AshServer.Data.Database(dbPath);
            db.Initialize();
            var cfg = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Port"] = "18799",
                ["AgySubsystem:ModelCachePath"] = System.IO.Path.Combine(tmpDir, "agy_cache.json")
            }).Build();
            var personality = new AshServer.Personality.PersonalityLoader(System.IO.Path.Combine(tmpDir, "personality"));
            personality.Load();
            var agy = new AgyCliSubsystem(cfg);
            var mcp = new AshServer.Mcp.HavenMcpServer(db, cfg, personality: personality, agy: agy);
            agy.AttachHavenMcp(mcp, "http://127.0.0.1:18799");

            Assert.True(agy.IsHavenMcpAttached);
            Assert.Equal("http://127.0.0.1:18799/mcp", agy.HavenMcpUrl);
            Assert.True(mcp.VerifyInternalToken(mcp.InternalAcpToken));
            Assert.False(mcp.VerifyInternalToken("wrong-token"));

            var ctx = new AshServer.Mcp.HavenMcpCallContext(UserId: 1, IsAdmin: true, IsInternalAcp: true);

            // 1. server/discover -> -32601
            var disc = await mcp.HandleJsonRpcAsync("""{"jsonrpc":"2.0","id":1,"method":"server/discover","params":{}}""", ctx);
            Assert.Equal(200, disc.StatusCode);
            Assert.Contains("-32601", disc.JsonBody);

            // 2. initialize -> negotiated version + sessionId + instructions
            var init = await mcp.HandleJsonRpcAsync(
                """{"jsonrpc":"2.0","id":2,"method":"initialize","params":{"protocolVersion":"2025-11-25","clientInfo":{"name":"antigravity-client","version":"1.0"}}}""",
                ctx);
            Assert.Equal(200, init.StatusCode);
            Assert.False(string.IsNullOrWhiteSpace(init.SessionId));
            using (var d = System.Text.Json.JsonDocument.Parse(init.JsonBody!))
            {
                var res = d.RootElement.GetProperty("result");
                Assert.Equal("2025-11-25", res.GetProperty("protocolVersion").GetString());
                Assert.Equal("haven-server", res.GetProperty("serverInfo").GetProperty("name").GetString());
            }

            // 3. notifications/initialized -> 202 Accepted
            var notif = await mcp.HandleJsonRpcAsync("""{"jsonrpc":"2.0","method":"notifications/initialized","params":{}}""", ctx);
            Assert.Equal(202, notif.StatusCode);
            Assert.Null(notif.JsonBody);

            // 4. tools/list -> 17 native tools
            var tlist = await mcp.HandleJsonRpcAsync("""{"jsonrpc":"2.0","id":3,"method":"tools/list","params":{}}""", ctx);
            using (var d = System.Text.Json.JsonDocument.Parse(tlist.JsonBody!))
            {
                var names = d.RootElement.GetProperty("result").GetProperty("tools")
                    .EnumerateArray().Select(t => t.GetProperty("name").GetString()).ToList();
                Assert.Contains("haven_get_stack_status", names);
                Assert.Contains("haven_list_models", names);
                Assert.Contains("haven_hmb_search", names);
                Assert.Contains("haven_generate_image", names);
                Assert.Contains("haven_rag_search", names);
                Assert.Contains("haven_grid_status", names);
                Assert.Contains("haven_reminders_create", names);
                Assert.True(names.Count >= 17);
            }

            // 5. tools/call: stack status + reminder create/list/cancel
            var statusRes = await mcp.HandleJsonRpcAsync(
                """{"jsonrpc":"2.0","id":4,"method":"tools/call","params":{"name":"haven_get_stack_status","arguments":{}}}""", ctx);
            Assert.Contains("haven-server-cs", statusRes.JsonBody);
            Assert.Contains("\"isError\":false", statusRes.JsonBody);

            var remCreate = await mcp.HandleJsonRpcAsync(
                """{"jsonrpc":"2.0","id":5,"method":"tools/call","params":{"name":"haven_reminders_create","arguments":{"when":"in 15m","message":"Check Haven MCP"}}}""", ctx);
            Assert.Contains("Check Haven MCP", remCreate.JsonBody);
            Assert.Contains("\"isError\":false", remCreate.JsonBody);

            var remList = await mcp.HandleJsonRpcAsync(
                """{"jsonrpc":"2.0","id":6,"method":"tools/call","params":{"name":"haven_reminders_list","arguments":{}}}""", ctx);
            Assert.Contains("Check Haven MCP", remList.JsonBody);

            // 6. resources/list & resources/read
            var rlist = await mcp.HandleJsonRpcAsync("""{"jsonrpc":"2.0","id":7,"method":"resources/list","params":{}}""", ctx);
            Assert.Contains("haven://status", rlist.JsonBody);
            var rread = await mcp.HandleJsonRpcAsync("""{"jsonrpc":"2.0","id":8,"method":"resources/read","params":{"uri":"haven://companion"}}""", ctx);
            Assert.Contains("Haven", rread.JsonBody);

            // 7. System prompt append contains MCP server & tools
            var sysAppend = mcp.BuildAgySystemPromptAppend("http://127.0.0.1:18799", tmpDir, "ask", protectHavenFiles: true);
            Assert.Contains("haven-server", sysAppend);
            Assert.Contains("haven_get_stack_status", sysAppend);
            Assert.Contains("haven_hmb_search", sysAppend);

            // 8. RecycleIdleWorkers safely returns 0 when no idle workers are parked
            Assert.Equal(0, agy.RecycleIdleWorkers("test"));

            agy.Dispose();
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try { System.IO.Directory.Delete(tmpDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void AgyPromptImage_ParseDataUrl_ExtractsMimeAndValidatesBase64()
    {
        // Valid 1x1 PNG data URL
        const string png1x1 = "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg==";
        var parsedPng = AgyPromptImage.ParseDataUrl($"data:image/png;base64,{png1x1}");
        Assert.NotNull(parsedPng);
        Assert.Equal("image/png", parsedPng!.MimeType);
        Assert.Equal(png1x1, parsedPng.Base64Data);

        // Raw base64 without data: header
        var parsedRaw = AgyPromptImage.ParseDataUrl(png1x1);
        Assert.NotNull(parsedRaw);
        Assert.Equal("image/png", parsedRaw!.MimeType);

        // Invalid base64 is safely skipped
        Assert.Null(AgyPromptImage.ParseDataUrl("data:image/png;base64,!!!not_base64!!!"));
        Assert.Single(AgyPromptImage.ParseAll([$"data:image/png;base64,{png1x1}", "not-valid"]));
    }

    [Fact]
    public async Task HardwareProfiler_EnsureBackendRegisteredAsync_UpgradesLegacyLlamaRowsAndDedupesLocalhost()
    {
        var tmpDir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "haven_profiler_test_" + Guid.NewGuid().ToString("N")[..8]);
        System.IO.Directory.CreateDirectory(tmpDir);
        var dbPath = System.IO.Path.Combine(tmpDir, "test.db");

        try
        {
            var db = new AshServer.Data.Database(dbPath);
            db.Initialize();

            // Simulate legacy DB with Ollama + two duplicate llama.cpp rows pointing to :11436
            var ollama = await db.CreateBackend("Local Ollama", "ollama", "http://localhost:11434", null);
            var llama1 = await db.CreateBackend("llama.cpp", "openai_compat", "http://localhost:11436", null);
            var llama2 = await db.CreateBackend("Local Llama.cpp", "openai_compat", "http://127.0.0.1:11436", null);

            var cfg = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>()).Build();
            var profiler = new HardwareProfiler(db, cfg);

            await profiler.EnsureBackendRegisteredAsync("Haven C++ Local", "haven_cpp", "http://127.0.0.1:11436");

            var all = await db.GetAllBackends();
            var enabled11436 = all.Where(b => b.Enabled && b.BaseUrl.Contains(":11436")).ToList();
            Assert.Single(enabled11436);
            Assert.Equal(llama1.Id, enabled11436[0].Id);
            Assert.Equal("Haven C++ Local", enabled11436[0].Name);
            Assert.Equal("haven_cpp", enabled11436[0].Type);
            Assert.Equal("http://127.0.0.1:11436", enabled11436[0].BaseUrl);

            // Duplicate row disabled rather than silently dropped
            var dupRow = all.Single(b => b.Id == llama2.Id);
            Assert.False(dupRow.Enabled);

            // Unrelated Ollama row untouched
            var ollamaRow = all.Single(b => b.Id == ollama.Id);
            Assert.True(ollamaRow.Enabled);
            Assert.Equal("ollama", ollamaRow.Type);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try { System.IO.Directory.Delete(tmpDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void SmartAutoRouter_EscalatesNaturalHandoffsAgenticToolsConciseCodingAndVision()
    {
        var textOnlyLocals = new List<ModelDescriptor>
        {
            new("4:haven-chat-v5.0", "haven-chat-v5.0", 4, "Haven C++ Local", "haven_cpp", IsActive: true)
        };
        var visionLocals = new List<ModelDescriptor>
        {
            new("4:haven-chat-v5.0", "haven-chat-v5.0", 4, "Haven C++ Local", "haven_cpp", IsActive: false),
            new("4:gemma4.5-e4b-iq4xs-mmproj", "gemma4.5-e4b-iq4xs-mmproj", 4, "Haven C++ Local", "haven_cpp", IsActive: true)
        };
        const string agy = "agy:gemini-4-neon";

        // 1. /agy and /agent prefixes escalate cleanly and strip prefix
        var agyCmd = SmartAutoRouter.RouteWithCandidates("/agy inspect this", visionLocals, null, agy, true, true, null);
        Assert.True(agyCmd.IsAgy);
        Assert.Equal("explicit_frontier_prefix", agyCmd.Reason);
        Assert.Equal("inspect this", agyCmd.CleanPrompt);

        var agentCmd = SmartAutoRouter.RouteWithCandidates("/agent check my reminders", visionLocals, null, agy, true, true, null);
        Assert.True(agentCmd.IsAgy);
        Assert.Equal("explicit_frontier_prefix", agentCmd.Reason);

        // 2. Natural-language handoff pushes straight to AGY Frontier
        var pushAgy = SmartAutoRouter.RouteWithCandidates("push this over to agy-cli please", visionLocals, null, agy, true, true, null);
        Assert.True(pushAgy.IsAgy);
        Assert.Equal("explicit_frontier_request", pushAgy.Reason);

        var useAnti = SmartAutoRouter.RouteWithCandidates("switch to antigravity for this", visionLocals, null, agy, true, true, null);
        Assert.True(useAnti.IsAgy);
        Assert.Equal("explicit_frontier_request", useAnti.Reason);

        // 3. Agentic / Haven MCP / image generation requests escalate to AGY Frontier
        var genImg = SmartAutoRouter.RouteWithCandidates("Generate an image of a cyberpunk fox", visionLocals, null, agy, true, true, null);
        Assert.True(genImg.IsAgy);
        Assert.Equal("agentic_tool_auto_escalation", genImg.Reason);

        var hmbCheck = SmartAutoRouter.RouteWithCandidates("Check my HMB memories", visionLocals, null, agy, true, true, null);
        Assert.True(hmbCheck.IsAgy);
        Assert.Equal("agentic_tool_auto_escalation", hmbCheck.Reason);

        var stackCheck = SmartAutoRouter.RouteWithCandidates("Check the haven stack status", visionLocals, null, agy, true, true, null);
        Assert.True(stackCheck.IsAgy);
        Assert.Equal("agentic_tool_auto_escalation", stackCheck.Reason);

        // 4. Concise coding & deep-reasoning prompts escalate even under 100 chars
        var conciseCode = SmartAutoRouter.RouteWithCandidates("Write a Python script to parse nginx logs", visionLocals, null, agy, true, true, null);
        Assert.True(conciseCode.IsAgy);
        Assert.Equal("complex_prompt_auto_escalation", conciseCode.Reason);

        var deepPrompt = SmartAutoRouter.RouteWithCandidates("Think deeper about those tradeoffs", visionLocals, null, agy, true, true, null);
        Assert.True(deepPrompt.IsAgy);
        Assert.Equal("high", deepPrompt.Effort);

        // 5. Vision stays local-first when a local multimodal model exists, escalates to AGY if text-only locally
        var localVision = SmartAutoRouter.RouteWithCandidates("What is in this photo?", visionLocals, null, agy, true, true, null, hasImages: true);
        Assert.False(localVision.IsAgy);
        Assert.Equal("4:gemma4.5-e4b-iq4xs-mmproj", localVision.TargetModelId);

        var frontierVision = SmartAutoRouter.RouteWithCandidates("What is in this photo?", textOnlyLocals, null, agy, true, true, null, hasImages: true);
        Assert.True(frontierVision.IsAgy);
        Assert.Equal("vision_auto_escalation", frontierVision.Reason);

        // 6. Casual chat stays fast local-first and /local overrides ALL escalation signals
        var casual = SmartAutoRouter.RouteWithCandidates("Tell me a short joke", visionLocals, null, agy, true, true, null);
        Assert.False(casual.IsAgy);
        Assert.Equal("local_first_default", casual.Reason);

        var localOverride = SmartAutoRouter.RouteWithCandidates("/local push this over to agy-cli and write a python script", visionLocals, null, agy, true, true, null);
        Assert.False(localOverride.IsAgy);
        Assert.Equal("explicit_local_prefix", localOverride.Reason);
    }

    [Fact]
    public void SmartAutoRouter_ResolveFailoverWithCandidates_HandlesBidirectionalFailoverAndLocalLock()
    {
        var localsBackend4 = new List<ModelDescriptor>
        {
            new("4:gemma4.5-e4b-iq4xs-mmproj", "gemma4.5-e4b-iq4xs-mmproj", 4, "Haven C++ Local", "haven_cpp", IsActive: true),
            new("4:gemma4-e2b-iq4xs-mmproj", "gemma4-e2b-iq4xs-mmproj", 4, "Haven C++ Local", "haven_cpp", IsActive: false)
        };
        var localsMultiBackend = new List<ModelDescriptor>
        {
            new("4:gemma4.5-e4b-iq4xs-mmproj", "gemma4.5-e4b-iq4xs-mmproj", 4, "Haven C++ Local", "haven_cpp", IsActive: true),
            new("7:llama3-8b-q4_k_m", "llama3-8b-q4_k_m", 7, "Local Ollama", "ollama", IsActive: false)
        };
        var grid = ("grid:rig-1/ava-26b", "Compute Grid (RTX-Node · ava-26b)");
        const string agy = "agy:gemini-4-neon";

        // 1. Local fails with Grid + AGY available -> prefers private Compute Grid first
        var localDecision = new AutoRouteDecision("4:gemma4.5-e4b-iq4xs-mmproj", null, "Local (gemma4.5-e4b-iq4xs-mmproj)", "local_first_default", "hi", IsAgy: false, IsGrid: false);
        var toGrid = SmartAutoRouter.ResolveFailoverWithCandidates(localDecision, localsBackend4, grid, agy, agyPermitted: true, configuredDefault: null);
        Assert.NotNull(toGrid);
        Assert.True(toGrid!.IsGrid);
        Assert.Equal("local_failover_compute_grid", toGrid.Reason);

        // 2. Local fails with NO Grid (and another model on same broken backend #4) -> skips broken backend #4, fails over to AGY Frontier
        var toAgy = SmartAutoRouter.ResolveFailoverWithCandidates(localDecision, localsBackend4, bestGridTarget: null, agy, agyPermitted: true, configuredDefault: null);
        Assert.NotNull(toAgy);
        Assert.True(toAgy!.IsAgy);
        Assert.Equal(agy, toAgy.TargetModelId);
        Assert.Equal("local_failover_agy", toAgy.Reason);

        // 3. Explicit /local privacy lock NEVER escapes to AGY cloud when local fails
        var lockedLocal = localDecision with { Reason = "explicit_local_prefix" };
        Assert.Null(SmartAutoRouter.ResolveFailoverWithCandidates(lockedLocal, localsBackend4, grid, agy, agyPermitted: true, configuredDefault: null));

        // ...but CAN fail over to a different local backend (e.g. Ollama #7)
        var lockedAltLocal = SmartAutoRouter.ResolveFailoverWithCandidates(lockedLocal, localsMultiBackend, grid, agy, agyPermitted: true, configuredDefault: null);
        Assert.NotNull(lockedAltLocal);
        Assert.False(lockedAltLocal!.IsAgy);
        Assert.Equal("7:llama3-8b-q4_k_m", lockedAltLocal.TargetModelId);
        Assert.Equal("local_failover_alt_local", lockedAltLocal.Reason);

        // 4. AGY Frontier fails -> fails over to Local when no Grid is present
        var agyDecision = new AutoRouteDecision(agy, "high", "AGY Frontier (gemini-4-neon)", "complex_prompt_auto_escalation", "write python script", IsAgy: true, IsGrid: false);
        var agyToLocal = SmartAutoRouter.ResolveFailoverWithCandidates(agyDecision, localsBackend4, bestGridTarget: null, agy, agyPermitted: true, configuredDefault: null);
        Assert.NotNull(agyToLocal);
        Assert.False(agyToLocal!.IsAgy);
        Assert.Equal("4:gemma4.5-e4b-iq4xs-mmproj", agyToLocal.TargetModelId);
        Assert.Equal("agy_failover_local", agyToLocal.Reason);

        // 5. Compute Grid fails -> fails over to Local first, else AGY
        var gridDecision = new AutoRouteDecision(grid.Item1, null, grid.Item2, "explicit_grid_prefix", "summarize", IsAgy: false, IsGrid: true);
        var gridToLocal = SmartAutoRouter.ResolveFailoverWithCandidates(gridDecision, localsBackend4, grid, agy, agyPermitted: true, configuredDefault: null);
        Assert.NotNull(gridToLocal);
        Assert.Equal("grid_failover_local", gridToLocal!.Reason);

        var gridToAgy = SmartAutoRouter.ResolveFailoverWithCandidates(gridDecision, [], grid, agy, agyPermitted: true, configuredDefault: null);
        Assert.NotNull(gridToAgy);
        Assert.True(gridToAgy!.IsAgy);
        Assert.Equal("grid_failover_agy", gridToAgy.Reason);
    }

    [Fact]
    public void SmartAutoRouter_LargeConversationHistory_EscalatesOffCpuLocalAndRespectsLocalPrefix()
    {
        var locals = new List<ModelDescriptor>
        {
            new("4:gemma4.5-e4b-iq4xs-mmproj", "gemma4.5-e4b-iq4xs-mmproj", 4, "Haven C++ Local", "haven_cpp", IsActive: true),
            new("4:ava-4.5-26b-a4b-iq4xs", "ava-4.5-26b-a4b-iq4xs", 4, "Haven C++ Local", "haven_cpp", IsActive: false)
        };
        var grid = ("grid:rig-1/ava-26b", "Compute Grid (RTX-Node · ava-26b)");
        const string agy = "agy:gemini-4-neon";

        // 1. Short follow-up inside a 29KB thread (e.g. after pasting a source file) escalates to AGY on CPU hosts
        var largeThreadAgy = SmartAutoRouter.RouteWithCandidates(
            "ok let's see if this works", locals, null, agy, agyPermitted: true, agyQuotaHealthy: true,
            configuredDefault: null, hasImages: false, conversationChars: 29254, localMaxContextChars: 6000);
        Assert.True(largeThreadAgy.IsAgy);
        Assert.Equal("large_context_auto_escalation", largeThreadAgy.Reason);

        // 2. Normal small conversation stays fast local-first
        var normalThread = SmartAutoRouter.RouteWithCandidates(
            "ok let's see if this works", locals, null, agy, agyPermitted: true, agyQuotaHealthy: true,
            configuredDefault: null, hasImages: false, conversationChars: 1200, localMaxContextChars: 6000);
        Assert.False(normalThread.IsAgy);
        Assert.Equal("local_first_default", normalThread.Reason);

        // 3. Large thread without AGY escalates to Compute Grid GPU if available
        var largeThreadGrid = SmartAutoRouter.RouteWithCandidates(
            "ok let's see if this works", locals, grid, null, agyPermitted: false, agyQuotaHealthy: false,
            configuredDefault: null, hasImages: false, conversationChars: 29254, localMaxContextChars: 6000);
        Assert.True(largeThreadGrid.IsGrid);
        Assert.Equal("large_context_grid_escalation", largeThreadGrid.Reason);

        // 4. Large thread with ONLY local models keeps the fast hot-loaded model (never swaps to heavier/slower 26B for prefill!)
        var largeThreadLocalOnly = SmartAutoRouter.RouteWithCandidates(
            "ok let's see if this works", locals, null, null, agyPermitted: false, agyQuotaHealthy: false,
            configuredDefault: null, hasImages: false, conversationChars: 29254, localMaxContextChars: 6000);
        Assert.False(largeThreadLocalOnly.IsAgy);
        Assert.Equal("4:gemma4.5-e4b-iq4xs-mmproj", largeThreadLocalOnly.TargetModelId);

        // 5. Explicit /local still overrides large-context cloud escalation
        var largeThreadLocked = SmartAutoRouter.RouteWithCandidates(
            "/local ok let's see if this works", locals, grid, agy, agyPermitted: true, agyQuotaHealthy: true,
            configuredDefault: null, hasImages: false, conversationChars: 29254, localMaxContextChars: 6000);
        Assert.False(largeThreadLocked.IsAgy);
        Assert.False(largeThreadLocked.IsGrid);
        Assert.Equal("explicit_local_prefix", largeThreadLocked.Reason);
    }

    [Fact]
    public async Task SecretProtector_EncryptsAtRestAndDatabaseAutoMigratesPlaintextKeys()
    {
        var tmpDir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "haven_secret_test_" + Guid.NewGuid().ToString("N")[..8]);
        System.IO.Directory.CreateDirectory(tmpDir);
        var dbPath = System.IO.Path.Combine(tmpDir, "test.db");

        try
        {
            var protector = new AshServer.Auth.SecretProtector(tmpDir);
            var ct1 = protector.Protect("sk-ant-secret-12345");
            var ct2 = protector.Protect("sk-ant-secret-12345");
            Assert.NotNull(ct1);
            Assert.StartsWith(AshServer.Auth.SecretProtector.CipherPrefix, ct1);
            Assert.NotEqual(ct1, ct2); // fresh random nonce each time
            Assert.Equal("sk-ant-secret-12345", protector.Unprotect(ct1));
            Assert.Equal("legacy-plain-key", protector.Unprotect("legacy-plain-key"));
            Assert.True(System.IO.File.Exists(protector.MasterKeyPath));

            // Tampered ciphertext must fail authentication
            var tampered = ct1![..^4] + "AAAA";
            Assert.False(protector.TryUnprotect(tampered, out _));

            // Database encrypts API keys on CreateBackend and decrypts transparently on read
            var db = new AshServer.Data.Database(dbPath);
            db.Initialize();
            var created = await db.CreateBackend("Anthropic", "anthropic", "https://api.anthropic.com", "sk-ant-live-key");
            Assert.Equal("sk-ant-live-key", created.ApiKey);

            // Inspect raw SQLite column directly — must be ciphertext, never plaintext
            using (var conn = db.Open())
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = "SELECT api_key FROM ai_backends WHERE id = $id";
                cmd.Parameters.AddWithValue("$id", created.Id);
                var rawStored = (string)cmd.ExecuteScalar()!;
                Assert.StartsWith(AshServer.Auth.SecretProtector.CipherPrefix, rawStored);
                Assert.DoesNotContain("sk-ant-live-key", rawStored);

                // Inject a simulated legacy plaintext row and verify Initialize() auto-migrates it
                using var ins = conn.CreateCommand();
                ins.CommandText = "INSERT INTO ai_backends (name, type, base_url, api_key) VALUES ('LegacyOAI', 'openai', 'https://api.openai.com', 'sk-legacy-plaintext')";
                ins.ExecuteNonQuery();
            }

            db.Initialize();

            using (var conn = db.Open())
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = "SELECT api_key FROM ai_backends WHERE name = 'LegacyOAI'";
                var migratedRaw = (string)cmd.ExecuteScalar()!;
                Assert.StartsWith(AshServer.Auth.SecretProtector.CipherPrefix, migratedRaw);
            }

            var all = await db.GetAllBackends();
            Assert.Equal("sk-legacy-plaintext", all.Single(b => b.Name == "LegacyOAI").ApiKey);

            // AgyPolicyBuilder protects master key & OAuth files
            var policyJson = AgyPolicyBuilder.BuildPolicySettingsJson("ask", protectHavenFiles: true, null, null, null, [tmpDir]);
            Assert.Contains(".haven_master.key", policyJson);
            Assert.Contains("google_oauth_tokens.json", policyJson);
            Assert.Contains("google_client_secret.json", policyJson);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try { System.IO.Directory.Delete(tmpDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void BackendManager_IsCloudBackendAndNonChatCloudFiltering_ClassifyAccurately()
    {
        // Local / LAN / Mesh VPN backends -> NOT cloud
        Assert.False(BackendManager.IsCloudBackend("haven_cpp", "http://127.0.0.1:11436"));
        Assert.False(BackendManager.IsCloudBackend("ollama", "http://localhost:11434"));
        Assert.False(BackendManager.IsCloudBackend("openai_compat", "http://192.168.1.42:8080"));
        Assert.False(BackendManager.IsCloudBackend("openai_compat", "http://100.88.24.10:11436")); // NetBird/Tailscale CGNAT
        Assert.False(BackendManager.IsCloudBackend("openai_compat", "http://gpu-rig.local:8000"));

        // Commercial cloud APIs -> cloud
        Assert.True(BackendManager.IsCloudBackend("openai", "https://api.openai.com"));
        Assert.True(BackendManager.IsCloudBackend("anthropic", "https://api.anthropic.com"));
        Assert.True(BackendManager.IsCloudBackend("gemini", "https://generativelanguage.googleapis.com"));
        Assert.True(BackendManager.IsCloudBackend("gemini_oauth", "https://generativelanguage.googleapis.com"));
        Assert.True(BackendManager.IsCloudBackend("azure", "https://my-res.openai.azure.com/openai/v1"));
        Assert.True(BackendManager.IsCloudBackend("openai_compat", "https://openrouter.ai/api"));
        Assert.True(BackendManager.IsCloudBackend("openai_compat", "https://api.groq.com/openai"));

        // Non-chat OpenAI utility models filtered; chat models preserved
        Assert.True(BackendManager.IsNonChatHelperModel("whisper-1"));
        Assert.True(BackendManager.IsNonChatHelperModel("tts-1-hd"));
        Assert.True(BackendManager.IsNonChatHelperModel("dall-e-3"));
        Assert.True(BackendManager.IsNonChatHelperModel("gpt-image-1"));
        Assert.True(BackendManager.IsNonChatHelperModel("text-embedding-3-large"));
        Assert.True(BackendManager.IsNonChatHelperModel("omni-moderation-latest"));
        Assert.False(BackendManager.IsNonChatHelperModel("gpt-4o"));
        Assert.False(BackendManager.IsNonChatHelperModel("claude-sonnet-4-6"));
        Assert.False(BackendManager.IsNonChatHelperModel("gemini-2.5-pro"));
    }

    [Fact]
    public void SmartAutoRouter_SeparatesCloudApisFromLocalModelsAndRespectsLocalLock()
    {
        var mixedInput = new List<ModelDescriptor>
        {
            new("4:gemma4.5-e4b-iq4xs-mmproj", "gemma4.5-e4b-iq4xs-mmproj", 4, "Haven C++ Local", "haven_cpp", IsActive: true, IsCloud: false),
            new("9:gpt-4o", "gpt-4o", 9, "OpenAI", "openai", IsActive: false, IsCloud: true),
            new("10:claude-sonnet-4-6", "claude-sonnet-4-6", 10, "Anthropic", "anthropic", IsActive: false, IsCloud: true)
        };
        var grid = ("grid:rig-1/ava-26b", "Compute Grid (RTX-Node · ava-26b)");

        // DescribeAutoMode advertises Local-First + Cloud API honestly
        var (expose, label) = SmartAutoRouter.DescribeAutoMode(1, 0, agyAvailable: false, enabled: true, cloudModelCount: 2);
        Assert.True(expose);
        Assert.Equal("🧭 Haven Auto (Local-First + Cloud API)", label);

        // 1. Casual chat NEVER burns paid Cloud API credits when a local model exists
        var casual = SmartAutoRouter.RouteWithCandidates(
            "Hey, how is your day going?", mixedInput, null, null, agyPermitted: false, agyQuotaHealthy: false, configuredDefault: null);
        Assert.False(casual.IsCloud);
        Assert.Equal("4:gemma4.5-e4b-iq4xs-mmproj", casual.TargetModelId);
        Assert.Equal("local_first_default", casual.Reason);

        // 2. Complex prompt escalates to Cloud API when no AGY and no Grid exist
        var complexCloud = SmartAutoRouter.RouteWithCandidates(
            "Write a Python script to benchmark SQLite WAL mode", mixedInput, null, null, agyPermitted: false, agyQuotaHealthy: false, configuredDefault: null);
        Assert.True(complexCloud.IsCloud);
        Assert.Equal("10:claude-sonnet-4-6", complexCloud.TargetModelId);
        Assert.Equal("complex_prompt_cloud_escalation", complexCloud.Reason);

        // 3. Private Compute Grid GPU still takes priority over paid Cloud APIs
        var complexGrid = SmartAutoRouter.RouteWithCandidates(
            "Write a Python script to benchmark SQLite WAL mode", mixedInput, grid, null, agyPermitted: false, agyQuotaHealthy: false, configuredDefault: null);
        Assert.True(complexGrid.IsGrid);
        Assert.False(complexGrid.IsCloud);

        // 4. Local failover reaches Cloud API when no Grid/AGY, EXCEPT when /local-locked
        var normalLocal = new AutoRouteDecision("4:gemma4.5-e4b-iq4xs-mmproj", null, "Local", "local_first_default", "hi", false);
        var failoverCloud = SmartAutoRouter.ResolveFailoverWithCandidates(normalLocal, mixedInput, null, null, agyPermitted: false, configuredDefault: null);
        Assert.NotNull(failoverCloud);
        Assert.True(failoverCloud!.IsCloud);
        Assert.Equal("local_failover_cloud", failoverCloud.Reason);

        var lockedLocal = normalLocal with { Reason = "explicit_local_prefix" };
        Assert.Null(SmartAutoRouter.ResolveFailoverWithCandidates(lockedLocal, mixedInput, null, null, agyPermitted: false, configuredDefault: null));
    }

    private sealed class CapturingHttpHandler : System.Net.Http.HttpMessageHandler
    {
        public System.Net.Http.HttpRequestMessage? LastRequest { get; private set; }
        public string? LastBody { get; private set; }
        private readonly Func<System.Net.Http.HttpRequestMessage, System.Net.Http.HttpResponseMessage> _responder;

        public CapturingHttpHandler(Func<System.Net.Http.HttpRequestMessage, System.Net.Http.HttpResponseMessage> responder)
            => _responder = responder;

        protected override async System.Threading.Tasks.Task<System.Net.Http.HttpResponseMessage> SendAsync(
            System.Net.Http.HttpRequestMessage request, System.Threading.CancellationToken cancellationToken)
        {
            LastRequest = request;
            LastBody = request.Content != null ? await request.Content.ReadAsStringAsync(cancellationToken) : null;
            return _responder(request);
        }
    }

    [Fact]
    public async Task CloudBackends_AnthropicToolsVision_GeminiVision_And_AzureAuth_WorkCleanly()
    {
        const string png1x1 = "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg==";

        // 1. Anthropic ChatWithTools + Vision + alternating role coalescing
        var anthHandler = new CapturingHttpHandler(_ => new System.Net.Http.HttpResponseMessage(System.Net.HttpStatusCode.OK)
        {
            Content = new System.Net.Http.StringContent(
                """{"content":[{"type":"text","text":"Checking time."},{"type":"tool_use","id":"toolu_123","name":"get_time","input":{"tz":"UTC"}}]}""",
                System.Text.Encoding.UTF8, "application/json")
        });
        using var anthHttp = new System.Net.Http.HttpClient(anthHandler);
        var anth = new AnthropicBackend("https://api.anthropic.com", "sk-ant-test", anthHttp);
        var msgs = new List<AshServer.Models.ChatMessage>
        {
            new("system", "You are Haven."),
            new("user", "Inspect this image and get time.", [$"data:image/png;base64,{png1x1}"]),
            new("tool", "prev tool output")
        };
        var tools = System.Text.Json.JsonDocument.Parse(
            """[{"type":"function","function":{"name":"get_time","description":"Get current time","parameters":{"type":"object","properties":{"tz":{"type":"string"}}}}}]""").RootElement;

        var toolResp = await anth.ChatWithTools("claude-sonnet-4-6", msgs, tools);
        Assert.Equal("sk-ant-test", anthHandler.LastRequest!.Headers.GetValues("x-api-key").Single());
        Assert.Contains("\"input_schema\"", anthHandler.LastBody);
        Assert.Contains("\"media_type\":\"image/png\"", anthHandler.LastBody);
        Assert.Equal("Checking time.", toolResp.GetProperty("content").GetString());
        Assert.Equal("get_time", toolResp.GetProperty("tool_calls")[0].GetProperty("function").GetProperty("name").GetString());

        // 2. Gemini vision parts builder converts base64/data URLs to inlineData
        var gemPartsJson = System.Text.Json.JsonSerializer.Serialize(GeminiBackend.BuildGeminiParts("What is this?", [$"data:image/png;base64,{png1x1}"]));
        Assert.Contains("\"inlineData\"", gemPartsJson);
        Assert.Contains("\"mimeType\":\"image/png\"", gemPartsJson);

        // 3. Azure OpenAI backend sends api-key header + handles both AI Foundry v1 and classic deployment URLs
        var azureHandler = new CapturingHttpHandler(_ => new System.Net.Http.HttpResponseMessage(System.Net.HttpStatusCode.OK)
        {
            Content = new System.Net.Http.StringContent("""{"data":[{"id":"gpt-4o"}]}""", System.Text.Encoding.UTF8, "application/json")
        });
        using var azureHttp = new System.Net.Http.HttpClient(azureHandler);
        var azureV1 = new AzureOpenAiBackend("https://demo.openai.azure.com/openai/v1", "az-secret-key", azureHttp);
        var v1Models = await azureV1.ListModels();
        Assert.Equal(["gpt-4o"], v1Models);
        Assert.Equal("https://demo.openai.azure.com/openai/v1/models", azureHandler.LastRequest!.RequestUri!.ToString());
        Assert.Equal("az-secret-key", azureHandler.LastRequest!.Headers.GetValues("api-key").Single());
        Assert.Null(azureHandler.LastRequest!.Headers.Authorization);

        var azureClassic = new AzureOpenAiBackend("https://demo.openai.azure.com/openai/deployments/my-gpt4o?api-version=2024-10-21", "az-secret-key", azureHttp);
        Assert.Equal(["my-gpt4o"], await azureClassic.ListModels());

        // 4. OpenAiCompatBackend avoids doubling /v1/v1 when user pastes baseUrl ending in /v1
        var oaiHandler = new CapturingHttpHandler(_ => new System.Net.Http.HttpResponseMessage(System.Net.HttpStatusCode.OK)
        {
            Content = new System.Net.Http.StringContent("""{"data":[{"id":"gpt-4o"}]}""", System.Text.Encoding.UTF8, "application/json")
        });
        using var oaiHttp = new System.Net.Http.HttpClient(oaiHandler);
        var oai = new OpenAiCompatBackend("https://openrouter.ai/api/v1", "or-key", oaiHttp);
        await oai.ListModels();
        Assert.Equal("https://openrouter.ai/api/v1/models", oaiHandler.LastRequest!.RequestUri!.ToString());
        Assert.Equal("Haven AI Suite", oaiHandler.LastRequest!.Headers.GetValues("X-Title").Single());
    }
}
