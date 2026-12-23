using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using SI.Bindable;
using SI.Core;
using SI.Interop;
using Key = SI.Bindable.Bindings.Key;

namespace DirectorJP;

// Research: a squad player's menu actions (移籍リストに掲載, …), read the way the player menu builds them, and sent the
// way the menu sends them: SendEvent(0x2C, action, action.itms) with the context "Records" = [player].
internal static class Actions
{
    const uint EvRunAction = 0x2C;
    static readonly List<Bindings.ValueChangedCallback> s_keep = new();
    static Il2CppSystem.Object s_owner;

    static Il2CppSystem.ReadOnlySpan<char> Span(string s) =>
        new(new Il2CppInterop.Runtime.InteropTypes.Arrays.Il2CppStructArray<char>(s.ToCharArray()));

    static Task<bool> OnMain(Action a)
    {
        var tcs = new TaskCompletionSource<bool>();
        MainLoop.MainThread.Enqueue(() =>
        {
            try { a(); tcs.TrySetResult(true); }
            catch (Exception e) { Plugin.Log.LogWarning($"actions: {e.Message}"); tcs.TrySetResult(false); }
        });
        return tcs.Task;
    }

    static Task<TypedValue> Read(string path, int seconds = 8)
    {
        var tcs = new TaskCompletionSource<TypedValue>();
        MainLoop.MainThread.Enqueue(() =>
        {
            try
            {
                var bs = GameSubsystems.Get<BindingSubsystem>();
                s_owner ??= new Il2CppSystem.Object();
                var sp = Span(path);
                var cb = (Bindings.ValueChangedCallback)(Action<Key, TypedValue>)((k, v) =>
                {
                    TypedValue copy = null;
                    try { if (v != null && !v.IsNull) copy = TypedValue.CreateCopyFrom(v); } catch { }
                    tcs.TrySetResult(copy);
                });
                s_keep.Add(cb);
                bs.BindOneShot(ref sp, s_owner, cb);
            }
            catch (Exception e) { tcs.TrySetException(e); }
        });
        return Task.WhenAny(tcs.Task, Task.Delay(seconds * 1000)).ContinueWith(t => tcs.Task.IsCompletedSuccessfully ? tcs.Task.Result : null);
    }

    static void SetVar(string name, TypedValue v)
    {
        var bs = GameSubsystems.Get<BindingSubsystem>();
        var sp = Span(name);
        bs.Set(ref sp, v, Bindings.NodeFlags.Temporary, Bindings.SetFlags.Default);
    }

    static void Drop()
    {
        var bs = GameSubsystems.Get<BindingSubsystem>();
        var sp = Span("djpa");
        var root = Bindings.RootKey;
        bs.Remove(ref root, ref sp);
    }

    // Sets djpa.p = the squad player named `name` and djpa.Records = [that player]. Returns false if not found.
    static async Task<bool> Prepare(string name, string[] recordVars = null)
    {
        // the squad fetch's own player entries (reading the team's Players again answered with an empty list)
        var team = await Read("human.Club.MainTeam");
        List<TypedValue> players = null;
        await OnMain(() => players = Fetch.LastPlayers.ToList());
        if (team == null || players == null || players.Count == 0) return false;
        await OnMain(() => SetVar("djpa.team", TypedValue.CreateCopyFrom(team)));
        for (int i = 0; i < players.Count; i++)
        {
            var pi = players[i];
            await OnMain(() => SetVar("djpa.team.x", TypedValue.CreateCopyFrom(pi)));
            var (r, _) = await Probe.Query(null, new[] { "djpa.team.x.Name" }, 5);
            var nm = r.GetValueOrDefault("djpa.team.x.Name")?.ToString();
            if (nm == null || !(nm == name || nm.Contains(name))) continue;
            return await OnMain(() =>
            {
                var recs = TypedValue.CreateCopyFrom(players.Count > 0 ? team : team); // placeholder, replaced below
                SetVar("djpa.team.p", TypedValue.CreateCopyFrom(pi));
            }) && await SetRecords(pi, recordVars ?? new[] { "djpa.Records" });
        }
        return false;
    }

