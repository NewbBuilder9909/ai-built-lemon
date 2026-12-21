using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;

namespace ProgrammePulse.Services.AgentActivity;

public sealed record AgentActivityCredential(string ApiKey);

/// <summary>
/// Encrypts a tenant's AI vendor API key for storage under its own DataProtection
/// purpose string. No deployment-wide fallback: a missing or unreadable ciphertext
/// stops the sync and asks an admin to reconnect.
/// </summary>
public interface IAgentActivityCredentialProtector
{
    string Protect(AgentActivityCredential credential);

    AgentActivityCredential? Unprotect(string? protectedCredentialJson);
}

public sealed class AgentActivityCredentialProtector(IDataProtectionProvider dataProtectionProvider) : IAgentActivityCredentialProtector
{
    private const string Purpose = "ProgrammePulse.AgentActivity.Connection.Credential.v1";

    private readonly IDataProtector protector = dataProtectionProvider.CreateProtector(Purpose);

    public string Protect(AgentActivityCredential credential) =>
        protector.Protect(JsonSerializer.Serialize(credential));

    public AgentActivityCredential? Unprotect(string? protectedCredentialJson)
    {
        if (string.IsNullOrEmpty(protectedCredentialJson))
        {
            return null;
        }

        try
        {
            var cred = JsonSerializer.Deserialize<AgentActivityCredential>(protector.Unprotect(protectedCredentialJson));
            return cred is null || string.IsNullOrWhiteSpace(cred.ApiKey) ? null : cred;
        }
        catch (Exception ex) when (ex is CryptographicException or FormatException or JsonException)
        {
            return null;
        }
    }
}
