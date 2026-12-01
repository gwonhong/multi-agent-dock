using System.Security.Cryptography;
using System.Text;

namespace AgentDock.Core;

/// <summary>DPAPI (CurrentUser) for API keys and gateway tokens stored as BLOBs (2.4).</summary>
public static class Secrets
{
    private static readonly byte[] Entropy = "AgentDock.secrets.v1"u8.ToArray();

    public static byte[] Protect(string plain) =>
        ProtectedData.Protect(Encoding.UTF8.GetBytes(plain), Entropy, DataProtectionScope.CurrentUser);

    /// <summary>Null when the blob cannot be unsealed (different PC, user, or a reinstalled Windows).</summary>
    public static string? TryUnprotect(byte[]? blob)
    {
        if (blob is null || blob.Length == 0) return null;
        try
        {
            return Encoding.UTF8.GetString(ProtectedData.Unprotect(blob, Entropy, DataProtectionScope.CurrentUser));
        }
        catch (CryptographicException)
        {
            return null;
        }
    }
}
