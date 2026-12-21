using ProgrammePulse.Models.AgentActivity;

namespace ProgrammePulse.Services.AgentActivity;

public interface IAgentActivityImportService
{
    Task<AgentActivityImportResult> ImportAsync(Guid tenantId, string content, string fileName, int? memberId, CancellationToken cancellationToken = default);
}

/// <summary>Parses, checks and stores one agent activity export (JSON, session JSONL or billing CSV) for the signed-in tenant.</summary>
public sealed class AgentActivityImportService(IAgentActivityRepository repository, TimeProvider clock) : IAgentActivityImportService
{
    public async Task<AgentActivityImportResult> ImportAsync(Guid tenantId, string content, string fileName, int? memberId, CancellationToken cancellationToken = default)
    {
        var parsed = AgentActivityVendorImportParser.ParseAuto(content, fileName);
        if (!parsed.IsValid)
        {
            return new AgentActivityImportResult(false, "Nothing was imported.", parsed.Errors, []);
        }

        var d = parsed.Document!;
        await repository.SaveImportAsync(tenantId, Guid.NewGuid(), fileName, d, memberId, clock.GetUtcNow().UtcDateTime, cancellationToken);

        var agents = d.Runs.Count(r => r.IsAgent);
        var message = $"Imported {d.Runs.Count} runs ({agents} by agents, {d.Runs.Count - agents} by people), {d.WorkItems.Count} work items, " +
                      $"{d.Artifacts.Count} changes, {d.Interactions.Count} interactions and {d.Costs.Count} cost records.";
        return new AgentActivityImportResult(true, message, [], d.Notes);
    }
}

public interface IAgentActivityQueryService
{
    Task<AgentActivityReport> BuildAsync(Guid tenantId, CancellationToken cancellationToken = default);
}

/// <summary>Reads one tenant's imported agent activity and builds the page.</summary>
public sealed class AgentActivityQueryService(IAgentActivityRepository repository) : IAgentActivityQueryService
{
    public async Task<AgentActivityReport> BuildAsync(Guid tenantId, CancellationToken cancellationToken = default) =>
        AgentActivityReportBuilder.Build(await repository.ReadAsync(tenantId, cancellationToken));
}
