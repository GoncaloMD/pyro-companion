using System.Text.Json;
using Companion.Contracts;

namespace Companion.Sources.Arena;

/// <summary>
/// One Arena game, play by play (masterplan E6), and its board (game log v2, ledger
/// docs/game-replay-viewer-proposal.md Â§2â€“3): reads its GRE game-state messages' annotations (zone transfers, new
/// turns, life, damage, tokens) and objects (attackers, blockers) into <see cref="GameEvent"/>s, and keeps the board
/// those same messages describe (zones, objects, tapped, counters, power / toughness, attachments, life) for
/// <see cref="BoardRecorder"/>: a snapshot at each turn's start and each message's exact change. Players become
/// <c>me</c> / <c>opp</c>; an opponent's card is named only once it's public, so their hidden cards stay unknown.
/// </summary>
public sealed class GameLogBuilder
{
    /// <summary>A runaway game keeps its first events only (the record still has to fit the upload).</summary>
    public const int MaxEvents = BoardRecorder.MaxEvents;

    private sealed record Obj(int? GrpId, int? Owner, int? Controller, bool Hidden, string? Type, bool Tapped, int[]? Pt,
                              int? Parent = null, int? SourceGrp = null);
    private sealed record Zone(string Type, int? Owner, int[] Ids);
    private sealed record Persistent(int? Affector, int[] Affected, bool Counter, bool Attachment, int? CounterType, int Count);

    private readonly Dictionary<int, Obj> _objects = [];
    private readonly Dictionary<int, Zone> _zones = [];              // zoneId â†’ its type ("Battlefield", "Hand"â€¦) and contents
    private readonly Dictionary<int, int> _root = [];                // instance id â†’ the first id of the same object
    private readonly Dictionary<int, Persistent> _persistent = [];  // counters and attachments, by annotation id
    private readonly Dictionary<int, int> _life = [];                // seat â†’ life
    private readonly HashSet<int> _states = [];                     // gameStateIds read (a resend adds nothing)
    private readonly HashSet<(int Turn, int Id)> _attacks = [], _blocks = [];
    private readonly List<int> _cards = [];                          // grpIds, first-named order
    private readonly Dictionary<int, int> _index = [];               // grpId â†’ index in _cards
    private readonly BoardRecorder _board = new();
    private List<int> _hand = [], _handBefore = [];                  // my hand's instance ids until turn 1 (now, before this message)
    private List<int>? _opening;
    private GameEvent? _turnOne;                                     // turn 1's start, held through the mulligans
    private int _turn;
    private int _seat;
    private readonly Dictionary<int, int> _handles = [];             // a spell's (root id) or ability's instance id â†’ its event
    private readonly Dictionary<int, (int Affector, int Index, int[] Affected)> _targetSpecs = [];   // TargetSpec by annotation id
    private readonly HashSet<int> _abilities = [], _tokens = [], _copied = [];     // stack abilities told, roots with a token event
    private readonly Dictionary<int, (int Creature, int Spell)> _prepared = [];   // Arena's "prepared" designations, by annotation id
    private readonly Dictionary<int, (string? Who, int? Card)> _onStack = [];   // abilities on the stack, not yet resolved
    private readonly HashSet<int> _known = [];                       // objects I've seen outside my library, or looked at
    private List<(int Root, int Card)>? _look;                       // the cards of my library I'm looking at, until the next message

    /// <summary>More cards than this shown from my library at once is a search, not a look: not recorded.</summary>
    public const int MaxLook = 10;

