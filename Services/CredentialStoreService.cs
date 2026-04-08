using System.Collections.Concurrent;
using System.Text;

namespace ETDucky.Gateway.Services;

/// <summary>
/// Minimal local credential cache for gateway runtime usage.
/// This is intentionally lightweight for initial implementation.
/// </summary>
public class CredentialStoreService
{
    public const string KeyAmtDefaultUsername = "amt-default-username";
    public const string KeyAmtDefaultPassword = "amt-default-password";

    private readonly ConcurrentDictionary<string, string> _secrets = new(StringComparer.OrdinalIgnoreCase);

    public void Set(string key, string plaintext)
    {
        // Initial implementation stores local runtime secrets in-process only.
        // Cloud-side credential vaulting/encryption is the source of truth.
        _secrets[key] = Convert.ToBase64String(Encoding.UTF8.GetBytes(plaintext));
    }

    public string? Get(string key)
    {
        if (!_secrets.TryGetValue(key, out var encoded))
        {
            return null;
        }

        return Encoding.UTF8.GetString(Convert.FromBase64String(encoded));
    }

    public void SetAmtOrgDefaultCredentials(string? username, string? password)
    {
        if (!string.IsNullOrWhiteSpace(username))
        {
            Set(KeyAmtDefaultUsername, username.Trim());
        }

        if (!string.IsNullOrWhiteSpace(password))
        {
            Set(KeyAmtDefaultPassword, password);
        }
    }
}
