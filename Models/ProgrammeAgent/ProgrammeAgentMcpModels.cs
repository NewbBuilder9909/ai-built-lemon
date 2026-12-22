namespace ProgrammePulse.Models.ProgrammeAgent;

/// <summary>Non-secret summary of a read-only MCP token shown on the Admin page.</summary>
public sealed record ProgrammeAgentMcpTokenSummary(
    Guid TokenKey,
    string Label,
    string TokenPrefix,
    string Scope,
    bool IncludeCommercials,
    DateTime CreatedAtUtc,
    DateTime? LastUsedAtUtc,
    DateTime? RevokedAtUtc)
{
    public bool IsRevoked => RevokedAtUtc.HasValue;
}

/// <summary>Returned once on token creation so the Admin can copy it into their MCP client.</summary>
public sealed record CreatedProgrammeAgentMcpToken(
    Guid TokenKey,
    string Label,
    string RawToken,
    string TokenPrefix,
    string Scope,
    bool IncludeCommercials);

public sealed record ProgrammeAgentMcpTokenActionResult(
    bool Succeeded,
    string Message,
    CreatedProgrammeAgentMcpToken? CreatedToken = null);

/// <summary>Verified read-only MCP token context for a single JSON-RPC request.</summary>
public sealed record AuthenticatedMcpToken(
    Guid TenantId,
    Guid TokenKey,
    string Scope,
    bool IncludeCommercials);

public sealed record McpMoneyFigure(decimal Amount, string Currency);

public sealed record McpProgrammeBudgetInfo(
    decimal? BudgetAmount,
    string? BudgetCurrency,
    decimal CostToDate,
    decimal? BurnPercent,
    decimal UnpricedHours,
    decimal MismatchedCurrencyHours);

public sealed record McpProgrammeSummary(
    Guid ProgrammeKey,
    string Name,
    int ProjectCount,
    int WorkstreamCount,
    int TotalItems,
    int DoneItems,
    int BlockedItems,
    int OverdueItems,
    int PercentComplete,
    string? HealthStatus,
    string? HealthReason,
    McpProgrammeBudgetInfo? Budget);

public sealed record McpProjectSummary(
    Guid ProjectKey,
    Guid ProgrammeKey,
    string ProgrammeName,
    string Name,
    string? ExternalId,
    int TotalItems,
    int DoneItems,
    int BlockedItems,
    int OverdueItems,
    int PercentComplete,
    string EvidenceReadiness,
    int EvidenceGaps,
    int DeliveryExceptions);

public sealed record McpEvidenceFindingItem(
    string Key,
    string Category,
    string Severity,
    string Title,
    string WhyItMatters,
    decimal Numerator,
    decimal Denominator,
    string Unit,
    bool IsMaterial,
    IReadOnlyList<McpEvidenceRecordRef> SampleRecords);

public sealed record McpEvidenceRecordRef(
    string Project,
    string? Source,
    string? ExternalId,
    string Title,
    string Detail);

public sealed record McpAgentOverviewSummary(
    bool HasData,
    int TotalAgentRuns,
    int TotalHumanRuns,
    int LinkedAgentRuns,
    int UnlinkedAgentRuns,
    int MergedWithoutReview,
    long? TotalTokens,
    IReadOnlyList<McpMoneyFigure>? TotalCosts,
    int AgentRunsWithCost,
    IReadOnlyList<string> ReportedModels);

public sealed record McpProgrammeOverviewResult(
    DateTime GeneratedAtUtc,
    bool CommercialsIncluded,
    string? CommercialsNote,
    string EvidenceReadiness,
    string EvidenceReadinessReason,
    int TotalWorkItems,
    decimal RecordedHoursInPeriod,
    IReadOnlyList<McpProgrammeSummary> Programmes,
    IReadOnlyList<McpProjectSummary> Projects,
    IReadOnlyList<McpEvidenceFindingItem> KeyFindings,
    int OpenRisks,
    int HighSeverityOpenRisks,
    int OpenIssues,
    int OpenAlerts,
    McpAgentOverviewSummary AgentActivity,
    IReadOnlyList<string> DataGaps);

public sealed record McpWorkstreamSummary(
    Guid WorkstreamKey,
    string Name,
    int TotalItems,
    int DoneItems,
    int BlockedItems,
    int OverdueItems,
    int PercentComplete);

public sealed record McpMilestoneItem(
    string Title,
    string WorkstreamName,
    DateTime? DueDateUtc,
    string StageLabel,
    bool IsOverdue,
    int DaysPastDue,
    bool IsClosed);

public sealed record McpRiskItem(
    Guid RiskKey,
    string Title,
    string Severity,
    string Status,
    string? Mitigation);

public sealed record McpIssueItem(
    Guid IssueKey,
    string Title,
    string Severity,
    string Status);

