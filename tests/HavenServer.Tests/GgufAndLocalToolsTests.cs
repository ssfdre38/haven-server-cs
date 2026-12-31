using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using AshServer.Agent;
using AshServer.AI;
using AshServer.Chat;
using AshServer.Models;
using Xunit;
using Xunit.Abstractions;

namespace HavenServer.Tests;

public sealed class GgufAndLocalToolsTests(ITestOutputHelper output)
{
    private static string CreateSyntheticGgufFile(
        string directory,
        string fileName,
        string arch,
        string modelName,
        uint blockCount,
        bool includeVisionTensors,
        string? customHavenFlag = null)
    {
        var path = Path.Combine(directory, fileName);
        using var fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None);
        using var bw = new BinaryWriter(fs, Encoding.UTF8, leaveOpen: true);

        void WriteGgufStr(string s)
        {
            var bytes = Encoding.UTF8.GetBytes(s);
            bw.Write((ulong)bytes.Length);
            bw.Write(bytes);
        }

        var kvEntries = new List<Action>
        {
            () => { WriteGgufStr("general.architecture"); bw.Write(8u); WriteGgufStr(arch); },
            () => { WriteGgufStr("general.name"); bw.Write(8u); WriteGgufStr(modelName); },
            () => { WriteGgufStr($"{arch}.block_count"); bw.Write(4u); bw.Write(blockCount); },
            () => { WriteGgufStr($"{arch}.embedding_length"); bw.Write(4u); bw.Write(2560u); },
            () => { WriteGgufStr($"{arch}.rope.freq_base"); bw.Write(6u); bw.Write(1000000.0f); },
            () =>
            {
                // Simulated tokenizer.ggml.tokens array to verify fast seek-skip works cleanly
                WriteGgufStr("tokenizer.ggml.tokens");
                bw.Write(9u); // ARRAY
                bw.Write(8u); // STRING
                bw.Write(3UL);
                WriteGgufStr("<bos>");
                WriteGgufStr("hello");
                WriteGgufStr("<eos>");
            }
        };

        if (!string.IsNullOrEmpty(customHavenFlag))
        {
            kvEntries.Add(() =>
            {
                WriteGgufStr("haven.custom_math");
                bw.Write(8u);
                WriteGgufStr(customHavenFlag);
            });
        }

        var tensors = new List<(string Name, ulong[] Dims, uint GgmlType, ulong Offset)>
        {
            ("token_embd.weight", [2560UL, 262144UL], 23u, 0UL),       // IQ4_XS
            ("blk.0.attn_q.weight", [2560UL, 2560UL], 23u, 1024UL),    // IQ4_XS
            ("blk.0.attn_norm.weight", [2560UL], 0u, 2048UL)           // F32
        };

        if (includeVisionTensors)
        {
            tensors.Add(("v.blk.0.attn_q.weight", [1152UL, 1152UL], 1u, 4096UL)); // F16
            tensors.Add(("mm.input_projection.weight", [1152UL, 2560UL], 1u, 8192UL)); // F16
        }

        // GGUF v3 header
        bw.Write(0x46554747u); // "GGUF"
        bw.Write(3u);          // version 3
        bw.Write((ulong)tensors.Count);
        bw.Write((ulong)kvEntries.Count);

        foreach (var kv in kvEntries)
            kv();

        foreach (var (name, dims, ggmlType, offset) in tensors)
        {
            WriteGgufStr(name);
            bw.Write((uint)dims.Length);
            foreach (var d in dims) bw.Write(d);
            bw.Write(ggmlType);
            bw.Write(offset);
        }

