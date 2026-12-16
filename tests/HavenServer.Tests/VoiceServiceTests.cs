using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AshServer.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace HavenServer.Tests;

public sealed class VoiceServiceTests
{
    private sealed class SimpleHttpClientFactory : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new();
    }

    private sealed class MockVocalForgeServer : IAsyncDisposable
    {
        private readonly TcpListener _listener;
        private readonly CancellationTokenSource _cts = new();
        private readonly Task _loop;
        public int Port { get; }
        public string? LastSpeechBody { get; private set; }

        public MockVocalForgeServer()
        {
            _listener = new TcpListener(IPAddress.Loopback, 0);
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _loop = Task.Run(() => RunAsync(_cts.Token));
        }

        private async Task RunAsync(CancellationToken ct)
        {
            while (!ct.IsCancellationRequested)
            {
                TcpClient client;
                try { client = await _listener.AcceptTcpClientAsync(ct); }
                catch { break; }

                _ = Task.Run(async () =>
                {
                    using (client)
                    await using (var s = client.GetStream())
                    {
                        var buf = new byte[16384];
                        int n = await s.ReadAsync(buf, ct);
                        if (n <= 0) return;
                        string req = Encoding.UTF8.GetString(buf, 0, n);
                        string firstLine = req.Split("\r\n")[0];
                        string path = firstLine.Split(' ')[1];
                        int bodyIdx = req.IndexOf("\r\n\r\n", StringComparison.Ordinal);
                        string body = bodyIdx >= 0 ? req[(bodyIdx + 4)..] : "";

                        byte[] respBody;
                        string ctHdr = "application/json";
                        if (path == "/api/health")
                        {
                            respBody = Encoding.UTF8.GetBytes("{\"ok\":true,\"service\":\"vocal-forge\",\"version\":\"0.3.0\"}");
                        }
                        else if (path == "/health")
                        {
                            respBody = Encoding.UTF8.GetBytes("{\"ok\":true,\"engine\":\"haven-voice\",\"model_loaded\":true,\"voices_count\":54,\"custom_presets_count\":5}");
                        }
                        else if (path == "/v1/audio/voices")
                        {
                            respBody = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
                            {
                                neural_installed = true,
                                voices = new[] { "ash", "daniel", "af_heart", "am_michael" },
                                presets = new[] { new { Name = "ash", Recipe = "0.65*af_heart+0.35*af_bella", Notes = "Haven companion" } }
                            }));
                        }
                        else if (path == "/v1/audio/speech")
                        {
                            LastSpeechBody = body;
                            // Minimal valid 48-byte PCM16 WAV payload
                            respBody = new byte[64];
                            Encoding.ASCII.GetBytes("RIFF").CopyTo(respBody, 0);
                            Encoding.ASCII.GetBytes("WAVE").CopyTo(respBody, 8);
                            ctHdr = "audio/wav";
                        }
                        else
                        {
                            respBody = Encoding.UTF8.GetBytes("{\"error\":\"not found\"}");
                        }

                        var hdr = $"HTTP/1.1 200 OK\r\nContent-Type: {ctHdr}\r\nContent-Length: {respBody.Length}\r\nConnection: close\r\n\r\n";
                        await s.WriteAsync(Encoding.ASCII.GetBytes(hdr), ct);
                        await s.WriteAsync(respBody, ct);
                    }
                }, ct);
            }
        }

        public async ValueTask DisposeAsync()
        {
            _cts.Cancel();
            try { _listener.Stop(); } catch { }
            try { await _loop; } catch { }
            _cts.Dispose();
        }
    }

    [Fact]
    public async Task VoiceService_AutoDetectsVocalForge_ListsVoices_AndForwardsVoiceAndSpeed()
    {
        await using var mock = new MockVocalForgeServer();
        var cfg = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Voice:HavenVoiceUrl"] = "off",
                ["Voice:VocalForgeUrl"] = $"http://127.0.0.1:{mock.Port}",
                ["Voice:TtsVoice"] = "ash"
            })
            .Build();

        var svc = new VoiceService(cfg, NullLogger<VoiceService>.Instance, new SimpleHttpClientFactory());

        var statusJson = JsonSerializer.Serialize(await svc.GetStatusSnapshotAsync());
        Assert.Contains("\"vocal_forge_online\":true", statusJson);
        Assert.Contains("\"tts_engine\":\"vocal_forge\"", statusJson);

        var voicesJson = JsonSerializer.Serialize(await svc.GetAvailableVoicesAsync());
        Assert.Contains("\"ash\"", voicesJson);
        Assert.Contains("\"af_heart\"", voicesJson);
        Assert.Contains("\"neural_installed\":true", voicesJson);

        var res = await svc.SynthesizeAsync("Hello Daniel, Vocal Forge bridge online!", preferOpusOgg: false, voice: "daniel", speed: 1.15f);
        Assert.True(res.Ok);
        Assert.Equal("vocal_forge", res.Engine);
        Assert.Equal("audio/wav", res.MimeType);
        Assert.NotNull(res.AudioBytes);
        Assert.True(res.AudioBytes!.Length >= 64);

        Assert.NotNull(mock.LastSpeechBody);
        using var reqDoc = JsonDocument.Parse(mock.LastSpeechBody!);
        Assert.Equal("daniel", reqDoc.RootElement.GetProperty("voice").GetString());
        Assert.InRange(reqDoc.RootElement.GetProperty("speed").GetSingle(), 1.14f, 1.16f);
    }

    [Fact]
    public async Task VoiceService_AutoDetectsHavenVoice_Priority1_ListsVoices_AndSynthesizes()
    {
        await using var mock = new MockVocalForgeServer();
        var cfg = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Voice:HavenVoiceUrl"] = $"http://127.0.0.1:{mock.Port}",
                ["Voice:VocalForgeUrl"] = "off",
                ["Voice:TtsVoice"] = "ash"
            })
            .Build();

        var svc = new VoiceService(cfg, NullLogger<VoiceService>.Instance, new SimpleHttpClientFactory());

        var statusJson = JsonSerializer.Serialize(await svc.GetStatusSnapshotAsync());
        Assert.Contains("\"haven_voice_online\":true", statusJson);
        Assert.Contains("\"tts_engine\":\"haven_voice\"", statusJson);

        var voicesJson = JsonSerializer.Serialize(await svc.GetAvailableVoicesAsync());
        Assert.Contains("\"ash\"", voicesJson);
        Assert.Contains("\"af_heart\"", voicesJson);

        var res = await svc.SynthesizeAsync("Hello Daniel, Haven Voice C++20 online!", preferOpusOgg: false, voice: "ash", speed: 1.05f);
        Assert.True(res.Ok);
        Assert.Equal("haven_voice", res.Engine);
        Assert.Equal("audio/wav", res.MimeType);
        Assert.NotNull(res.AudioBytes);
        Assert.True(res.AudioBytes!.Length >= 64);

        Assert.NotNull(mock.LastSpeechBody);
        using var reqDoc = JsonDocument.Parse(mock.LastSpeechBody!);
        Assert.Equal("ash", reqDoc.RootElement.GetProperty("voice").GetString());
        Assert.InRange(reqDoc.RootElement.GetProperty("speed").GetSingle(), 1.04f, 1.06f);
    }

    [Fact]
    public async Task VoiceService_DisabledVocalForgeUrl_SkipsProbeCleanly()
    {
        var cfg = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Voice:HavenVoiceUrl"] = "off",
                ["Voice:VocalForgeUrl"] = "off"
            })
            .Build();

        var svc = new VoiceService(cfg, NullLogger<VoiceService>.Instance, new SimpleHttpClientFactory());
        Assert.Equal("", svc.HavenVoiceUrl);
        Assert.Equal("", svc.VocalForgeUrl);
        Assert.False(await svc.IsHavenVoiceOnlineAsync());
        Assert.False(await svc.IsVocalForgeOnlineAsync());
    }
}
