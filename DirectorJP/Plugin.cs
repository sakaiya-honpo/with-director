using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using BepInEx;
using BepInEx.Unity.IL2CPP;
using HarmonyLib;
using FM.GamePlugin;
using SI.Core;
using DateTime = System.DateTime;

namespace DirectorJP;

// DirectorJP: collects the human club's board data passively (see Board). It never sends anything to the engine:
// it only watches the UI's own requests and the engine's answers, and writes BepInEx/DirectorJP/board/<club>.json.
// - Optional research capture (config RawCapture): every engine -> UI response and UI -> engine request
//   goes to BepInEx/DirectorJP/capture_*.txt; F8 writes a marker line there.
[BepInPlugin("sakaiya.directorjp", "with Director", "0.9.0")] // GUID kept: config, history and folders stay where they are
public class Plugin : BasePlugin
{
    internal static new BepInEx.Logging.ManualLogSource Log;
    internal static Capture Cap;

    public override void Load()
    {
        Log = base.Log;
        SessionLog.Start();
        var raw = Config.Bind("Research", "RawCapture", false,
            "Write every engine response and UI request to BepInEx/DirectorJP/capture_*.txt (large files).").Value;
        var dir = Path.Combine(Paths.BepInExRootPath, "DirectorJP");
        Directory.CreateDirectory(dir);
        Cap = new Capture(dir, raw);
        var harmony = new Harmony("sakaiya.directorjp");
        ReceiverHooks.Install(harmony);
        RequestHooks.Install(harmony, raw);
        Recorder.Install(harmony);
        Board.Start();
        // the section keeps its old name so that an existing config file still applies
        Web.Port = Config.Bind("Chat", "Port", 47827, "Local relay for with Director's app: http://127.0.0.1:<port>/ (loopback only).").Value;
        Fetch.Enabled = Config.Bind("Chat", "ActiveFetch", true,
            "Fetch the SD / DoF, vision and board data through FM's binding system without opening screens. with Director needs it.").Value;
        Web.Start();
        try { AddComponent<MainLoop>(); }
        catch (Exception e) { Log.LogError($"main loop: could not add component: {e}"); }
        if (raw) Hotkeys.Start();
        Log.LogInfo(raw ? $"DirectorJP loaded, raw capture to {Cap.FilePath}" : "DirectorJP loaded (passive board collector)");
    }
}

internal static class ReceiverHooks
{
    static long s_calls;
    static bool s_keysOk = true;

    internal static void Install(Harmony h)
    {
        var target = AccessTools.Method(typeof(GameReceiver), nameof(GameReceiver.SendDataResponse));
        // Preferred: a postfix that also receives the key span. If the IL2CPP backend cannot marshal it, fall back.
        if (!TryPatch(h, target, nameof(AfterResponseWithKeys)))
        {
            s_keysOk = false;
            TryPatch(h, target, nameof(AfterResponse));
        }
    }

    static bool TryPatch(Harmony h, System.Reflection.MethodBase target, string postfix)
    {
        try
        {
            h.Patch(target, postfix: new HarmonyMethod(typeof(ReceiverHooks), postfix));
            Plugin.Log.LogInfo($"patched {target?.DeclaringType?.Name}.{target?.Name} with {postfix}");
            return true;
        }
        catch (Exception e) { Plugin.Log.LogError($"patch {postfix} failed: {e.Message}"); return false; }
    }

    static void AfterResponseWithKeys(GameReceiver __instance, Il2CppSystem.Span<ulong> keys)
    {
        ulong[] ka = null;
        if (s_keysOk)
        {
            try
            {
                var arr = keys.ToArray();
                ka = new ulong[arr.Length];
                for (int i = 0; i < ka.Length; i++) ka[i] = arr[i];
            }
            catch (Exception e)
            {
                s_keysOk = false;
                Plugin.Cap.Note("key span unreadable: " + e.Message);
            }
        }
        Dump(__instance, ka);
    }

    static void AfterResponse(GameReceiver __instance) => Dump(__instance, null);