    public void Accept(JsonElement gsm, int mySeat)
    {
        _seat = mySeat;
        if (gsm.TryGetProperty("gameStateId", out var sid) && sid.ValueKind == JsonValueKind.Number && !_states.Add(sid.GetInt32())) return;
        var hasTurnInfo = gsm.TryGetProperty("turnInfo", out var ti);
        var turnGiven = hasTurnInfo && Int(ti, "turnNumber") is not null;
        if (turnGiven) _turn = Math.Max(_turn, Int(ti, "turnNumber")!.Value);
        if (Str(gsm, "type") == "GameStateType_Full") { _persistent.Clear(); _prepared.Clear(); }
        _handBefore = _hand;

        if (gsm.TryGetProperty("zones", out var zones))
            foreach (var z in zones.EnumerateArray())
            {
                if (Int(z, "zoneId") is not { } id) continue;
                var type = (Str(z, "type") ?? "").Replace("ZoneType_", "");
                int[] ids = z.TryGetProperty("objectInstanceIds", out var oi) ? [.. oi.EnumerateArray().Select(x => x.GetInt32())] : [];
                _zones[id] = new Zone(type, Int(z, "ownerSeatId"), ids);
                if (_opening is null && type == "Hand" && Int(z, "ownerSeatId") == _seat) _hand = [.. ids];
            }

        foreach (var p in gsm.TryGetProperty("players", out var players) ? players.EnumerateArray() : default)
            if (Int(p, "systemSeatNumber") is { } seat && Int(p, "lifeTotal") is { } life) _life[seat] = life;

        var targeted = new HashSet<int>();   // spells / abilities whose targets this message tells
        foreach (var pa in gsm.TryGetProperty("persistentAnnotations", out var pas) ? pas.EnumerateArray() : default)
        {
            if (Int(pa, "id") is not { } id) continue;
            var types = Types(pa);
            if (types.Contains("AnnotationType_TargetSpec") && Int(pa, "affectorId") is { } spell)
            {
                var spec = (spell, DetailInt(pa, "index") ?? 0, Ids(pa, "affectedIds"));
                if (!_targetSpecs.TryGetValue(id, out var was) || was.Affector != spec.spell || !was.Affected.SequenceEqual(spec.Item3))
                    targeted.Add(spell);
                _targetSpecs[id] = spec;
                continue;
            }
            // A prepare card's spell half, prepared (a copy in exile) for this creature: Arena's Designation, its
            // affector the creature, PreparedCopyZcid the copy
            if (types.Contains("AnnotationType_Designation") && DetailInt(pa, "PreparedCopyZcid") is { } copy && Int(pa, "affectorId") is { } creature)
            {
                _prepared[id] = (creature, copy);
                continue;
            }
            var counter = types.Contains("AnnotationType_Counter");
            var attachment = types.Contains("AnnotationType_Attachment");
            if (!counter && !attachment) continue;
            _persistent[id] = new Persistent(Int(pa, "affectorId"), Ids(pa, "affectedIds"), counter, attachment,
                DetailInt(pa, "counter_type"), DetailInt(pa, "count") ?? 0);
        }
        foreach (var id in gsm.TryGetProperty("diffDeletedPersistentAnnotationIds", out var dp) ? dp.EnumerateArray() : default)
        {
            _persistent.Remove(id.GetInt32());
            _prepared.Remove(id.GetInt32());
        }

        // Objects first (annotations name them), but their attacks / blocks come after this state's annotations
        var combat = new List<(GameEvent E, int Key, int? Target)>();
        var shown = new List<int>();   // cards of my library my client was shown
        var later = new List<(GameEvent E, int Key, int Ability)>();   // abilities put on the stack (told after the annotations)
        var copyPermanents = new List<int>();   // copies of spells that resolved onto the battlefield
        if (gsm.TryGetProperty("gameObjects", out var objs))
            foreach (var o in objs.EnumerateArray())
            {
                if (Int(o, "instanceId") is not { } id) continue;
                var owner = Int(o, "ownerSeatId");
                var creature = o.TryGetProperty("cardTypes", out var ct) && ct.EnumerateArray().Any(x => x.GetString() == "CardType_Creature");
                int[]? pt = creature && Value(o, "power") is { } pw && Value(o, "toughness") is { } tg ? [pw, tg] : null;
                var obj = _objects[id] = new Obj(Int(o, "grpId"), owner, Int(o, "controllerSeatId") ?? owner,
                    owner != _seat && Str(o, "visibility") == "Visibility_Private", Str(o, "type"),
                    o.TryGetProperty("isTapped", out var tp) && tp.ValueKind == JsonValueKind.True, pt,
                    Int(o, "parentId") is { } par and > 0 ? par : null, Int(o, "objectSourceGrpId"));
                var onStack = Int(o, "zoneId") is { } sz && _zones.GetValueOrDefault(sz)?.Type == "Stack";
                // An activated or triggered ability put on the stack (mana abilities never are): its source is the object
                // (the ability is an object of its own, on the stack until Arena deletes it: its resolve)
                if (onStack && obj.Type == "GameObjectType_Ability" && _abilities.Add(id))
                {
                    var source = obj.Parent;
                    _onStack[id] = (Who(obj.Controller), SourceCard(obj));
                    later.Add((new GameEvent(_turn, Who(obj.Controller), "ability", SourceCard(obj)), source is { } k ? Root(k) : 0, id));
                }
                if (owner == _seat && obj.GrpId > 0 && Int(o, "zoneId") is { } zid && _zones.GetValueOrDefault(zid) is { Type: "Library" } lib
                    && lib.Owner == _seat && (Str(o, "visibility") == "Visibility_Public" || Ids(o, "viewers").Contains(_seat)))
                    shown.Add(id);
                if (Str(o, "attackState") == "AttackState_Attacking" && _attacks.Add((_turn, id)))
                    combat.Add((new GameEvent(_turn, Who(obj.Controller), "attack", Card(obj)), Root(id), null));
                if (Str(o, "blockState") == "BlockState_Blocking" && _blocks.Add((_turn, id)))
                {
                    var attackers = o.TryGetProperty("blockInfo", out var bi) && bi.TryGetProperty("attackerIds", out var a)
                        ? a.EnumerateArray().Select(x => x.GetInt32()).ToList() : [];
                    var attacker = attackers.FirstOrDefault(x => Card(x) is not null);
                    combat.Add((new GameEvent(_turn, Who(obj.Controller), "block", Card(obj), Tc: attacker == 0 ? null : Card(attacker)),
                        Root(id), attacker == 0 ? null : Root(attacker)));
                }
            }
        foreach (var id in gsm.TryGetProperty("diffDeletedInstanceIds", out var del) ? del.EnumerateArray() : default)
            _objects.Remove(id.GetInt32());

        var annotations = gsm.TryGetProperty("annotations", out var anns) ? anns.EnumerateArray().ToList() : [];
        // Abilities leaving the stack now (resolved, or countered): deleted, or no longer on it
        var deleted = (gsm.TryGetProperty("diffDeletedInstanceIds", out var dd) ? dd.EnumerateArray().Select(x => x.GetInt32()) : [])
            .Concat(annotations.Where(a => Types(a).Contains("AnnotationType_AbilityInstanceDeleted")).SelectMany(a => Ids(a, "affectedIds")))
            .ToHashSet();
        var leaving = _onStack.Keys.Where(id => deleted.Contains(id) || _objects.ContainsKey(id) && !OnStackNow(gsm, id)).ToList();
        var resolveLater = leaving.Where(id => later.Any(x => x.Ability == id)).ToList();   // put on and resolved in one message
        var started = annotations.Where(a => Types(a).Contains("AnnotationType_ResolutionStart")).Select(a => Int(a, "affectorId")).OfType<int>().ToHashSet();
        // (one whose resolution began in an earlier message, a choice in between: resolved before this message's effects)
        foreach (var id in leaving.Except(resolveLater).Where(id => !started.Contains(id)).ToList()) TellResolve(id, annotations);
        // An object's new instance id (a zone change) is the same object
        foreach (var a in annotations)
            if (Types(a).Contains("AnnotationType_ObjectIdChanged") && DetailInt(a, "orig_id") is { } from && DetailInt(a, "new_id") is { } to && from != to)
                _root[to] = Root(from);

        // A look at my library (scry, surveil, "look at the top N"): cards shown that I didn't already know. It's told
        // with the next message, which says where they went (the scry's top / bottom, the graveyard)
        var scry = annotations.FirstOrDefault(a => Types(a).Contains("AnnotationType_Scry"));
        var scried = false;
        if (_look is not null) scried = FlushLook(annotations);
        var fresh = shown.Where(id => !_known.Contains(Root(id))).Distinct().ToList();
        foreach (var id in fresh) _known.Add(Root(id));
        if (fresh.Count is > 0 and <= MaxLook)
        {
            _look = Looked(fresh);
            if (scry.ValueKind == JsonValueKind.Object) scried |= FlushLook(annotations);
        }
        // A scry of cards I already knew (one I kept on top, scried again)
        if (scry.ValueKind == JsonValueKind.Object && !scried)
        {
            _look = Looked([.. DetailInts(scry, "topIds"), .. DetailInts(scry, "bottomIds")]);
            FlushLook(annotations);
        }

        foreach (var a in annotations)
        {
            var types = Types(a);
            var affected = Ids(a, "affectedIds");

            if (types.Contains("AnnotationType_ResolutionStart") && Int(a, "affectorId") is { } res && leaving.Contains(res) && !resolveLater.Contains(res))
                TellResolve(res, annotations);
            else if (types.Contains("AnnotationType_NewTurnStarted"))
            {
                if (!turnGiven) _turn++;     // the first turn's state may not carry its number yet
                int? active = ti.ValueKind == JsonValueKind.Object ? Int(ti, "activePlayer") : null;
                // Arena deals and starts turn 1 in one message, then the mulligans happen: turn 1 starts (its board,
                // the opening hand) at its first action
                var turn = new GameEvent(_turn, Who(active), "turn");
                if (_turn == 1 && _opening is null && _turnOne is null) _turnOne = turn;
                else
                {
                    StartTurnOne();
                    Add(turn);
                }
            }
            else if (types.Contains("AnnotationType_ZoneTransfer"))
            {
                var kind = KindOf(Detail(a, "category")?.GetString());
                var src = DetailInt(a, "zone_src") is { } zs ? _zones.GetValueOrDefault(zs) : null;
                var dest = DetailInt(a, "zone_dest") is { } zd ? _zones.GetValueOrDefault(zd) : null;
                var to = dest?.Type.ToLowerInvariant();
                // A card put on the bottom after a mulligan: before turn 1 (turn 0)
                var bottomed = _turnOne is not null && src?.Type == "Hand" && dest?.Type == "Library";
                if (!bottomed) StartTurnOne();
                foreach (var id in affected)
                {
                    var obj = _objects.GetValueOrDefault(id);
                    var h = Add(new GameEvent(bottomed ? 0 : _turn, Who(obj?.Owner ?? src?.Owner ?? dest?.Owner), kind, Card(obj),
                        To: kind is "move" or "put" or "return" ? to : null), Root(id));
                    if (kind is "cast" or "copy") _handles[Root(id)] = h;
                    if (kind == "copy") _copied.Add(Root(id));
                    if (dest?.Type == "Battlefield" && _copied.Contains(Root(id))) copyPermanents.Add(id);
                }
            }
            else if (types.Contains("AnnotationType_ModifiedLife"))
            {
                StartTurnOne();
                var change = DetailInt(a, "life");
                foreach (var seat in affected) Add(new GameEvent(_turn, Who(seat), "life", N: change));
            }
            else if (types.Contains("AnnotationType_DamageDealt"))
            {
                StartTurnOne();
                var src = Int(a, "affectorId");
                var source = src is { } s ? Card(_objects.GetValueOrDefault(s)) : null;
                var amount = DetailInt(a, "damage");
                int? srcKey = src is { } k && _objects.ContainsKey(k) ? Root(k) : null;
                foreach (var target in affected)
                    if (_objects.ContainsKey(target)) Add(new GameEvent(_turn, null, "damage", source, amount, Tc: Card(target)), srcKey, Root(target));
                    else Add(new GameEvent(_turn, null, "damage", source, amount, Tp: Who(target)), srcKey);
            }
            else if (types.Contains("AnnotationType_TokenCreated"))
                foreach (var id in affected)
                {
                    StartTurnOne();
                    var obj = _objects.GetValueOrDefault(id);
                    if (_tokens.Add(Root(id))) Add(new GameEvent(_turn, Who(obj?.Owner), "token", Card(obj)), Root(id));
                }
        }
        if (later.Count > 0 || combat.Count > 0) StartTurnOne();
        foreach (var (e, key, ability) in later)
        {
            _handles[ability] = Add(e, key == 0 ? null : key, ability: ability);
            if (resolveLater.Contains(ability)) TellResolve(ability, annotations);
        }
        // A copy of a permanent spell resolves into a token (unless Arena said so already)
        foreach (var id in copyPermanents)
            if (_tokens.Add(Root(id))) Add(new GameEvent(_turn, Who(_objects.GetValueOrDefault(id)?.Controller), "token", Card(id)), Root(id));
        foreach (var (e, key, target) in combat) Add(e, key, target);
        // Targets: each spell's / ability's TargetSpecs, in their order (objects; a player is a seat number)
        foreach (var spell in targeted)
        {
            var handle = _handles.TryGetValue(spell, out var hs) ? hs : _handles.TryGetValue(Root(spell), out var hr) ? hr : -1;
            if (handle < 0) continue;
            var all = _targetSpecs.Values.Where(t => t.Affector == spell).OrderBy(t => t.Index).SelectMany(t => t.Affected).ToList();
            var players = all.Where(i => !_objects.ContainsKey(i) && _life.ContainsKey(i)).ToList();
            _board.Target(handle, [.. all.Except(players).Select(Root)], players.Count > 0 ? Who(players[0]) : null);
        }
        foreach (var zone in _zones.Values)
            if (zone.Type != "Library")
                foreach (var id in zone.Ids) _known.Add(Root(id));
        _board.Apply(View());
    }

