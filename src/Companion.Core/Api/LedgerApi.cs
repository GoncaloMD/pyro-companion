using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Companion.Contracts;

namespace Companion.Core.Api;

/// <summary>A refused API call: HTTP status plus Postgres / PostgREST error code (e.g. P0002 = device not registered).</summary>
public sealed class LedgerApiException(HttpStatusCode status, string? code, string message) : Exception(message)
{
    public HttpStatusCode Status { get; } = status;
    public string? Code { get; } = code;

    /// <summary>The server lost track of this device (ingest_client_matches' P0002): register again.</summary>
    public bool IsDeviceNotRegistered => Code == "P0002";
}

/// <summary>
/// One record's answer from ingest_client_matches. <paramref name="EventId"/> / <paramref name="OpenPlay"/>: the event a
/// committed record went into (server migration companion-7; null before it, and while the record waits).
/// </summary>
public sealed record IngestResult(string ExternalMatchId, long? InboxId, string Status, string? Error, long? EventId = null, bool? OpenPlay = null);

/// <summary>
/// A recording as the server knows it (register_game_recording): its id there (the one sent, or the one another
/// computer registered first for the same match) and what the ledger did with the match (pending | added | dismissed | deleted).
/// </summary>
public sealed record ServerRecording(Guid RecordingId, string LedgerState);

/// <summary>
/// register_game_stream's answer. <paramref name="Status"/>: upload (to <paramref name="Path"/>) | exists | expired |
/// conflict | over_cap | disabled.
/// </summary>
public sealed record StreamRegistration(string Status, long? StreamId, string? Path, string? State);

/// <summary>A recording file this computer holds, as report_game_stream_holdings takes it.</summary>
public sealed record StreamHolding(Guid RecordingId, int FormatVersion, string Sha256);

/// <summary>A stream the server knows, from report_game_stream_holdings: its state there, and whether it's the same file.</summary>
public sealed record ServerStream(Guid RecordingId, int FormatVersion, string State, bool Same);

/// <summary>Server switches the companion obeys (ledger plan §7: the MTGO add-on kill switch).</summary>
public sealed record ServerSwitches(bool MtgoAgentEnabled, string? MinVersion);

/// <summary>
/// The Pyro Ledger RPCs the companion calls (architecture §10.2), as the signed-in user: every call carries the
/// device's own access token, so RLS and the SECURITY INVOKER functions see that user.
/// </summary>
public sealed class LedgerApi(CompanionOptions options, HttpClient http)
{
    /// <summary>Record this computer for the signed-in companion session; returns its device id.</summary>
    public async Task<string> RegisterDeviceAsync(string accessToken, string label, string platform, string version, CancellationToken ct = default)
    {
        var result = await RpcAsync(accessToken, "register_client_device",
            new JsonObject { ["p_label"] = label, ["p_platform"] = platform, ["p_version"] = version }, ct);
        return result?.GetValue<string>() ?? throw new InvalidOperationException("register_client_device returned nothing.");
    }

    /// <summary>
    /// Send records (each already serialized as the contract's JSON) to the Inbox. Every record gets an answer:
    /// pending / committed / dismissed (taken, or known already) or rejected (with the reason).
    /// </summary>
    public async Task<IReadOnlyList<IngestResult>> IngestAsync(string accessToken, IReadOnlyList<string> recordJsons, CancellationToken ct = default)
    {
        var records = new JsonArray();
        foreach (var json in recordJsons) records.Add(JsonNode.Parse(json));
        var result = await RpcAsync(accessToken, "ingest_client_matches", new JsonObject { ["p_records"] = records }, ct);
        return (result as JsonArray ?? []).Select(n => new IngestResult(
            n?["external_match_id"]?.GetValue<string>() ?? "",
            n?["inbox_id"]?.GetValue<long?>(),
            n?["status"]?.GetValue<string>() ?? "rejected",
            n?["error"]?.GetValue<string>(),
            n?["event_id"]?.GetValue<long?>(),
            n?["open_play"]?.GetValue<bool?>())).ToList();
    }

