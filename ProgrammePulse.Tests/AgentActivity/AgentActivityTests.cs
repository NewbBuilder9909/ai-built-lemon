using ProgrammePulse.Models.AgentActivity;
using ProgrammePulse.Services.AgentActivity;

namespace ProgrammePulse.Tests.AgentActivity;

public class AgentActivityTests
{
    private static AgentActivityReport DemoReport()
    {
        var parsed = AgentActivityParser.Parse(AgentActivityDemo.Json);
        Assert.True(parsed.IsValid, string.Join("; ", parsed.Errors));
        var d = parsed.Document!;
        var data = new AgentActivityData(d.WorkItems, d.Runs, d.Interactions, d.Costs, d.Artifacts, d.Decisions,
            [new AgentActivityImportSummary(Guid.NewGuid(), AgentActivityDemo.FileName, d.SourceTenantLabel, d.AsOfUtc, d.HasInteractions, d.HasCosts, d.Runs.Count, DateTime.UtcNow)]);
        return AgentActivityReportBuilder.Build(data);
    }

    [Fact]
    public void The_offline_agent_delivery_fixture_shape_is_read()
    {
        var json = File.ReadAllText(Path.Combine(ProgrammePulse.Tests.Architecture.SourceTree.Root, "scripts", "agent-delivery-fixture.json"));
        var parsed = AgentActivityParser.Parse(json);

        Assert.True(parsed.IsValid, string.Join("; ", parsed.Errors));
        Assert.Equal(3, parsed.Document!.Runs.Count);
        Assert.Equal(2, parsed.Document.Runs.Count(r => r.IsAgent));
        Assert.False(parsed.Document.HasCosts);
        Assert.False(parsed.Document.HasInteractions);
    }

    [Fact]
    public void Fields_outside_the_allow_list_are_dropped_and_reported()
    {
        var parsed = AgentActivityParser.Parse("""
            { "schemaVersion": 1, "runs": [ { "id": "R-1", "source": "Codex", "actorType": "agent", "prompt": "secret prompt text" } ],
              "interactions": [ { "id": "I-1", "runId": "R-1", "kind": "prompt", "transcript": "secret transcript" } ] }
            """);

        Assert.True(parsed.IsValid);
        Assert.Contains(parsed.Document!.Notes, n => n.StartsWith("2 fields"));
        var stored = AgentActivityParser.ToAllowListedJson(parsed.Document);
        Assert.DoesNotContain("secret", stored);
    }

    [Fact]
    public void An_invalid_actor_type_rejects_the_file()
    {
        var parsed = AgentActivityParser.Parse("""{ "runs": [ { "id": "R-1", "source": "Codex", "actorType": "robot" } ] }""");
        Assert.False(parsed.IsValid);
    }

    [Fact]
    public void The_demo_separates_agent_runs_from_runs_by_people()
    {
        var report = DemoReport();
        Assert.Equal(11, report.AgentRuns.Count);
        Assert.Equal(2, report.HumanRuns.Count);
        Assert.Equal(4, report.Tools.Count);
    }

    [Fact]
    public void A_run_is_linked_only_when_the_export_says_so()
    {
        var report = DemoReport();
        Assert.Equal(["R-05", "R-11"], report.UnlinkedRuns.Select(r => r.Run.ExternalId).Order().ToArray());
    }

    [Fact]
    public void A_change_merged_with_no_review_is_a_gap()
    {
        var report = DemoReport();
        var r2 = report.AgentRuns.Single(r => r.Run.ExternalId == "R-02");
        Assert.Equal(AgentRunOutcome.MergedWithoutReview, r2.Outcome);
        Assert.Equal(AgentRunOutcome.ReviewedAndMerged, report.AgentRuns.Single(r => r.Run.ExternalId == "R-01").Outcome);
        Assert.Equal(AgentRunOutcome.ChangeNotMerged, report.AgentRuns.Single(r => r.Run.ExternalId == "R-05").Outcome);

        var gap = report.Gaps.Single(g => g.Key == "merged-without-review");
        Assert.Equal(1, gap.Count);
    }

    [Fact]
    public void A_run_with_no_cost_record_is_unknown_not_zero()
    {
        var report = DemoReport();
        var r13 = report.AgentRuns.Single(r => r.Run.ExternalId == "R-13");
        Assert.False(r13.CostRecorded);
        Assert.Null(r13.Tokens);

        // Tokens reported without money: tokens known, money unknown.
        var r4 = report.AgentRuns.Single(r => r.Run.ExternalId == "R-04");
        Assert.Equal(54300, r4.Tokens);
        Assert.Empty(r4.Costs);

        var loose = report.Gaps.Single(g => g.Key == "cost-without-work-item");
        Assert.Contains(loose.Examples, e => e.Contains("C-11"));
        Assert.Contains(loose.Examples, e => e.Contains("R-05"));
    }

    [Fact]
    public void Interaction_counts_are_metadata_per_run()
    {
        var report = DemoReport();
        var r1 = report.AgentRuns.Single(r => r.Run.ExternalId == "R-01");
        Assert.Equal(6, r1.Interactions);
        Assert.Contains("2 tool calls", r1.InteractionKinds);
        Assert.Equal(0, report.AgentRuns.Single(r => r.Run.ExternalId == "R-11").Interactions);
    }
}
