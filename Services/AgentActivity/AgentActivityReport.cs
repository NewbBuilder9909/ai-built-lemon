using ProgrammePulse.Models.AgentActivity;

namespace ProgrammePulse.Services.AgentActivity;

public enum AgentRunOutcome
{
    /// <summary>The run produced no artifact the export records.</summary>
    NoChangeRecorded,
    /// <summary>An artifact is recorded, but no merge or release decision is.</summary>
    ChangeNotMerged,
    ReviewedAndMerged,
    /// <summary>Merged or released, and no review decision is recorded against the change.</summary>
    MergedWithoutReview
}

public sealed record AgentRunRow(
    AgentRun Run,
    AgentWorkItem? WorkItem,
    bool WorkItemStatedButMissing,
    int? Interactions,
    string InteractionKinds,
    long? Tokens,
    IReadOnlyList<(decimal Amount, string Currency)> Costs,
    bool CostRecorded,
    IReadOnlyList<AgentArtifact> Artifacts,
    IReadOnlyList<AgentDecision> Decisions,
    AgentRunOutcome Outcome)
{
    public TimeSpan? Duration => Run.StartedUtc is { } s && Run.CompletedUtc is { } c && c >= s ? c - s : null;
    public bool IsLinked => Run.WorkItemExternalId is not null;
}

public sealed record AgentToolSummary(string Tool, int Runs, int Completed, int Linked, int ReviewedAndMerged, int MergedWithoutReview, long? Tokens);

public sealed record AgentModelSummary(string Model, bool IsReported, int Runs, string Tools, long? Tokens, IReadOnlyList<(decimal Amount, string Currency)> Costs);

public sealed record AgentWorkItemSummary(
    string ExternalId,
    string Label,
    int AgentRuns,
    string Tools,
    long? Tokens,
    IReadOnlyList<(decimal Amount, string Currency)> Costs,
    int RunsWithCost);

/// <summary>A gap in the evidence, in the style of the Evidence Check: what is missing, not a score.</summary>
public sealed record AgentActivityGap(string Key, string Title, string WhyItMatters, int Count, int OutOf, IReadOnlyList<string> Examples, bool CostRelated = false);

public sealed record AgentActivityReport(
    IReadOnlyList<AgentRunRow> AgentRuns,
    IReadOnlyList<AgentRunRow> HumanRuns,
    IReadOnlyList<AgentToolSummary> Tools,
    IReadOnlyList<AgentModelSummary> Models,
    IReadOnlyList<AgentWorkItemSummary> WorkItems,
    IReadOnlyList<AgentRunRow> UnlinkedRuns,
    IReadOnlyList<AgentActivityGap> Gaps,
    IReadOnlyList<AgentActivityImportSummary> Imports,
    bool InteractionsReported,
    bool CostsReported,
    long? TotalTokens,
    IReadOnlyList<(decimal Amount, string Currency)> TotalCosts,
    int AgentRunsWithCost)
{
    public bool HasData => Imports.Count > 0;
}

/// <summary>
/// Gold: turns the imported Silver records into the Agent activity page.
/// Pure, so every rule below is unit-tested without a database:
/// <list type="bullet">
/// <item>A run is linked to a work item only when the export states it.</item>
/// <item>Missing means unknown, never zero: a run with no cost record has unknown cost.</item>
/// <item>Agents are tools. Nothing here is attributed to a person.</item>
/// <item>Tokens are never turned into hours.</item>
/// </list>
/// </summary>
public static class AgentActivityReportBuilder
{
    private static readonly HashSet<string> MergedStatuses = new(StringComparer.OrdinalIgnoreCase) { "merged", "deployed", "released" };

