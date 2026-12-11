using System.Net;
using System.Text.Json.Nodes;
using Companion.Contracts;
using Companion.Core.Security;
using Companion.Core.Storage;
using Companion.Core.Upload;

namespace Companion.Core.Tests;

/// <summary>Stored games read again when the readers improve (ledger docs/game-recording-plan.md §7).</summary>
public sealed class GameRereaderTests : IDisposable
{
    private const string TokenPath = "/auth/v1/oauth/token";
    private const string ApplyPath = "/rest/v1/rpc/apply_rederived_match";
    private static readonly Guid ServerId = Guid.Parse("01900000-0000-7000-8000-000000000001");

    private readonly string _dir = Directory.CreateTempSubdirectory("reread-").FullName;
    private readonly FakeServer _server = new();
    private readonly CompanionServices _core;

    public GameRereaderTests()
    {
        var secrets = new MemorySecretStore();
        secrets.Save(new JsonObject { ["client_id"] = "client-1", ["refresh_token"] = "refresh-0" }.ToJsonString());
        _core = new CompanionServices(new CompanionOptions { SupabaseUrl = "https://example.supabase.co", DataDirectory = _dir },
            secrets, _server, _ => Task.CompletedTask, new ManualTime(new DateTimeOffset(2026, 12, 10, 12, 0, 0, TimeSpan.Zero)),
            CompanionDb.InMemory(), new FakeLookup());
        _server.On(TokenPath, FakeServer.Tokens("refresh-1"));
    }

    public void Dispose()
    {
        _core.Dispose();
        Directory.Delete(_dir, recursive: true);
    }

    /// <summary>A recording on the server whose record <paramref name="readBy"/>'s reader made.</summary>
    private ArchivedRecording Stored(string match, int readBy = 0, bool onServer = true)
    {
        var stream = new GameStream(new GameStreamHeader
        {
            Format = "arena-entries", FormatVersion = 1, RecordingId = Guid.CreateVersion7(), Source = "arena",
            ExternalMatchId = match, ClientVersion = "0.1.13", StartedAt = new DateTimeOffset(2026, 12, 7, 10, 0, 0, TimeSpan.Zero),
            Complete = true, AllowListVersion = 1, ScrubVersion = 1,
        }, ["{\"o\":0}"]);
        Assert.Equal(ArchiveResult.Stored, _core.Archive.Save(stream));
        var r = _core.Archive.Find("arena", match, 1)!;
        if (onServer) _core.Archive.MarkUpload(r.RecordingId, UploadState.Uploaded, ServerId, "added");
        _core.Archive.MarkRead(r.RecordingId, readBy);
        return r;
    }

    private static ClientMatchRecord WithLog(GameStream s)
    {
        var match = Records.Match(s.Header.ExternalMatchId);
        return match with { Games = [match.Games[0] with { Log = new GameLog(GameLog.CurrentVersion, [], null, []) }] };
    }

    private void Answer(string status) =>
        _server.On(ApplyPath, _ => FakeServer.Json(HttpStatusCode.OK, $$"""{"status":"{{status}}"}"""));

    [Fact]
    public async Task An_older_read_is_sent_again_with_the_reader_version_and_marked_done()
    {
        Stored("M-1");
        Answer("applied");

        var pass = await _core.Rereader.RunOnceAsync(WithLog, sendGameLogs: true);

        Assert.Equal(new RereadPass(1, 1, null), pass);
        var body = JsonNode.Parse(_server.Requests.Single(q => q.Path == ApplyPath).Body)!;
        Assert.Equal(ClientMatchRecord.ReaderVersion, body["p_version"]!.GetValue<int>());
        Assert.Equal("M-1", body["p_record"]!["external_match_id"]!.GetValue<string>());
        Assert.NotNull(body["p_record"]!["games"]![0]!["log"]);
        Assert.Equal(RereadPass.Nothing, await _core.Rereader.RunOnceAsync(WithLog, sendGameLogs: true));
    }

    [Fact]
    public async Task With_full_game_records_off_the_game_logs_stay_here()
    {
        Stored("M-1");
        Answer("applied");

        await _core.Rereader.RunOnceAsync(WithLog, sendGameLogs: false);

        var body = JsonNode.Parse(_server.Requests.Single(q => q.Path == ApplyPath).Body)!;
        Assert.Null(body["p_record"]!["games"]![0]!["log"]);
    }

    [Fact]
    public async Task Todays_recordings_and_ones_the_server_lacks_are_not_read_again()
    {
        Stored("M-new", readBy: ClientMatchRecord.ReaderVersion);
        Stored("M-local", onServer: false);

        Assert.Equal(RereadPass.Nothing, await _core.Rereader.RunOnceAsync(WithLog, sendGameLogs: true));
        Assert.Equal(0, _server.Count(ApplyPath));
    }

    [Fact]
    public async Task A_match_still_being_played_waits_for_the_next_run()
    {
        Stored("M-1");
        Answer("skipped");

        Assert.Equal(new RereadPass(0, 0, null), await _core.Rereader.RunOnceAsync(WithLog, sendGameLogs: true));
        Assert.Equal(RereadPass.Nothing, await _core.Rereader.RunOnceAsync(WithLog, sendGameLogs: true));
        Assert.Equal(1, _server.Count(ApplyPath));
        Assert.Single(_core.Archive.TakeDueRereads(ClientMatchRecord.ReaderVersion, 10, new HashSet<Guid>()));
    }

    [Fact]
    public async Task A_file_this_reader_cannot_read_is_passed_over_and_one_it_cannot_read_yet_waits()
    {
        Stored("M-bad");
        Stored("M-later");

        var pass = await _core.Rereader.RunOnceAsync(
            s => s.Header.ExternalMatchId == "M-bad" ? throw new NotSupportedException("too new") : null, sendGameLogs: true);

        Assert.Equal(new RereadPass(0, 1, null), pass);
        Assert.Equal(0, _server.Count(ApplyPath));
        Assert.Equal("M-later", Assert.Single(_core.Archive.TakeDueRereads(ClientMatchRecord.ReaderVersion, 10, new HashSet<Guid>())).ExternalMatchId);
    }

    [Fact]
    public async Task Offline_leaves_it_due()
    {
        Stored("M-1");
        _server.On(ApplyPath, _ => FakeServer.Json(HttpStatusCode.ServiceUnavailable, """{"message":"down"}"""));

        var pass = await _core.Rereader.RunOnceAsync(WithLog, sendGameLogs: true);

        Assert.NotNull(pass.Error);
        Assert.Single(_core.Archive.TakeDueRereads(ClientMatchRecord.ReaderVersion, 10, new HashSet<Guid>()));
    }
}
