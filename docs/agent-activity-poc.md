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

## Architecture change: vendor Admin keys stay off the server

An earlier iteration of this POC stored vendor API keys encrypted on the
AssayerHQ server and pulled usage directly from vendor APIs. That server-side
credential storage and all direct outbound AI vendor clients have been
**removed** (migration `2026-12-agentactivity-04` drops the old
`AgentActivity_Connection` table and removes the AI vendor origins from
`OutboundEndpointPolicy`).

Instead, AssayerHQ uses a safer split:

1. **Local collector + write-only ingest tokens** (`/staffops/agent-activity/connectors`, Admin):
   - Vendor Admin API keys never reach AssayerHQ, its logs, or its database.
   - A standalone local collector script (`scripts/agent-collector/`) runs on
     the operator's own machine on a daily schedule (or manually for backfill),
     reads the vendor Admin key from the local OS secrets store (macOS
     Keychain, Linux Secret Service, or Windows Credential Manager), and pushes
     normalised daily rows to `POST /api/agent-activity/ingest`.
   - Authentication to `POST /api/agent-activity/ingest` uses a separate
     per-organisation **write-only ingest token** (`scope: agent_activity:write`).
     Only the token's SHA-256 hash and a non-secret display prefix are stored in
     `AgentActivity_IngestToken`. The raw token is shown once on creation, can
     be revoked at any time, and **never grants read or Admin access** to any
     other route.
   - The collector uses one adapter per vendor (`VendorAdapter`), starting with
     `AnthropicAnalyticsAdapter`, so OpenAI, Cursor and others can be added
     cleanly without changing the ingest contract.
2. **File and local log import** (`/staffops/agent-activity/import`, Admin):
   Accepts up to 5 MB UTF-8 files with automatic format detection:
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
   - **Anthropic Console CSV**: intentionally not mapped yet — we do not guess
     Anthropic CSV column names and will add an explicit mapping once a real
     sample export is provided.

Only allow-listed metadata is stored. Prompts, replies, diffs, code snippets
and email addresses are dropped before persistence.

## Anthropic Usage and Cost Analytics API (beta)

Verified against the official Claude API documentation on `platform.claude.com`:
- Guide: `https://platform.claude.com/docs/en/manage-claude/usage-cost-analytics-api.md`
- Usage reference: `https://platform.claude.com/docs/en/api/beta/organization/analytics/usage.md`
- Cost reference: `https://platform.claude.com/docs/en/api/beta/organization/analytics/cost.md`

Both beta endpoints exist and are used by `AnthropicAnalyticsAdapter` with
**GET requests only**:
- `GET https://api.anthropic.com/v1/organizations/analytics/usage`
- `GET https://api.anthropic.com/v1/organizations/analytics/cost`

Key behaviour documented by Anthropic and implemented in the collector:
- **Required headers**: `anthropic-beta: analytics-usage-cost-2026-08-24`,
  `anthropic-version: 2026-10-21`, and `x-api-key: <Admin API key or read:analytics key>`.
- **Date range limits**: `starting_at` must be on or after `2026-01-01T00:00:00Z`
  and a single request can span at most **31 days** (`ending_at` is exclusive
  and required when `time_bucket_width` is set). The collector automatically
  splits longer backfill ranges into contiguous 31-day UTC chunks.
- **Pagination**: responses return `has_more` and `next_page`; subsequent
  requests pass `page=<next_page>` until `has_more` is false.
- **Cost units**: `cost.amount` on `/analytics/cost` is a decimal string in
  **cents** with six decimal places (for example `"41280.000000"` is `$412.80 USD`).
  The collector converts cents to USD using exact `Decimal` division by 100.
- **Cached tokens**: combined from `cache_read_input_tokens`,
  `cache_creation.ephemeral_1h_input_tokens`, and
  `cache_creation.ephemeral_5m_input_tokens`, staying `null` when absent.

## Normalised row schema & idempotency

`POST /api/agent-activity/ingest` accepts normalised daily rows with:
`date`, `vendor`, `workspace`, `model`, `input_tokens`, `output_tokens`,
`cached_tokens`, `cost`, `currency`, `source`.

- Missing values stay `null` — never coerced to zero or guessed.
- Each row maps to a deterministic stable `externalId` derived from
  `(vendor, date, workspace, model, source)` and upserts on
  `(tenantId, externalId)`, so re-pushing or re-importing the same date range
  updates existing records instead of double-counting.

## Access, tenancy and privacy rules

- **Module switch**: benched behind `ProductModules.AgentActivity` (off by default).
- **Capabilities**:
  - Viewing the report requires `Capability.ViewDeliveryReporting`.
  - Cost figures (tokens and money) are shown **only** to roles with
    `Capability.ViewCommercials` (Admin).
  - Importing files and creating/revoking ingest tokens require
    `Capability.ManageIntegrations` (Admin).
- **Tenant isolation**: every table carries a non-nullable `tenantId`; ingest
  tokens are bound to a single tenant and never expose data from another
  organisation.
- **No staff attribution**: runs are shown by tool and model, never attributed
  to a person, and tokens are never converted into hours.

See `scripts/agent-collector/README.md` for OS secrets store setup, manual runs,
backfill, failure alerts, and daily scheduling examples (cron, launchd, and
Windows Task Scheduler).
