using System.Diagnostics;
using System.IO.Compression;
using System.Net.Http.Headers;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using AshServer.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace AshServer.Service;

public sealed record UpdateCheckResult(
    bool HasUpdate,
    string CurrentVersion,
    string LatestVersion,
    string ReleaseNotes,
    string DownloadUrl,
    string Rid = "",
    string InstallMode = "standalone",
    bool IsService = false,
    bool CanApplyOta = true,
    string? OtaDisabledReason = null,
    string Channel = "stable",
    string ReleaseUrl = "",
    string PublishedAt = "",
    string AssetName = "",
    long AssetSizeBytes = 0,
    string Sha256 = "",
    string SuiteDownloadUrl = "",
    string SuiteAssetName = "",
    long SuiteAssetSizeBytes = 0,
    string SuiteSha256 = "",
    string SuiteInstallerUrl = "",
    string LinuxPackageUrl = "",
    bool CheckFailed = false
);

public sealed record UpdateProgressSnapshot(
    string State, // "idle" | "downloading" | "verifying" | "extracting" | "swapping" | "restarting" | "failed"
    string Stage,
    int Percent,
    long BytesDownloaded,
    long BytesTotal,
    string TargetVersion,
    string PackageType, // "server" | "suite"
    string AssetName,
    string ExpectedSha256,
    string ActualSha256,
    bool ChecksumVerified,
    string? Error,
    DateTimeOffset UpdatedAt,
    List<string> Logs
);

/// <summary>
/// Hardened Over-The-Air (OTA) update engine for Haven Server CS & Haven AI Suite.
/// Supports GitHub Release discovery (stable/prerelease), strict URL allowlisting,
/// mandatory SHA-256 integrity checks, Zip-Slip protection, live progress telemetry,
/// full payload sync (wwwroot, scripts, native libs, Suite C++ engines), automatic
/// rollback on failure, Unix chmod 0755 preservation, and PID-synchronized restarts.
/// </summary>
public sealed class UpdateManager
{
    private const string RepoSlug = "ssfdre38/haven-server-cs";
    private const string TrustedDownloadPrefix = $"https://github.com/{RepoSlug}/releases/download/";

    public static readonly string CurrentVersion = ResolveCurrentVersion();

    private static readonly HttpClient Http = CreateHttpClient();
    private readonly IHostApplicationLifetime _lifetime;
    private readonly HardwareProfiler _profiler;
    private readonly IConfiguration _config;
    private readonly ILogger<UpdateManager> _log;

    private readonly SemaphoreSlim _applyLock = new(1, 1);
    private readonly object _stateLock = new();

    private UpdateCheckResult? _cachedCheck;
    private string _cachedChannel = "stable";
    private DateTimeOffset _cachedAt = DateTimeOffset.MinValue;

    private UpdateProgressSnapshot _progress = new(
        State: "idle",
        Stage: "Idle",
        Percent: 0,
        BytesDownloaded: 0,
        BytesTotal: 0,
        TargetVersion: "",
        PackageType: "server",
        AssetName: "",
        ExpectedSha256: "",
        ActualSha256: "",
        ChecksumVerified: false,
        Error: null,
        UpdatedAt: DateTimeOffset.UtcNow,
        Logs: []
    );

    public UpdateManager(
        IHostApplicationLifetime lifetime,
        HardwareProfiler profiler,
        IConfiguration config,
        ILogger<UpdateManager> log)
    {
        _lifetime = lifetime;
        _profiler = profiler;
        _config = config;
        _log = log;
    }

