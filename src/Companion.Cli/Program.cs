using Companion.Contracts;
using Companion.Core;
using Companion.Core.Auth;
using Companion.Sources.Arena;
using Companion.Sources.Mtgo;

// Dev tool (architecture §3).
//   companion parse-arena [--log-dir <dir>] [--include-open] [--enrich] [--out <file>]
//                                                                           parse local logs into records (reads only;
//                                                                           --enrich: Scryfall names / oracle ids / colours)
//   companion enrich <records.json> [--out <file>]                           Scryfall names / oracle ids / colours only
//   companion parse-mtgo [--hours <n>] [--mtgo-name <name>] [--enrich] [--out <file>]
//                                                                           MTGO matches of the last n hours (default 168) from the files
//   companion watch [--log-dir <dir>] [--mtgo-name <name>] [--no-arena] [--no-mtgo] [--no-upload] [--no-record]
//                                                                           live: Arena's log + MTGO's files, queue and upload each match
//   companion scrub [<log>...] --out <file>                                  a corpus file without player data (default: the local logs)
//   companion check-recordings [--log-dir <dir> | --log <file>] [--out-dir <dir>]          record the local Arena logs' matches (masterplan E8), replay
//                                                                           each recording and compare with the live read; sizes, times
//   companion link                                                          sign this computer in (browser) and register it
//   companion unlink                                                        forget the sign-in on this computer
//   companion status                                                        link, device, outbox counts
//   companion upload <records.json>                                         enrich, queue and send records (array or one)
//   companion upload-recordings                                             send the game archive's recordings to the server
// Env: PYRO_COMPANION_CLIENT_ID, PYRO_COMPANION_CONSENT_ORIGIN (e.g. http://localhost:5173 until /companion/link
// is live), PYRO_COMPANION_DATA_DIR.

const string Version = "0.1.0-dev";

if (args.Length == 0 || args[0] is "-h" or "--help")
{
    Console.Error.WriteLine("usage: companion parse-arena [--log-dir <dir>] [--include-open] [--enrich] [--out <file>] | enrich <records.json> [--out <file>] | parse-mtgo [--hours <n>] [--mtgo-name <name>] [--enrich] [--out <file>] | watch [--log-dir <dir>] [--mtgo-name <name>] [--no-arena] [--no-mtgo] [--no-upload] | scrub [<log>...] --out <file> | check-recordings [--log-dir <dir> | --log <file>] [--out-dir <dir>] | link | unlink | status | upload <records.json> | upload-recordings");
    return 2;
}

