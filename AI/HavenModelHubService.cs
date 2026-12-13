using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Threading;
using System.Threading.Tasks;

namespace AshServer.AI;

public sealed record CuratedModelEntry(
    string Id,
    string Name,
    string Family,
    string Category,        // "llm" | "diffusion" | "lora"
    string Repo,
    string Filename,
    long SizeBytes,
    string SizeLabel,
    int MinRamGb,
    bool HasVision,
    bool Recommended,
    string Badge,
    string Description)
{
    public string DownloadUrl => $"https://huggingface.co/{Repo}/resolve/main/{Uri.EscapeDataString(Filename)}";
    public string RepoUrl => $"https://huggingface.co/{Repo}";
}

public sealed class ModelDownloadJob
{
    public string Id { get; init; } = Guid.NewGuid().ToString("N")[..12];
    public string ModelId { get; init; } = "";
    public string Name { get; init; } = "";
    public string Filename { get; init; } = "";
    public string Category { get; init; } = "llm";
    public string SourceUrl { get; init; } = "";
    public string DestinationPath { get; init; } = "";
    public bool AutoLoad { get; init; } = true;

    public string Status { get; set; } = "queued"; // queued | downloading | loading | completed | cancelled | failed
    public long BytesDownloaded { get; set; }
    public long TotalBytes { get; set; }
    public double Percent => TotalBytes > 0 ? Math.Round(Math.Min(100.0, (double)BytesDownloaded * 100.0 / TotalBytes), 1) : 0.0;
    public double SpeedBytesPerSec { get; set; }
    public double EtaSeconds => SpeedBytesPerSec > 1024 && TotalBytes > BytesDownloaded
        ? Math.Round((TotalBytes - BytesDownloaded) / SpeedBytesPerSec, 0)
        : 0;
    public string? Error { get; set; }
    public string? LoadResult { get; set; }
    public DateTimeOffset StartedAt { get; init; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? CompletedAt { get; set; }

    [System.Text.Json.Serialization.JsonIgnore]
    public CancellationTokenSource? Cts { get; set; }
}

/// <summary>
/// Built-in Sovereign Model Hub for haven-server-cs.
/// Lets users browse, download (with resumable .part streaming), and hot-load
/// official Barrer Software / ssfdre38 / haven-ai-companion models directly from Hugging Face.
/// </summary>
public class HavenModelHubService
{
    private readonly IConfiguration _config;
    private readonly HardwareProfiler _profiler;
    private readonly HavenHmbService _hmb;
    private readonly BackendManager _backends;

    private static readonly HttpClient DownloadHttp = CreateDownloadClient();
    private readonly ConcurrentDictionary<string, ModelDownloadJob> _jobs = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _jobLock = new();

    private static readonly HashSet<string> AllowedExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".gguf", ".safetensors", ".haven", ".ckpt", ".pth"
    };

    private static readonly string[] AllowedHosts =
    {
        "huggingface.co",
        "www.huggingface.co",
        "hf.co"
    };

