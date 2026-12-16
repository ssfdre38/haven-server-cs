using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Claims;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AshServer.AI;
using AshServer.Chat;
using AshServer.Controllers;
using AshServer.Data;
using AshServer.Personality;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace HavenServer.Tests;

public sealed class EngineControlTests
{
    private static (HardwareProfiler profiler, HavenStackController controller, string tempDir) CreateTestStack(
        Dictionary<string, string?>? extraConfig = null,
        bool isAdmin = true)
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "haven_engine_ctrl_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);

        var dict = new Dictionary<string, string?>
        {
            ["Database:Path"] = Path.Combine(tempDir, "test.db"),
            ["HavenStack:AutoStart"] = "false",
            ["HavenStack:LlmUrl"] = "http://127.0.0.1:19991",
            ["HavenStack:DiffusionUrl"] = "http://127.0.0.1:19992",
            ["HavenStack:VoiceUrl"] = "http://127.0.0.1:19993"
        };
        if (extraConfig != null)
        {
            foreach (var kv in extraConfig) dict[kv.Key] = kv.Value;
        }

        var cfg = new ConfigurationBuilder().AddInMemoryCollection(dict).Build();
        var db = new Database(Path.Combine(tempDir, "test.db"));
        var grid = new GridManager(db);
        var agy = new AgyCliSubsystem(cfg);
        var backends = new BackendManager(db, grid, agy: agy, config: cfg);
        var profiler = new HardwareProfiler(db, cfg, backends);
        var diffusion = new HavenDiffusionService(profiler, cfg);
        var hmb = new HavenHmbService(profiler);
        var hub = new HavenModelHubService(cfg, profiler, hmb, backends);
        var personality = new PersonalityLoader(tempDir);
        var guard = new PromptGuard(cfg, NullLogger<PromptGuard>.Instance);

        var controller = new HavenStackController(profiler, backends, diffusion, hmb, hub, personality, guard, agy);
        var claims = new List<Claim> { new Claim("sub", "tester") };
        if (isAdmin) claims.Add(new Claim("is_admin", "true"));
        controller.ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext
            {
                User = new ClaimsPrincipal(new ClaimsIdentity(claims, "TestAuth"))
            }
        };

        return (profiler, controller, tempDir);
    }

    [Fact]
    public void HardwareProfiler_BinaryDiscovery_HonorsExplicitConfigPaths()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "haven_bin_disc_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var fakeLlm = Path.Combine(tempDir, "haven-server-custom.exe");
            var fakeDiff = Path.Combine(tempDir, "haven-diff-custom.exe");
            var fakeVoice = Path.Combine(tempDir, "haven-voice-custom.exe");
            File.WriteAllText(fakeLlm, "stub");
            File.WriteAllText(fakeDiff, "stub");
            File.WriteAllText(fakeVoice, "stub");

            var (profiler, _, stackDir) = CreateTestStack(new Dictionary<string, string?>
            {
                ["HavenStack:LlmBinaryPath"] = fakeLlm,
                ["HavenStack:DiffusionBinaryPath"] = fakeDiff,
                ["HavenStack:VoiceBinaryPath"] = fakeVoice
            });
            try
            {
                Assert.Equal(fakeLlm, profiler.FindHavenCppBinary());
                Assert.Equal(fakeDiff, profiler.FindHavenDiffusionBinary());
                Assert.Equal(fakeVoice, profiler.FindHavenVoiceBinary());
                Assert.False(profiler.IsLlmManagedRunning);
                Assert.False(profiler.IsDiffusionManagedRunning);
                Assert.False(profiler.IsVoiceManagedRunning);
            }
            finally
            {
                try { Directory.Delete(stackDir, true); } catch { }
            }
        }
        finally
        {
            try { Directory.Delete(tempDir, true); } catch { }
        }
    }

    [Fact]
    public async Task HavenStackController_StartAndStop_RequiresAdminRole()
    {
        var (_, controller, tempDir) = CreateTestStack(isAdmin: false);
        try
        {
            var startRes = Assert.IsType<ObjectResult>(await controller.StartStackEngine("llm", CancellationToken.None));
            Assert.Equal(403, startRes.StatusCode);

            var stopRes = Assert.IsType<ObjectResult>(controller.StopStackEngine("diffusion"));
            Assert.Equal(403, stopRes.StatusCode);
        }
        finally
        {
            try { Directory.Delete(tempDir, true); } catch { }
        }
    }

    [Fact]
    public async Task HavenStackController_AdminStopExternalAndUnknownEngine_HandledSafely()
    {
        var (_, controller, tempDir) = CreateTestStack(isAdmin: true);
        try
        {
            var unkRes = Assert.IsType<ObjectResult>(await controller.StartStackEngine("nonexistent", CancellationToken.None));
            Assert.Equal(400, unkRes.StatusCode);

            var stopLlmRes = Assert.IsType<ObjectResult>(controller.StopStackEngine("llm"));
            Assert.Equal(409, stopLlmRes.StatusCode);

            var stopDiffRes = Assert.IsType<ObjectResult>(controller.StopStackEngine("diffusion"));
            Assert.Equal(409, stopDiffRes.StatusCode);

            var stopVoiceRes = Assert.IsType<ObjectResult>(controller.StopStackEngine("voice"));
            Assert.Equal(409, stopVoiceRes.StatusCode);
        }
        finally
        {
            try { Directory.Delete(tempDir, true); } catch { }
        }
    }

    [Fact]
    public async Task HavenStackController_GetStackStatus_IncludesInstallAndCanStartMetadata()
    {
        var (_, controller, tempDir) = CreateTestStack(isAdmin: true);
        try
        {
            var okRes = Assert.IsType<OkObjectResult>(await controller.GetStackStatus(CancellationToken.None));
            var json = JsonSerializer.Serialize(okRes.Value);
            using var doc = JsonDocument.Parse(json);
            var llm = doc.RootElement.GetProperty("llm");
            var diff = doc.RootElement.GetProperty("diffusion");
            var voice = doc.RootElement.GetProperty("voice");

            Assert.True(llm.TryGetProperty("installed", out _));
            Assert.True(llm.TryGetProperty("can_start", out _));
            Assert.True(llm.TryGetProperty("managed", out _));
            Assert.True(llm.TryGetProperty("download_url", out _));

            Assert.True(diff.TryGetProperty("installed", out _));
            Assert.True(diff.TryGetProperty("can_start", out _));
            Assert.True(diff.TryGetProperty("managed", out _));
            Assert.True(diff.TryGetProperty("download_url", out _));

            Assert.True(voice.TryGetProperty("installed", out _));
            Assert.True(voice.TryGetProperty("can_start", out _));
            Assert.True(voice.TryGetProperty("managed", out _));
            Assert.True(voice.TryGetProperty("download_url", out _));
        }
        finally
        {
            try { Directory.Delete(tempDir, true); } catch { }
        }
    }
}