switch (args[0])
{
    case "parse-arena":
    {
        var logDir = Option("--log-dir") ?? ArenaPaths.DefaultLogDirectory();
        var logs = new[] { "Player-prev.log", "Player.log" }.Select(f => Path.Combine(logDir, f)).Where(File.Exists).ToList();
        if (logs.Count == 0) { Console.Error.WriteLine($"no Player.log in {logDir}"); return 1; }

        var install = logs.Select(f => ArenaPaths.FindInstallDirectory(f)).FirstOrDefault(d => d is not null);
        using var cards = install is null ? null : ArenaCardDatabase.OpenFromInstall(install);
        Console.Error.WriteLine(cards is null ? "card database: not found (names will be null)" : $"card database: {cards.Version}");

        var result = ArenaLogParser.ParseFiles(logs, cards, Version, args.Contains("--include-open"));
        Console.Error.WriteLine($"entries {result.Stats.Entries}, bad json {result.Stats.BadJson}, matches {result.Matches.Count}; " +
                                $"ignored kinds: {string.Join(", ", result.IgnoredKinds.Select(kv => $"{kv.Key}={kv.Value}"))}");

        IReadOnlyList<ClientMatchRecord> matches = result.Matches;
        if (args.Contains("--enrich"))
        {
            using var core = new CompanionServices(CompanionOptions.FromEnvironment() with { ClientVersion = Version });
            (matches, var pass) = await core.Enricher.EnrichAsync(matches);
            Console.Error.WriteLine(Describe(pass));
        }
        var json = ContractJson.Serialize(matches);
        if (Option("--out") is { } outFile) File.WriteAllText(outFile, json);
        else Console.WriteLine(json);
        return 0;
    }
    case "enrich":
    {
        if (args.Length < 2 || !File.Exists(args[1])) { Console.Error.WriteLine("usage: companion enrich <records.json> [--out <file>]"); return 2; }
        using var core = new CompanionServices(CompanionOptions.FromEnvironment() with { ClientVersion = Version });
        var (records, pass) = await core.Enricher.EnrichAsync(ContractJson.DeserializeMany(File.ReadAllText(args[1])));
        Console.Error.WriteLine(Describe(pass));
        var json = ContractJson.Serialize(records);
        if (Option("--out") is { } outFile) File.WriteAllText(outFile, json);
        else Console.WriteLine(json);
        return 0;
    }
    case "parse-mtgo":
    {
        // One pass of the live source over the last n hours: what `watch` would queue (minus matches still open)
        var hours = Option("--hours") is { } h ? double.Parse(h, System.Globalization.CultureInfo.InvariantCulture) : 168;
        using var mtgo = new MtgoFileSource(MtgoPaths.DefaultRoot(), Version, Option("--mtgo-name"));
        mtgo.Restore(System.Text.Json.JsonSerializer.Serialize(new { Since = DateTimeOffset.UtcNow.AddHours(-hours) }));
        var batch = mtgo.Poll();
        Console.Error.WriteLine($"MTGO: {batch.Status.State}{(batch.Status.Detail is null ? "" : $": {batch.Status.Detail}")}; {batch.Records.Count} match(es)");
        IReadOnlyList<ClientMatchRecord> found = batch.Records;
        if (args.Contains("--enrich"))
        {
            using var core = new CompanionServices(CompanionOptions.FromEnvironment() with { ClientVersion = Version });
            var (enriched, pass) = await core.Enricher.EnrichAsync(found);
            Console.Error.WriteLine(Describe(pass));
            found = enriched;
        }
        var json = ContractJson.Serialize(found);
        if (Option("--out") is { } outFile) File.WriteAllText(outFile, json);
        else Console.WriteLine(json);
        return 0;
    }
    case "watch":
    {
        using var core = new CompanionServices(CompanionOptions.FromEnvironment() with { ClientVersion = Version });
        var sources = new List<IMatchSource>();
        if (!args.Contains("--no-arena")) sources.Add(new ArenaLiveSource(Option("--log-dir") ?? ArenaPaths.DefaultLogDirectory(), Version) { Record = !args.Contains("--no-record") });
        if (!args.Contains("--no-mtgo")) sources.Add(new MtgoFileSource(MtgoPaths.DefaultRoot(), Version, Option("--mtgo-name")) { Record = !args.Contains("--no-record") });
        using var _ = new Disposables(sources);
        var pipeline = new LivePipeline(core, sources, upload: !args.Contains("--no-upload"));
        pipeline.SourceStatusChanged += (id, st) => Console.Error.WriteLine($"[{id}] {st.State}{(st.Detail is null ? "" : $": {st.Detail}")}");
        pipeline.Message += Console.Error.WriteLine;
        using var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };
        Console.Error.WriteLine("Watching. Ctrl+C to stop.");
        try { await pipeline.RunAsync(cts.Token); }
        catch (OperationCanceledException) { }
        return 0;
    }
    case "scrub":
    {
        if (Option("--out") is not { } outFile) { Console.Error.WriteLine("usage: companion scrub [<log>...] --out <file>"); return 2; }
        var given = args.Skip(1).TakeWhile(a => a != "--out").ToList();
        var logDir = ArenaPaths.DefaultLogDirectory();
        var logs = given.Count > 0 ? given : new[] { "Player-prev.log", "Player.log" }.Select(f => Path.Combine(logDir, f)).Where(File.Exists).ToList();
        var text = new System.Text.StringBuilder();
        foreach (var log in logs) { using var reader = ArenaPaths.OpenShared(log); text.Append(ArenaLogScrubber.Scrub(reader)); }
        File.WriteAllText(outFile, text.ToString());
        var check = ArenaLogParser.ParseText(new StringReader(text.ToString()), null, Version);
        Console.Error.WriteLine($"scrubbed {logs.Count} log(s) → {outFile}: {check.Stats.Entries} entries, {check.Matches.Count} matches. Review it before committing.");
        return 0;
    }
    case "check-recordings" when args.Contains("--mtgo"):
    {
        // The MTGO files of the last n hours, recorded, each recording replayed and compared with its record
        var hours = Option("--hours") is { } h ? double.Parse(h, System.Globalization.CultureInfo.InvariantCulture) : 168;
        using var mtgo = new MtgoFileSource(MtgoPaths.DefaultRoot(), Version, Option("--mtgo-name")) { Record = true };
        mtgo.Restore(System.Text.Json.JsonSerializer.Serialize(new { Since = DateTimeOffset.UtcNow.AddHours(-hours) }));
        var batch = mtgo.Poll();
        var live = batch.Records.Where(r => r.InProgress != true).ToDictionary(r => r.ExternalMatchId!, ContractJson.SerializeOne);
        var (same, different, withheld) = (0, 0, 0);
        var sizes = new List<int>();
        foreach (var (stream, i) in (batch.Streams ?? []).Select((s, i) => (s, i + 1)))
        {
            if (stream.Withheld is { } why) { withheld++; Console.WriteLine($"match {i}: withheld ({why})"); continue; }
            var file = GameStreamFile.Write(stream);
            sizes.Add(file.Length);
            var replayed = ContractJson.SerializeOne(MtgoRecording.Replay(GameStreamFile.Read(file), Version));
            if (live.TryGetValue(stream.Header.ExternalMatchId, out var l) && l == replayed) same++;
            else { different++; Console.WriteLine($"match {i}: the replay differs from the live read"); }
        }
        sizes.Sort();
        Console.WriteLine($"MTGO: {batch.Status.State}; {batch.Streams?.Count ?? 0} recordings: replay = live {same}, differs {different}, withheld {withheld}" +
                          (sizes.Count == 0 ? "" : $"; median {sizes[sizes.Count / 2] / 1024.0:F1} KB, max {sizes[^1] / 1024.0:F1} KB"));
        Console.WriteLine(FactsCoverage(batch.Records.Where(r => r.InProgress != true)));
        return different + withheld == 0 ? 0 : 1;
    }
    case "check-recordings":
    {
        var logDir = Option("--log-dir") ?? ArenaPaths.DefaultLogDirectory();
        // --log: one file, e.g. a copy from Arena's own Logs folder
        var logs = Option("--log") is { } one ? [one] : new[] { "Player-prev.log", "Player.log" }.Select(f => Path.Combine(logDir, f)).ToList();
        logs = [.. logs.Where(File.Exists)];
        if (logs.Count == 0) { Console.Error.WriteLine($"no Player.log in {logDir}"); return 1; }
        var install = logs.Select(f => ArenaPaths.FindInstallDirectory(f)).FirstOrDefault(d => d is not null);
        using var cards = install is null ? null : ArenaCardDatabase.OpenFromInstall(install);
        var result = ArenaLogParser.ParseFiles(logs, cards, Version, includeOpen: true, record: true);
        var live = result.Matches.ToDictionary(m => m.ExternalMatchId!, ContractJson.SerializeOne);
        var outDir = Option("--out-dir");
        if (outDir is not null) Directory.CreateDirectory(outDir);
        var (same, different, withheld) = (0, 0, 0);
        var sizes = new List<int>();
        var times = new List<double>();
        foreach (var stream in result.Streams!.Where(s => s.Header.Format == ArenaDraft.Format))
        {
            if (stream.Withheld is { } why) { withheld++; Console.WriteLine($"draft: withheld ({why})"); continue; }
            var file = GameStreamFile.Write(stream);
            if (outDir is not null) File.WriteAllBytes(Path.Combine(outDir, GameStreamFile.FileName(stream.Header)), file);
            var draft = ArenaDraft.Replay(GameStreamFile.Read(file), cards);
            Console.WriteLine($"draft {stream.Header.EventName}: {draft.Picks.Count} packs, {draft.Pool.Count()} cards taken, " +
                              $"packs of {string.Join("/", draft.Picks.GroupBy(p => p.Pack).Select(g => g.First().Options.Count))}, " +
                              $"started {draft.StartedAt:u}, {(draft.Complete ? "complete" : "incomplete")}, {file.Length / 1024.0:F1} KB");
        }
        var matches = result.Streams!.Where(s => s.Header.Format == ArenaRecording.Format).ToList();
        foreach (var (stream, i) in matches.Select((s, i) => (s, i + 1)))
        {
            if (stream.Withheld is { } why) { withheld++; Console.WriteLine($"match {i}: withheld ({why})"); continue; }
            var clock = System.Diagnostics.Stopwatch.StartNew();
            var file = GameStreamFile.Write(stream);
            times.Add(clock.Elapsed.TotalMilliseconds);
            sizes.Add(file.Length);
            if (outDir is not null) File.WriteAllBytes(Path.Combine(outDir, GameStreamFile.FileName(stream.Header)), file);
            var replayed = ArenaRecording.Replay(GameStreamFile.Read(file), cards, Version);
            var equal = replayed is not null && live.TryGetValue(stream.Header.ExternalMatchId, out var l) && l == ContractJson.SerializeOne(replayed);
            if (equal) same++; else { different++; Console.WriteLine($"match {i}: the replay differs from the live read"); }
            Console.WriteLine($"match {i}: {stream.Entries.Count} entries, {file.Length / 1024.0:F1} KB, {(stream.Header.Complete ? "complete" : "incomplete")}, " +
                              $"excluded {string.Join(" ", stream.Header.Excluded.Select(kv => $"{kv.Key}={kv.Value}"))}");
        }
        sizes.Sort();
        Console.WriteLine($"{matches.Count} recordings: replay = live {same}, differs {different}, withheld {withheld}; " +
                          (sizes.Count == 0 ? "" : $"median {sizes[sizes.Count / 2] / 1024.0:F1} KB, max {sizes[^1] / 1024.0:F1} KB, " +
                          $"compress median {times.Order().ElementAt(times.Count / 2):F0} ms, max {times.Max():F0} ms"));
        Console.WriteLine(FactsCoverage(result.Matches));
        return different + withheld == 0 ? 0 : 1;
    }
    case "link":
    {
        using var core = new CompanionServices(CompanionOptions.FromEnvironment() with { ClientVersion = Version });
        Console.Error.WriteLine("Opening the browser: sign in and choose Link. Waiting up to 10 minutes…");
        var linked = await core.LinkAsync();
        Console.Error.WriteLine($"Linked as {Mask(linked.Email)} (session {linked.SessionId}); device {core.Device.DeviceId}.");
        return 0;
    }
    case "unlink":
    {
        using var core = new CompanionServices(CompanionOptions.FromEnvironment() with { ClientVersion = Version });
        core.Unlink();
        Console.Error.WriteLine("Sign-in forgotten on this computer. (Cut it off in Settings › Companion to end it server-side.)");
        return 0;
    }
    case "status":
    {
        using var core = new CompanionServices(CompanionOptions.FromEnvironment() with { ClientVersion = Version });
        var counts = core.Outbox.Counts();
        Console.WriteLine($"linked: {core.Auth.IsLinked}; device: {core.Device.DeviceId ?? "(none)"}; " +
                          $"outbox: {counts.Pending} pending, {counts.Sent} sent, {counts.Rejected} rejected");
        if (core.Auth.IsLinked)
        {
            try
            {
                var token = await core.Auth.GetAccessTokenAsync();
                var switches = await core.Api.GetSwitchesAsync(token);
                Console.WriteLine($"needs attention: {await core.Api.NeedsAttentionCountAsync(token)}; " +
                                  $"server: MTGO add-on {(switches.MtgoAgentEnabled ? "allowed" : "switched off")}, min version {switches.MinVersion ?? "(none)"}");
            }
            catch (Exception e) when (e is HttpRequestException or Companion.Core.Api.LedgerApiException or CompanionUnlinkedException) { Console.WriteLine($"server: {e.Message}"); }
        }
        return 0;
    }
    case "upload":
    {
        if (args.Length < 2 || !File.Exists(args[1])) { Console.Error.WriteLine("usage: companion upload <records.json>"); return 2; }
        using var core = new CompanionServices(CompanionOptions.FromEnvironment() with { ClientVersion = Version });
        var (records, pass0) = await core.Enricher.EnrichAsync(ContractJson.DeserializeMany(File.ReadAllText(args[1])));
        Console.Error.WriteLine(Describe(pass0));
        var queued = core.Outbox.Enqueue(records);
        Console.Error.WriteLine($"queued {records.Count}: " + string.Join(", ", queued.GroupBy(q => q).Select(g => $"{g.Key} {g.Count()}")));
        try
        {
            var pass = await core.Uploader.DrainAsync();
            Console.Error.WriteLine($"sent {pass.Sent}, rejected {pass.Rejected}, retrying {pass.Retrying}{(pass.Error is null ? "" : $" ({pass.Error})")}");
            return pass.Error is null ? 0 : 1;
        }
        catch (CompanionUnlinkedException e)
        {
            Console.Error.WriteLine($"{e.Message} Run `companion link`; the records stay queued.");
            return 1;
        }
    }
    case "upload-recordings":
    {
        // The archive's recordings to the server (masterplan E8 phase 2), as the tray does after each upload pass
        using var core = new CompanionServices(CompanionOptions.FromEnvironment() with { ClientVersion = Version });
        try
        {
            var pass = await core.Streams.DrainAsync();
            Console.Error.WriteLine($"recordings: uploaded {pass.Uploaded}, kept on this computer {pass.Kept}, retrying {pass.Retrying}{(pass.Error is null ? "" : $" ({pass.Error})")}");
            return pass.Error is null ? 0 : 1;
        }
        catch (CompanionUnlinkedException e)
        {
            Console.Error.WriteLine($"{e.Message} Run `companion link`; the recordings stay on this computer.");
            return 1;
        }
    }
    default:
        Console.Error.WriteLine($"unknown command {args[0]}");
        return 2;
}