    /// <summary>Whether this message still shows the ability on the stack (absent from its objects: unchanged).</summary>
    private bool OnStackNow(JsonElement gsm, int id)
    {
        foreach (var o in gsm.TryGetProperty("gameObjects", out var objs) ? objs.EnumerateArray() : default)
            if (Int(o, "instanceId") == id) return Int(o, "zoneId") is { } z && _zones.GetValueOrDefault(z)?.Type == "Stack";
        return true;
    }

    /// <summary>An ability left the stack: its <c>resolve</c> (<c>countered</c> when a counter did it), about its own object.</summary>
    private void TellResolve(int id, List<JsonElement> annotations)
    {
        if (!_onStack.Remove(id, out var ab)) return;
        StartTurnOne();
        var countered = annotations.Any(a => Types(a).Contains("AnnotationType_ZoneTransfer") && Ids(a, "affectedIds").Contains(id)
                                             && Detail(a, "category")?.GetString() == "Countered");
        Add(new GameEvent(_turn, ab.Who, countered ? "countered" : "resolve", ab.Card), id);
    }

    /// <summary>An ability's card: its source's (the object it came from, else the card Arena names as its source).</summary>
    private int? SourceCard(Obj ability)
    {
        if (ability.Parent is { } p && _objects.TryGetValue(p, out var src) && Card(src) is { } c) return c;
        return ability.SourceGrp is > 0 and var grp ? Card(new Obj(grp, ability.Controller, ability.Controller, false, null, false, null)) : null;
    }

