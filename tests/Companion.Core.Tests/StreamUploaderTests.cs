using System.Net;
using System.Text.Json.Nodes;
using Companion.Contracts;
using Companion.Core.Security;
using Companion.Core.Storage;
using Companion.Core.Upload;

namespace Companion.Core.Tests;

/// <summary>The archive's recordings to the server (masterplan E8 phase 2, ledger docs/game-recording-plan.md §6.3).</summary>
public sealed class StreamUploaderTests : IDisposable
{
    private const string TokenPath = "/auth/v1/oauth/token";
    private const string RecordingPath = "/rest/v1/rpc/register_game_recording";
    private const string StreamPath = "/rest/v1/rpc/register_game_stream";
    private const string ConfirmPath = "/rest/v1/rpc/confirm_game_stream";
    private const string DraftPath = "/rest/v1/rpc/save_event_draft";
    private const string HoldingsPath = "/rest/v1/rpc/report_game_stream_holdings";
    private const string ObjectPath = "/storage/v1/object/game-streams/user-1/arena/server-rec.s1-7.jsonl.br";
    private static readonly Guid ServerId = Guid.Parse("01900000-0000-7000-8000-000000000001");

    private readonly string _dir = Directory.CreateTempSubdirectory("streams-").FullName;
    private readonly FakeServer _server = new();
    private readonly ManualTime _time = new(new DateTimeOffset(2026, 12, 7, 12, 0, 0, TimeSpan.Zero));
    private readonly CompanionServices _core;

    public StreamUploaderTests()
    {
        var secrets = new MemorySecretStore();
        secrets.Save(new JsonObject { ["client_id"] = "client-1", ["refresh_token"] = "refresh-0" }.ToJsonString());
        _core = new CompanionServices(new CompanionOptions { SupabaseUrl = "https://example.supabase.co", DataDirectory = _dir },
            secrets, _server, _ => Task.CompletedTask, _time, CompanionDb.InMemory());
        _server.On(TokenPath, FakeServer.Tokens("refresh-1"));
    }

    public void Dispose()
    {
        _core.Dispose();
        Directory.Delete(_dir, recursive: true);
    }

    private ArchivedRecording Archived(string match = "M-1", string format = "arena-entries")
    {
        var stream = new GameStream(new GameStreamHeader
        {
            Format = format, FormatVersion = 1, RecordingId = Guid.CreateVersion7(), Source = "arena",
            ExternalMatchId = match, ClientVersion = "0.1.13", StartedAt = new DateTimeOffset(2026, 12, 7, 10, 0, 0, TimeSpan.Zero),
            Complete = true, AllowListVersion = 1, ScrubVersion = 1,
        }, ["{\"o\":0}"]);
        Assert.Equal(ArchiveResult.Stored, _core.Archive.Save(stream));
        return _core.Archive.Find("arena", match, 1)!;
    }

    private FakeServer Registered(string ledger = "added") => _server.On(RecordingPath, _ => FakeServer.Json(HttpStatusCode.OK,
        $$"""{"recording_id":"{{ServerId}}","ledger_state":"{{ledger}}"}"""));

    private static Func<string, HttpResponseMessage> Stream(string json) => _ => FakeServer.Json(HttpStatusCode.OK, json);

    [Fact]
    public async Task A_recording_is_registered_uploaded_and_confirmed()
    {
        var r = Archived();
        Registered()
            .On(StreamPath, Stream("""{"status":"upload","stream_id":7,"path":"user-1/arena/server-rec.s1-7.jsonl.br"}"""))
            .On(ObjectPath, _ => FakeServer.Json(HttpStatusCode.OK, """{"Key":"game-streams/x"}"""))
            .On(ConfirmPath, Stream("""{"status":"confirmed","state":"hot"}"""));

        var pass = await _core.Streams.DrainAsync();

        Assert.Equal(new StreamPass(1, 0, 0, null), pass);
        var meta = JsonNode.Parse(_server.Requests.Single(q => q.Path == StreamPath).Body)!;
        Assert.Equal(ServerId.ToString(), meta["p_recording_id"]!.GetValue<string>());
        Assert.Equal((r.Sha256, r.Bytes, "0.1.13"), (meta["p_meta"]!["sha256"]!.GetValue<string>(),
            meta["p_meta"]!["bytes"]!.GetValue<long>(), meta["p_meta"]!["client_version"]!.GetValue<string>()));
        Assert.Equal(1, _server.Count(ObjectPath));
        var held = Assert.Single(_core.Archive.OnServer());
        Assert.Equal(ServerId, held.ServerRecordingId);
        Assert.Empty(_core.Archive.TakeDueUploads(10));
    }

