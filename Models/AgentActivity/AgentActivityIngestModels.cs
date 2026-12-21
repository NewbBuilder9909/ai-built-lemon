using System.Text.Json.Serialization;

namespace ProgrammePulse.Models.AgentActivity;

/// <summary>
/// One normalised daily usage/cost row pushed by a local collector script.
/// Missing values stay null — never coerced to zero or guessed.
/// </summary>
public sealed record NormalisedUsageRow(
    [property: JsonPropertyName("date")] string Date,
    [property: JsonPropertyName("vendor")] string Vendor,
    [property: JsonPropertyName("workspace")] string? Workspace,
    [property: JsonPropertyName("model")] string? Model,
    [property: JsonPropertyName("input_tokens")] long? InputTokens,
    [property: JsonPropertyName("output_tokens")] long? OutputTokens,
    [property: JsonPropertyName("cached_tokens")] long? CachedTokens,
    [property: JsonPropertyName("cost")] decimal? Cost,
    [property: JsonPropertyName("currency")] string? Currency,
    [property: JsonPropertyName("source")] string? Source);

/// <summary>Payload accepted by POST /api/agent-activity/ingest.</summary>
public sealed record AgentActivityIngestRequest(
    [property: JsonPropertyName("source")] string? Source,
    [property: JsonPropertyName("as_of_utc")] DateTime? AsOfUtc,
    [property: JsonPropertyName("rows")] IReadOnlyList<NormalisedUsageRow>? Rows);

/// <summary>Write-only acknowledgement returned by POST /api/agent-activity/ingest.</summary>
public sealed record AgentActivityIngestResponse(
    [property: JsonPropertyName("accepted")] bool Accepted,
    [property: JsonPropertyName("import_key")] Guid ImportKey,
    [property: JsonPropertyName("runs_upserted")] int RunsUpserted,
    [property: JsonPropertyName("costs_upserted")] int CostsUpserted);

/// <summary>Non-secret metadata for a write-only ingest token.</summary>
public sealed record AgentActivityIngestTokenSummary(
    Guid TokenKey,
    string Label,
    string TokenPrefix,
    string Scope,
    DateTime CreatedAtUtc,
    DateTime? LastUsedAtUtc,
    DateTime? RevokedAtUtc)
{
    public bool IsRevoked => RevokedAtUtc.HasValue;
}

/// <summary>Returned once when an Admin creates an ingest token; the raw token is never stored or shown again.</summary>
public sealed record CreatedIngestToken(
    Guid TokenKey,
    string Label,
    string RawToken,
    string TokenPrefix,
    string Scope);

public sealed record AuthenticatedIngestToken(Guid TenantId, Guid TokenKey, string Scope);

public sealed record AgentActivityIngestTokenActionResult(
    bool Succeeded,
    string Message,
    CreatedIngestToken? CreatedToken = null);

public sealed record CollectorVendorDescriptor(
    string Id,
    string DisplayName,
    string CollectionMethod,
    string KeyLocation,
    string Notes);

/// <summary>Vendors supported via the local collector or file import. Vendor Admin keys are never stored on the AssayerHQ server.</summary>
public static class CollectorVendors
{
    public static readonly IReadOnlyList<CollectorVendorDescriptor> All =
    [
        new("anthropic", "Anthropic / Claude", "Local collector (Analytics API beta)", "OS secrets store on operator's machine",
            "GET /v1/organizations/analytics/usage and /cost with anthropic-beta: analytics-usage-cost-2026-08-24. Admin key never leaves your machine."),
        new("openai", "OpenAI / ChatGPT / Codex", "Local collector adapter (extensible) or JSONL import", "OS secrets store on operator's machine",
            "Codex CLI session logs import on the Import page; add an OpenAI adapter in scripts/agent-collector/adapters/ for organisation usage/costs."),
        new("bedrock", "Amazon Bedrock (incl. Amazon Ergo)", "File import (JSONL / AWS CUR CSV)", "No key needed on server",
            "Upload Bedrock Model Invocation Logs (.jsonl) or AWS Cost and Usage Report CSV on the Import page."),
        new("gemini", "Google Gemini", "File import (Google Cloud Billing CSV)", "No key needed on server",
            "Export a Google Cloud Billing CSV for Gemini / Vertex AI SKUs and upload it on the Import page."),
        new("deepseek", "DeepSeek", "File import (Platform usage CSV)", "No key needed on server",
            "Export the DeepSeek Platform daily usage CSV and upload it on the Import page."),
        new("local-tools", "Claude Code, Codex CLI, OpenCode, Cline, Aider", "File import (local JSON / JSONL)", "No key needed on server",
            "Upload session exports on the Import page. Prompts, replies and diffs are stripped before storage.")
    ];
}
