using NPoco;
using ProgrammePulse.Data.Dtos;
using ProgrammePulse.Models.ProgrammeAgent;
using Umbraco.Cms.Infrastructure.Scoping;

namespace ProgrammePulse.Services.ProgrammeAgent;

public interface IProgrammeAgentMcpTokenRepository
{
    Task CreateTokenAsync(
        Guid tenantId,
        Guid tokenKey,
        string label,
        string tokenPrefix,
        string tokenHash,
        string scope,
        bool includeCommercials,
        int? createdByMemberId,
        DateTime nowUtc,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<ProgrammeAgentMcpTokenSummary>> ListTokensAsync(Guid tenantId, CancellationToken cancellationToken = default);

    Task<bool> RevokeTokenAsync(Guid tenantId, Guid tokenKey, DateTime nowUtc, CancellationToken cancellationToken = default);

    Task<(Guid TenantId, Guid TokenKey, string TokenHash, string Scope, bool IncludeCommercials)?> FindActiveTokenByHashAsync(
        string tokenHash,
        CancellationToken cancellationToken = default);

    Task TouchTokenLastUsedAsync(Guid tenantId, Guid tokenKey, DateTime nowUtc, CancellationToken cancellationToken = default);
}

public sealed class ProgrammeAgentMcpTokenRepository(IScopeProvider scopeProvider) : IProgrammeAgentMcpTokenRepository
{
    public async Task CreateTokenAsync(
        Guid tenantId,
        Guid tokenKey,
        string label,
        string tokenPrefix,
        string tokenHash,
        string scopeValue,
        bool includeCommercials,
        int? createdByMemberId,
        DateTime nowUtc,
        CancellationToken cancellationToken = default)
    {
        using var scope = scopeProvider.CreateScope();
        await scope.Database.InsertAsync(new ProgrammeAgentMcpTokenDto
        {
            TokenKey = tokenKey,
            TenantId = tenantId,
            Label = Fit(label, 128) ?? "MCP client token",
            TokenPrefix = Fit(tokenPrefix, 24) ?? "asq_mcp_",
            TokenHash = tokenHash,
            Scope = scopeValue,
            IncludeCommercials = includeCommercials,
            CreatedByMemberId = createdByMemberId,
            CreatedAtUtc = nowUtc
        });
        scope.Complete();
    }

    public async Task<IReadOnlyList<ProgrammeAgentMcpTokenSummary>> ListTokensAsync(Guid tenantId, CancellationToken cancellationToken = default)
    {
        using var scope = scopeProvider.CreateScope(autoComplete: true);
        var rows = await scope.Database.FetchAsync<ProgrammeAgentMcpTokenDto>(
            Sql.Builder.Where("tenantId = @0", tenantId).OrderBy("createdAtUtc DESC, id DESC"), cancellationToken);
        return rows.Select(r => new ProgrammeAgentMcpTokenSummary(
            r.TokenKey, r.Label, r.TokenPrefix, r.Scope, r.IncludeCommercials, r.CreatedAtUtc, r.LastUsedAtUtc, r.RevokedAtUtc)).ToList();
    }

    public async Task<bool> RevokeTokenAsync(Guid tenantId, Guid tokenKey, DateTime nowUtc, CancellationToken cancellationToken = default)
    {
        using var scope = scopeProvider.CreateScope();
        var existing = await scope.Database.FirstOrDefaultAsync<ProgrammeAgentMcpTokenDto>(
            Sql.Builder.Where("tenantId = @0 AND tokenKey = @1", tenantId, tokenKey));
        if (existing is null || existing.RevokedAtUtc.HasValue)
        {
            scope.Complete();
            return false;
        }

        existing.RevokedAtUtc = nowUtc;
        await scope.Database.UpdateAsync(existing);
        scope.Complete();
        return true;
    }

    public async Task<(Guid TenantId, Guid TokenKey, string TokenHash, string Scope, bool IncludeCommercials)?> FindActiveTokenByHashAsync(
        string tokenHash,
        CancellationToken cancellationToken = default)
    {
        using var scope = scopeProvider.CreateScope(autoComplete: true);
        var row = await scope.Database.FirstOrDefaultAsync<ProgrammeAgentMcpTokenDto>(
            Sql.Builder.Where("tokenHash = @0 AND revokedAtUtc IS NULL", tokenHash));
        return row is null ? null : (row.TenantId, row.TokenKey, row.TokenHash, row.Scope, row.IncludeCommercials);
    }

    public async Task TouchTokenLastUsedAsync(Guid tenantId, Guid tokenKey, DateTime nowUtc, CancellationToken cancellationToken = default)
    {
        using var scope = scopeProvider.CreateScope();
        await scope.Database.ExecuteAsync(
            $"UPDATE [{ProgrammeAgentMcpTokenDto.TableName}] SET [lastUsedAtUtc] = @0 WHERE [tenantId] = @1 AND [tokenKey] = @2",
            nowUtc, tenantId, tokenKey);
        scope.Complete();
    }

    private static string? Fit(string? value, int maxLength) =>
        string.IsNullOrWhiteSpace(value) ? null : (value.Trim().Length > maxLength ? value.Trim()[..maxLength] : value.Trim());
}
