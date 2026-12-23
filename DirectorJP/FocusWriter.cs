using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using SI.Bindable;
using SI.Core;
using SI.Interop;
using Key = SI.Bindable.Bindings.Key;

namespace DirectorJP;

// Creates a recruitment focus the way the 採用 screen does, replaying the events recorded:
// draft = human.ScoutingInfo.NewRecruitmentFocus (RecruitmentFocusItemReference, UniqueId -1)
// 4pG4 to draft, data = an item of draft.PositionsList (toggles that position)
// I1mM to draft, data = 1 (editor step; not sent unless asked)
// 0x37 to draft, data = null (create)
// Every event goes through GameInteropSubsystem.SendEvent, the same call the UI makes. Main-thread work only.
internal static class FocusWriter
{
    const uint EvTogglePosition = 0x34704734; // "4pG4"
    const uint EvStep = 0x49316D4D;           // "I1mM"
    const uint EvCreate = 0x37;
    const uint TickKey = 0x7469636B; // "tick"

    static readonly List<Bindings.ValueChangedCallback> s_keep = new();
    static Il2CppSystem.Object s_owner;

    static Il2CppSystem.ReadOnlySpan<char> Span(string s) =>
        new(new Il2CppInterop.Runtime.InteropTypes.Arrays.Il2CppStructArray<char>(s.ToCharArray()));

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

    static Task<bool> OnMain(Action a)
    {
        var tcs = new TaskCompletionSource<bool>();
        MainLoop.MainThread.Enqueue(() =>
        {
            try { a(); tcs.TrySetResult(true); }
            catch (Exception e) { Plugin.Log.LogWarning($"focus: {e.Message}"); tcs.TrySetResult(false); }
        });
        return tcs.Task;
    }

    // Research: send one event to the draft (data: int, or null). Nothing is created unless the event is "create".
    internal static async Task<string> TestEvent(uint id, int? data)
    {
        var gis = RequestHooks.Subsystem;
        if (gis == null) return "GameInteropSubsystem not seen yet";
        var draftTv = await Read("human.ScoutingInfo.NewRecruitmentFocus");
        if (draftTv == null) return "no draft";
        InteropReference draft = null;
        await OnMain(() => draft = (Conv.ToObject(draftTv) as RefBox)?.Ref);
        if (draft == null) return "draft is not a reference";
        var ok = await OnMain(() => gis.SendEvent(id, draft, data.HasValue ? TypedValue.Create(data.Value) : TypedValue.Null));
        return ok ? "sent" : "failed";
    }

    const uint EvComplete = 0x35; // to the club's ScoutingInfo, data = the focus's UniqueId (recorded)

    // 「完了」 a recruitment focus, as the trash button of FM's focus list does (moves it to the 完了 tab).
    internal static async Task<string> Complete(int id)
    {
        var gis = RequestHooks.Subsystem;
        if (gis == null) return "GameInteropSubsystem not seen yet";
        var tv = await Read("human.ScoutingInfo");
        if (tv == null) return "no ScoutingInfo";
        InteropReference si = null;
        await OnMain(() => si = (Conv.ToObject(tv) as RefBox)?.Ref);
        if (si == null) return "ScoutingInfo is not a reference";
        var ok = await OnMain(() => gis.SendEvent(EvComplete, si, TypedValue.Create(id)));
        Plugin.Log.LogInfo($"focus: complete {id} {(ok ? "sent" : "failed")}");
        return ok ? "ok" : "failed";
    }

    // ---------- research: try writes / events on the draft (nothing is created) ----------
    internal sealed class TryOp
    {
        public string prop { get; set; }      // draft property to write (by key, UpdateHandler) …
        public string ev { get; set; }        // … or an event FourCC / hex id to send to the draft
        public int? @int { get; set; }
        public bool? @bool { get; set; }
        public string tree { get; set; }      // value = the "ptvl" of the leaf named "name" anywhere in this path's (nested) list
        public bool leaf { get; set; }        // with tree: the whole list item instead of its "ptvl"
        public string list { get; set; }      // value = item "index" of this path's list (raw)
        public string name { get; set; }
        public int index { get; set; }
    }
    internal sealed class TryReq { public List<TryOp> ops { get; set; } = new(); public List<string> read { get; set; } = new(); }

