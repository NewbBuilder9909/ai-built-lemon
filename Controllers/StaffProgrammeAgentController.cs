using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using ProgrammePulse.Models.ProgrammeAgent;
using ProgrammePulse.Models.Staff;
using ProgrammePulse.Models.Tenancy;
using ProgrammePulse.Services.ProgrammeAgent;
using ProgrammePulse.Services.Staff;
using ProgrammePulse.Services.Tenancy;

namespace ProgrammePulse.Controllers;

/// <summary>
/// Admin-only management page for the read-only Programme Agent MCP endpoint.
/// Issues revocable, tenant-scoped Bearer tokens with an explicit commercials
/// opt-in (off by default) so external LLMs can inspect combined programme
/// delivery, cost and AI agent data without ever storing external LLM keys
/// on AssayerHQ.
/// </summary>
[Route("staffops/programme-agent")]
[RequireModule(ProductModules.ProgrammeAgentMcp)]
[RequireCapability(Capability.ManageIntegrations)]
public sealed class StaffProgrammeAgentController(
    IProgrammeAgentMcpTokenService tokenService,
    ICurrentStaff currentStaff) : Controller
{
    private const string IndexView = "~/Views/StaffOps/ProgrammeAgent/Index.cshtml";

    [HttpGet("")]
    public Task<IActionResult> Index([CurrentTenant] Guid tenantId, CancellationToken cancellationToken = default) =>
        PageAsync(tenantId, null, cancellationToken);

    [HttpPost("tokens")]
    [ValidateAntiForgeryToken]
    [EnableRateLimiting("sync")]
    public async Task<IActionResult> CreateToken(
        [CurrentTenant] Guid tenantId,
        [FromForm] string? label,
        [FromForm] bool includeCommercials = false,
        CancellationToken cancellationToken = default)
    {
        var result = await tokenService.CreateTokenAsync(
            tenantId,
            label ?? string.Empty,
            includeCommercials,
            await currentStaff.GetMemberIdAsync(),
            cancellationToken);
        return await PageAsync(tenantId, result, cancellationToken);
    }

    [HttpPost("tokens/{tokenKey:guid}/revoke")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> RevokeToken(
        [CurrentTenant] Guid tenantId,
        Guid tokenKey,
        CancellationToken cancellationToken = default)
    {
        var result = await tokenService.RevokeTokenAsync(tenantId, tokenKey, cancellationToken);
        return await PageAsync(tenantId, result, cancellationToken);
    }

    private async Task<IActionResult> PageAsync(
        Guid tenantId,
        ProgrammeAgentMcpTokenActionResult? feedback,
        CancellationToken cancellationToken)
    {
        var tokens = await tokenService.ListTokensAsync(tenantId, cancellationToken);
        var endpointUrl = $"{Request.Scheme}://{Request.Host}/api/programme-agent/mcp";
        ViewData["Title"] = "Programme agent (MCP)";
        return View(IndexView, new ProgrammeAgentMcpPageModel(tokens, endpointUrl, feedback));
    }
}

public sealed record ProgrammeAgentMcpPageModel(
    IReadOnlyList<ProgrammeAgentMcpTokenSummary> Tokens,
    string EndpointUrl,
    ProgrammeAgentMcpTokenActionResult? Feedback);
