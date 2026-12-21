using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using ProgrammePulse.Models.AgentActivity;
using ProgrammePulse.Models.Tenancy;
using ProgrammePulse.Services.AgentActivity;
using ProgrammePulse.Services.Tenancy;

namespace ProgrammePulse.Controllers;

/// <summary>
/// Write-only ingest endpoint for local collector scripts.
///
/// Authenticated exclusively via a tenant-scoped, revocable Bearer token
/// (<c>agent_activity:write</c>) stored hashed server-side. Vendor Admin API
/// keys are never accepted, stored, or processed by AssayerHQ. This endpoint
/// never grants read or Admin access to any other route.
/// </summary>
[ApiController]
[Route("api/agent-activity/ingest")]
public sealed class AgentActivityIngestController(
    IAgentActivityIngestTokenService tokenService,
    IAgentActivityIngestService ingestService,
    IModuleSwitchRepository moduleSwitches) : ControllerBase
{
    public const long MaxIngestBytes = 2 * 1024 * 1024;

    [HttpPost("")]
    [EnableRateLimiting("ingest")]
    [RequestSizeLimit(MaxIngestBytes)]
    [Consumes("application/json")]
    [Produces("application/json")]
    public async Task<IActionResult> Ingest([FromBody] AgentActivityIngestRequest? request, CancellationToken cancellationToken = default)
    {
        var rawToken = ExtractBearerToken(Request.Headers.Authorization.ToString());
        var authenticated = await tokenService.AuthenticateWriteTokenAsync(rawToken, cancellationToken);
        if (authenticated is null)
        {
            return Unauthorized(new { error = "A valid, active write-only ingest token is required." });
        }

        var enabledModules = await moduleSwitches.GetSwitchedOnAsync(authenticated.TenantId);
        if (!enabledModules.Contains(ProductModules.AgentActivity))
        {
            return NotFound(new { error = "The Agent activity module is switched off for this organisation." });
        }

        var (response, errors) = await ingestService.IngestAsync(authenticated.TenantId, request, cancellationToken);
        if (errors.Count > 0 || response is null)
        {
            return BadRequest(new { accepted = false, errors });
        }

        return Ok(response);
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
