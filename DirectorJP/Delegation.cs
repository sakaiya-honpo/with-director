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

// 責任（委任）画面と同じ操作。Recorded on the 責任 screen:
//   toggling who holds a responsibility = SendEvent(0x8D, <IndividualResponsibility>, null)   (自ら操作 <-> the staff member)
//   「決定」 = SendEvent(0x67575A79 "gWZy", <TeamSettingsEditSession>, null)
// Reading: human.Club.TeamSettingsEditSession → ResponsibilityTabList → ResponsibilityGroupList → ResponsibilityList,
//   each item: ResponsibilityName, IsUserInControl, StaffMemberInCharge.Name.
internal static class Delegation
{
    const uint EvToggle = 0x8D;
    const uint EvConfirm = 0x67575A79;
    const string Session = "human.Club.TeamSettingsEditSession";
    static readonly List<Bindings.ValueChangedCallback> s_keep = new();
    static Il2CppSystem.Object s_owner;
    // a new variable root for every walk: reading a path again under the same root returned the value of the earlier read
    static string R = "djpd0";
    static int s_seq;
    static void NewRoot() { R = "djpd" + (++s_seq); }

    static Il2CppSystem.ReadOnlySpan<char> Span(string s) =>
        new(new Il2CppInterop.Runtime.InteropTypes.Arrays.Il2CppStructArray<char>(s.ToCharArray()));

    static Task<bool> OnMain(Action a)
    {
        var tcs = new TaskCompletionSource<bool>();
        MainLoop.MainThread.Enqueue(() =>
        {
            try { a(); tcs.TrySetResult(true); }
            catch (Exception e) { Plugin.Log.LogWarning($"delegation: {e.Message}"); tcs.TrySetResult(false); }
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

    static async Task<TypedValue> Element(TypedValue list, int index)
    {
        TypedValue res = null;
        await OnMain(() =>
        {
            var l = list?.Get()?.TryCast<Il2CppSystem.Collections.Generic.List<TypedValue>>();
            if (l != null && index >= 0 && index < l.Count) res = TypedValue.CreateCopyFrom(l[index]);
        });
        return res;
    }

    static async Task<int> Count(TypedValue list)
    {
        int n = 0;
        await OnMain(() => n = list?.Get()?.TryCast<Il2CppSystem.Collections.Generic.List<TypedValue>>()?.Count ?? 0);
        return n;
    }

    static async Task<object> Value(string path)
    {
        var (r, _) = await Probe.Query(null, new[] { path }, 6);
        return r.GetValueOrDefault(path);
    }

    // The tab → group → item chain as temporary variables djpd.c / .t / .g / .i. Returns the item's and session's raw values.
    static async Task<(TypedValue session, TypedValue item)> Walk(int tab, int group, int index)
    {
        var session = await Read(Session);
        if (session == null) return (null, null);
        await SetVar(R + ".c", session);
        var tabs = await Read(R + ".c.ResponsibilityTabList");
        var t = await Element(tabs, tab); if (t == null) return (session, null);
        await SetVar(R + ".t", t);
        var groups = await Read(R + ".t.ResponsibilityGroupList");
        var g = await Element(groups, group); if (g == null) return (session, null);
        await SetVar(R + ".g", g);
        var items = await Read(R + ".g.ResponsibilityList");
        var it = await Element(items, index); if (it == null) return (session, null);
        await SetVar(R + ".i", it);
        return (session, it);
    }

    // Every responsibility of one tab (tab 3 = 移籍と契約 on this club's screen), with who holds it.
    internal static async Task<string> List(int tab)
    {
        var rows = new List<object>();
        NewRoot();
        try
        {
            var session = await Read(Session);
            if (session == null) return "no session";
            await SetVar(R + ".c", session);
            var tabs = await Read(R + ".c.ResponsibilityTabList");
            var t = await Element(tabs, tab); if (t == null) return "no such tab";
            await SetVar(R + ".t", t);
            var groups = await Read(R + ".t.ResponsibilityGroupList");
            int gn = await Count(groups);
            for (int g = 0; g < gn; g++)
            {
                await SetVar(R + ".g", await Element(groups, g));
                var items = await Read(R + ".g.ResponsibilityList");
                int n = await Count(items);
                for (int k = 0; k < n; k++)
                {
                    await SetVar(R + ".i", await Element(items, k));
                    var (r, _) = await Probe.Query(null, new[] { R + ".i.ResponsibilityName", R + ".i.IsUserInControl", R + ".i.StaffMemberInCharge.Name", R + ".i.CanHumanChange" }, 6);
                    rows.Add(new
                    {
                        tab, group = g, index = k,
                        name = r.GetValueOrDefault(R + ".i.ResponsibilityName"),
                        holder = r.GetValueOrDefault(R + ".i.IsUserInControl") is bool u && u ? "自ら操作" : r.GetValueOrDefault(R + ".i.StaffMemberInCharge.Name"),
                        canChange = r.GetValueOrDefault(R + ".i.CanHumanChange"),
                    });
                }
            }
        }
        finally { await Drop(); }
        return JsonSerializer.Serialize(rows, new JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
    }

    // Puts one responsibility under the manager (user = true) or back to the staff member (user = false), then 決定.
    // Does nothing when it already is as wanted. Verified by reading it again after the confirmation.
    internal static async Task<string> Set(int tab, int group, int index, bool user)
    {
        var gis = RequestHooks.Subsystem;
        if (gis == null) return "no GameInteropSubsystem";
        NewRoot();
        try
        {
            var (session, item) = await Walk(tab, group, index);
            if (item == null) return "no such responsibility";
            var name = (await Value(R + ".i.ResponsibilityName"))?.ToString();
            var now = await Value(R + ".i.IsUserInControl") is bool b && b;
            if (now == user) return $"already: {name}";
            if (await Value(R + ".i.CanHumanChange") is bool cc && !cc) return $"cannot change: {name}";
            InteropReference itemRef = null, sessionRef = null;
            await OnMain(() => { itemRef = (Conv.ToObject(item) as RefBox)?.Ref; sessionRef = (Conv.ToObject(session) as RefBox)?.Ref; });
            if (itemRef == null || sessionRef == null) return "reference missing";
            await OnMain(() => gis.SendEvent(EvToggle, itemRef, TypedValue.Null));
            await Task.Delay(500);
            var mid = await Value(R + ".i.IsUserInControl") is bool m && m;
            await OnMain(() => gis.SendEvent(EvConfirm, sessionRef, TypedValue.Null));
            await Task.Delay(800);
            // re-read from a fresh walk: the confirmed state
            await Drop();
            NewRoot();
            var (_, again) = await Walk(tab, group, index);
            var after = again != null && await Value(R + ".i.IsUserInControl") is bool a && a;
            var ok = after == user;
            Plugin.Log.LogInfo($"delegation: {name}: {(now ? "自ら操作" : "staff")} → {(after ? "自ら操作" : "staff")} (before confirm: {(mid ? "自ら操作" : "staff")}) {(ok ? "ok" : "NG")}");
            return $"{name}: {(ok ? "ok" : "NG")} (before {(now ? "user" : "staff")}, before-confirm {(mid ? "user" : "staff")}, after {(after ? "user" : "staff")})";
        }
        finally { await Drop(); }
    }
}
