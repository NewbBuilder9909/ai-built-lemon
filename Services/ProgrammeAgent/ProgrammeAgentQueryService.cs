using ProgrammePulse.Models.AgentActivity;
using ProgrammePulse.Models.Programme;
using ProgrammePulse.Models.ProgrammeAgent;
using ProgrammePulse.Services.AgentActivity;
using ProgrammePulse.Services.ProgrammeOps;

namespace ProgrammePulse.Services.ProgrammeAgent;

public interface IProgrammeAgentQueryService
{
    Task<McpProgrammeOverviewResult> GetProgrammeOverviewAsync(Guid tenantId, bool includeCommercials, CancellationToken cancellationToken = default);
    Task<McpProjectDetailResult> GetProjectDetailAsync(Guid tenantId, string projectQuery, bool includeCommercials, CancellationToken cancellationToken = default);
    Task<McpAgentSpendAndUsageResult> GetAgentSpendAndUsageAsync(Guid tenantId, bool includeCommercials, CancellationToken cancellationToken = default);
    Task<McpProgrammeEvidenceGapsResult> GetProgrammeEvidenceGapsAsync(Guid tenantId, bool includeCommercials, CancellationToken cancellationToken = default);
}

/// <summary>
/// Gold-layer query service for the read-only Programme Agent MCP endpoint.
/// Combines delivery overview, Evidence Check findings, programme budgets
/// (strictly when the token permits commercials), and AI agent activity.
///
/// Never fabricates metrics, costs, or ROI: any missing cost, budget,
/// linkage, or outcome baseline is returned as null with an explicit gap.
/// </summary>
public sealed class ProgrammeAgentQueryService(
    IProgrammeOverviewQueryService overviewService,
    IProgrammeReadRepository programmeRead,
    IEvidenceCheckService evidenceCheck,
    IProgrammeBudgetService budgetService,
    IAgentActivityQueryService agentActivityQuery,
    IAgentActivityRepository agentActivityRepo,
    ISyncStatusQueryService syncStatus,
    TimeProvider clock) : IProgrammeAgentQueryService
{
    public const string CommercialsExcludedNote =
        "Monetary cost, budget, burn and AI spend figures are excluded by this token's scope (programme_agent:read). Create a token with 'Include commercials' enabled to inspect financial data.";

    public async Task<McpProgrammeOverviewResult> GetProgrammeOverviewAsync(
        Guid tenantId,
        bool includeCommercials,
        CancellationToken cancellationToken = default)
    {
        var nowUtc = clock.GetUtcNow().UtcDateTime;
        var today = DateOnly.FromDateTime(nowUtc);
        var defaultScope = new EvidenceScope(
            null,
            null,
            "Whole organisation",
            today.AddDays(-EvidenceScope.DefaultPeriodDays),
            today);

        var overview = await overviewService.BuildOverviewAsync(tenantId, cancellationToken);
        var programmes = await programmeRead.GetProgrammesAsync(tenantId, cancellationToken);
        var projects = await programmeRead.GetProjectsAsync(tenantId, cancellationToken);
        var workstreams = await programmeRead.GetWorkstreamsAsync(tenantId, cancellationToken);
        var workItems = await programmeRead.GetWorkItemsAsync(tenantId, cancellationToken);
        var risks = await programmeRead.GetRisksAsync(tenantId, cancellationToken);
        var issues = await programmeRead.GetIssuesAsync(tenantId, cancellationToken);
        var openAlerts = await programmeRead.CountOpenAlertsAsync(tenantId, null, cancellationToken);
        var evidence = await evidenceCheck.BuildAsync(tenantId, defaultScope, cancellationToken);
        var agentReport = await agentActivityQuery.BuildAsync(tenantId, cancellationToken);

        var budgetsByProgramme = includeCommercials
            ? (await budgetService.BuildBudgetSummaryAsync(tenantId, cancellationToken))
                .ToDictionary(b => b.ProgrammeKey)
            : null;

        var healthByProgramme = overview.ProgrammeHealth.ToDictionary(h => h.ProgrammeKey);
        var evidenceByProject = evidence.Projects.ToDictionary(p => p.Project, StringComparer.OrdinalIgnoreCase);
        var projectsByProgramme = projects.GroupBy(p => p.ProgrammeKey).ToDictionary(g => g.Key, g => g.ToList());
        var workstreamsByProject = workstreams.GroupBy(w => w.ProjectKey).ToDictionary(g => g.Key, g => g.ToList());
        var itemsByWorkstream = workItems.GroupBy(i => i.WorkstreamKey).ToDictionary(g => g.Key, g => g.ToList());
        var programmeNameByKey = programmes.ToDictionary(p => p.ProgrammeKey, p => p.Name);

        var programmeSummaries = programmes.OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase).Select(prog =>
        {
            var progProjects = projectsByProgramme.GetValueOrDefault(prog.ProgrammeKey) ?? [];
            var progWorkstreams = progProjects.SelectMany(p => workstreamsByProject.GetValueOrDefault(p.ProjectKey) ?? []).ToList();
            var progItems = progWorkstreams.SelectMany(w => itemsByWorkstream.GetValueOrDefault(w.WorkstreamKey) ?? []).ToList();
            var counts = CountDelivery(progItems, nowUtc);
            healthByProgramme.TryGetValue(prog.ProgrammeKey, out var health);

            McpProgrammeBudgetInfo? budgetInfo = null;
            if (includeCommercials && budgetsByProgramme is not null && budgetsByProgramme.TryGetValue(prog.ProgrammeKey, out var b))
            {
                budgetInfo = new McpProgrammeBudgetInfo(
                    b.BudgetAmount,
                    b.BudgetCurrency,
                    b.CostToDate,
                    b.BurnPercent,
                    b.UnpricedHours,
                    b.MismatchedCurrencyHours);
            }

            return new McpProgrammeSummary(
                prog.ProgrammeKey,
                prog.Name,
                progProjects.Count,
                progWorkstreams.Count,
                counts.Total,
                counts.Done,
                counts.Blocked,
                counts.Overdue,
                counts.PercentComplete,
                health?.ReviewSignal,
                health?.ReviewReasons,
                budgetInfo);
        }).ToList();

        var projectSummaries = projects.OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase).Select(proj =>
        {
            var projWs = workstreamsByProject.GetValueOrDefault(proj.ProjectKey) ?? [];
            var projItems = projWs.SelectMany(w => itemsByWorkstream.GetValueOrDefault(w.WorkstreamKey) ?? []).ToList();
            var counts = CountDelivery(projItems, nowUtc);
            evidenceByProject.TryGetValue(proj.Name, out var ev);

            return new McpProjectSummary(
                proj.ProjectKey,
                proj.ProgrammeKey,
                programmeNameByKey.GetValueOrDefault(proj.ProgrammeKey, "Unknown programme"),
                proj.Name,
                proj.ExternalId,
                counts.Total,
                counts.Done,
                counts.Blocked,
                counts.Overdue,
                counts.PercentComplete,
                ev?.Readiness.ToString() ?? EvidenceReadiness.NoData.ToString(),
                ev?.EvidenceGaps ?? 0,
                ev?.DeliveryExceptions ?? 0);
        }).ToList();

        var openRisks = risks.Where(r => r.Status != RiskStatus.Closed).ToList();
        var highOpenRisks = openRisks.Count(r => r.Severity is SeverityLevel.High or SeverityLevel.Critical);
        var openIssues = issues.Count(i => i.Status != IssueStatus.Resolved);

        var agentSummary = new McpAgentOverviewSummary(
            agentReport.HasData,
            agentReport.AgentRuns.Count,
            agentReport.HumanRuns.Count,
            agentReport.AgentRuns.Count(r => r.IsLinked),
            agentReport.UnlinkedRuns.Count,
            agentReport.AgentRuns.Count(r => r.Outcome == AgentRunOutcome.MergedWithoutReview),
            agentReport.TotalTokens,
            includeCommercials ? ToMoneyList(agentReport.TotalCosts) : null,
            agentReport.AgentRunsWithCost,
            agentReport.Models.Where(m => m.IsReported).Select(m => m.Model).Distinct(StringComparer.OrdinalIgnoreCase).ToList());

        var dataGaps = new List<string>();
        if (!includeCommercials)
        {
            dataGaps.Add(CommercialsExcludedNote);
        }
        else if (budgetsByProgramme is not null)
        {
            var missingBudgets = budgetsByProgramme.Values.Where(b => b.BudgetAmount is null).Select(b => b.ProgrammeName).ToList();
            if (missingBudgets.Count > 0)
            {
                dataGaps.Add($"No budget set for programme(s): {string.Join(", ", missingBudgets)}. Burn percentage cannot be calculated.");
            }
            var totalUnpriced = budgetsByProgramme.Values.Sum(b => b.UnpricedHours);
            if (totalUnpriced > 0)
            {
                dataGaps.Add($"{totalUnpriced:0.##} logged hour(s) have no staff cost rate, so cost-to-date is understated.");
            }
        }

        if (!agentReport.HasData)
        {
            dataGaps.Add("No AI agent activity has been imported or pushed for this organisation.");
        }
        else if (agentReport.UnlinkedRuns.Count > 0)
        {
            dataGaps.Add($"{agentReport.UnlinkedRuns.Count} of {agentReport.AgentRuns.Count} AI agent run(s) have no work item link, so their contribution cannot be attributed to a project.");
        }

        dataGaps.Add("AssayerHQ records delivery evidence, effort and cost, not monetised business outcomes. ROI cannot be calculated without an external outcome baseline.");

        return new McpProgrammeOverviewResult(
            nowUtc,
            includeCommercials,
            includeCommercials ? null : CommercialsExcludedNote,
            evidence.Readiness.ToString(),
            evidence.ReadinessReason,
            evidence.WorkItems,
            evidence.RecordedHours,
            programmeSummaries,
            projectSummaries,
            evidence.Findings.Take(10).Select(MapFinding).ToList(),
            openRisks.Count,
            highOpenRisks,
            openIssues,
            openAlerts,
            agentSummary,
            dataGaps);
    }

    public async Task<McpProjectDetailResult> GetProjectDetailAsync(
        Guid tenantId,
        string projectQuery,
        bool includeCommercials,
        CancellationToken cancellationToken = default)
    {
        var nowUtc = clock.GetUtcNow().UtcDateTime;
        var cleanQuery = projectQuery?.Trim() ?? string.Empty;
        var projects = await programmeRead.GetProjectsAsync(tenantId, cancellationToken);

        if (string.IsNullOrWhiteSpace(cleanQuery))
        {
            return NotFoundProject(nowUtc, includeCommercials, "A project ID, external ID, or name is required.", projects.Select(p => $"{p.Name} ({p.ProjectKey})").ToList());
        }

        Project? matched = null;
        if (Guid.TryParse(cleanQuery, out var parsedKey))
        {
            matched = projects.FirstOrDefault(p => p.ProjectKey == parsedKey);
        }

        matched ??= projects.FirstOrDefault(p =>
            string.Equals(p.ExternalId, cleanQuery, StringComparison.OrdinalIgnoreCase)
            || string.Equals(p.Name, cleanQuery, StringComparison.OrdinalIgnoreCase));

        if (matched is null)
        {
            var partials = projects
                .Where(p => p.Name.Contains(cleanQuery, StringComparison.OrdinalIgnoreCase)
                            || (p.ExternalId is not null && p.ExternalId.Contains(cleanQuery, StringComparison.OrdinalIgnoreCase)))
                .ToList();

            if (partials.Count == 1)
            {
                matched = partials[0];
            }
            else if (partials.Count > 1)
            {
                return NotFoundProject(
                    nowUtc,
                    includeCommercials,
                    $"Multiple projects matched '{cleanQuery}'. Specify the exact project name or ProjectKey.",
                    partials.Select(p => $"{p.Name} ({p.ProjectKey})").ToList());
            }
            else
            {
                return NotFoundProject(
                    nowUtc,
                    includeCommercials,
                    $"No project matched '{cleanQuery}' in this organisation.",
                    projects.OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase).Take(20).Select(p => $"{p.Name} ({p.ProjectKey})").ToList());
            }
        }

        var programmes = await programmeRead.GetProgrammesAsync(tenantId, cancellationToken);
        var programme = programmes.FirstOrDefault(p => p.ProgrammeKey == matched.ProgrammeKey);
        var workstreams = (await programmeRead.GetWorkstreamsAsync(tenantId, cancellationToken))
            .Where(w => w.ProjectKey == matched.ProjectKey)
            .OrderBy(w => w.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
        var workstreamKeys = workstreams.Select(w => w.WorkstreamKey).ToHashSet();
        var workstreamNameByKey = workstreams.ToDictionary(w => w.WorkstreamKey, w => w.Name);

        var allItems = await programmeRead.GetWorkItemsAsync(tenantId, cancellationToken);
        var projectItems = allItems.Where(i => workstreamKeys.Contains(i.WorkstreamKey)).ToList();
        var counts = CountDelivery(projectItems, nowUtc);
        var inProgress = projectItems.Count(i => i.Stage is WorkItemLifecycleStage.InProgress or WorkItemLifecycleStage.InReview);

        var workstreamSummaries = workstreams.Select(w =>
        {
            var wsItems = projectItems.Where(i => i.WorkstreamKey == w.WorkstreamKey).ToList();
            var wsCounts = CountDelivery(wsItems, nowUtc);
            return new McpWorkstreamSummary(w.WorkstreamKey, w.Name, wsCounts.Total, wsCounts.Done, wsCounts.Blocked, wsCounts.Overdue, wsCounts.PercentComplete);
        }).ToList();

        var milestones = projectItems
            .Where(i => i.IsMilestone)
            .OrderBy(i => i.DueDateUtc ?? DateTime.MaxValue)
            .Select(m =>
            {
                var closed = m.Stage is WorkItemLifecycleStage.Done or WorkItemLifecycleStage.Cancelled;
                var overdue = !closed && m.Stage != WorkItemLifecycleStage.Unmapped && m.DueDateUtc is { } d && d < nowUtc;
                var daysPast = overdue && m.DueDateUtc is { } due ? Math.Max(1, (int)(nowUtc.Date - due.Date).TotalDays) : 0;
                return new McpMilestoneItem(
                    m.Title,
                    workstreamNameByKey.GetValueOrDefault(m.WorkstreamKey, "Unknown"),
                    m.DueDateUtc,
                    m.Stage.ToString(),
                    overdue,
                    daysPast,
                    closed);
            }).ToList();

        var risks = (await programmeRead.GetRisksAsync(tenantId, cancellationToken))
            .Where(r => r.ProjectKey == matched.ProjectKey && r.Status != RiskStatus.Closed)
            .OrderByDescending(r => r.Severity)
            .Select(r => new McpRiskItem(r.RiskKey, r.Title, r.Severity.ToString(), r.Status.ToString(), r.Description))
            .ToList();

        var issues = (await programmeRead.GetIssuesAsync(tenantId, cancellationToken))
            .Where(i => i.ProjectKey == matched.ProjectKey && i.Status != IssueStatus.Resolved)
            .OrderByDescending(i => i.Severity)
            .Select(i => new McpIssueItem(i.IssueKey, i.Title, i.Severity.ToString(), i.Status.ToString()))
            .ToList();

        var today = DateOnly.FromDateTime(nowUtc);
        var evidenceScope = new EvidenceScope(
            matched.ProgrammeKey,
            null,
            programme?.Name ?? matched.Name,
            today.AddDays(-EvidenceScope.DefaultPeriodDays),
            today);
        var evidence = await evidenceCheck.BuildAsync(tenantId, evidenceScope, cancellationToken);
        var projectEvidence = evidence.Projects.FirstOrDefault(p => string.Equals(p.Project, matched.Name, StringComparison.OrdinalIgnoreCase));
        var relevantFindings = evidence.Findings
            .Where(f => f.Records.Any(r => string.Equals(r.Project, matched.Name, StringComparison.OrdinalIgnoreCase)))
            .Select(MapFinding)
            .ToList();

        // Match linked AI agent activity by work item external ID or title
        var agentData = await agentActivityRepo.ReadAsync(tenantId, cancellationToken);
        var agentReport = AgentActivityReportBuilder.Build(agentData);
        var projectExternalIds = projectItems
            .Where(i => !string.IsNullOrWhiteSpace(i.ExternalId))
            .Select(i => i.ExternalId!.Trim())
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var projectTitles = projectItems
            .Select(i => i.Title.Trim())
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var matchedRuns = agentReport.AgentRuns.Where(r =>
            (r.Run.WorkItemExternalId is { } wid && projectExternalIds.Contains(wid.Trim()))
            || (r.WorkItem?.SourceExternalId is { } sid && projectExternalIds.Contains(sid.Trim()))
            || (r.WorkItem?.Title is { } wt && projectTitles.Contains(wt.Trim()))).ToList();

        var matchedRunIds = matchedRuns.Select(r => r.Run.ExternalId).ToHashSet(StringComparer.Ordinal);
        var matchedCostRows = agentData.Costs.Where(c => c.RunExternalId is not null && matchedRunIds.Contains(c.RunExternalId)).ToList();
        var (inTok, outTok, cacheTok, totTok) = SumTokenBreakdown(matchedCostRows);
        var matchedMoney = SumMoneyRows(matchedCostRows);

        var linkedAgentActivity = new McpLinkedAgentActivity(
            matchedRuns.Count,
            matchedRuns.Where(r => r.Run.WorkItemExternalId is not null).Select(r => r.Run.WorkItemExternalId!).Distinct(StringComparer.OrdinalIgnoreCase).Count(),
            matchedRuns.Count(r => r.Outcome == AgentRunOutcome.ReviewedAndMerged),
            matchedRuns.Count(r => r.Outcome == AgentRunOutcome.MergedWithoutReview),
            matchedRuns.Select(r => r.Run.Tool).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToList(),
            matchedRuns.Where(r => !string.IsNullOrWhiteSpace(r.Run.Model)).Select(r => r.Run.Model!).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToList(),
            inTok,
            outTok,
            cacheTok,
            totTok,
            includeCommercials ? matchedMoney : null,
            matchedRuns.Count(r => r.CostRecorded),
            agentReport.UnlinkedRuns.Count,
            matchedRuns.Count > 0
                ? "Matched only where an agent run explicitly states a work item ID or title belonging to this project."
                : "No AI agent runs explicitly reference a work item in this project. Unlinked runs in the organisation are never guessed onto a project.");

        McpProjectFinancials? financials = null;
        McpProgrammeBudgetInfo? programmeBudget = null;
        if (includeCommercials)
        {
            var budgets = await budgetService.BuildBudgetSummaryAsync(tenantId, cancellationToken);
            var progBudget = budgets.FirstOrDefault(b => b.ProgrammeKey == matched.ProgrammeKey);
            if (progBudget is not null)
            {
                programmeBudget = new McpProgrammeBudgetInfo(
                    progBudget.BudgetAmount,
                    progBudget.BudgetCurrency,
                    progBudget.CostToDate,
                    progBudget.BurnPercent,
                    progBudget.UnpricedHours,
                    progBudget.MismatchedCurrencyHours);
            }

            financials = new McpProjectFinancials(
                "Delivery budgets in AssayerHQ are tracked at the parent programme level, not per individual project.",
                programmeBudget,
                matchedMoney);
        }

        // Honest ROI readiness: never fabricate ROI
        var missingForRoi = new List<string>
        {
            "No monetised outcome or value-realisation baseline is recorded in AssayerHQ for this project."
        };
        if (!includeCommercials)
        {
            missingForRoi.Add("Monetary cost, budget and AI spend are excluded by this token's scope (programme_agent:read).");
        }
        else
        {
            if (programmeBudget?.BudgetAmount is null)
                missingForRoi.Add("Parent programme has no budget amount configured.");
            if (programmeBudget is { UnpricedHours: > 0 })
                missingForRoi.Add($"{programmeBudget.UnpricedHours:0.##} logged hour(s) on the parent programme have no staff cost rate.");
            if (matchedRuns.Count > 0 && matchedRuns.Any(r => !r.CostRecorded))
                missingForRoi.Add($"{matchedRuns.Count(r => !r.CostRecorded)} of {matchedRuns.Count} linked AI agent run(s) have no reported monetary cost.");
        }

        if (!agentReport.HasData)
        {
            missingForRoi.Add("No AI agent activity has been imported for this organisation.");
        }
        else
        {
            if (matchedRuns.Count == 0)
                missingForRoi.Add("No AI agent runs are explicitly linked to work items in this project.");
            if (agentReport.UnlinkedRuns.Count > 0)
                missingForRoi.Add($"{agentReport.UnlinkedRuns.Count} AI agent run(s) in this organisation have no work item link and cannot be attributed.");
        }

        return new McpProjectDetailResult(
            true,
            null,
            null,
            nowUtc,
            includeCommercials,
            includeCommercials ? null : CommercialsExcludedNote,
            matched.ProjectKey,
            matched.Name,
            matched.Description,
            matched.ExternalId,
            matched.ProgrammeKey,
            programme?.Name,
            counts.Total,
            counts.Done,
            inProgress,
            counts.Blocked,
            counts.Overdue,
            counts.PercentComplete,
            workstreamSummaries,
            milestones,
            risks,
            issues,
            projectEvidence?.Readiness.ToString() ?? EvidenceReadiness.NoData.ToString(),
            projectEvidence?.EvidenceGaps ?? 0,
            projectEvidence?.DeliveryExceptions ?? 0,
            relevantFindings,
            linkedAgentActivity,
            financials,
            null,
            "NotCalculable",
            missingForRoi);
    }

    public async Task<McpAgentSpendAndUsageResult> GetAgentSpendAndUsageAsync(
        Guid tenantId,
        bool includeCommercials,
        CancellationToken cancellationToken = default)
    {
        var nowUtc = clock.GetUtcNow().UtcDateTime;
        var data = await agentActivityRepo.ReadAsync(tenantId, cancellationToken);
        var report = AgentActivityReportBuilder.Build(data);

        var agentRunIds = report.AgentRuns.Select(r => r.Run.ExternalId).ToHashSet(StringComparer.Ordinal);
        var agentCostRows = data.Costs.Where(c => c.RunExternalId is null || agentRunIds.Contains(c.RunExternalId)).ToList();
        var (inTok, outTok, cacheTok, totTok) = SumTokenBreakdown(agentCostRows);

        var linkedCount = report.AgentRuns.Count(r => r.IsLinked);
        var unlinkedCount = report.UnlinkedRuns.Count;
        decimal? unlinkedShare = report.AgentRuns.Count > 0
            ? Math.Round(100m * unlinkedCount / report.AgentRuns.Count, 1)
            : null;

        var costsByRunId = data.Costs
            .Where(c => c.RunExternalId is not null)
            .GroupBy(c => c.RunExternalId!, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);

        var byTool = report.Tools.Select(t =>
        {
            var toolCosts = report.AgentRuns
                .Where(r => string.Equals(r.Run.Tool, t.Tool, StringComparison.OrdinalIgnoreCase))
                .SelectMany(r => costsByRunId.GetValueOrDefault(r.Run.ExternalId) ?? [])
                .ToList();
            return new McpAgentToolBreakdown(
                t.Tool,
                t.Runs,
                t.Completed,
                t.Linked,
                t.ReviewedAndMerged,
                t.MergedWithoutReview,
                t.Tokens,
                includeCommercials ? SumMoneyRows(toolCosts) : null);
        }).ToList();

        var byModel = report.Models.Select(m =>
        {
            var modelRunIds = report.AgentRuns
                .Where(r => m.IsReported
                    ? string.Equals(r.Run.Model?.Trim(), m.Model, StringComparison.OrdinalIgnoreCase)
                    : string.IsNullOrWhiteSpace(r.Run.Model))
                .Select(r => r.Run.ExternalId)
                .ToHashSet(StringComparer.Ordinal);
            var modelCosts = data.Costs.Where(c => c.RunExternalId is not null && modelRunIds.Contains(c.RunExternalId)).ToList();
            var (mIn, mOut, mCache, mTot) = SumTokenBreakdown(modelCosts);
            return new McpAgentModelBreakdown(
                m.Model,
                m.IsReported,
                m.Runs,
                m.Tools,
                mIn,
                mOut,
                mCache,
                mTot ?? m.Tokens,
                includeCommercials ? ToMoneyList(m.Costs) : null);
        }).ToList();

        var byWorkspace = data.Costs
            .GroupBy(c => string.IsNullOrWhiteSpace(c.Workspace) ? "Not reported" : c.Workspace.Trim(), StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(g => g.Count())
            .ThenBy(g => g.Key, StringComparer.OrdinalIgnoreCase)
            .Select(g =>
            {
                var rows = g.ToList();
                var (wIn, wOut, wCache, wTot) = SumTokenBreakdown(rows);
                return new McpAgentWorkspaceBreakdown(
                    g.Key,
                    rows.Count,
                    wIn,
                    wOut,
                    wCache,
                    wTot,
                    includeCommercials ? SumMoneyRows(rows) : null);
            }).ToList();

        var mergedWithoutReviewDetails = report.AgentRuns
            .Where(r => r.Outcome == AgentRunOutcome.MergedWithoutReview)
            .Select(r => new McpUnreviewedMergeItem(
                r.Run.ExternalId,
                r.Run.Tool,
                r.Run.Model,
                r.Run.WorkItemExternalId,
                r.Artifacts.Where(a => !string.IsNullOrWhiteSpace(a.Reference)).Select(a => a.Reference!).ToList()))
            .ToList();

        return new McpAgentSpendAndUsageResult(
            nowUtc,
            includeCommercials,
            includeCommercials ? null : CommercialsExcludedNote,
            report.HasData,
            report.Imports.Count,
            report.Imports.Count > 0 ? report.Imports.Max(i => i.ImportedAtUtc) : null,
            report.AgentRuns.Count,
            report.HumanRuns.Count,
            linkedCount,
            unlinkedCount,
            unlinkedShare,
            inTok,
            outTok,
            cacheTok,
            totTok ?? report.TotalTokens,
            includeCommercials ? ToMoneyList(report.TotalCosts) : null,
            report.AgentRunsWithCost,
            report.AgentRuns.Count - report.AgentRunsWithCost,
            byTool,
            byModel,
            byWorkspace,
            report.AgentRuns.Count(r => r.Outcome == AgentRunOutcome.ReviewedAndMerged),
            mergedWithoutReviewDetails.Count,
            report.AgentRuns.Count(r => r.Outcome == AgentRunOutcome.ChangeNotMerged),
            report.AgentRuns.Count(r => r.Outcome == AgentRunOutcome.NoChangeRecorded),
            mergedWithoutReviewDetails,
            report.Gaps.Select(MapAgentGap).ToList());
    }

    public async Task<McpProgrammeEvidenceGapsResult> GetProgrammeEvidenceGapsAsync(
        Guid tenantId,
        bool includeCommercials,
        CancellationToken cancellationToken = default)
    {
        var nowUtc = clock.GetUtcNow().UtcDateTime;
        var today = DateOnly.FromDateTime(nowUtc);
        var scope = new EvidenceScope(null, null, "Whole organisation", today.AddDays(-EvidenceScope.DefaultPeriodDays), today);

        var evidence = await evidenceCheck.BuildAsync(tenantId, scope, cancellationToken);
        var agentReport = await agentActivityQuery.BuildAsync(tenantId, cancellationToken);
        var sources = await syncStatus.GetPublicationStatesAsync(tenantId);

        var commercialGaps = new List<McpCommercialOrRoiGap>
        {
            new(
                "missing-outcome-baseline",
                "ROI",
                "No monetised outcome baseline recorded",
                "AssayerHQ captures verified delivery evidence, effort and cost, not realised business value. Any ROI claim requires an external outcome baseline.")
        };

        if (!includeCommercials)
        {
            commercialGaps.Add(new McpCommercialOrRoiGap(
                "commercials-excluded-by-token",
                "Scope",
                "Commercial data excluded by token scope",
                CommercialsExcludedNote));
        }
        else
        {
            var budgets = await budgetService.BuildBudgetSummaryAsync(tenantId, cancellationToken);
            foreach (var b in budgets.Where(x => x.BudgetAmount is null))
            {
                commercialGaps.Add(new McpCommercialOrRoiGap(
                    $"missing-budget-{b.ProgrammeKey:N}",
                    "Budget",
                    $"No budget configured for '{b.ProgrammeName}'",
                    "BudgetAmount is null, so burn percentage cannot be calculated for this programme."));
            }

            foreach (var b in budgets.Where(x => x.UnpricedHours > 0))
            {
                commercialGaps.Add(new McpCommercialOrRoiGap(
                    $"unpriced-hours-{b.ProgrammeKey:N}",
                    "Cost",
                    $"Unpriced hours on '{b.ProgrammeName}'",
                    $"{b.UnpricedHours:0.##} logged hour(s) have no staff cost rate, leaving cost-to-date incomplete."));
            }

            foreach (var b in budgets.Where(x => x.MismatchedCurrencyHours > 0))
            {
                commercialGaps.Add(new McpCommercialOrRoiGap(
                    $"currency-mismatch-{b.ProgrammeKey:N}",
                    "Cost",
                    $"Currency mismatch on '{b.ProgrammeName}'",
                    $"{b.MismatchedCurrencyHours:0.##} logged hour(s) are priced in a different currency from the programme budget ({b.BudgetCurrency})."));
            }
        }

        if (!agentReport.HasData)
        {
            commercialGaps.Add(new McpCommercialOrRoiGap(
                "no-agent-imports",
                "AgentActivity",
                "No AI agent activity imported",
                "No local collector pushes or vendor CSV/JSONL imports exist for this organisation."));
        }
        else
        {
            var latestImport = agentReport.Imports.Max(i => i.ImportedAtUtc);
            if (nowUtc - latestImport > TimeSpan.FromDays(7))
            {
                commercialGaps.Add(new McpCommercialOrRoiGap(
                    "stale-agent-import",
                    "Freshness",
                    "AI agent activity import is more than 7 days old",
                    $"Latest agent activity import was on {latestImport:yyyy-MM-dd HH:mm} UTC."));
            }
        }

        foreach (var src in sources.Where(s => s.LastRunFailed || s.LastPublishedAtUtc is null))
        {
            commercialGaps.Add(new McpCommercialOrRoiGap(
                $"source-state-{src.Source}",
                "Freshness",
                src.LastRunFailed ? $"Latest sync failed for {src.DisplayName}" : $"No published sync yet for {src.DisplayName}",
                src.LastRunFailed
                    ? $"The most recent sync run for {src.DisplayName} failed; delivery data from this source may be stale."
                    : $"{src.DisplayName} has not published a sync for this organisation."));
        }

        return new McpProgrammeEvidenceGapsResult(
            nowUtc,
            includeCommercials,
            includeCommercials ? null : CommercialsExcludedNote,
            evidence.Readiness.ToString(),
            evidence.ReadinessReason,
            evidence.Findings.Select(MapFinding).ToList(),
            agentReport.Gaps.Select(MapAgentGap).ToList(),
            commercialGaps);
    }

    private static McpProjectDetailResult NotFoundProject(
        DateTime nowUtc,
        bool includeCommercials,
        string error,
        IReadOnlyList<string> candidates) =>
        new(
            false,
            error,
            candidates,
            nowUtc,
            includeCommercials,
            includeCommercials ? null : CommercialsExcludedNote,
            null, null, null, null, null, null,
            0, 0, 0, 0, 0, 0,
            [], [], [], [],
            null, 0, 0, [],
            null, null,
            null,
            "NotCalculable",
            [error]);

    private static (int Total, int Done, int Blocked, int Overdue, int PercentComplete) CountDelivery(
        IReadOnlyList<WorkItem> items,
        DateTime nowUtc)
    {
        var active = items.Where(i => i.Stage != WorkItemLifecycleStage.Cancelled).ToList();
        var total = active.Count;
        var done = active.Count(i => i.Stage == WorkItemLifecycleStage.Done);
        var blocked = active.Count(i => i.Stage == WorkItemLifecycleStage.Blocked);
        var overdue = active.Count(i =>
            i.Stage != WorkItemLifecycleStage.Done
            && i.Stage != WorkItemLifecycleStage.Unmapped
            && i.DueDateUtc is { } due
            && due < nowUtc);
        var pct = total > 0 ? (int)Math.Round(100.0 * done / total) : 0;
        return (total, done, blocked, overdue, pct);
    }

    private static McpEvidenceFindingItem MapFinding(EvidenceFinding f) =>
        new(
            f.Key,
            f.Category.ToString(),
            f.Severity.ToString(),
            f.Title,
            f.WhyItMatters,
            f.Numerator,
            f.Denominator,
            f.Unit,
            f.IsMaterial,
            f.Records.Take(5).Select(r => new McpEvidenceRecordRef(r.Project, r.Source, r.ExternalId, r.Title, r.Detail)).ToList());

    private static McpAgentGapItem MapAgentGap(AgentActivityGap g) =>
        new(g.Key, g.Title, g.WhyItMatters, g.Count, g.OutOf, g.CostRelated, g.Examples);

    private static IReadOnlyList<McpMoneyFigure> ToMoneyList(IReadOnlyList<(decimal Amount, string Currency)> costs) =>
        costs.Select(c => new McpMoneyFigure(c.Amount, c.Currency)).ToList();

    private static IReadOnlyList<McpMoneyFigure> SumMoneyRows(IReadOnlyList<AgentCost> rows) =>
        rows.Where(c => c.Amount.HasValue && !string.IsNullOrWhiteSpace(c.Currency))
            .GroupBy(c => c.Currency!.Trim().ToUpperInvariant(), StringComparer.Ordinal)
            .OrderBy(g => g.Key, StringComparer.Ordinal)
            .Select(g => new McpMoneyFigure(g.Sum(c => c.Amount!.Value), g.Key))
            .ToList();

    private static (long? Input, long? Output, long? Cached, long? Total) SumTokenBreakdown(IReadOnlyList<AgentCost> rows)
    {
        var hasIn = rows.Any(c => c.InputTokens.HasValue);
        var hasOut = rows.Any(c => c.OutputTokens.HasValue);
        var hasCache = rows.Any(c => c.CachedTokens.HasValue);
        long? input = hasIn ? rows.Sum(c => c.InputTokens ?? 0L) : null;
        long? output = hasOut ? rows.Sum(c => c.OutputTokens ?? 0L) : null;
        long? cached = hasCache ? rows.Sum(c => c.CachedTokens ?? 0L) : null;
        long? total = (hasIn || hasOut || hasCache) ? (input ?? 0L) + (output ?? 0L) + (cached ?? 0L) : null;
        return (input, output, cached, total);
    }
}
