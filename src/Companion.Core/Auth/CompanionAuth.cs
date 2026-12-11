using System.Diagnostics;
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Companion.Core.Security;

namespace Companion.Core.Auth;

/// <summary>The companion's sign-in ended: revoked in Settings, signed out everywhere, or never linked.</summary>
public sealed class CompanionUnlinkedException(string message) : Exception(message);

/// <summary>What a fresh sign-in produced (claims only: tokens never leave this class).</summary>
public sealed record LinkResult(string UserId, string? SessionId, string? Email);

/// <summary>
/// The companion's own Supabase session through the OAuth 2.1 server (spike 5, option A): a public PKCE client
/// with a loopback redirect; the refresh token rotates on every use and is kept in <see cref="ISecretStore"/>.
/// Access tokens live in memory only.
/// </summary>
public sealed class CompanionAuth
{
    private readonly CompanionOptions _options;
    private readonly ISecretStore _secrets;
    private readonly HttpClient _http;
    private readonly Func<Uri, Task> _openBrowser;
    private readonly TimeProvider _time;
    private readonly SemaphoreSlim _refreshLock = new(1, 1);
    private string? _accessToken;
    private DateTimeOffset _accessExpiresAt;

    public CompanionAuth(CompanionOptions options, ISecretStore secrets, HttpClient http,
        Func<Uri, Task>? openBrowser = null, TimeProvider? time = null)
    {
        _options = options;
        _secrets = secrets;
        _http = http;
        _openBrowser = openBrowser ?? OpenInDefaultBrowser;
        _time = time ?? TimeProvider.System;
    }

    public bool IsLinked => LoadStored() is not null;

    /// <summary>
    /// Link this computer: open the consent page in the browser, wait for its redirect, trade the code for this
    /// device's own tokens. <paramref name="timeout"/> bounds the wait for the user.
    /// </summary>
    public async Task<LinkResult> LinkAsync(TimeSpan timeout, CancellationToken ct = default)
    {
        var pkce = Pkce.Create();
        using var receiver = LoopbackReceiver.Start(_options.LoopbackPorts);
        var authorize = new Uri(
            $"{_options.SupabaseUrl}/auth/v1/oauth/authorize?response_type=code" +
            $"&client_id={Uri.EscapeDataString(_options.OAuthClientId)}&redirect_uri={Uri.EscapeDataString(receiver.RedirectUri)}" +
            $"&state={pkce.State}&code_challenge={pkce.Challenge}&code_challenge_method=S256");

        await _openBrowser(await ConsentPageAsync(authorize, ct));

        // Only this request's answer counts: a tab left from an earlier attempt (or a browser retry) may hit the
        // same port with another state; it's told so and the wait goes on
        var deadline = _time.GetUtcNow() + timeout;
        AuthorizationCallback callback;
        while (true)
        {
            var left = deadline - _time.GetUtcNow();
            if (left <= TimeSpan.Zero) throw new TimeoutException("Linking timed out: no answer from the browser.");
            callback = await receiver.WaitAsync(left, cb =>
                cb.State != pkce.State
                    ? "This tab belongs to an older link request. Use the newest Pyro Companion tab, or start again from Pyro Companion."
                    : cb.Code is not null
                        ? "Linked. You can close this tab and go back to Pyro Companion."
                        : $"Not linked: {cb.ErrorDescription ?? cb.Error ?? "no code"}. You can close this tab.", ct);
            if (callback.State == pkce.State) break;
        }

        if (callback.Error is not null) throw new InvalidOperationException($"Linking was declined: {callback.ErrorDescription ?? callback.Error}");
        if (callback.Code is null) throw new InvalidOperationException("Linking failed: the browser's answer carried no code.");

        var tokens = await TokenRequestAsync(new Dictionary<string, string>
        {
            ["grant_type"] = "authorization_code",
            ["code"] = callback.Code,
            ["redirect_uri"] = receiver.RedirectUri,
            ["client_id"] = _options.OAuthClientId,
            ["code_verifier"] = pkce.Verifier,
        }, ct);
        Keep(tokens);

        var claims = JwtClaims(_accessToken!);
        return new LinkResult(claims["sub"]?.GetValue<string>() ?? "", claims["session_id"]?.GetValue<string>(), claims["email"]?.GetValue<string>());
    }

    /// <summary>
    /// Until the webapp's consent page is live, Supabase would send the browser to a page that doesn't exist:
    /// read its redirect and open the same request on <see cref="CompanionOptions.ConsentOriginOverride"/>.
    /// </summary>
    private async Task<Uri> ConsentPageAsync(Uri authorize, CancellationToken ct)
    {
        if (_options.ConsentOriginOverride is not { } origin) return authorize;
        using var handler = new HttpClientHandler { AllowAutoRedirect = false };
        using var noRedirect = new HttpClient(handler);
        noRedirect.DefaultRequestHeaders.Add("apikey", _options.PublishableKey);
        using var response = await noRedirect.GetAsync(authorize, ct);
        var location = response.Headers.Location
            ?? throw new InvalidOperationException($"Sign-in didn't start ({(int)response.StatusCode}). Is the OAuth server on?");
        if (!location.IsAbsoluteUri) location = new Uri(new Uri(_options.SupabaseUrl), location);
        return new Uri($"{origin.TrimEnd('/')}/companion/link{location.Query}");
    }