    static void Dump(GameReceiver receiver, ulong[] keys)
    {
        try
        {
            if (++s_calls == 1) Plugin.Log.LogInfo("first SendDataResponse seen");
            var values = receiver?.m_resusableTypedList;
            RequestHooks.Collect(keys, values);
            if (!Plugin.Cap.Enabled) return;
            int vc = values?.Count ?? 0;
            var sb = new StringBuilder(256);
            sb.Append("keys=").Append(keys?.Length.ToString() ?? "?").Append(" values=").Append(vc).Append('\n');
            if (keys != null)
                foreach (var k in keys) sb.Append("  k ").Append(k.ToString("X16")).Append('\n');
            for (int j = 0; j < vc; j++)
            {
                var v = values[j];
                sb.Append("  v[").Append(j).Append("] ").Append(TypeOf(v)).Append(" = ").Append(TextOf(v)).Append('\n');
            }
            Plugin.Cap.Batch(sb.ToString());
        }
        catch (Exception e) { Plugin.Cap.Note("dump error: " + e.Message); }
    }

    static string TypeOf(TypedValue v)
    {
        try { return v == null ? "null" : v.IsNull ? "Null" : v.DataType?.Name ?? "?"; }
        catch { return "?"; }
    }

    static string TextOf(TypedValue v)
    {
        var sb = new StringBuilder();
        Render(v, sb, 0);
        var s = sb.ToString();
        return s.Length > 6000 ? s.Substring(0, 6000) + "…" : s;
    }

    // Expands nested Lists of TypedValue and Records (property id -> value dictionaries) so text is visible.
    static void Render(TypedValue v, StringBuilder sb, int depth)
    {
        try
        {
            if (v == null || v.IsNull) { sb.Append("null"); return; }
            if (sb.Length > 6000) { sb.Append("…"); return; }
            var obj = v.Get();
            var tname = v.DataType?.Name ?? "?";
            if (tname == "String")
            {
                sb.Append('"').Append(Clean(obj?.ToString())).Append('"');
                return;
            }
            var list = obj?.TryCast<Il2CppSystem.Collections.Generic.List<TypedValue>>();
            if (list != null)
            {
                sb.Append('[');
                if (depth >= 5) sb.Append(list.Count).Append(" items");
                else
                    for (int i = 0; i < list.Count && i < 60; i++)
                    {
                        if (i > 0) sb.Append("; ");
                        Render(list[i], sb, depth + 1);
                    }
                sb.Append(']');
                return;
            }
            var rec = obj?.TryCast<Record>();
            if (rec != null)
            {
                sb.Append('{').Append(tname);
                if (depth >= 5) sb.Append(" ").Append(rec.Count).Append(" props");
                else
                {
                    int n = 0;
                    foreach (var kv in rec)
                    {
                        if (n++ >= 60) { sb.Append(" …"); break; }
                        sb.Append(' ').Append(kv.Key.ToString("X8")).Append('=');
                        Render(kv.Value, sb, depth + 1);
                    }
                }
                sb.Append('}');
                return;
            }
            var s = v.ToString() ?? "";
            int comma = s.IndexOf(", ", StringComparison.Ordinal);
            if (s.StartsWith("SI.Core.") && comma > 0) s = s.Substring(comma + 2);
            sb.Append(Clean(s));
        }
        catch (Exception e) { sb.Append('<').Append(e.GetType().Name).Append('>'); }
    }

    static string Clean(string s) =>
        (s ?? "").Replace("​", "").Replace("\r", " ").Replace("\n", "\\n");
}

// Watches the UI's requests to the engine (UI -> engine). Read-only prefixes: arguments are never changed.
// OpenChannel tells us which channel key carries which (reference, property); Collect uses that to pick answers.
internal static class RequestHooks
{
    internal static GameInteropSubsystem Subsystem;

    sealed class Channel
    {
        internal string RefType, Identity, Prop;
    }

    static readonly System.Collections.Generic.Dictionary<ulong, Channel> s_channels = new();

