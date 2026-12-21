namespace ProgrammePulse.Models.AgentActivity;

/// <summary>A work item named by an agent activity export.</summary>
public sealed record AgentWorkItem(string ExternalId, string? Source, string? SourceExternalId, string? Title);

/// <summary>
/// One run. <see cref="WorkItemExternalId"/> is the link the source stated,
/// or null when it stated none. No person is recorded against a run.
/// </summary>
public sealed record AgentRun(
    string ExternalId,
    string Tool,
    string? ConnectionId,
    string? SourceExternalId,
    string ActorType,
    string? Status,
    string? WorkItemExternalId,
    DateTime? StartedUtc,
    DateTime? CompletedUtc,
    string? Model = null)
{
    public bool IsAgent => string.Equals(ActorType, "agent", StringComparison.OrdinalIgnoreCase);
}

/// <summary>Interaction metadata: kind, order and time. Never content.</summary>
public sealed record AgentInteraction(string ExternalId, string RunExternalId, int? Sequence, string? Kind, DateTime? OccurredUtc);

/// <summary>A cost the source reported. Null tokens or amount means the source did not report it.</summary>
public sealed record AgentCost(
    string ExternalId,
    string? RunExternalId,
    string? WorkItemExternalId,
    long? InputTokens,
    long? OutputTokens,
    decimal? Amount,
    string? Currency,
    long? CachedTokens = null,
    string? Workspace = null,
    string? Source = null);

public sealed record AgentArtifact(string ExternalId, string? RunExternalId, string? Kind, string? Reference);

public sealed record AgentDecision(string ExternalId, string? ArtifactExternalId, string? Kind, string? Status, DateTime? DecidedUtc);

/// <summary>A parsed, allow-listed export.</summary>
public sealed record AgentActivityDocument(
    int SchemaVersion,
    string? SourceTenantLabel,
    DateTime? AsOfUtc,
    IReadOnlyList<AgentWorkItem> WorkItems,
    IReadOnlyList<AgentRun> Runs,
    IReadOnlyList<AgentInteraction> Interactions,
    IReadOnlyList<AgentCost> Costs,
    IReadOnlyList<AgentArtifact> Artifacts,
    IReadOnlyList<AgentDecision> Decisions,
    bool HasInteractions,
    bool HasCosts,
    IReadOnlyList<string> Notes);

public sealed record AgentActivityParseResult(AgentActivityDocument? Document, IReadOnlyList<string> Errors)
{
    public bool IsValid => Document is not null && Errors.Count == 0;
}

/// <summary>One accepted import, as listed on the page.</summary>
public sealed record AgentActivityImportSummary(
    Guid ImportKey,
    string FileName,
    string? SourceTenantLabel,
    DateTime? AsOfUtc,
    bool HasInteractions,
    bool HasCosts,
    int RunCount,
    DateTime ImportedAtUtc);

/// <summary>Everything imported for one tenant, read back for the page.</summary>
public sealed record AgentActivityData(
    IReadOnlyList<AgentWorkItem> WorkItems,
    IReadOnlyList<AgentRun> Runs,
    IReadOnlyList<AgentInteraction> Interactions,
    IReadOnlyList<AgentCost> Costs,
    IReadOnlyList<AgentArtifact> Artifacts,
    IReadOnlyList<AgentDecision> Decisions,
    IReadOnlyList<AgentActivityImportSummary> Imports)
{
    public static readonly AgentActivityData Empty = new([], [], [], [], [], [], []);
}

public sealed record AgentActivityImportResult(bool Imported, string Message, IReadOnlyList<string> Errors, IReadOnlyList<string> Notes);
