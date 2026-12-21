using System.Text.Json;
using ProgrammePulse.Models.AgentActivity;

namespace ProgrammePulse.Services.AgentActivity;

public interface IAgentActivityConnectorService
{
    Task<IReadOnlyList<AgentActivityConnectionSummary>> ListConnectionsAsync(Guid tenantId, CancellationToken cancellationToken = default);

    Task<AgentActivityConnectorActionResult> ConnectAsync(Guid tenantId, string provider, string? apiKey, string? scope, int? memberId, CancellationToken cancellationToken = default);

    Task<AgentActivityConnectorActionResult> DisconnectAsync(Guid tenantId, string provider, CancellationToken cancellationToken = default);

    Task<AgentActivityConnectorActionResult> SyncAsync(Guid tenantId, string provider, int lookbackDays, int? memberId, CancellationToken cancellationToken = default);
}

/// <summary>
/// Manages per-tenant AI vendor API connectors for the Agent activity module.
/// Credentials are verified before storage, encrypted via DataProtection under a
/// dedicated purpose string, never logged, and cleared on disconnect.
/// </summary>
public sealed class AgentActivityConnectorService(
    IAgentActivityRepository repository,
    IAgentActivityCredentialProtector protector,
    IAgentActivityVendorClientRegistry clients,
    TimeProvider clock) : IAgentActivityConnectorService
{
    public Task<IReadOnlyList<AgentActivityConnectionSummary>> ListConnectionsAsync(Guid tenantId, CancellationToken cancellationToken = default) =>
        repository.ListConnectionsAsync(tenantId, cancellationToken);

    public async Task<AgentActivityConnectorActionResult> ConnectAsync(Guid tenantId, string provider, string? apiKey, string? scope, int? memberId, CancellationToken cancellationToken = default)
    {
        var descriptor = AgentActivityProviders.Find(provider);
        if (descriptor is null || !descriptor.SupportsLiveApi)
        {
            return new AgentActivityConnectorActionResult(false, "That vendor does not have a live REST connector. Use the Import page for file exports.", []);
        }

        if (string.IsNullOrWhiteSpace(apiKey) || apiKey.Trim().Length > 512)
        {
            return new AgentActivityConnectorActionResult(false, $"Enter a valid {descriptor.KeyKind}.", []);
        }

        var trimmedScope = string.IsNullOrWhiteSpace(scope) ? null : scope.Trim();
        if (descriptor.RequiresScope && (trimmedScope is null || trimmedScope.Length > 128))
        {
            return new AgentActivityConnectorActionResult(false, $"Enter {descriptor.ScopeLabel ?? "the organisation or team identifier"}.", []);
        }

        var client = clients.Find(descriptor.Id);
        if (client is null)
        {
            return new AgentActivityConnectorActionResult(false, $"No connector client is registered for {descriptor.DisplayName}.", []);
        }

        var trimmedKey = apiKey.Trim();
        (bool Ok, string Message) verify;
        try
        {
            verify = await client.VerifyAsync(trimmedKey, trimmedScope, cancellationToken);
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or InvalidOperationException
                                   || (ex is TaskCanceledException && !cancellationToken.IsCancellationRequested))
        {
            return new AgentActivityConnectorActionResult(false, $"{descriptor.DisplayName} could not be reached. Check the key and try again.", []);
        }

        if (!verify.Ok)
        {
            return new AgentActivityConnectorActionResult(false, verify.Message, []);
        }

        var now = clock.GetUtcNow().UtcDateTime;
        var protectedJson = protector.Protect(new AgentActivityCredential(trimmedKey));
        await repository.UpsertConnectionAsync(tenantId, descriptor.Id, AgentActivityConnectionStatus.Active, trimmedScope, protectedJson, memberId, now, cancellationToken);

        return new AgentActivityConnectorActionResult(true, $"Connected {descriptor.DisplayName}. {verify.Message}", []);
    }

    public async Task<AgentActivityConnectorActionResult> DisconnectAsync(Guid tenantId, string provider, CancellationToken cancellationToken = default)
    {
        var descriptor = AgentActivityProviders.Find(provider);
        if (descriptor is null) return new AgentActivityConnectorActionResult(false, "Unknown vendor.", []);

        var now = clock.GetUtcNow().UtcDateTime;
        var disconnected = await repository.DisconnectConnectionAsync(tenantId, descriptor.Id, now, cancellationToken);
        return disconnected
            ? new AgentActivityConnectorActionResult(true, $"Disconnected {descriptor.DisplayName}. The stored API key was deleted.", [])
            : new AgentActivityConnectorActionResult(false, $"{descriptor.DisplayName} was not connected.", []);
    }

    public async Task<AgentActivityConnectorActionResult> SyncAsync(Guid tenantId, string provider, int lookbackDays, int? memberId, CancellationToken cancellationToken = default)
    {
        var descriptor = AgentActivityProviders.Find(provider);
        if (descriptor is null || !descriptor.SupportsLiveApi)
            return new AgentActivityConnectorActionResult(false, "That vendor does not support live API sync.", []);

        var client = clients.Find(descriptor.Id);
        if (client is null)
            return new AgentActivityConnectorActionResult(false, $"No connector client is registered for {descriptor.DisplayName}.", []);

        var stored = await repository.GetConnectionSecretAsync(tenantId, descriptor.Id, cancellationToken);
        if (stored is null || !string.Equals(stored.Value.Status, AgentActivityConnectionStatus.Active, StringComparison.OrdinalIgnoreCase))
            return new AgentActivityConnectorActionResult(false, $"{descriptor.DisplayName} is not connected. Add an API key first.", []);

        var cred = protector.Unprotect(stored.Value.ProtectedCredentialJson);
        if (cred is null)
        {
            var nowErr = clock.GetUtcNow().UtcDateTime;
            await repository.RecordSyncOutcomeAsync(tenantId, descriptor.Id, AgentActivityConnectionStatus.Error, null, "Stored credential could not be decrypted. Please reconnect.", nowErr, cancellationToken);
            return new AgentActivityConnectorActionResult(false, $"The stored key for {descriptor.DisplayName} could not be read. Reconnect with a fresh key.", []);
        }

        var days = Math.Clamp(lookbackDays, 1, 31);
        var toUtc = clock.GetUtcNow().UtcDateTime;
        var fromUtc = toUtc.Date.AddDays(-(days - 1));

        AgentActivityVendorFetchResult fetched;
        try
        {
            fetched = await client.FetchAsync(cred.ApiKey, stored.Value.Scope, fromUtc, toUtc, cancellationToken);
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or InvalidOperationException
                                   || (ex is TaskCanceledException && !cancellationToken.IsCancellationRequested))
        {
            var safeErr = ex is InvalidOperationException ? ex.Message : $"{descriptor.DisplayName} could not be reached during sync.";
            var nowErr = clock.GetUtcNow().UtcDateTime;
            await repository.RecordSyncOutcomeAsync(tenantId, descriptor.Id, AgentActivityConnectionStatus.Error, null, safeErr, nowErr, cancellationToken);
            return new AgentActivityConnectorActionResult(false, safeErr, []);
        }

        var syncNow = clock.GetUtcNow().UtcDateTime;
        var fileLabel = $"connector:{descriptor.Id}:{syncNow:yyyyMMdd-HHmm}";
        await repository.SaveImportAsync(tenantId, Guid.NewGuid(), fileLabel, fetched.Document, memberId, syncNow, cancellationToken);
        await repository.RecordSyncOutcomeAsync(tenantId, descriptor.Id, AgentActivityConnectionStatus.Active, fetched.Summary, null, syncNow, cancellationToken);

        return new AgentActivityConnectorActionResult(true, fetched.Summary, fetched.Notes);
    }
}
