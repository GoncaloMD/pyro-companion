using System.Net;
using System.Text;

namespace Companion.Core.Auth;

/// <summary>The authorization redirect as the loopback listener received it.</summary>
public sealed record AuthorizationCallback(string? Code, string? State, string? Error, string? ErrorDescription);

/// <summary>
/// Listens on the first free registered loopback port (redirect URIs must match exactly, so a short fixed list,
/// spike 5) for the one browser redirect that carries the authorization code.
/// </summary>
public sealed class LoopbackReceiver : IDisposable
{
    private readonly HttpListener _listener;

    public string RedirectUri { get; }

    private LoopbackReceiver(HttpListener listener, string redirectUri)
    {
        _listener = listener;
        RedirectUri = redirectUri;
    }

    public static LoopbackReceiver Start(IEnumerable<int> ports)
    {
        foreach (var port in ports)
        {
            var listener = new HttpListener();
            listener.Prefixes.Add($"http://127.0.0.1:{port}/callback/");
            try
            {
                listener.Start();
                return new LoopbackReceiver(listener, $"http://127.0.0.1:{port}/callback");
            }
            catch (HttpListenerException)
            {
                listener.Close(); // taken: try the next one
            }
        }
        throw new InvalidOperationException("Every sign-in port (47613–47615) is in use. Close the program using them and try again.");
    }

    /// <summary>Wait for the redirect, answer the browser tab, and return what it carried.</summary>
    public async Task<AuthorizationCallback> WaitAsync(TimeSpan timeout, Func<AuthorizationCallback, string> pageText, CancellationToken ct)
    {
        var context = await _listener.GetContextAsync().WaitAsync(timeout, ct);
        var query = System.Web.HttpUtility.ParseQueryString(context.Request.Url?.Query ?? "");
        var callback = new AuthorizationCallback(query["code"], query["state"], query["error"], query["error_description"]);

        var html = $"<!DOCTYPE html><meta charset=utf-8><title>Pyro Companion</title>" +
                   $"<body style='font:16px system-ui;margin:3rem'>{WebUtility.HtmlEncode(pageText(callback))}</body>";
        var bytes = Encoding.UTF8.GetBytes(html);
        context.Response.ContentType = "text/html; charset=utf-8";
        await context.Response.OutputStream.WriteAsync(bytes, ct);
        context.Response.Close();
        return callback;
    }

    public void Dispose() => _listener.Close();
}
