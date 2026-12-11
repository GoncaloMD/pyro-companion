using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Companion.Core.Cards;

/// <summary>How a card is looked up: by name (Arena, game logs) or by Scryfall's <c>mtgo_id</c> (MTGO deck files).</summary>
public readonly record struct CardKey(string? Name, int? MtgoId)
{
    /// <summary>The cache key: <c>mtgo:&lt;id&gt;</c>, else <c>name:&lt;front face, lowercase&gt;</c>.</summary>
    public string Key => MtgoId is { } id ? $"mtgo:{id}" : $"name:{FrontFace(Name!).ToLowerInvariant()}";

    /// <summary>"A // B" → "A": Scryfall's collection matches multi-faced cards by their front face.</summary>
    public static string FrontFace(string name)
    {
        var at = name.IndexOf(" // ", StringComparison.Ordinal);
        return (at > 0 ? name[..at] : name).Trim();
    }
}

/// <summary>
/// A card as Scryfall describes it, reduced to what the companion needs. Colours are WUBRG letters. The type line and
/// mana value go into the record's cards, so the ledger can group a committed list (masterplan E1).
/// </summary>
public sealed record ResolvedCard(
    string Name, string? OracleId, string Colors, string ColorIdentity, string? Layout, bool IsLand,
    string? TypeLine = null, double? Cmc = null);

/// <summary>A card lookup service (Scryfall; a fake in tests).</summary>
public interface ICardLookup
{
    /// <summary>Looks the keys up; keys Scryfall doesn't know are simply missing from the answer.</summary>
    Task<IReadOnlyDictionary<string, ResolvedCard>> LookupAsync(IReadOnlyList<CardKey> keys, CancellationToken ct = default);
}

/// <summary>Scryfall can't be reached (offline, rate-limited, down): enrichment is skipped for now, never fatal.</summary>
public sealed class CardLookupUnavailableException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>
/// Scryfall's <c>POST /cards/collection</c> (architecture §9): up to 75 identifiers per request, requests spaced
/// out (Scryfall asks for 50–100 ms between calls), a generic User-Agent (the shared HttpClient's).
/// </summary>
public sealed class ScryfallClient(HttpClient http, string baseUrl = ScryfallClient.DefaultBaseUrl, TimeSpan? spacing = null) : ICardLookup
{
    public const string DefaultBaseUrl = "https://api.scryfall.com";
    public const int BatchSize = 75;
    private readonly TimeSpan _spacing = spacing ?? TimeSpan.FromMilliseconds(100);

    public async Task<IReadOnlyDictionary<string, ResolvedCard>> LookupAsync(IReadOnlyList<CardKey> keys, CancellationToken ct = default)
    {
        var found = new Dictionary<string, ResolvedCard>();
        var batches = keys.DistinctBy(k => k.Key).Chunk(BatchSize).ToList();
        for (var i = 0; i < batches.Count; i++)
        {
            if (i > 0) await Task.Delay(_spacing, ct);
            var cards = await PostAsync(batches[i], ct);
            Match(batches[i], cards, found);
        }
        return found;
    }

    private async Task<JsonArray> PostAsync(CardKey[] batch, CancellationToken ct)
    {
        var identifiers = new JsonArray();
        foreach (var k in batch)
            identifiers.Add(k.MtgoId is { } id ? new JsonObject { ["mtgo_id"] = id } : new JsonObject { ["name"] = CardKey.FrontFace(k.Name!) });

        for (var attempt = 0; ; attempt++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl.TrimEnd('/')}/cards/collection")
            {
                Content = JsonContent.Create(new JsonObject { ["identifiers"] = identifiers.DeepClone() }),
            };
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            HttpResponseMessage response;
            try { response = await http.SendAsync(request, ct); }
            catch (Exception e) when (e is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
            {
                throw new CardLookupUnavailableException("Scryfall can't be reached.", e);
            }
            using (response)
            {
                // Too many requests: one polite retry after a second, then give up for this pass
                if (response.StatusCode == HttpStatusCode.TooManyRequests && attempt == 0)
                {
                    await Task.Delay(TimeSpan.FromSeconds(1), ct);
                    continue;
                }
                if (!response.IsSuccessStatusCode)
                    throw new CardLookupUnavailableException($"Scryfall answered {(int)response.StatusCode}.");
                var body = await response.Content.ReadFromJsonAsync<JsonObject>(ct);
                return body?["data"] as JsonArray ?? [];
            }
        }
    }

