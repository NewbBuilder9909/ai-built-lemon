using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using ProgrammePulse.Models.AgentActivity;

namespace ProgrammePulse.Services.AgentActivity;

public interface IAgentActivityIngestTokenService
{
    Task<AgentActivityIngestTokenActionResult> CreateTokenAsync(Guid tenantId, string label, int? memberId, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<AgentActivityIngestTokenSummary>> ListTokensAsync(Guid tenantId, CancellationToken cancellationToken = default);
    Task<AgentActivityIngestTokenActionResult> RevokeTokenAsync(Guid tenantId, Guid tokenKey, CancellationToken cancellationToken = default);
    Task<AuthenticatedIngestToken?> AuthenticateWriteTokenAsync(string? rawToken, CancellationToken cancellationToken = default);
}

public interface IAgentActivityIngestService
{
    Task<(AgentActivityIngestResponse? Response, IReadOnlyList<string> Errors)> IngestAsync(
        Guid tenantId, AgentActivityIngestRequest? request, CancellationToken cancellationToken = default);
}

/// <summary>
/// Manages write-only collector ingest tokens. Raw tokens are generated with
/// 256 bits of cryptographic entropy, returned once to the Admin, and stored
/// only as SHA-256 hex digests. Tokens carry the single scope
/// <c>agent_activity:write</c> and never grant read or Admin access.
/// </summary>
public sealed class AgentActivityIngestTokenService(IAgentActivityRepository repository, TimeProvider clock) : IAgentActivityIngestTokenService
{
    public const string WriteScope = "agent_activity:write";
    public const string TokenPrefixMarker = "asq_ing_";

    public async Task<AgentActivityIngestTokenActionResult> CreateTokenAsync(Guid tenantId, string label, int? memberId, CancellationToken cancellationToken = default)
    {
        var cleanLabel = string.IsNullOrWhiteSpace(label) ? "Local collector" : label.Trim();
        if (cleanLabel.Length > 128)
        {
            return new AgentActivityIngestTokenActionResult(false, "Token label must be 128 characters or fewer.");
        }

        var rawToken = GenerateRawToken();
        var hash = ComputeSha256Hex(rawToken);
        var displayPrefix = rawToken[..Math.Min(16, rawToken.Length)];
        var tokenKey = Guid.NewGuid();
        var nowUtc = clock.GetUtcNow().UtcDateTime;

        await repository.CreateIngestTokenAsync(tenantId, tokenKey, cleanLabel, displayPrefix, hash, WriteScope, memberId, nowUtc, cancellationToken);

        return new AgentActivityIngestTokenActionResult(
            true,
            $"Created write-only ingest token '{cleanLabel}'. Copy it now — it will not be shown again.",
            new CreatedIngestToken(tokenKey, cleanLabel, rawToken, displayPrefix, WriteScope));
    }

    public Task<IReadOnlyList<AgentActivityIngestTokenSummary>> ListTokensAsync(Guid tenantId, CancellationToken cancellationToken = default) =>
        repository.ListIngestTokensAsync(tenantId, cancellationToken);

    public async Task<AgentActivityIngestTokenActionResult> RevokeTokenAsync(Guid tenantId, Guid tokenKey, CancellationToken cancellationToken = default)
    {
        var revoked = await repository.RevokeIngestTokenAsync(tenantId, tokenKey, clock.GetUtcNow().UtcDateTime, cancellationToken);
        return revoked
            ? new AgentActivityIngestTokenActionResult(true, "Ingest token revoked. Any collector using it can no longer push data.")
            : new AgentActivityIngestTokenActionResult(false, "Token not found or already revoked.");
    }

    public async Task<AuthenticatedIngestToken?> AuthenticateWriteTokenAsync(string? rawToken, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(rawToken)) return null;
        var trimmed = rawToken.Trim();
        if (!trimmed.StartsWith(TokenPrefixMarker, StringComparison.Ordinal) || trimmed.Length < 24 || trimmed.Length > 200)
        {
            return null;
        }

        var computedHash = ComputeSha256Hex(trimmed);
        var found = await repository.FindActiveIngestTokenByHashAsync(computedHash, cancellationToken);
        if (found is null) return null;

