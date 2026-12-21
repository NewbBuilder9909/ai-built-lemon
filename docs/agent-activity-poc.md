# Agent activity (proof of concept)

**21 December 2026.** A proof of concept, off by default behind its own benched
module, **Agent activity** (Settings → Modules). It shows which AI coding agents
and models ran which tasks, what the source says they cost, how they interacted,
and how that activity reaches delivery work.

## Models vs tools (including Amazon Ergo)

Models and tools are tracked separately. For example, **Amazon Ergo** (released
1 December 2026) is an open-weights coding *model*, not a tool: it can run
inside Claude Code, OpenAI Codex CLI, OpenCode or Amazon Kiro, and is served on
Amazon Bedrock or via OpenRouter. Every `AgentRun` therefore records an
optional `model` field alongside `tool`, and the Agent activity page shows both
**By tool** and **By model** summaries. A model is recorded only when the source
explicitly states it; when missing, it stays **Unknown** and is never inferred.

## Getting data in

There are two Admin-only routes into the module:

1. **Vendor connectors** at `/staffops/agent-activity/connectors` (Admin):
   8 read-only REST connectors for vendors that expose official usage, model,
   cost or account balance endpoints. Keys are verified before saving,
   encrypted per organisation using ASP.NET Core Data Protection under a
   dedicated purpose string (`ProgrammePulse.AgentActivity.Connection.Credential.v1`),
   never logged, and deleted on disconnect. All outbound calls are pinned to
   fixed vendor origins and paths in `OutboundEndpointPolicy`, with redirects
   and cookies disabled.
2. **File and local log import** at `/staffops/agent-activity/import` (Admin):
   accepts up to 5 MB UTF-8 files with automatic format detection:
   - **Canonical JSON** (`.json`): follows `scripts/agent-delivery-fixture.json`
     (optionally with `model` on runs, plus `interactions` and `costs`).
   - **OpenCode session export** (`.json` from `opencode export`): captures
     explicit `modelID` (including Amazon Ergo), message timestamps, tokens and
     cost; drops all message parts and titles.
   - **Cline task history** (`taskHistory.json`): captures task runs, `modelId`,
     tokens and USD cost; drops task prompt text.
   - **Amazon Bedrock Model Invocation Logs** (`.jsonl`): captures `modelId`
     (for example `amazon.ergo-v1`), timestamps and input/output token counts;
     drops `inputBodyJson` and `outputBodyJson`.
   - **Claude Code / OpenAI Codex CLI / Aider analytics logs** (`.jsonl`):
     captures session/run metadata, explicit model names, interaction kinds and
     tokens/cost; drops all prompts, message bodies and output text.
   - **AWS Cost & Usage Report (CUR) CSV** (`.csv`): filters Amazon Bedrock /
     Amazon Ergo rows for cost, currency and explicit model names.
   - **Google Cloud Billing CSV** (`.csv`): filters Gemini, Generative Language
     and Vertex AI SKU rows for cost and currency.
   - **DeepSeek Platform usage CSV** (`.csv`): reads daily model token usage
     and spend.

Only allow-listed fields are stored. Prompts, transcripts and output text are
dropped on import, and the import reports how many fields were dropped. The
file's own `tenantId` is kept as a label and never chooses the tenant.

## Vendor and model connector matrix