    // 100% live-verified Hugging Face catalog of Barrer Software / ssfdre38 / haven-ai-companion models
    private static readonly IReadOnlyList<CuratedModelEntry> Catalog = new List<CuratedModelEntry>
    {
        // ── Flagship Sovereign LLMs (haven-cpp) ──────────────────────────────
        new(
            Id: "gemma4.5-e4b-vision",
            Name: "Gemma 4.5 E4B Vision Turbo (IQ4_XS)",
            Family: "Gemma 4.5 Turbo",
            Category: "llm",
            Repo: "ssfdre38/gemma4.5-turbo-gguf",
            Filename: "gemma4.5-e4b-iq4xs-mmproj.gguf",
            SizeBytes: 6046138272L,
            SizeLabel: "5.63 GB",
            MinRamGb: 10,
            HasVision: true,
            Recommended: true,
            Badge: "⭐ Best Daily Driver + Vision",
            Description: "Single-file Gemma 4.5 E4B IQ4_XS with native SigLIP Vision baked in. Fast on both CPU (AVX2) and GPU."
        ),
        new(
            Id: "gemma4.5-e4b-haven-turbo",
            Name: "Gemma 4.5 E4B Haven Turbo (IQ4_XS)",
            Family: "Gemma 4.5 Turbo",
            Category: "llm",
            Repo: "ssfdre38/gemma4.5-turbo-gguf",
            Filename: "gemma4.5-e4b-haven-turbo-iq4xs.gguf",
            SizeBytes: 5057864320L,
            SizeLabel: "4.71 GB",
            MinRamGb: 8,
            HasVision: false,
            Recommended: true,
            Badge: "⚡ Fast Desktop Text",
            Description: "Ultra-fast Haven-tuned Gemma 4.5 E4B text/coding engine quantized from bf16 to IQ4_XS."
        ),
        new(
            Id: "gemma4.5-e2b-vision",
            Name: "Gemma 4.5 E2B Vision Turbo (IQ4_XS)",
            Family: "Gemma 4.5 Turbo",
            Category: "llm",
            Repo: "ssfdre38/gemma4.5-turbo-gguf",
            Filename: "gemma4.5-e2b-iq4xs-mmproj.gguf",
            SizeBytes: 4281853472L,
            SizeLabel: "3.99 GB",
            MinRamGb: 8,
            HasVision: true,
            Recommended: false,
            Badge: "💻 Laptops + Vision",
            Description: "Lightweight single-file multimodal Gemma 4.5 E2B with built-in SigLIP vision for 8 GB laptops and mini-PCs."
        ),
        new(
            Id: "gemma4.5-e2b-haven-turbo",
            Name: "Gemma 4.5 E2B Haven Turbo (IQ4_XS)",
            Family: "Gemma 4.5 Turbo",
            Category: "llm",
            Repo: "ssfdre38/gemma4.5-turbo-gguf",
            Filename: "gemma4.5-e2b-haven-turbo-iq4xs.gguf",
            SizeBytes: 3298298112L,
            SizeLabel: "3.07 GB",
            MinRamGb: 6,
            HasVision: false,
            Recommended: false,
            Badge: "🚀 Ultra-Light Starter",
            Description: "Smallest, fastest Gemma 4.5 Haven Turbo build — runs effortlessly on any 6-8 GB RAM machine."
        ),
        new(
            Id: "haven-chat-v5",
            Name: "Haven Chat v5.0 (Companion)",
            Family: "Haven Chat",
            Category: "llm",
            Repo: "haven-ai-companion/haven-chat-v5.0",
            Filename: "haven-chat-v5.0.gguf",
            SizeBytes: 5302273152L,
            SizeLabel: "4.94 GB",
            MinRamGb: 8,
            HasVision: false,
            Recommended: true,
            Badge: "💬 Companion Flagship",
            Description: "Purpose-built conversational and roleplay companion model tuned for long-memory Haven HMB sessions."
        ),
        new(
            Id: "ava-4.5-26b-vision",
            Name: "Ava 4.5 26B-A4B MoE Vision (IQ4_XS)",
            Family: "Ava 4.5 MoE",
            Category: "llm",
            Repo: "ssfdre38/ava",
            Filename: "ava-4.5-26b-turbo-iq4xs-mmproj.gguf",
            SizeBytes: 15256866656L,
            SizeLabel: "14.21 GB",
            MinRamGb: 22,
            HasVision: true,
            Recommended: true,
            Badge: "🏆 Flagship MoE + Vision",
            Description: "Barrer Software's flagship 26B Mixture-of-Experts (only 4B active/token) with native SigLIP Vision. Deep reasoning at 4B speed."
        ),
        new(
            Id: "ava-4.5-26b-haven-turbo",
            Name: "Ava 4.5 26B-A4B MoE Haven Turbo (IQ4_XS)",
            Family: "Ava 4.5 MoE",
            Category: "llm",
            Repo: "ssfdre38/ava",
            Filename: "ava-4.5-26b-haven-turbo-iq4xs.gguf",
            SizeBytes: 14063809280L,
            SizeLabel: "13.10 GB",
            MinRamGb: 20,
            HasVision: false,
            Recommended: false,
            Badge: "🏆 Flagship MoE",
            Description: "Text-focused Ava 4.5 26B-A4B MoE Haven Turbo — ideal for coding, architecture, and complex agents on 24 GB+ RAM."
        ),
        new(
            Id: "gemma4-12b-vision",
            Name: "Gemma 4 12B Vision Turbo (IQ4_XS)",
            Family: "Gemma 4 Turbo",
            Category: "llm",
            Repo: "ssfdre38/gemma4-turbo-gguf",
            Filename: "gemma4-12b-iq4xs-mmproj.gguf",
            SizeBytes: 6902775616L,
            SizeLabel: "6.43 GB",
            MinRamGb: 12,
            HasVision: true,
            Recommended: false,
            Badge: "⚖️ Balanced 12B + Vision",
            Description: "Sweet-spot 12B dense model with native multimodal vision for 16 GB desktops."
        ),
        new(
            Id: "gemma4-12b-nano",
            Name: "Gemma 4 12B Nano (Q3_K_S)",
            Family: "Gemma 4 Nano",
            Category: "llm",
            Repo: "ssfdre38/gemma4-nano-gguf",
            Filename: "gemma4-12b-q3ks-nano.gguf",
            SizeBytes: 5724837152L,
            SizeLabel: "5.33 GB",
            MinRamGb: 10,
            HasVision: false,
            Recommended: false,
            Badge: "Compact 12B",
            Description: "Compact Q3_K_S quantization fitting 12B parameter intelligence into ~5.3 GB."
        ),
        new(
            Id: "gemma4.5-26b-haven-turbo",
            Name: "Gemma 4.5 26B Haven Turbo (IQ4_XS)",
            Family: "Gemma 4.5 Turbo",
            Category: "llm",
            Repo: "ssfdre38/gemma4.5-turbo-gguf",
            Filename: "gemma4.5-26b-haven-turbo-iq4xs.gguf",
            SizeBytes: 14063808992L,
            SizeLabel: "13.10 GB",
            MinRamGb: 20,
            HasVision: false,
            Recommended: false,
            Badge: "26B MoE Turbo",
            Description: "Gemma 4.5 26B-A4B MoE Haven Turbo build for high-throughput reasoning and coding."
        ),
        new(
            Id: "gemma4.5-31b-haven-turbo",
            Name: "Gemma 4.5 31B Haven Turbo (IQ4_XS)",
            Family: "Gemma 4.5 Turbo",
            Category: "llm",
            Repo: "ssfdre38/gemma4.5-turbo-gguf",
            Filename: "gemma4.5-31b-haven-turbo-iq4xs.gguf",
            SizeBytes: 16862233184L,
            SizeLabel: "15.70 GB",
            MinRamGb: 24,
            HasVision: false,
            Recommended: false,
            Badge: "💎 Max Dense Quality",
            Description: "Maximum quality 31B dense Gemma 4.5 Haven Turbo for 32 GB+ workstations."
        ),
        new(
            Id: "gemma4.5-31b-vision",
            Name: "Gemma 4.5 31B Vision Turbo (IQ4_XS)",
            Family: "Gemma 4.5 Turbo",
            Category: "llm",
            Repo: "ssfdre38/gemma4.5-turbo-gguf",
            Filename: "gemma4.5-31b-iq4xs-mmproj.gguf",
            SizeBytes: 18061188832L,
            SizeLabel: "16.82 GB",
            MinRamGb: 28,
            HasVision: true,
            Recommended: false,
            Badge: "💎 31B Dense + Vision",
            Description: "Full 31B dense Gemma 4.5 with native SigLIP Vision for workstation-grade multimodal intelligence."
        ),

        // ── Sovereign Diffusion Checkpoints (haven-diffusion) ────────────────
        new(
            Id: "dreamshaper8-lcm-safetensors",
            Name: "DreamShaper 8 LCM (Safetensors)",
            Family: "Haven Diffusion",
            Category: "diffusion",
            Repo: "haven-ai-companion/haven-sd-dreamshaper-lcm",
            Filename: "DreamShaper8_LCM.safetensors",
            SizeBytes: 2133804992L,
            SizeLabel: "1.99 GB",
            MinRamGb: 6,
            HasVision: false,
            Recommended: true,
            Badge: "🎨 Recommended Image Starter",
            Description: "Fast 4–8 step DreamShaper 8 LCM safetensors checkpoint ready out-of-the-box in haven-diffusion & Image Studio."
        ),
        new(
            Id: "dreamshaper8-lcm-q8",
            Name: "DreamShaper 8 LCM (Q8_0 GGUF)",
            Family: "Haven Diffusion",
            Category: "diffusion",
            Repo: "haven-ai-companion/dreamshaper8-lcm-gguf",
            Filename: "DreamShaper8_LCM_q8_0.gguf",
            SizeBytes: 1802206336L,
            SizeLabel: "1.68 GB",
            MinRamGb: 6,
            HasVision: false,
            Recommended: false,
            Badge: "🔥 9K+ Pulls · Q8",
            Description: "Quantized 8-bit DreamShaper 8 LCM diffusion checkpoint — sharp detail with lower memory footprint."
        ),
        new(
            Id: "dreamshaper8-lcm-q4",
            Name: "DreamShaper 8 LCM (Q4_0 GGUF)",
            Family: "Haven Diffusion",
            Category: "diffusion",
            Repo: "haven-ai-companion/dreamshaper8-lcm-gguf",
            Filename: "DreamShaper8_LCM_q4_0.gguf",
            SizeBytes: 1625373856L,
            SizeLabel: "1.51 GB",
            MinRamGb: 4,
            HasVision: false,
            Recommended: false,
            Badge: "⚡ Ultra-Compact Q4",
            Description: "Smallest 4-bit DreamShaper 8 LCM build for low-RAM systems."
        ),

        // ── Curated LoRAs (haven-diffusion) ──────────────────────────────────
        new(
            Id: "lora-detail-slider",
            Name: "Detail Slider v1 (SD 1.5 LoRA)",
            Family: "Haven LoRA",
            Category: "lora",
            Repo: "haven-ai-companion/haven-lora-models",
            Filename: "detail_slider_v1.safetensors",
            SizeBytes: 37861176L,
            SizeLabel: "36.1 MB",
            MinRamGb: 4,
            HasVision: false,
            Recommended: true,
            Badge: "✨ SD1.5 Detail Enhancer",
            Description: "Boosts fine texture, lighting crispness, and micro-detail on DreamShaper 8 and SD 1.5 checkpoints."
        ),
        new(
            Id: "lora-add-detail-xl",
            Name: "Add Detail XL (SDXL LoRA)",
            Family: "Haven LoRA",
            Category: "lora",
            Repo: "haven-ai-companion/haven-lora-models",
            Filename: "add-detail-xl.safetensors",
            SizeBytes: 228452344L,
            SizeLabel: "217.9 MB",
            MinRamGb: 8,
            HasVision: false,
            Recommended: false,
            Badge: "✨ SDXL Detail Enhancer",
            Description: "High-frequency detail & texture enhancement LoRA for SDXL workflows."
        ),
        new(
            Id: "lora-ghibli-style",
            Name: "Ghibli Style v1 (SD 1.5 LoRA)",
            Family: "Haven LoRA",
            Category: "lora",
            Repo: "haven-ai-companion/haven-lora-models",
            Filename: "ghibli_style_v1.safetensors",
            SizeBytes: 37862512L,
            SizeLabel: "36.1 MB",
            MinRamGb: 4,
            HasVision: false,
            Recommended: false,
            Badge: "🖌️ Painterly Anime Style",
            Description: "Hand-painted studio illustration style LoRA for warm landscapes and characters."
        ),
        new(
            Id: "lora-fantasy-painter",
            Name: "Fantasy Painter (SD 1.5 LoRA)",
            Family: "Haven LoRA",
            Category: "lora",
            Repo: "haven-ai-companion/haven-lora-models",
            Filename: "civitai_fantasy_paseer.safetensors",
            SizeBytes: 37861176L,
            SizeLabel: "36.1 MB",
            MinRamGb: 4,
            HasVision: false,
            Recommended: false,
            Badge: "🐉 Fantasy Concept Art",
            Description: "Rich fantasy concept-art styling LoRA compatible with SD 1.5 / DreamShaper 8."
        )
    };