    public static AgentActivityReport Build(AgentActivityData data)
    {
        var workItems = data.WorkItems.ToDictionary(w => w.ExternalId, StringComparer.Ordinal);
        var interactionsReported = data.Imports.Any(i => i.HasInteractions) || data.Interactions.Count > 0;
        var costsReported = data.Imports.Any(i => i.HasCosts) || data.Costs.Count > 0;

        var artifactsByRun = data.Artifacts.Where(a => a.RunExternalId is not null)
            .GroupBy(a => a.RunExternalId!, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);
        var decisionsByArtifact = data.Decisions.Where(d => d.ArtifactExternalId is not null)
            .GroupBy(d => d.ArtifactExternalId!, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);
        var interactionsByRun = data.Interactions.GroupBy(x => x.RunExternalId, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);
        var costsByRun = data.Costs.Where(c => c.RunExternalId is not null)
            .GroupBy(c => c.RunExternalId!, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);

        var rows = data.Runs.Select(run =>
        {
            var artifacts = artifactsByRun.GetValueOrDefault(run.ExternalId) ?? [];
            var decisions = artifacts.SelectMany(a => decisionsByArtifact.GetValueOrDefault(a.ExternalId) ?? []).ToList();
            var interactions = interactionsByRun.GetValueOrDefault(run.ExternalId) ?? [];
            var costs = costsByRun.GetValueOrDefault(run.ExternalId) ?? [];
            AgentWorkItem? item = null;
            var statedMissing = false;
            if (run.WorkItemExternalId is { } wid)
            {
                statedMissing = !workItems.TryGetValue(wid, out item);
            }

            return new AgentRunRow(
                run,
                item,
                statedMissing,
                interactionsReported ? interactions.Count : null,
                string.Join(", ", interactions.Where(x => x.Kind is not null).GroupBy(x => x.Kind!).OrderBy(g => g.Key, StringComparer.Ordinal)
                    .Select(g => $"{g.Count()} {KindLabel(g.Key, g.Count())}")),
                SumTokens(costs),
                SumMoney(costs),
                costs.Count > 0,
                artifacts,
                decisions,
                Outcome(artifacts, decisions));
        }).ToList();

        var agents = rows.Where(r => r.Run.IsAgent).OrderByDescending(r => r.Run.StartedUtc ?? DateTime.MinValue).ThenBy(r => r.Run.ExternalId, StringComparer.Ordinal).ToList();
        var humans = rows.Where(r => !r.Run.IsAgent).ToList();

        var tools = agents.GroupBy(r => r.Run.Tool, StringComparer.OrdinalIgnoreCase)
            .Select(g => new AgentToolSummary(g.Key, g.Count(),
                g.Count(r => r.Run.Status == "completed"),
                g.Count(r => r.IsLinked),
                g.Count(r => r.Outcome == AgentRunOutcome.ReviewedAndMerged),
                g.Count(r => r.Outcome == AgentRunOutcome.MergedWithoutReview),
                SumTokens(g.SelectMany(r => costsByRun.GetValueOrDefault(r.Run.ExternalId) ?? []).ToList())))
            .OrderByDescending(t => t.Runs).ThenBy(t => t.Tool, StringComparer.OrdinalIgnoreCase).ToList();

        // Work items: agent runs linked to them, plus costs the export recorded straight against the work item.
        var directCosts = data.Costs.Where(c => c.RunExternalId is null && c.WorkItemExternalId is not null)
            .GroupBy(c => c.WorkItemExternalId!, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);
        var itemIds = agents.Where(r => r.Run.WorkItemExternalId is not null).Select(r => r.Run.WorkItemExternalId!)
            .Concat(directCosts.Keys).Distinct(StringComparer.Ordinal);
        var items = itemIds.Select(id =>
        {
            var linked = agents.Where(r => r.Run.WorkItemExternalId == id).ToList();
            var costs = linked.SelectMany(r => costsByRun.GetValueOrDefault(r.Run.ExternalId) ?? []).Concat(directCosts.GetValueOrDefault(id) ?? []).ToList();
            var label = workItems.TryGetValue(id, out var w)
                ? $"{(w.SourceExternalId ?? id)}{(w.Title is null ? "" : " · " + w.Title)}"
                : $"{id} (not in the imported work items)";
            return new AgentWorkItemSummary(id, label, linked.Count,
                string.Join(", ", linked.Select(r => r.Run.Tool).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase)),
                SumTokens(costs), SumMoney(costs),
                linked.Count(r => r.CostRecorded) + (directCosts.ContainsKey(id) ? 1 : 0));
        }).OrderBy(i => i.Label, StringComparer.OrdinalIgnoreCase).ToList();

        var unlinked = agents.Where(r => !r.IsLinked).ToList();
        var gaps = Gaps(agents, data, costsReported);
        // Costs on agent runs, costs recorded straight against a work item, and costs that name no run at all.
        var agentCosts = agents.SelectMany(r => costsByRun.GetValueOrDefault(r.Run.ExternalId) ?? []).Concat(directCosts.Values.SelectMany(x => x))
            .Concat(data.Costs.Where(c => c.RunExternalId is null && c.WorkItemExternalId is null)).ToList();

        var models = agents
            .GroupBy(r => string.IsNullOrWhiteSpace(r.Run.Model) ? "" : r.Run.Model.Trim(), StringComparer.OrdinalIgnoreCase)
            .Select(g => new AgentModelSummary(
                g.Key.Length == 0 ? "Unknown (not reported)" : g.First().Run.Model!.Trim(),
                g.Key.Length > 0,
                g.Count(),
                string.Join(", ", g.Select(r => r.Run.Tool).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(t => t, StringComparer.OrdinalIgnoreCase)),
                SumTokens(g.SelectMany(r => costsByRun.GetValueOrDefault(r.Run.ExternalId) ?? []).ToList()),
                SumMoney(g.SelectMany(r => costsByRun.GetValueOrDefault(r.Run.ExternalId) ?? []).ToList())))
            .OrderByDescending(m => m.IsReported)
            .ThenByDescending(m => m.Runs)
            .ThenBy(m => m.Model, StringComparer.OrdinalIgnoreCase)
            .ToList();

