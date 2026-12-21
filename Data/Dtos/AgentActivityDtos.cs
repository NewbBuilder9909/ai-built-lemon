using NPoco;
using Umbraco.Cms.Infrastructure.Persistence.DatabaseAnnotations;

namespace ProgrammePulse.Data.Dtos;

// Agent activity (proof of concept). Every table carries a non-nullable
// tenantId. Records are keyed on the id the imported file gives them, so a
// replayed import updates rather than duplicates. See docs/agent-activity-poc.md.

/// <summary>
/// Bronze: one row per accepted import. The stored payload is the
/// allow-listed, normalised document — only the fields this feature reads —
/// never the file as uploaded, because an agent export can carry prompts,
/// transcripts or output text that this product has no reason to keep.
/// Append-only: an import is never edited or removed by a later one.
/// </summary>
[TableName(TableName)]
[ExplicitColumns]
internal sealed class AgentActivityImportDto
{
    public const string TableName = "AgentActivity_Import";

    [Column("id")]
    [PrimaryKeyColumn(AutoIncrement = true)]
    public int Id { get; set; }

    [Column("importKey")]
    [Index(IndexTypes.UniqueNonClustered)]
    public Guid ImportKey { get; set; }

    [Column("tenantId")]
    public Guid TenantId { get; set; }

    [Column("fileName")]
    [Length(256)]
    public string FileName { get; set; } = null!;

    [Column("schemaVersion")]
    public int SchemaVersion { get; set; }

    /// <summary>The tenant label the file gave itself. Recorded for the audit trail, never used to choose a tenant.</summary>
    [Column("sourceTenantLabel")]
    [Length(128)]
    [NullSetting(NullSetting = NullSettings.Null)]
    public string? SourceTenantLabel { get; set; }

    [Column("asOfUtc")]
    [NullSetting(NullSetting = NullSettings.Null)]
    public DateTime? AsOfUtc { get; set; }

    [Column("payloadJson")]
    [SpecialDbType(SpecialDbTypes.NVARCHARMAX)]
    public string PayloadJson { get; set; } = null!;

    [Column("hasInteractions")]
    public bool HasInteractions { get; set; }

    [Column("hasCosts")]
    public bool HasCosts { get; set; }

    [Column("runCount")]
    public int RunCount { get; set; }

    [Column("importedByMemberId")]
    [NullSetting(NullSetting = NullSettings.Null)]
    public int? ImportedByMemberId { get; set; }

    [Column("importedAtUtc")]
    public DateTime ImportedAtUtc { get; set; }
}

/// <summary>Silver: a work item named by the agent export. Unique on (tenantId, externalId).</summary>
[TableName(TableName)]
[ExplicitColumns]
internal sealed class AgentActivityWorkItemDto
{
    public const string TableName = "AgentActivity_WorkItem";

    [Column("id")]
    [PrimaryKeyColumn(AutoIncrement = true)]
    public int Id { get; set; }

    [Column("tenantId")]
    public Guid TenantId { get; set; }

    [Column("externalId")]
    [Length(128)]
    public string ExternalId { get; set; } = null!;

    [Column("source")]
    [Length(64)]
    [NullSetting(NullSetting = NullSettings.Null)]
    public string? Source { get; set; }

    [Column("sourceExternalId")]
    [Length(128)]
    [NullSetting(NullSetting = NullSettings.Null)]
    public string? SourceExternalId { get; set; }

    [Column("title")]
    [Length(256)]
    [NullSetting(NullSetting = NullSettings.Null)]
    public string? Title { get; set; }

    [Column("importKey")]
    public Guid ImportKey { get; set; }
}

/// <summary>
/// Silver: one run by an AI agent or a person. <c>workItemExternalId</c> is
/// set only when the file states the link. There is deliberately no column
/// for a person: an agent is tool context, not staff, and a human run is not
/// mapped onto anyone's record either.
/// </summary>
[TableName(TableName)]
[ExplicitColumns]
internal sealed class AgentActivityRunDto
{
    public const string TableName = "AgentActivity_Run";

    [Column("id")]
    [PrimaryKeyColumn(AutoIncrement = true)]
    public int Id { get; set; }

    [Column("tenantId")]
    public Guid TenantId { get; set; }

    [Column("externalId")]
    [Length(128)]
    public string ExternalId { get; set; } = null!;

