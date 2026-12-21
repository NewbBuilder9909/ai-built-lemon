namespace ProgrammePulse.Models.AgentActivity;

public static class AgentActivityProviders
{
    public const string Anthropic = "anthropic";
    public const string Cursor = "cursor";
    public const string OpenAi = "openai";
    public const string GitHubCopilot = "github-copilot";
    public const string OpenRouter = "openrouter";
    public const string Xai = "xai";
    public const string Windsurf = "windsurf";
    public const string DeepSeek = "deepseek";
    public const string AwsBedrock = "aws-bedrock";
    public const string Gemini = "gemini";
    public const string OpenCode = "opencode";
    public const string Cline = "cline";
    public const string Aider = "aider";
    public const string AmazonKiro = "amazon-kiro";
    public const string Mistral = "mistral";

    public static readonly IReadOnlyList<AgentActivityProviderDescriptor> All =
    [
        new(
            Anthropic,
            "Anthropic / Claude",
            SupportsLiveApi: true,
            RequiresScope: false,
            ScopeLabel: null,
            KeyKind: "Organisation Admin API key (sk-ant-admin-...)",
            ConsolePath: "Claude Console → Settings → Admin API Keys",
            DataSummary: "Daily Claude Code sessions, models, tool actions, tokens and estimated USD cost; Messages API token usage and daily cost buckets. Local Claude Code JSONL logs (including Amazon Ergo or other models when run through Claude Code) are also supported via Import.",
            GapsSummary: "Organisation API returns daily aggregates with no work-item links or PR URLs. Normal API keys return 403; Claude MCP does not expose usage or billing."),
        new(
            Cursor,
            "Cursor",
            SupportsLiveApi: true,
            RequiresScope: false,
            ScopeLabel: null,
            KeyKind: "Team / Enterprise Admin API key (key_...)",
            ConsolePath: "Cursor Dashboard → Settings → Admin API Keys",
            DataSummary: "Per-event usage grouped by conversation or cloud agent run, model names, input/output/cache tokens, charged USD cents, explicit project names and Bugbot PR references.",
            GapsSummary: "Requires a Cursor Team or Enterprise plan (individual Pro accounts have no Admin API). Cursor MCP does not expose team usage or spend."),
        new(
            OpenAi,
            "OpenAI / ChatGPT / Codex",
            SupportsLiveApi: true,
            RequiresScope: false,
            ScopeLabel: null,
            KeyKind: "Organisation Admin API key (sk-admin-...)",
            ConsolePath: "OpenAI Platform → Organization → Admin keys",
            DataSummary: "Daily completions token usage by model, model request counts and USD cost buckets. Local Codex CLI JSONL session logs (including Amazon Ergo when configured) are also supported via Import.",
            GapsSummary: "Admin API covers API usage only — consumer ChatGPT Plus/Pro chats and work-item links are not exposed."),
        new(
            GitHubCopilot,
            "GitHub Copilot",
            SupportsLiveApi: true,
            RequiresScope: true,
            ScopeLabel: "GitHub organisation slug (e.g. northstar-digital)",
            KeyKind: "GitHub token with manage_billing:copilot or Copilot metrics permission",
            ConsolePath: "GitHub → Settings → Developer settings → Personal access tokens",
            DataSummary: "Organisation 28-day Copilot usage metrics report endpoint (GET /orgs/{org}/copilot/metrics/reports/organization-28-day/latest), capturing report availability and model/feature metrics when downloaded.",
            GapsSummary: "Requires Copilot Business or Enterprise with the Copilot usage metrics policy enabled. Individual Copilot Pro has no org metrics API; per-PR cost is not exposed."),
        new(
            OpenRouter,
            "OpenRouter",
            SupportsLiveApi: true,
            RequiresScope: false,
            ScopeLabel: null,
            KeyKind: "OpenRouter API / Management key (sk-or-...)",
            ConsolePath: "OpenRouter → Settings → Keys / Management Keys",
            DataSummary: "Daily activity grouped by model and provider (GET /api/v1/activity): exact model slugs (including Amazon Ergo, Claude, GPT, DeepSeek, Gemini, Mistral, Grok), request counts, prompt/completion/cached tokens and USD spend.",
            GapsSummary: "Daily aggregates over the last 30 UTC days; no work-item or PR links."),
        new(
            Xai,
            "xAI / Grok",
            SupportsLiveApi: true,
            RequiresScope: true,
            ScopeLabel: "xAI team ID",
            KeyKind: "xAI Management API key",
            ConsolePath: "xAI Console → Team → Management API Keys",
            DataSummary: "Historical daily usage and spend grouped by model/description (POST /v1/billing/teams/{team_id}/usage).",
            GapsSummary: "Requires an xAI Management API key and team ID; no per-run work-item or PR links."),
        new(
            Windsurf,
            "Windsurf (Codeium)",
            SupportsLiveApi: true,
            RequiresScope: false,
            ScopeLabel: null,
            KeyKind: "Windsurf Enterprise Service Key",
            ConsolePath: "Windsurf Teams / Enterprise Console → Settings → Service Keys",
            DataSummary: "Enterprise Cascade Analytics (POST /api/v1/CascadeAnalytics): model usage, credit consumption, lines suggested/accepted and tool statistics.",
            GapsSummary: "Enterprise plan only; individual Windsurf accounts have no analytics API and no per-work-item links."),
        new(
            DeepSeek,
            "DeepSeek",
            SupportsLiveApi: true,
            RequiresScope: false,
            ScopeLabel: null,
            KeyKind: "DeepSeek API key (sk-...)",
            ConsolePath: "DeepSeek Platform → API keys",
            DataSummary: "Live API verifies key and reads current account credit balance (/user/balance). Historical model, token and cost records are imported from DeepSeek Platform CSV exports.",
            GapsSummary: "DeepSeek does not expose a historical usage, token or per-run REST API; balance snapshots are never turned into fabricated runs or spend."),
        new(
            AwsBedrock,
            "Amazon Bedrock (incl. Amazon Ergo)",
            SupportsLiveApi: false,
            RequiresScope: false,
            ScopeLabel: null,
            KeyKind: "No single API key — export AWS Cost & Usage Report CSV or Bedrock Model Invocation Logs JSONL",
            ConsolePath: "AWS Billing Console → Cost & Usage Reports / Amazon Bedrock → Model invocation logging",
            DataSummary: "Imports AWS CUR CSV (cost, currency and explicit Bedrock model names such as Amazon Ergo, Claude or Nova) and Bedrock Model Invocation Logs JSONL (modelId, requestId, input/output tokens; prompt and completion bodies dropped).",
            GapsSummary: "Bedrock has no single-key REST usage endpoint (Cost Explorer and CloudWatch require IAM SigV4 credentials). CUR CSV reports cost without tokens; invocation logs report tokens without cost."),
        new(
            Gemini,
            "Google Gemini",
            SupportsLiveApi: false,
            RequiresScope: false,
            ScopeLabel: null,
            KeyKind: "No REST usage key — export Google Cloud Billing CSV",
            ConsolePath: "Google Cloud Console → Billing → Reports / Export to CSV",
            DataSummary: "Google Cloud Billing CSV export filtered to Gemini, Generative Language and Vertex AI SKUs via Import.",
            GapsSummary: "The Gemini Developer API has no usage or cost REST endpoint. Billing CSV reports cost and currency; token counts remain Unknown unless present."),
        new(
            OpenCode,
            "OpenCode",
            SupportsLiveApi: false,
            RequiresScope: false,
            ScopeLabel: null,
            KeyKind: "Local export only — run opencode export <session> and upload .json",
            ConsolePath: "Local CLI: opencode export <session-id> > session.json",
            DataSummary: "Imports OpenCode session JSON exports: session id, timestamps, explicit model IDs (including Amazon Ergo), input/output tokens and reported cost. All message parts and text are dropped.",
            GapsSummary: "Local CLI tool with no cloud usage API; work-item links are not present."),
        new(
            Cline,
            "Cline",
            SupportsLiveApi: false,
            RequiresScope: false,
            ScopeLabel: null,
            KeyKind: "Local export only — upload taskHistory.json",
            ConsolePath: "VS Code globalStorage/saoudrizwan.claude-dev/state/taskHistory.json",
            DataSummary: "Imports Cline taskHistory.json: task run ids, timestamps, explicit modelId (where recorded), input/output tokens and totalCost USD. Task prompt text is dropped.",
            GapsSummary: "Local IDE extension with no cloud API; older entries may omit modelId (shown as Unknown)."),
        new(
            Aider,
            "Aider",
            SupportsLiveApi: false,
            RequiresScope: false,
            ScopeLabel: null,
            KeyKind: "Local log only — run aider --analytics-log <file.jsonl> and upload",
            ConsolePath: "Local CLI: aider --analytics-log aider-usage.jsonl",
            DataSummary: "Imports Aider analytics JSONL logs: model name, timestamps, interaction events, token counts and reported cost where present. Code and chat text are dropped.",
            GapsSummary: "Requires --analytics-log enabled locally; no cloud usage API or work-item links."),
        new(
            AmazonKiro,
            "Amazon Kiro",
            SupportsLiveApi: false,
            RequiresScope: false,
            ScopeLabel: null,
            KeyKind: "No standalone usage API — import via Amazon Bedrock CUR CSV or invocation logs",
            ConsolePath: "AWS Billing Console (Bedrock CUR CSV) or Bedrock Model Invocation Logs",
            DataSummary: "Kiro runs models on Amazon Bedrock (including Amazon Ergo). Upload your AWS Bedrock CUR CSV or Model Invocation Logs JSONL on the Import page.",
            GapsSummary: "Kiro does not expose a standalone usage, token or cost REST API."),
        new(
            Mistral,
            "Mistral (La Plateforme / Vibe)",
            SupportsLiveApi: false,
            RequiresScope: false,
            ScopeLabel: null,
            KeyKind: "No public historical usage REST API",
            ConsolePath: "Mistral Console → Administration → Billing & Usage",
            DataSummary: "Mistral's billing and usage dashboard is console-only; no public REST endpoint currently exports historical per-run or daily token/cost telemetry.",
            GapsSummary: "No automated API pull or standardised billing export schema available at this time."),
    ];

    public static AgentActivityProviderDescriptor? Find(string? provider) =>
        string.IsNullOrWhiteSpace(provider)
            ? null
            : All.FirstOrDefault(p => string.Equals(p.Id, provider.Trim(), StringComparison.OrdinalIgnoreCase));
}

public sealed record AgentActivityProviderDescriptor(
    string Id,
    string DisplayName,
    bool SupportsLiveApi,
    bool RequiresScope,
    string? ScopeLabel,
    string KeyKind,
    string ConsolePath,
    string DataSummary,
    string GapsSummary);

public static class AgentActivityConnectionStatus
{
    public const string Active = "active";
    public const string Disconnected = "disconnected";
    public const string Error = "error";
}

public sealed record AgentActivityConnectionSummary(
    Guid ConnectionKey,
    string Provider,
    string Status,
    string? Scope,
    DateTime? LastSyncedAtUtc,
    string? LastSyncSummary,
    string? LastError,
    DateTime UpdatedAtUtc);

public sealed record AgentActivityConnectorActionResult(
    bool Succeeded,
    string Message,
    IReadOnlyList<string> Notes);

public sealed record AgentActivityVendorFetchResult(
    AgentActivityDocument Document,
    string Summary,
    IReadOnlyList<string> Notes);