    [Fact]
    public async Task A_file_already_at_its_path_from_an_earlier_try_is_confirmed()
    {
        Archived();
        Registered()
            .On(StreamPath, Stream("""{"status":"upload","stream_id":7,"path":"user-1/arena/server-rec.s1-7.jsonl.br"}"""))
            .On(ObjectPath, _ => FakeServer.Json(HttpStatusCode.BadRequest, """{"statusCode":"409","error":"Duplicate","message":"The resource already exists"}"""))
            .On(ConfirmPath, Stream("""{"status":"confirmed","state":"hot"}"""));

        Assert.Equal(1, (await _core.Streams.DrainAsync()).Uploaded);
    }

    [Fact]
    public async Task A_file_the_server_has_makes_this_computer_a_holder()
    {
        Archived();
        Registered()
            .On(StreamPath, Stream("""{"status":"exists","stream_id":7,"state":"hot"}"""))
            .On(HoldingsPath, Stream("""[]"""));

        var pass = await _core.Streams.DrainAsync();

        Assert.Equal(new StreamPass(0, 1, 0, null), pass);
        Assert.Equal(0, _server.Count(ObjectPath));
        var report = JsonNode.Parse(_server.Requests.Single(q => q.Path == HoldingsPath).Body)!["p_items"]!.AsArray();
        Assert.Equal(ServerId.ToString(), Assert.Single(report)!["recording_id"]!.GetValue<string>());
    }

    [Fact]
    public async Task A_draft_sends_its_packs_and_picks_then_its_file()
    {
        Archived("draft-36005923", "mtgo-draft");
        var draft = new DraftRecord
        {
            Source = "mtgo", DraftId = "36005923", StartedAt = new DateTimeOffset(2026, 12, 7, 10, 0, 0, TimeSpan.Zero),
            Picks = [new DraftPick(1, 1, "Cube", ["A", "B"], ["A"])], Complete = false,
        };
        _core.Streams.ReadDraft = s => s.Header.Format == "mtgo-draft" ? draft : null;
        Registered()
            .On(DraftPath, Stream("""{"status":"saved","event_id":100000164}"""))
            .On(StreamPath, Stream("""{"status":"upload","stream_id":7,"path":"user-1/arena/server-rec.s1-7.jsonl.br"}"""))
            .On(ObjectPath, _ => FakeServer.Json(HttpStatusCode.OK, """{"Key":"game-streams/x"}"""))
            .On(ConfirmPath, Stream("""{"status":"confirmed","state":"hot"}"""));

        Assert.Equal(new StreamPass(1, 0, 0, null), await _core.Streams.DrainAsync());
        var sent = JsonNode.Parse(_server.Requests.Single(q => q.Path == DraftPath).Body)!;
        Assert.Equal(ServerId.ToString(), sent["p_recording_id"]!.GetValue<string>());
        Assert.Equal(DraftRecord.Version, sent["p_version"]!.GetValue<int>());
        Assert.Equal("36005923", sent["p_record"]!["draft_id"]!.GetValue<string>());
        Assert.Equal("A", sent["p_record"]!["picks"]![0]!["picked"]![0]!.GetValue<string>());
        Assert.Null(sent["p_record"]!["pool"]);
        Assert.Equal("mtgo-draft", JsonNode.Parse(_server.Requests.Single(q => q.Path == StreamPath).Body)!["p_meta"]!["format"]!.GetValue<string>());
    }

