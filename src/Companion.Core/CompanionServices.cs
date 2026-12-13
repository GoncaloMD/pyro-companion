using Companion.Core.Api;
using Companion.Core.Auth;
using Companion.Core.Cards;
using Companion.Core.Security;
using Companion.Core.Storage;
using Companion.Core.Upload;

namespace Companion.Core;

/// <summary>The core pieces wired together (the CLI and, later, the tray app's host build the same graph).</summary>
public sealed class CompanionServices : IDisposable
{
    public CompanionOptions Options { get; }
    public CompanionDb Db { get; }
    public Outbox Outbox { get; }
    public CompanionAuth Auth { get; }
    public LedgerApi Api { get; }
    public DeviceRegistration Device { get; }
    public Uploader Uploader { get; }
    /// <summary>The archive's recordings to the server (masterplan E8 phase 2): its own queue, after the records.</summary>
    public StreamUploader Streams { get; }
    /// <summary>Stored games read again when the readers improve (docs/game-recording-plan.md §7).</summary>
    public GameRereader Rereader { get; }
    public CardCache Cards { get; }
    /// <summary>Card names / oracle ids / colours (Scryfall, cached): run on records before they're queued.</summary>
    public CardEnricher Enricher { get; }
    /// <summary>Every game recorded on this computer (masterplan E8): <c>games\</c> in the data folder.</summary>
    public GameArchive Archive { get; }
    private readonly HttpClient _http;

    public CompanionServices(CompanionOptions options, ISecretStore? secrets = null, HttpMessageHandler? handler = null,
        Func<Uri, Task>? openBrowser = null, TimeProvider? time = null, CompanionDb? db = null, ICardLookup? cardLookup = null)
    {
        Options = options;
        _http = handler is null ? new HttpClient() : new HttpClient(handler);
        _http.Timeout = TimeSpan.FromSeconds(30);
        _http.DefaultRequestHeaders.UserAgent.ParseAdd($"PyroCompanion/{options.ClientVersion}");
        Db = db ?? CompanionDb.Open(options);
        Outbox = new Outbox(Db, time);
        Auth = new CompanionAuth(options, secrets ?? SecretStores.ForPlatform(options), _http, openBrowser, time);
        Api = new LedgerApi(options, _http);
        Device = new DeviceRegistration(Auth, Api, Db, options);
        var session = new ApiSession(Auth, Device);
        Uploader = new Uploader(Outbox, Api, session);
        Cards = new CardCache(Db, time);
        Enricher = new CardEnricher(Cards, cardLookup ?? new ScryfallClient(_http, options.ScryfallUrl),
            options.MtgoCatalogRoot is { } mtgoRoot ? new MtgoCatalog(mtgoRoot, time) : null);
        Archive = new GameArchive(Db, Path.Combine(options.DataDirectory, "games"), time);
        Streams = new StreamUploader(Archive, Api, session, time);
        Rereader = new GameRereader(Archive, Api, session, Enricher);
    }

    /// <summary>Link this computer: sign in through the browser, then register it as a device.</summary>
    public async Task<LinkResult> LinkAsync(CancellationToken ct = default)
    {
        var result = await Auth.LinkAsync(TimeSpan.FromMinutes(10), ct);
        await Device.RegisterAsync(ct);
        return result;
    }

    /// <summary>Forget the link on this computer (Settings › Companion's Cut off ends it server-side).</summary>
    public void Unlink()
    {
        Auth.Forget();
        Device.Forget();
    }

    public void Dispose()
    {
        Db.Dispose();
        _http.Dispose();
    }
}