    /// <summary>The server switches (read at start and every few hours).</summary>
    public async Task<ServerSwitches> GetSwitchesAsync(string accessToken, CancellationToken ct = default)
    {
        using var request = Request(HttpMethod.Get, "/rest/v1/app_config?select=companion_mtgo_agent_enabled,companion_min_version&limit=1", accessToken);
        using var response = await http.SendAsync(request, ct);
        var node = await ReadAsync(response, ct);
        var row = (node as JsonArray)?.FirstOrDefault();
        return new ServerSwitches(row?["companion_mtgo_agent_enabled"]?.GetValue<bool>() ?? true, row?["companion_min_version"]?.GetValue<string?>());
    }

    /// <summary>
    /// How many matches need the user's attention, as the webapp's pinned "Needs attention" row counts them: records
    /// still to add (pending) plus placed matches held with a reason to check. Head requests, counted by the server.
    /// (The webapp also counts a placed match stuck in progress for hours; the companion knows its own live matches.)
    /// </summary>
    public async Task<int> NeedsAttentionCountAsync(string accessToken, CancellationToken ct = default) =>
        await CountAsync("/rest/v1/client_match_inbox?select=id&status=eq.pending", accessToken, ct) +
        await CountAsync("/rest/v1/client_match_inbox?select=id&status=eq.committed&committed_match_id=not.is.null&hold_reason=not.is.null", accessToken, ct);

    private async Task<int> CountAsync(string path, string accessToken, CancellationToken ct)
    {
        using var request = Request(HttpMethod.Head, path, accessToken);
        request.Headers.Add("Prefer", "count=exact");
        using var response = await http.SendAsync(request, ct);
        if (!response.IsSuccessStatusCode) await ReadAsync(response, ct);
        // Content-Range: 0-4/5, or */0 when empty
        // (unit-less, so read unvalidated: .NET's typed Content-Range wants "items 0-4/5")
        var range = response.Content.Headers.NonValidated.TryGetValues("Content-Range", out var values) ? values.ToString() : null;
        return range is not null && int.TryParse(range[(range.LastIndexOf('/') + 1)..], out var n) ? n : 0;
    }

    /// <summary>
    /// A problem report into the webapp's <c>feedback</c> table (the admin console's inbox), as the signed-in user.
    /// <paramref name="metadata"/> carries the companion's state (versions, source states, counts): never names or logs.
    /// </summary>
    public async Task SendFeedbackAsync(string accessToken, string title, string description, string appVersion,
        JsonObject metadata, CancellationToken ct = default)
    {
        var userId = Auth.CompanionAuth.JwtClaims(accessToken)["sub"]?.GetValue<string>()
            ?? throw new InvalidOperationException("The session carries no user.");
        using var request = Request(HttpMethod.Post, "/rest/v1/feedback", accessToken);
        request.Headers.Add("Prefer", "return=minimal");
        request.Content = new StringContent(new JsonObject
        {
            ["user_id"] = userId, ["type"] = "bug_report", ["title"] = title, ["description"] = description,
            ["page_url"] = "companion", ["app_version"] = appVersion,
            ["user_agent"] = $"PyroCompanion/{appVersion} ({Environment.OSVersion})", ["metadata"] = metadata,
        }.ToJsonString(), Encoding.UTF8, "application/json");
        using var response = await http.SendAsync(request, ct);
        await ReadAsync(response, ct);
    }

    // ---- game recordings (masterplan E8, ledger docs/game-recording-plan.md §6.3) ----------------------------------

    public const string StreamBucket = "game-streams";

    public async Task<ServerRecording> RegisterRecordingAsync(string accessToken, Guid recordingId, string source,
        string externalMatchId, DateTimeOffset recordedAt, CancellationToken ct = default)
    {
        var result = await RpcAsync(accessToken, "register_game_recording", new JsonObject
        {
            ["p_recording_id"] = recordingId, ["p_source"] = source, ["p_external_match_id"] = externalMatchId,
            ["p_recorded_at"] = recordedAt.ToUniversalTime().ToString("O"),
        }, ct);
        return new ServerRecording(
            Guid.Parse(result?["recording_id"]?.GetValue<string>() ?? throw new InvalidOperationException("register_game_recording returned nothing.")),
            result["ledger_state"]?.GetValue<string>() ?? "pending");
    }

