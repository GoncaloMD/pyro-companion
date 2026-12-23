using System.Net;
using Companion.Core.Api;

namespace Companion.Core.Tests;

public class LedgerApiTests
{
    private static HttpResponseMessage Counted(string range)
    {
        var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([]) };
        response.Content.Headers.TryAddWithoutValidation("Content-Range", range);   // PostgREST's, without a unit
        return response;
    }

    [Theory]
    [InlineData("0-4/5", "*/0", 5)]
    [InlineData("*/0", "0-1/2", 2)]
    public async Task Needs_attention_counts_records_to_add_and_placed_matches_to_check(string toAdd, string toCheck, int expected)
    {
        var server = new FakeServer()
            .On("/rest/v1/client_match_inbox", _ => Counted(toAdd))
            .On("/rest/v1/client_match_inbox", _ => Counted(toCheck));
        using var http = new HttpClient(server);
        var api = new LedgerApi(new CompanionOptions { SupabaseUrl = "https://example.supabase.co" }, http);
        Assert.Equal(expected, await api.NeedsAttentionCountAsync("token"));
        Assert.Equal(2, server.Count("/rest/v1/client_match_inbox"));
    }

    [Fact]
    public async Task A_problem_report_goes_to_the_feedback_table_as_the_signed_in_user()
    {
        var server = new FakeServer().On("/rest/v1/feedback", _ => new HttpResponseMessage(HttpStatusCode.Created));
        using var http = new HttpClient(server);
        var api = new LedgerApi(new CompanionOptions { SupabaseUrl = "https://example.supabase.co" }, http);

        await api.SendFeedbackAsync(FakeServer.Jwt(), "MTGO not logging", "Nothing since 20:00", "0.1.14",
            new System.Text.Json.Nodes.JsonObject { ["client"] = "companion" });

        var body = System.Text.Json.Nodes.JsonNode.Parse(Assert.Single(server.Requests).Body)!;
        Assert.Equal("user-1", body["user_id"]!.GetValue<string>());
        Assert.Equal("bug_report", body["type"]!.GetValue<string>());
        Assert.Equal("0.1.14", body["app_version"]!.GetValue<string>());
        Assert.Equal("companion", body["metadata"]!["client"]!.GetValue<string>());
    }

    [Fact]
    public void The_events_link_follows_the_consent_origin()
    {
        Assert.Equal("https://pyroledger.com/events", new CompanionOptions().EventsUrl);
        Assert.Equal("http://localhost:5173/events", new CompanionOptions { ConsentOriginOverride = "http://localhost:5173/" }.EventsUrl);
    }

    [Fact]
    public async Task A_round_clock_goes_to_the_ledger_with_its_state_and_times_in_utc()
    {
        var server = new FakeServer().On("/rest/v1/rpc/report_live_event_clock",
            _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"stored":true,"closed_events":1}""") });
        using var http = new HttpClient(server);
        var api = new LedgerApi(new CompanionOptions { SupabaseUrl = "https://example.supabase.co" }, http);
        var clock = new Companion.Contracts.AgentClock(4711, "Modern Challenge 32", 3, 7, true, "BetweenRounds",
            new DateTime(2026, 12, 19, 14, 31, 0, DateTimeKind.Utc), new DateTime(2026, 12, 19, 14, 29, 0, DateTimeKind.Utc),
            new DateTime(2026, 12, 19, 13, 33, 0, DateTimeKind.Utc), 12);

        Assert.True(await api.ReportLiveClockAsync("token", clock));

        var body = System.Text.Json.Nodes.JsonNode.Parse(Assert.Single(server.Requests).Body)!;
        Assert.Equal("mtgo", body["p_source"]!.GetValue<string>());
        Assert.Equal("4711", body["p_external_id"]!.GetValue<string>());
        Assert.Equal("between", body["p_state"]!.GetValue<string>());
        Assert.Equal(3, body["p_round"]!.GetValue<int>());
        Assert.True(body["p_playoffs"]!.GetValue<bool>());
        Assert.Equal(12, body["p_matches_remaining"]!.GetValue<int>());
        Assert.Equal(new DateTime(2026, 12, 19, 13, 33, 0, DateTimeKind.Utc), body["p_round_started_at"]!.GetValue<DateTime>().ToUniversalTime());
        Assert.Equal(new DateTime(2026, 12, 19, 14, 31, 0, DateTimeKind.Utc), body["p_ends_at"]!.GetValue<DateTime>().ToUniversalTime());
    }

    [Theory]
    [InlineData("RoundInProgress", "round")]
    [InlineData("BetweenRounds", "between")]
    [InlineData("WaitingForFirstRoundToStart", "between")]
    [InlineData("Finished", "finished")]
    [InlineData("Drafting", null)]
    [InlineData(null, null)]
    public void MTGO_tournament_states_map_to_the_ledger_s(string? mtgo, string? ledger) =>
        Assert.Equal(ledger, new Companion.Contracts.AgentClock(1, null, 1, 3, false, mtgo, null, DateTime.UtcNow).LedgerState);
}