    [Column("tool")]
    [Length(64)]
    public string Tool { get; set; } = null!;

    [Column("connectionId")]
    [Length(128)]
    [NullSetting(NullSetting = NullSettings.Null)]
    public string? ConnectionId { get; set; }

    [Column("sourceExternalId")]
    [Length(128)]
    [NullSetting(NullSetting = NullSettings.Null)]
    public string? SourceExternalId { get; set; }

    [Column("actorType")]
    [Length(16)]
    public string ActorType { get; set; } = null!;

    [Column("status")]
    [Length(32)]
    [NullSetting(NullSetting = NullSettings.Null)]
    public string? Status { get; set; }

    [Column("workItemExternalId")]
    [Length(128)]
    [NullSetting(NullSetting = NullSettings.Null)]
    public string? WorkItemExternalId { get; set; }

    [Column("startedUtc")]
    [NullSetting(NullSetting = NullSettings.Null)]
    public DateTime? StartedUtc { get; set; }

    [Column("completedUtc")]
    [NullSetting(NullSetting = NullSettings.Null)]
    public DateTime? CompletedUtc { get; set; }

    [Column("model")]
    [Length(128)]
    [NullSetting(NullSetting = NullSettings.Null)]
    public string? Model { get; set; }

    [Column("importKey")]
    public Guid ImportKey { get; set; }
}

/// <summary>
/// Silver: interaction metadata for a run — how many turns, of what kind,
/// when. Never the text of a prompt, a reply or a tool call.
/// </summary>
[TableName(TableName)]
[ExplicitColumns]
internal sealed class AgentActivityInteractionDto
{
    public const string TableName = "AgentActivity_Interaction";

    [Column("id")]
    [PrimaryKeyColumn(AutoIncrement = true)]
    public int Id { get; set; }

    [Column("tenantId")]
    public Guid TenantId { get; set; }

    [Column("externalId")]
    [Length(128)]
    public string ExternalId { get; set; } = null!;

    [Column("runExternalId")]
    [Length(128)]
    public string RunExternalId { get; set; } = null!;

    [Column("sequence")]
    [NullSetting(NullSetting = NullSettings.Null)]
    public int? Sequence { get; set; }

    [Column("kind")]
    [Length(32)]
    [NullSetting(NullSetting = NullSettings.Null)]
    public string? Kind { get; set; }

    [Column("occurredUtc")]
    [NullSetting(NullSetting = NullSettings.Null)]
    public DateTime? OccurredUtc { get; set; }

    [Column("importKey")]
    public Guid ImportKey { get; set; }
}

/// <summary>
/// Silver: a cost the source reported for a run or a work item. Tokens and
/// money are each nullable: a source that reports one and not the other
/// leaves the other unknown, never zero. Tokens are never converted to hours.
/// </summary>
[TableName(TableName)]
[ExplicitColumns]
internal sealed class AgentActivityCostDto
{
    public const string TableName = "AgentActivity_Cost";

    [Column("id")]
    [PrimaryKeyColumn(AutoIncrement = true)]
    public int Id { get; set; }

    [Column("tenantId")]
    public Guid TenantId { get; set; }

    [Column("externalId")]
    [Length(128)]
    public string ExternalId { get; set; } = null!;

    [Column("runExternalId")]
    [Length(128)]
    [NullSetting(NullSetting = NullSettings.Null)]
    public string? RunExternalId { get; set; }

    [Column("workItemExternalId")]
    [Length(128)]
    [NullSetting(NullSetting = NullSettings.Null)]
    public string? WorkItemExternalId { get; set; }

    [Column("inputTokens")]
    [NullSetting(NullSetting = NullSettings.Null)]
    public long? InputTokens { get; set; }

    [Column("outputTokens")]
    [NullSetting(NullSetting = NullSettings.Null)]
    public long? OutputTokens { get; set; }

    [Column("amount")]
    [NullSetting(NullSetting = NullSettings.Null)]
    public decimal? Amount { get; set; }

    [Column("currency")]
    [Length(8)]
    [NullSetting(NullSetting = NullSettings.Null)]
    public string? Currency { get; set; }

    [Column("importKey")]
    public Guid ImportKey { get; set; }
}