        return new AgentActivityReport(agents, humans, tools, models, items, unlinked, gaps, data.Imports, interactionsReported, costsReported,
            SumTokens(agentCosts), SumMoney(agentCosts), agents.Count(r => r.CostRecorded));
    }

    private static AgentRunOutcome Outcome(List<AgentArtifact> artifacts, List<AgentDecision> decisions)
    {
        if (artifacts.Count == 0) return AgentRunOutcome.NoChangeRecorded;
        var merged = decisions.Any(d => (d.Kind is "merge" or "release") && d.Status is not null && MergedStatuses.Contains(d.Status));
        if (!merged) return AgentRunOutcome.ChangeNotMerged;
        var reviewed = decisions.Any(d => d.Kind == "review");
        return reviewed ? AgentRunOutcome.ReviewedAndMerged : AgentRunOutcome.MergedWithoutReview;
    }

    private static List<AgentActivityGap> Gaps(List<AgentRunRow> agents, AgentActivityData data, bool costsReported)
    {
        var gaps = new List<AgentActivityGap>();
        var n = agents.Count;

        var unreviewed = agents.Where(r => r.Outcome == AgentRunOutcome.MergedWithoutReview).ToList();
        gaps.Add(new AgentActivityGap("merged-without-review", "Agent-produced change merged with no review recorded",
            "A change an agent produced and that reached the main branch without a recorded review has had no second pair of eyes on the evidence.",
            unreviewed.Count, agents.Count(r => r.Outcome is AgentRunOutcome.ReviewedAndMerged or AgentRunOutcome.MergedWithoutReview),
            unreviewed.Select(Describe).ToList()));

        var unlinked = agents.Where(r => !r.IsLinked).ToList();
        gaps.Add(new AgentActivityGap("unlinked-run", "Agent run not linked to a work item",
            "Without a stated link, the run's effort and cost can't be set beside the delivery work it served.",
            unlinked.Count, n, unlinked.Select(Describe).ToList()));

        if (costsReported)
        {
            var agentRunIds = agents.Select(r => r.Run.ExternalId).ToHashSet(StringComparer.Ordinal);
            var linkedRunIds = agents.Where(r => r.IsLinked).Select(r => r.Run.ExternalId).ToHashSet(StringComparer.Ordinal);
            var looseCosts = data.Costs.Where(c =>
                c.WorkItemExternalId is null && (c.RunExternalId is null || !linkedRunIds.Contains(c.RunExternalId))
                && (c.RunExternalId is null || agentRunIds.Contains(c.RunExternalId))).ToList();
            gaps.Add(new AgentActivityGap("cost-without-work-item", "Agent cost recorded against no work item",
                "A cost that reaches neither a work item nor a run linked to one can't be set against the delivery it paid for.",
                looseCosts.Count, data.Costs.Count, looseCosts.Select(c => c.RunExternalId is null ? $"Cost {c.ExternalId}" : $"Cost {c.ExternalId} (run {c.RunExternalId})").ToList(),
                CostRelated: true));

            var noCost = agents.Where(r => !r.CostRecorded).ToList();
            gaps.Add(new AgentActivityGap("run-without-cost", "Agent run with no cost recorded",
                "The source reported no tokens or money for this run, so its cost is unknown. It is not counted as zero.",
                noCost.Count, n, noCost.Select(Describe).ToList(), CostRelated: true));
        }

        var unfinished = agents.Where(r => r.Run.Status is not null && r.Run.Status != "completed").ToList();
        gaps.Add(new AgentActivityGap("not-completed", "Agent run that did not complete",
            "A failed, blocked or cancelled run may still have cost time or money without producing a change.",
            unfinished.Count, n, unfinished.Select(r => $"{Describe(r)} ({r.Run.Status})").ToList()));

        return gaps;
    }

    private static string Describe(AgentRunRow r) => $"{r.Run.ExternalId} · {r.Run.Tool}";

    private static string KindLabel(string kind, int count) => kind switch
    {
        "prompt" => count == 1 ? "prompt" : "prompts",
        "tool" or "toolcall" or "tool_call" => count == 1 ? "tool call" : "tool calls",
        "reply" or "response" => count == 1 ? "reply" : "replies",
        "review" => count == 1 ? "review" : "reviews",
        _ => kind
    };

    private static long? SumTokens(IReadOnlyList<AgentCost> costs)
    {
        var known = costs.Where(c => c.InputTokens is not null || c.OutputTokens is not null || c.CachedTokens is not null).ToList();
        return known.Count == 0 ? null : known.Sum(c => (c.InputTokens ?? 0) + (c.OutputTokens ?? 0) + (c.CachedTokens ?? 0));
    }

    private static IReadOnlyList<(decimal Amount, string Currency)> SumMoney(IReadOnlyList<AgentCost> costs) =>
        costs.Where(c => c.Amount is not null && c.Currency is not null)
            .GroupBy(c => c.Currency!, StringComparer.OrdinalIgnoreCase)
            .Select(g => (g.Sum(c => c.Amount!.Value), g.Key.ToUpperInvariant()))
            .OrderBy(x => x.Item2, StringComparer.Ordinal).ToList();
}
