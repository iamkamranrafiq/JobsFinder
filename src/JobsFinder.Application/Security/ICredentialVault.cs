namespace JobsFinder.Application.Security;

/// <summary>
/// Stores and retrieves mailbox OAuth tokens and BYOK keys, encrypted (spec 3.9, 3.18). Secrets never appear in DTOs,
/// logs or exception messages. Implemented in an outer project (e.g. KeyVaultCredentialVault); tests use fakes.
/// </summary>
public interface ICredentialVault
{
    /// <summary>Stores the secret under the key, replacing any earlier one.</summary>
    Task StoreAsync(CredentialKey key, string secret, CancellationToken cancellationToken);

    /// <summary>The secret, or null when none is stored.</summary>
    Task<string?> GetAsync(CredentialKey key, CancellationToken cancellationToken);

    /// <summary>Removes the secret. False when none was stored.</summary>
    Task<bool> DeleteAsync(CredentialKey key, CancellationToken cancellationToken);
}

public enum CredentialKind
{
    MailboxOAuthToken,
    ByokApiKey,
}

/// <param name="TenantId">Whose credential it is.</param>
/// <param name="Kind">What it is.</param>
/// <param name="Name">Which one, e.g. "gmail" or "anthropic".</param>
public sealed record CredentialKey(Guid TenantId, CredentialKind Kind, string Name);
