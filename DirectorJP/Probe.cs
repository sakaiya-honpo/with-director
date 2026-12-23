using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using SI.Bindable;
using SI.Core;
using UnityEngine;
using Key = SI.Bindable.Bindings.Key;

namespace DirectorJP;

// Research: read arbitrary binding paths, the same read-only way Fetch does (BindOneShot + temporary variables).
// Request (POST /api/probe):
//   { "vars": [ { "name": "djpq.team", "from": "human.Club.MainTeam", "index": -1 } ],
//     "paths": [ "djpq.team.Manager.SquadPlanner.OverviewIssuesDetails", ... ] }
// "vars" are set in order: each is the value of "from" (or item "index" of that list) copied into a temporary node.
// Every temporary node lives under "djpq" and is removed afterwards. Nothing is written to the game.
internal static class Probe
{
    const string Root = "djpq";
    sealed class Req { public List<VarSpec> vars { get; set; } = new(); public List<SetSpec> sets { get; set; } = new(); public List<string> paths { get; set; } = new(); public int timeout { get; set; } = 10; }
    internal sealed class SetSpec { public string path { get; set; } public int value { get; set; } public string flags { get; set; } = "UpdateHandler"; public string fromList { get; set; } public string matchKey { get; set; } = "ptvl"; public bool key { get; set; } }
    internal sealed class VarSpec { public string name { get; set; } public string from { get; set; } public int index { get; set; } = -1; public int? value { get; set; } }

    static readonly List<Bindings.ValueChangedCallback> s_keep = new();
    static readonly System.Threading.SemaphoreSlim s_gate = new(1, 1);
    static Il2CppSystem.Object s_owner;
    static Il2CppSystem.Object Owner => s_owner ??= new Il2CppSystem.Object();

    static Il2CppSystem.ReadOnlySpan<char> Span(string s) =>
        new(new Il2CppInterop.Runtime.InteropTypes.Arrays.Il2CppStructArray<char>(s.ToCharArray()));

    static Bindings.ValueChangedCallback Cb(Action<Key, TypedValue> a)
    {
        var d = (Bindings.ValueChangedCallback)a;
        s_keep.Add(d);
        return d;
    }

    // Web test hook.
    internal static async Task<string> Run(string body)
    {
        Req req;
        try { req = JsonSerializer.Deserialize<Req>(body) ?? new Req(); } catch (Exception e) { return JsonSerializer.Serialize(new { error = e.Message }); }
        var (result, log) = await Query(req.vars, req.paths, req.timeout, req.sets);
        return JsonSerializer.Serialize(new { log, result }, new JsonSerializerOptions
        {
            WriteIndented = true,
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        });
    }