    static TypedValue FindLeaf(TypedValue tv, string name, int depth = 0)
    {
        if (tv == null || depth > 8) return null;
        var obj = tv.Get();
        var list = obj?.TryCast<Il2CppSystem.Collections.Generic.List<TypedValue>>();
        if (list != null)
        {
            for (int i = 0; i < list.Count; i++) { var f = FindLeaf(list[i], name, depth + 1); if (f != null) return f; }
            return null;
        }
        var rec = obj?.TryCast<Record>();
        if (rec == null) return null;
        TypedValue label = null, value = null;
        foreach (var kv in rec)
        {
            var k = Conv.FourCCName(kv.Key).Trim();
            if (k == "qvJ6" || k == "name") label = kv.Value;
            else if (k == "ptvl") value = kv.Value;
        }
        if (label != null && value != null && Conv.ToObject(label)?.ToString() == name && !value.IsNull) return TypedValue.CreateCopyFrom(value);
        foreach (var kv in rec) { var f = FindLeaf(kv.Value, name, depth + 1); if (f != null) return f; }
        return null;
    }

    // The list element (record) whose label is "name", anywhere in a nested dropdown list — the screen writes the whole item.
    static TypedValue FindLeafRecord(TypedValue tv, string name, int depth = 0)
    {
        if (tv == null || depth > 8) return null;
        var obj = tv.Get();
        var list = obj?.TryCast<Il2CppSystem.Collections.Generic.List<TypedValue>>();
        if (list != null)
        {
            for (int i = 0; i < list.Count; i++)
            {
                var rec = list[i]?.Get()?.TryCast<Record>();
                if (rec != null)
                {
                    TypedValue label = null, value = null;
                    foreach (var kv in rec)
                    {
                        var k = Conv.FourCCName(kv.Key).Trim();
                        if (k == "qvJ6" || k == "name") label = kv.Value;
                        else if (k == "ptvl") value = kv.Value;
                    }
                    if (label != null && value != null && !value.IsNull && Conv.ToObject(label)?.ToString() == name) return TypedValue.CreateCopyFrom(list[i]);
                }
                var f = FindLeafRecord(list[i], name, depth + 1);
                if (f != null) return f;
            }
            return null;
        }
        var r2 = obj?.TryCast<Record>();
        if (r2 == null) return null;
        foreach (var kv in r2) { var f = FindLeafRecord(kv.Value, name, depth + 1); if (f != null) return f; }
        return null;
    }

    static TypedValue FindGroupChildren(TypedValue value, string label)
    {
        var rows = value?.Get()?.TryCast<Il2CppSystem.Collections.Generic.List<TypedValue>>();
        if (rows == null) return null;
        uint rowKey = Conv.FourCC("RowD"), childrenKey = Conv.FourCC("4E3T"), labelKey = Conv.FourCC("qvJ6");
        for (int i = 0; i < rows.Count; i++)
        {
            var entry = rows[i]?.Get()?.TryCast<Record>();
            if (entry == null || !entry.ContainsKey(rowKey) || !entry.ContainsKey(childrenKey)) continue;
            var row = entry[rowKey]?.Get()?.TryCast<Record>();
            if (row != null && row.ContainsKey(labelKey) && Conv.ToObject(row[labelKey]) as string == label)
                return entry[childrenKey];
        }
        return null;
    }

    // Write one draft property the way a bound control does: through a copy of the draft read just now.
    static async Task<bool> WriteProp(string prop, TypedValue value)
    {
        var fresh = await Read(Draft);
        if (fresh == null) return false;
        var ok = await OnMain(() =>
        {
            var bs = GameSubsystems.Get<BindingSubsystem>();
            var sp = Span("djpw.w");
            bs.Set(ref sp, TypedValue.CreateCopyFrom(fresh), Bindings.NodeFlags.Temporary, Bindings.SetFlags.Default);
            var sp2 = Span("djpw.w." + prop);
            var k = bs.Create(ref sp2, Bindings.NodeFlags.None);
            bs.Set(ref k, value ?? TypedValue.Null, Bindings.SetFlags.UpdateHandler);
        });
        await Task.Delay(400);
        await OnMain(() => { var bs = GameSubsystems.Get<BindingSubsystem>(); var sp = Span("djpw.w"); var root = Bindings.RootKey; bs.Remove(ref root, ref sp); });
        return ok;
    }

