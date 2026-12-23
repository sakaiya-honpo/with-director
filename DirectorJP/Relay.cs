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

// The relay: the only thing with Director's exe needs inside the game. Generic on purpose, so the plugin rarely changes:
// all logic (verdicts, scouting takeover, auto-reject, offers, chat) lives in the exe and talks through this.
//
// POST /api/rpc  {"ops":[...]}  runs the ops in order under a fresh variable root; "@x" in a path means that root's x.
//   {"op":"var",  "name":"n", "path":"human.Club.MainTeam", "index":0}      store a value (or a list element) as @n
//   {"op":"var",  "name":"b", "refText":"825307168:10,1113876308:1,..."}   a reference built from its identity text
//                                                                         (for objects no path exposes, e.g. a budget adjustment)
//   {"op":"read", "paths":["@n.Name", ...]}                                  values, JSON-ready (references as text)
//   {"op":"len",  "path":"@n.Players"}                                       list length
//   {"op":"set",  "path":"@n.Prop", "value":DATA}                             write a property, as a bound control does
//   {"op":"event","id":"0000001B"|"gWZy", "target":"@n.SpeakTo", "data":DATA} GameInteropSubsystem.SendEvent
//   {"op":"wait", "ms":500}
//   {"op":"hold", "path":"@o.TransferOfferTransferBaseOptions"}            keep a binding open until the request ends, as a
//                                                                         screen does (objects under it stay the same; the
//                                                                         answer is the latest value). Some writes need it.
// DATA: null | number | true/false | "text" | {"ref":"path","index":i} (a value read from the game)
//       | {"list":{"base":DATA, "items":[DATA,...]}} (a copy of an existing list, holding these items)
//       | {"record":{"base":DATA, "keep":["fourcc",...], "set":{"fourcc":DATA}}} (a copy of a record, cut down and changed)
// Answer: {"results":[one entry per op], "log":[...]}
internal static class Relay
{
    static readonly List<Bindings.ValueChangedCallback> s_keep = new();
    static readonly System.Threading.SemaphoreSlim s_gate = new(1, 1);
    static Il2CppSystem.Object s_owner;
    static int s_seq;

    static Il2CppSystem.ReadOnlySpan<char> Span(string s) =>
        new(new Il2CppInterop.Runtime.InteropTypes.Arrays.Il2CppStructArray<char>(s.ToCharArray()));

    static Task<bool> OnMain(Action a)
    {
        var tcs = new TaskCompletionSource<bool>();
        MainLoop.MainThread.Enqueue(() =>
        {
            try { a(); tcs.TrySetResult(true); }
            catch (Exception e) { Plugin.Log.LogWarning($"relay: {e.Message}"); tcs.TrySetResult(false); }
        });
        return tcs.Task;
    }

    // values already read in this request (one request at a time, under s_gate): the binding system answers a
    // one-shot read of a path only once, so a second read of the same path must come from here
    static readonly Dictionary<string, TypedValue> s_cache = new();

    static async Task<TypedValue> Read(string path, int seconds = 8)
    {
        if (s_cache.TryGetValue(path, out var hit)) return hit;
        var v = await ReadOnce(path, seconds);
        s_cache[path] = v;
        return v;
    }

    // Several paths in one main-thread job (as the probe does): all bound together, then waited for together.
    static async Task ReadMany(IEnumerable<string> paths, int seconds)
    {
        var todo = paths.Where(p => !s_cache.ContainsKey(p)).Distinct().ToList();
        if (todo.Count == 0) return;
        var tasks = todo.ToDictionary(p => p, _ => new TaskCompletionSource<TypedValue>());
        MainLoop.MainThread.Enqueue(() =>
        {
            var bs = GameSubsystems.Get<BindingSubsystem>();
            s_owner ??= new Il2CppSystem.Object();
            foreach (var (p, tcs) in tasks)
            {
                try
                {
                    var sp = Span(p);
                    var t = tcs;
                    var cb = (Bindings.ValueChangedCallback)(Action<Key, TypedValue>)((k, v) =>
                    {
                        TypedValue copy = null;
                        try { if (v != null && !v.IsNull) copy = TypedValue.CreateCopyFrom(v); } catch { }
                        t.TrySetResult(copy);
                    });
                    s_keep.Add(cb);
                    bs.BindOneShot(ref sp, s_owner, cb);
                }
                catch { tcs.TrySetResult(null); }
            }
        });
        var all = Task.WhenAll(tasks.Values.Select(t => t.Task));
        await Task.WhenAny(all, Task.Delay(seconds * 1000));
        foreach (var (p, tcs) in tasks) s_cache[p] = tcs.Task.IsCompletedSuccessfully ? tcs.Task.Result : null;
    }