    public HavenModelHubService(
        IConfiguration config,
        HardwareProfiler profiler,
        HavenHmbService hmb,
        BackendManager backends)
    {
        _config = config;
        _profiler = profiler;
        _hmb = hmb;
        _backends = backends;
    }

    private static HttpClient CreateDownloadClient()
    {
        var handler = new HttpClientHandler
        {
            AllowAutoRedirect = true,
            MaxAutomaticRedirections = 8,
            AutomaticDecompression = DecompressionMethods.None
        };
        var client = new HttpClient(handler)
        {
            Timeout = Timeout.InfiniteTimeSpan
        };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("HavenSuite-ModelHub/2.0.0 (+https://haven.barrersoftware.com)");
        return client;
    }

    public string ResolveTargetDirectory(string category)
    {
        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var cat = NormalizeCategory(category);
        var configured = cat switch
        {
            "diffusion" => _config["HavenStack:DiffusionModelsDir"],
            "lora" => _config["HavenStack:DiffusionLorasDir"],
            _ => _config["HavenStack:ModelsDir"]
        };

        var dir = !string.IsNullOrWhiteSpace(configured)
            ? configured.Trim()
            : Path.Combine(userProfile, "HavenSuite", "models", cat == "lora" ? "loras" : cat);

        Directory.CreateDirectory(dir);
        return dir;
    }

