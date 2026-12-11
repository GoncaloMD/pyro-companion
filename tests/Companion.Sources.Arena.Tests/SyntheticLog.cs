namespace Companion.Sources.Arena.Tests;

/// <summary>
/// A hand-written miniature Player.log (no real data): one Bo3 match for user U1 in seat 2, team 2.
/// It carries the traps found in spike 7: cumulative gameInfo.results, multi-line client JSON with braces inside strings,
/// a reconnect (room Playing twice), unrelated log noise, and a second match left open (no MatchCompleted).
/// </summary>
internal static class SyntheticLog
{
    public const string Text = """
        Mono path[0] = 'C:/Games/MTGA/MTGA_Data/Managed'
        [UnityCrossThreadLogger]1/2/2026 9:00:00 PM: Match to U1: MatchGameRoomStateChangedEvent
        { "timestamp": "1767387600000", "matchGameRoomStateChangedEvent": { "gameRoomInfo": { "gameRoomConfig": { "reservedPlayers": [ { "userId": "U2", "systemSeatId": 1, "teamId": 1, "eventId": "Traditional_Ladder" }, { "userId": "U1", "systemSeatId": 2, "teamId": 2, "eventId": "Traditional_Ladder" } ], "matchId": "M-1" }, "stateType": "MatchGameRoomStateType_Playing" } } }
        some unrelated line { with a brace
        [UnityCrossThreadLogger]1/2/2026 9:00:01 PM: Match to U1: GreToClientEvent
        { "timestamp": "1767387601000", "greToClientEvent": { "greToClientMessages": [ { "type": "GREMessageType_ConnectResp", "systemSeatIds": [2], "connectResp": { "deckMessage": { "deckCards": [101, 101, 102], "sideboardCards": [103] } } }, { "type": "GREMessageType_GameStateMessage", "gameStateMessage": { "gameInfo": { "gameNumber": 1 }, "turnInfo": { "turnNumber": 1, "activePlayer": 1 }, "gameObjects": [ { "type": "GameObjectType_Card", "grpId": 900, "ownerSeatId": 1, "visibility": "Visibility_Public" }, { "type": "GameObjectType_Card", "grpId": 101, "ownerSeatId": 2, "visibility": "Visibility_Public" }, { "type": "GameObjectType_Card", "grpId": 901, "ownerSeatId": 1, "visibility": "Visibility_Private" } ] } } ] } }
        [UnityCrossThreadLogger]1/2/2026 9:00:02 PM: U1 to Match: ClientToGremessage
        {
          "requestId": 10,
          "clientToMatchServiceMessageType": "ClientToMatchServiceMessageType_ClientToGREMessage",
          "timestamp": "639312570803874937",
          "payload": {
            "type": "ClientMessageType_MulliganResp",
            "note": "a } brace and a \" quote inside a string {",
            "mulliganResp": {
              "decision": "MulliganOption_Mulligan"
            }
          }
        }
        [UnityCrossThreadLogger]1/2/2026 9:00:03 PM: U1 to Match: ClientToGremessage
        {
          "payload": {
            "type": "ClientMessageType_MulliganResp",
            "mulliganResp": { "decision": "MulliganOption_AcceptHand" }
          }
        }
        [UnityCrossThreadLogger]1/2/2026 9:10:00 PM: Match to U1: GreToClientEvent
        { "greToClientEvent": { "greToClientMessages": [ { "type": "GREMessageType_GameStateMessage", "gameStateMessage": { "gameInfo": { "gameNumber": 1, "results": [ { "scope": "MatchScope_Game", "result": "ResultType_WinLoss", "winningTeamId": 2, "reason": "ResultReason_Concede" } ] }, "turnInfo": { "turnNumber": 9, "activePlayer": 2 } } } ] } }
        [UnityCrossThreadLogger]1/2/2026 9:10:10 PM: U1 to Match: ClientToGremessage
        { "payload": { "type": "ClientMessageType_SubmitDeckResp", "submitDeckResp": { "deck": { "deckCards": [101, 103, 103], "sideboardCards": [102, 101] } } } }
        [UnityCrossThreadLogger]1/2/2026 9:10:30 PM: Match to U1: MatchGameRoomStateChangedEvent
        { "timestamp": "1767388230000", "matchGameRoomStateChangedEvent": { "gameRoomInfo": { "gameRoomConfig": { "reservedPlayers": [ { "userId": "U2", "systemSeatId": 1, "teamId": 1, "eventId": "Traditional_Ladder" }, { "userId": "U1", "systemSeatId": 2, "teamId": 2, "eventId": "Traditional_Ladder" } ], "matchId": "M-1" }, "stateType": "MatchGameRoomStateType_Playing" } } }
        [UnityCrossThreadLogger]1/2/2026 9:11:00 PM: Match to U1: GreToClientEvent
        { "greToClientEvent": { "greToClientMessages": [ { "type": "GREMessageType_GameStateMessage", "gameStateMessage": { "gameInfo": { "gameNumber": 2 }, "turnInfo": { "turnNumber": 1, "activePlayer": 2 }, "gameObjects": [ { "type": "GameObjectType_Card", "grpId": 902, "ownerSeatId": 1, "visibility": "Visibility_Public" } ] } } ] } }
        [UnityCrossThreadLogger]1/2/2026 9:20:00 PM: Match to U1: GreToClientEvent
        { "greToClientEvent": { "greToClientMessages": [ { "type": "GREMessageType_GameStateMessage", "gameStateMessage": { "gameInfo": { "gameNumber": 2, "results": [ { "scope": "MatchScope_Game", "winningTeamId": 2, "reason": "ResultReason_Concede" }, { "scope": "MatchScope_Game", "winningTeamId": 1, "reason": "ResultReason_Game" } ] }, "turnInfo": { "turnNumber": 12, "activePlayer": 1 } } } ] } }
        [UnityCrossThreadLogger]1/2/2026 9:21:00 PM: Match to U1: GreToClientEvent
        { "greToClientEvent": { "greToClientMessages": [ { "type": "GREMessageType_GameStateMessage", "gameStateMessage": { "gameInfo": { "gameNumber": 3 }, "turnInfo": { "turnNumber": 1, "activePlayer": 2 } } } ] } }
        [UnityCrossThreadLogger]1/2/2026 9:30:00 PM: Match to U1: MatchGameRoomStateChangedEvent
        { "timestamp": "1767389400000", "matchGameRoomStateChangedEvent": { "gameRoomInfo": { "gameRoomConfig": { "matchId": "M-1" }, "stateType": "MatchGameRoomStateType_MatchCompleted", "finalMatchResult": { "resultList": [ { "scope": "MatchScope_Game", "winningTeamId": 2, "reason": "ResultReason_Concede" }, { "scope": "MatchScope_Game", "winningTeamId": 1, "reason": "ResultReason_Game" }, { "scope": "MatchScope_Game", "winningTeamId": 2, "reason": "ResultReason_Game" }, { "scope": "MatchScope_Match", "winningTeamId": 2, "reason": "ResultReason_Game" } ] } } } }
        [UnityCrossThreadLogger]1/2/2026 9:35:00 PM: Match to U1: MatchGameRoomStateChangedEvent
        { "timestamp": "1767389700000", "matchGameRoomStateChangedEvent": { "gameRoomInfo": { "gameRoomConfig": { "reservedPlayers": [ { "userId": "U1", "systemSeatId": 1, "teamId": 1, "eventId": "PremierDraft_SOS_20260421" }, { "userId": "U3", "systemSeatId": 2, "teamId": 2, "eventId": "PremierDraft_SOS_20260421" } ], "matchId": "M-2" }, "stateType": "MatchGameRoomStateType_Playing" } } }
        """;
}