    /// <summary>Pairs each returned card with the key that asked for it (the answer drops unknown cards, so order can't be trusted).</summary>
    private static void Match(CardKey[] batch, JsonArray cards, Dictionary<string, ResolvedCard> found)
    {
        var byMtgo = new Dictionary<int, ResolvedCard>();
        var byName = new Dictionary<string, ResolvedCard>(StringComparer.OrdinalIgnoreCase);
        foreach (var node in cards)
        {
            if (node is not JsonObject card || Read(card) is not { } resolved) continue;
            if (card["mtgo_id"]?.GetValueKind() == JsonValueKind.Number) byMtgo.TryAdd(card["mtgo_id"]!.GetValue<int>(), resolved);
            byName.TryAdd(resolved.Name, resolved);
            byName.TryAdd(CardKey.FrontFace(resolved.Name), resolved);
        }
        foreach (var k in batch)
        {
            var hit = k.MtgoId is { } id
                ? byMtgo.GetValueOrDefault(id)
                : byName.GetValueOrDefault(k.Name!) ?? byName.GetValueOrDefault(CardKey.FrontFace(k.Name!));
            if (hit is not null) found[k.Key] = hit;
        }
    }

    internal static ResolvedCard? Read(JsonObject card)
    {
        if (card["name"]?.GetValue<string>() is not { } name) return null;
        var faces = card["card_faces"] as JsonArray;
        var front = faces?.FirstOrDefault() as JsonObject;
        // Reversible cards keep the oracle id (and type line) on their faces only
        var oracleId = card["oracle_id"]?.GetValue<string>() ?? front?["oracle_id"]?.GetValue<string>();
        var typeLine = front?["type_line"]?.GetValue<string>() ?? card["type_line"]?.GetValue<string>() ?? "";
        // The whole card's type line as the ledger stores it ("A // B" for multi-faced; reversible cards have it per face)
        var fullType = card["type_line"]?.GetValue<string>()
            ?? (faces is null ? null : string.Join(" // ", faces.OfType<JsonObject>().Select(f => f["type_line"]?.GetValue<string>()).OfType<string>()));
        var cmc = card["cmc"]?.GetValueKind() == JsonValueKind.Number ? card["cmc"]!.GetValue<double>()
            : front?["cmc"]?.GetValueKind() == JsonValueKind.Number ? front["cmc"]!.GetValue<double>() : (double?)null;
        // Multi-faced cards carry their colours per face
        var colors = card["colors"] is JsonArray c ? Letters(c)
            : Letters(faces?.OfType<JsonObject>().SelectMany(f => f["colors"] as JsonArray ?? []) ?? []);
        return new ResolvedCard(
            name, oracleId, colors, Letters(card["color_identity"] as JsonArray ?? []),
            card["layout"]?.GetValue<string>(),
            // The front face decides: an MDFC with a spell front and a land back isn't a land
            typeLine.Split(" // ")[0].Contains("Land", StringComparison.Ordinal),
            string.IsNullOrEmpty(fullType) ? null : fullType, cmc);
    }

    /// <summary>["G","W"] → "WG" (WUBRG order).</summary>
    internal static string Letters(IEnumerable<JsonNode?> colors)
    {
        var set = colors.Select(x => x?.GetValue<string>()).ToHashSet();
        return string.Concat("WUBRG".Where(l => set.Contains(l.ToString())));
    }
}