    static Task<TypedValue> ReadOnce(string path, int seconds = 8)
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

    // A live reference from its persistent identity text ("825307168:10,1113876308:1,...", what GetPersistentIdentity gives),
    // through the game's own reference factories (SI.Interop.InteropUtils.TryCreateReference). Main thread only.
    internal static InteropReference MakeRef(string text)
    {
        var list = new Il2CppSystem.Collections.Generic.List<InteropReference.Pair>();
        foreach (var tok in text.Trim().TrimStart('[').TrimEnd(']').Split(',', StringSplitOptions.RemoveEmptyEntries))
        {
            var kv = tok.Split(':');
            if (kv.Length != 2 || !uint.TryParse(kv[0], out var k) || !int.TryParse(kv[1], out var v)) return null;
            list.Add(new InteropReference.Pair(k, v));
        }
        SI.Bindable.Reference.Core.IDataReference dr = null;
        if (!SI.Interop.InteropUtils.TryCreateReference(list, out dr) || dr == null) return null;
        return dr.TryCast<InteropReference>();
    }

    static uint EventId(string s) => s.Length == 4 ? Conv.FourCC(s) : Convert.ToUInt32(s, 16);

    internal static async Task<string> Run(string body)
    {
        var results = new List<object>();
        var log = new List<string>();
        if (!await s_gate.WaitAsync(TimeSpan.FromSeconds(120))) return JsonSerializer.Serialize(new { error = "busy" });
        var root = "djpr" + (++s_seq);
        var held = new List<(string path, Bindings.ValueChangedCallback cb)>();
        s_cache.Clear();
        string P(string p) => p != null && p.StartsWith("@") ? root + "." + p.Substring(1) : p;
        try
        {
            using var doc = JsonDocument.Parse(body);
            var gis = RequestHooks.Subsystem;
            foreach (var op in doc.RootElement.GetProperty("ops").EnumerateArray())
            {
                var kind = op.GetProperty("op").GetString();
                try
                {
                    switch (kind)
                    {
                        case "var":
                        {
                            TypedValue v;
                            if (Str(op, "refText") is string rt)
                            {
                                TypedValue made = null;
                                await OnMain(() => { var r = MakeRef(rt); if (r != null) made = TypedValue.Create(r); });
                                v = made;
                            }
                            else v = await Value(op, P);
                            if (v == null) { results.Add(false); log.Add($"var {Str(op, "name")}: no value from {Str(op, "path") ?? Str(op, "refText")}"); break; }
                            var name = root + "." + Str(op, "name");
                            await OnMain(() =>
                            {
                                var bs = GameSubsystems.Get<BindingSubsystem>();
                                var sp = Span(name);
                                bs.Set(ref sp, TypedValue.CreateCopyFrom(v), Bindings.NodeFlags.Temporary, Bindings.SetFlags.Default);
                            });
                            results.Add(true);
                            break;
                        }
                        case "read":
                        {
                            var res = new Dictionary<string, object>();
                            var ps = op.GetProperty("paths").EnumerateArray().Select(x => x.GetString()).ToList();
                            await ReadMany(ps.Select(P), Int(op, "timeout") ?? 6);
                            foreach (var p in ps)
                            {
                                var v = await Read(P(p), Int(op, "timeout") ?? 6);
                                object o = null;
                                if (v != null) await OnMain(() => o = Conv.Jsonable(Conv.ToObject(v)));
                                res[p] = o;
                            }
                            results.Add(res);
                            break;
                        }
                        case "len":
                        {
                            var v = await Read(P(Str(op, "path")));
                            int n = -1;
                            if (v != null) await OnMain(() => n = v.Get()?.TryCast<Il2CppSystem.Collections.Generic.List<TypedValue>>()?.Count ?? -1);
                            results.Add(n);
                            break;
                        }
                        case "set":
                        {
                            var val = op.TryGetProperty("value", out var ve) ? await Data(ve, P) : TypedValue.Null;
                            var path = P(Str(op, "path"));
                            var ok = await OnMain(() =>
                            {
                                var bs = GameSubsystems.Get<BindingSubsystem>();
                                var sp = Span(path);
                                var k = bs.Create(ref sp, Bindings.NodeFlags.None);
                                bs.Set(ref k, val ?? TypedValue.Null, Bindings.SetFlags.UpdateHandler);
                            });
                            s_cache.Clear();
                            results.Add(ok);
                            break;
                        }
                        case "event":
                        {
                            if (gis == null) { results.Add(false); log.Add("no GameInteropSubsystem"); break; }
                            var target = await Read(P(Str(op, "target")));
                            InteropReference tref = null;
                            if (target != null) await OnMain(() => tref = (Conv.ToObject(target) as RefBox)?.Ref);
                            if (tref == null) { results.Add(false); log.Add($"event: no reference at {Str(op, "target")}"); break; }
                            var data = op.TryGetProperty("data", out var de) ? await Data(de, P) : TypedValue.Null;
                            var id = EventId(Str(op, "id"));
                            var ok = await OnMain(() => gis.SendEvent(id, tref, data ?? TypedValue.Null));
                            log.Add($"event {Conv.FourCCName(id)} → {Conv.ToObject(target)}");
                            s_cache.Clear(); // the game may have changed
                            results.Add(ok);
                            break;
                        }
                        case "hold":
                        {
                            var hp = P(Str(op, "path"));
                            TypedValue last = null;
                            var got = new TaskCompletionSource<bool>();
                            await OnMain(() =>
                            {
                                var bs = GameSubsystems.Get<BindingSubsystem>();
                                s_owner ??= new Il2CppSystem.Object();
                                var cb = (Bindings.ValueChangedCallback)(Action<Key, TypedValue>)((k, v) =>
                                {
                                    try { last = v != null && !v.IsNull ? TypedValue.CreateCopyFrom(v) : null; } catch { }
                                    got.TrySetResult(true);
                                });
                                s_keep.Add(cb);
                                var sp = Span(hp);
                                bs.Bind(ref sp, s_owner, cb);
                                held.Add((hp, cb));
                            });
                            await Task.WhenAny(got.Task, Task.Delay((Int(op, "timeout") ?? 10) * 1000));
                            object ho = null;
                            if (last != null) await OnMain(() => ho = Conv.Jsonable(Conv.ToObject(last)));
                            results.Add(ho);
                            break;
                        }
                        case "wait":
                            await Task.Delay(Math.Clamp(Int(op, "ms") ?? 300, 0, 10000));
                            results.Add(true);
                            break;
                        default:
                            results.Add(null); log.Add($"unknown op {kind}");
                            break;
                    }
                }
                catch (Exception e) { results.Add(null); log.Add($"{kind}: {e.Message}"); }
            }
        }
        catch (Exception e) { log.Add(e.Message); }
        finally
        {
            foreach (var (hp, cb) in held)
                await OnMain(() => { var bs = GameSubsystems.Get<BindingSubsystem>(); var sp = Span(hp); bs.Unbind(ref sp, cb); });
            await OnMain(() => { var bs = GameSubsystems.Get<BindingSubsystem>(); var sp = Span(root); var rk = Bindings.RootKey; bs.Remove(ref rk, ref sp); });
            s_gate.Release();
        }
        return JsonSerializer.Serialize(new { results, log }, new JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
    }

    static string Str(JsonElement e, string k) => e.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
    static int? Int(JsonElement e, string k) => e.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetInt32() : null;

    // {"path": p, "index": i, "field": ["acti", "Wqt6", 0]}: the value at p, then element i of it if a list, then
    // down through record keys (FourCC text) and list positions (numbers)
    static async Task<TypedValue> Value(JsonElement spec, Func<string, string> P)
    {
        var v = await Read(P(Str(spec, "path") ?? Str(spec, "ref")));
        if (v == null) return null;
        var steps = new List<object>();
        if (Int(spec, "index") is int idx) steps.Add(idx);
        if (spec.TryGetProperty("field", out var f) && f.ValueKind == JsonValueKind.Array)
            foreach (var s in f.EnumerateArray()) steps.Add(s.ValueKind == JsonValueKind.Number ? s.GetInt32() : (object)s.GetString());
        if (steps.Count == 0) return v;
        TypedValue cur = v;
        await OnMain(() =>
        {
            foreach (var s in steps)
            {
                if (cur == null) return;
                if (s is int i)
                {
                    var l = cur.Get()?.TryCast<Il2CppSystem.Collections.Generic.List<TypedValue>>();
                    cur = l != null && i >= 0 && i < l.Count ? l[i] : null;
                }
                else
                {
                    var r = cur.Get()?.TryCast<Record>();
                    var key = Conv.FourCC((string)s);
                    cur = r != null && r.ContainsKey(key) ? r[key] : null;
                }
            }
            if (cur != null) cur = TypedValue.CreateCopyFrom(cur);
        });
        return cur;
    }

    static async Task<TypedValue> Data(JsonElement d, Func<string, string> P)
    {
        switch (d.ValueKind)
        {
            case JsonValueKind.Null: return TypedValue.Null;
            case JsonValueKind.True: return TypedValue.Create(true);
            case JsonValueKind.False: return TypedValue.Create(false);
            case JsonValueKind.Number: return d.TryGetInt32(out var i) ? TypedValue.Create(i) : TypedValue.Create(d.GetDouble());
            case JsonValueKind.String: return TypedValue.Create(d.GetString());
            case JsonValueKind.Object:
                if (d.TryGetProperty("ref", out _)) return await Value(d, P);
                // {"newrecord":{"fourcc":DATA,...}}: a brand-new SI.Core.Record. Copies of records read from bindings arrive
                // as dynamic references, and some handlers (person actions, 'amos') only accept a real Record.
                if (d.TryGetProperty("newrecord", out var nr))
                {
                    var fields = new List<(uint key, TypedValue val)>();
                    foreach (var kv in nr.EnumerateObject()) fields.Add((Conv.FourCC(kv.Name), await Data(kv.Value, P)));
                    TypedValue rres = null;
                    await OnMain(() =>
                    {
                        var rec = new Record();
                        foreach (var (key, val) in fields) rec[key] = val ?? TypedValue.Null;
                        rres = TypedValue.Create(rec);
                    });
                    return rres;
                }
                // {"list":{"base":DATA (an existing list of the right kind), "items":[DATA...]}}: a copy of the base list
                // holding exactly these items (how the game's own lists are built, e.g. a person action's vDST)
                if (d.TryGetProperty("list", out var lst))
                {
                    var baseList = lst.TryGetProperty("base", out var lb) ? await Data(lb, P) : null;
                    if (baseList == null) return null;
                    var items = new List<TypedValue>();
                    if (lst.TryGetProperty("items", out var its))
                        foreach (var it in its.EnumerateArray()) items.Add(await Data(it, P) ?? TypedValue.Null);
                    TypedValue lres = null;
                    await OnMain(() =>
                    {
                        lres = TypedValue.CreateCopyFrom(baseList);
                        var l = lres.Get()?.TryCast<Il2CppSystem.Collections.Generic.List<TypedValue>>();
                        if (l == null) { lres = null; return; }
                        l.Clear();
                        foreach (var x in items) l.Add(x);
                    });
                    return lres;
                }
                if (d.TryGetProperty("record", out var rec))
                {
                    var baseTv = rec.TryGetProperty("base", out var b) ? await Data(b, P) : null;
                    if (baseTv == null) return null;
                    var sets = new List<(uint key, TypedValue val)>();
                    if (rec.TryGetProperty("set", out var st))
                        foreach (var kv in st.EnumerateObject()) sets.Add((Conv.FourCC(kv.Name), await Data(kv.Value, P)));
                    var keep = rec.TryGetProperty("keep", out var kp) ? kp.EnumerateArray().Select(x => Conv.FourCC(x.GetString())).ToHashSet() : null;
                    TypedValue res = null;
                    await OnMain(() =>
                    {
                        res = TypedValue.CreateCopyFrom(baseTv);
                        var r = res.Get()?.TryCast<Record>();
                        if (r == null) { res = null; return; }
                        if (keep != null)
                        {
                            var drop = new List<uint>();
                            foreach (var kv in r) if (!keep.Contains(kv.Key)) drop.Add(kv.Key);
                            foreach (var k in drop) r.Remove(k);
                        }
                        foreach (var (key, val) in sets) r[key] = val ?? TypedValue.Null;
                    });
                    return res;
                }
                return null;
            default: return null;
        }
    }
}
