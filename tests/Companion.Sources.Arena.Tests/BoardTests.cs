using System.Text.Json;
using Companion.Contracts;
using Xunit.Abstractions;

namespace Companion.Sources.Arena.Tests;

/// <summary>
/// Game log v2 (ledger docs/game-replay-viewer-proposal.md §2–3): the board at each turn's start and each action's
/// change, from hand-made GRE messages and, on this machine, the real Player.log.
/// </summary>
public class BoardTests(ITestOutputHelper output)
{
    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
    };

    private static string Json<T>(T value) => JsonSerializer.Serialize(value, Options);

    private static GameLog Build(params string[] states)
    {
        var b = new GameLogBuilder();
        foreach (var s in states) b.Accept(JsonDocument.Parse(s).RootElement, mySeat: 2);
        return b.Build(id => new CardRef($"card {id}", 1, id, null, null))!;
    }

    // Zones: 28 battlefield, 27 stack, 31/35 hands (opp / me), 32/36 libraries, 33/37 graveyards. I am seat 2.
    private const string Deal = """
        { "gameStateId": 1, "type": "GameStateType_Full",
          "players": [ { "systemSeatNumber": 1, "lifeTotal": 20 }, { "systemSeatNumber": 2, "lifeTotal": 20 } ],
          "zones": [ { "zoneId": 28, "type": "ZoneType_Battlefield", "objectInstanceIds": [] },
                     { "zoneId": 27, "type": "ZoneType_Stack", "objectInstanceIds": [] },
                     { "zoneId": 29, "type": "ZoneType_Exile", "objectInstanceIds": [] },
                     { "zoneId": 30, "type": "ZoneType_Limbo", "objectInstanceIds": [] },
                     { "zoneId": 31, "type": "ZoneType_Hand", "ownerSeatId": 1, "objectInstanceIds": [200, 201] },
                     { "zoneId": 32, "type": "ZoneType_Library", "ownerSeatId": 1, "objectInstanceIds": [210, 211, 212] },
                     { "zoneId": 33, "type": "ZoneType_Graveyard", "ownerSeatId": 1, "objectInstanceIds": [] },
                     { "zoneId": 35, "type": "ZoneType_Hand", "ownerSeatId": 2, "objectInstanceIds": [100, 101, 102] },
                     { "zoneId": 36, "type": "ZoneType_Library", "ownerSeatId": 2, "objectInstanceIds": [110, 111] },
                     { "zoneId": 37, "type": "ZoneType_Graveyard", "ownerSeatId": 2, "objectInstanceIds": [] } ],
          "gameObjects": [
            { "instanceId": 100, "grpId": 7001, "type": "GameObjectType_Card", "ownerSeatId": 2, "controllerSeatId": 2, "visibility": "Visibility_Private", "cardTypes": ["CardType_Land"] },
            { "instanceId": 101, "grpId": 7002, "type": "GameObjectType_Card", "ownerSeatId": 2, "controllerSeatId": 2, "visibility": "Visibility_Private", "cardTypes": ["CardType_Creature"], "power": { "value": 2 }, "toughness": { "value": 2 } },
            { "instanceId": 102, "grpId": 7003, "type": "GameObjectType_Card", "ownerSeatId": 2, "controllerSeatId": 2, "visibility": "Visibility_Private", "cardTypes": ["CardType_Instant"] },
            { "instanceId": 200, "grpId": 9001, "type": "GameObjectType_Card", "ownerSeatId": 1, "controllerSeatId": 1, "visibility": "Visibility_Private" },
            { "instanceId": 201, "grpId": 9002, "type": "GameObjectType_Card", "ownerSeatId": 1, "controllerSeatId": 1, "visibility": "Visibility_Private" } ] }
        """;

    // Turn 1 (the opponent's): they draw (hidden), then play a land (now public, a new instance id)
    private const string Turn1 = """
        { "gameStateId": 2, "turnInfo": { "turnNumber": 1, "activePlayer": 1 },
          "zones": [ { "zoneId": 31, "type": "ZoneType_Hand", "ownerSeatId": 1, "objectInstanceIds": [201, 213] },
                     { "zoneId": 32, "type": "ZoneType_Library", "ownerSeatId": 1, "objectInstanceIds": [211, 212] },
                     { "zoneId": 28, "type": "ZoneType_Battlefield", "objectInstanceIds": [220] },
                     { "zoneId": 30, "type": "ZoneType_Limbo", "objectInstanceIds": [200] } ],
          "gameObjects": [ { "instanceId": 213, "grpId": 9003, "type": "GameObjectType_Card", "ownerSeatId": 1, "controllerSeatId": 1, "visibility": "Visibility_Private" },
                           { "instanceId": 220, "grpId": 9001, "type": "GameObjectType_Card", "ownerSeatId": 1, "controllerSeatId": 1, "visibility": "Visibility_Public", "cardTypes": ["CardType_Land"] } ],
          "annotations": [
            { "type": ["AnnotationType_NewTurnStarted"], "affectedIds": [1] },
            { "type": ["AnnotationType_ObjectIdChanged"], "affectedIds": [210], "details": [ { "key": "orig_id", "valueInt32": [210] }, { "key": "new_id", "valueInt32": [213] } ] },
            { "type": ["AnnotationType_ZoneTransfer"], "affectedIds": [213], "details": [ { "key": "category", "valueString": ["Draw"] } ] },
            { "type": ["AnnotationType_ObjectIdChanged"], "affectedIds": [200], "details": [ { "key": "orig_id", "valueInt32": [200] }, { "key": "new_id", "valueInt32": [220] } ] },
            { "type": ["AnnotationType_ZoneTransfer"], "affectedIds": [220], "details": [ { "key": "category", "valueString": ["PlayLand"] } ] } ] }
        """;

    // Turn 2 (mine): I draw, play a land, tap it (no event of its own), cast a creature (stack, then battlefield)
    private const string Turn2 = """
        { "gameStateId": 3, "turnInfo": { "turnNumber": 2, "activePlayer": 2 },
          "zones": [ { "zoneId": 35, "type": "ZoneType_Hand", "ownerSeatId": 2, "objectInstanceIds": [101, 102, 120] },
                     { "zoneId": 36, "type": "ZoneType_Library", "ownerSeatId": 2, "objectInstanceIds": [111] },
                     { "zoneId": 28, "type": "ZoneType_Battlefield", "objectInstanceIds": [220, 130] } ],
          "gameObjects": [ { "instanceId": 120, "grpId": 7004, "type": "GameObjectType_Card", "ownerSeatId": 2, "controllerSeatId": 2, "visibility": "Visibility_Private" },
                           { "instanceId": 130, "grpId": 7001, "type": "GameObjectType_Card", "ownerSeatId": 2, "controllerSeatId": 2, "visibility": "Visibility_Public", "cardTypes": ["CardType_Land"] } ],
          "annotations": [
            { "type": ["AnnotationType_NewTurnStarted"], "affectedIds": [2] },
            { "type": ["AnnotationType_ObjectIdChanged"], "affectedIds": [110], "details": [ { "key": "orig_id", "valueInt32": [110] }, { "key": "new_id", "valueInt32": [120] } ] },
            { "type": ["AnnotationType_ZoneTransfer"], "affectedIds": [120], "details": [ { "key": "category", "valueString": ["Draw"] } ] },
            { "type": ["AnnotationType_ObjectIdChanged"], "affectedIds": [100], "details": [ { "key": "orig_id", "valueInt32": [100] }, { "key": "new_id", "valueInt32": [130] } ] },
            { "type": ["AnnotationType_ZoneTransfer"], "affectedIds": [130], "details": [ { "key": "category", "valueString": ["PlayLand"] } ] } ] }
        """;

    private const string TapLand = """
        { "gameStateId": 4,
          "gameObjects": [ { "instanceId": 130, "grpId": 7001, "type": "GameObjectType_Card", "ownerSeatId": 2, "controllerSeatId": 2, "visibility": "Visibility_Public", "cardTypes": ["CardType_Land"], "isTapped": true } ] }
        """;

    private const string Cast = """
        { "gameStateId": 5,
          "zones": [ { "zoneId": 35, "type": "ZoneType_Hand", "ownerSeatId": 2, "objectInstanceIds": [102, 120] },
                     { "zoneId": 27, "type": "ZoneType_Stack", "objectInstanceIds": [140, 141] } ],
          "gameObjects": [ { "instanceId": 140, "grpId": 7002, "type": "GameObjectType_Card", "ownerSeatId": 2, "controllerSeatId": 2, "visibility": "Visibility_Public", "cardTypes": ["CardType_Creature"], "power": { "value": 2 }, "toughness": { "value": 2 } },
                           { "instanceId": 141, "grpId": 5555, "type": "GameObjectType_Ability", "ownerSeatId": 2, "controllerSeatId": 2, "visibility": "Visibility_Public" } ],
          "annotations": [
            { "type": ["AnnotationType_ObjectIdChanged"], "affectedIds": [101], "details": [ { "key": "orig_id", "valueInt32": [101] }, { "key": "new_id", "valueInt32": [140] } ] },
            { "type": ["AnnotationType_ZoneTransfer"], "affectedIds": [140], "details": [ { "key": "category", "valueString": ["CastSpell"] } ] } ] }
        """;

    // It resolves; then it gets a +1/+1 counter, the opponent loses 3 life, and an aura of theirs is attached to it
    private const string Resolve = """
        { "gameStateId": 6,
          "zones": [ { "zoneId": 27, "type": "ZoneType_Stack", "objectInstanceIds": [] },
                     { "zoneId": 28, "type": "ZoneType_Battlefield", "objectInstanceIds": [220, 130, 140] } ],
          "gameObjects": [ { "instanceId": 140, "grpId": 7002, "type": "GameObjectType_Card", "ownerSeatId": 2, "controllerSeatId": 2, "visibility": "Visibility_Public", "cardTypes": ["CardType_Creature"], "power": { "value": 2 }, "toughness": { "value": 2 } } ],
          "annotations": [ { "type": ["AnnotationType_ZoneTransfer"], "affectedIds": [140], "details": [ { "key": "category", "valueString": ["Resolve"] } ] } ] }
        """;

    private const string Grow = """
        { "gameStateId": 7,
          "players": [ { "systemSeatNumber": 1, "lifeTotal": 17 } ],
          "gameObjects": [ { "instanceId": 140, "grpId": 7002, "type": "GameObjectType_Card", "ownerSeatId": 2, "controllerSeatId": 2, "visibility": "Visibility_Public", "cardTypes": ["CardType_Creature"], "power": { "value": 3 }, "toughness": { "value": 3 } } ],
          "persistentAnnotations": [ { "id": 50, "affectorId": 4002, "affectedIds": [140], "type": ["AnnotationType_Counter"], "details": [ { "key": "count", "valueInt32": [1] }, { "key": "counter_type", "valueInt32": [1] } ] } ],
          "annotations": [ { "type": ["AnnotationType_ModifiedLife"], "affectedIds": [1], "details": [ { "key": "life", "valueInt32": [-3] } ] } ] }
        """;

    // Turn 3 (theirs): they untap nothing, I'm at 20; my creature dies (battlefield → graveyard, a new id)
    private const string Turn3 = """
        { "gameStateId": 8, "turnInfo": { "turnNumber": 3, "activePlayer": 1 },
          "zones": [ { "zoneId": 28, "type": "ZoneType_Battlefield", "objectInstanceIds": [220, 130] },
                     { "zoneId": 37, "type": "ZoneType_Graveyard", "ownerSeatId": 2, "objectInstanceIds": [150] },
                     { "zoneId": 30, "type": "ZoneType_Limbo", "objectInstanceIds": [200, 140] } ],
          "gameObjects": [ { "instanceId": 150, "grpId": 7002, "type": "GameObjectType_Card", "ownerSeatId": 2, "controllerSeatId": 2, "visibility": "Visibility_Public", "cardTypes": ["CardType_Creature"] } ],
          "diffDeletedPersistentAnnotationIds": [50],
          "annotations": [
            { "type": ["AnnotationType_NewTurnStarted"], "affectedIds": [1] },
            { "type": ["AnnotationType_ObjectIdChanged"], "affectedIds": [140], "details": [ { "key": "orig_id", "valueInt32": [140] }, { "key": "new_id", "valueInt32": [150] } ] },
            { "type": ["AnnotationType_ZoneTransfer"], "affectedIds": [150], "details": [ { "key": "category", "valueString": ["SBA_Damage"] } ] } ] }
        """;

    private static readonly string[] Game = [Deal, Turn1, Turn2, TapLand, Cast, Resolve, Grow, Turn3];

    [Fact]
    public void Writes_version_2_with_a_snapshot_per_turn()
    {
        var log = Build(Game);
        Assert.Equal(2, log.Version);
        Assert.Equal([1, 2, 3], log.Turns!.Select(t => t.T));
        Assert.Equal(["opp", "me", "opp"], log.Turns!.Select(t => t.Active));

        var t1 = log.Turns![0].Start;            // the opening: my hand named, theirs a count
        Assert.Equal(3, t1.Me.Hand!.Count);
        Assert.Null(t1.Opp.Hand);
        Assert.Equal((2, 2, 3), (t1.Opp.HandN!.Value, t1.Me.LibraryN, t1.Opp.LibraryN));
        Assert.Empty(t1.Me.Battlefield);
        Assert.Equal(new BoardLife(20, 20), t1.Life);
        Assert.Equal([7001, 7002, 7003], t1.Me.Hand!.Select(o => ArenaId(log, o)));
    }

    // Arena deals and starts turn 1 in one message (I'm on the play); I keep 3 of 4 after a mulligan, then play a land
    private static readonly string DealAndTurn1 = Deal
        .Replace("\"type\": \"GameStateType_Full\",", "\"type\": \"GameStateType_Full\", \"turnInfo\": { \"turnNumber\": 1, \"activePlayer\": 2 }, \"annotations\": [ { \"type\": [\"AnnotationType_NewTurnStarted\"], \"affectedIds\": [2] } ],")
        .Replace("[100, 101, 102]", "[100, 101, 102, 103]")
        .Replace("\"gameObjects\": [", "\"gameObjects\": [ { \"instanceId\": 103, \"grpId\": 7005, \"type\": \"GameObjectType_Card\", \"ownerSeatId\": 2, \"controllerSeatId\": 2, \"visibility\": \"Visibility_Private\" },");

    private const string Bottom = """
        { "gameStateId": 2,
          "zones": [ { "zoneId": 35, "type": "ZoneType_Hand", "ownerSeatId": 2, "objectInstanceIds": [100, 101, 102] },
                     { "zoneId": 36, "type": "ZoneType_Library", "ownerSeatId": 2, "objectInstanceIds": [110, 111, 160] } ],
          "gameObjects": [ { "instanceId": 160, "grpId": 7005, "type": "GameObjectType_Card", "ownerSeatId": 2, "controllerSeatId": 2, "visibility": "Visibility_Private" } ],
          "annotations": [
            { "type": ["AnnotationType_ObjectIdChanged"], "affectedIds": [103], "details": [ { "key": "orig_id", "valueInt32": [103] }, { "key": "new_id", "valueInt32": [160] } ] },
            { "type": ["AnnotationType_ZoneTransfer"], "affectedIds": [160], "details": [ { "key": "zone_src", "valueInt32": [35] }, { "key": "zone_dest", "valueInt32": [36] }, { "key": "category", "valueString": ["Put"] } ] } ] }
        """;

    private const string FirstLand = """
        { "gameStateId": 3,
          "zones": [ { "zoneId": 35, "type": "ZoneType_Hand", "ownerSeatId": 2, "objectInstanceIds": [101, 102] },
                     { "zoneId": 28, "type": "ZoneType_Battlefield", "objectInstanceIds": [130] } ],
          "gameObjects": [ { "instanceId": 130, "grpId": 7001, "type": "GameObjectType_Card", "ownerSeatId": 2, "controllerSeatId": 2, "visibility": "Visibility_Public", "cardTypes": ["CardType_Land"] } ],
          "annotations": [
            { "type": ["AnnotationType_ObjectIdChanged"], "affectedIds": [100], "details": [ { "key": "orig_id", "valueInt32": [100] }, { "key": "new_id", "valueInt32": [130] } ] },
            { "type": ["AnnotationType_ZoneTransfer"], "affectedIds": [130], "details": [ { "key": "zone_src", "valueInt32": [35] }, { "key": "zone_dest", "valueInt32": [28] }, { "key": "category", "valueString": ["PlayLand"] } ] } ] }
        """;

    [Fact]
    public void A_mulligans_bottoming_is_turn_0_and_turn_1_starts_with_the_kept_hand()
    {
        var log = Build(DealAndTurn1, Bottom, FirstLand);
        Assert.Null(BoardRecorder.Check(log));
        Assert.Equal([0, 1], log.Turns!.Select(t => t.T));
        Assert.Equal(4, log.Turns![0].Start.Me.Hand!.Count);
        var bottom = Assert.Single(log.Events, e => e.T == 0);
        Assert.Contains(bottom.Change!, d => d.From == "hand" && d.To == "library");
        Assert.Equal([7001, 7002, 7003], log.Turns![1].Start.Me.Hand!.Select(o => ArenaId(log, o)));
        Assert.Equal([7001, 7002, 7003], log.OpeningHand!.Select(c => log.Cards[c].ArenaId));
        Assert.Equal(["turn", "land"], log.Events.Where(e => e.T == 1).Select(e => e.K));
    }

    // My library's top card (111) shown to me only, then scried to the bottom / surveilled into the graveyard
    private const string Look = """
        { "gameStateId": 20,
          "gameObjects": [ { "instanceId": 111, "grpId": 7006, "type": "GameObjectType_Card", "zoneId": 36, "ownerSeatId": 2, "controllerSeatId": 2, "visibility": "Visibility_Private", "viewers": [2] } ] }
        """;

    private const string ScryBottom = """
        { "gameStateId": 21,
          "annotations": [ { "type": ["AnnotationType_Scry"], "affectorId": 300, "affectedIds": [111], "details": [ { "key": "topIds" }, { "key": "bottomIds", "valueInt32": [111] } ] } ] }
        """;

    private const string SurveilToGraveyard = """
        { "gameStateId": 21,
          "zones": [ { "zoneId": 36, "type": "ZoneType_Library", "ownerSeatId": 2, "objectInstanceIds": [] },
                     { "zoneId": 37, "type": "ZoneType_Graveyard", "ownerSeatId": 2, "objectInstanceIds": [170] } ],
          "gameObjects": [ { "instanceId": 170, "grpId": 7006, "type": "GameObjectType_Card", "zoneId": 37, "ownerSeatId": 2, "controllerSeatId": 2, "visibility": "Visibility_Public" } ],
          "annotations": [
            { "type": ["AnnotationType_ObjectIdChanged"], "affectedIds": [111], "details": [ { "key": "orig_id", "valueInt32": [111] }, { "key": "new_id", "valueInt32": [170] } ] },
            { "type": ["AnnotationType_ZoneTransfer"], "affectedIds": [170], "details": [ { "key": "zone_src", "valueInt32": [36] }, { "key": "zone_dest", "valueInt32": [37] }, { "key": "category", "valueString": ["Surveil"] } ] } ] }
        """;

    // A card of my hand put on top of my library: I knew it already, it's no look
    private const string HandToTop = """
        { "gameStateId": 22,
          "zones": [ { "zoneId": 35, "type": "ZoneType_Hand", "ownerSeatId": 2, "objectInstanceIds": [101, 120] },
                     { "zoneId": 36, "type": "ZoneType_Library", "ownerSeatId": 2, "objectInstanceIds": [171, 111] } ],
          "gameObjects": [ { "instanceId": 171, "grpId": 7003, "type": "GameObjectType_Card", "zoneId": 36, "ownerSeatId": 2, "controllerSeatId": 2, "visibility": "Visibility_Private", "viewers": [2] } ],
          "annotations": [
            { "type": ["AnnotationType_ObjectIdChanged"], "affectedIds": [102], "details": [ { "key": "orig_id", "valueInt32": [102] }, { "key": "new_id", "valueInt32": [171] } ] },
            { "type": ["AnnotationType_ZoneTransfer"], "affectedIds": [171], "details": [ { "key": "zone_src", "valueInt32": [35] }, { "key": "zone_dest", "valueInt32": [36] }, { "key": "category", "valueString": ["Put"] } ] } ] }
        """;

    private static List<int?> Arena(GameLog log, IReadOnlyList<int>? cards) => [.. (cards ?? []).Select(c => log.Cards[c].ArenaId)];

    [Fact]
    public void A_scry_tells_what_I_saw_and_where_it_went()
    {
        var log = Build(Deal, Turn1, Turn2, Look, ScryBottom);
        var look = Assert.Single(log.Events, e => e.K == "look");
        Assert.Equal(("me", 2, 1), (look.P, look.T, look.N));
        Assert.Equal([7006], Arena(log, look.Seen));
        Assert.Equal([7006], Arena(log, look.Bottom));
        Assert.Null(look.Top);
        Assert.Null(look.Change);
        Assert.Null(BoardRecorder.Check(log));
        Assert.Contains("\"k\":\"look\",\"n\":1,\"seen\":[", Json(look));
    }

    [Fact]
    public void A_surveil_tells_what_went_to_the_graveyard()
    {
        var log = Build(Deal, Turn1, Turn2, Look, SurveilToGraveyard);
        var look = Assert.Single(log.Events, e => e.K == "look");
        Assert.Equal([7006], Arena(log, look.Gy));
        Assert.Equal("look", log.Events[log.Events.ToList().FindIndex(e => e.K == "move" && e.T == 2) - 1].K);   // told before the move
    }

    [Fact]
    public void A_card_I_put_back_from_my_hand_is_no_look()
    {
        var log = Build(Deal, Turn1, Turn2, HandToTop);
        Assert.DoesNotContain(log.Events, e => e.K == "look");
    }

    // On my turn 2: I cast an instant (102 → 160) at the opponent's land and mine, and at the opponent
    private const string CastWithTargets = """
        { "gameStateId": 30,
          "zones": [ { "zoneId": 35, "type": "ZoneType_Hand", "ownerSeatId": 2, "objectInstanceIds": [101, 120] },
                     { "zoneId": 27, "type": "ZoneType_Stack", "objectInstanceIds": [160] } ],
          "gameObjects": [ { "instanceId": 160, "grpId": 7003, "type": "GameObjectType_Card", "zoneId": 27, "ownerSeatId": 2, "controllerSeatId": 2, "visibility": "Visibility_Public", "cardTypes": ["CardType_Instant"] } ],
          "persistentAnnotations": [
            { "id": 70, "affectorId": 160, "affectedIds": [220, 130], "type": ["AnnotationType_TargetSpec"], "details": [ { "key": "index", "valueInt32": [1] } ] },
            { "id": 71, "affectorId": 160, "affectedIds": [1], "type": ["AnnotationType_TargetSpec"], "details": [ { "key": "index", "valueInt32": [2] } ] } ],
          "annotations": [
            { "type": ["AnnotationType_ObjectIdChanged"], "affectedIds": [102], "details": [ { "key": "orig_id", "valueInt32": [102] }, { "key": "new_id", "valueInt32": [160] } ] },
            { "type": ["AnnotationType_ZoneTransfer"], "affectedIds": [160], "details": [ { "key": "zone_src", "valueInt32": [35] }, { "key": "zone_dest", "valueInt32": [27] }, { "key": "category", "valueString": ["CastSpell"] } ] } ] }
        """;

    // My land's ability goes on the stack, targeting the spell; a mana ability (never on the stack) isn't told
    private const string AbilityAtSpell = """
        { "gameStateId": 31,
          "zones": [ { "zoneId": 27, "type": "ZoneType_Stack", "objectInstanceIds": [160, 161] } ],
          "gameObjects": [ { "instanceId": 161, "grpId": 5556, "type": "GameObjectType_Ability", "zoneId": 27, "ownerSeatId": 2, "controllerSeatId": 2, "parentId": 130, "visibility": "Visibility_Public" },
                           { "instanceId": 162, "grpId": 1002, "type": "GameObjectType_Ability", "zoneId": 30, "ownerSeatId": 2, "controllerSeatId": 2, "parentId": 130, "visibility": "Visibility_Public" } ],
          "persistentAnnotations": [ { "id": 72, "affectorId": 161, "affectedIds": [160], "type": ["AnnotationType_TargetSpec"], "details": [ { "key": "index", "valueInt32": [1] } ] } ] }
        """;

    // The instant is copied (Arena's "Copy" zone transfer): a new object on the stack, with the same target
    private const string CopyIt = """
        { "gameStateId": 32,
          "zones": [ { "zoneId": 27, "type": "ZoneType_Stack", "objectInstanceIds": [160, 161, 163] } ],
          "gameObjects": [ { "instanceId": 163, "grpId": 7003, "type": "GameObjectType_Card", "zoneId": 27, "ownerSeatId": 2, "controllerSeatId": 2, "visibility": "Visibility_Public", "isCopy": true } ],
          "persistentAnnotations": [ { "id": 73, "affectorId": 163, "affectedIds": [220], "type": ["AnnotationType_TargetSpec"], "details": [ { "key": "index", "valueInt32": [1] } ] } ],
          "annotations": [ { "type": ["AnnotationType_ZoneTransfer"], "affectedIds": [163], "details": [ { "key": "zone_dest", "valueInt32": [27] }, { "key": "category", "valueString": ["Copy"] } ] } ] }
        """;

    private static int ObjOf(GameLog log, IEnumerable<GameEvent> events, string kind, int? arenaId) =>
        events.Single(e => e.K == kind && (arenaId is null || ArenaId(log, e.O!.Value) == arenaId)).O!.Value;

    [Fact]
    public void A_spell_and_an_ability_name_their_targets()
    {
        var log = Build(Deal, Turn1, Turn2, CastWithTargets, AbilityAtSpell, CopyIt);
        Assert.Null(BoardRecorder.Check(log));
        var oppLand = ObjOf(log, log.Events, "land", 9001);
        var myLand = ObjOf(log, log.Events, "land", 7001);

        var cast = log.Events.Single(e => e.K == "cast");
        Assert.Equal(7003, ArenaId(log, cast.O!.Value));
        Assert.Equal(oppLand, cast.ToObj);
        Assert.Equal([oppLand, myLand], cast.ToObjs);
        Assert.Equal("opp", cast.Tp);
        Assert.Null(cast.Change?.FirstOrDefault(d => d.O == oppLand));     // its target isn't a change of the cast

        var ability = Assert.Single(log.Events, e => e.K == "ability");     // the mana ability isn't one
        Assert.Equal(("me", myLand, cast.O), (ability.P, ability.O, ability.ToObj));
        Assert.Equal(7001, log.Cards[ability.C!.Value].ArenaId);

        var copy = Assert.Single(log.Events, e => e.K == "copy");
        Assert.NotEqual(cast.O, copy.O);
        Assert.Equal(7003, ArenaId(log, copy.O!.Value));
        Assert.Equal(oppLand, copy.ToObj);
        Assert.Contains("\"to_objs\":[", Json(cast));
    }

    // The land's ability resolves (Arena deletes it from the stack): the opponent's land gets a stun counter
    private const string AbilityResolves = """
        { "gameStateId": 33,
          "zones": [ { "zoneId": 27, "type": "ZoneType_Stack", "objectInstanceIds": [160, 163] } ],
          "diffDeletedInstanceIds": [161],
          "persistentAnnotations": [ { "id": 74, "affectorId": 161, "affectedIds": [220], "type": ["AnnotationType_Counter"], "details": [ { "key": "count", "valueInt32": [1] }, { "key": "counter_type", "valueInt32": [181] } ] } ],
          "annotations": [
            { "type": ["AnnotationType_ResolutionStart"], "affectorId": 161, "affectedIds": [161] },
            { "type": ["AnnotationType_CounterAdded"], "affectorId": 161, "affectedIds": [220] },
            { "type": ["AnnotationType_ResolutionComplete"], "affectorId": 161, "affectedIds": [161] },
            { "type": ["AnnotationType_AbilityInstanceDeleted"], "affectorId": 130, "affectedIds": [161] } ] }
        """;

    [Fact]
    public void An_ability_is_an_object_on_the_stack_until_its_resolve()
    {
        var log = Build(Deal, Turn1, Turn2, CastWithTargets, AbilityAtSpell, CopyIt, AbilityResolves);
        Assert.Null(BoardRecorder.Check(log));
        var myLand = ObjOf(log, log.Events, "land", 7001);
        var cast = log.Events.Single(e => e.K == "cast");

        var ability = Assert.Single(log.Events, e => e.K == "ability");
        Assert.Equal((myLand, cast.O), (ability.O, ability.ToObj));               // o = its source, its target kept
        var ab = log.Objects!.Single(o => o.Id == ability.Ab);
        Assert.Equal((true, "me", 7001), (ab.Ability, ab.Owner, log.Cards[ab.C!.Value].ArenaId));
        Assert.Contains(ability.Change!, d => d is { To: "stack", P: "me" } && d.O == ab.Id);

        var resolve = log.Events.Single(e => e.K == "resolve" && e.O == ab.Id);
        Assert.Equal(("me", 7001), (resolve.P, log.Cards[resolve.C!.Value].ArenaId));
        Assert.Contains(resolve.Change!, d => d is { From: "stack", To: "gone" } && d.O == ab.Id);
        Assert.Contains(resolve.Change!, d => d.Counters is not null);           // what it did
        Assert.Contains("\"ability\":true", Json(ab));
        Assert.Contains("\"ab\":", Json(ability));
        Assert.DoesNotContain(log.Objects!.Where(o => o.Id != ab.Id), o => o.Ability is not null);
    }

    // A prepare card's spell half, prepared for my permanent 130: a copy in exile, and Arena's Designation naming both
    private const string Prepared = """
        { "gameStateId": 40,
          "zones": [ { "zoneId": 29, "type": "ZoneType_Exile", "objectInstanceIds": [180] } ],
          "gameObjects": [ { "instanceId": 180, "grpId": 7010, "type": "GameObjectType_Card", "zoneId": 29, "ownerSeatId": 2, "controllerSeatId": 2, "visibility": "Visibility_Public" } ],
          "persistentAnnotations": [ { "id": 90, "affectorId": 130, "affectedIds": [130], "type": ["AnnotationType_Designation"],
            "details": [ { "key": "PreparedCopyZcid", "valueInt32": [180] }, { "key": "DesignationType", "valueInt32": [24] } ] } ] }
        """;

    [Fact]
    public void A_prepared_spell_names_the_creature_it_was_prepared_for()
    {
        var log = Build(Deal, Turn1, Turn2, Prepared);
        Assert.Null(BoardRecorder.Check(log));
        var host = ObjOf(log, log.Events, "land", 7001);
        var spell = log.Objects!.Single(o => o.C is { } c && log.Cards[c].ArenaId == 7010);
        Assert.Equal(host, spell.PreparedFor);
        Assert.Contains("\"prepared_for\":" + host, Json(spell));
        Assert.DoesNotContain(log.Objects!, o => o != spell && o.PreparedFor is not null);
    }

    [Fact]
    public void Each_turns_start_plus_its_changes_is_the_next_turns_start()
    {
        var log = Build(Game);
        Assert.Null(BoardRecorder.Check(log));
    }

    [Fact]
    public void An_object_keeps_its_id_across_zones_and_its_changes_land_on_its_action()
    {
        var log = Build(Game);
        var cast = log.Events.Single(e => e is { K: "cast" });
        var creature = cast.O!.Value;
        Assert.Equal(7002, ArenaId(log, creature));
        Assert.Contains(cast.Change!, d => d.O == creature && d.From == "hand" && d.To == "stack" && d.P == "me");
        Assert.Equal(creature, log.Events.Single(e => e.K == "resolve").O);
        Assert.Contains(log.Events.Single(e => e.K == "resolve").Change!, d => d.O == creature && d.To == "battlefield" && d.Pt!.SequenceEqual([2, 2]));

        var dies = log.Events.Single(e => e.K == "dies");
        Assert.Equal(creature, dies.O);                                   // a new instance id, the same object
        Assert.Contains(dies.Change!, d => d.O == creature && d.From == "battlefield" && d.To == "graveyard");
        Assert.Equal([creature], log.Turns![2].Start.Me.Battlefield.Where(p => p.Counters is not null).Select(p => p.O));
    }

    [Fact]
    public void A_change_without_an_action_joins_the_last_one()
    {
        var log = Build(Game);
        var land = log.Events.Last(e => e is { K: "land", P: "me" });
        Assert.Contains(land.Change!, d => d.O == land.O && d.To == "battlefield");
        Assert.Contains(land.Change!, d => d.O == land.O && d.Tapped == true);                // the tap had no event

        var life = log.Events.Single(e => e.K == "life");
        Assert.Contains(life.Change!, d => d.Life == new PlayerValue("opp", 17));
        var resolve = log.Events.Single(e => e.K == "resolve");
        Assert.Contains(life.Change!, d => d.O == resolve.O && d.Counters!["+1/+1"] == 1 && d.Pt!.SequenceEqual([3, 3]));
    }

    [Fact]
    public void The_opponents_hidden_cards_stay_off_the_board()
    {
        var log = Build(Game);
        var theirDraw = log.Events.Single(e => e is { K: "draw", P: "opp" });
        Assert.Null(theirDraw.O);
        Assert.Null(theirDraw.C);
        Assert.Contains(theirDraw.Change ?? [], d => d.LibraryN == new PlayerValue("opp", 2));
        Assert.DoesNotContain(log.Cards, c => c.ArenaId is 9002 or 9003);       // still in their hand
        Assert.DoesNotContain(log.Objects!, o => o.Owner == "opp" && o.C is null);

        var myDraw = log.Events.Single(e => e is { K: "draw", P: "me" });
        Assert.Equal(7004, ArenaId(log, myDraw.O!.Value));
        Assert.Contains(myDraw.Change!, d => d.O == myDraw.O && d.From == "library" && d.To == "hand");
    }

    [Fact]
    public void Abilities_on_the_stack_are_not_objects()
    {
        var log = Build(Game);
        Assert.DoesNotContain(log.Cards, c => c.ArenaId == 5555);
    }

    [Theory]
    [InlineData(1, "+1/+1")]
    [InlineData(2, "-1/-1")]
    [InlineData(7, "loyalty")]
    [InlineData(109, "+1/+2")]
    [InlineData(117, "-2/-1")]
    [InlineData(173, "oil")]
    [InlineData(99, "#99")]
    [InlineData(9999, "#9999")]
    public void Counter_kinds_read_as_people_say_them(int kind, string name) => Assert.Equal(name, GameLogBuilder.CounterName(kind));

    [Fact]
    public void The_json_leaves_unset_fields_out()
    {
        var log = Build(Game);
        var json = ContractJson.SerializeOne(new ClientMatchRecord(1, "arena", "arena-log", "t", "M", null, null, EventKind.Ladder, null, null, null,
            DateTimeOffset.UnixEpoch, null, null, [new GameRecord(1, GameResult.Win, null, true, 0, 3, [], null, log)], new OpponentInfo(null, []),
            null, null, null, new Completeness(true, false, true, false, true)));
        Assert.Contains("\"turns\":[{\"t\":1,\"active\":\"opp\",\"start\":{\"life\":{\"me\":20,\"opp\":20},\"stack\":[]", json);
        Assert.DoesNotContain("\"tapped\":null", json);
        Assert.DoesNotContain("\"to_obj\":null", json);
        Assert.Contains("\"library_n\":{\"p\":\"opp\",\"n\":2}", json);
    }

    private static int? ArenaId(GameLog log, int obj) => log.Objects!.Single(o => o.Id == obj).C is { } c ? log.Cards[c].ArenaId : null;

    /// <summary>
    /// This machine's Arena logs, when there are any (aggregates only; nothing committed): every game's turns chain,
    /// every id is known, and the sizes stay inside the budget (~15–30 KB a game, 200 KB a record).
    /// </summary>
    [Fact]
    public void Local_logs_chain_and_fit()
    {
        var dir = ArenaPaths.DefaultLogDirectory();
        var files = new[] { "Player-prev.log", "Player.log" }.Select(f => Path.Combine(dir, f)).Where(File.Exists).ToList();
        if (files.Count == 0) return;
        var result = ArenaLogParser.ParseFiles(files, null, "test", includeOpen: true);
        var games = result.Matches.SelectMany(m => m.Games.Select(g => (m, g))).Where(x => x.g.Log is not null).ToList();
        foreach (var (m, g) in games)
            Assert.True(BoardRecorder.Check(g.Log!) is null, $"{m.ExternalMatchId[..8]} game {g.Number}: {BoardRecorder.Check(g.Log!)}");
        var sizes = games.Select(x => System.Text.Encoding.UTF8.GetByteCount(Json(x.g.Log))).Order().ToList();
        var records = result.Matches.Select(m => System.Text.Encoding.UTF8.GetByteCount(ContractJson.SerializeOne(m))).ToList();
        if (sizes.Count == 0) return;
        output.WriteLine($"games {sizes.Count}, log KB min {sizes[0] / 1024.0:F1} median {sizes[sizes.Count / 2] / 1024.0:F1} max {sizes[^1] / 1024.0:F1}; " +
                         $"records {records.Count}, max {records.Max() / 1024.0:F1} KB; turns {games.Sum(x => x.g.Log!.Turns!.Count)}, " +
                         $"events {games.Sum(x => x.g.Log!.Events.Count)}, changes {games.Sum(x => x.g.Log!.Events.Sum(e => e.Change?.Count ?? 0))}");
        Assert.All(records, r => Assert.True(r < ContractJson.MaxRecordBytes, $"a record of {r} bytes"));
    }
}
