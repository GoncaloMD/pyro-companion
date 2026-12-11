using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;

namespace Companion.Core.Security;

/// <summary>Where the refresh token lives at rest (architecture §2: DPAPI on Windows, Keychain on macOS later).</summary>
public interface ISecretStore
{
    string? Load();
    void Save(string secret);
    void Delete();
}

/// <summary>DPAPI, current Windows user: only this user on this machine can read it back.</summary>
[SupportedOSPlatform("windows")]
public sealed class DpapiSecretStore(string path) : ISecretStore
{
    public string? Load()
    {
        if (!File.Exists(path)) return null;
        try
        {
            return Encoding.UTF8.GetString(ProtectedData.Unprotect(File.ReadAllBytes(path), null, DataProtectionScope.CurrentUser));
        }
        catch (CryptographicException)
        {
            return null; // another user's or a damaged file: as if not linked
        }
    }

    public void Save(string secret)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, ProtectedData.Protect(Encoding.UTF8.GetBytes(secret), null, DataProtectionScope.CurrentUser));
    }

    public void Delete()
    {
        if (File.Exists(path)) File.Delete(path);
    }
}

/// <summary>In memory: tests, and platforms without a store yet.</summary>
public sealed class MemorySecretStore : ISecretStore
{
    private string? _secret;
    public string? Load() => _secret;
    public void Save(string secret) => _secret = secret;
    public void Delete() => _secret = null;
}

public static class SecretStores
{
    /// <summary>The platform's store under the data directory.</summary>
    public static ISecretStore ForPlatform(CompanionOptions options) =>
        OperatingSystem.IsWindows()
            ? new DpapiSecretStore(Path.Combine(options.DataDirectory, "session.bin"))
            : new MemorySecretStore(); // macOS Keychain: with the macOS build (architecture §14.4)
}
