using NPoco;
using Umbraco.Cms.Infrastructure.Persistence.DatabaseAnnotations;

namespace ProgrammePulse.Data.Dtos;

/// <summary>
/// Per-tenant read-only MCP token for external LLM clients ("Master Programme Agent").
/// Stores only the SHA-256 hex digest and a non-secret display prefix — never
/// the raw token and never any external LLM API key.
/// </summary>
[TableName(TableName)]
[ExplicitColumns]
internal sealed class ProgrammeAgentMcpTokenDto
{
    public const string TableName = "ProgrammeAgent_McpToken";

    [Column("id")]
    [PrimaryKeyColumn(AutoIncrement = true)]
    public int Id { get; set; }

    [Column("tokenKey")]
    [Index(IndexTypes.UniqueNonClustered)]
    public Guid TokenKey { get; set; }

    [Column("tenantId")]
    public Guid TenantId { get; set; }

    [Column("label")]
    [Length(128)]
    public string Label { get; set; } = null!;

    [Column("tokenPrefix")]
    [Length(24)]
    public string TokenPrefix { get; set; } = null!;

    [Column("tokenHash")]
    [Length(64)]
    public string TokenHash { get; set; } = null!;

    [Column("scope")]
    [Length(64)]
    public string Scope { get; set; } = null!;

    [Column("includeCommercials")]
    public bool IncludeCommercials { get; set; }

    [Column("createdByMemberId")]
    [NullSetting(NullSetting = NullSettings.Null)]
    public int? CreatedByMemberId { get; set; }

    [Column("createdAtUtc")]
    public DateTime CreatedAtUtc { get; set; }

    [Column("lastUsedAtUtc")]
    [NullSetting(NullSetting = NullSettings.Null)]
    public DateTime? LastUsedAtUtc { get; set; }

    [Column("revokedAtUtc")]
    [NullSetting(NullSetting = NullSettings.Null)]
    public DateTime? RevokedAtUtc { get; set; }
}
