using System.Text;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using ProgrammePulse.Models.Tenancy;
using ProgrammePulse.Services.ProgrammeAgent;
using ProgrammePulse.Services.Tenancy;

namespace ProgrammePulse.Controllers;

/// <summary>
/// Read-only Streamable HTTP Model Context Protocol (MCP) endpoint for
/// external LLM clients ("Master Programme Agent").
///
/// Authenticated exclusively via a tenant-scoped, revocable Bearer token
/// (<c>programme_agent:read</c> or <c>programme_agent:read_commercials</c>)
/// stored hashed server-side. Never establishes a StaffOps session and never
/// grants access to /staffops/* or /api/agent-activity/ingest.
/// </summary>
[ApiController]
[Route("api/programme-agent/mcp")]
public sealed class ProgrammeAgentMcpController(
    IProgrammeAgentMcpTokenService tokenService,
    IProgrammeAgentMcpHandler mcpHandler,
    IModuleSwitchRepository moduleSwitches) : ControllerBase
{
    public const long MaxRequestBytes = 256 * 1024;

    [HttpPost("")]
    [EnableRateLimiting("mcp")]
    [RequestSizeLimit(MaxRequestBytes)]
    [Consumes("application/json")]
    [Produces("application/json")]
    public async Task<IActionResult> Handle(CancellationToken cancellationToken = default)
    {
        var rawToken = ExtractBearerToken(Request.Headers.Authorization.ToString());
        var authenticated = await tokenService.AuthenticateReadTokenAsync(rawToken, cancellationToken);
        if (authenticated is null)
        {
            return Unauthorized(new { error = "A valid, active read-only MCP token is required." });
        }

        var enabledModules = await moduleSwitches.GetSwitchedOnAsync(authenticated.TenantId);
        if (!enabledModules.Contains(ProductModules.ProgrammeAgentMcp))
        {
            return NotFound(new { error = "The Programme agent (MCP) module is switched off for this organisation." });
        }

        using var reader = new StreamReader(Request.Body, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        var body = await reader.ReadToEndAsync(cancellationToken);

        var outcome = await mcpHandler.HandleAsync(body, authenticated, cancellationToken);
        if (outcome.IsNotification || outcome.ResponseJson is null)
        {
            return Accepted();
        }

        return Content(outcome.ResponseJson, "application/json", Encoding.UTF8);
    }

    private static string? ExtractBearerToken(string? headerValue)
    {
        if (string.IsNullOrWhiteSpace(headerValue)) return null;
        const string prefix = "Bearer ";
        return headerValue.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
            ? headerValue[prefix.Length..].Trim()
            : null;
    }
}