    private IEnumerable<string> GetSearchDirectories(string category)
    {
        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var cat = NormalizeCategory(category);
        var dirs = new List<string> { ResolveTargetDirectory(cat) };

        if (cat == "llm")
        {
            dirs.AddRange(new[]
            {
                Path.Combine(userProfile, "HavenSuite", "models", "llm"),
                Path.Combine(userProfile, "gemma4-turbo-family"),
                Path.Combine(userProfile, "models"),
                Path.Combine(userProfile, "source", "haven-cpp", "models"),
                Path.Combine(AppContext.BaseDirectory, "models")
            });
        }
        else if (cat == "diffusion")
        {
            dirs.AddRange(new[]
            {
                Path.Combine(userProfile, "HavenSuite", "models", "diffusion"),
                Path.Combine(userProfile, "stable-diffusion-cpp", "models"),
                Path.Combine(userProfile, "HavenDiffusion", "models")
            });
        }
        else if (cat == "lora")
        {
            dirs.AddRange(new[]
            {
                Path.Combine(userProfile, "HavenSuite", "models", "loras"),
                Path.Combine(userProfile, "stable-diffusion-cpp", "models", "lora-models"),
                Path.Combine(userProfile, "HavenDiffusion", "loras")
            });
        }

        return dirs
            .Where(d => !string.IsNullOrWhiteSpace(d))
            .Distinct(StringComparer.OrdinalIgnoreCase);
    }

    private string? FindInstalledPath(string category, string filename)
    {
        foreach (var dir in GetSearchDirectories(category))
        {
            try
            {
                var p = Path.Combine(dir, filename);
                if (File.Exists(p) && new FileInfo(p).Length > 1024 * 1024)
                    return p;
            }
            catch { }
        }
        return null;
    }

    private static long? GetAvailableFreeSpaceBytes(string dir)
    {
        try
        {
            var root = Path.GetPathRoot(Path.GetFullPath(dir));
            if (string.IsNullOrEmpty(root)) return null;
            var di = new DriveInfo(root);
            return di.IsReady ? di.AvailableFreeSpace : null;
        }
        catch
        {
            return null;
        }
    }

    public object GetHubOverview(bool includeHostPaths = true)
    {
        var profile = _profiler.LastProfile ?? _profiler.ProfileSystem();
        var ramGb = Math.Round(profile.TotalRamGb, 1);
        var llmDir = ResolveTargetDirectory("llm");
        var diffDir = ResolveTargetDirectory("diffusion");
        var loraDir = ResolveTargetDirectory("lora");
        var freeBytes = GetAvailableFreeSpaceBytes(llmDir);
        var freeGb = freeBytes.HasValue ? Math.Round(freeBytes.Value / (1024.0 * 1024.0 * 1024.0), 1) : (double?)null;