    public async Task<StreamRegistration> RegisterStreamAsync(string accessToken, Guid recordingId, JsonObject meta, CancellationToken ct = default)
    {
        var result = await RpcAsync(accessToken, "register_game_stream", new JsonObject { ["p_recording_id"] = recordingId, ["p_meta"] = meta }, ct);
        return new StreamRegistration(
            result?["status"]?.GetValue<string>() ?? throw new InvalidOperationException("register_game_stream returned nothing."),
            result["stream_id"]?.GetValue<long>(), result["path"]?.GetValue<string>(), result["state"]?.GetValue<string>());
    }

    /// <summary>
    /// save_event_draft (ledger migration 24): a draft's packs and picks, after its recording is registered.
    /// Status: saved (with the event it found, if any) | out_of_window (the server keeps none: the draft is too old).
    /// </summary>
    public async Task<(string Status, long? EventId)> SaveDraftAsync(string accessToken, Guid recordingId, string recordJson, int version, CancellationToken ct = default)
    {
        var result = await RpcAsync(accessToken, "save_event_draft",
            new JsonObject { ["p_recording_id"] = recordingId, ["p_record"] = JsonNode.Parse(recordJson), ["p_version"] = version }, ct);
        return (result?["status"]?.GetValue<string>() ?? throw new InvalidOperationException("save_event_draft returned nothing."),
            result["event_id"]?.GetValue<long?>());
    }

    /// <summary>
    /// report_live_event_clock (ledger migration 25): a timed event's round clock. Returns whether it closed the
    /// ledger's event (a finished tournament). Throws for a clock with no ledger state (see <see cref="AgentClock.LedgerState"/>).
    /// </summary>
    public async Task<bool> ReportLiveClockAsync(string accessToken, AgentClock clock, CancellationToken ct = default)
    {
        var state = clock.LedgerState ?? throw new ArgumentException("This clock has no ledger state.", nameof(clock));
        var result = await RpcAsync(accessToken, "report_live_event_clock", new JsonObject
        {
            ["p_source"] = "mtgo",
            ["p_external_id"] = clock.EventId.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["p_event_name"] = clock.EventName,
            ["p_round"] = clock.Round,
            ["p_total_rounds"] = clock.TotalRounds,
            ["p_playoffs"] = clock.Playoffs,
            ["p_state"] = state,
            ["p_ends_at"] = clock.EndsAt is { } e ? DateTime.SpecifyKind(e, DateTimeKind.Utc) : null,
            ["p_reported_at"] = DateTime.SpecifyKind(clock.At, DateTimeKind.Utc),
            ["p_round_started_at"] = clock.RoundStartedAt is { } s ? DateTime.SpecifyKind(s, DateTimeKind.Utc) : null,
            ["p_matches_remaining"] = clock.MatchesRemaining,
        }, ct);
        return (result?["closed_events"]?.GetValue<int>() ?? 0) > 0;
    }

    /// <summary>Upload a registered file (write-once: never overwrites). False: something is already stored at that path.</summary>
    public async Task<bool> UploadStreamAsync(string accessToken, string path, byte[] bytes, CancellationToken ct = default)
    {
        using var request = Request(HttpMethod.Post, $"/storage/v1/object/{StreamBucket}/{path}", accessToken);
        request.Headers.Add("x-upsert", "false");
        request.Content = new ByteArrayContent(bytes);
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        using var response = await http.SendAsync(request, ct);
        if (response.StatusCode == HttpStatusCode.Conflict) return false;
        if (!response.IsSuccessStatusCode)
        {
            // Storage answers a duplicate as 400 with {"statusCode":"409","error":"Duplicate"} on some versions
            var body = await response.Content.ReadAsStringAsync(ct);
            JsonNode? error = null;
            try { error = JsonNode.Parse(body); } catch (JsonException) { }
            if (error?["statusCode"]?.ToString() == "409" || error?["error"]?.ToString() == "Duplicate") return false;
            throw new LedgerApiException(response.StatusCode, error?["statusCode"]?.ToString(),
                error?["message"]?.ToString() ?? $"HTTP {(int)response.StatusCode}");
        }
        return true;
    }