    internal static void Install(Harmony h, bool raw)
    {
        var t = typeof(GameInteropSubsystem);
        Patch(h, t, nameof(GameInteropSubsystem.OpenChannel), nameof(OnOpenChannel));
        if (!raw) return;
        Patch(h, t, nameof(GameInteropSubsystem.AddNode), nameof(OnAddNode));
        Patch(h, t, nameof(GameInteropSubsystem.AddData), nameof(OnAddData));
        Patch(h, t, nameof(GameInteropSubsystem.SetTarget), nameof(OnSetTarget));
        Patch(h, t, nameof(GameInteropSubsystem.CloseChannel), nameof(OnCloseChannel));
        Patch(h, t, nameof(GameInteropSubsystem.RemoveNode), nameof(OnRemoveNode));
    }

    static void Patch(Harmony h, Type t, string method, string prefix)
    {
        try
        {
            h.Patch(AccessTools.Method(t, method), prefix: new HarmonyMethod(typeof(RequestHooks), prefix));
            Plugin.Log.LogInfo($"patched {t.Name}.{method}");
        }
        catch (Exception e) { Plugin.Log.LogError($"patch {method} failed: {e.Message}"); }
    }

    static void Grab(GameInteropSubsystem s)
    {
        if (Subsystem == null && s != null) { Subsystem = s; Plugin.Log.LogInfo("got GameInteropSubsystem"); }
    }

    static string Prop(SI.Bindable.Reference.Core.PropertyID p)
    {
        try { return FourCC(p.ID); } catch { return "?"; }
    }

    internal static string FourCC(uint id)
    {
        var b = BitConverter.GetBytes(id);
        Array.Reverse(b);
        foreach (var c in b) if (c < 0x20 || c > 0x7e) return id.ToString("X8");
        return Encoding.ASCII.GetString(b) + "(" + id.ToString("X8") + ")";
    }

    static string Ref(SI.Interop.InteropReference r)
    {
        if (r == null) return "null";
        string type = "?", ident = "", id = "";
        try { type = r.GetIl2CppType().Name; } catch { }
        try { ident = r.GetPersistentIdentity(); } catch { }
        try { id = r.ID.ToString(); } catch { }
        return $"{type}[{ident}|{id}]";
    }

    static void OnOpenChannel(GameInteropSubsystem __instance, SI.Interop.InteropReference reference,
        SI.Bindable.Reference.Core.PropertyID identifier, SI.Bindable.Bindings.Key key)
    {
        Grab(__instance);
        try
        {
            string type = reference?.GetIl2CppType().Name ?? "";
            string prop = Conv.FourCCName(identifier.ID).Trim();
            string ident = "";
            if (type == "PersonReference" || Board.Wants(type, prop, ""))
                try { ident = reference.GetPersistentIdentity(); } catch { }
            if (Board.Wants(type, prop, ident))
                s_channels[key.m_key] = new Channel { RefType = type, Identity = ident, Prop = prop };
            if (Plugin.Cap.Enabled) Plugin.Cap.Note($"REQ open key={key.m_key:X16} prop={Prop(identifier)} ref={Ref(reference)}");
        }
        catch { }
    }

    // Called from the SendDataResponse postfix (main thread).
    internal static void Collect(ulong[] keys, Il2CppSystem.Collections.Generic.List<TypedValue> values)
    {
        if (keys == null || values == null || s_channels.Count == 0) return;
        for (int i = 0; i < keys.Length && i < values.Count; i++)
        {
            if (!s_channels.TryGetValue(keys[i], out var c)) continue;
            try { Board.Store(c.RefType, c.Identity, c.Prop, Conv.ToObject(values[i])); }
            catch (Exception e) { Plugin.Log.LogWarning($"collect {c.Prop}: {e.Message}"); }
        }
    }

    static void OnAddNode(GameInteropSubsystem __instance, SI.Bindable.Bindings.Key key, SI.Bindable.Bindings.Key parentKey,
        SI.Bindable.Reference.Core.PropertyID property)
    {
        Grab(__instance);
        try { Plugin.Cap.Note($"REQ node key={key.m_key:X16} parent={parentKey.m_key:X16} prop={Prop(property)}"); } catch { }
    }

    static void OnAddData(GameInteropSubsystem __instance, SI.Bindable.Bindings.DataKey key)
    {
        Grab(__instance);
        try { Plugin.Cap.Note($"REQ data key={key.m_key:X16}"); } catch { }
    }

