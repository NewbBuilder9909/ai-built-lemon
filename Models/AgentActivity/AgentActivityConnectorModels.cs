namespace ProgrammePulse.Models.AgentActivity;

public static class AgentActivityProviders
{
    public const string Anthropic = "anthropic";
    public const string Cursor = "cursor";
    public const string OpenAi = "openai";
    public const string DeepSeek = "deepseek";
    public const string Gemini = "gemini";

    public static readonly IReadOnlyList<AgentActivityProviderDescriptor> All =
    [
        new(
            Anthropic,
            "Anthropic / Claude",
            SupportsLiveApi: true,
            KeyKind: "Organisation Admin API key (sk-ant-admin-...)",
            ConsolePath: "Claude Console → Settings → Admin API Keys",
            DataSummary: "Daily Claude Code sessions, tool actions, token usage and estimated USD cost; Messages API token usage and daily cost buckets. Local Claude Code JSONL session logs are also supported via Import.",
            GapsSummary: "Organisation API returns daily aggregates with no work-item links or PR URLs. Normal API keys cannot call Admin endpoints; MCP does not expose usage or billing."),
        new(
            Cursor,
            "Cursor",
            SupportsLiveApi: true,
            KeyKind: "Team / Enterprise Admin API key (key_...)",
            ConsolePath: "Cursor Dashboard → Settings → Admin API Keys",
            DataSummary: "Per-event usage grouped by conversation or cloud agent run, input/output/cache tokens, charged USD cents, explicit project names and Bugbot PR references.",
            GapsSummary: "Requires a Cursor Team or Enterprise plan (individual Pro accounts have no Admin API). Cursor MCP does not expose team usage or spend."),
        new(
            OpenAi,
            "OpenAI / ChatGPT / Codex",
            SupportsLiveApi: true,
            KeyKind: "Organisation Admin API key (sk-admin-...)",
            ConsolePath: "OpenAI Platform → Organization → Admin keys",
            DataSummary: "Daily completions token usage, model request counts and USD cost buckets. Local Codex CLI JSONL session logs are also supported via Import.",
            GapsSummary: "Admin API covers API usage only — consumer ChatGPT Plus/Pro chats and work-item links are not exposed."),
        new(
            DeepSeek,
            "DeepSeek",
            SupportsLiveApi: true,
            KeyKind: "DeepSeek API key (sk-...)",
            ConsolePath: "DeepSeek Platform → API keys",
            DataSummary: "Live API verifies key and reads current account credit balance (/user/balance). Historical token and cost records are imported from DeepSeek Platform CSV exports.",
            GapsSummary: "DeepSeek does not expose a historical usage, token or per-run REST API; balance snapshots are never turned into fabricated runs or spend."),
        new(
            Gemini,
            "Google Gemini",
            SupportsLiveApi: false,
            KeyKind: "No REST usage key — use Google Cloud Billing CSV export",
            ConsolePath: "Google Cloud Console → Billing → Reports / Export to CSV",
            DataSummary: "Google Cloud Billing CSV export for Gemini / Generative Language / Vertex AI SKUs via Import.",
            GapsSummary: "The Gemini Developer API has no usage or cost REST endpoint. Billing CSV reports cost and currency; token counts remain Unknown unless present in the export."),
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
