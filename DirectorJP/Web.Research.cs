#if RESEARCH
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;

namespace DirectorJP;

// The relay's research calls: looking into FM's screens and types, and sending single actions by hand. with Director's
// normal work uses none of them, so they are only built with -p:Research=true.
internal static partial class Web
{
    // false = not one of these
    static async Task<bool> Research(NetworkStream stream, string method, string path, string body)
    {
        if (method == "POST" && path == "/api/uid")
        {
            // research: property names -> UIDs (FourCC) as the binding system computes them
            var names = body.Split(new[] { ',', '\n' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            var tcs = new TaskCompletionSource<string>();
            MainLoop.MainThread.Enqueue(() =>
            {
                var sb = new StringBuilder();
                foreach (var n in names)
                {
                    try
                    {
                        var span = new Il2CppSystem.ReadOnlySpan<char>(new Il2CppInterop.Runtime.InteropTypes.Arrays.Il2CppStructArray<char>(n.ToCharArray()));
                        uint id = SI.Core.UIDUtil.StringToUID(span);
                        sb.Append(n).Append('\t').Append(Conv.FourCCName(id)).Append('\t').Append(id.ToString("X8")).Append('\n');
                    }
                    catch (Exception e) { sb.Append(n).Append("\terror ").Append(e.Message).Append('\n'); }
                }
                tcs.TrySetResult(sb.ToString());
            });
            await Send(stream, 200, "text/plain; charset=utf-8", await tcs.Task);
        }
        else if (method == "POST" && path == "/api/propname")
        {
            // research, read only: FourCC property codes (as /api/dumptype lists them) -> the names binding paths use,
            // from the game's registry (PropertyID.GetIdentifierSet().GetInfo(id).Name), found by reflection
            var codes = body.Split(new[] { ',', '\n' }, StringSplitOptions.RemoveEmptyEntries);
            var tcs = new TaskCompletionSource<string>();
            MainLoop.MainThread.Enqueue(() => tcs.TrySetResult(Probe.PropNames(codes)));
            await Send(stream, 200, "text/plain; charset=utf-8", await tcs.Task);
        }
        else if (method == "POST" && path == "/api/dumptype")
        {
            var tcs = new TaskCompletionSource<string>();
            MainLoop.MainThread.Enqueue(() => tcs.TrySetResult(Probe.DumpType(body.Trim())));
            await Send(stream, 200, "text/plain; charset=utf-8", await tcs.Task);
        }
        else if (method == "POST" && path == "/api/focus/event")
        {
            uint id = 0; int? data = null;
            try
            {
                var r = JsonDocument.Parse(body).RootElement;
                var ids = r.GetProperty("id").GetString();
                id = ids.Length == 4 ? (uint)(ids[0] << 24 | ids[1] << 16 | ids[2] << 8 | ids[3]) : Convert.ToUInt32(ids, 16);
                if (r.TryGetProperty("data", out var d) && d.ValueKind == JsonValueKind.Number) data = d.GetInt32();
            }
            catch { }
            var result = id == 0x37 ? "refused: create" : await FocusWriter.TestEvent(id, data);
            await SendJson(stream, new { result, id = id.ToString("X8") });
        }
        else if (method == "POST" && path == "/api/uitree")
        {
            MainLoop.MainThread.Enqueue(() => UiDump.Write());
            await SendJson(stream, new { ok = true });
        }
        else if (method == "POST" && path == "/api/actions/list")
        {
            await Send(stream, 200, "application/json; charset=utf-8", await Actions.List(body));
        }
        else if (method == "POST" && path == "/api/actions/run")
        {
            string pl = "", ln = "AllActions", bp = "djpa.game"; int idx = -1;
            try { var r = JsonDocument.Parse(body).RootElement; pl = r.GetProperty("player").GetString(); idx = r.GetProperty("index").GetInt32(); if (r.TryGetProperty("list", out var l)) ln = l.GetString(); if (r.TryGetProperty("base", out var b)) bp = b.GetString(); } catch { }
            await Send(stream, 200, "application/json; charset=utf-8", idx < 0 ? "{\"error\":\"index\"}" : await Actions.Run(pl, ln, idx, bp));
        }
        else if (method == "POST" && path == "/api/deleg/set")
        {
            int tab = 3, grp = 0, idx = 0; bool user = false; bool ok = false;
            try { var r = JsonDocument.Parse(body).RootElement; tab = r.GetProperty("tab").GetInt32(); grp = r.GetProperty("group").GetInt32(); idx = r.GetProperty("index").GetInt32(); user = r.GetProperty("user").GetBoolean(); ok = true; } catch { }
            await SendJson(stream, new { result = ok ? await Delegation.Set(tab, grp, idx, user) : "bad request" });
        }
        else if (method == "POST" && path == "/api/continue")
        {
            uint ev = 0x0D;
            try { var e = JsonDocument.Parse(body).RootElement.GetProperty("event").GetString(); ev = e.Length == 4 ? (uint)(e[0] << 24 | e[1] << 16 | e[2] << 8 | e[3]) : Convert.ToUInt32(e, 16); } catch { }
            await SendJson(stream, new { result = await Inbox.Continue(ev) });
        }
        else if (method == "POST" && path == "/api/board/put")
        {
            // {"key": "SDの判定", "value": ...}: a section of the DoF's document written by the exe (value null removes it)
            string key = null; object val = null;
            try
            {
                var r = JsonDocument.Parse(body).RootElement;
                key = r.GetProperty("key").GetString();
                if (r.TryGetProperty("value", out var v) && v.ValueKind != JsonValueKind.Null) val = Plain(v);
            }
            catch { }
            if (key != null) Board.StoreExtra(key, val);
            await SendJson(stream, new { ok = key != null });
        }
        else if (method == "POST" && path == "/api/inbox/list")
        {
            await Send(stream, 200, "application/json; charset=utf-8", await Inbox.List());
        }
        else if (method == "POST" && path == "/api/inbox/respond")
        {
            long id = -1; string label = null; bool dry = true; bool ok = false;
            try { var r = JsonDocument.Parse(body).RootElement; id = r.GetProperty("id").GetInt64(); label = r.GetProperty("label").GetString(); if (r.TryGetProperty("dryRun", out var d)) dry = d.GetBoolean(); ok = true; } catch { }
            await SendJson(stream, new { result = ok ? await Inbox.Respond(id, label, dry) : "bad request" });
        }
        else if (method == "POST" && path == "/api/focus/try")
        {
            await Send(stream, 200, "application/json; charset=utf-8", await FocusWriter.Try(body));
        }
        else if (method == "POST" && path == "/api/record")
        {
            bool on = false;
            try { on = JsonDocument.Parse(body).RootElement.GetProperty("on").GetBoolean(); } catch { }
            var file = on ? Recorder.Start() : Recorder.Stop();
            await SendJson(stream, new { on = Recorder.On, file });
        }
        else if (method == "POST" && path == "/api/dumpprops")
        {
            MainLoop.MainThread.Enqueue(() =>
            {
                Fetch.DumpProps(typeof(FM.UI.ClubReference));
                Fetch.DumpProps(typeof(FM.UI.TeamConfidenceReference));
                Fetch.DumpProps(typeof(FM.UI.TeamReference));
            });
            await SendJson(stream, new { ok = true });
        }
        else return false;
        return true;
    }

    // JSON → plain values (string, double, bool, List<object>, Dictionary<string, object>)
    static object Plain(JsonElement e) => e.ValueKind switch
    {
        JsonValueKind.String => e.GetString(),
        JsonValueKind.Number => e.GetDouble(),
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        JsonValueKind.Array => e.EnumerateArray().Select(Plain).ToList(),
        JsonValueKind.Object => e.EnumerateObject().ToDictionary(p => p.Name, p => Plain(p.Value)),
        _ => null,
    };
}
#endif