    // Read-only query: sets the temporary variables (all under "djpq", in order), reads every path once, removes the
    // variables. Call from any thread except the main one; binding work runs on the main thread. One query at a time.
    // Values come back JSON-ready (references as text). Unanswered paths are left out.
    internal static async Task<(Dictionary<string, object> result, List<string> log)> Query(List<VarSpec> vars, IEnumerable<string> paths, int timeout, List<SetSpec> sets = null)
    {
        var result = new Dictionary<string, object>();
        var log = new List<string>();
        vars ??= new();
        if (vars.Any(v => v.name == null || !v.name.StartsWith(Root + "."))) { log.Add("vars must be under djpq."); return (result, log); }
        if (!await s_gate.WaitAsync(TimeSpan.FromSeconds(120))) { log.Add("busy"); return (result, log); }
        bool anySet = false;
        try
        {
            foreach (var v in vars)
            {
                TypedValue got;
                if (v.value.HasValue) got = null;
                else
                {
                    var tcs = new TaskCompletionSource<TypedValue>();
                    Main(() =>
                    {
                        try
                        {
                            var bs = GameSubsystems.Get<BindingSubsystem>();
                            var sp = Span(v.from);
                            bs.BindOneShot(ref sp, Owner, Cb((k, val) =>
                            {
                                TypedValue copy = null;
                                try { if (val != null && !val.IsNull) copy = TypedValue.CreateCopyFrom(val); } catch { }
                                tcs.TrySetResult(copy);
                            }));
                        }
                        catch (Exception e) { tcs.TrySetException(e); }
                    });
                    got = await Wait(tcs.Task, timeout);
                    if (got == null) { log.Add($"var {v.name}: no value from {v.from}"); continue; }
                }
                var tset = new TaskCompletionSource<bool>();
                Main(() =>
                {
                    try
                    {
                        var val = v.value.HasValue ? TypedValue.Create(v.value.Value) : got;
                        if (!v.value.HasValue && v.index >= 0)
                        {
                            var list = got.Get()?.TryCast<Il2CppSystem.Collections.Generic.List<TypedValue>>();
                            if (list == null || v.index >= list.Count) { log.Add($"var {v.name}: {v.from} is not a list or too short ({list?.Count})"); tset.TrySetResult(false); return; }
                            val = TypedValue.CreateCopyFrom(list[v.index]);
                        }
                        var bs = GameSubsystems.Get<BindingSubsystem>();
                        var sp = Span(v.name);
                        bs.Set(ref sp, val, Bindings.NodeFlags.Temporary, Bindings.SetFlags.Default);
                        anySet = true;
                        tset.TrySetResult(true);
                    }
                    catch (Exception e) { log.Add($"var {v.name}: {e.Message}"); tset.TrySetResult(false); }
                });
                await Wait(tset.Task, timeout);
            }

            // research: write a value into a property of a temporary variable (e.g. a draft focus), the way a bound control would
            foreach (var st in sets ?? new())
            {
                if (st.path == null || !st.path.StartsWith(Root + ".")) { log.Add("set: path must be under djpq."); continue; }
                TypedValue listTv = null;
                if (st.fromList != null)
                {
                    var lt = new TaskCompletionSource<TypedValue>();
                    Main(() =>
                    {
                        try
                        {
                            var bs = GameSubsystems.Get<BindingSubsystem>();
                            var sp = Span(st.fromList);
                            bs.BindOneShot(ref sp, Owner, Cb((k, val) =>
                            {
                                TypedValue copy = null;
                                try { if (val != null && !val.IsNull) copy = TypedValue.CreateCopyFrom(val); } catch { }
                                lt.TrySetResult(copy);
                            }));
                        }
                        catch (Exception e) { lt.TrySetException(e); }
                    });
                    listTv = await Wait(lt.Task, timeout);
                    if (listTv == null) { log.Add($"set {st.path}: no list at {st.fromList}"); continue; }
                }
                var done = new TaskCompletionSource<bool>();
                Main(() =>
                {
                    try
                    {
                        var bs = GameSubsystems.Get<BindingSubsystem>();
                        var f = Enum.TryParse<Bindings.SetFlags>(st.flags, out var pf) ? pf : Bindings.SetFlags.UpdateHandler;
                        TypedValue value = TypedValue.Create(st.value);
                        if (listTv != null)
                        {
                            value = null;
                            var list = listTv.Get()?.TryCast<Il2CppSystem.Collections.Generic.List<TypedValue>>();
                            for (int i = 0; list != null && i < list.Count; i++)
                                if (Conv.ToObject(list[i]) is Dictionary<string, object> d && d.TryGetValue(st.matchKey, out var mv) && mv is double dv && (int)dv == st.value)
                                { value = TypedValue.CreateCopyFrom(list[i]); break; }
                            if (value == null) { log.Add($"set {st.path}: {st.value} not in {st.fromList} ({list?.Count} items)"); done.TrySetResult(true); return; }
                        }
                        var sp = Span(st.path);
                        if (st.key)
                        {
                            var k = bs.Create(ref sp, Bindings.NodeFlags.None);
                            bs.Set(ref k, value, f);
                        }
                        else bs.Set(ref sp, value, Bindings.NodeFlags.None, f);
                        log.Add($"set {st.path} = {st.value} ({f}{(st.key ? ", by key" : "")}{(listTv != null ? ", list item" : "")})");
                    }
                    catch (Exception e) { log.Add($"set {st.path}: {e.Message}"); }
                    done.TrySetResult(true);
                });
                await Wait(done.Task, timeout);
                await Task.Delay(500);
            }

            var tasks = new Dictionary<string, Task<object>>();
            foreach (var p in (paths ?? Enumerable.Empty<string>()).Distinct())
            {
                var tcs = new TaskCompletionSource<object>();
                tasks[p] = tcs.Task;
                Main(() =>
                {
                    try
                    {
                        var bs = GameSubsystems.Get<BindingSubsystem>();
                        var sp = Span(p);
                        bs.BindOneShot(ref sp, Owner, Cb((k, val) =>
                        {
                            object o;
                            try { o = val == null || val.IsNull ? null : Conv.Jsonable(Conv.ToObject(val)); } catch (Exception e) { o = "(conv error: " + e.Message + ")"; }
                            tcs.TrySetResult(o);
                        }));
                    }
                    catch (Exception e) { log.Add($"bind {p}: {e.Message}"); tcs.TrySetResult(null); }
                });
            }
            await Task.WhenAny(Task.WhenAll(tasks.Values), Task.Delay(TimeSpan.FromSeconds(Math.Clamp(timeout, 1, 60))));
            foreach (var kv in tasks)
                if (kv.Value.IsCompletedSuccessfully) result[kv.Key] = kv.Value.Result;
        }
        finally
        {
            if (anySet)
            {
                var done = new TaskCompletionSource<bool>();
                Main(() =>
                {
                    try { var bs = GameSubsystems.Get<BindingSubsystem>(); var sp = Span(Root); var root = Bindings.RootKey; bs.Remove(ref root, ref sp); } catch { }
                    done.TrySetResult(true);
                });
                await Wait(done.Task, 5);
            }
            s_gate.Release();
        }
        return (result, log);
    }