    static void OnSetTarget(GameInteropSubsystem __instance, SI.Bindable.Bindings.Key key, SI.Bindable.Bindings.DataKey targetKey)
    {
        Grab(__instance);
        try { Plugin.Cap.Note($"REQ target key={key.m_key:X16} data={targetKey.m_key:X16}"); } catch { }
    }

    static void OnCloseChannel(SI.Bindable.Bindings.Key key)
    {
        try { Plugin.Cap.Note($"REQ close key={key.m_key:X16}"); } catch { }
    }

    static void OnRemoveNode(SI.Bindable.Bindings.Key key)
    {
        try { Plugin.Cap.Note($"REQ remove key={key.m_key:X16}"); } catch { }
    }
}

internal sealed class Capture
{
    const long MaxBytes = 400L * 1024 * 1024;
    readonly object m_lock = new();
    readonly StreamWriter m_writer;
    readonly Stopwatch m_clock = Stopwatch.StartNew();
    readonly Timer m_flush;
    long m_batches;
    int m_markers;
    bool m_full;
    internal string FilePath { get; }
    internal bool Enabled { get; }

    internal Capture(string dir, bool enabled)
    {
        Enabled = enabled;
        if (!enabled) return;
        FilePath = Path.Combine(dir, $"capture_{DateTime.Now:yyyyMMdd_HHmmss}.txt");
        m_writer = new StreamWriter(FilePath, false, new UTF8Encoding(false), 1 << 16);
        m_writer.WriteLine($"# DirectorJP capture {DateTime.Now:s}");
        m_flush = new Timer(_ => Flush(), null, 2000, 2000);
    }


    internal void Batch(string body)
    {
        if (!Enabled) return;
        long n;
        lock (m_lock)
        {
            if (m_full) return;
            n = ++m_batches;
            m_writer.Write($"@ {n} t={m_clock.Elapsed.TotalSeconds:F2} ");
            m_writer.Write(body);
            if (m_writer.BaseStream.Length > MaxBytes)
            {
                m_writer.WriteLine("# size limit reached, capture stopped");
                m_full = true;
            }
        }
        if (n % 1000 == 0) Plugin.Log.LogInfo($"captured {n} batches");
    }

    internal void Marker()
    {
        if (!Enabled) return;
        int n;
        lock (m_lock)
        {
            n = ++m_markers;
            m_writer.WriteLine($"### MARKER {n} t={m_clock.Elapsed.TotalSeconds:F2} after batch {m_batches} ({DateTime.Now:HH:mm:ss})");
            m_writer.Flush();
        }
        Plugin.Log.LogInfo($"MARKER {n} written");
        Hotkeys.Beep();
    }

    internal void Note(string text)
    {
        if (!Enabled) return;
        lock (m_lock) m_writer.WriteLine("# " + text);
    }

    void Flush()
    {
        try { lock (m_lock) m_writer?.Flush(); } catch { }
    }
}

// Polls the keys from a background thread with GetAsyncKeyState, so it works whatever input system FM uses.
// F8 = capture marker (research only, when RawCapture is on).
internal static class Hotkeys
{
    const int VK_F8 = 0x77;
    [DllImport("user32.dll")] static extern short GetAsyncKeyState(int vKey);
    [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint pid);
    [DllImport("user32.dll")] static extern bool MessageBeep(uint type);

    internal static void Beep(bool error = false)
    {
        try { MessageBeep(error ? 0x10u : 0x40u); } catch { } // MB_ICONHAND for errors, MB_ICONASTERISK otherwise
    }

    internal static void Start()
    {
        var pid = (uint)Environment.ProcessId;
        var t = new Thread(() =>
        {
            bool down = false;
            while (true)
            {
                Thread.Sleep(40);
                bool now = (GetAsyncKeyState(VK_F8) & 0x8000) != 0;
                if (now && !down)
                {
                    GetWindowThreadProcessId(GetForegroundWindow(), out var fg);
                    if (fg == pid) Plugin.Cap.Marker();
                }
                down = now;
            }
        }) { IsBackground = true, Name = "DirectorJP hotkeys" };
        t.Start();
    }
}
