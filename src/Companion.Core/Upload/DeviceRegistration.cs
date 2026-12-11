using Companion.Core.Api;
using Companion.Core.Auth;
using Companion.Core.Storage;

namespace Companion.Core.Upload;

/// <summary>
/// This computer as the server knows it (client_devices): registered right after linking, and again whenever the
/// server says it doesn't know the device (it was cut off and linked anew, or its row was removed).
/// </summary>
public sealed class DeviceRegistration(CompanionAuth auth, LedgerApi api, CompanionDb db, CompanionOptions options)
{
    private const string DeviceIdKey = "device_id";

    public string? DeviceId => db.GetSetting(DeviceIdKey);

    public async Task<string> RegisterAsync(CancellationToken ct = default)
    {
        var token = await auth.GetAccessTokenAsync(ct: ct);
        var id = await api.RegisterDeviceAsync(token, Label(), Platform(), options.ClientVersion, ct);
        db.SetSetting(DeviceIdKey, id);
        return id;
    }

    public void Forget() => db.SetSetting(DeviceIdKey, null);

    /// <summary>The name Settings › Companion lists: the computer's own name.</summary>
    private static string Label()
    {
        var name = Environment.MachineName;
        return string.IsNullOrWhiteSpace(name) ? "This computer" : name.Length > 64 ? name[..64] : name;
    }

    private static string Platform() => OperatingSystem.IsWindows() ? "windows" : OperatingSystem.IsMacOS() ? "macos" : "other";
}
