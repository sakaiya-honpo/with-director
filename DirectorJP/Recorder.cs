using System;
using System.IO;
using System.Text;
using System.Text.Json;
using FM.GamePlugin;
using HarmonyLib;
using SI.Core;
using DateTime = System.DateTime;

namespace DirectorJP;

// Research: records what the UI sends to the game while the manager does something by hand (e.g. creates a
// recruitment focus), so the same steps can be replayed later. Read-only prefixes: nothing is changed or blocked.
// Only writes while recording is on (POST /api/record {"on":true|false}). One file per recording in BepInEx/DirectorJP.
internal static class Recorder
{
    static readonly object s_lock = new();
    static StreamWriter s_w;
    static DateTime s_started;
    internal static bool On => s_w != null;
    internal static string FilePath { get; private set; }

    internal static void Install(Harmony h)
    {
        s_harmony = h;
        var t = typeof(GameInteropSubsystem);
        Patch(h, t, nameof(GameInteropSubsystem.SendEvent), nameof(OnSendEvent));
        // SendSicoreEvent / SetData: under test (FM died at start with all hooks)
        if (false) Patch(h, t, nameof(GameInteropSubsystem.SendSicoreEvent), nameof(OnSendSicoreEvent));
        // SetData: hooking it kills FM at startup (probably called off the main thread). Never patch.
        if (false) Patch(h, t, nameof(GameInteropSubsystem.SetData), nameof(OnSetData));
        Patch(h, t, nameof(GameInteropSubsystem.AddData), nameof(OnAddData));
        Patch(h, t, nameof(GameInteropSubsystem.SetTarget), nameof(OnSetTarget));
        Patch(h, t, nameof(GameInteropSubsystem.AddNode), nameof(OnAddNode));
        Patch(h, t, nameof(GameInteropSubsystem.OpenChannel), nameof(OnOpenChannel));
    }

    static void Patch(Harmony h, Type t, string method, string prefix)
    {
        try { h.Patch(AccessTools.Method(t, method), prefix: new HarmonyMethod(typeof(Recorder), prefix)); Plugin.Log.LogInfo($"recorder: patched {method}"); }
        catch (Exception e) { Plugin.Log.LogError($"recorder: patch {method} failed: {e.Message}"); }
    }

    static Harmony s_harmony;
    static bool s_setPatched;

    // Bindings.SetInternal: every value the UI writes (dropdowns, checkboxes...), on the main thread. Patched only when
    // a recording starts (not at game start, where the engine-side SetData hook killed FM), and logs only while recording.
    static void PatchSet()
    {
        if (s_setPatched || s_harmony == null) return;
        s_setPatched = true;
        try
        {
            s_harmony.Patch(AccessTools.Method(typeof(SI.Bindable.Bindings), "SetInternal"), prefix: new HarmonyMethod(typeof(Recorder), nameof(OnBindingSet)));
            Plugin.Log.LogInfo("recorder: patched Bindings.SetInternal");
        }
        catch (Exception e) { Plugin.Log.LogError($"recorder: patch SetInternal failed: {e.Message}"); }
    }

    static void OnBindingSet(SI.Bindable.Bindings __instance, ref SI.Bindable.Bindings.Key key, TypedValue value, SI.Bindable.Bindings.SetFlags flags)
    {
        if (!On) return;
        try
        {
            string path = "?";
            try { path = __instance.GetPathDebug(ref key); } catch { }
            // writes meant for the game, plus anything about transfer status / asking price (that dialog wrote without the flag)
            if ((flags & SI.Bindable.Bindings.SetFlags.UpdateHandler) == 0
                && (path == null || !System.Text.RegularExpressions.Regex.IsMatch(path, "TransferStatus|AskingPrice|askingprice|LoanStatus", System.Text.RegularExpressions.RegexOptions.IgnoreCase))) return;
            if (path != null && path.StartsWith("djp")) return; // ours
            W($"SET {path} = {Val(value)} ({flags})");
        }
        catch { }
    }

