using NPoco;
using ProgrammePulse.Data.Dtos;
using ProgrammePulse.Models.AgentActivity;
using Umbraco.Cms.Infrastructure.Scoping;

namespace ProgrammePulse.Services.AgentActivity;

public interface IAgentActivityRepository
{
    Task SaveImportAsync(Guid tenantId, Guid importKey, string fileName, AgentActivityDocument document, int? memberId, DateTime nowUtc, CancellationToken cancellationToken = default);
    Task<AgentActivityData> ReadAsync(Guid tenantId, CancellationToken cancellationToken = default);
}

/// <summary>
/// Stores agent activity for one tenant. Silver records are upserted on
/// (tenantId, externalId), so re-importing the same export updates rather
/// than duplicates. Records missing from a later file are kept: an export
/// may be partial, and a missing row is not evidence that a run never
/// happened. Bronze import rows are append-only.
/// </summary>
public sealed class AgentActivityRepository(IScopeProvider scopeProvider) : IAgentActivityRepository
{
    public async Task SaveImportAsync(Guid tenantId, Guid importKey, string fileName, AgentActivityDocument d, int? memberId, DateTime nowUtc, CancellationToken cancellationToken = default)
    {
        using var scope = scopeProvider.CreateScope();
        var db = scope.Database;

        await db.InsertAsync(new AgentActivityImportDto
        {
            ImportKey = importKey,
            TenantId = tenantId,
            FileName = fileName.Length > 256 ? fileName[..256] : fileName,
            SchemaVersion = d.SchemaVersion,
            SourceTenantLabel = d.SourceTenantLabel,
            AsOfUtc = d.AsOfUtc,
            PayloadJson = AgentActivityParser.ToAllowListedJson(d),
            HasInteractions = d.HasInteractions,
            HasCosts = d.HasCosts,
            RunCount = d.Runs.Count,
            ImportedByMemberId = memberId,
            ImportedAtUtc = nowUtc
        });

        foreach (var w in d.WorkItems)
        {
            var dto = await Find<AgentActivityWorkItemDto>(db, tenantId, w.ExternalId) ?? new AgentActivityWorkItemDto { TenantId = tenantId, ExternalId = w.ExternalId };
            dto.Source = w.Source; dto.SourceExternalId = w.SourceExternalId; dto.Title = w.Title; dto.ImportKey = importKey;
            await Save(db, dto, dto.Id);
        }

        foreach (var r in d.Runs)
        {
            var dto = await Find<AgentActivityRunDto>(db, tenantId, r.ExternalId) ?? new AgentActivityRunDto { TenantId = tenantId, ExternalId = r.ExternalId };
            dto.Tool = r.Tool; dto.ConnectionId = r.ConnectionId; dto.SourceExternalId = r.SourceExternalId; dto.ActorType = r.ActorType;
            dto.Status = r.Status; dto.WorkItemExternalId = r.WorkItemExternalId; dto.StartedUtc = r.StartedUtc; dto.CompletedUtc = r.CompletedUtc;
            dto.ImportKey = importKey;
            await Save(db, dto, dto.Id);
        }

        foreach (var x in d.Interactions)
        {
            var dto = await Find<AgentActivityInteractionDto>(db, tenantId, x.ExternalId) ?? new AgentActivityInteractionDto { TenantId = tenantId, ExternalId = x.ExternalId };
            dto.RunExternalId = x.RunExternalId; dto.Sequence = x.Sequence; dto.Kind = x.Kind; dto.OccurredUtc = x.OccurredUtc; dto.ImportKey = importKey;
            await Save(db, dto, dto.Id);
        }

        foreach (var c in d.Costs)
        {
            var dto = await Find<AgentActivityCostDto>(db, tenantId, c.ExternalId) ?? new AgentActivityCostDto { TenantId = tenantId, ExternalId = c.ExternalId };
            dto.RunExternalId = c.RunExternalId; dto.WorkItemExternalId = c.WorkItemExternalId; dto.InputTokens = c.InputTokens;
            dto.OutputTokens = c.OutputTokens; dto.Amount = c.Amount; dto.Currency = c.Currency; dto.ImportKey = importKey;
            await Save(db, dto, dto.Id);
        }

        foreach (var a in d.Artifacts)
        {
            var dto = await Find<AgentActivityArtifactDto>(db, tenantId, a.ExternalId) ?? new AgentActivityArtifactDto { TenantId = tenantId, ExternalId = a.ExternalId };
            dto.RunExternalId = a.RunExternalId; dto.Kind = a.Kind; dto.Reference = a.Reference; dto.ImportKey = importKey;
            await Save(db, dto, dto.Id);
        }

        foreach (var x in d.Decisions)
        {
            var dto = await Find<AgentActivityDecisionDto>(db, tenantId, x.ExternalId) ?? new AgentActivityDecisionDto { TenantId = tenantId, ExternalId = x.ExternalId };
            dto.ArtifactExternalId = x.ArtifactExternalId; dto.Kind = x.Kind; dto.Status = x.Status; dto.DecidedUtc = x.DecidedUtc; dto.ImportKey = importKey;
            await Save(db, dto, dto.Id);
        }

        scope.Complete();
    }