    /// <summary>The look under way, told: what was seen and, as far as <paramref name="annotations"/> say, where it went.</summary>
    private List<(int Root, int Card)> Looked(IEnumerable<int> ids) =>
        [.. ids.Select(id => (Root: Root(id), Card: Card(id))).Where(x => x.Card is not null).Select(x => (x.Root, x.Card!.Value))];

    /// <returns>Whether it told a scry's top / bottom.</returns>
    private bool FlushLook(List<JsonElement> annotations)
    {
        if (_look is not { Count: > 0 } look) { _look = null; return false; }
        _look = null;
        var card = look.ToDictionary(x => x.Root, x => x.Card);
        List<int>? Pick(IEnumerable<int> ids)
        {
            var cards = ids.Select(Root).Where(card.ContainsKey).Select(r => card[r]).ToList();
            return cards.Count > 0 ? cards : null;
        }
        var scry = annotations.FirstOrDefault(a => Types(a).Contains("AnnotationType_Scry"));
        var gy = annotations.Where(a => Types(a).Contains("AnnotationType_ZoneTransfer")
                                        && DetailInt(a, "zone_src") is { } zs && _zones.GetValueOrDefault(zs) is { Type: "Library" }
                                        && DetailInt(a, "zone_dest") is { } zd && _zones.GetValueOrDefault(zd) is { Type: "Graveyard" })
            .SelectMany(a => Ids(a, "affectedIds"));
        var top = scry.ValueKind == JsonValueKind.Object ? Pick(DetailInts(scry, "topIds")) : null;
        var bottom = scry.ValueKind == JsonValueKind.Object ? Pick(DetailInts(scry, "bottomIds")) : null;
        StartTurnOne();
        Add(new GameEvent(_turn, "me", "look", N: look.Count, Seen: [.. look.Select(x => x.Card)], Top: top, Bottom: bottom, Gy: Pick(gy)));
        return top is not null || bottom is not null;
    }