    internal static string Start()
    {
        PatchSet();
        lock (s_lock)
        {
            if (s_w != null) return FilePath;
            var dir = Path.Combine(BepInEx.Paths.BepInExRootPath, "DirectorJP", "records");
            Directory.CreateDirectory(dir);
            FilePath = Path.Combine(dir, $"record_{DateTime.Now:yyyyMMdd_HHmmss}.log");
            s_w = new StreamWriter(new FileStream(FilePath, FileMode.Create, FileAccess.Write, FileShare.ReadWrite), new UTF8Encoding(false)) { AutoFlush = true };
            s_started = DateTime.Now;
            Plugin.Log.LogInfo($"recorder: on → {FilePath}");
            return FilePath;
        }
    }

    internal static string Stop()
    {
        lock (s_lock)
        {
            if (s_w == null) return null;
            try { s_w.Dispose(); } catch { }
            s_w = null;
            Plugin.Log.LogInfo("recorder: off");
            return FilePath;
        }
    }

    static void W(string line)
    {
        lock (s_lock)
        {
            if (s_w == null) return;
            try { s_w.WriteLine($"{(DateTime.Now - s_started).TotalSeconds,8:F3} {line}"); } catch { }
        }
    }

    static string Val(TypedValue v)
    {
        try
        {
            if (v == null || v.IsNull) return "null";
            var raw = ""; try { raw = v.ToString(); if (raw.Length > 80) raw = raw.Substring(0, 80); } catch { }
            return JsonSerializer.Serialize(Conv.Jsonable(Conv.ToObject(v)), new JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }) + "  <" + raw + ">";
        }
        catch (Exception e) { return "(?" + e.Message + ")"; }
    }

    static string Ref(SI.Interop.InteropReference r)
    {
        if (r == null) return "null";
        string type = "?", ident = "";
        try { type = r.GetIl2CppType().Name; } catch { }
        try { ident = r.GetPersistentIdentity(); } catch { }
        return $"{type}[{ident}]";
    }

    static void OnSendEvent(uint eventID, SI.Interop.InteropReference objectTo, TypedValue data)
    {
        if (!On) return;
        try { W($"EVENT {Conv.FourCCName(eventID)} ({eventID:X8}) to={Ref(objectTo)} data={Val(data)}"); } catch { }
    }

    static void OnSendSicoreEvent(uint eventID)
    {
        if (!On) return;
        try { W($"SICORE {Conv.FourCCName(eventID)} ({eventID:X8})"); } catch { }
    }

    static void OnSetData(SI.Bindable.Bindings.DataKey key, TypedValue value)
    {
        if (!On) return;
        try { W($"SETDATA {key.m_key:X16} = {Val(value)}"); } catch { }
    }

    static void OnAddData(SI.Bindable.Bindings.DataKey key)
    {
        if (!On) return;
        try { W($"ADDDATA {key.m_key:X16}"); } catch { }
    }

    static void OnSetTarget(SI.Bindable.Bindings.Key key, SI.Bindable.Bindings.DataKey targetKey)
    {
        if (!On) return;
        try { W($"TARGET {key.m_key:X16} -> {targetKey.m_key:X16}"); } catch { }
    }

    static void OnAddNode(SI.Bindable.Bindings.Key key, SI.Bindable.Bindings.Key parentKey, SI.Bindable.Reference.Core.PropertyID property)
    {
        if (!On) return;
        try { W($"NODE {key.m_key:X16} parent={parentKey.m_key:X16} prop={Conv.FourCCName(property.ID)}"); } catch { }
    }

    static void OnOpenChannel(SI.Interop.InteropReference reference, SI.Bindable.Reference.Core.PropertyID identifier, SI.Bindable.Bindings.Key key)
    {
        if (!On) return;
        try { W($"OPEN {key.m_key:X16} prop={Conv.FourCCName(identifier.ID)} ref={Ref(reference)}"); } catch { }
    }
}
