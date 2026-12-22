using System.Security.Cryptography;
using System.Text;
using ProgrammePulse.Models.ProgrammeAgent;

namespace ProgrammePulse.Services.ProgrammeAgent;

public interface IProgrammeAgentMcpTokenService
{
    Task<ProgrammeAgentMcpTokenActionResult> CreateTokenAsync(
        Guid tenantId,
        string label,
        bool includeCommercials,
        int? memberId,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<ProgrammeAgentMcpTokenSummary>> ListTokensAsync(Guid tenantId, CancellationToken cancellationToken = default);

    Task<ProgrammeAgentMcpTokenActionResult> RevokeTokenAsync(Guid tenantId, Guid tokenKey, CancellationToken cancellationToken = default);

    Task<AuthenticatedMcpToken?> AuthenticateReadTokenAsync(string? rawToken, CancellationToken cancellationToken = default);
}

/// <summary>
/// Manages read-only MCP tokens for external LLM clients. Raw tokens are
/// generated with 256 bits of cryptographic entropy, returned once to the
/// Admin, and stored only as SHA-256 hex digests. Tokens carry either
/// <c>programme_agent:read</c> or <c>programme_agent:read_commercials</c> and
/// never grant write, ingest, or StaffOps session access.
/// </summary>
public sealed class ProgrammeAgentMcpTokenService(IProgrammeAgentMcpTokenRepository repository, TimeProvider clock) : IProgrammeAgentMcpTokenService
{
    public const string ReadScope = "programme_agent:read";
    public const string ReadCommercialsScope = "programme_agent:read_commercials";
    public const string TokenPrefixMarker = "asq_mcp_";

    public async Task<ProgrammeAgentMcpTokenActionResult> CreateTokenAsync(
        Guid tenantId,
        string label,
        bool includeCommercials,
        int? memberId,
        CancellationToken cancellationToken = default)
    {
        var cleanLabel = string.IsNullOrWhiteSpace(label) ? "External LLM client" : label.Trim();
        if (cleanLabel.Length > 128)
        {
            return new ProgrammeAgentMcpTokenActionResult(false, "Token label must be 128 characters or fewer.");
        }

        var scope = includeCommercials ? ReadCommercialsScope : ReadScope;
        var rawToken = GenerateRawToken();
        var hash = ComputeSha256Hex(rawToken);
        var displayPrefix = rawToken[..Math.Min(16, rawToken.Length)];
        var tokenKey = Guid.NewGuid();
        var nowUtc = clock.GetUtcNow().UtcDateTime;

        await repository.CreateTokenAsync(
            tenantId, tokenKey, cleanLabel, displayPrefix, hash, scope, includeCommercials, memberId, nowUtc, cancellationToken);

        return new ProgrammeAgentMcpTokenActionResult(
            true,
            $"Created read-only MCP token '{cleanLabel}' ({scope}). Copy it now — it will not be shown again.",
            new CreatedProgrammeAgentMcpToken(tokenKey, cleanLabel, rawToken, displayPrefix, scope, includeCommercials));
    }

    public Task<IReadOnlyList<ProgrammeAgentMcpTokenSummary>> ListTokensAsync(Guid tenantId, CancellationToken cancellationToken = default) =>
        repository.ListTokensAsync(tenantId, cancellationToken);

    public async Task<ProgrammeAgentMcpTokenActionResult> RevokeTokenAsync(Guid tenantId, Guid tokenKey, CancellationToken cancellationToken = default)
    {
        var revoked = await repository.RevokeTokenAsync(tenantId, tokenKey, clock.GetUtcNow().UtcDateTime, cancellationToken);
        return revoked
            ? new ProgrammeAgentMcpTokenActionResult(true, "MCP token revoked. Any client using it can no longer query AssayerHQ.")
            : new ProgrammeAgentMcpTokenActionResult(false, "Token not found or already revoked.");
    }

    public async Task<AuthenticatedMcpToken?> AuthenticateReadTokenAsync(string? rawToken, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(rawToken)) return null;
        var trimmed = rawToken.Trim();
        if (!trimmed.StartsWith(TokenPrefixMarker, StringComparison.Ordinal) || trimmed.Length < 24 || trimmed.Length > 200)
        {
            return null;
        }

        var candidateHash = ComputeSha256Hex(trimmed);
        var stored = await repository.FindActiveTokenByHashAsync(candidateHash, cancellationToken);
        if (stored is null) return null;

        var candidateBytes = Encoding.ASCII.GetBytes(candidateHash);
        var storedBytes = Encoding.ASCII.GetBytes(stored.Value.TokenHash);
        if (candidateBytes.Length != storedBytes.Length || !CryptographicOperations.FixedTimeEquals(candidateBytes, storedBytes))
        {
            return null;
        }

        var scopeValid = stored.Value.IncludeCommercials
            ? string.Equals(stored.Value.Scope, ReadCommercialsScope, StringComparison.Ordinal)
            : string.Equals(stored.Value.Scope, ReadScope, StringComparison.Ordinal);

        if (!scopeValid)
        {
            return null;
        }

        await repository.TouchTokenLastUsedAsync(stored.Value.TenantId, stored.Value.TokenKey, clock.GetUtcNow().UtcDateTime, cancellationToken);
        return new AuthenticatedMcpToken(stored.Value.TenantId, stored.Value.TokenKey, stored.Value.Scope, stored.Value.IncludeCommercials);
    }

    public static string GenerateRawToken()
    {
        Span<byte> entropy = stackalloc byte[32];
        RandomNumberGenerator.Fill(entropy);
        var base64Url = Convert.ToBase64String(entropy)
            .Replace('+', '-')
            .Replace('/', '_')
            .TrimEnd('=');
        return TokenPrefixMarker + base64Url;
    }

    public static string ComputeSha256Hex(string value) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
}