        var computedBytes = Encoding.UTF8.GetBytes(computedHash);
        var storedBytes = Encoding.UTF8.GetBytes(found.Value.TokenHash);
        if (!CryptographicOperations.FixedTimeEquals(computedBytes, storedBytes))
        {
            return null;
        }

        if (!string.Equals(found.Value.Scope, WriteScope, StringComparison.Ordinal))
        {
            return null;
        }

        await repository.TouchIngestTokenLastUsedAsync(found.Value.TenantId, found.Value.TokenKey, clock.GetUtcNow().UtcDateTime, cancellationToken);
        return new AuthenticatedIngestToken(found.Value.TenantId, found.Value.TokenKey, found.Value.Scope);
    }

    public static string GenerateRawToken()
    {
        var bytes = RandomNumberGenerator.GetBytes(32);
        var encoded = Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        return TokenPrefixMarker + encoded;
    }

    public static string ComputeSha256Hex(string value)
    {
        var digest = SHA256.HashData(Encoding.UTF8.GetBytes(value));
        return Convert.ToHexStringLower(digest);
    }
}

/// <summary>
/// Validates normalised collector rows and upserts them into the existing
/// AgentActivity tables using deterministic stable IDs, so re-pushing the
/// same date range updates existing records instead of double-counting.
/// </summary>
public sealed class AgentActivityIngestService(IAgentActivityRepository repository, TimeProvider clock) : IAgentActivityIngestService
{
    public const int MaxRowsPerBatch = 5_000;

    public async Task<(AgentActivityIngestResponse? Response, IReadOnlyList<string> Errors)> IngestAsync(
        Guid tenantId, AgentActivityIngestRequest? request, CancellationToken cancellationToken = default)
    {
        var (doc, errors) = BuildDocument(request, clock.GetUtcNow().UtcDateTime);
        if (errors.Count > 0 || doc is null)
        {
            return (null, errors);
        }

        var importKey = Guid.NewGuid();
        var sourceLabel = string.IsNullOrWhiteSpace(request?.Source) ? "local-collector" : request!.Source!.Trim();
        if (sourceLabel.Length > 120) sourceLabel = sourceLabel[..120];
        var fileName = $"collector:{sourceLabel}";

        await repository.SaveImportAsync(tenantId, importKey, fileName, doc, memberId: null, clock.GetUtcNow().UtcDateTime, cancellationToken);

        return (new AgentActivityIngestResponse(true, importKey, doc.Runs.Count, doc.Costs.Count), []);
    }

