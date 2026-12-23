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

// The manager's "要対応" messages and the answer buttons on them.
// Reading: human.Club.MainTeam.Manager.ManagerAllAgendaTasks = [NewsItem], each with NewsTitleString, NewsBodyString,
// NewsItemAction (kind number), DynamicCardId, UniqueId, CanRespond, NewsHasResponded, NewsPersonSender.Name,
// SpeakTo (SpeakToReference), SpeakTo.Actions.ActionsForButtonsList = [{9hWl label, zcpV, sf3p,...}],
// SpeakTo.Actions.PrimaryNpcWithActions = {" J1h" NPC person,...}.
// Answering (recorded on 承諾 / 辞退 / 決定 / キャンセル):
// SendEvent(0x1B, <SpeakTo>, {" J1h": NPC, zcpV, sf3p, BuQp, BuQv, acdt}) — the values of the pressed action.
internal static class Inbox
{
    const uint EvRespond = 0x1B;
    // 要対応 messages sit in two lists: the agenda (offers, meetings...) and the next match (press conferences...)
    static readonly string[] TaskLists = { "human.Club.MainTeam.Manager.ManagerAllAgendaTasks", "human.Club.MainTeam.Manager.ManagerNextMatchTasks" };

    static async Task<List<TypedValue>> AllTasks()
    {
        var res = new List<TypedValue>();
        foreach (var l in TaskLists) res.AddRange(await Items(await Read(l)));
        return res;
    }
    static readonly List<Bindings.ValueChangedCallback> s_keep = new();
    static Il2CppSystem.Object s_owner;
    static string R = "djpi0";
    static int s_seq;
    static void NewRoot() { R = "djpi" + (++s_seq); }

    static Il2CppSystem.ReadOnlySpan<char> Span(string s) =>
        new(new Il2CppInterop.Runtime.InteropTypes.Arrays.Il2CppStructArray<char>(s.ToCharArray()));

