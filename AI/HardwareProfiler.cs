using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AshServer.Data;

namespace AshServer.AI;

public class HardwareProfile
{
    public int CpuCores { get; set; }
    public bool HasCuda { get; set; }
    public string GpuName { get; set; } = "";
    public double GpuVramGb { get; set; }
    public double TotalRamGb { get; set; }
    public string RecommendedModelSize { get; set; } = "2b";
    public int OptimalThreads { get; set; }
    public int GpuLayers { get; set; }
}

public sealed record EngineControlResult(
    bool Ok,
    bool Online,
    bool Installed,
    bool AlreadyRunning,
    bool Managed,
    string Engine,
    string Url,
    string? BinaryPath,
    string Message);

public class HardwareProfiler
{
    private readonly Database _db;
    private readonly IConfiguration _config;
    private readonly BackendManager? _backends;
    private Process? _llmProcess;
    private Process? _diffusionProcess;
    private Process? _voiceProcess;
    private bool _llmDetached;
    private bool _diffusionDetached;
    private bool _voiceDetached;
    private readonly SemaphoreSlim _llmLaunchGate = new(1, 1);
    private readonly SemaphoreSlim _diffLaunchGate = new(1, 1);
    private readonly SemaphoreSlim _voiceLaunchGate = new(1, 1);
    private static readonly HttpClient ProbeHttp = new() { Timeout = TimeSpan.FromSeconds(2) };
    private const int DefaultLlmPort = 11436;
    private const int DefaultDiffusionPort = 1235;
    private const int DefaultVoicePort = 11440;

    public HardwareProfile? LastProfile { get; private set; }
    private DateTimeOffset _lastProfiledAt = DateTimeOffset.MinValue;
    public string ActiveLlmUrl { get; private set; } = $"http://127.0.0.1:{DefaultLlmPort}";
    public string ActiveLlmEngine { get; private set; } = "offline";
    public string ActiveDiffusionUrl { get; private set; } = $"http://127.0.0.1:{DefaultDiffusionPort}";
    public string ActiveDiffusionEngine { get; private set; } = "offline";
    public string ActiveVoiceUrl { get; private set; } = $"http://127.0.0.1:{DefaultVoicePort}";
    public string ActiveVoiceEngine { get; private set; } = "offline";
    public string SharedHmbVaultPath { get; private set; } = "";
    public string? InternalApiKey => _config["HavenStack:InternalApiKey"]?.Trim() is { Length: > 0 } k ? k : null;
    public bool IsLlmManagedRunning => IsProcessAlive(_llmProcess);
    public bool IsDiffusionManagedRunning => IsProcessAlive(_diffusionProcess);
    public bool IsVoiceManagedRunning => IsProcessAlive(_voiceProcess);

    private static bool IsProcessAlive(Process? p)
    {
        if (p == null) return false;
        try { return !p.HasExited; } catch { return false; }
    }

    public HardwareProfiler(Database db, IConfiguration config, BackendManager? backends = null)
    {
        _db = db;
        _config = config;
        _backends = backends;
    }

    public HardwareProfile ProfileSystem(bool forceRefresh = false)
    {
        if (!forceRefresh && LastProfile != null && (DateTimeOffset.UtcNow - _lastProfiledAt) < TimeSpan.FromSeconds(60))
            return LastProfile;

        var profile = new HardwareProfile();

        // 1. Detect CPU Cores (prefer physical cores, fallback to logical / 2)
        int logicalCores = Environment.ProcessorCount;
        profile.CpuCores = Math.Max(1, logicalCores / 2);
        profile.OptimalThreads = profile.CpuCores;

        // 2. Detect RAM
        profile.TotalRamGb = Math.Round(GetTotalRamGb(), 1);
        if (profile.TotalRamGb < 8)
            profile.RecommendedModelSize = "2b";
        else if (profile.TotalRamGb <= 16)
            profile.RecommendedModelSize = "9b"; // e.g. Gemma 4 Nano / E4B
        else
            profile.RecommendedModelSize = "27b"; // e.g. Ava 26B-A4B MoE / Gemma 4 Turbo

        // 3. Detect NVIDIA CUDA GPU name & VRAM via nvidia-smi
        var (hasCuda, gpuName, vramGb) = DetectCudaInfo();
        profile.HasCuda = hasCuda;
        profile.GpuName = gpuName;
        profile.GpuVramGb = vramGb;
        profile.GpuLayers = profile.HasCuda ? 999 : 0;

        LastProfile = profile;
        _lastProfiledAt = DateTimeOffset.UtcNow;
        return profile;
    }

    private double GetTotalRamGb()
    {
        try
        {
            if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            {
                var memStatus = new MEMORYSTATUSEX { dwLength = (uint)Marshal.SizeOf(typeof(MEMORYSTATUSEX)) };
                if (GlobalMemoryStatusEx(ref memStatus))
                    return memStatus.ullTotalPhys / (1024.0 * 1024.0 * 1024.0);
            }
            else if (RuntimeInformation.IsOSPlatform(OSPlatform.Linux) && File.Exists("/proc/meminfo"))
            {
                var memLine = File.ReadAllLines("/proc/meminfo")
                    .FirstOrDefault(l => l.StartsWith("MemTotal:", StringComparison.OrdinalIgnoreCase));
                if (memLine != null)
                {
                    var parts = memLine.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                    if (parts.Length > 1 && long.TryParse(parts[1], out var kb))
                        return kb / (1024.0 * 1024.0);
                }
            }
        }
        catch { }

        return GC.GetGCMemoryInfo().TotalAvailableMemoryBytes / (1024.0 * 1024.0 * 1024.0);
    }

