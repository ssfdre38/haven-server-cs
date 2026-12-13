using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.IdentityModel.Tokens;
using System.Collections.Concurrent;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text;
using System.IdentityModel.Tokens.Jwt;
using AshServer.Auth;
using AshServer.Data;
using AshServer.Models;
using AshServer.Service;

namespace AshServer.Controllers;

[ApiController]
public class MobilePairingController : ControllerBase
{
    private readonly Database _db;
    private readonly AuthService _auth;
    private readonly IConfiguration _config;
    private readonly MeshNetworkService _mesh;
    private readonly ILogger<MobilePairingController> _log;

    // Cache to hold pairing codes. Cleared after 5 minutes or upon consumption.
    private static readonly ConcurrentDictionary<string, MobilePairingSession> _pairingSessions = new();

    public MobilePairingController(Database db, AuthService auth, IConfiguration config, MeshNetworkService mesh, ILogger<MobilePairingController> log)
    {
        _db = db;
        _auth = auth;
        _config = config;
        _mesh = mesh;
        _log = log;
    }

    private int UserId => int.Parse(User.FindFirstValue(ClaimTypes.NameIdentifier)!);
    private string Username => User.FindFirstValue(ClaimTypes.Name) ?? "User";

    [HttpPost("api/auth/mobile/pair/initiate")]
    [Authorize]
    public async Task<IActionResult> InitiatePairing(CancellationToken ct)
    {
        // 1. Generate a user-friendly 6-character code
        var code = GeneratePairingCode();
        var expiresAt = DateTime.UtcNow.AddMinutes(5);

        // 2. Cache it in-memory
        var session = new MobilePairingSession(UserId, Username, expiresAt);
        _pairingSessions[code] = session;

        // Clean up any stale sessions
        foreach (var key in _pairingSessions.Keys)
        {
            if (_pairingSessions.TryGetValue(key, out var s) && s.ExpiresAt < DateTime.UtcNow)
            {
                _pairingSessions.TryRemove(key, out _);
            }
        }

        // 3. Resolve active IPv4 addresses, prioritizing active Mesh VPN (NetBird/Tailscale/ZeroTier/WireGuard) first
        var ips = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string? meshProvider = null;
        string? meshFqdn = null;

        try
        {
            var meshSnap = await _mesh.GetStatusAsync(ct);
            if (meshSnap.Active && !string.IsNullOrWhiteSpace(meshSnap.Ip))
            {
                meshProvider = meshSnap.Provider;
                meshFqdn = string.IsNullOrWhiteSpace(meshSnap.Fqdn) ? null : meshSnap.Fqdn;
                if (seen.Add(meshSnap.Ip)) ips.Add(meshSnap.Ip);

                foreach (var p in meshSnap.Providers.Where(p => p.Active && !string.IsNullOrWhiteSpace(p.Ip)))
                {
                    if (seen.Add(p.Ip)) ips.Add(p.Ip);
                }
            }
            else
            {
                var (fastMeshIp, fastProv) = MeshNetworkService.DiscoverPrimaryMeshIp(_config["MeshProvider"]);
                if (fastMeshIp != null && seen.Add(fastMeshIp.ToString()))
                {
                    meshProvider = fastProv;
                    ips.Add(fastMeshIp.ToString());
                }
            }
        }
        catch (Exception ex)
        {
            _log.LogDebug(ex, "Mesh status probe skipped during mobile pairing");
        }

        try
        {
            foreach (var ni in System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != System.Net.NetworkInformation.OperationalStatus.Up) continue;
                
                var ipProps = ni.GetIPProperties();
                foreach (var addr in ipProps.UnicastAddresses)
                {
                    if (addr.Address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork) // IPv4
                    {
                        var ipStr = addr.Address.ToString();
                        if (ipStr != "127.0.0.1" && ipStr != "0.0.0.0" && !ipStr.StartsWith("169.254."))
                        {
                            if (seen.Add(ipStr)) ips.Add(ipStr);
                        }
                    }
                }
            }
        }
        catch (Exception ex)
        {
            _log.LogError(ex, "Failed to retrieve network interfaces for mobile pairing");
        }