    public static (AgentActivityDocument? Document, IReadOnlyList<string> Errors) BuildDocument(AgentActivityIngestRequest? request, DateTime nowUtc)
    {
        if (request is null) return (null, ["Request body is required."]);
        if (request.Rows is null || request.Rows.Count == 0) return (null, ["At least one normalised usage row is required."]);
        if (request.Rows.Count > MaxRowsPerBatch) return (null, [$"A single push may contain at most {MaxRowsPerBatch} rows."]);

        var errors = new List<string>();
        var runs = new Dictionary<string, AgentRun>(StringComparer.Ordinal);
        var costs = new Dictionary<string, AgentCost>(StringComparer.Ordinal);
        var defaultSource = Clean(request.Source, 64) ?? "local-collector";

        for (var i = 0; i < request.Rows.Count; i++)
        {
            var row = request.Rows[i];
            if (row is null)
            {
                errors.Add($"Row {i} is null.");
                continue;
            }

            if (string.IsNullOrWhiteSpace(row.Date) || !DateOnly.TryParseExact(row.Date.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            {
                errors.Add($"Row {i}: date must be YYYY-MM-DD.");
                continue;
            }

            var vendor = Clean(row.Vendor, 64);
            if (vendor is null)
            {
                errors.Add($"Row {i}: vendor is required.");
                continue;
            }

            if (row.InputTokens is < 0 || row.OutputTokens is < 0 || row.CachedTokens is < 0)
            {
                errors.Add($"Row {i}: token counts cannot be negative.");
                continue;
            }

            if (row.Cost is < 0)
            {
                errors.Add($"Row {i}: cost cannot be negative.");
                continue;
            }

            var currency = Clean(row.Currency, 8)?.ToUpperInvariant();
            if (currency is not null && (currency.Length != 3 || !currency.All(char.IsAsciiLetterUpper)))
            {
                errors.Add($"Row {i}: currency must be a 3-letter ISO code when provided.");
                continue;
            }

            var workspace = Clean(row.Workspace, 128);
            var model = Clean(row.Model, 128);
            var source = Clean(row.Source, 64) ?? defaultSource;
            var dayKey = day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            var startedUtc = day.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);
            var completedUtc = startedUtc.AddDays(1).AddSeconds(-1);

            var stableKey = BuildStableId(vendor, dayKey, workspace, model, source);
            var runId = $"ingest:run:{stableKey}";
            var costId = $"ingest:cost:{stableKey}";
            var displayTool = DisplayVendorTool(vendor);

            runs[runId] = new AgentRun(
                ExternalId: runId,
                Tool: displayTool,
                ConnectionId: source,
                SourceExternalId: workspace is null ? $"{dayKey}:{model ?? "unknown"}" : $"{dayKey}:{workspace}:{model ?? "unknown"}",
                ActorType: "agent",
                Status: "completed",
                WorkItemExternalId: null,
                StartedUtc: startedUtc,
                CompletedUtc: completedUtc,
                Model: model);

            if (row.InputTokens is not null || row.OutputTokens is not null || row.CachedTokens is not null || row.Cost is not null)
            {
                costs[costId] = new AgentCost(
                    ExternalId: costId,
                    RunExternalId: runId,
                    WorkItemExternalId: null,
                    InputTokens: row.InputTokens,
                    OutputTokens: row.OutputTokens,
                    Amount: row.Cost,
                    Currency: currency,
                    CachedTokens: row.CachedTokens,
                    Workspace: workspace,
                    Source: source);
            }
        }

        if (errors.Count > 0) return (null, errors);

        var doc = new AgentActivityDocument(
            SchemaVersion: AgentActivityParser.SupportedSchemaVersion,
            SourceTenantLabel: defaultSource,
            AsOfUtc: request.AsOfUtc ?? nowUtc,
            WorkItems: [],
            Runs: runs.Values.ToList(),
            Interactions: [],
            Costs: costs.Values.ToList(),
            Artifacts: [],
            Decisions: [],
            HasInteractions: false,
            HasCosts: costs.Count > 0,
            Notes: [$"Pushed {request.Rows.Count} normalised row(s) from {defaultSource}."]);

        return (doc, []);
    }

    public static string BuildStableId(string vendor, string dayKey, string? workspace, string? model, string source)
    {
        var raw = $"{vendor.ToLowerInvariant()}|{dayKey}|{(workspace ?? "_").ToLowerInvariant()}|{(model ?? "_").ToLowerInvariant()}|{source.ToLowerInvariant()}";
        // Deterministic SHA-256 prefix keeps externalId well within NVARCHAR(128) regardless of workspace/model length.
        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(raw)))[..24];
        var prefix = $"{vendor.ToLowerInvariant()}:{dayKey}:";
        var combined = prefix + hash;
        return combined.Length <= 110 ? combined : combined[..110];
    }

    private static string DisplayVendorTool(string vendor) => vendor.ToLowerInvariant() switch
    {
        "anthropic" or "claude" => "Anthropic",
        "openai" or "chatgpt" => "OpenAI",
        "cursor" => "Cursor",
        "deepseek" => "DeepSeek",
        "gemini" or "google" => "Google Gemini",
        "bedrock" or "aws-bedrock" => "Amazon Bedrock",
        "openrouter" => "OpenRouter",
        "xai" => "xAI",
        "copilot" or "github-copilot" => "GitHub Copilot",
        "windsurf" => "Windsurf",
        _ => vendor
    };

    private static string? Clean(string? value, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var trimmed = value.Trim();
        return trimmed.Length > maxLength ? trimmed[..maxLength] : trimmed;
    }
}