        var items = Catalog.Select(m =>
        {
            var installedPath = FindInstalledPath(m.Category, m.Filename);
            var managedDir = Path.GetFullPath(ResolveTargetDirectory(m.Category));
            var canDelete = installedPath != null && IsInsideDirectory(installedPath, managedDir);
            var activeJob = _jobs.Values.FirstOrDefault(j =>
                j.Filename.Equals(m.Filename, StringComparison.OrdinalIgnoreCase) &&
                j.Status is "queued" or "downloading" or "loading");

            var fits = ramGb >= m.MinRamGb;
            var hwNote = fits
                ? (profile.HasCuda ? $"✓ Fits your {ramGb:F0} GB RAM + CUDA" : $"✓ Fits your {ramGb:F0} GB RAM")
                : $"⚠ Needs {m.MinRamGb} GB+ RAM (you have {ramGb:F0} GB)";

            return new
            {
                id = m.Id,
                name = m.Name,
                family = m.Family,
                category = m.Category,
                repo = m.Repo,
                repo_url = m.RepoUrl,
                filename = m.Filename,
                download_url = m.DownloadUrl,
                size_bytes = m.SizeBytes,
                size_label = m.SizeLabel,
                min_ram_gb = m.MinRamGb,
                has_vision = m.HasVision,
                recommended = m.Recommended,
                badge = m.Badge,
                description = m.Description,
                fits_hardware = fits,
                hardware_note = hwNote,
                installed = installedPath != null,
                installed_path = includeHostPaths ? installedPath : null,
                can_delete = includeHostPaths && canDelete,
                active_job_id = activeJob?.Id,
                active_status = activeJob?.Status,
                active_percent = activeJob?.Percent ?? 0
            };
        }).ToList();

        // Pick hardware-tailored starter recommendation
        var starterLlmId = ramGb >= 24 ? "ava-4.5-26b-vision"
                         : ramGb >= 10 ? "gemma4.5-e4b-vision"
                         : ramGb >= 8  ? "gemma4.5-e2b-vision"
                         : "gemma4.5-e2b-haven-turbo";

        return new
        {
            hardware = new
            {
                ram_gb = ramGb,
                cpu_cores = profile.CpuCores,
                has_cuda = profile.HasCuda,
                free_space_gb = freeGb,
                recommended_llm_id = starterLlmId,
                recommended_diffusion_id = "dreamshaper8-lcm-safetensors"
            },
            directories = includeHostPaths
                ? new
                {
                    llm = llmDir,
                    diffusion = diffDir,
                    lora = loraDir
                }
                : null,
            installed_count = items.Count(i => i.installed),
            models = items,
            downloads = GetDownloadsSnapshot(includeHostPaths)
        };
    }

    public IReadOnlyList<object> GetDownloadsSnapshot(bool includeHostPaths = true)
    {
        return _jobs.Values
            .OrderByDescending(j => j.StartedAt)
            .Take(20)
            .Select(j => (object)new
            {
                id = j.Id,
                model_id = j.ModelId,
                name = j.Name,
                filename = j.Filename,
                category = j.Category,
                destination_path = includeHostPaths ? j.DestinationPath : null,
                status = j.Status,
                bytes_downloaded = j.BytesDownloaded,
                total_bytes = j.TotalBytes,
                percent = j.Percent,
                speed_mbps = Math.Round(j.SpeedBytesPerSec / (1024.0 * 1024.0), 2),
                eta_seconds = j.EtaSeconds,
                error = j.Error,
                load_result = j.LoadResult,
                started_at = j.StartedAt,
                completed_at = j.CompletedAt
            })
            .ToList();
    }

    public (bool Ok, string? Error, ModelDownloadJob? Job) StartCuratedDownload(string modelId, bool autoLoad = true)
    {
        var entry = Catalog.FirstOrDefault(m => m.Id.Equals(modelId?.Trim(), StringComparison.OrdinalIgnoreCase));
        if (entry == null)
            return (false, $"Unknown catalog model '{modelId}'.", null);

        return StartDownloadInternal(
            modelId: entry.Id,
            name: entry.Name,
            filename: entry.Filename,
            category: entry.Category,
            url: entry.DownloadUrl,
            expectedBytes: entry.SizeBytes,
            autoLoad: autoLoad);
    }

    public (bool Ok, string? Error, ModelDownloadJob? Job) StartCustomDownload(string url, string category = "llm", bool autoLoad = true)
    {
        if (string.IsNullOrWhiteSpace(url))
            return (false, "Download URL is required.", null);

        var cleanedUrl = NormalizeHuggingFaceUrl(url.Trim());
        if (!Uri.TryCreate(cleanedUrl, UriKind.Absolute, out var uri) ||
            !uri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase))
            return (false, "Only HTTPS Hugging Face model URLs are permitted.", null);

        var host = uri.Host.ToLowerInvariant();
        if (!AllowedHosts.Contains(host) && !host.EndsWith(".huggingface.co", StringComparison.Ordinal))
            return (false, "Custom model downloads are restricted to huggingface.co / hf.co for security.", null);

