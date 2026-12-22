# Programme Agent (Read-Only MCP) — Proof of Concept

> **Status:** Portfolio proof of concept, benched behind the `programme-agent-mcp` module switch (off by default for every organisation). Not a commercial product.

## Why this exists

Most "AI programme manager" demos fail because the language model guesses from raw tickets, invents cost estimates, or fabricates ROI percentages. AssayerHQ already separates verified delivery evidence (Programme Overview and Delivery Evidence Check), commercial budgets and staff rates (`ViewCommercials`), and AI coding agent activity (tool/vendor, model, tokens, spend, work-item linkage, and review/merge decisions).

This proof of concept exposes that combined Gold-layer data through a **strictly read-only Model Context Protocol (MCP)** endpoint (`POST /api/programme-agent/mcp`) so an external LLM client (Claude, Cursor, ChatGPT or another MCP-compatible client) can act as a **Master Programme Agent** — analysing progress, cost, AI agent usage and evidence gaps, citing exact record IDs, and refusing to fabricate missing figures.

## Architecture

- **Transport & protocol:** Streamable HTTP MCP over JSON-RPC 2.0 at `POST /api/programme-agent/mcp`.
- **Supported methods:** `initialize`, `notifications/initialized`, `ping`, `tools/list`, `tools/call`, `prompts/list`, `prompts/get`.
- **Layered separation:**
  - `ProgrammeAgentMcpController` authenticates the Bearer token, enforces the `programme-agent-mcp` module switch (returning `404` when switched off), applies the dedicated `mcp` rate-limit policy (60 requests/minute per IP) and bounds request bodies to 256 KB.
  - `ProgrammeAgentMcpHandler` is a pure JSON-RPC 2.0 protocol handler with no database or HTTP dependency.
  - `ProgrammeAgentQueryService` composes existing Gold-layer services (`IProgrammeOverviewQueryService`, `IEvidenceCheckService`, `IProgrammeBudgetService`, `IAgentActivityQueryService`) and read-only repositories (`IProgrammeReadRepository`, `IAgentActivityRepository`, `ISyncStatusQueryService`).
  - `StaffProgrammeAgentController` (`/staffops/programme-agent`) is an Admin-only (`Capability.ManageIntegrations`) management screen to issue and revoke tokens and copy client configuration.

## Security model

| Control | Implementation |
| --- | --- |
| **Read-only tokens** | Tokens carry prefix `asq_mcp_` and 256 bits of cryptographic entropy. Raw tokens are displayed **once** on creation and stored server-side only as SHA-256 hex digests (`ProgrammeAgent_McpToken`), verified with `CryptographicOperations.FixedTimeEquals`. |
| **Explicit commercials opt-in** | Each token has an `IncludeCommercials` flag (default `false`). With `programme_agent:read`, all monetary budget, cost-to-date, burn percentage, and AI spend fields return `null` alongside an explicit `commercialsNote`, and `IProgrammeBudgetService` is never called. Enabling *Include commercials* issues `programme_agent:read_commercials`. |
| **Strict scope isolation** | MCP tokens never create a StaffOps session and cannot access `/staffops/*` or `/api/agent-activity/ingest`. |
| **Tenant isolation** | Every query is scoped strictly to the tenant resolved from the token's hash. A token for Tenant A can never observe Tenant B's programmes, projects, budgets or AI agent runs. |
| **Module switch (fail closed)** | `ProductModules.ProgrammeAgentMcp` defaults to off. Requests for a tenant with the module switched off receive `404 Not Found`. |
| **No external LLM keys stored** | AssayerHQ never asks for or stores Claude, OpenAI, Cursor or other LLM API keys; the operator connects their own MCP client. |
| **No fabricated ROI** | AssayerHQ records delivery evidence, effort and cost — not monetised business outcomes. `roi` is always `null` with `roiReadiness: "NotCalculable"` and an explicit `missingForRoi` list. |

## MCP tools & prompt

All four tools declare `readOnlyHint: true`, `destructiveHint: false`, `idempotentHint: true`, and `openWorldHint: false`.