    /// <summary>Turn 1 begins for the log: the mulligans are over, the hand held now is the one kept.</summary>
    private void StartTurnOne()
    {
        if (_turnOne is not { } turn) return;
        _turnOne = null;
        _opening = [.. _handBefore.Select(Card).OfType<int>()];
        Add(turn);
    }

    /// <summary>The game's log (null: nothing was read), its cards named by <paramref name="card"/>.</summary>
    public GameLog? Build(Func<int, CardRef> card)
    {
        if (_board.EventCount == 0 && _turnOne is null) return null;
        var (events, objects, turns) = _board.Build();
        var opening = _opening;
        if (_turnOne is { } held)   // still in the mulligans
        {
            events.Add(held);
            opening = [.. _hand.Select(Card).OfType<int>()];
        }
        return new GameLog(GameLog.CurrentVersion, [.. _cards.Select(card)], opening, events, objects, turns);
    }

    private int Add(GameEvent e, int? key = null, int? target = null, int? ability = null) => _board.AddEvent(e, key, target, ability);

    /// <summary>The board as the messages so far describe it (zones in the order of their objects' ids).</summary>
    private BoardRecorder.View View()
    {
        var things = new List<BoardRecorder.Thing>();
        var seen = new HashSet<int>();
        foreach (var zone in _zones.Values)
        {
            var type = zone.Type switch
            {
                "Battlefield" or "Stack" or "Graveyard" or "Exile" or "Hand" or "Library" or "Command" or "Sideboard" => zone.Type.ToLowerInvariant(),
                _ => null,   // Limbo (old ids), Revealed / Pending (copies), Suppressed
            };
            if (type is null) continue;
            foreach (var id in zone.Ids)
            {
                var obj = _objects.GetValueOrDefault(id);
                if (obj is { Type: "GameObjectType_Ability" } && type == "stack" && _abilities.Contains(id))
                {
                    var who = Who(obj.Controller ?? obj.Owner) ?? "opp";
                    if (seen.Add(id)) things.Add(new BoardRecorder.Thing(id, who, who, "stack", SourceCard(obj), Ability: true));
                    continue;
                }
                if (obj is not null && obj.Type is not ("GameObjectType_Card" or "GameObjectType_Token")) continue;
                var key = Root(id);
                if (!seen.Add(key)) continue;
                var owner = Who(obj?.Owner ?? zone.Owner) ?? "opp";
                var side = type is "battlefield" or "stack" ? Who(obj?.Controller ?? obj?.Owner) ?? owner : Who(zone.Owner) ?? owner;
                var onField = type == "battlefield" && obj is not null;
                var host = _prepared.Values.FirstOrDefault(p => p.Spell == id).Creature;
                things.Add(new BoardRecorder.Thing(key, owner, side, type, obj is null ? null : Card(obj),
                    onField && obj!.Tapped, onField ? Counters(id) : null, onField ? obj!.Pt : null, onField ? AttachedTo(id) : null,
                    PreparedFor: host != 0 ? Root(host) : null));
            }
        }
        int Count(string type, int? seat) => _zones.Values.Where(z => z.Type == type && z.Owner == seat).Sum(z => z.Ids.Length);
        var opp = _life.Keys.Concat(_zones.Values.Select(z => z.Owner ?? 0)).FirstOrDefault(s => s != 0 && s != _seat);
        return new BoardRecorder.View(things, _life.GetValueOrDefault(_seat, 20), _life.GetValueOrDefault(opp, 20),
            Count("Hand", opp), Count("Library", _seat), Count("Library", opp));
    }

