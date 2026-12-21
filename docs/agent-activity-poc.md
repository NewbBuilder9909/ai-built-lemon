# Agent activity (proof of concept)

**21 December 2026.** A proof of concept, off by default behind its own benched
module, **Agent activity** (Settings → Modules). It shows which AI coding agents
ran which tasks, what the source says they cost, how they interacted, and how
that activity reaches delivery work.

## Getting data in

There are two Admin-only routes into the module:

1. **Vendor connectors** at `/staffops/agent-activity/connectors` (Admin):
   read-only REST connectors for vendors that expose official usage, cost or
   account balance endpoints. API keys are verified before saving, encrypted
   per organisation using ASP.NET Core Data Protection under a dedicated
   purpose string (`ProgrammePulse.AgentActivity.Connection.Credential.v1`),
   never logged, and deleted on disconnect. All outbound calls are pinned to
   fixed vendor origins and paths in `OutboundEndpointPolicy`, with redirects
   and cookies disabled.
2. **File and local log import** at `/staffops/agent-activity/import` (Admin):
   accepts up to 5 MB UTF-8 files with automatic format detection:
   - **Canonical JSON** (`.json`): follows `scripts/agent-delivery-fixture.json`
     (`workItems`, `runs`, `artifacts`, `decisions`, plus optional
     `interactions` and `costs`).
   - **Claude Code / OpenAI Codex CLI local session logs** (`.jsonl`):
     reads session identifiers, timestamps, turn kinds and token counts while
     dropping all prompts, message bodies, thinking blocks and tool outputs.
   - **Google Cloud Billing CSV** (`.csv`): filters Gemini, Generative
     Language and Vertex AI SKU rows for cost and currency.
   - **DeepSeek Platform usage CSV** (`.csv`): reads daily model token usage
     and spend.

Only allow-listed fields are stored. Prompts, transcripts and output text are
dropped on import, and the import reports how many fields were dropped. The
file's own `tenantId` is kept as a label and never chooses the tenant. The
fictional Northstar demo export can be loaded or downloaded from the Import
page.

## Vendor connector matrix

| Vendor | Data available | Ingestion method | Tested live or fixture only | Auth / key needed | Known gaps |
|---|---|---|---|---|---|
| **Anthropic / Claude** (Messages API & Claude Code) | Daily Claude Code sessions, tool action counts (accepted/rejected), tokens, estimated USD cost; Messages API daily tokens and USD cost buckets. Local Claude Code logs give per-session turns and tokens. | Live REST Admin API (`GET /v1/organizations/usage_report/claude_code`, `/usage_report/messages`, `/cost_report`) + local `.jsonl` import | Fixture only (no Anthropic Admin key in environment) | Organisation **Admin API key** (`sk-ant-admin-...`) from Claude Console → Settings → Admin API Keys | Org API returns daily aggregates with no work-item links or PR URLs; normal API keys return 403; actor emails are hashed/discarded. |
| **Cursor** | Per-event usage grouped by `conversationId` or `cloudAgentId`, input/output/cache tokens, charged USD cents, explicit `projectName` work items and Bugbot PR references (`repo#prNumber`). | Live REST Team Admin API (`POST /teams/filtered-usage-events`) | Fixture only (no Cursor Admin key in environment) | Team / Enterprise **Admin API key** (`key_...`) from Cursor Dashboard → Settings → Admin API Keys (HTTP Basic auth) | Requires a Team or Enterprise plan (individual Pro accounts have no Admin API). User emails are discarded. |
| **OpenAI / ChatGPT / Codex** | Daily API completions token usage, model request counts and USD cost buckets. Local Codex CLI logs give per-session turns and tokens. | Live REST Organisation Admin API (`GET /v1/organization/usage/completions`, `/v1/organization/costs`) + local `.jsonl` import | Fixture only (no OpenAI Admin key in environment) | Organisation **Admin API key** (`sk-admin-...`) from OpenAI Platform → Organization → Admin keys | Admin API covers API usage only; consumer ChatGPT Plus/Pro chats and work-item links are not exposed. |
| **DeepSeek** | Live API verifies the key and reads current account credit balance (`USD` / `CNY`). Historical token usage and spend come from CSV export. | Live REST Balance API (`GET /user/balance`) + platform usage `.csv` import | Fixture only (no DeepSeek key in environment) | Standard **DeepSeek API key** (`sk-...`) from DeepSeek Platform → API keys | DeepSeek does not expose a historical usage, token or per-run API. Balance snapshots are never turned into fabricated runs or spend. |
| **Google Gemini** (AI Studio / Vertex AI) | Daily SKU cost and currency from Google Cloud Billing exports (filtered to Gemini, Generative Language and Vertex AI SKUs). | File import only (Google Cloud Billing `.csv`) | Fixture only | No REST usage key; export CSV from Google Cloud Console → Billing → Reports / Export to CSV | The Gemini Developer API has no usage or cost REST endpoint. Token counts remain `Unknown` unless present in the export. |

### Note on MCP (Claude MCP / Cursor MCP)

Neither Claude nor Cursor exposes an MCP server for pulling team usage, agent
runs or billing data. MCP is a protocol for giving an AI agent tools to call
during a session, not a telemetry or billing export API (and AI Lemon's parked
`docs/mcp-read-only-design.md` covers the opposite direction: exposing
Evidence Check findings *to* an assistant). Direct vendor Admin APIs and file
imports are therefore the real ingestion paths.

## Storage

Its own migration plan, `AgentActivity`:

| Layer | Table |
|---|---|
| Bronze | `AgentActivity_Import` — one append-only row per import or sync, holding the allow-listed document |
| Silver | `AgentActivity_WorkItem`, `AgentActivity_Run`, `AgentActivity_Interaction`, `AgentActivity_Cost`, `AgentActivity_Artifact`, `AgentActivity_Decision` |
| Config | `AgentActivity_Connection` — per-tenant vendor connector status, encrypted credential and last sync outcome (unique on `tenantId, provider`) |

Every table has a non-nullable `tenantId`, and every Silver table is unique on
`(tenantId, externalId)`, so re-importing or re-syncing updates rather than
duplicates. Rows missing from a later file or sync window are kept, because an
export may be partial.

## Rules

- A run is linked to a work item only when the export or vendor explicitly
  states it (for example Cursor's `projectName`). Nothing is matched by time
  or name.
- Agents are tools, not staff. No run is mapped to a person, vendor user emails
  are never stored in Silver tables, and tokens are never turned into hours.
- Missing means unknown, never zero: a run with no cost record shows Unknown,
  and a cost record without token counts keeps tokens Unknown.
- Cost (tokens and money) is shown only to a role with `ViewCommercials`
  (Admin), as staff cost rates are.
- The page lists evidence gaps in the style of the Evidence Check:
  agent-produced change merged with no review recorded, agent run not linked to
  a work item, agent cost recorded against no work item, agent run with no cost
  recorded, and agent run that did not complete.

## Not in this proof of concept

- Background scheduled polling (syncs are triggered on demand by an Admin).
- The Evidence Check itself is unchanged; the gaps appear on the Agent activity
  page.
- Imported work items are not yet matched to the work items synced from Jira,
  ClickUp or GitHub.
- Retention purge does not yet delete rows from the `AgentActivity_*` tables.