        return path;
    }

    [Fact]
    public void GgufInspector_ParsesHeaderMetadataQuantMixAndComparesTwoModels()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"haven_gguf_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var mmproj = CreateSyntheticGgufFile(
                tempDir, "gemma4.5-e4b-iq4xs-mmproj.gguf", "gemma4", "Gemma-4.5-E4B-MMProj",
                blockCount: 42, includeVisionTensors: true, customHavenFlag: "turbo-hadamard-v2");
            var baseOnly = CreateSyntheticGgufFile(
                tempDir, "gemma4.5-e4b-iq4xs.gguf", "gemma4", "Gemma-4.5-E4B-Base",
                blockCount: 42, includeVisionTensors: false, customHavenFlag: "turbo-hadamard-v1");

            var report = GgufInspector.InspectFile(mmproj);
            Assert.Equal(3u, report.Version);
            Assert.Equal("gemma4", report.Architecture);
            Assert.Equal("Gemma-4.5-E4B-MMProj", report.ModelName);
            Assert.Equal(5UL, report.TensorCount);
            Assert.Equal(2, report.VisionTensorCount);
            Assert.Equal(2, report.QuantHistogram["IQ4_XS"]);
            Assert.Equal(2, report.QuantHistogram["F16"]);
            Assert.Equal(1, report.QuantHistogram["F32"]);
            Assert.Equal("turbo-hadamard-v2", report.Metadata["haven.custom_math"]);

            var compact = GgufInspector.FormatCompactSelfAwarenessBlock(mmproj);
            Assert.Contains("gemma4", compact);
            Assert.Contains("layers=42", compact);
            Assert.Contains("haven.custom_math=turbo-hadamard-v2", compact);
            Assert.Contains("Embedded Vision Tensors: 2", compact);

            var diff = GgufInspector.CompareFiles(mmproj, baseOnly);
            Assert.Contains("GGUF SIDE-BY-SIDE COMPARISON", diff);
            Assert.Contains("haven.custom_math", diff);
            Assert.Contains("turbo-hadamard-v2", diff);
            Assert.Contains("turbo-hadamard-v1", diff);
            Assert.Contains("F16", diff);
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task AgentTools_EnforcesAdminGateForLocalToolsAndRedirectsGgufReads()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"haven_tools_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var ggufPath = CreateSyntheticGgufFile(
                tempDir, "sample-model.gguf", "gemma4", "Sample-Gemma", 42, includeVisionTensors: false);
            var notePath = Path.Combine(tempDir, "notes.txt");
            await File.WriteAllTextAsync(notePath, "line1\nline2\nline3\n");

            var argsGguf = JsonSerializer.Deserialize<JsonElement>(JsonSerializer.Serialize(new { path = ggufPath }));
            var argsNote = JsonSerializer.Deserialize<JsonElement>(JsonSerializer.Serialize(new { path = notePath }));
            var argsDir  = JsonSerializer.Deserialize<JsonElement>(JsonSerializer.Serialize(new { path = tempDir, pattern = "*.gguf" }));

            // Non-admin must be strictly rejected
            var deniedInspect = await AgentTools.Execute("inspect_gguf", argsGguf, isAdmin: false);
            var deniedRead    = await AgentTools.Execute("read_local_file", argsNote, isAdmin: false);
            var deniedList    = await AgentTools.Execute("list_local_dir", argsDir, isAdmin: false);
            Assert.Contains("requires Administrator privileges", deniedInspect);
            Assert.Contains("requires Administrator privileges", deniedRead);
            Assert.Contains("requires Administrator privileges", deniedList);

            // Admin can inspect GGUF, read local text, redirect .gguf through read_local_file, and list directories
            var okInspect = await AgentTools.Execute("inspect_gguf", argsGguf, isAdmin: true);
            Assert.Contains("GGUF HEADER & ARCHITECTURE INSPECTION", okInspect);
            Assert.Contains("Sample-Gemma", okInspect);

            var okRedirect = await AgentTools.Execute("read_local_file", argsGguf, isAdmin: true);
            Assert.Contains("GGUF HEADER & ARCHITECTURE INSPECTION", okRedirect);

            var okNote = await AgentTools.Execute("read_local_file", argsNote, isAdmin: true);
            Assert.Contains("1: line1", okNote);
            Assert.Contains("3: line3", okNote);

            var okDir = await AgentTools.Execute("list_local_dir", argsDir, isAdmin: true);
            Assert.Contains("sample-model.gguf", okDir);
            Assert.DoesNotContain("notes.txt", okDir);
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void HavenCppBackend_ParsePromptToolCalls_HandlesTagsUnescapedWinPathsGemmaCallsAndPlainText()
    {
        var allowed = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "inspect_gguf", "read_local_file", "list_local_dir", "get_time"
        };

        // 1. Standard <tool_call> with unescaped Windows path containing \t and \U!
        var rawWin = """
            Let me check that model for you.
            <tool_call>{"name": "inspect_gguf", "arguments": {"path": "C:\Users\admin\temp\gemma4.5-e4b-iq4xs-mmproj.gguf"}}</tool_call>
            """;
        var (clean1, calls1) = HavenCppBackend.ParsePromptToolCalls(rawWin, allowed);
        Assert.Equal("Let me check that model for you.", clean1);
        Assert.Single(calls1);
        Assert.Equal("inspect_gguf", calls1[0].Name);
        using (var argDoc = JsonDocument.Parse(calls1[0].ArgumentsJson))
        {
            Assert.Equal(@"C:\Users\admin\temp\gemma4.5-e4b-iq4xs-mmproj.gguf", argDoc.RootElement.GetProperty("path").GetString());
        }

        // 2. Multiple <|tool_call|> blocks
        var rawMulti = """
            <|tool_call|>{"name": "list_local_dir", "arguments": {"path": "C:\\Users\\admin\\gemma4-turbo-family"}}<|/tool_call|>
            <|tool_call|>{"name": "get_time", "arguments": {}}<|/tool_call|>
            """;
        var (clean2, calls2) = HavenCppBackend.ParsePromptToolCalls(rawMulti, allowed);
        Assert.Equal("", clean2);
        Assert.Equal(2, calls2.Count);
        Assert.Equal("list_local_dir", calls2[0].Name);
        Assert.Equal("get_time", calls2[1].Name);

        // 2b. Symmetric <|tool_call|>...<|tool_call|> without slash
        var rawSymmetric = """<|tool_call|>{"name": "get_time", "arguments": {}}<|tool_call|>""";
        var (clean2b, calls2b) = HavenCppBackend.ParsePromptToolCalls(rawSymmetric, allowed);
        Assert.Equal("", clean2b);
        Assert.Single(calls2b);
        Assert.Equal("get_time", calls2b[0].Name);

        // 3. Gemma 4 native call:tool_name{...} syntax
        var rawGemma = """<|tool_call>call:inspect_gguf{path:<|"|>C:\Users\admin\gemma4-turbo-family\gemma4.5-e4b-iq4xs.gguf<|"|>}<tool_call|>""";
        var (_, calls3) = HavenCppBackend.ParsePromptToolCalls(rawGemma, allowed);
        Assert.Single(calls3);
        Assert.Equal("inspect_gguf", calls3[0].Name);
        using (var argDoc = JsonDocument.Parse(calls3[0].ArgumentsJson))
        {
            Assert.Equal(@"C:\Users\admin\gemma4-turbo-family\gemma4.5-e4b-iq4xs.gguf", argDoc.RootElement.GetProperty("path").GetString());
        }

        // 4. Plain conversational reply with example JSON must NOT false-positive
        var rawPlain = """
            Here is an example JSON config:
            ```json
            {"name": "Daniel", "role": "owner"}
            ```
            """;
        var (clean4, calls4) = HavenCppBackend.ParsePromptToolCalls(rawPlain, allowed);
        Assert.Empty(calls4);
        Assert.Contains("Daniel", clean4);
    }

    [Fact]
    public async Task HavenCppBackend_ProbeAndChatWithTools_BridgesOpenAiToolCallsCleanly()
    {
        string? capturedChatBody = null;
        var handler = new StubHttpMessageHandler(async (req, ct) =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (path == "/health")
            {
                return JsonResponse("""{"status":"sovereign_online","engine":"haven-cpp-v2.0","backend":"cpu_avx2","vision":true}""");
            }
            if (path == "/v1/models")
            {
                return JsonResponse("""{"object":"list","data":[{"id":"gemma4.5-e4b-iq4xs-mmproj","filename":"gemma4.5-e4b-iq4xs-mmproj.gguf","size_bytes":6046138272,"active":true}]}""");
            }
            if (path == "/v1/chat/completions")
            {
                capturedChatBody = await req.Content!.ReadAsStringAsync(ct);
                return JsonResponse("""
                {
                  "choices": [
                    {
                      "message": {
                        "role": "assistant",
                        "content": "<tool_call>{\"name\": \"inspect_gguf\", \"arguments\": {\"path\": \"C:\\Users\\admin\\gemma4-turbo-family\\gemma4.5-e4b-iq4xs.gguf\"}}</tool_call>"
                      }
                    }
                  ]
                }
                """);
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        using var http = new HttpClient(handler);
        var backend = new HavenCppBackend("http://127.0.0.1:11436", "none", http);

        var info = await backend.ProbeRuntimeInfoAsync();
        Assert.NotNull(info);
        Assert.Equal("haven-cpp-v2.0", info!.Engine);
        Assert.Equal("cpu_avx2", info.HardwareBackend);
        Assert.True(info.VisionEnabled);
        Assert.Equal("gemma4.5-e4b-iq4xs-mmproj.gguf", info.ActiveModelFilename);

        var msgs = new List<ChatMessage>
        {
            new("system", "You are Haven."),
            new("user", @"Check C:\Users\admin\gemma4-turbo-family\gemma4.5-e4b-iq4xs.gguf")
        };

        var msgEl = await backend.ChatWithTools("gemma4.5-e4b-iq4xs-mmproj", msgs, AgentTools.AdminLocalToolDefinitions);
        Assert.NotNull(capturedChatBody);
        Assert.Contains("\"enable_tools\":false", capturedChatBody);
        Assert.Contains("inspect_gguf", capturedChatBody);

        Assert.True(msgEl.TryGetProperty("tool_calls", out var tcs));
        Assert.Equal(1, tcs.GetArrayLength());
        var fn = tcs[0].GetProperty("function");
        Assert.Equal("inspect_gguf", fn.GetProperty("name").GetString());
        Assert.Contains("gemma4.5-e4b-iq4xs.gguf", fn.GetProperty("arguments").GetString());
    }

    [Theory]
    [InlineData(@"here look at C:\Users\admin\gemma4-turbo-family\gemma4.5-e4b-iq4xs-mmproj.gguf", true)]
    [InlineData("look at gemma4.5-e4b-iq4xs.gguf in the same folder", true)]
    [InlineData("can you inspect your headers and compare the model files?", true)]
    [InlineData("list the files in that directory", true)]
    [InlineData("hey haven how is your day going?", false)]
    [InlineData("check out https://barrersoftware.com for details", false)]
    public void ChatHandler_ShouldAutoEnableLocalAgent_DetectsLocalPathsAndGgufRequests(string prompt, bool expected)
    {
        Assert.Equal(expected, ChatHandler.ShouldAutoEnableLocalAgent(prompt));
    }

    [Fact]
    public void GgufInspector_InspectsLiveGemma45ModelsWhenPresentOnHost()
    {
        var mmproj = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "gemma4-turbo-family", "gemma4.5-e4b-iq4xs-mmproj.gguf");
        var baseModel = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "gemma4-turbo-family", "gemma4.5-e4b-iq4xs.gguf");
        if (!File.Exists(mmproj)) return;

        var sw = System.Diagnostics.Stopwatch.StartNew();
        var compact = GgufInspector.FormatCompactSelfAwarenessBlock(mmproj);
        var inspectMs = sw.ElapsedMilliseconds;
        output.WriteLine($"=== SELF-AWARENESS ({inspectMs} ms) ===\n{compact}");
        Assert.Contains("gemma4", compact, StringComparison.OrdinalIgnoreCase);

        if (File.Exists(baseModel))
        {
            var diff = GgufInspector.CompareFiles(mmproj, baseModel);
            output.WriteLine($"\n=== DIFF ===\n{diff}");
            Assert.Contains("GGUF SIDE-BY-SIDE COMPARISON", diff);
        }
    }

    private static HttpResponseMessage JsonResponse(string json) =>
        new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private sealed class StubHttpMessageHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            responder(request, cancellationToken);
    }
}
