using System.Text;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using ProgrammePulse.Models.AgentActivity;
using ProgrammePulse.Models.Staff;
using ProgrammePulse.Models.Tenancy;
using ProgrammePulse.Services.AgentActivity;
using ProgrammePulse.Services.Staff;
using ProgrammePulse.Services.Tenancy;

namespace ProgrammePulse.Controllers;

/// <summary>
/// Agent activity (proof of concept): which AI coding agents ran which tasks,
/// what the source says they cost, how they interacted, and how that activity
/// reaches the delivery work — linked only where the export states the link.
///
/// Behind its own benched module, off until an Admin switches it on. Reading
/// needs delivery reporting; importing and managing collector ingest tokens
/// need the same Admin capability as any other integration. Cost (tokens and
/// money) is read only for a role with ViewCommercials, which is Admin, the
/// same rule as staff cost rates: for anyone else the cost figures are never
/// put in the model.
///
/// Vendor Admin API keys are never entered into or stored on AssayerHQ. Local
/// collector scripts read vendor keys from the operator's OS secrets store and
/// push normalised rows using a scoped, revocable write-only ingest token.
/// </summary>
[Route("staffops/agent-activity")]
[RequireModule(ProductModules.AgentActivity)]
public sealed class StaffAgentActivityController(
    IAgentActivityQueryService query,
    IAgentActivityImportService importService,
    IAgentActivityIngestTokenService ingestTokens,
    IStaffAuthorizationService authorization,
    ICurrentStaff currentStaff) : Controller
{
    public const long MaxUploadBytes = 5 * 1024 * 1024;
    private const string IndexView = "~/Views/StaffOps/AgentActivity/Index.cshtml";
    private const string ImportView = "~/Views/StaffOps/AgentActivity/Import.cshtml";
    private const string ConnectorsView = "~/Views/StaffOps/AgentActivity/Connectors.cshtml";
    private static readonly HashSet<string> AllowedExtensions = new(StringComparer.OrdinalIgnoreCase) { ".json", ".jsonl", ".csv" };

    [HttpGet("")]
    [RequireCapability(Capability.ViewDeliveryReporting)]
    public async Task<IActionResult> Index([CurrentTenant] Guid tenantId, CancellationToken cancellationToken = default)
    {
        var includeCost = await authorization.HasAsync(Capability.ViewCommercials);
        var report = await query.BuildAsync(tenantId, cancellationToken);
        ViewData["Title"] = "Agent activity";
        return View(IndexView, new AgentActivityPageModel(report, includeCost,
            await authorization.HasAsync(Capability.ManageIntegrations)));
    }

    [HttpGet("import")]
    [RequireCapability(Capability.ManageIntegrations)]
    public IActionResult Import([CurrentTenant] Guid tenantId) => ImportPage(null);

    [HttpGet("import/demo")]
    [RequireCapability(Capability.ManageIntegrations)]
    public IActionResult DemoFile([CurrentTenant] Guid tenantId) =>
        File(Encoding.UTF8.GetBytes(AgentActivityDemo.Json), "application/json", AgentActivityDemo.FileName);

    [HttpPost("import")]
    [RequireCapability(Capability.ManageIntegrations)]
    [ValidateAntiForgeryToken]
    [EnableRateLimiting("sync")]
    [RequestSizeLimit(MaxUploadBytes + 64 * 1024)]
    [RequestFormLimits(MultipartBodyLengthLimit = MaxUploadBytes + 64 * 1024)]
    public async Task<IActionResult> Upload([CurrentTenant] Guid tenantId, IFormFile? file, CancellationToken cancellationToken = default)
    {
        if (file is null || file.Length == 0)
            return ImportPage(new AgentActivityImportResult(false, "Nothing was imported.", ["Choose a .json, .jsonl or .csv file to upload."], []));
        if (file.Length > MaxUploadBytes)
            return ImportPage(new AgentActivityImportResult(false, "Nothing was imported.", [$"The file is larger than {MaxUploadBytes / (1024 * 1024)} MB."], []));
        if (!AllowedExtensions.Contains(Path.GetExtension(file.FileName)))
            return ImportPage(new AgentActivityImportResult(false, "Nothing was imported.", ["Only .json, .jsonl and .csv files are accepted."], []));

        using var reader = new StreamReader(file.OpenReadStream(), Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        var content = await reader.ReadToEndAsync(cancellationToken);
        var result = await importService.ImportAsync(tenantId, content, Path.GetFileName(file.FileName),
            await currentStaff.GetMemberIdAsync(), cancellationToken);
        return ImportPage(result);
    }

    [HttpGet("connectors")]
    [RequireCapability(Capability.ManageIntegrations)]
    public Task<IActionResult> Connectors([CurrentTenant] Guid tenantId, CancellationToken cancellationToken = default) =>
        ConnectorsPageAsync(tenantId, null, cancellationToken);

    [HttpPost("connectors/tokens")]
    [RequireCapability(Capability.ManageIntegrations)]
    [ValidateAntiForgeryToken]
    [EnableRateLimiting("sync")]
    public async Task<IActionResult> CreateIngestToken([CurrentTenant] Guid tenantId, [FromForm] string? label, CancellationToken cancellationToken = default)
    {
        var result = await ingestTokens.CreateTokenAsync(tenantId, label ?? "", await currentStaff.GetMemberIdAsync(), cancellationToken);
        return await ConnectorsPageAsync(tenantId, result, cancellationToken);
    }

    [HttpPost("connectors/tokens/{tokenKey:guid}/revoke")]
    [RequireCapability(Capability.ManageIntegrations)]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> RevokeIngestToken([CurrentTenant] Guid tenantId, Guid tokenKey, CancellationToken cancellationToken = default)
    {
        var result = await ingestTokens.RevokeTokenAsync(tenantId, tokenKey, cancellationToken);
        return await ConnectorsPageAsync(tenantId, result, cancellationToken);
    }

    private async Task<IActionResult> ConnectorsPageAsync(Guid tenantId, AgentActivityIngestTokenActionResult? feedback, CancellationToken cancellationToken)
    {
        var tokens = await ingestTokens.ListTokensAsync(tenantId, cancellationToken);
        ViewData["Title"] = "Agent activity collector & ingest tokens";
        return View(ConnectorsView, new AgentActivityConnectorsPageModel(CollectorVendors.All, tokens, feedback));
    }

    private IActionResult ImportPage(AgentActivityImportResult? result)
    {
        ViewData["Title"] = "Import agent activity";
        return View(ImportView, result);
    }
}

public sealed record AgentActivityPageModel(AgentActivityReport Report, bool IncludeCost, bool CanImport);

public sealed record AgentActivityConnectorsPageModel(
    IReadOnlyList<CollectorVendorDescriptor> Vendors,
    IReadOnlyList<AgentActivityIngestTokenSummary> Tokens,
    AgentActivityIngestTokenActionResult? Feedback);
