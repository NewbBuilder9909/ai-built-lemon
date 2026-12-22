namespace ProgrammePulse.Services.AgentActivity;

/// <summary>
/// A fictional agent activity export for the Northstar Digital demo tenant:
/// Codex, Claude, Copilot and Cursor runs across its programmes, with
/// interactions, costs, pull requests and review decisions. Every id, name
/// and URL is invented. It includes the gaps the page is built to show: a
/// change merged with no review, runs linked to no work item, a cost
/// recorded against no work item, a run with no cost, and a failed run.
/// </summary>
public static class AgentActivityDemo
{
    public const string FileName = "northstar-agent-activity-demo.json";

    public const string Json = """
    {
      "schemaVersion": 1,
      "tenantId": "northstar-demo",
      "asOfUtc": "2026-12-18T17:00:00Z",
      "workItems": [
        { "id": "W-1", "tenantId": "northstar-demo", "source": "ClickUp", "connectionId": "clickup-main", "externalId": "CU-101", "title": "Capacity forecast" },
        { "id": "W-2", "tenantId": "northstar-demo", "source": "Jira", "connectionId": "jira-main", "externalId": "HH-214", "title": "HL7 message validation" },
        { "id": "W-3", "tenantId": "northstar-demo", "source": "Jira", "connectionId": "jira-main", "externalId": "KI-088", "title": "Renewal reminder emails" },
        { "id": "W-4", "tenantId": "northstar-demo", "source": "Jira", "connectionId": "jira-main", "externalId": "CT-057", "title": "Support allowance report" },
        { "id": "W-5", "tenantId": "northstar-demo", "source": "ClickUp", "connectionId": "clickup-main", "externalId": "CU-140", "title": "Accessibility fixes for booking form" },
        { "id": "W-6", "tenantId": "northstar-demo", "source": "Jira", "connectionId": "jira-main", "externalId": "HH-230", "title": "Patient portal sign-in audit" }
      ],
      "runs": [
        { "id": "R-01", "source": "Codex", "connectionId": "codex-team", "externalId": "run-01", "workItemId": "W-1", "actorType": "agent", "status": "completed", "startedUtc": "2026-12-07T09:00:00Z", "completedUtc": "2026-12-07T09:42:00Z" },
        { "id": "R-02", "source": "Claude", "connectionId": "claude-team", "externalId": "run-02", "workItemId": "W-2", "actorType": "agent", "status": "completed", "startedUtc": "2026-12-08T10:15:00Z", "completedUtc": "2026-12-08T11:05:00Z" },
        { "id": "R-03", "source": "human", "connectionId": "team-health", "externalId": "run-03", "workItemId": "W-2", "actorType": "human", "status": "completed", "startedUtc": "2026-12-08T13:00:00Z", "completedUtc": "2026-12-08T15:30:00Z" },
        { "id": "R-04", "source": "Copilot", "connectionId": "copilot-team", "externalId": "run-04", "workItemId": "W-3", "actorType": "agent", "status": "completed", "startedUtc": "2026-12-09T08:30:00Z", "completedUtc": "2026-12-09T08:55:00Z" },
        { "id": "R-05", "source": "Codex", "connectionId": "codex-team", "externalId": "run-05", "actorType": "agent", "status": "completed", "startedUtc": "2026-12-09T14:00:00Z", "completedUtc": "2026-12-09T14:50:00Z" },
        { "id": "R-06", "source": "Cursor", "connectionId": "cursor-team", "externalId": "run-06", "workItemId": "W-4", "actorType": "agent", "status": "failed", "startedUtc": "2026-12-10T09:10:00Z", "completedUtc": "2026-12-10T09:35:00Z" },
        { "id": "R-07", "source": "Claude", "connectionId": "claude-team", "externalId": "run-07", "workItemId": "W-4", "actorType": "agent", "status": "completed", "startedUtc": "2026-12-10T11:00:00Z", "completedUtc": "2026-12-10T12:20:00Z" },
        { "id": "R-08", "source": "Codex", "connectionId": "codex-team", "externalId": "run-08", "workItemId": "W-5", "actorType": "agent", "status": "completed", "startedUtc": "2026-12-11T09:00:00Z", "completedUtc": "2026-12-11T09:25:00Z" },
        { "id": "R-09", "source": "human", "connectionId": "team-insurance", "externalId": "run-09", "workItemId": "W-3", "actorType": "human", "status": "completed", "startedUtc": "2026-12-11T10:00:00Z", "completedUtc": "2026-12-11T12:00:00Z" },
        { "id": "R-10", "source": "Cursor", "connectionId": "cursor-team", "externalId": "run-10", "workItemId": "W-6", "actorType": "agent", "status": "completed", "startedUtc": "2026-12-14T09:30:00Z", "completedUtc": "2026-12-14T10:40:00Z" },
        { "id": "R-11", "source": "Copilot", "connectionId": "copilot-team", "externalId": "run-11", "actorType": "agent", "status": "completed", "startedUtc": "2026-12-15T15:00:00Z", "completedUtc": "2026-12-15T15:20:00Z" },
        { "id": "R-12", "source": "Claude", "connectionId": "claude-team", "externalId": "run-12", "workItemId": "W-1", "actorType": "agent", "status": "completed", "startedUtc": "2026-12-16T09:00:00Z", "completedUtc": "2026-12-16T09:30:00Z" },
        { "id": "R-13", "source": "Codex", "connectionId": "codex-team", "externalId": "run-13", "workItemId": "W-6", "actorType": "agent", "status": "blocked", "startedUtc": "2026-12-17T10:00:00Z" }
      ],
      "artifacts": [
        { "id": "A-01", "runId": "R-01", "kind": "pullRequest", "url": "https://example.invalid/northstar/forecast/pull/41" },
        { "id": "A-02", "runId": "R-02", "kind": "pullRequest", "url": "https://example.invalid/northstar/harbour/pull/118" },
        { "id": "A-04", "runId": "R-04", "kind": "pullRequest", "url": "https://example.invalid/northstar/kestrel/pull/63" },
        { "id": "A-05", "runId": "R-05", "kind": "pullRequest", "url": "https://example.invalid/northstar/platform/pull/12" },
        { "id": "A-07", "runId": "R-07", "kind": "pullRequest", "url": "https://example.invalid/northstar/civic/pull/29" },
        { "id": "A-08", "runId": "R-08", "kind": "commit", "url": "https://example.invalid/northstar/booking/commit/5f2c1ab" },
        { "id": "A-10", "runId": "R-10", "kind": "pullRequest", "url": "https://example.invalid/northstar/harbour/pull/125" },
        { "id": "A-12", "runId": "R-12", "kind": "pullRequest", "url": "https://example.invalid/northstar/forecast/pull/44" }
      ],
      "decisions": [
        { "id": "D-01", "artifactId": "A-01", "kind": "review", "status": "approved" },
        { "id": "D-02", "artifactId": "A-01", "kind": "ci", "status": "passed" },
        { "id": "D-03", "artifactId": "A-01", "kind": "release", "status": "deployed" },
        { "id": "D-04", "artifactId": "A-02", "kind": "ci", "status": "passed" },
        { "id": "D-05", "artifactId": "A-02", "kind": "merge", "status": "merged" },
        { "id": "D-06", "artifactId": "A-04", "kind": "review", "status": "approved" },
        { "id": "D-07", "artifactId": "A-04", "kind": "merge", "status": "merged" },
        { "id": "D-08", "artifactId": "A-05", "kind": "review", "status": "changes_requested" },
        { "id": "D-09", "artifactId": "A-07", "kind": "review", "status": "approved" },
        { "id": "D-10", "artifactId": "A-07", "kind": "ci", "status": "passed" },
        { "id": "D-11", "artifactId": "A-07", "kind": "merge", "status": "merged" },
        { "id": "D-12", "artifactId": "A-08", "kind": "review", "status": "approved" },
        { "id": "D-13", "artifactId": "A-10", "kind": "ci", "status": "failed" },
        { "id": "D-14", "artifactId": "A-12", "kind": "review", "status": "approved" }
      ],
      "interactions": [
        { "id": "I-01", "runId": "R-01", "sequence": 1, "kind": "prompt", "occurredUtc": "2026-12-07T09:00:00Z" },
        { "id": "I-02", "runId": "R-01", "sequence": 2, "kind": "tool_call", "occurredUtc": "2026-12-07T09:04:00Z" },
        { "id": "I-03", "runId": "R-01", "sequence": 3, "kind": "tool_call", "occurredUtc": "2026-12-07T09:12:00Z" },
        { "id": "I-04", "runId": "R-01", "sequence": 4, "kind": "reply", "occurredUtc": "2026-12-07T09:20:00Z" },
        { "id": "I-05", "runId": "R-01", "sequence": 5, "kind": "prompt", "occurredUtc": "2026-12-07T09:25:00Z" },
        { "id": "I-06", "runId": "R-01", "sequence": 6, "kind": "reply", "occurredUtc": "2026-12-07T09:41:00Z" },
        { "id": "I-07", "runId": "R-02", "sequence": 1, "kind": "prompt", "occurredUtc": "2026-12-08T10:15:00Z" },
        { "id": "I-08", "runId": "R-02", "sequence": 2, "kind": "tool_call", "occurredUtc": "2026-12-08T10:22:00Z" },
        { "id": "I-09", "runId": "R-02", "sequence": 3, "kind": "tool_call", "occurredUtc": "2026-12-08T10:40:00Z" },
        { "id": "I-10", "runId": "R-02", "sequence": 4, "kind": "reply", "occurredUtc": "2026-12-08T11:04:00Z" },
        { "id": "I-11", "runId": "R-04", "sequence": 1, "kind": "prompt", "occurredUtc": "2026-12-09T08:30:00Z" },
        { "id": "I-12", "runId": "R-04", "sequence": 2, "kind": "reply", "occurredUtc": "2026-12-09T08:54:00Z" },
        { "id": "I-13", "runId": "R-05", "sequence": 1, "kind": "prompt", "occurredUtc": "2026-12-09T14:00:00Z" },
        { "id": "I-14", "runId": "R-05", "sequence": 2, "kind": "tool_call", "occurredUtc": "2026-12-09T14:30:00Z" },
        { "id": "I-15", "runId": "R-05", "sequence": 3, "kind": "reply", "occurredUtc": "2026-12-09T14:49:00Z" },
        { "id": "I-16", "runId": "R-06", "sequence": 1, "kind": "prompt", "occurredUtc": "2026-12-10T09:10:00Z" },
        { "id": "I-17", "runId": "R-06", "sequence": 2, "kind": "tool_call", "occurredUtc": "2026-12-10T09:20:00Z" },
        { "id": "I-18", "runId": "R-07", "sequence": 1, "kind": "prompt", "occurredUtc": "2026-12-10T11:00:00Z" },
        { "id": "I-19", "runId": "R-07", "sequence": 2, "kind": "tool_call", "occurredUtc": "2026-12-10T11:15:00Z" },
        { "id": "I-20", "runId": "R-07", "sequence": 3, "kind": "prompt", "occurredUtc": "2026-12-10T11:40:00Z" },
        { "id": "I-21", "runId": "R-07", "sequence": 4, "kind": "tool_call", "occurredUtc": "2026-12-10T11:55:00Z" },
        { "id": "I-22", "runId": "R-07", "sequence": 5, "kind": "reply", "occurredUtc": "2026-12-10T12:19:00Z" },
        { "id": "I-23", "runId": "R-08", "sequence": 1, "kind": "prompt", "occurredUtc": "2026-12-11T09:00:00Z" },
        { "id": "I-24", "runId": "R-08", "sequence": 2, "kind": "reply", "occurredUtc": "2026-12-11T09:24:00Z" },
        { "id": "I-25", "runId": "R-10", "sequence": 1, "kind": "prompt", "occurredUtc": "2026-12-14T09:30:00Z" },
        { "id": "I-26", "runId": "R-10", "sequence": 2, "kind": "tool_call", "occurredUtc": "2026-12-14T09:50:00Z" },
        { "id": "I-27", "runId": "R-10", "sequence": 3, "kind": "reply", "occurredUtc": "2026-12-14T10:39:00Z" },
        { "id": "I-28", "runId": "R-12", "sequence": 1, "kind": "prompt", "occurredUtc": "2026-12-16T09:00:00Z" },
        { "id": "I-29", "runId": "R-12", "sequence": 2, "kind": "reply", "occurredUtc": "2026-12-16T09:29:00Z" },
        { "id": "I-30", "runId": "R-13", "sequence": 1, "kind": "prompt", "occurredUtc": "2026-12-17T10:00:00Z" }
      ],
      "costs": [
        { "id": "C-01", "runId": "R-01", "inputTokens": 142000, "outputTokens": 18600, "amount": 1.42, "currency": "GBP" },
        { "id": "C-02", "runId": "R-02", "inputTokens": 210500, "outputTokens": 24300, "amount": 2.35, "currency": "GBP" },
        { "id": "C-04", "runId": "R-04", "inputTokens": 48200, "outputTokens": 6100 },
        { "id": "C-05", "runId": "R-05", "inputTokens": 96500, "outputTokens": 12800, "amount": 1.08, "currency": "GBP" },
        { "id": "C-06", "runId": "R-06", "inputTokens": 31000, "outputTokens": 2400, "amount": 0.31, "currency": "GBP" },
        { "id": "C-07", "runId": "R-07", "inputTokens": 305000, "outputTokens": 33700, "amount": 3.62, "currency": "GBP" },
        { "id": "C-08", "runId": "R-08", "inputTokens": 52400, "outputTokens": 5900, "amount": 0.52, "currency": "GBP" },
        { "id": "C-10", "runId": "R-10", "inputTokens": 188000, "outputTokens": 21500, "amount": 2.04, "currency": "GBP" },
        { "id": "C-11", "inputTokens": 22000, "outputTokens": 3100, "amount": 0.24, "currency": "GBP" },
        { "id": "C-12", "runId": "R-12", "inputTokens": 61000, "outputTokens": 7200, "amount": 0.66, "currency": "GBP" }
      ],
      "measurements": []
    }
    """;
}