    private Dictionary<string, int>? Counters(int id)
    {
        Dictionary<string, int>? counters = null;
        foreach (var p in _persistent.Values)
            if (p is { Counter: true, CounterType: { } kind, Count: > 0 } && p.Affected.Contains(id))
                (counters ??= [])[CounterName(kind)] = p.Count;
        return counters;
    }

    private int? AttachedTo(int id) =>
        _persistent.Values.FirstOrDefault(p => p.Attachment && p.Affector == id && p.Affected.Length > 0) is { } att ? Root(att.Affected[0]) : null;

    private int Root(int id) => _root.TryGetValue(id, out var r) ? r : id;

    private string? Who(int? seat) => seat is null or 0 ? null : seat == _seat ? "me" : "opp";

    private int? Card(int instanceId) => Card(_objects.GetValueOrDefault(instanceId));

    /// <summary>The card's index in the log's list (added on first use); null when unknown or the opponent's hidden card.</summary>
    private int? Card(Obj? o)
    {
        if (o is not { GrpId: > 0 and var grp } || o.Hidden) return null;
        if (!_index.TryGetValue(grp, out var i))
        {
            _index[grp] = i = _cards.Count;
            _cards.Add(grp);
        }
        return i;
    }

    private static string KindOf(string? category) => category switch
    {
        "PlayLand" => "land",
        "CastSpell" => "cast",
        "Resolve" => "resolve",
        "Draw" => "draw",
        "Countered" => "countered",
        "Destroy" or "SBA_Damage" or "SBA_ZeroToughness" or "SBA_ZeroLoyalty" or "SBA_Deathtouch" => "dies",
        "Sacrifice" => "sacrifice",
        "Discard" => "discard",
        "Exile" => "exile",
        "Mill" => "mill",
        "Put" => "put",
        "Copy" => "copy",   // a copy of a spell put on the stack (Arena's isCopy also marks adventure / omen halves: not used)
        "Return" => "return",
        _ => "move",
    };