    // context "Records" = [player]: a list value built from a copy of the draft-independent Scouts-style list
    static async Task<bool> SetRecords(TypedValue player, string[] names)
    {
        var anyList = await Read("human.Club.MainTeam.StaffScoutList"); // any list of people, emptied and refilled
        return await OnMain(() =>
        {
            if (anyList == null) throw new Exception("no list to copy");
            var recs = TypedValue.CreateCopyFrom(anyList);
            var rl = recs.Get().TryCast<Il2CppSystem.Collections.Generic.List<TypedValue>>();
            rl.Clear();
            rl.Add(TypedValue.CreateCopyFrom(player));
            foreach (var nm in names) SetVar(nm, TypedValue.CreateCopyFrom(recs));
        });
    }

    internal sealed class ListReq
    {
        public string player { get; set; }
        public string[] bases { get; set; } = { "djpa.game", "djpa.team.p" };   // where "<base>.Actions.<list>" is read
        public string[] recordVars { get; set; } = { "djpa.Records", "djpa.game.records", "djpa.records" };
        public string[] lists { get; set; } = { "AllActions", "ActionsForDropdown", "QuickActions", "ActionsForButtonsList" };
        public string[] fields { get; set; } = { "ActionTitle", "ActionID", "ActionTag", "itms" };
    }