        var port = _config.GetValue("Port", 18799);

        // 4. Formulate the QR payload (backwards-compatible + mesh metadata)
        var qrPayload = new
        {
            ips = ips.ToArray(),
            port = port,
            code = code,
            username = Username,
            mesh_provider = meshProvider,
            mesh_fqdn = meshFqdn
        };

        return Ok(new
        {
            code = code,
            expires_at = expiresAt.ToString("o"),
            ips = ips,
            port = port,
            mesh_provider = meshProvider,
            mesh_fqdn = meshFqdn,
            qr_data = JsonSerializer.Serialize(qrPayload)
        });
    }

    [EnableRateLimiting("auth")]
    [HttpPost("api/auth/mobile/pair/confirm")]
    public async Task<IActionResult> ConfirmPairing([FromBody] JsonElement body)
    {
        static string? Str(JsonElement el, params string[] keys)
        {
            if (el.ValueKind != JsonValueKind.Object) return null;
            foreach (var k in keys)
                if (el.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.String)
                    return v.GetString();
            return null;
        }

        var rawCode = Str(body, "code", "Code");
        var deviceName = Str(body, "device_name", "deviceName", "DeviceName") ?? "Android Device";
        if (string.IsNullOrWhiteSpace(rawCode))
            return BadRequest(new { error = "Pairing code is required" });

        var code = rawCode.Trim().ToUpper();

        // 1. Consume code from store
        if (!_pairingSessions.TryRemove(code, out var session))
            return BadRequest(new { error = "Invalid or expired pairing code" });

        // 2. Validate expiration
        if (session.ExpiresAt < DateTime.UtcNow)
            return BadRequest(new { error = "Pairing code has expired" });

        // 3. Retrieve user profile
        var user = await _db.GetUserById(session.UserId);
        if (user == null)
            return NotFound(new { error = "User not found" });

        // 4. Issue a long-lived JWT token (365 days / 1 year)
        var token = GenerateLongLivedToken(user);
        
        _log.LogInformation("Successfully paired mobile device '{Device}' for user '{Username}' (ID: {UserId})", deviceName, user.Username, user.Id);

        return Ok(new
        {
            ok = true,
            token = token,
            device_name = deviceName,
            user = await _auth.ToInfoWithPerms(user)
        });
    }

    private static string GeneratePairingCode()
    {
        // Alphanumeric subset excluding confusing characters (I, O, 1, 0), generated via CSPRNG
        const string chars = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789";
        return string.Create(6, chars, static (span, alphabet) =>
        {
            for (int i = 0; i < span.Length; i++)
                span[i] = alphabet[RandomNumberGenerator.GetInt32(alphabet.Length)];
        });
    }

    private string GenerateLongLivedToken(User user)
    {
        var secret = _config["Jwt:Secret"] ?? throw new InvalidOperationException("Jwt:Secret not configured");
        var key = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(secret));
        var creds = new SigningCredentials(key, SecurityAlgorithms.HmacSha256);
        var tokenVersion = _db.GetUserTokenVersionSync(user.Id);
        var claims = new[]
        {
            new Claim(ClaimTypes.NameIdentifier, user.Id.ToString()),
            new Claim(ClaimTypes.Name, user.Username),
            new Claim("is_admin", user.IsAdmin ? "true" : "false"),
            new Claim("tv", tokenVersion.ToString()),
            new Claim("client_type", "mobile")
        };
        var token = new JwtSecurityToken(
            claims: claims,
            expires: DateTime.UtcNow.AddDays(365), // 1 year expiry
            signingCredentials: creds);
        return new JwtSecurityTokenHandler().WriteToken(token);
    }
}

public record MobilePairingSession(int UserId, string Username, DateTime ExpiresAt);
public record MobilePairConfirmRequest(string Code, string? DeviceName);