    [Fact]
    public async Task A_match_sends_no_draft()
    {
        Archived();
        _core.Streams.ReadDraft = _ => null;
        Registered()
            .On(StreamPath, Stream("""{"status":"upload","stream_id":7,"path":"user-1/arena/server-rec.s1-7.jsonl.br"}"""))
            .On(ObjectPath, _ => FakeServer.Json(HttpStatusCode.OK, """{"Key":"game-streams/x"}"""))
            .On(ConfirmPath, Stream("""{"status":"confirmed","state":"hot"}"""));

        await _core.Streams.DrainAsync();
        Assert.Equal(0, _server.Count(DraftPath));
    }

    [Fact]
    public async Task A_refused_file_stays_local_and_is_asked_again_a_day_later()
    {
        Archived();
        Registered().On(StreamPath, Stream("""{"status":"over_cap","cap":"matches"}"""));

        Assert.Equal(new StreamPass(0, 1, 0, null), await _core.Streams.DrainAsync());
        Assert.Empty(_core.Archive.TakeDueUploads(10));
        _time.Advance(StreamUploader.RefusedRetry);
        Assert.Single(_core.Archive.TakeDueUploads(10));
    }

    [Fact]
    public async Task A_conflicting_file_is_never_sent_again()
    {
        Archived();
        Registered().On(StreamPath, Stream("""{"status":"conflict","stream_id":7}"""));

        await _core.Streams.DrainAsync();
        _time.Advance(TimeSpan.FromDays(30));

        Assert.Empty(_core.Archive.TakeDueUploads(10));
        Assert.Empty(_core.Archive.OnServer());
    }

    [Fact]
    public async Task Offline_the_recording_waits_and_backs_off()
    {
        Archived();
        _server.On(RecordingPath, _ => throw new HttpRequestException("offline"));

        var pass = await _core.Streams.DrainAsync();

        Assert.Equal(new StreamPass(0, 0, 1, "offline"), pass);
        Assert.Empty(_core.Archive.TakeDueUploads(10));   // waiting its backoff
        _time.Advance(TimeSpan.FromSeconds(1));
        Assert.Single(_core.Archive.TakeDueUploads(10));
    }

    [Fact]
    public async Task An_upload_the_server_doesnt_find_is_tried_again()
    {
        Archived();
        Registered()
            .On(StreamPath, Stream("""{"status":"upload","stream_id":7,"path":"user-1/arena/server-rec.s1-7.jsonl.br"}"""))
            .On(ObjectPath, _ => FakeServer.Json(HttpStatusCode.OK, "{}"))
            .On(ConfirmPath, Stream("""{"status":"missing"}"""));

        var pass = await _core.Streams.DrainAsync();

        Assert.Equal(1, pass.Retrying);
        Assert.Empty(_core.Archive.OnServer());
    }

    [Fact]
    public async Task A_damaged_file_is_registered_but_never_sent()
    {
        var r = Archived();
        File.WriteAllBytes(Path.Combine(_core.Archive.Root, r.Path), [1, 2, 3]);
        Registered();

        var pass = await _core.Streams.DrainAsync();

        Assert.Equal(new StreamPass(0, 1, 0, null), pass);
        Assert.Equal(1, _server.Count(RecordingPath));   // the server still learns the match was recorded
        Assert.Equal(0, _server.Count(StreamPath));
        Assert.Empty(_core.Archive.TakeDueUploads(10));
    }

    [Fact]
    public async Task The_first_pass_reports_held_files_and_learns_which_expired()
    {
        Archived();
        Registered()
            .On(StreamPath, Stream("""{"status":"exists","stream_id":7,"state":"hot"}"""))
            .On(HoldingsPath, Stream("""[]"""));
        await _core.Streams.DrainAsync();

        // A new run (a restart): the held file is reported first, and the server says it expired
        var restarted = new StreamUploader(_core.Archive, _core.Api, new ApiSession(_core.Auth, _core.Device), _time);
        _server.On(HoldingsPath, Stream($$"""[{"recording_id":"{{ServerId}}","format_version":1,"state":"expired","same":true}]"""));
        await restarted.DrainAsync();

        Assert.Empty(_core.Archive.OnServer());
        Assert.Empty(_core.Archive.TakeDueUploads(10));
    }
}
