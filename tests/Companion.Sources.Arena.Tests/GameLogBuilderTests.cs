using System.Text.Json;
using Companion.Contracts;

namespace Companion.Sources.Arena.Tests;

/// <summary>The play-by-play log of one game (masterplan E6), from hand-made GRE game-state messages. I am seat 2.</summary>
public class GameLogBuilderTests
{
    private static GameLog Build(params string[] states)
    {
        var b = new GameLogBuilder();
        foreach (var s in states) b.Accept(JsonDocument.Parse(s).RootElement, mySeat: 2);
        return b.Build(id => new CardRef($"card {id}", 1, id, null, null))!;
    }

    // Before turn 1: my hand (a private object of mine, named) and the opponent's (hidden)
    private const string Start = """
        { "gameStateId": 1, "zones": [ { "zoneId": 31, "type": "ZoneType_Hand", "ownerSeatId": 2, "objectInstanceIds": [100, 101] },
                                       { "zoneId": 28, "type": "ZoneType_Battlefield" } ],
          "gameObjects": [ { "instanceId": 100, "grpId": 7001, "ownerSeatId": 2, "visibility": "Visibility_Private" },
                           { "instanceId": 101, "grpId": 7002, "ownerSeatId": 2, "visibility": "Visibility_Private" },
                           { "instanceId": 200, "grpId": 9001, "ownerSeatId": 1, "visibility": "Visibility_Private" } ] }
        """;

    // Turn 1 (the opponent's; its number not given yet): they draw a hidden card, then play a land
    private const string Turn1 = """
        { "gameStateId": 2, "turnInfo": { "activePlayer": 1 },
          "gameObjects": [ { "instanceId": 201, "grpId": 9002, "ownerSeatId": 1, "visibility": "Visibility_Public" } ],
          "annotations": [
            { "type": ["AnnotationType_NewTurnStarted"], "affectedIds": [1] },
            { "type": ["AnnotationType_ZoneTransfer"], "affectedIds": [200], "details": [ { "key": "category", "valueString": ["Draw"] } ] },
            { "type": ["AnnotationType_ZoneTransfer"], "affectedIds": [201], "details": [ { "key": "category", "valueString": ["PlayLand"] } ] } ] }
        """;

    // Turn 2 (mine): I cast a creature and attack; it hits them for 3
    private const string Turn2 = """
        { "gameStateId": 3, "turnInfo": { "turnNumber": 2, "activePlayer": 2 },
          "gameObjects": [ { "instanceId": 102, "grpId": 7001, "ownerSeatId": 2, "controllerSeatId": 2, "visibility": "Visibility_Public", "attackState": "AttackState_Attacking" } ],
          "annotations": [
            { "type": ["AnnotationType_NewTurnStarted"], "affectedIds": [2] },
            { "type": ["AnnotationType_ZoneTransfer"], "affectedIds": [102], "details": [ { "key": "category", "valueString": ["CastSpell"] } ] },
            { "type": ["AnnotationType_DamageDealt"], "affectorId": 102, "affectedIds": [1], "details": [ { "key": "damage", "valueInt32": [3] } ] },
            { "type": ["AnnotationType_ModifiedLife"], "affectedIds": [1], "details": [ { "key": "life", "valueInt32": [-3] } ] } ] }
        """;

    [Fact]
    public void Reads_turns_plays_damage_and_life_as_me_and_opp()
    {
        var log = Build(Start, Turn1, Turn2);
        Assert.Equal(GameLog.CurrentVersion, log.Version);
        Assert.Equal(
            ["1 opp turn", "1 opp draw", "1 opp land", "2 me turn", "2 me cast", "2 - damage", "2 opp life", "2 me attack"],
            log.Events.Select(e => $"{e.T} {e.P ?? "-"} {e.K}"));

        var damage = log.Events.Single(e => e.K == "damage");
        Assert.Equal((3, "opp"), (damage.N!.Value, damage.Tp!));
        Assert.Equal(7001, log.Cards[damage.C!.Value].ArenaId);
        Assert.Equal(-3, log.Events.Single(e => e.K == "life").N);
    }

    [Fact]
    public void Keeps_the_opponents_hidden_cards_unknown_and_names_mine()
    {
        var log = Build(Start, Turn1, Turn2);
        Assert.Null(log.Events.Single(e => e.K == "draw").C);                    // their draw: hidden
        Assert.DoesNotContain(log.Cards, c => c.ArenaId == 9001);
        Assert.Equal([7001, 7002], log.OpeningHand!.Select(i => log.Cards[i].ArenaId!.Value));   // my kept hand
    }

    [Fact]
    public void A_resent_state_adds_nothing()
    {
        Assert.Equal(Build(Start, Turn1, Turn2).Events, Build(Start, Turn1, Turn1, Turn2, Turn2).Events);
    }

    [Fact]
    public void Leaves_unset_fields_out_of_the_json()
    {
        var json = JsonSerializer.Serialize(new GameEvent(3, "me", "draw", 0),
            new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower });
        Assert.Equal("""{"t":3,"p":"me","k":"draw","c":0}""", json);
    }

    [Fact]
    public void Logs_are_dropped_last_game_first_when_the_record_is_too_large()
    {
        var log = Build(Start, Turn1, Turn2);
        var game = new GameRecord(1, GameResult.Win, null, true, 0, 2, [], null, log);
        var record = new ClientMatchRecord(1, "arena", "arena-log", "test", "M", null, null, EventKind.Ladder, null, null, null,
            DateTimeOffset.UnixEpoch, null, null, [game, game with { Number = 2 }], new OpponentInfo(null, []), null, null, null,
            new Completeness(true, false, true, false, true));
        var full = ContractJson.SerializeOne(record).Length;
        var oneGame = ContractJson.SerializeOne(record with { Games = [game, game with { Number = 2, Log = null }] }).Length;

        var fitted = ContractJson.Deserialize(ContractJson.SerializeWithin(record, oneGame))!;
        Assert.NotNull(fitted.Games[0].Log);
        Assert.Null(fitted.Games[1].Log);
        Assert.Equal(full, ContractJson.SerializeWithin(record, full).Length);
    }
}
