using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace AshServer.Service;

public sealed record MeshPeerInfo(
    string Name,
    string Fqdn,
    string Ip,
    string? Ipv6,
    string Provider,
    string Status,
    string? ConnectionType,
    double? LatencyMs,
    bool? HavenServerOnline = null,
    bool? HavenLlmOnline = null,
    bool? HavenDiffusionOnline = null
);

public sealed record MeshProviderStatus(
    string Provider, // "netbird" | "tailscale" | "zerotier" | "wireguard"
    string DisplayName,
    bool Installed,
    bool Active,
    string Status,
    string Ip,
    string? Ipv6,
    string Fqdn,
    string DeviceName,
    string? ManagementUrl,
    string? Version,
    int PeersTotal,
    int PeersConnected,
    string? RelaysSummary,
    List<MeshPeerInfo> Peers
);

public sealed record VpnInterfaceInfo(
    string Name,
    string Provider,
    string Ip,
    string InterfaceDescription
);

public sealed record NetworkExposureSnapshot(
    bool PublicExposureDetected,
    string Status, // "private" | "suppressed" | "pending_restart" | "exposed_mesh_available" | "exposed_vpn_available" | "exposed_no_vpn"
    bool StartupBoundPublicly,
    string StartupBoundSummary,
    string ConfigHost,
    string ConfigBindInterface,
    bool ConfigMeshOnly,
    string ConfigPreferredProvider,
    bool ConfigIsPrivateBound,
    bool WarningSuppressed,
    List<string> PublicIps,
    bool MeshVpnActive,
    string ActiveMeshProvider,
    string ActiveMeshDisplayName,
    string ActiveMeshIp,
    string ActiveMeshFqdn,
    List<VpnInterfaceInfo> ActiveVpns,
    string Summary
);

public sealed record MeshNetworkSnapshot(
    bool Active,
    string Provider,
    string DisplayName,
    string Ip,
    string? Ipv6,
    string Tailnet, // FQDN / domain (backwards-compatible field name for existing UI/clients)
    string Fqdn,
    string DeviceName,
    string? ManagementUrl,
    string? Version,
    int Port,
    string AccessUrl,
    bool MeshOnly,
    string PreferredProvider,
    List<MeshProviderStatus> Providers,
    List<MeshPeerInfo> Peers
);

/// <summary>
/// Multi-Provider Mesh VPN Subsystem for haven-server-cs.
/// Auto-detects and inspects NetBird, Tailscale, ZeroTier, and WireGuard/generic mesh interfaces
/// across Windows, Linux, and macOS — exposing peers, management telemetry, Mesh-Only binding,
/// mobile QR prioritization, and 1-click Haven peer service discovery.
/// </summary>
public sealed class MeshNetworkService
{
    private readonly IConfiguration _config;
    private readonly ILogger<MeshNetworkService> _log;
    private readonly HttpClient _http;

    public MeshNetworkService(IConfiguration config, ILogger<MeshNetworkService> log, IHttpClientFactory httpFactory)
    {
        _config = config;
        _log = log;
        _http = httpFactory.CreateClient("mesh");
        _http.Timeout = TimeSpan.FromMilliseconds(950);
    }

    public async Task<MeshNetworkSnapshot> GetStatusAsync(CancellationToken ct = default)
    {
        var nbTask = ProbeNetBirdAsync(ct);
        var tsTask = ProbeTailscaleAsync(ct);
        var ztTask = ProbeZeroTierAsync(ct);
        var wgTask = ProbeWireGuardAsync(ct);

        await Task.WhenAll(nbTask, tsTask, ztTask, wgTask);

        var providers = new List<MeshProviderStatus>
        {
            nbTask.Result,
            tsTask.Result,
            ztTask.Result,
            wgTask.Result
        };

        var preferred = (_config["MeshProvider"] ?? "auto").Trim().ToLowerInvariant();
        var meshOnly = _config.GetValue("MeshOnly", false) || _config.GetValue("TailscaleOnly", false);
        var port = _config.GetValue("Port", 18799);

        MeshProviderStatus? primary = null;
        if (preferred != "auto" && !string.IsNullOrWhiteSpace(preferred))
        {
            primary = providers.FirstOrDefault(p => p.Provider.Equals(preferred, StringComparison.OrdinalIgnoreCase) && p.Active);
        }
        primary ??= providers.FirstOrDefault(p => p.Active);

        // Deduplicate peers across providers by IP
        var allPeers = new List<MeshPeerInfo>();
        var seenPeerIps = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in providers.Where(x => x.Active))
        {
            foreach (var peer in p.Peers)
            {
                if (!string.IsNullOrWhiteSpace(peer.Ip) && seenPeerIps.Add(peer.Ip))
                    allPeers.Add(peer);
            }
        }