    /// <summary>Arena's counter kinds (the GRE's <c>CounterType</c>, read from the client 2026-12-09): +1/+1, -1/-1,
    /// +1/+2â€¦ as signs; the rest as their lowercase name ("loyalty", "oil").</summary>
    public static string CounterName(int kind)
    {
        if (kind < 0 || kind >= CounterNames.Length || CounterNames[kind].Length == 0) return $"#{kind}";
        var name = CounterNames[kind];
        return name.Length == 4 && name[0] is 'P' or 'M' && name[2] is 'P' or 'M' && char.IsDigit(name[1]) && char.IsDigit(name[3])
            ? $"{Sign(name[0])}{name[1]}/{Sign(name[2])}{name[3]}"
            : name.ToLowerInvariant();
        static char Sign(char c) => c == 'P' ? '+' : '-';
    }

    private static readonly string[] CounterNames = (
        "None,P1P1,M1M1,Poison,Wind,Time,Fade,Loyalty,Wish,Age,Aim,Arrow,Arrowhead,Awakening,Blaze,Blood,Bounty,Bribery," +
        "Carrion,Charge,Control,Corpse,Credit,Cube,Currency,Death,Delay,Depletion,Despair,Devotion,Divinity,Doom,Dream,Echo," +
        "Elixir,Energy,Eon,Eyeball,Fate,Feather,Filibuster,Flame,Flood,Fungus,Fuse,Glyph,Gold,Growth,Hatchling,Healing," +
        "Hoofprint,Hourglass,Hunger,Ice,Infection,Intervention,Javelin,Ki,Level,Luck,Magnet,Mannequin,Matrix,May,Mine,Mining," +
        "Mire,Muster,Net,Omen,Ore,Page,Pain,Paralyzation,Petal,Petrification,Phylactery,Pin,Plague,Polyp,Pressure,Pupa,Quest," +
        "Scream,Scroll,Shell,Shield,Shred,Sleep,Sleight,Slime,Soot,Spell,Spore,Storage,Strife,Study,Theft,Tide,,Tower," +
        "Training,Trap,Treasure,Verse,Vitality,Wage,Winch,Lore,P1P2,P0P1,P0P2,P1P0,P2P2,M0M1,M0M2,M1M0,M2M1,M2M2,Manifestation," +
        "Gem,Crystal,Isolation,Hour,Unity,Velocity,Brick,Landmark,Prey,Silver,Egg,Hit,Knowledge,Task,Coin,Deathtouch," +
        "FirstStrike,Flying,Hexproof,Lifelink,Menace,Reach,Trample,Vigilance,Foreshadow,Incarnation,Soul,Voyage,Ghostform,Night," +
        "Indestructible,Hone,Book,Point,Enlightened,Harmony,Void,Ember,Ritual,Valor,Judgment,Invitation,Croak,Bloodline,Suspect," +
        "Acorn,Hatching,Stash,Collection,Rope,Ingenuity,Phyresis,Stun,Oil,Defense,Experience,Slumber,Rejection,Burden,Hope," +
        "Influence,Skewer,Bore,Chorus,Dread,Finality,Bloodstain,Impostor,Unlock,Fetch,Loot,Exalted,Story,Everything,Blight," +
        "Supply,Feeding,Nest,Possession,Rev,Incubation,Revival,Fellowship,Bait,Wreck,Decayed,Conqueror,Fire,Film,DoubleStrike," +
        "Invasion,Plan,Saurian,Peace,Promotion,Haste,Shadow,Refine").Split(',');

