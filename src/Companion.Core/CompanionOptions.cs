namespace Companion.Core;

/// <summary>
/// Where the companion talks to and keeps its data. Public values only: the project URL and publishable key are
/// the same ones the webapp ships to every browser, and an OAuth client id isn't a secret (public PKCE client).
/// </summary>
public sealed record CompanionOptions
{
    public const string DefaultSupabaseUrl = "https://ozntimrpgouonzoyfuey.supabase.co";
    public const string DefaultPublishableKey = "sb_publishable_ig1SNYwFNrDyUCwAnYl8iQ_Q_EbRfsO";

    /// <summary>
    /// The OAuth app "Pyro Companion" (a public PKCE client, loopback redirects on ports 47613-47615). A link keeps the
    /// client id it was made with (<c>CompanionAuth</c>), so changing this never breaks existing links;
    /// <c>PYRO_COMPANION_CLIENT_ID</c> or companion.json's <c>client_id</c> override it.
    /// </summary>
    public const string DefaultOAuthClientId = "3f2385ed-7335-4378-af34-dca3d152376b";

    public string SupabaseUrl { get; init; } = DefaultSupabaseUrl;
    public string PublishableKey { get; init; } = DefaultPublishableKey;
    public string OAuthClientId { get; init; } = DefaultOAuthClientId;

    /// <summary>Loopback ports registered as redirect URIs (http://127.0.0.1:{port}/callback); the first free one is used.</summary>
    public IReadOnlyList<int> LoopbackPorts { get; init; } = [47613, 47614, 47615];

    /// <summary>
    /// Until the webapp's /companion/link ships to the live site, Supabase's consent redirect lands on a page
    /// that doesn't exist yet. Set this to the origin serving the consent page (e.g. http://localhost:5173 for
    /// the dev server) and the sign-in opens it there instead (spike 5's workaround). Null in production.
    /// </summary>
    public string? ConsentOriginOverride { get; init; }

    /// <summary>
    /// The default data folder: <c>%LOCALAPPDATA%\PyroLedger\Companion</c>. Never <c>%LOCALAPPDATA%\PyroCompanion</c>:
    /// that's where Velopack installs the App, and installing / uninstalling replaces that folder (it wiped the
    /// alpha's saved sign-in and <c>companion.json</c> on 2026-12-03).
    /// </summary>
    public static readonly string DefaultDataDirectory =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PyroLedger", "Companion");

    /// <summary>The folder for the SQLite store and the saved sign-in.</summary>
    public string DataDirectory { get; init; } = DefaultDataDirectory;

    public string ClientVersion { get; init; } = "0.1.0-dev";

    /// <summary>Where the App looks for updates instead of GitHub releases: a folder or URL of <c>vpk pack</c> output (trials).</summary>
    public string? UpdateUrl { get; init; }

    /// <summary>The webapp, for links the tray opens (Events): the consent override when set, else the live site.</summary>
    public string SiteUrl => (ConsentOriginOverride ?? "https://pyroledger.com").TrimEnd('/');

    /// <summary>The Events page: what needs attention is pinned atop its lists (Events and Open Play).</summary>
    public string EventsUrl => SiteUrl + "/events";

    /// <summary>A logged match's event (the tray's Open)</summary>
    public string EventUrl(long eventId) => $"{SiteUrl}/events/{eventId}";

    /// <summary>Where a logged match gets its deck named (the tray's Name it…): Open Play's form, else the event</summary>
    public string NameItUrl(long eventId, bool openPlay) => openPlay ? $"{SiteUrl}/arena/{eventId}/edit" : EventUrl(eventId);

    /// <summary>Scryfall's API, for card names, oracle ids and colours (architecture §9).</summary>
    public string ScryfallUrl { get; init; } = Cards.ScryfallClient.DefaultBaseUrl;

    /// <summary>
    /// Where MTGO is installed, for its card catalogue (names of ids Scryfall doesn't know, <see cref="Cards.MtgoCatalog"/>);
    /// null: not read. <see cref="FromEnvironment"/> sets ClickOnce's folder.
    /// </summary>
    public string? MtgoCatalogRoot { get; init; }

    /// <summary>True when sign-in and links go to a dev server instead of pyroledger.com (the tray says so).</summary>
    public bool IsDev => ConsentOriginOverride is not null;

    /// <summary>
    /// The defaults, with the overrides a dev / alpha build uses, first found wins: environment variables,
    /// <c>companion.json</c> in the data folder (<c>{"consent_origin": "http://localhost:5173"}</c>), then the dev flag
    /// built into the exe (<c>build/DevSite.props</c>: Debug builds and <c>pack.ps1 -Dev</c> point at the dev server).
    /// </summary>
    public static CompanionOptions FromEnvironment()
    {
        var dataDir = Environment.GetEnvironmentVariable("PYRO_COMPANION_DATA_DIR")
            ?? DefaultDataDirectory;
        var file = ReadFile(Path.Combine(dataDir, "companion.json"));
        return new()
        {
            OAuthClientId = Environment.GetEnvironmentVariable("PYRO_COMPANION_CLIENT_ID") ?? file?["client_id"]?.GetValue<string>() ?? DefaultOAuthClientId,
            ConsentOriginOverride = Environment.GetEnvironmentVariable("PYRO_COMPANION_CONSENT_ORIGIN") ?? file?["consent_origin"]?.GetValue<string>() ?? BuiltIn("PyroDevSiteOrigin"),
            DataDirectory = dataDir,
            UpdateUrl = Environment.GetEnvironmentVariable("PYRO_COMPANION_UPDATE_URL") ?? file?["update_url"]?.GetValue<string>() ?? BuiltIn("PyroDevUpdateUrl"),
            MtgoCatalogRoot = Cards.MtgoCatalog.DefaultRoot(),
        };
    }

    /// <summary>A value the build stamped on the exe (<c>[AssemblyMetadata]</c>), or null.</summary>
    private static string? BuiltIn(string key) =>
        System.Reflection.Assembly.GetEntryAssembly()?
            .GetCustomAttributes(typeof(System.Reflection.AssemblyMetadataAttribute), false)
            .OfType<System.Reflection.AssemblyMetadataAttribute>()
            .FirstOrDefault(a => a.Key == key)?.Value is { Length: > 0 } v ? v : null;

    private static System.Text.Json.Nodes.JsonNode? ReadFile(string path)
    {
        try { return File.Exists(path) ? System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(path)) : null; }
        catch (Exception e) when (e is IOException or System.Text.Json.JsonException or InvalidOperationException or UnauthorizedAccessException) { return null; }
    }
}