        var rawFilename = Path.GetFileName(Uri.UnescapeDataString(uri.AbsolutePath));
        if (string.IsNullOrWhiteSpace(rawFilename) || rawFilename.Contains("..") || rawFilename.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            return (false, "URL must end with a valid model filename (.gguf, .safetensors, .haven).", null);

        var ext = Path.GetExtension(rawFilename);
        if (!AllowedExtensions.Contains(ext))
            return (false, $"Unsupported file type '{ext}'. Allowed: {string.Join(", ", AllowedExtensions)}.", null);

        var normCat = NormalizeCategory(category);
        return StartDownloadInternal(
            modelId: "custom:" + rawFilename,
            name: Path.GetFileNameWithoutExtension(rawFilename),
            filename: rawFilename,
            category: normCat,
            url: cleanedUrl,
            expectedBytes: 0,
            autoLoad: autoLoad);
    }

    public bool CancelDownload(string jobId)
    {
        lock (_jobLock)
        {
            if (!_jobs.TryGetValue(jobId, out var job)) return false;
            if (job.Status is not ("queued" or "downloading" or "loading")) return false;
            try { job.Cts?.Cancel(); } catch { }
            job.Status = "cancelled";
            job.CompletedAt = DateTimeOffset.UtcNow;
            return true;
        }
    }

    public async Task<(bool Ok, string Message)> ActivateInstalledModelAsync(string modelIdOrFilename, CancellationToken ct = default)
    {
        var entry = Catalog.FirstOrDefault(m =>
            m.Id.Equals(modelIdOrFilename, StringComparison.OrdinalIgnoreCase) ||
            m.Filename.Equals(modelIdOrFilename, StringComparison.OrdinalIgnoreCase));

        var filename = entry?.Filename ?? Path.GetFileName(modelIdOrFilename);
        var installedPath = FindInstalledPath("llm", filename);
        if (installedPath == null)
            return (false, $"Model '{filename}' is not installed locally yet.");

        var dir = Path.GetDirectoryName(installedPath);
        if (!string.IsNullOrEmpty(dir))
            await _hmb.RegisterModelDirectoryAsync(dir, ct);

        var (status, raw) = await _hmb.LoadLlmModelAsync(filename, ct);
        _backends.Invalidate();
        if (status is >= 200 and < 300)
            return (true, $"Loaded '{filename}' into haven-cpp!");

        return (false, $"haven-cpp returned HTTP {status}: {raw}");
    }