    private static List<string?> Types(JsonElement a) =>
        a.TryGetProperty("type", out var t) ? [.. t.EnumerateArray().Select(x => x.GetString())] : [];

    private static int[] Ids(JsonElement a, string prop) =>
        a.TryGetProperty(prop, out var af) && af.ValueKind == JsonValueKind.Array ? [.. af.EnumerateArray().Select(x => x.GetInt32())] : [];

    private static int? DetailInt(JsonElement annotation, string key) =>
        Detail(annotation, key) is { ValueKind: JsonValueKind.Number } v ? v.GetInt32() : null;

    private static int[] DetailInts(JsonElement annotation, string key)
    {
        if (!annotation.TryGetProperty("details", out var details)) return [];
        foreach (var d in details.EnumerateArray())
            if (Str(d, "key") == key && d.TryGetProperty("valueInt32", out var v) && v.ValueKind == JsonValueKind.Array)
                return [.. v.EnumerateArray().Select(x => x.GetInt32())];
        return [];
    }

    private static JsonElement? Detail(JsonElement annotation, string key)
    {
        if (!annotation.TryGetProperty("details", out var details)) return null;
        foreach (var d in details.EnumerateArray())
        {
            if (Str(d, "key") != key) continue;
            foreach (var prop in new[] { "valueInt32", "valueString" })
                if (d.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.Array && v.GetArrayLength() > 0) return v[0];
        }
        return null;
    }

    private static int? Value(JsonElement e, string prop) =>
        e.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.Object ? Int(v, "value") ?? 0 : null;

    private static int? Int(JsonElement e, string prop) =>
        e.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetInt32() : null;

    private static string? Str(JsonElement e, string prop) =>
        e.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
}
