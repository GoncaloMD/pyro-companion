using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Companion.Contracts;

namespace Companion.Core.Tests;

/// <summary>A clock the test moves by hand.</summary>
internal sealed class ManualTime(DateTimeOffset start) : TimeProvider
{
    public DateTimeOffset Now { get; set; } = start;
    public override DateTimeOffset GetUtcNow() => Now;
    public void Advance(TimeSpan by) => Now += by;
}

/// <summary>A fake Supabase: answers by request path, records what it was asked.</summary>
internal sealed class FakeServer : HttpMessageHandler
{
    public List<(string Path, string Body, string? Bearer)> Requests { get; } = [];
    private readonly Dictionary<string, Queue<Func<string, HttpResponseMessage>>> _answers = [];

    /// <summary>Queue the next answer for a path (e.g. "/auth/v1/oauth/token", "/rest/v1/rpc/ingest_client_matches").</summary>
    public FakeServer On(string path, Func<string, HttpResponseMessage> answer)
    {
        if (!_answers.TryGetValue(path, out var queue)) _answers[path] = queue = new Queue<Func<string, HttpResponseMessage>>();
        queue.Enqueue(answer);
        return this;
    }

    public int Count(string path) => Requests.Count(r => r.Path == path);

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(ct);
        var path = request.RequestUri!.AbsolutePath;
        Requests.Add((path, body, request.Headers.Authorization?.Parameter));
        if (!_answers.TryGetValue(path, out var queue) || queue.Count == 0)
            throw new InvalidOperationException($"no answer queued for {path}");
        return queue.Dequeue()(body);
    }

    public static HttpResponseMessage Json(HttpStatusCode status, string json) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    /// <summary>An unsigned JWT with the claims the companion reads.</summary>
    public static string Jwt(string sessionId = "11111111-1111-4111-8111-111111111111")
    {
        static string B64(string s) => Convert.ToBase64String(Encoding.UTF8.GetBytes(s)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        var claims = new JsonObject { ["sub"] = "user-1", ["session_id"] = sessionId, ["email"] = "tester@example.com" };
        return $"{B64("{\"alg\":\"none\"}")}.{B64(claims.ToJsonString())}.sig";
    }

    /// <summary>A token endpoint success: a fresh access token and a rotated refresh token.</summary>
    public static Func<string, HttpResponseMessage> Tokens(string refresh, int expiresIn = 3600) => _ =>
        Json(HttpStatusCode.OK, new JsonObject
        {
            ["access_token"] = Jwt(), ["refresh_token"] = refresh, ["expires_in"] = expiresIn, ["token_type"] = "bearer",
        }.ToJsonString());

    /// <summary>ingest_client_matches echoing every record as accepted (pending), with inbox ids from 100.</summary>
    public static Func<string, HttpResponseMessage> IngestAll(string status = "pending") => body =>
    {
        var records = JsonNode.Parse(body)!["p_records"]!.AsArray();
        var answer = new JsonArray();
        var id = 100;
        foreach (var r in records)
            answer.Add(new JsonObject { ["external_match_id"] = r!["external_match_id"]!.GetValue<string>(), ["inbox_id"] = id++, ["status"] = status });
        return Json(HttpStatusCode.OK, answer.ToJsonString());
    };
}

internal static class Records
{
    public static readonly Completeness Full = new(true, true, true, true, true);
    public static readonly Completeness Poor = new(false, false, false, false, false);

    public static ClientMatchRecord Match(string id, Completeness? completeness = null, string eventName = "Traditional_Ladder") => new(
        Schema: 1, Source: "arena", SourceDetail: "arena-log", ClientVersion: "test",
        ExternalMatchId: id, ExternalMatchToken: null, ExternalEventId: null, EventKind: EventKind.Ladder,
        EventName: eventName, FormatHint: "Standard", Round: null,
        StartedAt: new DateTimeOffset(2026, 12, 1, 20, 0, 0, TimeSpan.Zero), EndedAt: null, MyDeck: null,
        Games: [new GameRecord(1, GameResult.Win, GameEndReason.Game, true, 0, 8, [], null)],
        Opponent: new OpponentInfo("BR", []), Pod: null, Special: null, Outcome: MatchOutcome.Win,
        Completeness: completeness ?? Full);
}