        if (primary != null)
        {
            var accessHost = !string.IsNullOrWhiteSpace(primary.Fqdn) ? primary.Fqdn : primary.Ip;
            return new MeshNetworkSnapshot(
                Active: true,
                Provider: primary.Provider,
                DisplayName: primary.DisplayName,
                Ip: primary.Ip,
                Ipv6: primary.Ipv6,
                Tailnet: !string.IsNullOrWhiteSpace(primary.Fqdn) ? primary.Fqdn : (primary.ManagementUrl ?? ""),
                Fqdn: primary.Fqdn,
                DeviceName: primary.DeviceName,
                ManagementUrl: primary.ManagementUrl,
                Version: primary.Version,
                Port: port,
                AccessUrl: string.IsNullOrWhiteSpace(accessHost) ? "" : $"http://{accessHost}:{port}",
                MeshOnly: meshOnly,
                PreferredProvider: preferred,
                Providers: providers,
                Peers: allPeers
            );
        }

        return new MeshNetworkSnapshot(
            Active: false,
            Provider: "none",
            DisplayName: "None",
            Ip: "",
            Ipv6: null,
            Tailnet: "",
            Fqdn: "",
            DeviceName: Environment.MachineName,
            ManagementUrl: null,
            Version: null,
            Port: port,
            AccessUrl: "",
            MeshOnly: meshOnly,
            PreferredProvider: preferred,
            Providers: providers,
            Peers: []
        );
    }

    /// <summary>
    /// Probes every discovered peer IP across the active mesh for live Haven services
    /// (haven-server-cs :18799, haven-cpp :11436, haven-diffusion :1235) in parallel.
    /// </summary>
    public async Task<List<MeshPeerInfo>> ScanPeersForHavenServicesAsync(CancellationToken ct = default)
    {
        var snap = await GetStatusAsync(ct);
        if (snap.Peers.Count == 0) return [];

        var port = _config.GetValue("Port", 18799);
        var tasks = snap.Peers.Take(32).Select(async peer =>
        {
            if (string.IsNullOrWhiteSpace(peer.Ip)) return peer;

            var srvTask = QuickHttpAliveAsync($"http://{peer.Ip}:{port}/health", ct);
            var llmTask = QuickHttpAliveAsync($"http://{peer.Ip}:11436/v1/models", ct);
            var diffTask = QuickHttpAliveAsync($"http://{peer.Ip}:1235/health", ct);
            await Task.WhenAll(srvTask, llmTask, diffTask);

            return peer with
            {
                HavenServerOnline = srvTask.Result,
                HavenLlmOnline = llmTask.Result,
                HavenDiffusionOnline = diffTask.Result
            };
        });

        var results = await Task.WhenAll(tasks);
        return results
            .OrderByDescending(p => (p.HavenServerOnline == true ? 4 : 0) + (p.HavenLlmOnline == true ? 2 : 0) + (p.HavenDiffusionOnline == true ? 1 : 0))
            .ThenBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private async Task<bool> QuickHttpAliveAsync(string url, CancellationToken ct)
    {
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromMilliseconds(900));
            using var resp = await _http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cts.Token);
            return resp.IsSuccessStatusCode;
        }
        catch
        {
            return false;
        }
    }

    // ── Provider Probes ─────────────────────────────────────────────────────

    private async Task<MeshProviderStatus> ProbeNetBirdAsync(CancellationToken ct)
    {
        var bin = FindBinary(
            RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ? ["netbird.exe"] : ["netbird"],
            RuntimeInformation.IsOSPlatform(OSPlatform.Windows)
                ? [@"C:\Program Files\Netbird\netbird.exe", @"C:\Program Files\NetBird\netbird.exe"]
                : ["/usr/bin/netbird", "/usr/local/bin/netbird", "/opt/homebrew/bin/netbird"]);

        if (bin == null)
            return EmptyProvider("netbird", "NetBird", installed: false);

        var (ok, stdout, _) = await RunCliAsync(bin, "status --json", 4000, ct);
        if (!ok || string.IsNullOrWhiteSpace(stdout))
            return EmptyProvider("netbird", "NetBird", installed: true, status: "Offline");

        try
        {
            using var doc = JsonDocument.Parse(stdout);
            var root = doc.RootElement;

            var daemonStatus = Str(root, "daemonStatus");
            var ipRaw = Str(root, "netbirdIp");
            var ip = StripCidr(ipRaw);
            var ipv6 = StripCidr(Str(root, "netbirdIpv6"));
            var fqdn = Str(root, "fqdn").TrimEnd('.');
            var ver = Str(root, "daemonVersion");
            if (string.IsNullOrWhiteSpace(ver)) ver = Str(root, "cliVersion");

            string? mgmtUrl = null;
            bool mgmtConnected = false;
            if (root.TryGetProperty("management", out var mgmt) && mgmt.ValueKind == JsonValueKind.Object)
            {
                mgmtUrl = Str(mgmt, "url");
                mgmtConnected = mgmt.TryGetProperty("connected", out var mc) && mc.ValueKind == JsonValueKind.True;
            }

            string? relaySummary = null;
            if (root.TryGetProperty("relays", out var rel) && rel.ValueKind == JsonValueKind.Object)
            {
                var avail = rel.TryGetProperty("available", out var a) && a.TryGetInt32(out var av) ? av : 0;
                var tot = rel.TryGetProperty("total", out var t) && t.TryGetInt32(out var tv) ? tv : 0;
                if (tot > 0) relaySummary = $"{avail}/{tot} relays available";
            }

            var peers = new List<MeshPeerInfo>();
            int peersTotal = 0, peersConnected = 0;
            if (root.TryGetProperty("peers", out var peersObj) && peersObj.ValueKind == JsonValueKind.Object)
            {
                peersTotal = peersObj.TryGetProperty("total", out var pt) && pt.TryGetInt32(out var ptv) ? ptv : 0;
                peersConnected = peersObj.TryGetProperty("connected", out var pc) && pc.TryGetInt32(out var pcv) ? pcv : 0;
                if (peersObj.TryGetProperty("details", out var details) && details.ValueKind == JsonValueKind.Array)
                {
                    foreach (var d in details.EnumerateArray())
                    {
                        var pFqdn = Str(d, "fqdn").TrimEnd('.');
                        var pIp = StripCidr(Str(d, "netbirdIp"));
                        var pIpv6 = StripCidr(Str(d, "netbirdIpv6"));
                        var pStatus = Str(d, "status");
                        var pConn = Str(d, "connectionType");
                        double? latencyMs = null;
                        if (d.TryGetProperty("latency", out var latEl) && latEl.TryGetInt64(out var latNs) && latNs > 0)
                            latencyMs = Math.Round(latNs / 1_000_000.0, 1);

                        var shortName = !string.IsNullOrWhiteSpace(pFqdn) ? pFqdn.Split('.')[0] : pIp;
                        if (!string.IsNullOrWhiteSpace(pIp))
                        {
                            peers.Add(new MeshPeerInfo(
                                Name: shortName,
                                Fqdn: pFqdn,
                                Ip: pIp,
                                Ipv6: string.IsNullOrWhiteSpace(pIpv6) ? null : pIpv6,
                                Provider: "netbird",
                                Status: string.IsNullOrWhiteSpace(pStatus) ? "Idle" : pStatus,
                                ConnectionType: pConn == "-" ? null : pConn,
                                LatencyMs: latencyMs));
                        }
                    }
                }
            }

            var active = !string.IsNullOrWhiteSpace(ip) &&
                         (daemonStatus.Equals("Connected", StringComparison.OrdinalIgnoreCase) || mgmtConnected);
            var devName = !string.IsNullOrWhiteSpace(fqdn) ? fqdn.Split('.')[0] : Environment.MachineName;

            return new MeshProviderStatus(
                Provider: "netbird",
                DisplayName: "NetBird",
                Installed: true,
                Active: active,
                Status: string.IsNullOrWhiteSpace(daemonStatus) ? (active ? "Connected" : "Disconnected") : daemonStatus,
                Ip: ip,
                Ipv6: string.IsNullOrWhiteSpace(ipv6) ? null : ipv6,
                Fqdn: fqdn,
                DeviceName: devName,
                ManagementUrl: mgmtUrl,
                Version: ver,
                PeersTotal: peersTotal,
                PeersConnected: peersConnected,
                RelaysSummary: relaySummary,
                Peers: peers);
        }
        catch (Exception ex)
        {
            _log.LogDebug(ex, "[mesh] Failed parsing netbird status --json");
            return EmptyProvider("netbird", "NetBird", installed: true, status: "Error");
        }
    }

    private async Task<MeshProviderStatus> ProbeTailscaleAsync(CancellationToken ct)
    {
        var bin = FindBinary(
            RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ? ["tailscale.exe"] : ["tailscale"],
            RuntimeInformation.IsOSPlatform(OSPlatform.Windows)
                ? [@"C:\Program Files\Tailscale\tailscale.exe", @"C:\Program Files (x86)\Tailscale\tailscale.exe"]
                : ["/usr/bin/tailscale", "/usr/local/bin/tailscale", "/Applications/Tailscale.app/Contents/MacOS/Tailscale"]);

        if (bin == null)
            return EmptyProvider("tailscale", "Tailscale", installed: false);

        var (ok, stdout, _) = await RunCliAsync(bin, "status --json", 4000, ct);
        if (!ok || string.IsNullOrWhiteSpace(stdout))
            return EmptyProvider("tailscale", "Tailscale", installed: true, status: "Offline");

        try
        {
            using var doc = JsonDocument.Parse(stdout);
            var root = doc.RootElement;
            var backendState = Str(root, "BackendState");
            var ver = Str(root, "Version");

            string ip = "";
            string? ipv6 = null;
            string fqdn = "";
            string hostName = Environment.MachineName;

            if (root.TryGetProperty("Self", out var self) && self.ValueKind == JsonValueKind.Object)
            {
                fqdn = Str(self, "DNSName").TrimEnd('.');
                var hn = Str(self, "HostName");
                if (!string.IsNullOrWhiteSpace(hn)) hostName = hn;
                if (self.TryGetProperty("TailscaleIPs", out var ips) && ips.ValueKind == JsonValueKind.Array)
                {
                    foreach (var el in ips.EnumerateArray())
                    {
                        var val = el.GetString() ?? "";
                        if (val.Contains('.') && string.IsNullOrEmpty(ip)) ip = val;
                        else if (val.Contains(':') && ipv6 == null) ipv6 = val;
                    }
                }
            }

            string? tailnetName = null;
            if (root.TryGetProperty("CurrentTailnet", out var tn) && tn.ValueKind == JsonValueKind.Object)
                tailnetName = Str(tn, "Name");

            var peers = new List<MeshPeerInfo>();
            int onlineCount = 0;
            if (root.TryGetProperty("Peer", out var peerMap) && peerMap.ValueKind == JsonValueKind.Object)
            {
                foreach (var prop in peerMap.EnumerateObject())
                {
                    var p = prop.Value;
                    var pFqdn = Str(p, "DNSName").TrimEnd('.');
                    var pName = Str(p, "HostName");
                    var online = p.TryGetProperty("Online", out var onEl) && onEl.ValueKind == JsonValueKind.True;
                    if (online) onlineCount++;

                    string pIp = "";
                    string? pIpv6 = null;
                    if (p.TryGetProperty("TailscaleIPs", out var pips) && pips.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var el in pips.EnumerateArray())
                        {
                            var val = el.GetString() ?? "";
                            if (val.Contains('.') && string.IsNullOrEmpty(pIp)) pIp = val;
                            else if (val.Contains(':') && pIpv6 == null) pIpv6 = val;
                        }
                    }

                    if (!string.IsNullOrWhiteSpace(pIp))
                    {
                        peers.Add(new MeshPeerInfo(
                            Name: string.IsNullOrWhiteSpace(pName) ? pIp : pName,
                            Fqdn: pFqdn,
                            Ip: pIp,
                            Ipv6: pIpv6,
                            Provider: "tailscale",
                            Status: online ? "Connected" : "Idle",
                            ConnectionType: Str(p, "OS"),
                            LatencyMs: null));
                    }
                }
            }

            var active = !string.IsNullOrWhiteSpace(ip) && backendState.Equals("Running", StringComparison.OrdinalIgnoreCase);

            return new MeshProviderStatus(
                Provider: "tailscale",
                DisplayName: "Tailscale",
                Installed: true,
                Active: active,
                Status: string.IsNullOrWhiteSpace(backendState) ? (active ? "Running" : "Stopped") : backendState,
                Ip: ip,
                Ipv6: ipv6,
                Fqdn: fqdn,
                DeviceName: hostName,
                ManagementUrl: tailnetName,
                Version: ver,
                PeersTotal: peers.Count,
                PeersConnected: onlineCount,
                RelaysSummary: null,
                Peers: peers);
        }
        catch
        {
            return EmptyProvider("tailscale", "Tailscale", installed: true, status: "Error");
        }
    }

    private async Task<MeshProviderStatus> ProbeZeroTierAsync(CancellationToken ct)
    {
        var bin = FindBinary(
            RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ? ["zerotier-cli.bat", "zerotier-cli.exe"] : ["zerotier-cli"],
            RuntimeInformation.IsOSPlatform(OSPlatform.Windows)
                ? [@"C:\ProgramData\ZeroTier\One\zerotier-cli.bat"]
                : ["/usr/sbin/zerotier-cli", "/usr/bin/zerotier-cli", "/usr/local/bin/zerotier-cli"]);

        if (bin == null)
            return EmptyProvider("zerotier", "ZeroTier", installed: false);

        var (ok, stdout, _) = await RunCliAsync(bin, "-j listnetworks", 3500, ct);
        if (!ok || string.IsNullOrWhiteSpace(stdout))
            return EmptyProvider("zerotier", "ZeroTier", installed: true, status: "Offline");

        try
        {
            using var doc = JsonDocument.Parse(stdout);
            if (doc.RootElement.ValueKind != JsonValueKind.Array)
                return EmptyProvider("zerotier", "ZeroTier", installed: true, status: "No Networks");

            foreach (var net in doc.RootElement.EnumerateArray())
            {
                var status = Str(net, "status");
                var name = Str(net, "name");
                var nwid = Str(net, "nwid");
                if (net.TryGetProperty("assignedAddresses", out var addrs) && addrs.ValueKind == JsonValueKind.Array)
                {
                    foreach (var a in addrs.EnumerateArray())
                    {
                        var ip = StripCidr(a.GetString() ?? "");
                        if (ip.Contains('.'))
                        {
                            return new MeshProviderStatus(
                                Provider: "zerotier",
                                DisplayName: "ZeroTier",
                                Installed: true,
                                Active: status.Equals("OK", StringComparison.OrdinalIgnoreCase),
                                Status: string.IsNullOrWhiteSpace(status) ? "OK" : status,
                                Ip: ip,
                                Ipv6: null,
                                Fqdn: string.IsNullOrWhiteSpace(name) ? nwid : name,
                                DeviceName: Environment.MachineName,
                                ManagementUrl: string.IsNullOrWhiteSpace(nwid) ? null : $"nwid:{nwid}",
                                Version: null,
                                PeersTotal: 0,
                                PeersConnected: 0,
                                RelaysSummary: null,
                                Peers: []);
                        }
                    }
                }
            }
            return EmptyProvider("zerotier", "ZeroTier", installed: true, status: "Not Joined");
        }
        catch
        {
            return EmptyProvider("zerotier", "ZeroTier", installed: true, status: "Error");
        }
    }

    private Task<MeshProviderStatus> ProbeWireGuardAsync(CancellationToken ct)
    {
        var wgBin = FindBinary(
            RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ? ["wg.exe"] : ["wg"],
            RuntimeInformation.IsOSPlatform(OSPlatform.Windows)
                ? [@"C:\Program Files\WireGuard\wg.exe"]
                : ["/usr/bin/wg", "/usr/local/bin/wg"]);

        try
        {
            foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up) continue;
                var n = (ni.Name + " " + ni.Description).ToLowerInvariant();
                // Skip interfaces already owned by NetBird / Tailscale / ZeroTier
                if (n.Contains("netbird") || n.Contains("wt0") || n.Contains("tailscale") || n.Contains("zerotier"))
                    continue;

                if (n.Contains("wireguard") || n.StartsWith("wg") || n.Contains("nebula"))
                {
                    foreach (var addr in ni.GetIPProperties().UnicastAddresses)
                    {
                        if (addr.Address.AddressFamily == AddressFamily.InterNetwork)
                        {
                            var ip = addr.Address.ToString();
                            if (!ip.StartsWith("127.") && !ip.StartsWith("169.254."))
                            {
                                return Task.FromResult(new MeshProviderStatus(
                                    Provider: "wireguard",
                                    DisplayName: "WireGuard / Tunnel",
                                    Installed: true,
                                    Active: true,
                                    Status: "Connected",
                                    Ip: ip,
                                    Ipv6: null,
                                    Fqdn: ni.Name,
                                    DeviceName: Environment.MachineName,
                                    ManagementUrl: ni.Description,
                                    Version: null,
                                    PeersTotal: 0,
                                    PeersConnected: 0,
                                    RelaysSummary: null,
                                    Peers: []));
                            }
                        }
                    }
                }
            }
        }
        catch { }

        return Task.FromResult(EmptyProvider("wireguard", "WireGuard / Tunnel", installed: wgBin != null));
    }

    // ── Static IP Discovery for Startup Kestrel Binding & Mobile QR ─────────

    /// <summary>
    /// Fast synchronous mesh IPv4 discovery for Kestrel startup binding (supports NetBird,
    /// Tailscale, ZeroTier, WireGuard, and RFC 6598 CGNAT 100.64.0.0/10 interfaces).
    /// </summary>
    public static (IPAddress? Ip, string Provider) DiscoverPrimaryMeshIp(string? preferredProvider = null)
    {
        var pref = (preferredProvider ?? "auto").Trim().ToLowerInvariant();
        var candidates = new List<(IPAddress Ip, string Provider, int Priority)>();

        try
        {
            foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up) continue;
                var tag = (ni.Name + " " + ni.Description).ToLowerInvariant();

                foreach (var addr in ni.GetIPProperties().UnicastAddresses)
                {
                    if (addr.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                    var b = addr.Address.GetAddressBytes();
                    if (b[0] == 127 || (b[0] == 169 && b[1] == 254)) continue;

                    bool isCgnat = b[0] == 100 && b[1] >= 64 && b[1] <= 127;

                    if (tag.Contains("netbird") || tag.StartsWith("wt0"))
                        candidates.Add((addr.Address, "netbird", 100));
                    else if (tag.Contains("tailscale"))
                        candidates.Add((addr.Address, "tailscale", 95));
                    else if (tag.Contains("zerotier") || tag.StartsWith("zt"))
                        candidates.Add((addr.Address, "zerotier", 90));
                    else if (tag.Contains("wireguard") || tag.StartsWith("wg") || tag.Contains("nebula"))
                        candidates.Add((addr.Address, "wireguard", 85));
                    else if (isCgnat)
                        candidates.Add((addr.Address, "mesh", 80));
                }
            }
        }
        catch { }

        if (candidates.Count == 0) return (null, "none");

        if (pref != "auto" && !string.IsNullOrWhiteSpace(pref))
        {
            var exact = candidates.FirstOrDefault(c => c.Provider.Equals(pref, StringComparison.OrdinalIgnoreCase));
            if (exact.Ip != null) return (exact.Ip, exact.Provider);
        }

        var best = candidates.OrderByDescending(c => c.Priority).First();
        return (best.Ip, best.Provider);
    }

    /// <summary>
    /// Detects all currently UP Mesh VPN and generic VPN tunnel interfaces on the host
    /// (NetBird, Tailscale, ZeroTier, WireGuard, Nebula, OpenVPN, WinTun, Proton, Mullvad, Nord, etc.).
    /// </summary>
    public static List<VpnInterfaceInfo> DiscoverActiveVpns()
    {
        var list = new List<VpnInterfaceInfo>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        try
        {
            foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up) continue;
                if (ni.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;

                var tag = (ni.Name + " " + ni.Description).ToLowerInvariant();
                // Skip container/hypervisor bridges (not VPNs)
                if (tag.Contains("hyper-v") || tag.Contains("vethernet") || tag.Contains("docker") ||
                    tag.Contains("virtualbox") || tag.Contains("vmware") || tag.Contains("wsl"))
                    continue;

                string? provider = null;
                if (tag.Contains("netbird") || tag.StartsWith("wt0")) provider = "NetBird";
                else if (tag.Contains("tailscale") || tag.StartsWith("ts0")) provider = "Tailscale";
                else if (tag.Contains("zerotier") || tag.StartsWith("zt")) provider = "ZeroTier";
                else if (tag.Contains("wireguard") || tag.StartsWith("wg") || tag.Contains("nebula")) provider = "WireGuard";
                else if (tag.Contains("openvpn") || tag.Contains("tap-windows")) provider = "OpenVPN";
                else if (tag.Contains("proton")) provider = "Proton VPN";
                else if (tag.Contains("mullvad")) provider = "Mullvad VPN";
                else if (tag.Contains("nord")) provider = "NordVPN";
                else if (tag.Contains("expressvpn")) provider = "ExpressVPN";
                else if (tag.Contains("forti") || tag.Contains("anyconnect") || tag.Contains("softether") ||
                         tag.Contains("wintun") || tag.Contains("vpn") ||
                         ni.NetworkInterfaceType == NetworkInterfaceType.Tunnel ||
                         ni.NetworkInterfaceType == NetworkInterfaceType.Ppp)
                {
                    provider = "VPN Tunnel";
                }

                foreach (var addr in ni.GetIPProperties().UnicastAddresses)
                {
                    if (addr.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                    var b = addr.Address.GetAddressBytes();
                    if (b[0] == 127 || (b[0] == 169 && b[1] == 254)) continue;

                    bool isCgnat = b[0] == 100 && b[1] >= 64 && b[1] <= 127;
                    var resolvedProv = provider ?? (isCgnat ? "Mesh CGNAT" : null);
                    if (resolvedProv == null) continue;

                    var ipStr = addr.Address.ToString();
                    if (seen.Add($"{resolvedProv}:{ipStr}"))
                        list.Add(new VpnInterfaceInfo(ni.Name, resolvedProv, ipStr, ni.Description));
                }
            }
        }
        catch { }

        return list;
    }

    public static List<string> DiscoverPublicIps()
    {
        var pub = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        try
        {
            foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up) continue;
                if (ni.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;

                foreach (var addr in ni.GetIPProperties().UnicastAddresses)
                {
                    var ip = addr.Address;
                    if (ip.IsIPv6LinkLocal || IPAddress.IsLoopback(ip)) continue;
                    if (!AshServer.Program.IsPrivateIp(ip))
                    {
                        var s = ip.ToString();
                        if (seen.Add(s)) pub.Add(s);
                    }
                }
            }
        }
        catch { }

        return pub;
    }

    /// <summary>
    /// Evaluates real-time network exposure by combining:
    /// 1) What Kestrel actually bound at startup,
    /// 2) Live config.json policy (Host, BindInterface, MeshOnly, TailscaleOnly, SuppressPublicExposureWarning),
    /// 3) Live active Mesh VPNs (NetBird/Tailscale/ZeroTier/WireGuard) & standard VPN adapters on the host.
    /// </summary>
    public async Task<NetworkExposureSnapshot> EvaluateNetworkExposureAsync(CancellationToken ct = default)
    {
        // Read live config.json directly so changes made in Admin UI reflect immediately (even before restart)
        string cfgHost = _config["Host"]?.Trim() ?? "0.0.0.0";
        string cfgBindIf = _config["BindInterface"]?.Trim() ?? "";
        bool cfgMeshOnly = _config.GetValue("MeshOnly", false) || _config.GetValue("TailscaleOnly", false);
        string cfgPref = (_config["MeshProvider"] ?? "auto").Trim().ToLowerInvariant();
        bool suppressed = _config.GetValue("SuppressPublicExposureWarning", false);

        try
        {
            var cfgPath = Path.Combine(AppContext.BaseDirectory, "config.json");
            if (File.Exists(cfgPath))
            {
                using var doc = JsonDocument.Parse(await File.ReadAllTextAsync(cfgPath, ct));
                var r = doc.RootElement;
                if (r.TryGetProperty("Host", out var h) && h.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(h.GetString()))
                    cfgHost = h.GetString()!.Trim();
                if (r.TryGetProperty("BindInterface", out var bi) && bi.ValueKind == JsonValueKind.String)
                    cfgBindIf = bi.GetString()!.Trim();
                if (r.TryGetProperty("MeshOnly", out var mo) && (mo.ValueKind == JsonValueKind.True || mo.ValueKind == JsonValueKind.False))
                    cfgMeshOnly = mo.GetBoolean();
                else if (r.TryGetProperty("TailscaleOnly", out var to) && (to.ValueKind == JsonValueKind.True || to.ValueKind == JsonValueKind.False))
                    cfgMeshOnly = to.GetBoolean();
                if (r.TryGetProperty("MeshProvider", out var mp) && mp.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(mp.GetString()))
                    cfgPref = mp.GetString()!.Trim().ToLowerInvariant();
                if (r.TryGetProperty("SuppressPublicExposureWarning", out var sup) && (sup.ValueKind == JsonValueKind.True || sup.ValueKind == JsonValueKind.False))
                    suppressed = sup.GetBoolean();
            }
        }
        catch { }

        bool configIsPrivate = cfgMeshOnly;
        if (!configIsPrivate && !string.IsNullOrWhiteSpace(cfgBindIf))
        {
            var ifIp = AshServer.Program.DiscoverInterfaceIp(cfgBindIf);
            if (ifIp == null || AshServer.Program.IsPrivateIp(ifIp))
                configIsPrivate = true;
        }
        if (!configIsPrivate)
        {
            if (cfgHost.Equals("localhost", StringComparison.OrdinalIgnoreCase) || cfgHost == "127.0.0.1" || cfgHost == "::1")
                configIsPrivate = true;
            else if (IPAddress.TryParse(cfgHost, out var parsedHost) && AshServer.Program.IsPrivateIp(parsedHost))
                configIsPrivate = true;
        }

        var publicIps = DiscoverPublicIps();
        var vpns = DiscoverActiveVpns();
        var meshSnap = await GetStatusAsync(ct);

        var activeMeshProv = meshSnap.Active ? meshSnap.Provider : "";
        var activeMeshName = meshSnap.Active ? meshSnap.DisplayName : (vpns.FirstOrDefault()?.Provider ?? "");
        var activeMeshIp = meshSnap.Active ? meshSnap.Ip : (vpns.FirstOrDefault()?.Ip ?? "");
        var activeMeshFqdn = meshSnap.Active ? meshSnap.Fqdn : "";
        bool anyMeshOrVpn = meshSnap.Active || vpns.Count > 0;

        bool startupPublic = AshServer.Program.StartupBoundPublicly && publicIps.Count > 0;
        var startupSummary = AshServer.Program.StartupBoundSummary;

        string status;
        bool exposed;
        string summary;

        if (!startupPublic)
        {
            status = "private";
            exposed = false;
            summary = $"Bound privately ({startupSummary}).";
        }
        else if (suppressed)
        {
            status = "suppressed";
            exposed = false;
            summary = "Public exposure warning dismissed by administrator.";
        }
        else if (configIsPrivate)
        {
            status = "pending_restart";
            exposed = true;
            var targetDesc = cfgMeshOnly
                ? $"Mesh-Only Lock ({(string.IsNullOrEmpty(activeMeshName) ? cfgPref : activeMeshName)})"
                : (!string.IsNullOrWhiteSpace(cfgBindIf) ? $"BindInterface '{cfgBindIf}'" : $"Host '{cfgHost}'");
            summary = $"{targetDesc} is saved in config.json, but the running server is still bound to {startupSummary}. Restart Haven Server CS to apply.";
        }
        else if (meshSnap.Active)
        {
            status = "exposed_mesh_available";
            exposed = true;
            summary = $"{meshSnap.DisplayName} ({meshSnap.Ip}) is active on this host, but config.json still binds Host '{cfgHost}' across all interfaces (including public IP {publicIps[0]}).";
        }
        else if (vpns.Count > 0)
        {
            status = "exposed_vpn_available";
            exposed = true;
            summary = $"{vpns[0].Provider} ({vpns[0].Ip}) is active on this host, but config.json still binds Host '{cfgHost}' across all interfaces (including public IP {publicIps[0]}).";
        }
        else
        {
            status = "exposed_no_vpn";
            exposed = true;
            summary = $"Listening on {startupSummary} with public IP {publicIps[0]} and no active Mesh/VPN detected.";
        }

        return new NetworkExposureSnapshot(
            PublicExposureDetected: exposed,
            Status: status,
            StartupBoundPublicly: startupPublic,
            StartupBoundSummary: startupSummary,
            ConfigHost: cfgHost,
            ConfigBindInterface: cfgBindIf,
            ConfigMeshOnly: cfgMeshOnly,
            ConfigPreferredProvider: cfgPref,
            ConfigIsPrivateBound: configIsPrivate,
            WarningSuppressed: suppressed,
            PublicIps: publicIps,
            MeshVpnActive: anyMeshOrVpn,
            ActiveMeshProvider: activeMeshProv,
            ActiveMeshDisplayName: activeMeshName,
            ActiveMeshIp: activeMeshIp,
            ActiveMeshFqdn: activeMeshFqdn,
            ActiveVpns: vpns,
            Summary: summary
        );
    }

    // ── Helpers ─────────────────────────────────────────────────────────────

    private static MeshProviderStatus EmptyProvider(string id, string displayName, bool installed, string status = "Not Installed") => new(
        Provider: id,
        DisplayName: displayName,
        Installed: installed,
        Active: false,
        Status: installed ? status : "Not Installed",
        Ip: "",
        Ipv6: null,
        Fqdn: "",
        DeviceName: Environment.MachineName,
        ManagementUrl: null,
        Version: null,
        PeersTotal: 0,
        PeersConnected: 0,
        RelaysSummary: null,
        Peers: []);

    private static string Str(JsonElement el, string prop) =>
        el.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";

    private static string StripCidr(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";
        var slash = raw.IndexOf('/');
        return (slash > 0 ? raw[..slash] : raw).Trim();
    }

    private static string? FindBinary(string[] names, string[] fallbackPaths)
    {
        var pathEnv = Environment.GetEnvironmentVariable("PATH") ?? "";
        foreach (var dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            foreach (var name in names)
            {
                try
                {
                    var full = Path.Combine(dir, name);
                    if (File.Exists(full)) return Path.GetFullPath(full);
                }
                catch { }
            }
        }
        foreach (var path in fallbackPaths)
        {
            try { if (File.Exists(path)) return Path.GetFullPath(path); }
            catch { }
        }
        return null;
    }

    private static async Task<(bool Ok, string Stdout, string Stderr)> RunCliAsync(string fileName, string args, int timeoutMs, CancellationToken ct)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = fileName,
                Arguments = args,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8
            };
            using var proc = Process.Start(psi);
            if (proc == null) return (false, "", "spawn failed");

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(timeoutMs);

            try
            {
                var outTask = proc.StandardOutput.ReadToEndAsync(cts.Token);
                var errTask = proc.StandardError.ReadToEndAsync(cts.Token);
                await proc.WaitForExitAsync(cts.Token);
                return (proc.ExitCode == 0, await outTask, await errTask);
            }
            catch
            {
                try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
                throw;
            }
        }
        catch (Exception ex)
        {
            return (false, "", ex.Message);
        }
    }
}
