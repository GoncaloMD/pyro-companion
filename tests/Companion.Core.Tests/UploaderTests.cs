using System.Net;
using System.Text.Json.Nodes;
using Companion.Core.Auth;
using Companion.Core.Security;
using Companion.Core.Storage;

namespace Companion.Core.Tests;

public class UploaderTests
{
    private const string TokenPath = "/auth/v1/oauth/token";
    private const string IngestPath = "/rest/v1/rpc/ingest_client_matches";
    private const string RegisterPath = "/rest/v1/rpc/register_client_device";

    private static (CompanionServices Core, FakeServer Server, MemorySecretStore Secrets, ManualTime Time) Make()
    {
        var server = new FakeServer();
        var secrets = new MemorySecretStore();
        secrets.Save(new JsonObject { ["client_id"] = "client-1", ["refresh_token"] = "refresh-0" }.ToJsonString());
        var time = new ManualTime(new DateTimeOffset(2026, 12, 3, 12, 0, 0, TimeSpan.Zero));
        var core = new CompanionServices(new CompanionOptions { SupabaseUrl = "https://example.supabase.co" },
            secrets, server, _ => Task.CompletedTask, time, CompanionDb.InMemory());
        return (core, server, secrets, time);
    }

    [Fact]
    public async Task Due_records_are_sent_and_marked_with_their_inbox_rows()
    {
        var (core, server, secrets, _) = Make();
        using (core)
        {
            server.On(TokenPath, FakeServer.Tokens("refresh-1")).On(IngestPath, FakeServer.IngestAll());
            core.Outbox.Enqueue([Records.Match("m1"), Records.Match("m2")]);

            var pass = await core.Uploader.DrainAsync();

            Assert.Equal(new Companion.Core.Upload.UploadPass(2, 0, 0, null), pass);
            Assert.Equal(new OutboxCounts(0, 2, 0), core.Outbox.Counts());
            // The refresh token rotated and the new one was kept
            Assert.Contains("refresh-1", secrets.Load());
            Assert.Equal(2, JsonNode.Parse(server.Requests.Single(r => r.Path == IngestPath).Body)!["p_records"]!.AsArray().Count);
        }
    }

    [Fact]
    public async Task A_record_the_server_added_on_its_own_is_reported_with_its_event()
    {
        var (core, server, _, _) = Make();
        using (core)
        {
            server.On(TokenPath, FakeServer.Tokens("refresh-1")).On(IngestPath, _ => FakeServer.Json(HttpStatusCode.OK,
                """[{"external_match_id":"m1","inbox_id":100,"status":"committed","event_id":42,"open_play":true},{"external_match_id":"m2","inbox_id":101,"status":"pending","hold_reason":"play_draw_unknown"}]"""));
            core.Outbox.Enqueue([Records.Match("m1"), Records.Match("m2")]);

            var pass = await core.Uploader.DrainAsync();

            Assert.Equal(2, pass.Sent);
            var logged = Assert.Single(pass.Logged!);
            Assert.Equal((42L, true), (logged.EventId, logged.OpenPlay));
            Assert.Equal("Your deck vs Rakdos", logged.Matchup);
            Assert.Equal("1-0", logged.Score);
        }
    }

    [Fact]
    public async Task A_record_the_server_rejects_is_kept_aside_not_retried()
    {
        var (core, server, _, _) = Make();
        using (core)
        {
            server.On(TokenPath, FakeServer.Tokens("refresh-1")).On(IngestPath, _ => FakeServer.Json(HttpStatusCode.OK,
                """[{"external_match_id":"m1","status":"rejected","error":"unsupported schema"}]"""));
            core.Outbox.Enqueue([Records.Match("m1")]);

            var pass = await core.Uploader.RunOnceAsync();

            Assert.Equal(1, pass.Rejected);
            Assert.Equal(new OutboxCounts(0, 0, 1), core.Outbox.Counts());
            Assert.Empty(core.Outbox.TakeDue());
        }
    }

    [Fact]
    public async Task Offline_or_a_server_error_keeps_the_records_and_retries_later()
    {
        var (core, server, _, time) = Make();
        using (core)
        {
            server.On(TokenPath, FakeServer.Tokens("refresh-1"))
                  .On(IngestPath, _ => FakeServer.Json(HttpStatusCode.ServiceUnavailable, """{"message":"down"}"""))
                  .On(IngestPath, FakeServer.IngestAll());
            core.Outbox.Enqueue([Records.Match("m1")]);

            var failed = await core.Uploader.RunOnceAsync();
            Assert.Equal(1, failed.Retrying);
            Assert.Equal(UploadPassNothing, await core.Uploader.RunOnceAsync()); // not due yet

            time.Advance(TimeSpan.FromSeconds(1));
            var sent = await core.Uploader.RunOnceAsync();
            Assert.Equal(1, sent.Sent);
        }
    }