| Vendor / tool | Data available | Ingestion method | Tested live or fixture only | Key / source needed | Known gaps |
|---|---|---|---|---|---|
| **Anthropic / Claude** (Messages API & Claude Code) | Daily Claude Code sessions, models, tool action counts, tokens and estimated USD cost; Messages API daily tokens and USD cost buckets. Local Claude Code logs give per-session turns, models (incl. Amazon Ergo if configured) and tokens. | Live REST Admin API (`GET /v1/organizations/usage_report/claude_code`, `/usage_report/messages`, `/cost_report`) + local `.jsonl` import | Fixture only (no Anthropic Admin key in environment) | Organisation **Admin API key** (`sk-ant-admin-...`) from Claude Console → Settings → Admin API Keys | Org API returns daily aggregates with no work-item links or PR URLs; normal API keys return 403; Claude MCP does not expose usage or billing. |
| **Cursor** | Per-event usage grouped by `conversationId` or `cloudAgentId`, model names, input/output/cache tokens, charged USD cents, explicit `projectName` work items and Bugbot PR references (`repo#prNumber`). | Live REST Team Admin API (`POST /teams/filtered-usage-events`) | Fixture only (no Cursor Admin key in environment) | Team / Enterprise **Admin API key** (`key_...`) from Cursor Dashboard → Settings → Admin API Keys (HTTP Basic auth) | Requires a Team or Enterprise plan (individual Pro accounts have no Admin API); Cursor MCP does not expose usage or spend. |
| **OpenAI / ChatGPT / Codex** | Daily API completions token usage by model, model request counts and USD cost buckets. Local Codex CLI logs give per-session turns, models and tokens. | Live REST Organisation Admin API (`GET /v1/organization/usage/completions`, `/v1/organization/costs`) + local `.jsonl` import | Fixture only (no OpenAI Admin key in environment) | Organisation **Admin API key** (`sk-admin-...`) from OpenAI Platform → Organization → Admin keys | Covers API usage only; consumer ChatGPT Plus/Pro chats and work-item links are not exposed. |
| **GitHub Copilot** | Organisation 28-day Copilot usage metrics report metadata and model/feature generation counts. | Live REST API (`GET /orgs/{org}/copilot/metrics/reports/organization-28-day/latest`) | Fixture only (no Copilot org metrics token in environment) | GitHub token with `manage_billing:copilot` / Copilot metrics permission + organisation slug | Requires Copilot Business or Enterprise with metrics policy enabled; signed download URLs sit outside `api.github.com`; per-run monetary cost is not exposed. |
| **OpenRouter** | Daily activity grouped by model and provider: exact model slugs (including `amazon/ergo`, Claude, GPT, DeepSeek, Gemini, Mistral, Grok), request counts, tokens and USD spend. | Live REST API (`GET https://openrouter.ai/api/v1/activity`) | Fixture only (no OpenRouter key in environment) | OpenRouter API / Management key (`sk-or-...`) from OpenRouter → Settings → Keys | Daily aggregates over the last 30 UTC days; no work-item or PR links. |
| **xAI / Grok** | Historical daily spend time series grouped by model / description. | Live REST Management Billing API (`POST https://management-api.x.ai/v1/billing/teams/{team_id}/usage`) | Fixture only (no xAI Management key in environment) | xAI **Management API key** + team ID from xAI Console → Team → Management API Keys | Requires a Management key (not an inference key); no per-run work-item or PR links. |
| **Windsurf (Codeium)** | Enterprise Cascade runs, models and message counts. | Live REST Enterprise API (`POST https://server.codeium.com/api/v1/CascadeAnalytics`) | Fixture only (no Windsurf Service Key in environment) | Windsurf **Enterprise Service Key** from Windsurf Console → Settings → Service Keys | Enterprise plan only; individual accounts have no analytics API; no monetary spend or work-item links. |
| **DeepSeek** | Live API verifies key and reads current account credit balance (`USD` / `CNY`). Historical model, token and cost records come from CSV export. | Live REST Balance API (`GET https://api.deepseek.com/user/balance`) + platform usage `.csv` import | Fixture only (no DeepSeek key in environment) | Standard **DeepSeek API key** (`sk-...`) from DeepSeek Platform → API keys | DeepSeek has no historical usage, token or per-run API; balance snapshots are never turned into fabricated runs or spend. |
| **Amazon Bedrock (incl. Amazon Ergo)** | Cost, currency and explicit model names (including Amazon Ergo, Claude, Nova) from AWS CUR CSV; `modelId`, timestamps and input/output token counts from Bedrock Model Invocation Logs JSONL. | File import: AWS CUR `.csv` and Bedrock Model Invocation Logs `.jsonl` | Fixture only | AWS Billing Console → Cost & Usage Reports (CSV) or Bedrock Model Invocation Logging (S3/CloudWatch JSONL) | No single-key REST usage API (Cost Explorer / CloudWatch require IAM SigV4 credentials). CUR CSV lacks token counts; invocation logs lack monetary cost. |
| **Amazon Kiro** | Usage and cost when running models (including Amazon Ergo) on Amazon Bedrock, captured through AWS Bedrock CUR CSV or invocation logs. | Via Amazon Bedrock CUR `.csv` / Invocation Logs `.jsonl` import | Fixture only | Same AWS Billing / Bedrock log exports as above | Kiro does not expose a standalone usage, token or cost REST API. |
| **Google Gemini** (AI Studio / Vertex AI) | Daily SKU cost, currency and explicit Gemini SKU description from Google Cloud Billing CSV exports. | File import: Google Cloud Billing `.csv` | Fixture only | Google Cloud Console → Billing → Reports / Export to CSV | The Gemini Developer API has no usage or cost REST endpoint; token counts remain `Unknown` unless present. |
| **OpenCode** | Session runs, timestamps, explicit `modelID` (including Amazon Ergo), tokens and cost. | Local export import (`opencode export` `.json`) | Fixture only | Local CLI export file (no key needed) | Local CLI only; no cloud usage API or work-item links. |
| **Cline** | Task runs, timestamps, `modelId`, input/output tokens and USD `totalCost`. | Local export import (`taskHistory.json`) | Fixture only | Local VS Code storage file (no key needed) | Local extension only; older entries may omit `modelId` (shown as `Unknown`). |
| **Aider** | Interaction events, explicit model names, tokens and cost where logged. | Local log import (`aider --analytics-log` `.jsonl`) | Fixture only | Local analytics JSONL file (no key needed) | Requires `--analytics-log` enabled locally; no cloud API or work-item links. |
| **Mistral (La Plateforme / Vibe)** | Console billing and usage dashboard only. | None (console only — no public historical usage REST API) | Not applicable | Mistral Console → Administration → Billing & Usage | No public REST API or standardised export schema for automated ingestion at this time. |