    public async Task<AgentActivityData> ReadAsync(Guid tenantId, CancellationToken cancellationToken = default)
    {
        using var scope = scopeProvider.CreateScope(autoComplete: true);
        var db = scope.Database;
        var workItems = await db.FetchAsync<AgentActivityWorkItemDto>(Sql.Builder.Where("tenantId = @0", tenantId).OrderBy("externalId"), cancellationToken);
        var runs = await db.FetchAsync<AgentActivityRunDto>(Sql.Builder.Where("tenantId = @0", tenantId).OrderBy("startedUtc, externalId"), cancellationToken);
        var interactions = await db.FetchAsync<AgentActivityInteractionDto>(Sql.Builder.Where("tenantId = @0", tenantId).OrderBy("runExternalId, sequence"), cancellationToken);
        var costs = await db.FetchAsync<AgentActivityCostDto>(Sql.Builder.Where("tenantId = @0", tenantId).OrderBy("externalId"), cancellationToken);
        var artifacts = await db.FetchAsync<AgentActivityArtifactDto>(Sql.Builder.Where("tenantId = @0", tenantId).OrderBy("externalId"), cancellationToken);
        var decisions = await db.FetchAsync<AgentActivityDecisionDto>(Sql.Builder.Where("tenantId = @0", tenantId).OrderBy("externalId"), cancellationToken);
        var imports = await db.FetchAsync<AgentActivityImportDto>(Sql.Builder.Where("tenantId = @0", tenantId).OrderBy("importedAtUtc DESC, id DESC"), cancellationToken);

        return new AgentActivityData(
            workItems.Select(w => new AgentWorkItem(w.ExternalId, w.Source, w.SourceExternalId, w.Title)).ToList(),
            runs.Select(r => new AgentRun(r.ExternalId, r.Tool, r.ConnectionId, r.SourceExternalId, r.ActorType, r.Status, r.WorkItemExternalId, r.StartedUtc, r.CompletedUtc)).ToList(),
            interactions.Select(x => new AgentInteraction(x.ExternalId, x.RunExternalId, x.Sequence, x.Kind, x.OccurredUtc)).ToList(),
            costs.Select(c => new AgentCost(c.ExternalId, c.RunExternalId, c.WorkItemExternalId, c.InputTokens, c.OutputTokens, c.Amount, c.Currency)).ToList(),
            artifacts.Select(a => new AgentArtifact(a.ExternalId, a.RunExternalId, a.Kind, a.Reference)).ToList(),
            decisions.Select(x => new AgentDecision(x.ExternalId, x.ArtifactExternalId, x.Kind, x.Status, x.DecidedUtc)).ToList(),
            imports.Select(i => new AgentActivityImportSummary(i.ImportKey, i.FileName, i.SourceTenantLabel, i.AsOfUtc, i.HasInteractions, i.HasCosts, i.RunCount, i.ImportedAtUtc)).ToList());
    }

    private static Task<TDto?> Find<TDto>(IDatabase db, Guid tenantId, string externalId) where TDto : class =>
        db.FirstOrDefaultAsync<TDto>(Sql.Builder.Where("tenantId = @0 AND externalId = @1", tenantId, externalId));

    private static async Task Save<TDto>(IDatabase db, TDto dto, int id)
    {
        if (id == 0) await db.InsertAsync(dto);
        else await db.UpdateAsync(dto);
    }
}