    // A person from a list of people (e.g. the club's scouts), matched by name. Returns the raw list element.
    static async Task<TypedValue> PersonByName(string listPath, string name)
    {
        var listTv = await Read(listPath);
        int n = 0;
        await OnMain(() => n = listTv?.Get()?.TryCast<Il2CppSystem.Collections.Generic.List<TypedValue>>()?.Count ?? 0);
        for (int i = 0; i < Math.Min(n, 40); i++)
        {
            var (r, _) = await Probe.Query(new List<Probe.VarSpec> { new() { name = "djpq.s", from = listPath, index = i } }, new[] { "djpq.s.Name" }, 5);
            var nm = r.GetValueOrDefault("djpq.s.Name")?.ToString();
            if (nm != null && (nm == name || nm.Contains(name) || name.Contains(nm)))
            {
                TypedValue res = null;
                await OnMain(() => { var l = listTv.Get().TryCast<Il2CppSystem.Collections.Generic.List<TypedValue>>(); res = TypedValue.CreateCopyFrom(l[i]); });
                return res;
            }
        }
        return null;
    }

    // [person, …] as the list value the screen writes (a copy of the draft's current list with the people appended)
    static async Task<TypedValue> ListOf(string currentPath, List<TypedValue> items)
    {
        var cur = await Read(currentPath);
        TypedValue res = null;
        await OnMain(() =>
        {
            if (cur == null) return;
            res = TypedValue.CreateCopyFrom(cur);
            var l = res.Get()?.TryCast<Il2CppSystem.Collections.Generic.List<TypedValue>>();
            if (l == null) { res = null; return; }
            l.Clear();
            foreach (var it in items) l.Add(it);
        });
        return res;
    }

    static uint EventId(string s)
    {
        if (s.Length == 4) return (uint)(s[0] << 24 | s[1] << 16 | s[2] << 8 | s[3]);
        return Convert.ToUInt32(s, 16);
    }

