# Agent activity (proof of concept)

**21 December 2026.** A proof of concept, off by default behind its own benched
module, **Agent activity** (Settings → Modules). It shows which AI coding agents
ran which tasks, what the source says they cost, how they interacted, and how
that activity reaches delivery work.

## Getting data in

Credential-free JSON import at `/staffops/agent-activity/import` (Admin). The
file follows the offline fixture `scripts/agent-delivery-fixture.json`:
`workItems`, `runs` (with `actorType` agent or human), `artifacts`, `decisions`,
optionally extended with:

- `interactions`: `{ id, runId, sequence, kind, occurredUtc }` — metadata only.
- `costs`: `{ id, runId, workItemId, inputTokens, outputTokens, amount, currency }`
  — only what the source reports.

Only allow-listed fields are stored. Prompts, transcripts and output text are
dropped and the import says how many fields were dropped. The file's own
`tenantId` is kept as a label and never chooses the tenant. The fictional
Northstar demo export can be loaded or downloaded from the same page.

## Storage

Its own migration plan, `AgentActivity`:

| Layer | Table |
|---|---|
| Bronze | `AgentActivity_Import` — one append-only row per import, holding the allow-listed document |
| Silver | `AgentActivity_WorkItem`, `AgentActivity_Run`, `AgentActivity_Interaction`, `AgentActivity_Cost`, `AgentActivity_Artifact`, `AgentActivity_Decision` |

Every table has a non-nullable `tenantId`, and every Silver table is unique on
`(tenantId, externalId)`, so re-importing updates rather than duplicates. Rows
missing from a later file are kept, because an export may be partial.

## Rules

- A run is linked to a work item only when the export states it. Nothing is
  matched by time or name.
- Agents are tools, not staff. No run is mapped to a person, and tokens are
  never turned into hours.
- Missing means unknown, never zero: a run with no cost record shows Unknown.
- Cost (tokens and money) is shown only to a role with `ViewCommercials` (Admin),
  as staff cost rates are.
- The page lists evidence gaps in the style of the Evidence Check: agent-produced
  change merged with no review recorded, agent run not linked to a work item,
  agent cost recorded against no work item, agent run with no cost recorded, and
  agent run that did not complete.

## Not in this proof of concept

- No live connection to any agent vendor.
- The Evidence Check itself is unchanged; the gaps appear on the Agent activity page only.
- No link from the export's work items to the synced Programme Ops work items.
- No GDPR participant or retention purge for these tables yet.
- Pages are English only.