1. **`get_programme_overview`** (no arguments)
   Returns the organisation's combined snapshot: Evidence Check readiness, programmes (counts, completion %, health signal, and programme budget when commercials are permitted), projects (counts, completion %, Evidence Check readiness/gaps), top Evidence Check findings, open risks/issues/alerts, AI agent activity totals (runs, linked/unlinked, unreviewed merges, tokens, models, and spend when permitted), and explicit `dataGaps`.
2. **`get_project_detail`** (`{ "project": "<ProjectKey GUID | externalId | name>" }`)
   Returns a single project's workstreams, milestones, open risks and issues, relevant Evidence Check findings, explicitly linked AI agent runs/models/tokens/outcomes (never guessing unlinked runs onto a project), parent programme budget and linked AI spend (when commercials are permitted), and `roi: null` with `roiReadiness: "NotCalculable"` plus `missingForRoi`.
3. **`get_agent_spend_and_usage`** (no arguments)
   Returns AI agent totals (agent vs human runs, linked/unlinked counts and unlinked share %, input/output/cached/total tokens, monetary spend when permitted), breakdowns by tool/vendor, by model (including Amazon Ergo), and by workspace, review/merge governance counts, detailed list of `MergedWithoutReview` runs, and agent evidence gaps.
4. **`get_programme_evidence_gaps`** (no arguments)
   Returns the consolidated register of delivery Evidence Check findings, AI agent activity gaps, missing budgets, unpriced or currency-mismatched hours, stale/failed source syncs, and the missing monetised outcome baseline.
5. **Prompt: `programme_roi_review`** (optional argument `focus`)
   Instructs the connected LLM to call `get_programme_overview`, `get_programme_evidence_gaps`, `get_agent_spend_and_usage`, and `get_project_detail`, cite exact IDs and figures, never fabricate costs or ROI, and report in British English under four headings: *Delivery progress & risks*, *Cost & AI agent spend*, *Evidence gaps & ROI readiness*, and *Concrete recommendations*.

## Connecting an MCP client

1. Switch on **Programme agent (MCP)** in **Settings → Modules** (Admin only).
2. Open **Programme agent (MCP)** at `/staffops/programme-agent`.
3. Create a read-only token (leave *Include commercials* unticked for delivery-only review, or tick it to include budgets and AI spend). Copy the `asq_mcp_...` token once.
4. Add the server to your MCP client configuration (Claude Desktop, Cursor, ChatGPT or another Streamable HTTP MCP client):

```json
{
  "mcpServers": {
    "assayerhq-programme-agent": {
      "url": "https://<your-assayerhq-host>/api/programme-agent/mcp",
      "headers": {
        "Authorization": "Bearer YOUR_ASQ_MCP_TOKEN"
      }
    }
  }
}
```

## Walkthrough on Northstar demo data

When connected to a tenant seeded with Northstar delivery data and the fictional AI agent activity demo (`AgentActivityDemo.Json`):

- **`get_programme_overview`** surfaces Northstar's programmes and projects, Evidence Check readiness and top findings, alongside the 13 imported AI runs, unlinked-run count, unreviewed merge warning, and reported models. With a `programme_agent:read` token, `budget` and `agentActivity.totalCosts` are `null` with an explicit `commercialsNote`; with `programme_agent:read_commercials`, programme budgets, cost-to-date, unpriced hours, and GBP/USD agent spend appear.
- **`get_agent_spend_and_usage`** breaks down runs across tools, models (including Claude, OpenAI, Gemini, DeepSeek and Amazon Ergo where imported) and workspaces, highlights the exact runs merged without review (such as `R-02` in the demo export), and reports the unlinked-run share.
- **`get_project_detail`** combines a single project's workstreams, milestones, open risks/issues and Evidence Check findings with any AI runs explicitly linked to its work items, and returns `roi: null` with `missingForRoi` explaining why ROI cannot be claimed until an outcome baseline and complete cost/linkage coverage exist.