    /// <summary>A valid access token: the cached one, else a refresh (which rotates the stored refresh token).</summary>
    public async Task<string> GetAccessTokenAsync(bool forceRefresh = false, CancellationToken ct = default)
    {
        if (!forceRefresh && _accessToken is not null && _time.GetUtcNow() < _accessExpiresAt - TimeSpan.FromMinutes(1))
            return _accessToken;

        await _refreshLock.WaitAsync(ct);
        try
        {
            // Another caller may have refreshed while this one waited
            if (!forceRefresh && _accessToken is not null && _time.GetUtcNow() < _accessExpiresAt - TimeSpan.FromMinutes(1))
                return _accessToken;

            var stored = LoadStored() ?? throw new CompanionUnlinkedException("This computer isn't linked yet.");
            JsonObject tokens;
            try
            {
                tokens = await TokenRequestAsync(new Dictionary<string, string>
                {
                    ["grant_type"] = "refresh_token",
                    ["refresh_token"] = stored.RefreshToken,
                    ["client_id"] = stored.ClientId,
                }, ct);
            }
            catch (TokenEndpointException e) when (e.Status is HttpStatusCode.BadRequest or HttpStatusCode.Unauthorized
                                                   && e.ErrorCode is not null && SessionGoneCodes.Contains(e.ErrorCode))
            {
                // The session is gone (cut off in Settings, unlinked, expired): forget it
                Forget();
                throw new CompanionUnlinkedException($"This computer was unlinked ({e.ErrorCode ?? "refresh refused"}).");
            }
            Keep(tokens, stored.ClientId);
            return _accessToken!;
        }
        finally
        {
            _refreshLock.Release();
        }
    }

    /// <summary>Drop the saved session on this computer (it stays valid server-side until revoked there).</summary>
    public void Forget()
    {
        _secrets.Delete();
        _accessToken = null;
    }

    // ---- internals ---------------------------------------------------------------------------------------------

    /// <summary>
    /// Supabase's answers that mean the session is over (spike 5 saw refresh_token_not_found after a cut-off,
    /// an app revoke and a global sign-out). Anything else is treated as a passing failure and retried.
    /// </summary>
    private static readonly HashSet<string> SessionGoneCodes =
    [
        "refresh_token_not_found", "refresh_token_already_used", "session_not_found", "session_expired",
        "invalid_grant", "user_not_found", "user_banned",
    ];

    private sealed record StoredSession(string ClientId, string RefreshToken);

    private StoredSession? LoadStored()
    {
        if (_secrets.Load() is not { } json) return null;
        try
        {
            var node = JsonNode.Parse(json);
            var clientId = node?["client_id"]?.GetValue<string>();
            var refresh = node?["refresh_token"]?.GetValue<string>();
            return clientId is null || refresh is null ? null : new StoredSession(clientId, refresh);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private void Keep(JsonObject tokens, string? clientId = null)
    {
        var access = tokens["access_token"]?.GetValue<string>() ?? throw new InvalidOperationException("No access token in the answer.");
        var refresh = tokens["refresh_token"]?.GetValue<string>() ?? throw new InvalidOperationException("No refresh token in the answer.");
        var expiresIn = tokens["expires_in"]?.GetValue<int>() ?? 3600;
        _secrets.Save(new JsonObject { ["client_id"] = clientId ?? _options.OAuthClientId, ["refresh_token"] = refresh }.ToJsonString());
        _accessToken = access;
        _accessExpiresAt = _time.GetUtcNow().AddSeconds(expiresIn);
    }

    private sealed class TokenEndpointException(HttpStatusCode status, string? errorCode, string message) : Exception(message)
    {
        public HttpStatusCode Status { get; } = status;
        public string? ErrorCode { get; } = errorCode;
    }

    private async Task<JsonObject> TokenRequestAsync(Dictionary<string, string> form, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, $"{_options.SupabaseUrl}/auth/v1/oauth/token")
        {
            Content = new FormUrlEncodedContent(form),
        };
        request.Headers.Add("apikey", _options.PublishableKey);
        using var response = await _http.SendAsync(request, ct);
        var body = await response.Content.ReadAsStringAsync(ct);
        if (!response.IsSuccessStatusCode)
        {
            string? code = null;
            try { code = JsonNode.Parse(body)?["error_code"]?.GetValue<string>(); } catch (JsonException) { }
            throw new TokenEndpointException(response.StatusCode, code, $"token endpoint {(int)response.StatusCode} {code}");
        }
        return JsonNode.Parse(body)?.AsObject() ?? throw new InvalidOperationException("Empty token answer.");
    }

    internal static JsonObject JwtClaims(string jwt)
    {
        var part = jwt.Split('.')[1].Replace('-', '+').Replace('_', '/');
        part = part.PadRight(part.Length + (4 - part.Length % 4) % 4, '=');
        return JsonNode.Parse(Convert.FromBase64String(part))!.AsObject();
    }

    private static Task OpenInDefaultBrowser(Uri url)
    {
        Process.Start(new ProcessStartInfo(url.ToString()) { UseShellExecute = true });
        return Task.CompletedTask;
    }
}