    internal static async Task<string> List(string body)
    {
        ListReq req;
        try { req = JsonSerializer.Deserialize<ListReq>(body); } catch (Exception e) { return "bad json: " + e.Message; }
        try
        {
            if (!await Prepare(req.player, req.recordVars)) return "player not found";
            var game = await Read("game");
            if (game != null) await OnMain(() => SetVar("djpa.game", TypedValue.CreateCopyFrom(game)));
            var res = new List<object>();
            foreach (var b in req.bases)
                foreach (var listName in req.lists)
                {
                    var lt = await Read(b + ".Actions." + listName);
                    int n = 0;
                    await OnMain(() => n = lt?.Get()?.TryCast<Il2CppSystem.Collections.Generic.List<TypedValue>>()?.Count ?? 0);
                    res.Add(new { path = b + ".Actions." + listName, count = n });
                    for (int i = 0; i < Math.Min(n, 40); i++)
                    {
                        await OnMain(() => SetVar("djpa.a", TypedValue.CreateCopyFrom(lt.Get().TryCast<Il2CppSystem.Collections.Generic.List<TypedValue>>()[i])));
                        var (r, _) = await Probe.Query(null, new[] { "djpa.a" }.Concat(req.fields.Select(f => "djpa.a." + f)), 5);
                        res.Add(new { path = b + ".Actions." + listName, i, values = r.ToDictionary(kv => kv.Key.Replace("djpa.a.", ""), kv => kv.Value) });
                    }
                }
            return JsonSerializer.Serialize(res, new JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
        }
        finally { await OnMain(Drop); }
    }

    // One menu action by its key (e.g. "69516C39" = 移籍ステータス), read the way the player menu does:
    // djpa.game = game, djpa.game.records = [player], then djpa.game.Actions.<key> and its "itms" (the data it sends).
    // run = true sends it (SendEvent 0x2C, the same call the menu makes) — this changes the game.
    internal static async Task<string> One(string player, string key, bool run)
    {
        var gis = RequestHooks.Subsystem;
        try
        {
            TypedValue pl = null;
            // any player by his reference as the game gave it, numbers only ("825307168:28,1198877028:<ctx>,1685218662:<id>"),
            // e.g. to ask the scouts to watch a player of another club (PersonScoutPlayersClub, key 57717A45); else a squad player by name
            if (player != null && player.StartsWith("825307168:"))
            {
                await OnMain(() => { var r = Relay.MakeRef(player); if (r != null) pl = TypedValue.Create(r); });
                if (pl == null) return "bad player reference";
                await OnMain(() => SetVar("djpa.team.p", TypedValue.CreateCopyFrom(pl)));
            }
            else
            {
                if (!await Prepare(player, Array.Empty<string>())) return "player not found";
                pl = await Read("djpa.team.p");
            }
            var game = await Read("game");
            if (game == null || pl == null) return "no game / player";
            await OnMain(() => SetVar("djpa.game", TypedValue.CreateCopyFrom(game)));
            await SetRecords(pl, new[] { "djpa.game.records", "djpa.records" });
            await Task.Delay(300);
            // the actions are a record keyed by FourCC; a path to one key did not answer, so take it out in code
            var actions = await Read("djpa.game.Actions");
            uint want = key.Length == 4 ? (uint)(key[0] << 24 | key[1] << 16 | key[2] << 8 | key[3]) : Convert.ToUInt32(key, 16);
            bool found = false;
            await OnMain(() =>
            {
                var rec = actions?.Get()?.TryCast<Record>();
                if (rec == null) return;
                foreach (var kv in rec)
                    if (kv.Key == want) { SetVar("djpa.act", TypedValue.CreateCopyFrom(kv.Value)); found = true; break; }
            });
            if (!found) return "action " + key + " not in game.Actions";
            string P = "djpa.act";
            var (r, _) = await Probe.Query(null, new[] { "djpa.game.Actions", P, P + ".ActionTitle", P + ".itms", "djpa.team.p.Name", "djpa.team.p.TransferStatusDetails.TransferStatusDescription.Text" }, 6);
            object sentInfo = null;
            if (run)
            {
                if (gis == null) return "no GameInteropSubsystem";
                var actTv = await Read(P);
                var data = await Read(P + ".itms");
                if (actTv == null || data == null) sentInfo = "action or data missing";
                else
                {
                    InteropReference target = null;
                    await OnMain(() => target = (Conv.ToObject(actTv) as RefBox)?.Ref);
                    var ok = target != null && await OnMain(() => gis.SendEvent(EvRunAction, target, data));
                    await Task.Delay(1200);
                    var (after, _) = await Probe.Query(null, new[] { "djpa.team.p.TransferStatusDetails.TransferStatusDescription.Text" }, 6);
                    sentInfo = new { sent = ok, statusAfter = after.Values.FirstOrDefault() };
                    Plugin.Log.LogInfo($"actions: {key} for {player}: {(ok ? "sent" : "failed")}");
                }
            }
            return JsonSerializer.Serialize(new { read = r, run = sentInfo }, new JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
        }
        finally { await OnMain(Drop); }
    }

    // Sends action #index of the player's list (as from List) the way the menu does. Changes the game.
    internal static async Task<string> Run(string player, string listName, int index, string basePath = "djpa.game")
    {
        var gis = RequestHooks.Subsystem;
        if (gis == null) return "no GameInteropSubsystem";
        try
        {
            if (!await Prepare(player, new[] { "djpa.Records", "djpa.game.records", "djpa.records" })) return "player not found";
            var game = await Read("game");
            if (game != null) await OnMain(() => SetVar("djpa.game", TypedValue.CreateCopyFrom(game)));
            var lt = await Read(basePath + ".Actions." + listName);
            TypedValue action = null;
            await OnMain(() =>
            {
                var l = lt?.Get()?.TryCast<Il2CppSystem.Collections.Generic.List<TypedValue>>();
                if (l != null && index < l.Count) { action = TypedValue.CreateCopyFrom(l[index]); SetVar("djpa.a", TypedValue.CreateCopyFrom(l[index])); }
            });
            if (action == null) return "no such action";
            var data = await Read("djpa.a.itms");
            if (data == null) return "action has no data";
            InteropReference target = null;
            await OnMain(() => target = (Conv.ToObject(action) as RefBox)?.Ref);
            if (target == null) return "action is not a reference";
            var sent = await OnMain(() => gis.SendEvent(EvRunAction, target, data));
            Plugin.Log.LogInfo($"actions: ran {listName}[{index}] for {player}: {(sent ? "sent" : "failed")}");
            await Task.Delay(800);
            var (r, _) = await Probe.Query(new List<Probe.VarSpec> { new() { name = "djpq.y", from = "djpa.team.p" } }, new[] { "djpq.y.TransferStatusDetails.TransferStatusDescription.Text", "djpq.y.LoanStatusDetails.TransferStatusDescription.Text" }, 5);
            return JsonSerializer.Serialize(new { sent, after = r }, new JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
        }
        finally { await OnMain(Drop); }
    }
}
