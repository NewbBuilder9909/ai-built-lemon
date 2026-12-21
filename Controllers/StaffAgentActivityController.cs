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
/// needs delivery reporting; importing needs the same Admin capability as any
/// other data import. Cost (tokens and money) is read only for a role with
/// ViewCommercials, which is Admin, the same rule as staff cost rates: for
/// anyone else the cost figures are never put in the model.
///
/// Agents are shown as tools. No run is attributed to a person, and tokens
/// are never converted into hours.
/// </summary>
[Route("staffops/agent-activity")]
[RequireModule(ProductModules.AgentActivity)]
public sealed class StaffAgentActivityController(
    IAgentActivityQueryService query,
    IAgentActivityImportService importService,
    IStaffAuthorizationService authorization,
    ICurrentStaff currentStaff) : Controller
{
    public const long MaxUploadBytes = 5 * 1024 * 1024;
    private const string IndexView = "~/Views/StaffOps/AgentActivity/Index.cshtml";
    private const string ImportView = "~/Views/StaffOps/AgentActivity/Import.cshtml";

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
            return ImportPage(new AgentActivityImportResult(false, "Nothing was imported.", ["Choose a JSON file to upload."], []));
        if (file.Length > MaxUploadBytes)
            return ImportPage(new AgentActivityImportResult(false, "Nothing was imported.", [$"The file is larger than {MaxUploadBytes / (1024 * 1024)} MB."], []));
        if (!string.Equals(Path.GetExtension(file.FileName), ".json", StringComparison.OrdinalIgnoreCase))
            return ImportPage(new AgentActivityImportResult(false, "Nothing was imported.", ["Upload a .json file."], []));

        string text;
        try
        {
            using var reader = new StreamReader(file.OpenReadStream(), new UTF8Encoding(false, throwOnInvalidBytes: true), detectEncodingFromByteOrderMarks: true);
            text = await reader.ReadToEndAsync(cancellationToken);
        }
        catch (DecoderFallbackException)
        {
            return ImportPage(new AgentActivityImportResult(false, "Nothing was imported.", ["The file isn't UTF-8 text."], []));
        }

        var result = await importService.ImportAsync(tenantId, text, Path.GetFileName(file.FileName), await currentStaff.GetMemberIdAsync(), cancellationToken);
        return ImportPage(result);
    }

    [HttpPost("import/demo")]
    [RequireCapability(Capability.ManageIntegrations)]
    [ValidateAntiForgeryToken]
    [EnableRateLimiting("sync")]
    public async Task<IActionResult> LoadDemo([CurrentTenant] Guid tenantId, CancellationToken cancellationToken = default)
    {
        var result = await importService.ImportAsync(tenantId, AgentActivityDemo.Json, AgentActivityDemo.FileName, await currentStaff.GetMemberIdAsync(), cancellationToken);
        return ImportPage(result);
    }

    private IActionResult ImportPage(AgentActivityImportResult? result)
    {
        ViewData["Title"] = "Import agent activity";
        return View(ImportView, result);
    }
}

public sealed record AgentActivityPageModel(AgentActivityReport Report, bool IncludeCost, bool CanImport);