    public (bool Ok, string Message) DeleteInstalledModel(string modelIdOrFilename)
    {
        if (string.IsNullOrWhiteSpace(modelIdOrFilename))
            return (false, "Model identifier is required.");

        var entry = Catalog.FirstOrDefault(m =>
            m.Id.Equals(modelIdOrFilename.Trim(), StringComparison.OrdinalIgnoreCase) ||
            m.Filename.Equals(modelIdOrFilename.Trim(), StringComparison.OrdinalIgnoreCase));

        var filename = entry?.Filename ?? Path.GetFileName(modelIdOrFilename.Trim());
        if (string.IsNullOrWhiteSpace(filename) || filename.Contains("..") || filename.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            return (false, "Invalid model filename.");

        var active = _jobs.Values.FirstOrDefault(j =>
            j.Filename.Equals(filename, StringComparison.OrdinalIgnoreCase) &&
            j.Status is "queued" or "downloading" or "loading");
        if (active != null)
            return (false, $"Cancel active download for '{filename}' before deleting.");

        var categories = entry != null ? new[] { entry.Category } : new[] { "llm", "diffusion", "lora" };
        foreach (var cat in categories)
        {
            var managedDir = Path.GetFullPath(ResolveTargetDirectory(cat));
            var candidate = Path.GetFullPath(Path.Combine(managedDir, filename));
            if (!IsInsideDirectory(candidate, managedDir)) continue;

            if (File.Exists(candidate))
            {
                File.Delete(candidate);
                var part = candidate + ".part";
                if (File.Exists(part)) File.Delete(part);
                _backends.Invalidate();
                Console.WriteLine($"[model-hub] Deleted local model: {candidate}");
                return (true, $"Deleted '{filename}' from {managedDir}.");
            }
        }

        return (false, $"'{filename}' was not found inside your managed HavenSuite model folders (external/dev files are protected).");
    }

    private static bool IsInsideDirectory(string filePath, string rootDir)
    {
        var fullFile = Path.GetFullPath(filePath);
        var fullRoot = Path.GetFullPath(rootDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                       + Path.DirectorySeparatorChar;
        return fullFile.StartsWith(fullRoot, StringComparison.OrdinalIgnoreCase);
    }

    private (bool Ok, string? Error, ModelDownloadJob? Job) StartDownloadInternal(
        string modelId,
        string name,
        string filename,
        string category,
        string url,
        long expectedBytes,
        bool autoLoad)
    {
        ModelDownloadJob job;
        CancellationToken token;
        lock (_jobLock)
        {
            // Prevent duplicate concurrent downloads of the same file atomically
            var existing = _jobs.Values.FirstOrDefault(j =>
                j.Filename.Equals(filename, StringComparison.OrdinalIgnoreCase) &&
                j.Status is "queued" or "downloading" or "loading");
            if (existing != null)
                return (true, null, existing);

            var targetDir = ResolveTargetDirectory(category);
            var destPath = Path.Combine(targetDir, filename);

            // Pre-flight disk space check (require expectedBytes - alreadyDownloadedPart + 512 MB safety buffer)
            if (expectedBytes > 0 && !File.Exists(destPath))
            {
                var freeBytes = GetAvailableFreeSpaceBytes(targetDir);
                if (freeBytes.HasValue)
                {
                    var partPath = destPath + ".part";
                    long partLen = File.Exists(partPath) ? new FileInfo(partPath).Length : 0;
                    long required = Math.Max(0, expectedBytes - partLen) + (512L * 1024 * 1024);
                    if (freeBytes.Value < required)
                    {
                        var needGb = Math.Round(required / (1024.0 * 1024.0 * 1024.0), 2);
                        var haveGb = Math.Round(freeBytes.Value / (1024.0 * 1024.0 * 1024.0), 2);
                        var root = Path.GetPathRoot(Path.GetFullPath(targetDir)) ?? targetDir;
                        return (false, $"Not enough free disk space on {root} — need ~{needGb} GB (incl. 0.5 GB safety headroom), only {haveGb} GB free.", null);
                    }
                }
            }

            var cts = new CancellationTokenSource();
            token = cts.Token;

            job = new ModelDownloadJob
            {
                ModelId = modelId,
                Name = name,
                Filename = filename,
                Category = category,
                SourceUrl = url,
                DestinationPath = destPath,
                TotalBytes = expectedBytes,
                AutoLoad = autoLoad,
                Status = "queued",
                Cts = cts
            };

            _jobs[job.Id] = job;
        }

        _ = Task.Run(() => RunDownloadWorkerAsync(job, token));
        return (true, null, job);
    }

    private async Task RunDownloadWorkerAsync(ModelDownloadJob job, CancellationToken ct)
    {
        var partPath = job.DestinationPath + ".part";
        try
        {
            var destDir = Path.GetDirectoryName(job.DestinationPath)!;
            Directory.CreateDirectory(destDir);

            // Already completely downloaded?
            if (File.Exists(job.DestinationPath) && job.TotalBytes > 0 && new FileInfo(job.DestinationPath).Length == job.TotalBytes)
            {
                job.BytesDownloaded = job.TotalBytes;
                await FinalizePostDownloadAsync(job, ct);
                return;
            }

            long resumeOffset = 0;
            if (File.Exists(partPath))
            {
                resumeOffset = new FileInfo(partPath).Length;
                if (job.TotalBytes > 0 && resumeOffset >= job.TotalBytes)
                {
                    resumeOffset = 0;
                    File.Delete(partPath);
                }
            }

            job.Status = "downloading";
            job.BytesDownloaded = resumeOffset;

            var hfToken = _config["HuggingFace:Token"] ?? Environment.GetEnvironmentVariable("HF_TOKEN");

            HttpRequestMessage CreateDownloadRequest(long offset)
            {
                var r = new HttpRequestMessage(HttpMethod.Get, job.SourceUrl);
                if (offset > 0)
                    r.Headers.Range = new RangeHeaderValue(offset, null);
                if (!string.IsNullOrWhiteSpace(hfToken))
                    r.Headers.Authorization = new AuthenticationHeaderValue("Bearer", hfToken.Trim());
                return r;
            }

            HttpResponseMessage resp;
            using (var req = CreateDownloadRequest(resumeOffset))
                resp = await DownloadHttp.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);

            if (resumeOffset > 0 && resp.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable)
            {
                // Stale/oversized .part file — discard it and re-issue a fresh full GET request
                resp.Dispose();
                if (File.Exists(partPath)) File.Delete(partPath);
                resumeOffset = 0;
                job.BytesDownloaded = 0;
                using var freshReq = CreateDownloadRequest(0);
                resp = await DownloadHttp.SendAsync(freshReq, HttpCompletionOption.ResponseHeadersRead, ct);
            }

            using (resp)
            {
                if (!resp.IsSuccessStatusCode)
                    throw new HttpRequestException($"Hugging Face returned HTTP {(int)resp.StatusCode} ({resp.ReasonPhrase}).");

                bool isPartial = resp.StatusCode == HttpStatusCode.PartialContent;
                if (!isPartial)
                {
                    resumeOffset = 0;
                    job.BytesDownloaded = 0;
                }

                var contentLen = resp.Content.Headers.ContentLength;
                if (contentLen.HasValue && contentLen.Value > 0)
                {
                    job.TotalBytes = resumeOffset + contentLen.Value;
                    var freeBytes = GetAvailableFreeSpaceBytes(destDir);
                    long required = contentLen.Value + (512L * 1024 * 1024);
                    if (freeBytes.HasValue && freeBytes.Value < required)
                    {
                        var needGb = Math.Round(required / (1024.0 * 1024.0 * 1024.0), 2);
                        var haveGb = Math.Round(freeBytes.Value / (1024.0 * 1024.0 * 1024.0), 2);
                        throw new IOException($"Not enough free disk space — need ~{needGb} GB, only {haveGb} GB free.");
                    }
                }

                Console.WriteLine($"[model-hub] Downloading {job.Filename} -> {job.DestinationPath} (resume={resumeOffset}, total={job.TotalBytes})");

                await using var netStream = await resp.Content.ReadAsStreamAsync(ct);
                await using (var fs = new FileStream(
                    partPath,
                    isPartial && resumeOffset > 0 ? FileMode.Append : FileMode.Create,
                    FileAccess.Write,
                    FileShare.None,
                    bufferSize: 262144,
                    useAsync: true))
                {
                    var buffer = new byte[262144];
                    var sw = Stopwatch.StartNew();
                    long windowBytes = 0;
                    double lastTick = 0;

                    while (true)
                    {
                        int read = await netStream.ReadAsync(buffer.AsMemory(0, buffer.Length), ct);
                        if (read <= 0) break;
                        await fs.WriteAsync(buffer.AsMemory(0, read), ct);
                        job.BytesDownloaded += read;
                        windowBytes += read;

                        var elapsed = sw.Elapsed.TotalSeconds;
                        if (elapsed - lastTick >= 0.5)
                        {
                            var dt = elapsed - lastTick;
                            var instantSpeed = windowBytes / Math.Max(0.1, dt);
                            job.SpeedBytesPerSec = job.SpeedBytesPerSec <= 0
                                ? instantSpeed
                                : (job.SpeedBytesPerSec * 0.6 + instantSpeed * 0.4);
                            windowBytes = 0;
                            lastTick = elapsed;
                        }
                    }
                    await fs.FlushAsync(ct);
                }
            }

            if (job.BytesDownloaded <= 0)
                throw new IOException("Download stream returned 0 bytes.");
            if (job.TotalBytes > 0 && job.BytesDownloaded < job.TotalBytes)
                throw new IOException($"Download truncated at {job.BytesDownloaded:N0} of {job.TotalBytes:N0} bytes. Retry to resume.");
            if (job.TotalBytes <= 0)
                job.TotalBytes = job.BytesDownloaded;

            // Atomic move into place
            if (File.Exists(job.DestinationPath))
                File.Delete(job.DestinationPath);
            File.Move(partPath, job.DestinationPath);

            Console.WriteLine($"[model-hub] Completed download: {job.DestinationPath} ({job.BytesDownloaded:N0} bytes)");
            await FinalizePostDownloadAsync(job, ct);
        }
        catch (OperationCanceledException)
        {
            job.Status = "cancelled";
            job.CompletedAt = DateTimeOffset.UtcNow;
            Console.WriteLine($"[model-hub] Cancelled download: {job.Filename}");
        }
        catch (Exception ex)
        {
            job.Status = "failed";
            job.Error = ex.Message;
            job.CompletedAt = DateTimeOffset.UtcNow;
            Console.Error.WriteLine($"[model-hub] Download failed for {job.Filename}: {ex.Message}");
        }
        finally
        {
            CancellationTokenSource? ctsToDispose;
            lock (_jobLock)
            {
                job.SpeedBytesPerSec = 0;
                ctsToDispose = job.Cts;
                job.Cts = null;
            }
            try { ctsToDispose?.Dispose(); } catch { }
        }
    }

    private async Task FinalizePostDownloadAsync(ModelDownloadJob job, CancellationToken ct)
    {
        if (job.Category == "llm")
        {
            var dir = Path.GetDirectoryName(job.DestinationPath);
            if (!string.IsNullOrEmpty(dir))
            {
                try { await _hmb.RegisterModelDirectoryAsync(dir, ct); } catch { }
            }

            if (job.AutoLoad)
            {
                job.Status = "loading";
                try
                {
                    var (status, _) = await _hmb.LoadLlmModelAsync(job.Filename, ct);
                    job.LoadResult = status is >= 200 and < 300
                        ? $"Hot-loaded '{job.Filename}' into haven-cpp!"
                        : $"Saved to {job.DestinationPath} (haven-cpp hot-load HTTP {status}; select it from the model menu).";
                }
                catch (Exception ex)
                {
                    job.LoadResult = $"Saved to {job.DestinationPath} (start haven-cpp to load: {ex.Message})";
                }
            }
            _backends.Invalidate();
        }
        else
        {
            job.LoadResult = $"Saved to {job.DestinationPath} — ready immediately in Image Studio!";
        }

        job.Status = "completed";
        job.CompletedAt = DateTimeOffset.UtcNow;
    }

    private static string NormalizeCategory(string? category)
    {
        return (category ?? "llm").Trim().ToLowerInvariant() switch
        {
            "diffusion" or "checkpoint" or "image" => "diffusion",
            "lora" or "loras" => "lora",
            _ => "llm"
        };
    }

    private static string NormalizeHuggingFaceUrl(string url)
    {
        // Convert browser "/blob/main/" links automatically to direct "/resolve/main/" download links
        return url.Replace("/blob/main/", "/resolve/main/", StringComparison.OrdinalIgnoreCase);
    }
}
