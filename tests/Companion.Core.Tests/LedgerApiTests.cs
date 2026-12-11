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
}