    // Research: property list of any FM.UI.*Reference type: FourCC, description, value type, contexts it needs.
    internal static string DumpType(string name)
    {
        var t = AppDomain.CurrentDomain.GetAssemblies().Select(a => { try { return a.GetType(name); } catch { return null; } }).FirstOrDefault(x => x != null);
        if (t == null) return "type not found: " + name;
        var sb = new System.Text.StringBuilder();
        try
        {
            var ids = new Il2CppSystem.Collections.Generic.List<SI.Bindable.Reference.Core.PropertyID>();
            t.GetMethod("GetPropertiesInternal").Invoke(null, new object[] { ids });
            var getCtx = t.GetMethod("GetContextsInternal");
            var getDesc = t.GetMethod("GetPropertyDescriptionInternal");
            var getType = t.GetMethod("GetPropertyTypeInternal");
            for (int i = 0; i < ids.Count; i++)
            {
                uint id = ids[i].ID;
                string desc = "", kind = "", ctx = "";
                try { desc = getDesc?.Invoke(null, new object[] { id })?.ToString() ?? ""; } catch { }
                try
                {
                    dynamic k = getType?.Invoke(null, new object[] { id });
                    if (k != null) kind = $"{k.Kind} {k.Type?.Name} list={k.IsList}";
                }
                catch { }
                try
                {
                    var cs = new Il2CppSystem.Collections.Generic.List<SI.Bindable.Reference.Core.ContextID>();
                    getCtx.Invoke(null, new object[] { id, cs });
                    var parts = new List<string>();
                    for (int j = 0; j < cs.Count; j++) parts.Add(cs[j].ToString());
                    ctx = string.Join(",", parts);
                }
                catch { }
                sb.AppendLine($"{Conv.FourCCName(id)}	{desc}	{kind}	{ctx}");
            }
        }
        catch (Exception e) { sb.AppendLine("error: " + e.Message); }
        return sb.ToString();
    }

    // FourCC code ("prls", or 8 hex digits) -> registered property name. Main thread. Read only.
    internal static string PropNames(IEnumerable<string> codes)
    {
        var sb = new System.Text.StringBuilder();
        try
        {
            // PropertyID(id).GetIdentifierSet() is an instance method; the set (IdentifierSet<…>) has GetInfo(uint) → IdentifierInfo.Name
            foreach (var raw in codes)
            {
                var c = raw.Trim('\r', '\n');
                uint id = c.Length == 8 ? Convert.ToUInt32(c, 16) : (uint)(c.PadRight(4)[0] << 24 | c.PadRight(4)[1] << 16 | c.PadRight(4)[2] << 8 | c.PadRight(4)[3]);
                try
                {
                    var set = new SI.Bindable.Reference.Core.PropertyID(id).GetIdentifierSet();
                    var info = set?.GetInfo(id);
                    sb.Append(c).Append('\t').Append(info?.Name).Append('\n');
                }
                catch (Exception e) { sb.Append(c).Append("\terror ").Append(e.InnerException?.Message ?? e.Message).Append('\n'); }
            }
        }
        catch (Exception e) { sb.Append("error ").Append(e.Message); }
        return sb.ToString();
    }

    static void Main(Action a) => MainLoop.MainThread.Enqueue(a);

    static async Task<T> Wait<T>(Task<T> t, int seconds)
    {
        var done = await Task.WhenAny(t, Task.Delay(TimeSpan.FromSeconds(Math.Clamp(seconds, 1, 60))));
        return done == t && t.IsCompletedSuccessfully ? t.Result : default;
    }
}