    private static (bool HasCuda, string GpuName, double VramGb) DetectCudaInfo()
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ? "nvidia-smi.exe" : "nvidia-smi",
                Arguments = "--query-gpu=name,memory.total --format=csv,noheader,nounits",
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            using var process = Process.Start(psi);
            if (process != null)
            {
                // Drain stdout and stderr concurrently to avoid pipe deadlocks
                var errTask = Task.Run(() =>
                {
                    try { return process.StandardError.ReadToEnd(); }
                    catch { return ""; }
                });
                var outTask = Task.Run(() =>
                {
                    try { return process.StandardOutput.ReadToEnd(); }
                    catch { return ""; }
                });

                if (!process.WaitForExit(2500))
                {
                    try { process.Kill(entireProcessTree: true); } catch { }
                    return (false, "", 0);
                }

                var stdout = outTask.Wait(1000) ? outTask.Result : "";
                _ = errTask.Wait(500);
                if (process.ExitCode == 0 && !string.IsNullOrWhiteSpace(stdout))
                {
                    var lines = stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                    string firstName = "";
                    double totalVramMb = 0;
                    foreach (var line in lines)
                    {
                        var parts = line.Split(',', 2, StringSplitOptions.TrimEntries);
                        if (string.IsNullOrEmpty(firstName) && parts.Length > 0)
                            firstName = parts[0];
                        if (parts.Length > 1 && double.TryParse(parts[1], System.Globalization.CultureInfo.InvariantCulture, out var mb))
                            totalVramMb += mb;
                    }
                    var label = lines.Length > 1 ? $"{lines.Length}x {firstName}" : firstName;
                    return (true, label, Math.Round(totalVramMb / 1024.0, 1));
                }
            }
        }
        catch { }
        return (false, "", 0);
    }

    public async Task InitializeLocalBackendAsync()
    {
        var profile = ProfileSystem();
        Console.WriteLine($"[haven-stack] Hardware profiled: {profile.CpuCores} physical cores, {profile.TotalRamGb:F1} GB RAM, CUDA: {(profile.HasCuda ? "DETECTED" : "CPU-AVX2")}");
        Console.WriteLine($"[haven-stack] Recommended tier: {profile.RecommendedModelSize}, Threads: {profile.OptimalThreads}, GPU Layers: {profile.GpuLayers}");

        SharedHmbVaultPath = ResolveSharedHmbVaultPath();
        if (!string.IsNullOrEmpty(SharedHmbVaultPath))
            Console.WriteLine($"[haven-stack] Shared 64-bit HMB vault: {SharedHmbVaultPath}");

        var autoStart = _config.GetValue("HavenStack:AutoStart", true);
        await InitializeLlmEngineAsync(profile, autoStart);
        await InitializeDiffusionEngineAsync(autoStart);
    }

    private async Task InitializeLlmEngineAsync(HardwareProfile profile, bool autoStart)
    {
        var configuredUrl = (_config["HavenStack:LlmUrl"] ?? $"http://127.0.0.1:{DefaultLlmPort}").TrimEnd('/');
        ActiveLlmUrl = configuredUrl;

        // 1. Check if haven-cpp or another local LLM server is ALREADY running on configuredUrl
        var liveEngine = await ProbeHealthEngineAsync(configuredUrl);
        if (liveEngine != null)
        {
            ActiveLlmEngine = liveEngine;
            Console.WriteLine($"[haven-stack] Attached to live LLM engine '{liveEngine}' at {configuredUrl}");
            if (liveEngine.Contains("haven", StringComparison.OrdinalIgnoreCase))
                await SyncHavenCppModelsDirectoryAsync(configuredUrl);
            await EnsureBackendRegisteredAsync(
                liveEngine.Contains("haven", StringComparison.OrdinalIgnoreCase) ? "Haven C++ Local" : "Local LLM Engine",
                liveEngine.Contains("haven", StringComparison.OrdinalIgnoreCase) ? "haven_cpp" : "openai_compat",
                configuredUrl);
            return;
        }

        if (!autoStart)
        {
            Console.WriteLine($"[haven-stack] HavenStack:AutoStart is false; skipping local LLM launch.");
            return;
        }

        var port = ExtractPort(configuredUrl, DefaultLlmPort);
        var isWin = RuntimeInformation.IsOSPlatform(OSPlatform.Windows);

        // 2. Prefer Sovereign Haven C++ (haven-server) first
        var havenExe = FindHavenCppBinary();

        var modelPath = FindLocalGgufModel();

        if (!string.IsNullOrEmpty(havenExe))
        {
            var args = $"--host 127.0.0.1 --port {port}";
            if (!string.IsNullOrEmpty(modelPath)) args += $" --model \"{modelPath}\"";
            if (!string.IsNullOrEmpty(SharedHmbVaultPath)) args += $" --hmb \"{SharedHmbVaultPath}\"";
            if (!string.IsNullOrEmpty(InternalApiKey)) args += $" --api-key \"{InternalApiKey}\"";
            if (profile.HasCuda) args += " --gpu";

            Console.WriteLine($"[haven-stack] Spawning Haven C++ LLM runtime: {havenExe} --host 127.0.0.1 --port {port} ...");
            if (TrySpawnProcess(havenExe, args, Path.GetDirectoryName(havenExe), out _llmProcess))
            {
                ActiveLlmEngine = "haven-cpp";
                _ = Task.Run(async () =>
                {
                    for (int attempt = 0; attempt < 10; attempt++)
                    {
                        await Task.Delay(500);
                        if (await ProbeHealthEngineAsync(configuredUrl) != null)
                        {
                            await SyncHavenCppModelsDirectoryAsync(configuredUrl);
                            break;
                        }
                    }
                });
                await EnsureBackendRegisteredAsync("Haven C++ Local", "haven_cpp", configuredUrl);
                return;
            }
        }

        // 3. Fallback to legacy llama-server if haven-server is not installed
        if (string.IsNullOrEmpty(modelPath))
        {
            Console.WriteLine("[haven-stack] No haven-server binary or local GGUF model found. Configure a backend in /admin.html.");
            return;
        }

        var llamaExe = FindExecutable(isWin ? "llama-server.exe" : "llama-server");
        if (string.IsNullOrEmpty(llamaExe))
        {
            Console.WriteLine("[haven-stack] Neither 'haven-server' nor 'llama-server' found in search paths.");
            return;
        }

        var llamaArgs = $"-m \"{modelPath}\" -c 2048 -t {profile.OptimalThreads} -ngl {profile.GpuLayers} --port {port} --embedding";
        Console.WriteLine($"[haven-stack] Spawning fallback llama-server: {llamaExe} {llamaArgs}");
        if (TrySpawnProcess(llamaExe, llamaArgs, Path.GetDirectoryName(llamaExe), out _llmProcess))
        {
            ActiveLlmEngine = "llama-cpp";
            await EnsureBackendRegisteredAsync("Local Llama.cpp", "openai_compat", configuredUrl);
        }
    }

    private async Task InitializeDiffusionEngineAsync(bool autoStart)
    {
        var configuredUrl = _config["HavenStack:DiffusionUrl"]?.Trim().TrimEnd('/');
        var candidateUrls = new List<string>();
        if (!string.IsNullOrWhiteSpace(configuredUrl)) candidateUrls.Add(configuredUrl);
        foreach (var p in new[] { DefaultDiffusionPort, 1234, 8085 })
        {
            var u = $"http://127.0.0.1:{p}";
            if (!candidateUrls.Contains(u, StringComparer.OrdinalIgnoreCase))
                candidateUrls.Add(u);
        }

        // 1. Probe already-running haven-diff-server instances first
        foreach (var url in candidateUrls)
        {
            var engine = await ProbeHealthEngineAsync(url);
            if (engine != null && engine.Contains("diffusion", StringComparison.OrdinalIgnoreCase))
            {
                ActiveDiffusionUrl = url;
                ActiveDiffusionEngine = engine;
                Console.WriteLine($"[haven-stack] Attached to live diffusion engine '{engine}' at {url}");
                return;
            }
        }

        if (!autoStart)
        {
            Console.WriteLine("[haven-stack] HavenStack:AutoStart is false; skipping local haven-diff-server launch.");
            return;
        }

        // 2. Discover haven-diff-server binary
        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var diffExe = FindHavenDiffusionBinary();

        if (string.IsNullOrEmpty(diffExe))
        {
            Console.WriteLine("[haven-stack] 'haven-diff-server' not found; image generation will stay standby until started or configured.");
            return;
        }

        var port = _config.GetValue("HavenStack:DiffusionPort", ExtractPort(configuredUrl ?? "", DefaultDiffusionPort));
        ActiveDiffusionUrl = $"http://127.0.0.1:{port}";

        var args = $"--host 127.0.0.1 --port {port}";
        var modelsDir = ResolveFirstExistingDir(
            _config["HavenStack:DiffusionModelsDir"],
            Path.Combine(userProfile, "HavenSuite", "models", "diffusion"),
            Path.Combine(userProfile, "stable-diffusion-cpp", "models"),
            Path.Combine(userProfile, "HavenDiffusion", "models"));
        var lorasDir = ResolveFirstExistingDir(
            _config["HavenStack:DiffusionLorasDir"],
            Path.Combine(userProfile, "HavenSuite", "models", "loras"),
            Path.Combine(userProfile, "stable-diffusion-cpp", "models", "lora-models"),
            Path.Combine(userProfile, "HavenDiffusion", "loras"));

        if (!string.IsNullOrEmpty(modelsDir)) args += $" --models-dir \"{modelsDir}\"";
        if (!string.IsNullOrEmpty(lorasDir)) args += $" --loras-dir \"{lorasDir}\"";
        if (!string.IsNullOrEmpty(SharedHmbVaultPath)) args += $" --hmb \"{SharedHmbVaultPath}\"";

        Console.WriteLine($"[haven-stack] Spawning Haven Diffusion runtime: {diffExe} {args}");
        if (TrySpawnProcess(diffExe, args, Path.GetDirectoryName(diffExe), out _diffusionProcess))
        {
            ActiveDiffusionEngine = "haven-diffusion";
        }
    }

    public async Task<string?> ProbeHealthEngineAsync(string baseUrl, CancellationToken ct = default)
    {
        try
        {
            using var resp = await ProbeHttp.GetAsync($"{baseUrl.TrimEnd('/')}/health", ct);
            if (!resp.IsSuccessStatusCode) return null;
            var body = await resp.Content.ReadAsStringAsync(ct);
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.TryGetProperty("engine", out var eng) && eng.ValueKind == JsonValueKind.String)
                return eng.GetString();
            if (doc.RootElement.TryGetProperty("status", out var st) && st.ValueKind == JsonValueKind.String)
                return st.GetString();
            return "online";
        }
        catch
        {
            return null;
        }
    }

    private async Task SyncHavenCppModelsDirectoryAsync(string baseUrl)
    {
        try
        {
            var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            var targetDir = _config["HavenStack:ModelsDir"]?.Trim();
            if (string.IsNullOrWhiteSpace(targetDir))
                targetDir = Path.Combine(userProfile, "HavenSuite", "models", "llm");

            Directory.CreateDirectory(targetDir);
            var payload = JsonSerializer.Serialize(new { directory = targetDir });
            using var req = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl.TrimEnd('/')}/api/models/directory")
            {
                Content = new StringContent(payload, System.Text.Encoding.UTF8, "application/json")
            };
            if (!string.IsNullOrEmpty(InternalApiKey))
                req.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", InternalApiKey);
            using var resp = await ProbeHttp.SendAsync(req);
            if (resp.IsSuccessStatusCode)
                Console.WriteLine($"[haven-stack] Registered LLM models directory with haven-cpp: {targetDir}");
        }
        catch { }
    }

    private static string NormalizeLocalUrl(string url)
    {
        var trimmed = url.TrimEnd('/');
        return trimmed.Replace("://localhost:", "://127.0.0.1:", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsLegacyAutoBackendName(string? existingName)
    {
        if (string.IsNullOrWhiteSpace(existingName)) return true;
        var n = existingName.Trim();
        return n.Equals("llama.cpp", StringComparison.OrdinalIgnoreCase)
            || n.Equals("Local Llama.cpp", StringComparison.OrdinalIgnoreCase)
            || n.Equals("Local LLM Engine", StringComparison.OrdinalIgnoreCase)
            || n.Equals("Haven C++ Local", StringComparison.OrdinalIgnoreCase);
    }

    public async Task EnsureBackendRegisteredAsync(string name, string type, string baseUrl)
    {
        var cleanUrl = baseUrl.TrimEnd('/');
        var normalized = NormalizeLocalUrl(cleanUrl);
        var backends = await _db.GetAllBackends();
        var matches = backends
            .Where(b => NormalizeLocalUrl(b.BaseUrl).Equals(normalized, StringComparison.OrdinalIgnoreCase))
            .ToList();

        if (matches.Count == 0)
        {
            await _db.CreateBackend(name, type, cleanUrl, InternalApiKey);
            _backends?.Invalidate();
            Console.WriteLine($"[haven-stack] Registered '{name}' ({type}) at {cleanUrl} in database.");
            return;
        }

        // When a live or auto-started haven-cpp runtime is confirmed on this port,
        // automatically upgrade legacy llama.cpp / openai_compat rows and disable localhost/127.0.0.1 duplicates.
        if (!type.Equals("haven_cpp", StringComparison.OrdinalIgnoreCase))
            return;

        var primary = matches.FirstOrDefault(b => b.Enabled && b.Type.Equals("haven_cpp", StringComparison.OrdinalIgnoreCase))
            ?? matches.FirstOrDefault(b => b.Enabled)
            ?? matches[0];

        bool changed = false;
        string? newName = IsLegacyAutoBackendName(primary.Name) && !primary.Name.Equals(name, StringComparison.Ordinal)
            ? name
            : null;
        string? newType = !primary.Type.Equals("haven_cpp", StringComparison.OrdinalIgnoreCase)
            ? "haven_cpp"
            : null;
        string? newUrl = !primary.BaseUrl.TrimEnd('/').Equals(cleanUrl, StringComparison.OrdinalIgnoreCase)
            ? cleanUrl
            : null;
        string? newApiKey = string.IsNullOrWhiteSpace(primary.ApiKey) && !string.IsNullOrWhiteSpace(InternalApiKey)
            ? InternalApiKey
            : null;

        if (newName != null || newType != null || newUrl != null || newApiKey != null)
        {
            await _db.UpdateBackend(primary.Id, newName, newUrl, newApiKey, newType);
            changed = true;
        }

        if (!primary.Enabled && matches.Any(m => m.Enabled))
        {
            await _db.ToggleBackend(primary.Id, true);
            changed = true;
        }

        int disabledDuplicates = 0;
        foreach (var dup in matches.Where(m => m.Id != primary.Id && m.Enabled))
        {
            await _db.ToggleBackend(dup.Id, false);
            disabledDuplicates++;
            changed = true;
        }

        if (changed)
        {
            _backends?.Invalidate();
            Console.WriteLine(
                $"[haven-stack] Upgraded backend #{primary.Id} ('{primary.Name}' -> '{newName ?? primary.Name}', type='haven_cpp' at {newUrl ?? primary.BaseUrl})" +
                (disabledDuplicates > 0 ? $" and disabled {disabledDuplicates} duplicate row(s) on {cleanUrl}." : "."));
        }
    }

    private string? FindLocalGgufModel()
    {
        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var customDir = _config["HavenStack:ModelsDir"];
        var searchDirs = new[]
        {
            customDir,
            Path.Combine(userProfile, "HavenSuite", "models", "llm"),
            Path.Combine(AppContext.BaseDirectory, "models"),
            Path.Combine(userProfile, "gemma4-turbo-family"),
            Path.Combine(userProfile, "models"),
            Path.Combine(userProfile, "source", "haven-cpp", "models"),
            "./models",
            "."
        };

        var preferredModels = new[]
        {
            "gemma4.5-e4b-iq4xs-mmproj.gguf",
            "gemma4.5-e4b-haven-turbo-iq4xs.gguf",
            "ava-4.5-26b-turbo-iq4xs-mmproj.gguf",
            "ava-4.5-26b-haven-turbo-iq4xs.gguf",
            "gemma4.5-e2b-iq4xs-mmproj.gguf",
            "gemma4.5-e4b-iq4xs.gguf",
            "ava-26b-a4b-iq4xs.gguf",
            "gemma4-12b-iq4xs-mmproj.gguf",
            "haven-chat-v5.0.gguf",
            "haven-chat-v4.0.gguf",
            "haven-chat-v3.0.3.gguf"
        };

        foreach (var dir in searchDirs)
        {
            if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir)) continue;

            foreach (var pref in preferredModels)
            {
                var target = Path.Combine(dir, pref);
                if (File.Exists(target)) return target;
            }

            try
            {
                var ggufFiles = Directory.GetFiles(dir, "*.gguf")
                    .Where(f => !Path.GetFileName(f).StartsWith("mmproj", StringComparison.OrdinalIgnoreCase))
                    .ToArray();
                if (ggufFiles.Length > 0) return ggufFiles[0];
            }
            catch { }
        }

        return null;
    }

    private string ResolveSharedHmbVaultPath()
    {
        var configured = _config["HavenStack:HmbVaultPath"]?.Trim();
        if (!string.IsNullOrWhiteSpace(configured)) return configured;

        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var suiteDataDir = Path.Combine(AppContext.BaseDirectory, "data");
        var candidates = new[]
        {
            Path.Combine(suiteDataDir, "haven_vault.hmb"),
            Path.Combine(userProfile, "source", "ag2-discord-gateway", "data", "memory_vault.hmb"),
            Path.Combine(userProfile, "source", "haven-cpp", "wwwroot", "aura_vault.hmb"),
            Path.Combine(AppContext.BaseDirectory, "haven_vault.hmb")
        };

        foreach (var c in candidates)
            if (File.Exists(c)) return c;

        return Directory.Exists(suiteDataDir)
            ? Path.Combine(suiteDataDir, "haven_vault.hmb")
            : Path.Combine(AppContext.BaseDirectory, "haven_vault.hmb");
    }

    private static string? ResolveFirstExistingDir(params string?[] dirs)
    {
        foreach (var d in dirs)
            if (!string.IsNullOrWhiteSpace(d) && Directory.Exists(d)) return d;
        return null;
    }

    private static int ExtractPort(string url, int fallback)
    {
        if (Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Port > 0)
            return uri.Port;
        return fallback;
    }

    private static bool TrySpawnProcess(string exePath, string args, string? workDir, out Process? proc)
    {
        proc = null;
        try
        {
            var startInfo = new ProcessStartInfo
            {
                FileName = exePath,
                Arguments = args,
                WorkingDirectory = string.IsNullOrWhiteSpace(workDir) ? AppContext.BaseDirectory : workDir,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = false,
                RedirectStandardError = false
            };

            if (!string.IsNullOrEmpty(workDir))
            {
                var existingLd = Environment.GetEnvironmentVariable("LD_LIBRARY_PATH");
                startInfo.EnvironmentVariables["LD_LIBRARY_PATH"] = string.IsNullOrEmpty(existingLd)
                    ? workDir
                    : $"{workDir}{Path.PathSeparator}{existingLd}";
            }

            var spawned = new Process { StartInfo = startInfo };
            try
            {
                spawned.Start();
                proc = spawned;
                return true;
            }
            catch
            {
                spawned.Dispose();
                throw;
            }
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[haven-stack] Failed to spawn '{exePath}': {ex.Message}");
            return false;
        }
    }

    private string? FindExecutable(string name, string[]? extraDirs = null)
    {
        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var candidates = new List<string>
        {
            Path.Combine(AppContext.BaseDirectory, "bin", name),
            Path.Combine(AppContext.BaseDirectory, name),
            Path.Combine("./bin", name),
            Path.Combine("./", name)
        };
        if (extraDirs != null)
            candidates.AddRange(extraDirs.Select(d => Path.Combine(d, name)));

        candidates.AddRange(new[]
        {
            Path.Combine(userProfile, "gemma4-turbo-family", "llama-cpp", name),
            Path.Combine(userProfile, "haven-server-cpp-plugin", "build", name)
        });

        foreach (var candidate in candidates)
            if (File.Exists(candidate)) return candidate;

        var pathEnv = Environment.GetEnvironmentVariable("PATH") ?? "";
        foreach (var path in pathEnv.Split(Path.PathSeparator))
        {
            try
            {
                var fullPath = Path.Combine(path, name);
                if (File.Exists(fullPath)) return fullPath;
            }
            catch { }
        }

        return null;
    }

    public string? FindHavenCppBinary()
    {
        var configured = _config["HavenStack:LlmBinaryPath"]?.Trim();
        if (!string.IsNullOrWhiteSpace(configured) && File.Exists(configured))
            return configured;

        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var isWin = RuntimeInformation.IsOSPlatform(OSPlatform.Windows);
        var extraDirs = new[]
        {
            Path.Combine(userProfile, "HavenSuite", "bin"),
            Path.Combine(localAppData, "Programs", "Haven Suite", "bin"),
            Path.Combine(localAppData, "Programs", "Haven Server", "bin"),
            Path.Combine(localAppData, "Programs", "haven-cpp"),
            Path.Combine(userProfile, "source", "haven-cpp", "build", "Release"),
            Path.Combine(userProfile, "source", "haven-cpp", "build"),
            Path.Combine(userProfile, "source", "haven-cpp"),
            Path.Combine(userProfile, "haven-cpp")
        };

        return FindExecutable(isWin ? "haven-server.exe" : "haven-server", extraDirs)
            ?? FindExecutable(isWin ? "haven-cpp.exe" : "haven-cpp", extraDirs);
    }

    public string? FindHavenDiffusionBinary()
    {
        var configured = _config["HavenStack:DiffusionBinaryPath"]?.Trim();
        if (!string.IsNullOrWhiteSpace(configured) && File.Exists(configured))
            return configured;

        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var isWin = RuntimeInformation.IsOSPlatform(OSPlatform.Windows);
        var extraDirs = new[]
        {
            Path.Combine(userProfile, "HavenSuite", "bin"),
            Path.Combine(localAppData, "Programs", "Haven Suite", "bin"),
            Path.Combine(localAppData, "Programs", "Haven Diffusion"),
            Path.Combine(userProfile, "source", "haven-diffusion-cpp", "build", "Release"),
            Path.Combine(userProfile, "source", "haven-diffusion-cpp", "build"),
            Path.Combine(userProfile, "source", "haven-diffusion-cpp"),
            Path.Combine(userProfile, "source", "haven-diffusion", "build", "Release"),
            Path.Combine(userProfile, "source", "haven-diffusion", "build"),
            Path.Combine(userProfile, "HavenDiffusion")
        };

        return FindExecutable(isWin ? "haven-diff-server.exe" : "haven-diff-server", extraDirs)
            ?? FindExecutable(isWin ? "haven-diffusion.exe" : "haven-diffusion", extraDirs);
    }

    public string? FindHavenVoiceBinary()
    {
        var configured = _config["HavenStack:VoiceBinaryPath"]?.Trim();
        if (!string.IsNullOrWhiteSpace(configured) && File.Exists(configured))
            return configured;

        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var isWin = RuntimeInformation.IsOSPlatform(OSPlatform.Windows);
        var extraDirs = new[]
        {
            Path.Combine(userProfile, "HavenSuite", "bin"),
            Path.Combine(localAppData, "Programs", "Haven Suite", "bin"),
            Path.Combine(localAppData, "Programs", "Haven Voice"),
            Path.Combine(userProfile, "source", "haven-voice-cpp", "build", "Release"),
            Path.Combine(userProfile, "source", "haven-voice-cpp", "build"),
            Path.Combine(userProfile, "source", "haven-voice-cpp"),
            Path.Combine(userProfile, "HavenVoice")
        };

        return FindExecutable(isWin ? "haven-voice-server.exe" : "haven-voice-server", extraDirs)
            ?? FindExecutable(isWin ? "haven-voice.exe" : "haven-voice", extraDirs);
    }

    public async Task<EngineControlResult> StartVoiceEngineAsync(CancellationToken ct = default)
    {
        await _voiceLaunchGate.WaitAsync(ct);
        try
        {
            var configuredUrl = (_config["Voice:HavenVoiceUrl"] ?? _config["HavenStack:VoiceUrl"] ?? ActiveVoiceUrl ?? $"http://127.0.0.1:{DefaultVoicePort}").TrimEnd('/');
            ActiveVoiceUrl = configuredUrl;

            var binPath = FindHavenVoiceBinary();
            var liveEngine = await ProbeHealthEngineAsync(configuredUrl, ct);
            if (liveEngine != null)
            {
                ActiveVoiceEngine = liveEngine;
                return new EngineControlResult(true, true, binPath != null, true, IsVoiceManagedRunning, liveEngine, configuredUrl, binPath,
                    $"Voice runtime '{liveEngine}' is already online at {configuredUrl}.");
            }

            if (string.IsNullOrEmpty(binPath))
            {
                return new EngineControlResult(false, false, false, false, false, "haven-voice", configuredUrl, null,
                    "haven-voice-server binary was not found in HavenSuite/bin, PATH, or build folders.");
            }

            var port = ExtractPort(configuredUrl, DefaultVoicePort);
            var args = $"--host 127.0.0.1 --port {port}";
            var voiceDir = _config["HavenStack:VoiceModelsDir"]?.Trim();
            if (!string.IsNullOrWhiteSpace(voiceDir) && Directory.Exists(voiceDir))
                args += $" --models-dir \"{voiceDir}\"";

            Console.WriteLine($"[haven-stack] On-demand launch of haven-voice-server: {binPath} {args}");
            if (!TrySpawnProcess(binPath, args, Path.GetDirectoryName(binPath), out var spawned) || spawned == null)
            {
                return new EngineControlResult(false, false, true, false, false, "haven-voice", configuredUrl, binPath,
                    "Failed to spawn haven-voice-server process.");
            }

            _voiceProcess = spawned;
            _voiceDetached = true;
            ActiveVoiceEngine = "haven-voice";

            string? readyEngine = null;
            for (int i = 0; i < 30; i++)
            {
                if (spawned.HasExited)
                {
                    var code = spawned.ExitCode;
                    _voiceProcess = null;
                    return new EngineControlResult(false, false, true, false, false, "haven-voice", configuredUrl, binPath,
                        $"haven-voice-server exited immediately with code {code}.");
                }
                readyEngine = await ProbeHealthEngineAsync(configuredUrl, ct);
                if (readyEngine != null) break;
                await Task.Delay(350, ct);
            }

            if (readyEngine != null)
            {
                ActiveVoiceEngine = readyEngine;
                return new EngineControlResult(true, true, true, false, true, readyEngine, configuredUrl, binPath,
                    $"Started haven-voice ({readyEngine}) on {configuredUrl}.");
            }

            return new EngineControlResult(true, false, true, false, true, "haven-voice", configuredUrl, binPath,
                $"Launched haven-voice-server (PID {spawned.Id}) — initializing multi-model neural voice weights (Phonon / Kokoro / Piper) on {configuredUrl}.");
        }
        finally
        {
            _voiceLaunchGate.Release();
        }
    }

    public EngineControlResult StopVoiceEngine()
    {
        var binPath = FindHavenVoiceBinary();
        if (!IsVoiceManagedRunning)
        {
            return new EngineControlResult(false, false, binPath != null, false, false, ActiveVoiceEngine, ActiveVoiceUrl, binPath,
                "haven-voice-server is not managed by this Haven Server instance (externally running or already stopped).");
        }
        StopManagedProcess(ref _voiceProcess, "Voice");
        _voiceDetached = false;
        ActiveVoiceEngine = "offline";
        return new EngineControlResult(true, false, binPath != null, false, false, "haven-voice", ActiveVoiceUrl, binPath,
            "Stopped managed haven-voice-server runtime.");
    }

    public async Task<EngineControlResult> StartLlmEngineAsync(CancellationToken ct = default)
    {
        await _llmLaunchGate.WaitAsync(ct);
        try
        {
            var configuredUrl = (_config["HavenStack:LlmUrl"] ?? ActiveLlmUrl ?? $"http://127.0.0.1:{DefaultLlmPort}").TrimEnd('/');
            ActiveLlmUrl = configuredUrl;
            if (string.IsNullOrEmpty(SharedHmbVaultPath))
                SharedHmbVaultPath = ResolveSharedHmbVaultPath();

            var binPath = FindHavenCppBinary();
            var liveEngine = await ProbeHealthEngineAsync(configuredUrl, ct);
            if (liveEngine != null)
            {
                ActiveLlmEngine = liveEngine;
                if (liveEngine.Contains("haven", StringComparison.OrdinalIgnoreCase))
                    await SyncHavenCppModelsDirectoryAsync(configuredUrl);
                await EnsureBackendRegisteredAsync(
                    liveEngine.Contains("haven", StringComparison.OrdinalIgnoreCase) ? "Haven C++ Local" : "Local LLM Engine",
                    liveEngine.Contains("haven", StringComparison.OrdinalIgnoreCase) ? "haven_cpp" : "openai_compat",
                    configuredUrl);
                return new EngineControlResult(true, true, binPath != null, true, IsLlmManagedRunning, liveEngine, configuredUrl, binPath,
                    $"LLM runtime '{liveEngine}' is already online at {configuredUrl}.");
            }

            if (string.IsNullOrEmpty(binPath))
            {
                return new EngineControlResult(false, false, false, false, false, "haven-cpp", configuredUrl, null,
                    "haven-cpp binary (haven-server) was not found in HavenSuite/bin, PATH, or build folders.");
            }

            var profile = ProfileSystem();
            var port = ExtractPort(configuredUrl, DefaultLlmPort);
            var modelPath = FindLocalGgufModel();
            var args = $"--host 127.0.0.1 --port {port}";
            if (!string.IsNullOrEmpty(modelPath)) args += $" --model \"{modelPath}\"";
            if (!string.IsNullOrEmpty(SharedHmbVaultPath)) args += $" --hmb \"{SharedHmbVaultPath}\"";
            if (!string.IsNullOrEmpty(InternalApiKey)) args += $" --api-key \"{InternalApiKey}\"";
            if (profile.HasCuda) args += " --gpu";

            Console.WriteLine($"[haven-stack] On-demand launch of haven-cpp: {binPath} --host 127.0.0.1 --port {port} ...");
            if (!TrySpawnProcess(binPath, args, Path.GetDirectoryName(binPath), out var spawned) || spawned == null)
            {
                return new EngineControlResult(false, false, true, false, false, "haven-cpp", configuredUrl, binPath,
                    "Failed to spawn haven-cpp process.");
            }

            _llmProcess = spawned;
            _llmDetached = true;
            ActiveLlmEngine = "haven-cpp";

            // Wait up to 12s for /health readiness
            string? readyEngine = null;
            for (int i = 0; i < 30; i++)
            {
                if (spawned.HasExited)
                {
                    var code = spawned.ExitCode;
                    _llmProcess = null;
                    return new EngineControlResult(false, false, true, false, false, "haven-cpp", configuredUrl, binPath,
                        $"haven-cpp exited immediately with code {code}.");
                }
                readyEngine = await ProbeHealthEngineAsync(configuredUrl, ct);
                if (readyEngine != null) break;
                await Task.Delay(400, ct);
            }

            if (readyEngine != null)
            {
                ActiveLlmEngine = readyEngine;
                await SyncHavenCppModelsDirectoryAsync(configuredUrl);
                await EnsureBackendRegisteredAsync("Haven C++ Local", "haven_cpp", configuredUrl);
                return new EngineControlResult(true, true, true, false, true, readyEngine, configuredUrl, binPath,
                    $"Started haven-cpp ({readyEngine}) on {configuredUrl}.");
            }

            await EnsureBackendRegisteredAsync("Haven C++ Local", "haven_cpp", configuredUrl);
            return new EngineControlResult(true, false, true, false, true, "haven-cpp", configuredUrl, binPath,
                $"Launched haven-cpp (PID {spawned.Id}) — still loading weights on {configuredUrl}. Refresh in a moment.");
        }
        finally
        {
            _llmLaunchGate.Release();
        }
    }

    public async Task<EngineControlResult> StartDiffusionEngineAsync(CancellationToken ct = default)
    {
        await _diffLaunchGate.WaitAsync(ct);
        try
        {
            var configuredUrl = _config["HavenStack:DiffusionUrl"]?.Trim().TrimEnd('/');
            var candidateUrls = new List<string>();
            if (!string.IsNullOrWhiteSpace(configuredUrl)) candidateUrls.Add(configuredUrl);
            foreach (var p in new[] { DefaultDiffusionPort, 1234, 8085 })
            {
                var u = $"http://127.0.0.1:{p}";
                if (!candidateUrls.Contains(u, StringComparer.OrdinalIgnoreCase))
                    candidateUrls.Add(u);
            }

            var binPath = FindHavenDiffusionBinary();
            foreach (var url in candidateUrls)
            {
                var engine = await ProbeHealthEngineAsync(url, ct);
                if (engine != null && engine.Contains("diffusion", StringComparison.OrdinalIgnoreCase))
                {
                    ActiveDiffusionUrl = url;
                    ActiveDiffusionEngine = engine;
                    return new EngineControlResult(true, true, binPath != null, true, IsDiffusionManagedRunning, engine, url, binPath,
                        $"Diffusion runtime '{engine}' is already online at {url}.");
                }
            }

            var port = _config.GetValue("HavenStack:DiffusionPort", ExtractPort(configuredUrl ?? "", DefaultDiffusionPort));
            var targetUrl = $"http://127.0.0.1:{port}";
            ActiveDiffusionUrl = targetUrl;

            if (string.IsNullOrEmpty(binPath))
            {
                return new EngineControlResult(false, false, false, false, false, "haven-diffusion", targetUrl, null,
                    "haven-diff-server binary was not found in HavenSuite/bin, PATH, or build folders.");
            }

            var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (string.IsNullOrEmpty(SharedHmbVaultPath))
                SharedHmbVaultPath = ResolveSharedHmbVaultPath();

            var args = $"--host 127.0.0.1 --port {port}";
            var modelsDir = ResolveFirstExistingDir(
                _config["HavenStack:DiffusionModelsDir"],
                Path.Combine(userProfile, "HavenSuite", "models", "diffusion"),
                Path.Combine(userProfile, "stable-diffusion-cpp", "models"),
                Path.Combine(userProfile, "HavenDiffusion", "models"));
            var lorasDir = ResolveFirstExistingDir(
                _config["HavenStack:DiffusionLorasDir"],
                Path.Combine(userProfile, "HavenSuite", "models", "loras"),
                Path.Combine(userProfile, "stable-diffusion-cpp", "models", "lora-models"),
                Path.Combine(userProfile, "HavenDiffusion", "loras"));

            if (!string.IsNullOrEmpty(modelsDir)) args += $" --models-dir \"{modelsDir}\"";
            if (!string.IsNullOrEmpty(lorasDir)) args += $" --loras-dir \"{lorasDir}\"";
            if (!string.IsNullOrEmpty(SharedHmbVaultPath)) args += $" --hmb \"{SharedHmbVaultPath}\"";

            Console.WriteLine($"[haven-stack] On-demand launch of haven-diff-server: {binPath} {args}");
            if (!TrySpawnProcess(binPath, args, Path.GetDirectoryName(binPath), out var spawned) || spawned == null)
            {
                return new EngineControlResult(false, false, true, false, false, "haven-diffusion", targetUrl, binPath,
                    "Failed to spawn haven-diff-server process.");
            }

            _diffusionProcess = spawned;
            _diffusionDetached = true;
            ActiveDiffusionEngine = "haven-diffusion";

            string? readyEngine = null;
            for (int i = 0; i < 30; i++)
            {
                if (spawned.HasExited)
                {
                    var code = spawned.ExitCode;
                    _diffusionProcess = null;
                    return new EngineControlResult(false, false, true, false, false, "haven-diffusion", targetUrl, binPath,
                        $"haven-diff-server exited immediately with code {code}.");
                }
                readyEngine = await ProbeHealthEngineAsync(targetUrl, ct);
                if (readyEngine != null) break;
                await Task.Delay(400, ct);
            }

            if (readyEngine != null)
            {
                ActiveDiffusionEngine = readyEngine;
                return new EngineControlResult(true, true, true, false, true, readyEngine, targetUrl, binPath,
                    $"Started haven-diffusion ({readyEngine}) on {targetUrl}.");
            }

            return new EngineControlResult(true, false, true, false, true, "haven-diffusion", targetUrl, binPath,
                $"Launched haven-diff-server (PID {spawned.Id}) — still initializing on {targetUrl}. Refresh in a moment.");
        }
        finally
        {
            _diffLaunchGate.Release();
        }
    }

    public EngineControlResult StopLlmEngine()
    {
        var binPath = FindHavenCppBinary();
        if (!IsLlmManagedRunning)
        {
            return new EngineControlResult(false, false, binPath != null, false, false, ActiveLlmEngine, ActiveLlmUrl, binPath,
                "haven-cpp is not managed by this Haven Server instance (externally running or already stopped).");
        }
        StopManagedProcess(ref _llmProcess, "LLM");
        _llmDetached = false;
        ActiveLlmEngine = "offline";
        return new EngineControlResult(true, false, binPath != null, false, false, "haven-cpp", ActiveLlmUrl, binPath,
            "Stopped managed haven-cpp runtime.");
    }

    public EngineControlResult StopDiffusionEngine()
    {
        var binPath = FindHavenDiffusionBinary();
        if (!IsDiffusionManagedRunning)
        {
            return new EngineControlResult(false, false, binPath != null, false, false, ActiveDiffusionEngine, ActiveDiffusionUrl, binPath,
                "haven-diff-server is not managed by this Haven Server instance (externally running or already stopped).");
        }
        StopManagedProcess(ref _diffusionProcess, "Diffusion");
        _diffusionDetached = false;
        ActiveDiffusionEngine = "offline";
        return new EngineControlResult(true, false, binPath != null, false, false, "haven-diffusion", ActiveDiffusionUrl, binPath,
            "Stopped managed haven-diff-server runtime.");
    }

    public void StopLocalBackend()
    {
        if (!_llmDetached) StopManagedProcess(ref _llmProcess, "LLM");
        if (!_diffusionDetached) StopManagedProcess(ref _diffusionProcess, "Diffusion");
        if (!_voiceDetached) StopManagedProcess(ref _voiceProcess, "Voice");
    }

    private static void StopManagedProcess(ref Process? proc, string label)
    {
        var p = proc;
        proc = null;
        if (p == null) return;
        try
        {
            if (!p.HasExited)
            {
                p.Kill(true);
                Console.WriteLine($"[haven-stack] Stopped managed {label} process.");
            }
        }
        catch { }
        finally
        {
            try { p.Dispose(); } catch { }
        }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Ansi)]
    private struct MEMORYSTATUSEX
    {
        public uint dwLength;
        public uint dwMemoryLoad;
        public ulong ullTotalPhys;
        public ulong ullAvailPhys;
        public ulong ullTotalPageFile;
        public ulong ullAvailPageFile;
        public ulong ullTotalVirtual;
        public ulong ullAvailVirtual;
        public ulong ullAvailExtendedVirtual;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Auto, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX lpBuffer);
}