static string Describe(Companion.Core.Cards.EnrichPass pass) =>
    $"cards: {pass.Resolved} known, {pass.Unknown} unknown" + (pass.LookupError is null ? "" : $" (Scryfall skipped: {pass.LookupError})")
    + (pass.Unnamed is { } unnamed ? $"; MTGO ids left out (no name anywhere): {string.Join(", ", unnamed)}" : "");

/// <summary>
/// How much of the games' compact stats the source observed (ledger docs/game-facts-plan.md §6 phase 1): counts only,
/// no card or player. A game's hand is fully known when its opening hand was read and every draw was named.
/// </summary>
static string FactsCoverage(IEnumerable<ClientMatchRecord> records)
{
    var games = records.SelectMany(r => r.Games).ToList();
    var facts = games.Select(g => g.Facts).OfType<GameFacts>().ToList();
    var logged = facts.Where(f => f.Hand is not null).ToList();
    var draws = logged.Sum(f => f.Hand!.Sum(h => h.Drawn) + f.UnnamedDraws!.Value);
    var unnamed = logged.Sum(f => f.UnnamedDraws!.Value);
    return $"facts: {games.Count} games, {facts.Count} with facts, mulligans known {facts.Count(f => f.Mulligans is not null)}; " +
           $"with a game log {logged.Count}: opening hand read {logged.Count(f => f.OpeningKnown)}, " +
           $"hand fully known {logged.Count(f => f.OpeningKnown && f.UnnamedDraws == 0)}; " +
           $"draws {draws}, unnamed {unnamed} ({(draws == 0 ? 0 : 100.0 * unnamed / draws):F1}%)";
}

static string Mask(string? email) =>
    email is null ? "(no email)" : email.IndexOf('@') is var at and > 1 ? email[..2] + "***" + email[at..] : "***";

string? Option(string name)
{
    var i = Array.IndexOf(args, name);
    return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
}

/// <summary>Disposes the sources a command opened.</summary>
sealed class Disposables(IEnumerable<IDisposable> items) : IDisposable
{
    public void Dispose() { foreach (var i in items) i.Dispose(); }
}
