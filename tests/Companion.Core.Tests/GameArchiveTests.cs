using System.Net;
using Companion.Contracts;
using Companion.Core.Cards;
using Companion.Core.Security;
using Companion.Core.Storage;

namespace Companion.Core.Tests;

/// <summary>The local game archive (masterplan E8, plan §5.3), and the pipeline writing to it.</summary>
public sealed class GameArchiveTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("archive-").FullName;
    private readonly CompanionDb _db = CompanionDb.InMemory();

    public void Dispose()
    {
        _db.Dispose();
        Directory.Delete(_dir, recursive: true);
    }

    private GameArchive Archive() => new(_db, Path.Combine(_dir, "games"));

    private static GameStream Stream(string match, bool complete = true, Guid? id = null, string? withheld = null) => new(
        new GameStreamHeader
        {
            Format = "arena-entries", FormatVersion = 1, RecordingId = id ?? Guid.CreateVersion7(), Source = "arena",
            ExternalMatchId = match, ClientVersion = "test", StartedAt = new DateTimeOffset(2026, 12, 6, 20, 0, 0, TimeSpan.Zero),
            Complete = complete, AllowListVersion = 1, ScrubVersion = 1,
        },
        withheld is null ? ["{\"o\":0,\"kind\":\"GreToClientEvent\",\"raw\":\"{}\"}"] : [], withheld);

    [Fact]
    public void A_recording_is_written_once_under_its_month_and_read_back_whole()
    {
        var archive = Archive();
        var stream = Stream("M-1");
        Assert.Equal(ArchiveResult.Stored, archive.Save(stream));

        var row = Assert.Single(archive.List());
        Assert.Equal(Path.Combine("arena", "2026-12", $"{stream.Header.RecordingId}.s1.jsonl.br"), row.Path);
        Assert.True(File.Exists(Path.Combine(archive.Root, row.Path)));
        Assert.Empty(Directory.GetFiles(archive.Root, "*.tmp", SearchOption.AllDirectories));
        var back = archive.Open(row);
        Assert.Equal((stream.Header.RecordingId, 1), (back.Header.RecordingId, back.Header.Entries));
        Assert.Equal(stream.Entries, back.Entries);
        Assert.Equal((1, row.Bytes), archive.Totals());
    }

    [Fact]
    public void Upload_counts_follow_each_recordings_state()
    {
        var archive = Archive();
        var ids = Enumerable.Range(1, 6).Select(i => { var s = Stream($"M-{i}"); archive.Save(s); return s.Header.RecordingId; }).ToArray();
        Assert.Equal(new UploadCounts(6, 0, 0, 0, 0, null), archive.UploadCounts());

        archive.MarkUploadRetry(ids[0], 0, "HTTP 503");
        archive.MarkUpload(ids[1], UploadState.Refused, retryAt: DateTimeOffset.UtcNow.AddDays(1));
        archive.MarkUpload(ids[2], UploadState.Uploaded);
        archive.MarkUpload(ids[3], UploadState.OnServer);
        archive.MarkUpload(ids[4], UploadState.Conflict);

        Assert.Equal(new UploadCounts(2, 1, 1, 2, 1, "HTTP 503"), archive.UploadCounts());
    }

    [Fact]
    public void A_match_read_again_keeps_its_first_recording_unless_that_one_was_incomplete()
    {
        var archive = Archive();
        var first = Stream("M-1", complete: false);
        Assert.Equal(ArchiveResult.Stored, archive.Save(first));
        Assert.Equal(ArchiveResult.Duplicate, archive.Save(Stream("M-1", complete: false)));

        var whole = Stream("M-1");
        Assert.Equal(ArchiveResult.Stored, archive.Save(whole));   // complete replaces incomplete
        var row = Assert.Single(archive.List());
        Assert.Equal(whole.Header.RecordingId, row.RecordingId);
        Assert.Single(Directory.GetFiles(archive.Root, "*.br", SearchOption.AllDirectories));
        Assert.Equal(ArchiveResult.Duplicate, archive.Save(Stream("M-1")));   // a complete one is never replaced
    }

    [Fact]
    public void A_withheld_recording_writes_nothing()
    {
        var archive = Archive();
        Assert.Equal(ArchiveResult.Withheld, archive.Save(Stream("M-1", withheld: "a player name in a GreToClientEvent entry")));
        Assert.Empty(archive.List());
        Assert.False(Directory.Exists(archive.Root));
    }

    [Fact]
    public void The_index_is_rebuilt_from_the_files_and_damage_is_found()
    {
        var archive = Archive();
        archive.Save(Stream("M-1"));
        archive.Save(Stream("M-2"));
        var files = Directory.GetFiles(archive.Root, "*.br", SearchOption.AllDirectories);

        // A fresh store (lost, or the folder copied to a new computer): the files are the truth
        using var fresh = CompanionDb.InMemory();
        var again = new GameArchive(fresh, archive.Root);
        Assert.Equal((2, 0, 0), again.Rebuild());
        Assert.Equal(archive.List().Select(r => (r.RecordingId, r.Sha256)).Order(), again.List().Select(r => (r.RecordingId, r.Sha256)).Order());

        File.WriteAllBytes(files[0], [1, 2, 3]);
        Assert.Single(again.Damaged());
        File.Delete(files[0]);
        Assert.Equal((0, 1, 0), again.Rebuild());   // its row goes; the other stays
        Assert.Single(again.List());
    }

    [Fact]
    public async Task The_pipeline_archives_a_batchs_recordings_before_its_records_once()
    {
        var options = new CompanionOptions { SupabaseUrl = "https://example.supabase.co", DataDirectory = _dir };
        using var core = new CompanionServices(options, new MemorySecretStore(), new FakeServer(), _ => Task.CompletedTask,
            null, CompanionDb.InMemory(), new FakeLookup());
        var source = new FakeSource();
        var stream = Stream("m1");
        // A recording with no record of its own (a match dropped unfinished) is archived too
        source.Batches.Enqueue(() => new SourceBatch([], "c1", new SourceStatus(SourceState.Watching), [stream]));
        source.Batches.Enqueue(() => new SourceBatch([Records.Match("m1")], "c2", new SourceStatus(SourceState.Watching), [Stream("m1")]));
        var messages = new List<string>();
        var pipeline = new LivePipeline(core, [source], upload: false);
        pipeline.Message += messages.Add;

        await pipeline.StepAsync();
        await pipeline.StepAsync();

        var row = Assert.Single(core.Archive.List());
        Assert.Equal(stream.Header.RecordingId, row.RecordingId);
        Assert.Single(messages, m => m.Contains("recorded"));
        Assert.Equal("c2", core.Db.GetCursor("fake"));
    }
}