### Note on MCP (Claude MCP / Cursor MCP)

Neither Claude nor Cursor exposes an MCP server for pulling team usage, agent
runs or billing data. MCP is a protocol for giving an AI agent tools to call
during a session, not a telemetry or billing export API (and AI Lemon's parked
`docs/mcp-read-only-design.md` covers the opposite direction: exposing
Evidence Check findings *to* an assistant). Direct vendor APIs and file/log
imports are therefore the real ingestion paths.

## Storage

Its own migration plan, `AgentActivity`:

| Layer | Table |
|---|---|
| Bronze | `AgentActivity_Import` — one append-only row per import or sync, holding the allow-listed document |
| Silver | `AgentActivity_WorkItem`, `AgentActivity_Run` (includes nullable `model`), `AgentActivity_Interaction`, `AgentActivity_Cost`, `AgentActivity_Artifact`, `AgentActivity_Decision` |
| Config | `AgentActivity_Connection` — per-tenant vendor connector status, optional `scope` (org/team ID), encrypted credential and last sync outcome (unique on `tenantId, provider`) |

Every table has a non-nullable `tenantId`, and every Silver table is unique on
`(tenantId, externalId)`, so re-importing or re-syncing updates rather than
duplicates. Rows missing from a later file or sync window are kept, because an
export may be partial.

## Rules

- A run is linked to a work item only when the export or vendor explicitly
  states it (for example Cursor's `projectName`). Nothing is matched by time
  or name.
- Models are recorded only when explicitly stated by the source; missing model
  stays Unknown and is never inferred.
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
