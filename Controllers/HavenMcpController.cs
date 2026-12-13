using System;
using System.IO;
using System.Net;
using System.Security.Claims;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AshServer.Mcp;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;

namespace AshServer.Controllers;

/// <summary>
/// Streamable HTTP Model Context Protocol (MCP) Server endpoint (/mcp).
/// Accepts either:
///   1. Haven's ephemeral per-boot internal ACP loopback token (for resident agy acp workers), OR
///   2. A valid Haven JWT Bearer token (for external MCP clients such as Antigravity CLI/IDE or Cursor).
/// </summary>
[ApiController]
public sealed class HavenMcpController : ControllerBase
{
    private readonly HavenMcpServer _mcp;
    private readonly IConfiguration _config;

    public HavenMcpController(HavenMcpServer mcp, IConfiguration config)
    {
        _mcp = mcp;
        _config = config;
    }

    private bool TryAuthorize(out HavenMcpCallContext callContext)
    {
        callContext = new HavenMcpCallContext(0, false, false);
        var sessionId = Request.Headers["Mcp-Session-Id"].ToString();
        if (string.IsNullOrWhiteSpace(sessionId)) sessionId = null;

        // 1. Check per-worker scoped ACP loopback token (server-side bound UserId/IsAdmin — ignores spoofable headers)
        var authHeader = Request.Headers.Authorization.ToString();
        if (authHeader.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
        {
            var rawToken = authHeader["Bearer ".Length..].Trim();
            var remoteIp = HttpContext.Connection.RemoteIpAddress;
            var isLocalOrigin = remoteIp == null ||
                                IPAddress.IsLoopback(remoteIp) ||
                                (remoteIp.IsIPv4MappedToIPv6 && IPAddress.IsLoopback(remoteIp.MapToIPv4())) ||
                                (Program.StartupLocalIp != null && remoteIp.Equals(Program.StartupLocalIp));

            if (_mcp.TryValidateWorkerToken(rawToken, out var workerUid, out var workerIsAdmin))
            {
                if (!isLocalOrigin)
                    return false;

                callContext = new HavenMcpCallContext(workerUid, workerIsAdmin, IsInternalAcp: true, SessionId: sessionId);
                return true;
            }

            if (_mcp.VerifyInternalToken(rawToken))
            {
                if (!isLocalOrigin)
                    return false;

                // Legacy shared boot token never trusts X-Haven-Is-Admin / X-Haven-User-Id header elevation
                callContext = new HavenMcpCallContext(0, false, IsInternalAcp: true, SessionId: sessionId);
                return true;
            }
        }

        // 2. Check authenticated Haven JWT user (or RequireAuth=false local user)
        if (User?.Identity?.IsAuthenticated == true)
        {
            int.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier), out var uid);
            var isAdmin = string.Equals(User.FindFirstValue("is_admin"), "true", StringComparison.OrdinalIgnoreCase);
            callContext = new HavenMcpCallContext(uid, isAdmin, IsInternalAcp: false, SessionId: sessionId);
            return true;
        }

        if (!_config.GetValue("RequireAuth", true))
        {
            callContext = new HavenMcpCallContext(1, true, IsInternalAcp: false, SessionId: sessionId);
            return true;
        }

        return false;
    }

    [AllowAnonymous]
    [HttpPost("/mcp")]
    public async Task<IActionResult> PostMcp(CancellationToken ct)
    {
        if (!TryAuthorize(out var ctx))
            return Unauthorized(new { error = "Unauthorized: valid Haven JWT or internal ACP token required." });

        using var reader = new StreamReader(Request.Body, Encoding.UTF8);
        var rawBody = await reader.ReadToEndAsync(ct);

        var result = await _mcp.HandleJsonRpcAsync(rawBody, ctx, ct);

        if (!string.IsNullOrWhiteSpace(result.SessionId))
            Response.Headers["Mcp-Session-Id"] = result.SessionId;

        if (result.JsonBody == null)
            return StatusCode(result.StatusCode);

        return new ContentResult
        {
            StatusCode = result.StatusCode,
            ContentType = "application/json; charset=utf-8",
            Content = result.JsonBody
        };
    }

    [AllowAnonymous]
    [HttpGet("/mcp")]
    public IActionResult GetMcp()
    {
        Response.Headers["Allow"] = "POST, DELETE";
        return StatusCode(StatusCodes.Status405MethodNotAllowed, new
        {
            error = "Use POST /mcp with JSON-RPC 2.0 Streamable HTTP payloads."
        });
    }

    [AllowAnonymous]
    [HttpDelete("/mcp")]
    public IActionResult DeleteMcp()
    {
        if (!TryAuthorize(out _))
            return Unauthorized();
        return NoContent();
    }

    [Authorize]
    [HttpGet("/api/mcp-server/info")]
    public IActionResult GetMcpServerInfo()
    {
        return Ok(new
        {
            ok = true,
            url = $"{Program.StartupLocalBaseUrl}/mcp",
            server = _mcp.GetSummarySnapshot()
        });
    }
}