public sealed record McpLinkedAgentActivity(
    int MatchedAgentRuns,
    int LinkedWorkItems,
    int ReviewedAndMerged,
    int MergedWithoutReview,
    IReadOnlyList<string> Tools,
    IReadOnlyList<string> Models,
    long? InputTokens,
    long? OutputTokens,
    long? CachedTokens,
    long? TotalTokens,
    IReadOnlyList<McpMoneyFigure>? ReportedCosts,
    int RunsWithCost,
    int UnlinkedTenantAgentRuns,
    string AttributionNote);

public sealed record McpProjectFinancials(
    string ScopeNote,
    McpProgrammeBudgetInfo? ProgrammeBudget,
    IReadOnlyList<McpMoneyFigure>? LinkedAgentCosts);

public sealed record McpProjectDetailResult(
    bool Found,
    string? Error,
    IReadOnlyList<string>? MatchingCandidates,
    DateTime GeneratedAtUtc,
    bool CommercialsIncluded,
    string? CommercialsNote,
    Guid? ProjectKey,
    string? ProjectName,
    string? Description,
    string? ExternalId,
    Guid? ProgrammeKey,
    string? ProgrammeName,
    int TotalItems,
    int DoneItems,
    int InProgressItems,
    int BlockedItems,
    int OverdueItems,
    int PercentComplete,
    IReadOnlyList<McpWorkstreamSummary> Workstreams,
    IReadOnlyList<McpMilestoneItem> Milestones,
    IReadOnlyList<McpRiskItem> OpenRisks,
    IReadOnlyList<McpIssueItem> OpenIssues,
    string? EvidenceReadiness,
    int EvidenceGaps,
    int DeliveryExceptions,
    IReadOnlyList<McpEvidenceFindingItem> RelevantFindings,
    McpLinkedAgentActivity? LinkedAgentActivity,
    McpProjectFinancials? Financials,
    decimal? Roi,
    string RoiReadiness,
    IReadOnlyList<string> MissingForRoi);

public sealed record McpAgentToolBreakdown(
    string Tool,
    int Runs,
    int Completed,
    int Linked,
    int ReviewedAndMerged,
    int MergedWithoutReview,
    long? TotalTokens,
    IReadOnlyList<McpMoneyFigure>? Costs);

public sealed record McpAgentModelBreakdown(
    string Model,
    bool IsReported,
    int Runs,
    string Tools,
    long? InputTokens,
    long? OutputTokens,
    long? CachedTokens,
    long? TotalTokens,
    IReadOnlyList<McpMoneyFigure>? Costs);

public sealed record McpAgentWorkspaceBreakdown(
    string Workspace,
    int CostRecords,
    long? InputTokens,
    long? OutputTokens,
    long? CachedTokens,
    long? TotalTokens,
    IReadOnlyList<McpMoneyFigure>? Costs);

public sealed record McpUnreviewedMergeItem(
    string RunExternalId,
    string Tool,
    string? Model,
    string? WorkItemExternalId,
    IReadOnlyList<string> ArtifactReferences);

public sealed record McpAgentGapItem(
    string Key,
    string Title,
    string WhyItMatters,
    int Count,
    int OutOf,
    bool CostRelated,
    IReadOnlyList<string> Examples);

public sealed record McpAgentSpendAndUsageResult(
    DateTime GeneratedAtUtc,
    bool CommercialsIncluded,
    string? CommercialsNote,
    bool HasData,
    int ImportCount,
    DateTime? LatestImportAtUtc,
    int AgentRuns,
    int HumanRuns,
    int LinkedAgentRuns,
    int UnlinkedAgentRuns,
    decimal? UnlinkedRunSharePercent,
    long? InputTokens,
    long? OutputTokens,
    long? CachedTokens,
    long? TotalTokens,
    IReadOnlyList<McpMoneyFigure>? TotalCosts,
    int AgentRunsWithCost,
    int AgentRunsWithoutCost,
    IReadOnlyList<McpAgentToolBreakdown> ByTool,
    IReadOnlyList<McpAgentModelBreakdown> ByModel,
    IReadOnlyList<McpAgentWorkspaceBreakdown> ByWorkspace,
    int ReviewedAndMergedRuns,
    int MergedWithoutReviewRuns,
    int ChangeNotMergedRuns,
    int NoChangeRecordedRuns,
    IReadOnlyList<McpUnreviewedMergeItem> MergedWithoutReviewDetails,
    IReadOnlyList<McpAgentGapItem> Gaps);

public sealed record McpCommercialOrRoiGap(
    string Key,
    string Category,
    string Title,
    string Detail);

public sealed record McpProgrammeEvidenceGapsResult(
    DateTime GeneratedAtUtc,
    bool CommercialsIncluded,
    string? CommercialsNote,
    string DeliveryReadiness,
    string DeliveryReadinessReason,
    IReadOnlyList<McpEvidenceFindingItem> DeliveryEvidenceGaps,
    IReadOnlyList<McpAgentGapItem> AgentActivityGaps,
    IReadOnlyList<McpCommercialOrRoiGap> CommercialAndRoiGaps);