    /// <summary>confirm_game_stream: confirmed | missing | size_mismatch | expired.</summary>
    public async Task<string> ConfirmStreamAsync(string accessToken, long streamId, string sha256, CancellationToken ct = default)
    {
        var result = await RpcAsync(accessToken, "confirm_game_stream", new JsonObject { ["p_stream_id"] = streamId, ["p_sha256"] = sha256 }, ct);
        return result?["status"]?.GetValue<string>() ?? throw new InvalidOperationException("confirm_game_stream returned nothing.");
    }

    /// <summary>Report up to 500 files this computer holds; answers the streams the server knows among them.</summary>
    public async Task<IReadOnlyList<ServerStream>> ReportHoldingsAsync(string accessToken, IReadOnlyList<StreamHolding> items, CancellationToken ct = default)
    {
        var array = new JsonArray();
        foreach (var h in items)
            array.Add(new JsonObject { ["recording_id"] = h.RecordingId, ["format_version"] = h.FormatVersion, ["sha256"] = h.Sha256 });
        var result = await RpcAsync(accessToken, "report_game_stream_holdings", new JsonObject { ["p_items"] = array }, ct);
        return (result as JsonArray ?? []).Select(n => new ServerStream(
            Guid.Parse(n!["recording_id"]!.GetValue<string>()), n["format_version"]!.GetValue<int>(),
            n["state"]!.GetValue<string>(), n["same"]?.GetValue<bool>() ?? false)).ToList();
    }

    /// <summary>
    /// apply_rederived_match: a record read again from its recording (<paramref name="version"/> = the reader that made it).
    /// Status: applied | current | pending | deleted | dismissed | unknown | skipped (with a reason: live, unfinished, pod).
    /// </summary>
    public async Task<(string Status, string? Reason)> ApplyRederivedAsync(string accessToken, string recordJson, int version, CancellationToken ct = default)
    {
        var result = await RpcAsync(accessToken, "apply_rederived_match",
            new JsonObject { ["p_record"] = JsonNode.Parse(recordJson), ["p_version"] = version }, ct);
        return (result?["status"]?.GetValue<string>() ?? throw new InvalidOperationException("apply_rederived_match returned nothing."),
            result["reason"]?.GetValue<string>());
    }

    private async Task<JsonNode?> RpcAsync(string accessToken, string function, JsonObject args, CancellationToken ct)
    {
        using var request = Request(HttpMethod.Post, $"/rest/v1/rpc/{function}", accessToken);
        request.Content = new StringContent(args.ToJsonString(), Encoding.UTF8, "application/json");
        using var response = await http.SendAsync(request, ct);
        return await ReadAsync(response, ct);
    }

    private HttpRequestMessage Request(HttpMethod method, string path, string accessToken)
    {
        var request = new HttpRequestMessage(method, options.SupabaseUrl + path);
        request.Headers.Add("apikey", options.PublishableKey);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        return request;
    }

    private static async Task<JsonNode?> ReadAsync(HttpResponseMessage response, CancellationToken ct)
    {
        var body = await response.Content.ReadAsStringAsync(ct);
        if (!response.IsSuccessStatusCode)
        {
            string? code = null, message = null;
            try
            {
                var error = JsonNode.Parse(body);
                code = error?["code"]?.GetValue<string>();
                message = error?["message"]?.GetValue<string>();
            }
            catch (JsonException) { }
            throw new LedgerApiException(response.StatusCode, code, message ?? $"HTTP {(int)response.StatusCode}");
        }
        return string.IsNullOrWhiteSpace(body) ? null : JsonNode.Parse(body);
    }
}
