using System.Net;
using Companion.Core.Api;
using Companion.Core.Auth;

namespace Companion.Core.Upload;

/// <summary>
/// One server call as the signed-in device, with the two recoveries every uploader needs: an access token the server
/// refused gets one fresh token and one more try, and a device the server lost (P0002) is registered again and the
/// call tried once more. An unlinked session throws <see cref="CompanionUnlinkedException"/>.
/// </summary>
public sealed class ApiSession(CompanionAuth auth, DeviceRegistration device)
{
    public async Task<T> CallAsync<T>(Func<string, Task<T>> call, CancellationToken ct = default)
    {
        try
        {
            return await call(await auth.GetAccessTokenAsync(ct: ct));
        }
        catch (LedgerApiException e) when (e.Status == HttpStatusCode.Unauthorized)
        {
            // The access token was refused (expired early, clock skew): one fresh one, one more try
            return await call(await auth.GetAccessTokenAsync(forceRefresh: true, ct: ct));
        }
        catch (LedgerApiException e) when (e.IsDeviceNotRegistered)
        {
            await device.RegisterAsync(ct);
            return await call(await auth.GetAccessTokenAsync(ct: ct));
        }
    }
}