    internal static async Task<string> Try(string body)
    {
        TryReq req;
        try { req = System.Text.Json.JsonSerializer.Deserialize<TryReq>(body); } catch (Exception e) { return "bad json: " + e.Message; }
        var gis = RequestHooks.Subsystem;
        var log = new List<string>();
        foreach (var op in req.ops)
        {
            TypedValue val = null;
            if (op.@int.HasValue) val = TypedValue.Create(op.@int.Value);
            else if (op.@bool.HasValue) val = TypedValue.Create(op.@bool.Value);
            else if (op.tree != null)
            {
                var t = await Read(op.tree);
                await OnMain(() => val = op.leaf ? FindLeafRecord(t, op.name) : FindLeaf(t, op.name));
                if (val == null) { log.Add($"{op.name}: not found in {op.tree}"); continue; }
            }
            else if (op.list != null)
            {
                var t = await Read(op.list);
                await OnMain(() =>
                {
                    var l = t?.Get()?.TryCast<Il2CppSystem.Collections.Generic.List<TypedValue>>();
                    if (l != null && op.index < l.Count) val = TypedValue.CreateCopyFrom(l[op.index]);
                });
                if (val == null) { log.Add($"{op.list}[{op.index}]: none"); continue; }
            }
            var fresh = await Read(Draft);
            if (fresh == null) { log.Add("no draft"); break; }
            if (op.prop != null)
            {
                var v = val;
                var ok = await OnMain(() =>
                {
                    var bs = GameSubsystems.Get<BindingSubsystem>();
                    var sp = Span("djpw.t");
                    bs.Set(ref sp, TypedValue.CreateCopyFrom(fresh), Bindings.NodeFlags.Temporary, Bindings.SetFlags.Default);
                    var sp2 = Span("djpw.t." + op.prop);
                    var k = bs.Create(ref sp2, Bindings.NodeFlags.None);
                    bs.Set(ref k, v ?? TypedValue.Null, Bindings.SetFlags.UpdateHandler);
                });
                await Task.Delay(500);
                await OnMain(() => { var bs = GameSubsystems.Get<BindingSubsystem>(); var sp = Span("djpw"); var root = Bindings.RootKey; bs.Remove(ref root, ref sp); });
                log.Add($"set {op.prop} {(ok ? "ok" : "failed")}");
            }
            else if (op.ev != null && gis != null)
            {
                InteropReference draft = null;
                await OnMain(() => draft = (Conv.ToObject(fresh) as RefBox)?.Ref);
                var v = val;
                var ok = await OnMain(() => gis.SendEvent(EventId(op.ev), draft, v ?? TypedValue.Null));
                await Task.Delay(400);
                log.Add($"event {op.ev} {(ok ? "sent" : "failed")}");
            }
        }
        var (r, _) = await Probe.Query(null, req.read.Select(p => Draft + "." + p), 8);
        var res = r.ToDictionary(kv => kv.Key.Replace(Draft + ".", ""), kv => kv.Value);
        return System.Text.Json.JsonSerializer.Serialize(new { log, read = res },
            new System.Text.Json.JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
    }

    internal sealed class Spec
    {
        public int[] posi { get; set; } = Array.Empty<int>(); // planner / focus position bits, e.g. 1 = GK, 8192 = AM (C)
        public bool anyPosition { get; set; }
        public int? minAge { get; set; }
        public int? maxAge { get; set; }
        public double? ability { get; set; }    // minimum current ability, stars 0.5..5
        public double? potential { get; set; }  // minimum potential ability, stars 0.5..5
        public int? priority { get; set; }      // 0 = 最優先, 1 = スタンダード, 2 = 継続
        public bool dryRun { get; set; }        // build the draft but do not create
        public string[] areas { get; set; }     // regions / countries / competitions by their names in the dropdown (e.g. "Premier League", "ドイツ", "ヨーロッパ")
        public string competitionCountry { get; set; } // limit competition names to this country in the FM dropdown
        public string[] areaCountries { get; set; }    // the same, one for each of areas (several countries' U-19 in one focus)
        public string[] scouts { get; set; }    // the club's scouts by name; none = FM assigns
        public string role { get; set; }        // in-possession role name (from the role list of the chosen positions)
        public string oopRole { get; set; }     // out-of-possession role name
        public bool? includeScouted { get; set; } // 「他の採用フォーカスで見つけた結果を含む」
        public string name { get; set; }          // 「採用フォーカスの名前」(最大25文字), written last (positions rename it)
        // research knobs (defaults = current best guess)
        public string order { get; set; } = "wap";
        public bool step { get; set; } = true;
        public bool readBack { get; set; } = true;
        public string posSource { get; set; } = "var";
        public bool forceToggle { get; set; }
        public bool explicitTick { get; set; } = false;
        public bool deselectAll { get; set; } = true;
        public bool dropWriteVar { get; set; } = true;
    }

    const string Draft = "human.ScoutingInfo.NewRecruitmentFocus";
    const uint EvAbility = 0x5A6F664C;   // "ZofL": 1 = up one half-star, 0 = down
    const uint EvPotential = 0x5553376E; // "US7n": 1 = up, 0 = down
    const uint EvPriority = 0x74566864;  // "tVhd": data = priority

    // The focus records ability as 10 + 2 x stars (2 stars = 14, 2.5 = 15).
    static async Task<double?> Stars(string prop)
    {
        var tv = await Read(Draft + "." + prop);
        double? res = null;
        if (tv != null) await OnMain(() => { if (Conv.ToObject(tv) is Dictionary<string, object> d && d.TryGetValue("MinV", out var v) && v is double x) res = (x - 10) / 2; });
        return res;
    }

    static void SetInt(string path, int value)
    {
        var bs = GameSubsystems.Get<BindingSubsystem>();
        var sp = Span(path);
        var k = bs.Create(ref sp, Bindings.NodeFlags.None);
        bs.Set(ref k, TypedValue.Create(value), Bindings.SetFlags.UpdateHandler);
    }

    // FM's filter texts, in a game shown in Japanese or in English
    static bool AnyPositionText(string filters) => filters.StartsWith("すべて") || filters.StartsWith("Any");
    static bool HasAges(string filters, int lo, int hi)
        => filters.Contains($"年齢：{lo} - {hi}") || System.Text.RegularExpressions.Regex.IsMatch(filters, $@"Age: {lo} ?- ?{hi}\b");

    static async Task<string> Filters()
    {
        var f = await Read(Draft + ".RecruitmentFocusFiltersList");
        var p = await Read(Draft + ".Priority");
        string t = null;
        await OnMain(() => t = (Conv.FilterText(Conv.ToObject(f)) ?? "?") + " prio=" + (p == null ? "?" : Conv.ToObject(p)));
        return t;
    }

    static void SetBool(string path, bool value)
    {
        var bs = GameSubsystems.Get<BindingSubsystem>();
        var sp = Span(path);
        var k = bs.Create(ref sp, Bindings.NodeFlags.None);
        bs.Set(ref k, TypedValue.Create(value), Bindings.SetFlags.UpdateHandler);
    }

    // Builds the draft focus from spec and creates it. Returns a short log.
    // Right after a save is loaded the draft is not ready on the first try: run again (everything is re-applied).
    internal static async Task<string> Create(Spec spec)
    {
        string r = null;
        for (int i = 0; i < 3; i++)
        {
            r = await CreateOnce(spec);
            if (r != "no PositionsList" && r != "no draft") break;
            await Task.Delay(1500);
        }
        return r;
    }

    static async Task<string> CreateOnce(Spec spec)
    {
        var gis = RequestHooks.Subsystem;
        if (gis == null) return "GameInteropSubsystem not seen yet";
        if (spec == null || (!spec.anyPosition && (spec.posi == null || spec.posi.Length == 0))) return "no position";
        var draftTv = await Read(Draft);
        if (draftTv == null) return "no draft";
        InteropReference draft = null;
        await OnMain(() => draft = (Conv.ToObject(draftTv) as RefBox)?.Ref);
        if (draft == null) return "draft is not a reference";
        var log = new List<string>();
        Task<bool> Ev(uint id, TypedValue v) => OnMain(() => gis.SendEvent(id, draft, v));
        Task SetVar(string name) => OnMain(() =>
        {
            var bs = GameSubsystems.Get<BindingSubsystem>();
            var sp = Span(name);
            bs.Set(ref sp, TypedValue.CreateCopyFrom(draftTv), Bindings.NodeFlags.Temporary, Bindings.SetFlags.Default);
        });
        Task DropVar(string name) => OnMain(() =>
        {
            var bs = GameSubsystems.Get<BindingSubsystem>();
            var sp = Span(name);
            var root = Bindings.RootKey;
            bs.Remove(ref root, ref sp);
        });
        async Task<string> Check() => spec.readBack ? await Filters() : "-";

        async Task<bool> Positions()
        {

            if (spec.posSource != "fresh") await SetVar("djpw.p");
            TypedValue listTv = null;
            var path = spec.posSource == "fresh" ? Draft + ".PositionsList" : "djpw.p.PositionsList";
            for (int w = 0; w < 4 && listTv == null; w++) { listTv = await Read(path); if (listTv == null) await Task.Delay(1000); }
            if (listTv == null) return false;
            var toggles = new List<TypedValue>();
            await OnMain(() =>
            {
                var list = listTv.Get()?.TryCast<Il2CppSystem.Collections.Generic.List<TypedValue>>();
                for (int i = 0; list != null && i < list.Count; i++)
                {
                    if (Conv.ToObject(list[i]) is not Dictionary<string, object> o || o.GetValueOrDefault("Posi") is not double p) continue;
                    bool want = spec.posi.Contains((int)p);
                    bool selected = o.GetValueOrDefault("tick") is double tk && tk > 0;
                    // The game flips the item according to the "tick" it receives (0 → select, 1 → deselect), and the
                    // list we can read keeps old ticks after a focus is created. So every item is sent with the tick
                    // that gives the wanted state: idempotent, whatever the list says.
                    if (spec.explicitTick)
                    {
                        if (!want && !selected && !spec.deselectAll) continue;
                        var copy = TypedValue.CreateCopyFrom(list[i]);
                        var rec = copy.Get()?.TryCast<Record>();
                        if (rec == null) continue;
                        rec[TickKey] = TypedValue.Create(want ? 0 : 1);
                        toggles.Add(copy);
                    }
                    else if (spec.forceToggle ? want : selected != want) toggles.Add(TypedValue.CreateCopyFrom(list[i]));
                }
            });
            foreach (var item in toggles) { await Ev(EvTogglePosition, item); await Task.Delay(250); }
            await Task.Delay(300);
            log.Add($"positions {toggles.Count} sent ({spec.posSource ?? "var"}) → {await Check()}");
            // The readable list can keep the previous focus's ticks, so "already selected" may be wrong. If the draft
            // still shows no position, toggle the wanted ones once more (retried, checked each time).
            for (int t = 0; t < 2 && AnyPositionText(await Filters()); t++)
            {
                var again = new List<TypedValue>();
                await OnMain(() =>
                {
                    var list = listTv.Get()?.TryCast<Il2CppSystem.Collections.Generic.List<TypedValue>>();
                    for (int i = 0; list != null && i < list.Count; i++)
                        if (Conv.ToObject(list[i]) is Dictionary<string, object> o && o.GetValueOrDefault("Posi") is double p && spec.posi.Contains((int)p))
                            again.Add(TypedValue.CreateCopyFrom(list[i]));
                });
                foreach (var item in again) { await Ev(EvTogglePosition, item); await Task.Delay(250); }
                await Task.Delay(300);
                log.Add($"positions re-sent {again.Count}");
            }
            if (spec.step) { await Ev(EvStep, TypedValue.Create(1)); await Task.Delay(400); log.Add("step"); }
            return true;
        }

        // All direct writes in one batch, through a copy of the draft read just now. A write through an older copy
        // put that copy's old values back (age reset to 15-50 by the ポジション不問 write).
        // Set AnyPosition explicitly because the draft can retain settings from a previous focus.
        async Task<bool> Writes()
        {
            int lo = Math.Clamp(spec.minAge ?? 15, 15, 50), hi = Math.Clamp(spec.maxAge ?? 50, lo, 50);
            bool ageOk = false, prOk = !spec.priority.HasValue, anyOk = false;
            for (int t = 0; t < 3 && !(ageOk && prOk && anyOk); t++)
            {
                var fresh = await Read(Draft);
                if (fresh == null) { await Task.Delay(800); continue; }
                await OnMain(() =>
                {
                    var bs = GameSubsystems.Get<BindingSubsystem>();
                    var sp = Span("djpw.n");
                    bs.Set(ref sp, TypedValue.CreateCopyFrom(fresh), Bindings.NodeFlags.Temporary, Bindings.SetFlags.Default);
                    SetInt("djpw.n.AnyPosition", spec.anyPosition ? 1 : 0);
                    SetInt("djpw.n.MinAge", lo);
                    SetInt("djpw.n.MaxAge", hi);
                    if (spec.priority.HasValue) SetInt("djpw.n.Priority", Math.Clamp(spec.priority.Value, 0, 2));
                });
                await Task.Delay(500);
                await DropVar("djpw.n");
                var f = await Filters();
                ageOk = HasAges(f, lo, hi);
                var any = await Read(Draft + ".AnyPosition");
                var pr = await Read(Draft + ".Priority");
                await OnMain(() =>
                {
                    anyOk = Conv.ToObject(any) is bool ab && ab == spec.anyPosition;
                    if (spec.priority.HasValue) prOk = Conv.ToObject(pr) is double d && (int)d == spec.priority.Value;
                });
            }
            log.Add($"age {lo}-{hi} {(ageOk ? "ok" : "NG")}, priority {(prOk ? "ok" : "NG")}, ポジション不問 {(spec.anyPosition ? "on" : "off")} {(anyOk ? "ok" : "NG")}");
            return ageOk && prOk && anyOk;
        }

        async Task Abilities()
        {
            for (int round = 0; round < 24 && (spec.ability.HasValue || spec.potential.HasValue); round++)
            {
                bool moved = false;
                if (spec.potential.HasValue && await Stars("PlayerPotentialAbility") is double pa && Math.Abs(pa - spec.potential.Value) >= 0.25)
                { await Ev(EvPotential, TypedValue.Create(pa < spec.potential.Value ? 1 : 0)); moved = true; await Task.Delay(150); }
                if (spec.ability.HasValue && await Stars("PlayerCurrentAbility") is double ca && Math.Abs(ca - spec.ability.Value) >= 0.25)
                { await Ev(EvAbility, TypedValue.Create(ca < spec.ability.Value ? 1 : 0)); moved = true; await Task.Delay(150); }
                if (!moved) break;
            }
            if (spec.ability.HasValue || spec.potential.HasValue) log.Add($"abilities → {await Check()}");
        }

        // roles, regions, scouts, include flag — each written like the screen does, then checked
        async Task<bool> Extras()
        {
            bool ok = true;
            async Task<object> Get(string p) { var (rr, _) = await Probe.Query(null, new[] { Draft + "." + p }, 6); return rr.GetValueOrDefault(Draft + "." + p); }
            async Task Role(string prop, string listProp, string name)
            {
                if (string.IsNullOrEmpty(name)) return;
                var lt = await Read(Draft + "." + listProp);
                TypedValue item = null;
                await OnMain(() => item = FindLeafRecord(lt, name));
                if (item == null) { log.Add($"{prop}: 「{name}」がリストにない（役割なしで作る）"); return; }
                await WriteProp(prop, item);
                var now = await Get(prop);
                bool hit = now is Dictionary<string, object> d && d.GetValueOrDefault("qvJ6")?.ToString() == name;
                log.Add($"{prop} {name} {(hit ? "ok" : "NG（役割なしで作る）")}");
            }
            await Role("RoleValue", "RolesList", spec.role);
            await Role("OOPRoleValue", "OOPRolesList", spec.oopRole);

            if (spec.areas != null && spec.areas.Length > 0 && await Get("AreaCount") is double ac && ac > 0)
            {
                // the draft keeps regions from an earlier (failed or dry) run: start from none
                await WriteProp("Areas", await ListOf(Draft + ".Areas", new List<TypedValue>()));
                var left = await Get("AreaCount") is double l0 ? (int)l0 : -1;
                log.Add($"地域クリア {(left == 0 ? "ok" : "NG(" + left + ")")}");
                if (left != 0) ok = false;
            }
            for (int index = 0; index < (spec.areas?.Length ?? 0); index++)
            {
                var a = spec.areas[index];
                var country = spec.areaCountries?.ElementAtOrDefault(index) ?? spec.competitionCountry;
                var tree = await Read("human.Club.MainTeam.PossibleScoutingAreasDropdown");
                TypedValue item = null;
                await OnMain(() =>
                {
                    var scope = string.IsNullOrWhiteSpace(country) ? tree
                        : FindGroupChildren(FindGroupChildren(tree, "大会") ?? FindGroupChildren(tree, "Competition"), country);
                    item = FindLeafRecord(scope, a);
                });
                if (item == null) { log.Add($"地域「{a}」が選択肢にない"); ok = false; continue; }
                var before = await Get("AreaCount") is double b0 ? (int)b0 : 0;
                await WriteProp("PossibleScoutingAreasDropdownSelectedOption", item);
                var fresh = await Read(Draft);
                InteropReference d = null;
                await OnMain(() => d = (Conv.ToObject(fresh) as RefBox)?.Ref);
                if (d != null) await OnMain(() => gis.SendEvent(0u, d, TypedValue.Null));
                await Task.Delay(400);
                var after = await Get("AreaCount") is double a0 ? (int)a0 : 0;
                var names = (await Get("RecruitmentFocusAreasListString"))?.ToString() ?? "";
                // a name given twice (two countries' U-19) is already in the string: only the count tells
                bool added = after > before || Array.IndexOf(spec.areas, a) == index && names.Contains(a);
                log.Add($"地域 {a} {(added ? "ok" : "NG")}"); ok &= added;
            }

            if (spec.scouts != null && spec.scouts.Length > 0)
            {
                var people = new List<TypedValue>();
                foreach (var s in spec.scouts)
                {
                    var p = await PersonByName("human.Club.MainTeam.StaffScoutList", s);
                    if (p == null) log.Add($"スカウト「{s}」がいない"); else people.Add(p);
                }
                if (people.Count > 0)
                {
                    await WriteProp("AnyScout", TypedValue.Create(false));
                    await WriteProp("Scouts", await ListOf(Draft + ".Scouts", people));
                    var cnt = await Get("ScoutCount") is double c0 ? (int)c0 : 0;
                    log.Add($"スカウト {cnt}/{people.Count}"); ok &= cnt == people.Count;
                }
            }

            if (spec.includeScouted.HasValue)
            {
                await WriteProp("ShouldIncludeScoutedPlayers", TypedValue.Create(spec.includeScouted.Value));
                var v = await Get("ShouldIncludeScoutedPlayers");
                bool hit = v is bool bv && bv == spec.includeScouted.Value;
                log.Add($"他フォーカスの結果を含む {spec.includeScouted} {(hit ? "ok" : "NG")}"); ok &= hit;
            }

            if (!string.IsNullOrWhiteSpace(spec.name))
            {
                // the name binds only with the context variable Team next to the item (as the editor has it)
                var nm = spec.name.Length > 25 ? spec.name.Substring(0, 25) : spec.name;
                var team = await Read("human.Club.MainTeam");
                var fresh = await Read(Draft);
                await OnMain(() =>
                {
                    var bs = GameSubsystems.Get<BindingSubsystem>();
                    var st = Span("djpn.Team");
                    if (team != null) bs.Set(ref st, TypedValue.CreateCopyFrom(team), Bindings.NodeFlags.Temporary, Bindings.SetFlags.Default);
                    var sf = Span("djpn.focusitem");
                    bs.Set(ref sf, TypedValue.CreateCopyFrom(fresh), Bindings.NodeFlags.Temporary, Bindings.SetFlags.Default);
                    var sn = Span("djpn.focusitem.Name");
                    var k = bs.Create(ref sn, Bindings.NodeFlags.None);
                    bs.Set(ref k, TypedValue.Create(nm), Bindings.SetFlags.UpdateHandler);
                });
                await Task.Delay(400);
                var (rn, _) = await Probe.Query(null, new[] { "djpn.focusitem.Name" }, 6);
                var got = rn.GetValueOrDefault("djpn.focusitem.Name") as string;
                await DropVar("djpn");
                log.Add($"名前 {nm} {(got == nm ? "ok" : "NG（" + got + "）")}");
            }
            return ok;
        }

        try
        {
            // order: "pwa" = positions, writes, abilities (letters in any order)
            if (!await Writes()) return "条件を書き込めなかった | " + string.Join(" | ", log);
            await Abilities();
            if (spec.anyPosition)
            {
                if (spec.step) { await Ev(EvStep, TypedValue.Create(1)); await Task.Delay(400); log.Add("step"); }
            }
            else if (!await Positions()) return "no PositionsList";
            if (!await Extras()) return "条件を書き込めなかった（作成していない） | " + string.Join(" | ", log);
            // last check: everything still as wanted right before creating
            var final = await Filters();
            log.Add("final: " + final);
            int lo2 = Math.Clamp(spec.minAge ?? 15, 15, 50), hi2 = Math.Clamp(spec.maxAge ?? 50, lo2, 50);
            var finalAny = await Read(Draft + ".AnyPosition");
            bool positionOk = false;
            await OnMain(() => { positionOk = Conv.ToObject(finalAny) is bool any && any == spec.anyPosition; });
            if (!HasAges(final, lo2, hi2) || !positionOk || (!spec.anyPosition && AnyPositionText(final)))
                return "作成前の確認で条件がずれていた（作成していない） | " + string.Join(" | ", log);
            if (spec.dryRun) { log.Add("dry run: not created"); return string.Join(" | ", log); }
            var created = await Ev(EvCreate, TypedValue.Null);
            log.Add("create " + (created ? "ok" : "failed"));
        }
        finally { await DropVar("djpw"); }
        var msg = string.Join(" | ", log);
        Plugin.Log.LogInfo("focus: " + msg);
        return msg;
    }
}