    [Fact]
    public async Task A_refused_access_token_is_refreshed_once()
    {
        var (core, server, _, _) = Make();
        using (core)
        {
            server.On(TokenPath, FakeServer.Tokens("refresh-1"))
                  .On(IngestPath, _ => FakeServer.Json(HttpStatusCode.Unauthorized, """{"message":"JWT expired"}"""))
                  .On(TokenPath, FakeServer.Tokens("refresh-2"))
                  .On(IngestPath, FakeServer.IngestAll());
            core.Outbox.Enqueue([Records.Match("m1")]);

            var pass = await core.Uploader.RunOnceAsync();

            Assert.Equal(1, pass.Sent);
            Assert.Equal(2, server.Count(TokenPath));
        }
    }

    [Fact]
    public async Task A_device_the_server_lost_is_registered_again()
    {
        var (core, server, _, _) = Make();
        using (core)
        {
            server.On(TokenPath, FakeServer.Tokens("refresh-1"))
                  .On(IngestPath, _ => FakeServer.Json(HttpStatusCode.NotFound, """{"code":"P0002","message":"ingest_client_matches: device not registered"}"""))
                  .On(RegisterPath, _ => FakeServer.Json(HttpStatusCode.OK, "\"device-9\""))
                  .On(IngestPath, FakeServer.IngestAll());
            core.Outbox.Enqueue([Records.Match("m1")]);

            var pass = await core.Uploader.RunOnceAsync();

            Assert.Equal(1, pass.Sent);
            Assert.Equal("device-9", core.Device.DeviceId);
        }
    }

    [Fact]
    public async Task An_ended_session_unlinks_and_keeps_the_outbox()
    {
        var (core, server, secrets, _) = Make();
        using (core)
        {
            server.On(TokenPath, _ => FakeServer.Json(HttpStatusCode.BadRequest,
                """{"code":400,"error_code":"refresh_token_not_found","msg":"Invalid Refresh Token: Refresh Token Not Found"}"""));
            core.Outbox.Enqueue([Records.Match("m1")]);

            await Assert.ThrowsAsync<CompanionUnlinkedException>(() => core.Uploader.RunOnceAsync());

            Assert.Null(secrets.Load());
            Assert.False(core.Auth.IsLinked);
            Assert.Equal(1, core.Outbox.Counts().Pending);
        }
    }

    [Fact]
    public async Task Another_token_endpoint_error_is_a_passing_failure_not_an_unlink()
    {
        var (core, server, secrets, _) = Make();
        using (core)
        {
            server.On(TokenPath, _ => FakeServer.Json(HttpStatusCode.BadRequest, """{"error_code":"something_else"}"""));
            core.Outbox.Enqueue([Records.Match("m1")]);

            await Assert.ThrowsAnyAsync<Exception>(() => core.Uploader.RunOnceAsync());
            Assert.NotNull(secrets.Load());
        }
    }

    [Fact]
    public async Task The_access_token_is_reused_until_it_nears_expiry()
    {
        var (core, server, _, time) = Make();
        using (core)
        {
            server.On(TokenPath, FakeServer.Tokens("refresh-1", expiresIn: 3600)).On(TokenPath, FakeServer.Tokens("refresh-2"));
            await core.Auth.GetAccessTokenAsync();
            await core.Auth.GetAccessTokenAsync();
            Assert.Equal(1, server.Count(TokenPath));

            time.Advance(TimeSpan.FromMinutes(59.5));
            await core.Auth.GetAccessTokenAsync();
            Assert.Equal(2, server.Count(TokenPath));
        }
    }

    [Fact]
    public void Pkce_matches_the_rfc_7636_example()
    {
        Assert.Equal("E9Melhoa2OwvFrEMTJguCHaoeK1t8URWbuGJSstw-cM", Pkce.ChallengeFor("dBjftJeZ4CVP-mB92K27uhbUJU1p1r_wW1gFWFOEjXk"));
    }

    private static readonly Companion.Core.Upload.UploadPass UploadPassNothing = Companion.Core.Upload.UploadPass.Nothing;
}
