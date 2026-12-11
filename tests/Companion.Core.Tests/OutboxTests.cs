using Companion.Contracts;
using Companion.Core.Storage;

namespace Companion.Core.Tests;

public class OutboxTests
{
    private static (CompanionDb Db, Outbox Outbox, ManualTime Time) Make()
    {
        var time = new ManualTime(new DateTimeOffset(2026, 12, 3, 12, 0, 0, TimeSpan.Zero));
        var db = CompanionDb.InMemory();
        return (db, new Outbox(db, time), time);
    }

    [Fact]
    public void A_new_match_is_queued_once()
    {
        var (db, outbox, _) = Make();
        using (db)
        {
            Assert.Equal([OutboxEnqueueResult.Added], outbox.Enqueue([Records.Match("m1")]));
            Assert.Equal([OutboxEnqueueResult.Kept], outbox.Enqueue([Records.Match("m1")]));
            Assert.Single(outbox.TakeDue());
        }
    }

    [Fact]
    public void A_record_that_knows_more_replaces_one_that_knew_less_but_not_the_other_way()
    {
        var (db, outbox, _) = Make();
        using (db)
        {
            outbox.Enqueue([Records.Match("m1", Records.Poor, "first")]);
            Assert.Equal([OutboxEnqueueResult.Replaced], outbox.Enqueue([Records.Match("m1", Records.Full, "richer")]));
            Assert.Equal([OutboxEnqueueResult.Kept], outbox.Enqueue([Records.Match("m1", Records.Poor, "poorer")]));
            Assert.Contains("richer", outbox.TakeDue().Single().PayloadJson);
        }
    }

    [Fact]
    public void A_richer_record_after_sending_is_sent_again_unless_the_server_settled_it()
    {
        var (db, outbox, _) = Make();
        using (db)
        {
            outbox.Enqueue([Records.Match("m1", Records.Poor), Records.Match("m2", Records.Poor)]);
            var due = outbox.TakeDue();
            outbox.MarkSent(due[0].Id, 1, "pending");
            outbox.MarkSent(due[1].Id, 2, "committed");

            var again = outbox.Enqueue([Records.Match("m1", Records.Full), Records.Match("m2", Records.Full)]);
            Assert.Equal([OutboxEnqueueResult.Replaced, OutboxEnqueueResult.Kept], again);
            Assert.Equal("m1", outbox.TakeDue().Single().ExternalMatchId);
        }
    }

    [Fact]
    public void Completeness_covers_only_when_every_known_flag_stays_known()
    {
        Assert.True(Outbox.Covers("11111", "10101"));
        Assert.True(Outbox.Covers("10101", "10101"));
        Assert.False(Outbox.Covers("01111", "10000"));
        Assert.Equal("10110", Outbox.CompletenessKey(new Completeness(true, false, true, true, false)));
    }

    [Fact]
    public void Retries_wait_longer_each_time_up_to_fifteen_minutes()
    {
        Assert.Equal(TimeSpan.FromSeconds(1), Outbox.Backoff(1));
        Assert.Equal(TimeSpan.FromSeconds(2), Outbox.Backoff(2));
        Assert.Equal(TimeSpan.FromSeconds(8), Outbox.Backoff(4));
        Assert.Equal(Outbox.MaxBackoff, Outbox.Backoff(30));
    }

    [Fact]
    public void A_failed_record_is_not_due_until_its_backoff_passes()
    {
        var (db, outbox, time) = Make();
        using (db)
        {
            outbox.Enqueue([Records.Match("m1")]);
            var item = outbox.TakeDue().Single();
            outbox.MarkRetry(item.Id, item.Attempts, "offline");
            outbox.MarkRetry(item.Id, item.Attempts + 1, "offline");  // second failure: 2 s

            Assert.Empty(outbox.TakeDue());
            time.Advance(TimeSpan.FromSeconds(2));
            Assert.Equal(2, outbox.TakeDue().Single().Attempts);
        }
    }

    [Fact]
    public void The_cursor_moves_with_the_records_it_covers()
    {
        var (db, outbox, _) = Make();
        using (db)
        {
            outbox.Enqueue([Records.Match("m1")], "arena-log", "{\"offset\":42}");
            Assert.Equal("{\"offset\":42}", db.GetCursor("arena-log"));
        }
    }

    [Fact]
    public void Batches_are_oldest_first_and_capped()
    {
        var (db, outbox, _) = Make();
        using (db)
        {
            outbox.Enqueue(Enumerable.Range(1, 25).Select(i => Records.Match($"m{i:00}")));
            var batch = outbox.TakeDue(20);
            Assert.Equal(20, batch.Count);
            Assert.Equal("m01", batch[0].ExternalMatchId);
            Assert.Equal(new OutboxCounts(25, 0, 0), outbox.Counts());
        }
    }

    [Fact]
    public void A_live_match_is_replaced_by_each_newer_record_until_the_finished_one()
    {
        var (db, outbox, _) = Make();
        using (db)
        {
            var live = Records.Match("m1", Records.Full) with { InProgress = true, Games = [] };
            outbox.Enqueue([live]);
            outbox.MarkSent(outbox.TakeDue().Single().Id, 7, "live");
            // A game ended: sent again, though it knows no more by the completeness flags
            Assert.Equal([OutboxEnqueueResult.Replaced], outbox.Enqueue([Records.Match("m1", Records.Full) with { InProgress = true }]));
            outbox.MarkSent(outbox.TakeDue().Single().Id, 7, "live");
            // Finished: sent once more, even with less certain results
            Assert.Equal([OutboxEnqueueResult.Replaced], outbox.Enqueue([Records.Match("m1", Records.Poor)]));
            outbox.MarkSent(outbox.TakeDue().Single().Id, 7, "committed");
            // A live record read again later never replaces the finished one
            Assert.Equal([OutboxEnqueueResult.Kept], outbox.Enqueue([live]));
        }
    }
}