/// <summary>Silver: something a run produced (a pull request, a commit), linked to the run only as the file states.</summary>
[TableName(TableName)]
[ExplicitColumns]
internal sealed class AgentActivityArtifactDto
{
    public const string TableName = "AgentActivity_Artifact";

    [Column("id")]
    [PrimaryKeyColumn(AutoIncrement = true)]
    public int Id { get; set; }

    [Column("tenantId")]
    public Guid TenantId { get; set; }

    [Column("externalId")]
    [Length(128)]
    public string ExternalId { get; set; } = null!;

    [Column("runExternalId")]
    [Length(128)]
    [NullSetting(NullSetting = NullSettings.Null)]
    public string? RunExternalId { get; set; }

    [Column("kind")]
    [Length(32)]
    [NullSetting(NullSetting = NullSettings.Null)]
    public string? Kind { get; set; }

    [Column("reference")]
    [Length(512)]
    [NullSetting(NullSetting = NullSettings.Null)]
    public string? Reference { get; set; }

    [Column("importKey")]
    public Guid ImportKey { get; set; }
}

/// <summary>Silver: a review, CI, merge or acceptance decision recorded against an artifact.</summary>
[TableName(TableName)]
[ExplicitColumns]
internal sealed class AgentActivityDecisionDto
{
    public const string TableName = "AgentActivity_Decision";

    [Column("id")]
    [PrimaryKeyColumn(AutoIncrement = true)]
    public int Id { get; set; }

    [Column("tenantId")]
    public Guid TenantId { get; set; }

    [Column("externalId")]
    [Length(128)]
    public string ExternalId { get; set; } = null!;

    [Column("artifactExternalId")]
    [Length(128)]
    [NullSetting(NullSetting = NullSettings.Null)]
    public string? ArtifactExternalId { get; set; }

    [Column("kind")]
    [Length(32)]
    [NullSetting(NullSetting = NullSettings.Null)]
    public string? Kind { get; set; }

    [Column("status")]
    [Length(32)]
    [NullSetting(NullSetting = NullSettings.Null)]
    public string? Status { get; set; }

    [Column("decidedUtc")]
    [NullSetting(NullSetting = NullSettings.Null)]
    public DateTime? DecidedUtc { get; set; }

    [Column("importKey")]
    public Guid ImportKey { get; set; }
}

/// <summary>
/// Per-tenant connector configuration for an AI agent vendor. Stores only the
/// DataProtection-encrypted credential and sync status; never plaintext keys.
/// Unique on (tenantId, provider).
/// </summary>
[TableName(TableName)]
[ExplicitColumns]
internal sealed class AgentActivityConnectionDto
{
    public const string TableName = "AgentActivity_Connection";

    [Column("id")]
    [PrimaryKeyColumn(AutoIncrement = true)]
    public int Id { get; set; }

    [Column("connectionKey")]
    [Index(IndexTypes.UniqueNonClustered)]
    public Guid ConnectionKey { get; set; }

    [Column("tenantId")]
    public Guid TenantId { get; set; }

    [Column("provider")]
    [Length(64)]
    public string Provider { get; set; } = null!;

    [Column("status")]
    [Length(32)]
    public string Status { get; set; } = null!;

    [Column("scope")]
    [Length(128)]
    [NullSetting(NullSetting = NullSettings.Null)]
    public string? Scope { get; set; }

    [Column("protectedCredentialJson")]
    [SpecialDbType(SpecialDbTypes.NVARCHARMAX)]
    [NullSetting(NullSetting = NullSettings.Null)]
    public string? ProtectedCredentialJson { get; set; }

    [Column("lastSyncedAtUtc")]
    [NullSetting(NullSetting = NullSettings.Null)]
    public DateTime? LastSyncedAtUtc { get; set; }

    [Column("lastSyncSummary")]
    [Length(512)]
    [NullSetting(NullSetting = NullSettings.Null)]
    public string? LastSyncSummary { get; set; }

    [Column("lastError")]
    [Length(512)]
    [NullSetting(NullSetting = NullSettings.Null)]
    public string? LastError { get; set; }

    [Column("connectedByMemberId")]
    [NullSetting(NullSetting = NullSettings.Null)]
    public int? ConnectedByMemberId { get; set; }

    [Column("createdAtUtc")]
    public DateTime CreatedAtUtc { get; set; }

    [Column("updatedAtUtc")]
    public DateTime UpdatedAtUtc { get; set; }
}