    static Task<bool> OnMain(Action a)
    {
        var tcs = new TaskCompletionSource<bool>();
        MainLoop.MainThread.Enqueue(() =>
        {
            try { a(); tcs.TrySetResult(true); }
            catch (Exception e) { Plugin.Log.LogWarning($"inbox: {e.Message}"); tcs.TrySetResult(false); }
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

    static Task SetVar(string name, TypedValue v) => OnMain(() =>
    {
        var bs = GameSubsystems.Get<BindingSubsystem>();
        var sp = Span(name);
        bs.Set(ref sp, TypedValue.CreateCopyFrom(v), Bindings.NodeFlags.Temporary, Bindings.SetFlags.Default);
    });

    static Task Drop() => OnMain(() =>
    {
        var bs = GameSubsystems.Get<BindingSubsystem>();
        var sp = Span(R);
        var root = Bindings.RootKey;
        bs.Remove(ref root, ref sp);
    });

    static async Task<List<TypedValue>> Items(TypedValue list)
    {
        var res = new List<TypedValue>();
        await OnMain(() =>
        {
            var l = list?.Get()?.TryCast<Il2CppSystem.Collections.Generic.List<TypedValue>>();
            for (int i = 0; l != null && i < l.Count; i++) res.Add(TypedValue.CreateCopyFrom(l[i]));
        });
        return res;
    }

    static readonly string[] Fields = { "NewsTitleString", "NewsBodyString", "NewsItemAction", "DynamicCardId", "UniqueId", "CanRespond", "NewsHasResponded", "NewsPersonSender.Name", "SpeakTo.Actions.ActionsForButtonsList" };

    sealed class Item
    {
        public double id; public string title; public string body; public double kind; public double card;
        public bool canRespond; public bool responded; public string from;
        public List<(string label, object zcpV, object sf3p)> buttons = new();
    }

    static Item Parse(Dictionary<string, object> r, string p)
    {
        var it = new Item
        {
            id = r.GetValueOrDefault(p + "UniqueId") is double d ? d : -1,
            title = r.GetValueOrDefault(p + "NewsTitleString")?.ToString(),
            body = r.GetValueOrDefault(p + "NewsBodyString")?.ToString(),
            kind = r.GetValueOrDefault(p + "NewsItemAction") is double k ? k : -1,
            card = r.GetValueOrDefault(p + "DynamicCardId") is double c ? c : -1,
            canRespond = r.GetValueOrDefault(p + "CanRespond") is bool cr && cr,
            responded = r.GetValueOrDefault(p + "NewsHasResponded") is bool hr && hr,
            from = r.GetValueOrDefault(p + "NewsPersonSender.Name")?.ToString(),
        };
        if (r.GetValueOrDefault(p + "SpeakTo.Actions.ActionsForButtonsList") is List<object> bl)
            foreach (var b in bl.OfType<Dictionary<string, object>>())
                it.buttons.Add((b.GetValueOrDefault("9hWl")?.ToString(), b.GetValueOrDefault("zcpV"), b.GetValueOrDefault("sf3p")));
        return it;
    }

    static object Json(Item i) => new
    {
        i.id, i.title, i.from, i.kind, i.card, i.canRespond, i.responded,
        body = i.body != null && i.body.Length > 300 ? i.body.Substring(0, 300) + "…" : i.body,
        buttons = i.buttons.Select(b => new { b.label, b.zcpV, b.sf3p }).ToList(),
    };

    static readonly JsonSerializerOptions s_opt = new() { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    // FM's 「進行」 button (recorded: SendEvent(0x0D, <GameReference>, null)); 「結果のみ即表示」 = "pmrs" 0x706D7273, same target. Research use: advancing a test save.
    internal static async Task<string> Continue(uint ev = 0x0D)
    {
        var gis = RequestHooks.Subsystem;
        if (gis == null) return "no GameInteropSubsystem";
        var game = await Read("game");
        if (game == null) return "no game";
        InteropReference gref = null;
        await OnMain(() => gref = (Conv.ToObject(game) as RefBox)?.Ref);
        if (gref == null) return "no game reference";
        await OnMain(() => gis.SendEvent(ev, gref, TypedValue.Null));
        return "sent";
    }

    // Every message waiting for the manager, with its buttons.
    internal static async Task<string> List()
    {
        var rows = new List<object>();
        NewRoot();
        try
        {
            var items = await AllTasks();
            for (int i = 0; i < items.Count; i++)
            {
                var n = $"{R}.n{i}";
                await SetVar(n, items[i]);
                var (r, _) = await Probe.Query(null, Fields.Select(f => n + "." + f), 6);
                rows.Add(Json(Parse(r, n + ".")));
            }
        }
        finally { await Drop(); }
        return JsonSerializer.Serialize(rows, s_opt);
    }

    // Presses the button `label` on the message `id` (UniqueId). dryRun: builds the event but does not send it.
    internal static async Task<string> Respond(long id, string label, bool dryRun)
    {
        var gis = RequestHooks.Subsystem;
        if (gis == null) return "no GameInteropSubsystem";
        NewRoot();
        try
        {
            var items = await AllTasks();
            string n = null;
            for (int i = 0; i < items.Count && n == null; i++)
            {
                var c = $"{R}.n{i}";
                await SetVar(c, items[i]);
                var (r0, _) = await Probe.Query(null, new[] { c + ".UniqueId" }, 6);
                if (r0.GetValueOrDefault(c + ".UniqueId") is double d && (long)d == id) n = c;
            }
            if (n == null) return $"message {id} not waiting";
            // one hop per read, each result kept as its own variable (multi-hop reads on temporaries came back empty)
            var speakTo = await Read(n + ".SpeakTo");
            TypedValue primary = null, buttons = null;
            if (speakTo != null)
            {
                await SetVar(R + ".s", speakTo);
                var acts = await Read(R + ".s.Actions");
                if (acts != null)
                {
                    await SetVar(R + ".a", acts);
                    primary = await Read(R + ".a.PrimaryNpcWithActions");
                    buttons = await Read(R + ".a.ActionsForButtonsList");
                }
            }
            // the same buttons sit inside the NPC record: PrimaryNpcWithActions.acti.Wqt6
            if (buttons == null && primary != null)
                await OnMain(() =>
                {
                    var pr = primary.Get()?.TryCast<Record>();
                    var acti = pr != null && pr.ContainsKey(Conv.FourCC("acti")) ? pr[Conv.FourCC("acti")]?.Get()?.TryCast<Record>() : null;
                    if (acti != null && acti.ContainsKey(Conv.FourCC("Wqt6"))) buttons = TypedValue.CreateCopyFrom(acti[Conv.FourCC("Wqt6")]);
                });
            if (speakTo == null || primary == null || buttons == null)
                return $"missing: speakTo={speakTo != null} primary={primary != null} buttons={buttons != null} ({n})";

            InteropReference sref = null; TypedValue data = null; string err = null; var labels = new List<string>();
            await OnMain(() =>
            {
                sref = (Conv.ToObject(speakTo) as RefBox)?.Ref;
                var l = buttons.Get()?.TryCast<Il2CppSystem.Collections.Generic.List<TypedValue>>();
                Record act = null;
                for (int i = 0; l != null && i < l.Count; i++)
                {
                    var rec = l[i]?.Get()?.TryCast<Record>();
                    if (rec == null) continue;
                    var lab = Conv.ToObject(rec[Conv.FourCC("9hWl")])?.ToString();
                    labels.Add(lab);
                    if (lab == label) act = rec;
                }
                if (act == null) { err = $"no button '{label}' (have: {string.Join(" / ", labels)})"; return; }
                // the event data: a copy of the NPC record, cut down to the NPC, then the pressed action's values
                data = TypedValue.CreateCopyFrom(primary);
                var dr = data.Get()?.TryCast<Record>();
                if (dr == null) { err = "npc record missing"; return; }
                var keep = Conv.FourCC(" J1h");
                var drop = new List<uint>();
                foreach (var kv in dr) if (kv.Key != keep) drop.Add(kv.Key);
                foreach (var k in drop) dr.Remove(k);
                foreach (var f in new[] { "zcpV", "sf3p", "BuQp", "BuQv", "acdt" })
                {
                    var key = Conv.FourCC(f);
                    if (act.ContainsKey(key)) dr[key] = TypedValue.CreateCopyFrom(act[key]);
                }
            });
            if (err != null) return err;
            if (sref == null || data == null) return "reference missing";
            var shown = JsonSerializer.Serialize(Conv.Jsonable(Conv.ToObject(data)), s_opt);
            if (dryRun) return $"dry run: 0x1B to {Conv.ToObject(speakTo)} data={shown}";
            await OnMain(() => gis.SendEvent(EvRespond, sref, data));
            await Task.Delay(1000);
            // confirm from a fresh root: reading under the same root returns the earlier value
            await Drop();
            NewRoot();
            var still = false;
            var again = await AllTasks();
            for (int i = 0; i < again.Count && !still; i++)
            {
                var c = $"{R}.n{i}";
                await SetVar(c, again[i]);
                var (r1, _) = await Probe.Query(null, new[] { c + ".UniqueId", c + ".NewsHasResponded" }, 6);
                still = r1.GetValueOrDefault(c + ".UniqueId") is double d && (long)d == id && !(r1.GetValueOrDefault(c + ".NewsHasResponded") is bool h && h);
            }
            Plugin.Log.LogInfo($"inbox: {id} '{label}' → {(still ? "still waiting" : "answered")}");
            return $"{(still ? "sent, still waiting" : "ok")}: '{label}' on {id}, data={shown}";
        }
        finally { await Drop(); }
    }
}