    private static HttpClient CreateHttpClient()
    {
        var handler = new HttpClientHandler
        {
            AllowAutoRedirect = true,
            MaxAutomaticRedirections = 10
        };
        var client = new HttpClient(handler) { Timeout = TimeSpan.FromMinutes(10) };
        client.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("HavenServer-Updater", CurrentVersion));
        client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        return client;
    }

    private static string ResolveCurrentVersion()
    {
        var info = typeof(UpdateManager).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (!string.IsNullOrWhiteSpace(info))
        {
            var cleaned = info.Split('+')[0].Trim().TrimStart('v', 'V');
            if (TryParseSemVer(cleaned, out _)) return cleaned;
        }
        var asmVer = typeof(UpdateManager).Assembly.GetName().Version;
        if (asmVer is not null && (asmVer.Major > 1 || asmVer.Minor > 0 || asmVer.Build > 0))
            return $"{asmVer.Major}.{asmVer.Minor}.{Math.Max(0, asmVer.Build)}";
        return "2.1.3";
    }

    /// <summary>
    /// Cleans up leftover .old binaries and temp_update staging directories after a successful OTA restart.
    /// </summary>
    public static void CleanupPreviousUpdateArtifacts()
    {
        try
        {
            var baseDir = AppContext.BaseDirectory;
            var tempDir = Path.Combine(baseDir, "temp_update");
            if (Directory.Exists(tempDir))
            {
                try { Directory.Delete(tempDir, true); } catch { }
            }

            foreach (var oldFile in Directory.GetFiles(baseDir, "*.old", SearchOption.TopDirectoryOnly))
            {
                try { File.Delete(oldFile); } catch { }
            }

            var binDir = Path.Combine(baseDir, "bin");
            if (Directory.Exists(binDir))
            {
                foreach (var oldFile in Directory.GetFiles(binDir, "*.old", SearchOption.TopDirectoryOnly))
                {
                    try { File.Delete(oldFile); } catch { }
                }
            }
        }
        catch { }
    }

    public UpdateProgressSnapshot GetProgressSnapshot()
    {
        lock (_stateLock)
        {
            return _progress with { Logs = [.. _progress.Logs] };
        }
    }

    public bool IsUpdateInProgress
    {
        get
        {
            lock (_stateLock)
            {
                return _progress.State is "downloading" or "verifying" or "extracting" or "swapping" or "restarting";
            }
        }
    }

    public static (string InstallMode, bool IsService, bool CanApplyOta, string? DisabledReason) InspectRuntimeHost()
    {
        var baseDir = AppContext.BaseDirectory;
        var procPath = Environment.ProcessPath ?? "";
        var procName = Path.GetFileNameWithoutExtension(procPath);

        bool isService = DetectServiceMode();
        bool isDotnetHost = string.Equals(procName, "dotnet", StringComparison.OrdinalIgnoreCase);

        bool isSuite =
            File.Exists(Path.Combine(baseDir, "Start_Haven_Suite.bat")) ||
            File.Exists(Path.Combine(baseDir, "bin", "haven-server.exe")) ||
            File.Exists(Path.Combine(baseDir, "bin", "haven-server"));

        if (isDotnetHost)
        {
            return (
                "dev-host",
                isService,
                false,
                "Running under the dotnet CLI host (source/development mode). Pull from Git and rebuild, or run a published release binary for 1-click OTA updates."
            );
        }

        return (isSuite ? "suite" : "standalone", isService, true, null);
    }

    private static bool DetectServiceMode()
    {
        if (OperatingSystem.IsWindows())
            return !Environment.UserInteractive;
        if (OperatingSystem.IsLinux())
            return !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("INVOCATION_ID"));
        if (OperatingSystem.IsMacOS())
        {
            var xpc = Environment.GetEnvironmentVariable("XPC_SERVICE_NAME");
            return !string.IsNullOrEmpty(xpc) && xpc != "0";
        }
        return false;
    }

    // ── Release Check ───────────────────────────────────────────────────────

    public async Task<UpdateCheckResult> CheckForUpdatesAsync(
        string? channel = null,
        bool forceRefresh = false,
        CancellationToken ct = default)
    {
        var resolvedChannel = NormalizeChannel(channel ?? _config["Updates:Channel"]);

        if (!forceRefresh && _cachedCheck != null &&
            _cachedChannel == resolvedChannel &&
            (DateTimeOffset.UtcNow - _cachedAt) < TimeSpan.FromSeconds(60))
        {
            return _cachedCheck;
        }

        var rid = GetRuntimeIdentifier();
        var (installMode, isService, hostCanOta, hostDisabledReason) = InspectRuntimeHost();

        try
        {
            JsonElement release;
            JsonDocument? doc = null;

            try
            {
                if (resolvedChannel == "prerelease")
                {
                    using var resp = await Http.GetAsync($"https://api.github.com/repos/{RepoSlug}/releases?per_page=10", ct);
                    if (!resp.IsSuccessStatusCode)
                        return FailedCheck(rid, installMode, isService, hostCanOta, hostDisabledReason, resolvedChannel,
                            $"GitHub API returned HTTP {(int)resp.StatusCode}");

                    doc = await JsonDocument.ParseAsync(await resp.Content.ReadAsStreamAsync(ct), cancellationToken: ct);
                    JsonElement? picked = null;
                    if (doc.RootElement.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var item in doc.RootElement.EnumerateArray())
                        {
                            var draft = item.TryGetProperty("draft", out var d) && d.ValueKind == JsonValueKind.True;
                            if (!draft) { picked = item; break; }
                        }
                    }
                    if (picked == null)
                        return FailedCheck(rid, installMode, isService, hostCanOta, hostDisabledReason, resolvedChannel,
                            "No published releases found on GitHub.");
                    release = picked.Value;
                }
                else
                {
                    using var resp = await Http.GetAsync($"https://api.github.com/repos/{RepoSlug}/releases/latest", ct);
                    if (!resp.IsSuccessStatusCode)
                        return FailedCheck(rid, installMode, isService, hostCanOta, hostDisabledReason, resolvedChannel,
                            $"GitHub API returned HTTP {(int)resp.StatusCode}");

                    doc = await JsonDocument.ParseAsync(await resp.Content.ReadAsStreamAsync(ct), cancellationToken: ct);
                    release = doc.RootElement;
                }

                var tag = Str(release, "tag_name").Trim().TrimStart('v', 'V');
                var notes = Str(release, "body");
                var releaseUrl = Str(release, "html_url");
                var publishedAt = Str(release, "published_at");

                if (string.IsNullOrWhiteSpace(tag))
                    return FailedCheck(rid, installMode, isService, hostCanOta, hostDisabledReason, resolvedChannel,
                        "Release tag missing from GitHub response.");

                var hasUpdate = CompareSemVer(tag, CurrentVersion) > 0;

                string serverUrl = "", serverName = "";
                long serverSize = 0;
                string suiteUrl = "", suiteName = "";
                long suiteSize = 0;
                string suiteInstallerUrl = "", linuxPkgUrl = "";
                var checksumUrls = new List<string>();

                if (release.TryGetProperty("assets", out var assets) && assets.ValueKind == JsonValueKind.Array)
                {
                    foreach (var asset in assets.EnumerateArray())
                    {
                        var name = Str(asset, "name");
                        var url = Str(asset, "browser_download_url");
                        var size = asset.TryGetProperty("size", out var sz) && sz.TryGetInt64(out var szVal) ? szVal : 0L;

                        if (name.StartsWith("SHA256SUMS", StringComparison.OrdinalIgnoreCase) &&
                            name.EndsWith(".txt", StringComparison.OrdinalIgnoreCase))
                        {
                            checksumUrls.Add(url);
                        }
                        else if (name.StartsWith("haven-server-cs", StringComparison.OrdinalIgnoreCase) &&
                                 name.Contains(rid, StringComparison.OrdinalIgnoreCase) &&
                                 name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
                        {
                            serverUrl = url;
                            serverName = name;
                            serverSize = size;
                        }
                        else if (name.StartsWith("HavenSuite-", StringComparison.OrdinalIgnoreCase) &&
                                 name.Contains(rid, StringComparison.OrdinalIgnoreCase) &&
                                 name.EndsWith("-portable.zip", StringComparison.OrdinalIgnoreCase))
                        {
                            suiteUrl = url;
                            suiteName = name;
                            suiteSize = size;
                        }
                        else if (OperatingSystem.IsWindows() &&
                                 name.StartsWith("HavenSuite-Setup-", StringComparison.OrdinalIgnoreCase) &&
                                 name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                        {
                            suiteInstallerUrl = url;
                        }
                        else if (OperatingSystem.IsLinux() &&
                                 string.IsNullOrEmpty(linuxPkgUrl) &&
                                 ((rid == "linux-x64" && name.EndsWith("_amd64.deb", StringComparison.OrdinalIgnoreCase)) ||
                                  (rid == "linux-arm64" && name.EndsWith("_arm64.deb", StringComparison.OrdinalIgnoreCase))))
                        {
                            linuxPkgUrl = url;
                        }
                    }
                }

                // Fetch SHA256SUMS manifests from this release (best-effort, fast)
                var checksums = await FetchChecksumsAsync(checksumUrls, ct);
                checksums.TryGetValue(serverName, out var serverSha);
                checksums.TryGetValue(suiteName, out var suiteSha);

                var canApply = hostCanOta && (!string.IsNullOrEmpty(serverUrl) || (installMode == "suite" && !string.IsNullOrEmpty(suiteUrl)));
                var disabledReason = hostDisabledReason;
                if (hostCanOta && !canApply)
                    disabledReason = $"No matching release zip found for platform '{rid}'.";

                var result = new UpdateCheckResult(
                    HasUpdate: hasUpdate,
                    CurrentVersion: CurrentVersion,
                    LatestVersion: tag,
                    ReleaseNotes: notes,
                    DownloadUrl: !string.IsNullOrEmpty(serverUrl) ? serverUrl : suiteUrl,
                    Rid: rid,
                    InstallMode: installMode,
                    IsService: isService,
                    CanApplyOta: canApply,
                    OtaDisabledReason: disabledReason,
                    Channel: resolvedChannel,
                    ReleaseUrl: releaseUrl,
                    PublishedAt: publishedAt,
                    AssetName: !string.IsNullOrEmpty(serverName) ? serverName : suiteName,
                    AssetSizeBytes: serverSize > 0 ? serverSize : suiteSize,
                    Sha256: serverSha ?? suiteSha ?? "",
                    SuiteDownloadUrl: suiteUrl,
                    SuiteAssetName: suiteName,
                    SuiteAssetSizeBytes: suiteSize,
                    SuiteSha256: suiteSha ?? "",
                    SuiteInstallerUrl: suiteInstallerUrl,
                    LinuxPackageUrl: linuxPkgUrl,
                    CheckFailed: false
                );

                _cachedCheck = result;
                _cachedChannel = resolvedChannel;
                _cachedAt = DateTimeOffset.UtcNow;
                return result;
            }
            finally
            {
                doc?.Dispose();
            }
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "[ota] Update check failed");
            return FailedCheck(rid, installMode, isService, hostCanOta, hostDisabledReason, resolvedChannel,
                $"Update check failed: {ex.Message}");
        }
    }

    private static UpdateCheckResult FailedCheck(
        string rid, string installMode, bool isService, bool canOta, string? disabledReason, string channel, string message) =>
        new(
            HasUpdate: false,
            CurrentVersion: CurrentVersion,
            LatestVersion: CurrentVersion,
            ReleaseNotes: message,
            DownloadUrl: "",
            Rid: rid,
            InstallMode: installMode,
            IsService: isService,
            CanApplyOta: canOta,
            OtaDisabledReason: disabledReason,
            Channel: channel,
            CheckFailed: true
        );

    // ── Security Validation ─────────────────────────────────────────────────

    public static bool IsTrustedReleaseUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return false;
        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri)) return false;
        if (!uri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase)) return false;
        if (!uri.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase)) return false;
        if (uri.AbsolutePath.Contains("..", StringComparison.Ordinal)) return false;
        if (!uri.AbsolutePath.StartsWith($"/{RepoSlug}/releases/download/", StringComparison.OrdinalIgnoreCase)) return false;
        return uri.AbsolutePath.EndsWith(".zip", StringComparison.OrdinalIgnoreCase);
    }

    // ── Apply Update ────────────────────────────────────────────────────────

    public (bool Accepted, int StatusCode, string Message) TryStartUpdate(
        string? downloadUrl,
        string packageType = "server",
        string? expectedSha256 = null,
        string? targetVersion = null)
    {
        var (_, _, canApply, disabledReason) = InspectRuntimeHost();
        if (!canApply)
            return (false, 400, disabledReason ?? "In-place OTA update is not supported in this runtime mode.");

        var normalizedPkg = string.Equals(packageType, "suite", StringComparison.OrdinalIgnoreCase) ? "suite" : "server";

        if (string.IsNullOrWhiteSpace(downloadUrl))
            return (false, 400, "download_url is required.");

        if (!IsTrustedReleaseUrl(downloadUrl))
            return (false, 400, $"Untrusted download_url rejected. Only official releases from {TrustedDownloadPrefix}*.zip are permitted.");

        if (!_applyLock.Wait(0))
            return (false, 409, "An OTA update is already in progress.");

        var assetName = Path.GetFileName(new Uri(downloadUrl).AbsolutePath);
        ResetProgress("downloading", $"Starting {normalizedPkg} update ({assetName})...",
            targetVersion ?? ExtractVersionFromUrl(downloadUrl), normalizedPkg, assetName, expectedSha256 ?? "");

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(350);
                await ApplyUpdateInternalAsync(downloadUrl.Trim(), normalizedPkg, expectedSha256);
            }
            catch (Exception ex)
            {
                _log.LogError(ex, "[ota] Failed to apply update from {Url}", downloadUrl);
                FailProgress($"Update failed: {ex.Message}");
            }
            finally
            {
                _applyLock.Release();
            }
        });

        return (true, 200, "OTA update started. Poll GET /api/admin/updates/status for live progress.");
    }

    private async Task ApplyUpdateInternalAsync(string downloadUrl, string packageType, string? clientExpectedSha)
    {
        var baseDir = AppContext.BaseDirectory;
        var currentExePath = Environment.ProcessPath ?? Process.GetCurrentProcess().MainModule?.FileName;
        if (string.IsNullOrWhiteSpace(currentExePath) || !File.Exists(currentExePath))
            throw new InvalidOperationException("Could not resolve current executable path.");

        var assetName = Path.GetFileName(new Uri(downloadUrl).AbsolutePath);
        var tempDir = Path.Combine(baseDir, "temp_update");
        if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
        Directory.CreateDirectory(tempDir);

        var zipPath = Path.Combine(tempDir, assetName);

        // 1. Resolve authoritative expected SHA-256 from the release's SHA256SUMS manifest(s) — fail closed!
        UpdateProgress("downloading", "Fetching release checksums...", 2);
        var expectedSha = await ResolveAuthoritativeSha256Async(downloadUrl, assetName);
        if (!IsValidSha256Hex(expectedSha))
        {
            throw new InvalidOperationException(
                $"Refusing unverified OTA update: could not obtain an authoritative SHA-256 checksum for '{assetName}' from GitHub release SHA256SUMS.");
        }
        SetExpectedSha(expectedSha);
        AppendLog($"Authoritative SHA-256 loaded: {expectedSha[..16]}...");

        // 2. Download ZIP with streaming byte progress
        UpdateProgress("downloading", $"Downloading {assetName}...", 5);
        using (var response = await Http.GetAsync(downloadUrl, HttpCompletionOption.ResponseHeadersRead))
        {
            response.EnsureSuccessStatusCode();
            var totalBytes = response.Content.Headers.ContentLength ?? 0L;
            await using var contentStream = await response.Content.ReadAsStreamAsync();
            await using var fileStream = new FileStream(zipPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, true);

            var buffer = new byte[81920];
            long readTotal = 0;
            int read;
            var lastUiTick = DateTimeOffset.MinValue;
            while ((read = await contentStream.ReadAsync(buffer)) > 0)
            {
                await fileStream.WriteAsync(buffer.AsMemory(0, read));
                readTotal += read;
                var now = DateTimeOffset.UtcNow;
                if ((now - lastUiTick).TotalMilliseconds >= 150)
                {
                    lastUiTick = now;
                    var pct = totalBytes > 0
                        ? Math.Clamp((int)(5 + (readTotal * 65.0 / totalBytes)), 5, 70)
                        : 35;
                    var mb = readTotal / (1024.0 * 1024.0);
                    var totMb = totalBytes > 0 ? $" / {totalBytes / (1024.0 * 1024.0):F1} MB" : "";
                    UpdateProgress("downloading", $"Downloading {assetName} ({mb:F1} MB{totMb})...", pct, readTotal, totalBytes);
                }
            }
            UpdateProgress("downloading", $"Downloaded {assetName} ({readTotal / (1024.0 * 1024.0):F1} MB).", 70, readTotal, totalBytes > 0 ? totalBytes : readTotal);
        }

        // 3. Verify SHA-256 integrity BEFORE touching any live files
        UpdateProgress("verifying", "Computing SHA-256 digest...", 74);
        var actualSha = await ComputeFileSha256Async(zipPath);
        if (!actualSha.Equals(expectedSha, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                $"SHA-256 integrity mismatch! Expected {expectedSha}, got {actualSha}. Aborting update without modifying any files.");
        }
        SetChecksumResult(actualSha, true);
        AppendLog($"SHA-256 verified OK ({actualSha[..16]}...).");

        // 4. Safe extraction with Zip-Slip protection
        UpdateProgress("extracting", "Extracting release archive safely...", 80);
        var extractDir = Path.Combine(tempDir, "extracted");
        ExtractZipSafely(zipPath, extractDir);

        // Unwrap single nested folder if archive wrapped files inside a top-level folder
        var payloadRoot = ResolvePayloadRoot(extractDir);
        var newExeSource = LocateServerBinary(payloadRoot, Path.GetFileName(currentExePath));
        if (string.IsNullOrEmpty(newExeSource) || !File.Exists(newExeSource))
            throw new FileNotFoundException("Updated haven-server-cs binary was not found inside the downloaded archive.");

        var newExeLen = new FileInfo(newExeSource).Length;
        if (newExeLen < 64 * 1024)
            throw new InvalidOperationException($"Extracted binary looks corrupt or truncated ({newExeLen} bytes). Aborting.");

        AppendLog($"Located updated binary: {Path.GetFileName(newExeSource)} ({newExeLen / (1024.0 * 1024.0):F1} MB).");

        // 5. Sync payload files (preserving user DB, configs, uploads, WhatsApp auth_state, models, personality)
        UpdateProgress("swapping", "Updating web UI, scripts, and runtime libraries...", 86);

        var wwwrootSrc = Path.Combine(payloadRoot, "wwwroot");
        if (Directory.Exists(wwwrootSrc))
        {
            CopyDirectoryPreserving(wwwrootSrc, Path.Combine(baseDir, "wwwroot"),
                skipDirNames: ["uploads"]);
            AppendLog("Updated wwwroot/ (preserved wwwroot/uploads/).");
        }

        var scriptsSrc = Path.Combine(payloadRoot, "scripts");
        if (Directory.Exists(scriptsSrc))
        {
            CopyDirectoryPreserving(scriptsSrc, Path.Combine(baseDir, "scripts"),
                skipDirNames: ["node_modules", "auth_state", ".wwebjs_auth", ".wwebjs_cache"]);
            AppendLog("Updated scripts/ (preserved WhatsApp auth_state & node_modules).");
        }

        // Copy updated metadata/license/example files (never overwrite live config.json / appsettings.json!)
        foreach (var file in Directory.GetFiles(payloadRoot, "*", SearchOption.TopDirectoryOnly))
        {
            var fname = Path.GetFileName(file);
            if (fname.Equals("config.json", StringComparison.OrdinalIgnoreCase) ||
                fname.Equals("appsettings.json", StringComparison.OrdinalIgnoreCase) ||
                fname.Equals("appsettings.Development.json", StringComparison.OrdinalIgnoreCase) ||
                fname.EndsWith(".db", StringComparison.OrdinalIgnoreCase) ||
                fname.EndsWith(".hmb", StringComparison.OrdinalIgnoreCase) ||
                fname.Equals(Path.GetFileName(currentExePath), StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (fname.EndsWith(".staticwebassets.endpoints.json", StringComparison.OrdinalIgnoreCase) ||
                fname.Equals("appsettings.json.example", StringComparison.OrdinalIgnoreCase) ||
                fname.Equals("LICENSE", StringComparison.OrdinalIgnoreCase) ||
                fname.Equals("COMMERCIAL_LICENSE.md", StringComparison.OrdinalIgnoreCase) ||
                fname.Equals("RESELL_COMMERCIAL_LICENSE.md", StringComparison.OrdinalIgnoreCase) ||
                fname.Equals("INSTALLER_LICENSE.txt", StringComparison.OrdinalIgnoreCase) ||
                fname.Equals("Start_Haven_Suite.bat", StringComparison.OrdinalIgnoreCase) ||
                fname.Equals("Stop_Haven_Suite.bat", StringComparison.OrdinalIgnoreCase) ||
                fname.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) ||
                fname.EndsWith(".so", StringComparison.OrdinalIgnoreCase) ||
                fname.EndsWith(".dylib", StringComparison.OrdinalIgnoreCase))
            {
                SafeSwapFile(file, Path.Combine(baseDir, fname), makeExecutableOnUnix: fname.EndsWith(".so") || fname.EndsWith(".dylib"));
            }
        }

        // If Full Haven Suite archive includes native C++ engines in bin/, stop managed engines cleanly then update bin/
        var suiteBinSrc = Path.Combine(payloadRoot, "bin");
        if (packageType == "suite" && Directory.Exists(suiteBinSrc))
        {
            UpdateProgress("swapping", "Stopping local C++ engines & updating Haven Suite bin/...", 90);
            try { _profiler.StopLocalBackend(); } catch { }
            await Task.Delay(1200);
            CopyDirectorySafeSwap(suiteBinSrc, Path.Combine(baseDir, "bin"));
            AppendLog("Updated Haven Suite native engines in bin/ (haven-cpp & haven-diffusion).");
        }

        // 6. Atomic binary swap with automatic rollback on failure
        UpdateProgress("swapping", "Swapping haven-server-cs binary...", 94);
        var oldExePath = currentExePath + ".old";
        if (File.Exists(oldExePath))
        {
            try { File.Delete(oldExePath); } catch { }
        }

        var movedOld = false;
        try
        {
            File.Move(currentExePath, oldExePath, overwrite: true);
            movedOld = true;
            File.Copy(newExeSource, currentExePath, overwrite: true);
            EnsureUnixExecutable(currentExePath);
            AppendLog("Binary swapped cleanly (SHA-256 verified).");
        }
        catch (Exception swapEx)
        {
            _log.LogError(swapEx, "[ota] Binary swap failed — initiating automatic rollback");
            if (movedOld && File.Exists(oldExePath))
            {
                try
                {
                    if (File.Exists(currentExePath)) File.Delete(currentExePath);
                    File.Move(oldExePath, currentExePath, overwrite: true);
                    EnsureUnixExecutable(currentExePath);
                    AppendLog("Automatic rollback succeeded — previous binary restored.");
                }
                catch (Exception rbEx)
                {
                    _log.LogCritical(rbEx, "[ota] Rollback failed! Previous binary remains at {OldPath}", oldExePath);
                }
            }
            throw;
        }

        // 7. Schedule PID-synchronized deferred restart & gracefully stop host
        UpdateProgress("restarting", "Restarting Haven Server CS into updated version...", 100);
        await Task.Delay(600); // Allow UI poller to observe "restarting" state
        ScheduleRestartAndStop(currentExePath, baseDir);
    }

    // ── Restart Orchestration ───────────────────────────────────────────────

    private void ScheduleRestartAndStop(string exePath, string workDir)
    {
        var pid = Environment.ProcessId;
        var isService = DetectServiceMode();

        if (OperatingSystem.IsWindows())
        {
            if (isService)
            {
                var ps = $"$p={pid}; for($i=0;$i -lt 30;$i++){{ if(-not (Get-Process -Id $p -ErrorAction SilentlyContinue)){{ break }}; Start-Sleep -Milliseconds 500 }}; sc.exe stop haven-server-cs | Out-Null; Start-Sleep -Seconds 2; sc.exe start haven-server-cs | Out-Null";
                StartDetached("powershell.exe", $"-NoProfile -WindowStyle Hidden -Command \"{ps}\"");
            }
            else
            {
                var escapedExe = exePath.Replace("'", "''");
                var escapedDir = workDir.Replace("'", "''");
                var ps = $"$p={pid}; for($i=0;$i -lt 30;$i++){{ if(-not (Get-Process -Id $p -ErrorAction SilentlyContinue)){{ break }}; Start-Sleep -Milliseconds 500 }}; Start-Sleep -Milliseconds 300; Start-Process -FilePath '{escapedExe}' -WorkingDirectory '{escapedDir}'";
                StartDetached("powershell.exe", $"-NoProfile -WindowStyle Hidden -Command \"{ps}\"");
            }

            TriggerGracefulShutdown(exitCode: 0);
        }
        else if (OperatingSystem.IsLinux())
        {
            if (isService)
            {
                // systemd unit uses NoNewPrivileges=true + Restart=on-failure:
                // exiting with non-zero code (42) triggers clean automatic systemd restart with zero sudo!
                _log.LogInformation("[ota] Running under systemd; exiting with restart code 42 so systemd launches the updated binary.");
                TriggerGracefulShutdown(exitCode: 42);
                return;
            }

            var escapedExe = exePath.Replace("\"", "\\\"");
            var escapedDir = workDir.Replace("\"", "\\\"");
            var sh = $"i=0; while kill -0 {pid} 2>/dev/null && [ $i -lt 30 ]; do sleep 0.5; i=$((i+1)); done; cd \"{escapedDir}\" && nohup \"{escapedExe}\" >/dev/null 2>&1 &";
            StartDetached("/bin/sh", $"-c \"{sh.Replace("\"", "\\\"")}\"");
            TriggerGracefulShutdown(exitCode: 0);
        }
        else if (OperatingSystem.IsMacOS())
        {
            if (isService)
            {
                // launchd KeepAlive automatically relaunches on exit
                TriggerGracefulShutdown(exitCode: 0);
                return;
            }

            var escapedExe = exePath.Replace("\"", "\\\"");
            var escapedDir = workDir.Replace("\"", "\\\"");
            var sh = $"i=0; while kill -0 {pid} 2>/dev/null && [ $i -lt 30 ]; do sleep 0.5; i=$((i+1)); done; cd \"{escapedDir}\" && nohup \"{escapedExe}\" >/dev/null 2>&1 &";
            StartDetached("/bin/sh", $"-c \"{sh.Replace("\"", "\\\"")}\"");
            TriggerGracefulShutdown(exitCode: 0);
        }
        else
        {
            TriggerGracefulShutdown(exitCode: 0);
        }
    }

    private void TriggerGracefulShutdown(int exitCode)
    {
        try { _profiler.StopLocalBackend(); } catch { }
        Environment.ExitCode = exitCode;
        _lifetime.StopApplication();

        // Safety net in case a background socket/plugin stalls graceful shutdown
        _ = Task.Run(async () =>
        {
            await Task.Delay(TimeSpan.FromSeconds(6));
            Environment.Exit(exitCode);
        });
    }

    private static void StartDetached(string fileName, string arguments)
    {
        Process.Start(new ProcessStartInfo(fileName, arguments)
        {
            CreateNoWindow = true,
            UseShellExecute = false,
            RedirectStandardOutput = false,
            RedirectStandardError = false
        });
    }

    // ── Checksum, Archive & File Helpers ────────────────────────────────────

    private static bool IsValidSha256Hex(string? s)
    {
        if (string.IsNullOrEmpty(s) || s.Length != 64) return false;
        foreach (var ch in s)
        {
            if (!((ch >= '0' && ch <= '9') || (ch >= 'a' && ch <= 'f') || (ch >= 'A' && ch <= 'F')))
                return false;
        }
        return true;
    }

    private async Task<string> ResolveAuthoritativeSha256Async(string downloadUrl, string assetName)
    {
        try
        {
            var lastSlash = downloadUrl.LastIndexOf('/');
            if (lastSlash > 0)
            {
                var baseUrl = downloadUrl[..(lastSlash + 1)];
                var checksums = await FetchChecksumsAsync(
                    [$"{baseUrl}SHA256SUMS-server.txt", $"{baseUrl}SHA256SUMS.txt"],
                    CancellationToken.None);
                if (checksums.TryGetValue(assetName, out var found) && IsValidSha256Hex(found))
                    return found.Trim().ToLowerInvariant();
            }
        }
        catch { }
        return "";
    }

    private async Task<Dictionary<string, string>> FetchChecksumsAsync(IEnumerable<string> urls, CancellationToken ct)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var url in urls.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            try
            {
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                cts.CancelAfter(TimeSpan.FromSeconds(8));
                using var resp = await Http.GetAsync(url, cts.Token);
                if (!resp.IsSuccessStatusCode) continue;
                var text = await resp.Content.ReadAsStringAsync(cts.Token);
                foreach (var rawLine in text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    var parts = rawLine.Split([' ', '\t'], 2, StringSplitOptions.RemoveEmptyEntries);
                    if (parts.Length == 2 && parts[0].Length == 64)
                    {
                        var hash = parts[0].Trim().ToLowerInvariant();
                        var file = parts[1].Trim().TrimStart('*');
                        if (!string.IsNullOrEmpty(file))
                            map[file] = hash;
                    }
                }
            }
            catch { }
        }
        return map;
    }

    public static async Task<string> ComputeFileSha256Async(string filePath)
    {
        await using var stream = File.OpenRead(filePath);
        var hash = await SHA256.HashDataAsync(stream);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    public const long MaxArchiveExtractedBytes = 1024L * 1024 * 1024; // 1 GB zip-bomb safety ceiling

    public static void ExtractZipSafely(string zipPath, string destinationDir)
    {
        Directory.CreateDirectory(destinationDir);
        var fullDest = Path.GetFullPath(destinationDir);
        if (!fullDest.EndsWith(Path.DirectorySeparatorChar))
            fullDest += Path.DirectorySeparatorChar;

        var pathComparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        long totalExtractedBytes = 0;
        var buffer = new byte[81920];

        using var archive = ZipFile.OpenRead(zipPath);
        foreach (var entry in archive.Entries)
        {
            if (string.IsNullOrEmpty(entry.FullName)) continue;

            // Reject symbolic links encoded in Unix ZIP external attributes (S_IFLNK = 0xA000)
            var unixMode = (entry.ExternalAttributes >> 16) & 0xFFFF;
            if ((unixMode & 0xF000) == 0xA000)
                throw new InvalidOperationException($"Symbolic link archive entry '{entry.FullName}' is not permitted.");

            var targetPath = Path.GetFullPath(Path.Combine(destinationDir, entry.FullName));
            if (!targetPath.StartsWith(fullDest, pathComparison))
                throw new InvalidOperationException($"Zip-Slip path traversal detected in archive entry '{entry.FullName}'.");

            if (entry.FullName.EndsWith('/') || entry.FullName.EndsWith('\\'))
            {
                Directory.CreateDirectory(targetPath);
                continue;
            }

            var parentDir = Path.GetDirectoryName(targetPath);
            if (!string.IsNullOrEmpty(parentDir))
                Directory.CreateDirectory(parentDir);

            using (var src = entry.Open())
            using (var dst = new FileStream(targetPath, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                int read;
                while ((read = src.Read(buffer, 0, buffer.Length)) > 0)
                {
                    totalExtractedBytes += read;
                    if (totalExtractedBytes > MaxArchiveExtractedBytes)
                        throw new InvalidOperationException($"Archive exceeds maximum safe uncompressed size ({MaxArchiveExtractedBytes / (1024 * 1024)} MB).");
                    dst.Write(buffer, 0, read);
                }
            }

            // Restore Unix executable bits when present in ZIP external attributes
            if (!OperatingSystem.IsWindows() && (unixMode & 0x49) != 0) // any +x bit (0111)
                EnsureUnixExecutable(targetPath);
        }
    }

    private static string ResolvePayloadRoot(string extractDir)
    {
        var files = Directory.GetFiles(extractDir);
        var dirs = Directory.GetDirectories(extractDir);
        if (files.Length == 0 && dirs.Length == 1)
            return dirs[0];
        return extractDir;
    }

    private static string? LocateServerBinary(string payloadRoot, string expectedExeName)
    {
        var direct = Path.Combine(payloadRoot, expectedExeName);
        if (File.Exists(direct)) return direct;

        return Directory.GetFiles(payloadRoot, "*", SearchOption.TopDirectoryOnly)
            .FirstOrDefault(f =>
            {
                var name = Path.GetFileName(f);
                return name.Equals("haven-server-cs.exe", StringComparison.OrdinalIgnoreCase) ||
                       name.Equals("haven-server-cs", StringComparison.OrdinalIgnoreCase);
            });
    }

    private static void CopyDirectoryPreserving(string sourceDir, string destinationDir, string[] skipDirNames)
    {
        var dir = new DirectoryInfo(sourceDir);
        if (!dir.Exists) return;
        Directory.CreateDirectory(destinationDir);

        foreach (var file in dir.GetFiles())
        {
            var target = Path.Combine(destinationDir, file.Name);
            file.CopyTo(target, overwrite: true);
        }

        foreach (var sub in dir.GetDirectories())
        {
            if (skipDirNames.Any(s => s.Equals(sub.Name, StringComparison.OrdinalIgnoreCase)))
                continue;
            CopyDirectoryPreserving(sub.FullName, Path.Combine(destinationDir, sub.Name), skipDirNames);
        }
    }

    private static void CopyDirectorySafeSwap(string sourceDir, string destinationDir)
    {
        var dir = new DirectoryInfo(sourceDir);
        if (!dir.Exists) return;
        Directory.CreateDirectory(destinationDir);

        foreach (var file in dir.GetFiles())
        {
            var isExec = !OperatingSystem.IsWindows() &&
                         (string.IsNullOrEmpty(file.Extension) ||
                          file.Extension.Equals(".sh", StringComparison.OrdinalIgnoreCase) ||
                          file.Extension.Equals(".so", StringComparison.OrdinalIgnoreCase) ||
                          file.Extension.Equals(".dylib", StringComparison.OrdinalIgnoreCase));
            SafeSwapFile(file.FullName, Path.Combine(destinationDir, file.Name), isExec);
        }

        foreach (var sub in dir.GetDirectories())
            CopyDirectorySafeSwap(sub.FullName, Path.Combine(destinationDir, sub.Name));
    }

    private static void SafeSwapFile(string sourcePath, string destPath, bool makeExecutableOnUnix = false)
    {
        try
        {
            File.Copy(sourcePath, destPath, overwrite: true);
        }
        catch (IOException)
        {
            // Locked native DLL/exe on Windows: rename running/mapped file to .old first
            var oldPath = destPath + ".old";
            if (File.Exists(oldPath)) { try { File.Delete(oldPath); } catch { } }
            if (File.Exists(destPath)) File.Move(destPath, oldPath, overwrite: true);
            File.Copy(sourcePath, destPath, overwrite: true);
        }

        if (makeExecutableOnUnix)
            EnsureUnixExecutable(destPath);
    }

    private static void EnsureUnixExecutable(string path)
    {
        if (OperatingSystem.IsWindows()) return;
        try
        {
            File.SetUnixFileMode(path,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
                UnixFileMode.GroupRead | UnixFileMode.GroupExecute |
                UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
        }
        catch { }
    }

    // ── SemVer Parsing & Comparison ─────────────────────────────────────────

    public readonly record struct SemVer(int Major, int Minor, int Patch, string PreRelease);

    public static bool TryParseSemVer(string raw, out SemVer result)
    {
        result = default;
        if (string.IsNullOrWhiteSpace(raw)) return false;

        var cleaned = raw.Trim().TrimStart('v', 'V');
        var plus = cleaned.IndexOf('+');
        if (plus >= 0) cleaned = cleaned[..plus];

        var dash = cleaned.IndexOf('-');
        var core = dash >= 0 ? cleaned[..dash] : cleaned;
        var pre = dash >= 0 ? cleaned[(dash + 1)..] : "";

        var parts = core.Split('.');
        if (parts.Length < 2 || parts.Length > 4) return false;
        if (!int.TryParse(parts[0], out var major)) return false;
        if (!int.TryParse(parts[1], out var minor)) return false;
        var patch = 0;
        if (parts.Length >= 3 && !int.TryParse(parts[2], out patch)) return false;

        result = new SemVer(major, minor, patch, pre);
        return true;
    }

    /// <summary>
    /// Standard SemVer 2.0 comparison: returns &gt; 0 if a &gt; b, 0 if equal, &lt; 0 if a &lt; b.
    /// Final releases rank higher than pre-releases of the same major.minor.patch (2.0.7 &gt; 2.0.7-rc1).
    /// </summary>
    public static int CompareSemVer(string a, string b)
    {
        if (!TryParseSemVer(a, out var va) || !TryParseSemVer(b, out var vb))
            return string.Compare(a, b, StringComparison.OrdinalIgnoreCase);

        if (va.Major != vb.Major) return va.Major.CompareTo(vb.Major);
        if (va.Minor != vb.Minor) return va.Minor.CompareTo(vb.Minor);
        if (va.Patch != vb.Patch) return va.Patch.CompareTo(vb.Patch);

        var aHasPre = !string.IsNullOrEmpty(va.PreRelease);
        var bHasPre = !string.IsNullOrEmpty(vb.PreRelease);
        if (!aHasPre && !bHasPre) return 0;
        if (!aHasPre && bHasPre) return 1;
        if (aHasPre && !bHasPre) return -1;

        return string.Compare(va.PreRelease, vb.PreRelease, StringComparison.OrdinalIgnoreCase);
    }

    private static string GetRuntimeIdentifier()
    {
        var os = OperatingSystem.IsWindows() ? "win" :
                 OperatingSystem.IsLinux() ? "linux" :
                 OperatingSystem.IsMacOS() ? "osx" : "unknown";

        var arch = RuntimeInformation.ProcessArchitecture switch
        {
            Architecture.X64 => "x64",
            Architecture.Arm64 => "arm64",
            _ => "unknown"
        };

        return $"{os}-{arch}";
    }

    private static string NormalizeChannel(string? channel) =>
        string.Equals(channel?.Trim(), "prerelease", StringComparison.OrdinalIgnoreCase)
            ? "prerelease"
            : "stable";

    private static string ExtractVersionFromUrl(string url)
    {
        try
        {
            var segs = new Uri(url).AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
            var idx = Array.FindIndex(segs, s => s.Equals("download", StringComparison.OrdinalIgnoreCase));
            if (idx >= 0 && idx + 1 < segs.Length)
                return segs[idx + 1].TrimStart('v', 'V');
        }
        catch { }
        return "";
    }

    private static string Str(JsonElement el, string prop) =>
        el.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";

    // ── Progress State Helpers ──────────────────────────────────────────────

    private void ResetProgress(string state, string stage, string targetVersion, string pkgType, string assetName, string expectedSha)
    {
        lock (_stateLock)
        {
            _progress = new UpdateProgressSnapshot(
                State: state,
                Stage: stage,
                Percent: 0,
                BytesDownloaded: 0,
                BytesTotal: 0,
                TargetVersion: targetVersion,
                PackageType: pkgType,
                AssetName: assetName,
                ExpectedSha256: expectedSha,
                ActualSha256: "",
                ChecksumVerified: false,
                Error: null,
                UpdatedAt: DateTimeOffset.UtcNow,
                Logs: [$"[ota] {stage}"]
            );
        }
    }

    private void UpdateProgress(string state, string stage, int percent, long? downloaded = null, long? total = null)
    {
        lock (_stateLock)
        {
            var logs = new List<string>(_progress.Logs);
            if (logs.Count == 0 || !logs[^1].EndsWith(stage, StringComparison.Ordinal))
            {
                // Avoid spamming byte-level progress into the log list
                if (!stage.StartsWith("Downloading ", StringComparison.Ordinal) ||
                    logs.Count == 0 ||
                    !logs[^1].Contains("Downloading ", StringComparison.Ordinal))
                {
                    logs.Add($"[ota] {stage}");
                }
            }
            if (logs.Count > 40) logs.RemoveRange(0, logs.Count - 40);

            _progress = _progress with
            {
                State = state,
                Stage = stage,
                Percent = percent,
                BytesDownloaded = downloaded ?? _progress.BytesDownloaded,
                BytesTotal = total ?? _progress.BytesTotal,
                UpdatedAt = DateTimeOffset.UtcNow,
                Logs = logs
            };
        }
    }

    private void SetExpectedSha(string sha)
    {
        lock (_stateLock) { _progress = _progress with { ExpectedSha256 = sha, UpdatedAt = DateTimeOffset.UtcNow }; }
    }

    private void SetChecksumResult(string actualSha, bool verified)
    {
        lock (_stateLock)
        {
            _progress = _progress with
            {
                ActualSha256 = actualSha,
                ChecksumVerified = verified,
                UpdatedAt = DateTimeOffset.UtcNow
            };
        }
    }

    private void AppendLog(string message)
    {
        lock (_stateLock)
        {
            var logs = new List<string>(_progress.Logs) { $"[ota] {message}" };
            if (logs.Count > 40) logs.RemoveRange(0, logs.Count - 40);
            _progress = _progress with { Logs = logs, UpdatedAt = DateTimeOffset.UtcNow };
        }
    }

    private void FailProgress(string error)
    {
        lock (_stateLock)
        {
            var logs = new List<string>(_progress.Logs) { $"[ota] ERROR: {error}" };
            if (logs.Count > 40) logs.RemoveRange(0, logs.Count - 40);
            _progress = _progress with
            {
                State = "failed",
                Stage = "Update failed",
                Error = error,
                UpdatedAt = DateTimeOffset.UtcNow,
                Logs = logs
            };
        }
    }
}
