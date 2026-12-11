using System.Net;
using System.Text.Json.Nodes;
using Companion.Contracts;
using Companion.Core.Cards;
using Companion.Core.Security;
using Companion.Core.Storage;

namespace Companion.Core.Tests;

/// <summary>A source the test scripts: each poll returns the next queued batch (or nothing new).</summary>
internal sealed class FakeSource(string id = "fake") : IMatchSource
{
    public Queue<Func<SourceBatch>> Batches { get; } = [];
    public string? RestoredWith { get; private set; }
    public int Polls { get; private set; }
    private string? _cursor;

    public string Id => id;
    public void Restore(string? cursor) => RestoredWith = _cursor = cursor;

    public SourceBatch Poll()
    {
        Polls++;
        if (Batches.TryDequeue(out var next))
        {
            var batch = next();
            _cursor = batch.Cursor;
            return batch;
        }
        return new SourceBatch([], _cursor, new SourceStatus(SourceState.Watching));
    }

    public void Dispose() { }
}

public class LivePipelineTests
{
    private const string IngestPath = "/rest/v1/rpc/ingest_client_matches";

    private static (CompanionServices Core, FakeServer Server, ManualTime Time) Make(bool linked = false)
    {
        var server = new FakeServer();
        var secrets = new MemorySecretStore();
        if (linked) secrets.Save(new JsonObject { ["client_id"] = "client-1", ["refresh_token"] = "refresh-0" }.ToJsonString());
        var time = new ManualTime(new DateTimeOffset(2026, 12, 3, 12, 0, 0, TimeSpan.Zero));
        var core = new CompanionServices(new CompanionOptions { SupabaseUrl = "https://example.supabase.co" },
            secrets, server, _ => Task.CompletedTask, time, CompanionDb.InMemory(),
            new FakeLookup((new CardKey("Lightning Bolt", null), new ResolvedCard("Lightning Bolt", "oracle-bolt", "R", "R", "normal", false))));
        return (core, server, time);
    }

    private static ClientMatchRecord WithBolt(string id) => Records.Match(id) with
    {
        MyDeck = new DeckList(null, [new CardRef("Lightning Bolt", 4, 1, null, null)], [], [], "fp"),
    };

    [Fact]
    public async Task Finished_matches_are_enriched_and_queued_with_the_cursor()
    {
        var (core, _, _) = Make();
        using (core)
        {
            var source = new FakeSource();
            source.Batches.Enqueue(() => new SourceBatch([WithBolt("m1")], "cursor-1", new SourceStatus(SourceState.Watching)));
            var pipeline = new LivePipeline(core, [source], upload: false);

            await pipeline.StepAsync();

            Assert.Equal(new OutboxCounts(1, 0, 0), core.Outbox.Counts());
            Assert.Contains("oracle-bolt", core.Outbox.TakeDue().Single().PayloadJson);
            Assert.Equal("cursor-1", core.Db.GetCursor("fake"));
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Game_logs_are_sent_only_while_full_game_records_are_kept(bool keep)
    {
        var (core, _, _) = Make();
        using (core)
        {
            var match = WithBolt("m1");
            var log = new GameLog(GameLog.CurrentVersion, [], null, []);
            match = match with { Games = [match.Games[0] with { Log = log }] };
            var source = new FakeSource();
            source.Batches.Enqueue(() => new SourceBatch([match], "cursor-1", new SourceStatus(SourceState.Watching)));
            var pipeline = new LivePipeline(core, [source], upload: false) { SendGameLogs = keep };

            await pipeline.StepAsync();

            var sent = core.Outbox.TakeDue().Single().PayloadJson;
            Assert.Equal(keep, sent.Contains("\"log\":{"));
            Assert.Contains("oracle-bolt", sent);
        }
    }

    [Fact]
    public async Task Sources_resume_from_their_saved_cursor()
    {
        var (core, _, _) = Make();
        using (core)
        {
            core.Outbox.Enqueue([], "fake", "saved");
            var source = new FakeSource();
            await new LivePipeline(core, [source], upload: false).StepAsync();
            Assert.Equal("saved", source.RestoredWith);
        }
    }

    [Fact]
    public async Task A_moving_cursor_alone_is_saved_at_most_every_few_seconds()
    {
        var (core, _, time) = Make();
        using (core)
        {
            var source = new FakeSource();
            var pipeline = new LivePipeline(core, [source], upload: false, time: time);
            source.Batches.Enqueue(() => new SourceBatch([], "c1", new SourceStatus(SourceState.Watching)));
            source.Batches.Enqueue(() => new SourceBatch([], "c2", new SourceStatus(SourceState.Watching)));
            source.Batches.Enqueue(() => new SourceBatch([], "c3", new SourceStatus(SourceState.Watching)));

            await pipeline.StepAsync();
            await pipeline.StepAsync();
            Assert.Equal("c1", core.Db.GetCursor("fake"));
            time.Advance(LivePipeline.CursorSaveInterval);
            await pipeline.StepAsync();
            Assert.Equal("c3", core.Db.GetCursor("fake"));
        }
    }

    [Fact]
    public async Task A_failing_source_is_reported_and_polled_again()
    {
        var (core, _, _) = Make();
        using (core)
        {
            var source = new FakeSource();
            source.Batches.Enqueue(() => throw new IOException("log locked"));
            var statuses = new List<SourceStatus>();
            var pipeline = new LivePipeline(core, [source], upload: false);
            pipeline.SourceStatusChanged += (_, s) => statuses.Add(s);

            await pipeline.StepAsync();
            await pipeline.StepAsync();

            Assert.Equal([new SourceStatus(SourceState.Error, "log locked"), new SourceStatus(SourceState.Watching)], statuses);
            Assert.Equal(2, source.Polls);
        }
    }

    [Fact]
    public async Task Queued_matches_are_uploaded_when_linked_and_kept_when_not()
    {
        var (unlinked, _, _) = Make(linked: false);
        using (unlinked)
        {
            var source = new FakeSource();
            source.Batches.Enqueue(() => new SourceBatch([WithBolt("m1")], "c1", new SourceStatus(SourceState.Watching)));
            var messages = new List<string>();
            var pipeline = new LivePipeline(unlinked, [source]);
            pipeline.Message += messages.Add;
            await pipeline.StepAsync();
            Assert.Equal(new OutboxCounts(1, 0, 0), unlinked.Outbox.Counts());
            Assert.Contains(messages, m => m.StartsWith("not linked", StringComparison.Ordinal));
        }

        var (linked, server, _) = Make(linked: true);
        using (linked)
        {
            server.On("/auth/v1/oauth/token", FakeServer.Tokens("refresh-1"))
                  .On("/rest/v1/rpc/register_client_device", _ => FakeServer.Json(HttpStatusCode.OK, "\"dev-1\""))
                  .On(IngestPath, FakeServer.IngestAll());
            linked.Db.SetSetting("device_id", "dev-1");
            var source = new FakeSource();
            source.Batches.Enqueue(() => new SourceBatch([WithBolt("m1")], "c1", new SourceStatus(SourceState.Watching)));
            await new LivePipeline(linked, [source]).StepAsync();
            Assert.Equal(new OutboxCounts(0, 1, 0), linked.Outbox.Counts());
        }
    }
}
