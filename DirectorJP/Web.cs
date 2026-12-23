using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Threading.Tasks;

namespace DirectorJP;

// The local relay with Director's app talks to: http://127.0.0.1:47827/ (loopback only).
//   GET  /api/state  status and club
// Web pages are refused: a browser names the page in Origin, the app sends none. The calls only research needs are in Web.Research.cs and are not built
// unless asked for: dotnet build -p:Research=true
internal static partial class Web
{
    internal static int Port = 47827;
    static TcpListener s_listener;
    static readonly JsonSerializerOptions s_json = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    internal static void Start()
    {
        Open();
        Task.Run(Watch);
    }

    static void Open()
    {
        try
        {
            try { s_listener?.Stop(); } catch { }
            s_listener = new TcpListener(IPAddress.Loopback, Port);
            s_listener.Start();
            Task.Run(Loop);
            Plugin.Log.LogInfo($"relay: http://127.0.0.1:{Port}/");
        }
        catch (Exception e) { Plugin.Log.LogError($"relay failed to start: {e.Message}"); }
    }

    // the relay must always answer (the app runs beside FM all the time): if the listener stops, open it again
    static async Task Watch()
    {
        while (true)
        {
            await Task.Delay(15000);
            bool alive = false;
            try { alive = s_listener?.Server?.IsBound == true; } catch { }
            if (!alive) { Plugin.Log.LogWarning("relay: listener was down, opening it again"); Open(); }
        }
    }

    static async Task Loop()
    {
        var mine = s_listener;
        while (true)
        {
            TcpClient c;
            try { c = await mine.AcceptTcpClientAsync(); }
            catch (Exception e)
            {
                Plugin.Log.LogWarning($"relay: accept failed ({e.GetType().Name}: {e.Message}), reopening");
                if (ReferenceEquals(mine, s_listener)) { await Task.Delay(1000); Open(); }
                return;
            }
            _ = Task.Run(() => Handle(c));
        }
    }

    static async Task Handle(TcpClient client)
    {
        using (client)
        {
            try
            {
                var stream = client.GetStream();
                var (method, path, body, fromPage) = await ReadRequest(stream);
                if (method == null) return;
                if (fromPage) { await Send(stream, 403, "text/plain; charset=utf-8", "refused"); return; }
#if RESEARCH
                if (await Research(stream, method, path, body)) return;
#endif
                if (method == "GET" && path == "/api/state") await SendJson(stream, State());
                else if (method == "POST" && path == "/api/fetch") { Fetch.Requested = true; await SendJson(stream, new { ok = true }); }
                else if (method == "POST" && path == "/api/actions/one")
                {
                    string pl = "", key = ""; bool run = false;
                    try { var r = JsonDocument.Parse(body).RootElement; pl = r.GetProperty("player").GetString(); key = r.GetProperty("key").GetString(); if (r.TryGetProperty("run", out var rv)) run = rv.GetBoolean(); } catch { }
                    await Send(stream, 200, "application/json; charset=utf-8", await Actions.One(pl, key, run));
                }
                else if (method == "POST" && path == "/api/deleg/list")
                {
                    int tab = 3;
                    try { tab = JsonDocument.Parse(body).RootElement.GetProperty("tab").GetInt32(); } catch { }
                    await Send(stream, 200, "application/json; charset=utf-8", await Delegation.List(tab));
                }
                // ---- the relay for with Director's exe (Relay.cs) ----
                else if (method == "POST" && path == "/api/rpc")
                {
                    await Send(stream, 200, "application/json; charset=utf-8", await Relay.Run(body));
                }
                else if (method == "GET" && path == "/api/doc")
                {
                    // the club data the plugin has collected
                    await Send(stream, 200, "application/json; charset=utf-8", Board.CurrentJson ?? "null");
                }
                else if (method == "GET" && path == "/api/youth")
                {
                    // the club's U-21/U-18… players with the coaches' stars (Active's youth fetch), for with Director
                    await SendJson(stream, new
                    {
                        team = Board.CurrentTeam,
                        day = Board.CurrentGameDay?.ToString("yyyy-MM-dd"),
                        youth = Board.YouthRaw?.Select(p => p.ToDictionary(kv => kv.Key, kv => Conv.Jsonable(kv.Value))).ToList(),
                    });
                }
                else if (method == "GET" && path == "/api/context")
                {
                    // the raw club data the exe judges with (squad, focuses, planner as captured, budget, registration)
                    await SendJson(stream, new
                    {
                        club = Board.CurrentClubName,
                        team = Board.CurrentTeam,
                        day = Board.CurrentGameDay?.ToString("yyyy-MM-dd"),
                        squad = Board.SquadRaw?.Select(p => p.ToDictionary(kv => kv.Key, kv => Conv.Jsonable(kv.Value))).ToList(),
                        focuses = Board.FocusesRaw?.Select(p => p.ToDictionary(kv => kv.Key, kv => Conv.Jsonable(kv.Value))).ToList(),
                        planner = Board.PlannerRaw?.Select(p => p.ToDictionary(kv => kv.Key, kv => Conv.Jsonable(kv.Value))).ToList(),
                        transferBudget = Board.TransferBudgetText,
                        registrationFull = Board.RegistrationFull,
                        qualifiedFocusAreas = true,
                        multiCountryAreas = true,
                    });
                }
                else if (method == "POST" && path == "/api/focus/create")
                {
                    FocusWriter.Spec spec = null;
                    try { spec = JsonSerializer.Deserialize<FocusWriter.Spec>(body); } catch { }
                    var result = spec == null ? "bad spec" : await FocusWriter.Create(spec);
                    await SendJson(stream, new { result });
                }
                else if (method == "POST" && path == "/api/probe")
                {
                    await Send(stream, 200, "application/json; charset=utf-8", await Probe.Run(body));
                }
                else await Send(stream, 404, "text/plain; charset=utf-8", "not found");
            }
            catch (Exception e) { Plugin.Log.LogWarning($"relay: {e.Message}"); }
        }
    }

    static object State() => new
    {
        status = Board.CurrentStatus,
        reason = Board.CurrentReason,
        club = Board.CurrentClubName,
    };

    static async Task<(string, string, string, bool)> ReadRequest(NetworkStream s)
    {
        var buf = new MemoryStream();
        var tmp = new byte[8192];
        int headerEnd = -1;
        while (headerEnd < 0)
        {
            int n = await s.ReadAsync(tmp, 0, tmp.Length);
            if (n <= 0) return (null, null, null, false);
            buf.Write(tmp, 0, n);
            headerEnd = IndexOf(buf.GetBuffer(), (int)buf.Length, "\r\n\r\n");
            if (buf.Length > 1 << 20) return (null, null, null, false);
        }
        var head = Encoding.ASCII.GetString(buf.GetBuffer(), 0, headerEnd);
        var lines = head.Split("\r\n");
        var first = lines[0].Split(' ');
        if (first.Length < 2) return (null, null, null, false);
        int len = 0;
        bool fromPage = false;
        foreach (var l in lines.Skip(1))
            if (l.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase)) int.TryParse(l.Substring(15).Trim(), out len);
            else if (l.StartsWith("Origin:", StringComparison.OrdinalIgnoreCase)) fromPage = true;
        len = Math.Min(len, 1 << 20);
        int have = (int)buf.Length - headerEnd - 4;
        while (have < len)
        {
            int n = await s.ReadAsync(tmp, 0, tmp.Length);
            if (n <= 0) break;
            buf.Write(tmp, 0, n);
            have += n;
        }
        var body = Encoding.UTF8.GetString(buf.GetBuffer(), headerEnd + 4, Math.Max(0, Math.Min(have, len)));
        return (first[0], first[1].Split('?')[0], body, fromPage);
    }

    static int IndexOf(byte[] b, int count, string pat)
    {
        var p = Encoding.ASCII.GetBytes(pat);
        for (int i = 0; i + p.Length <= count; i++)
        {
            int j = 0;
            while (j < p.Length && b[i + j] == p[j]) j++;
            if (j == p.Length) return i;
        }
        return -1;
    }

    static Task SendJson(NetworkStream s, object o) =>
        Send(s, 200, "application/json; charset=utf-8", JsonSerializer.Serialize(o, s_json));

    static async Task Send(NetworkStream s, int code, string type, string text)
    {
        var body = Encoding.UTF8.GetBytes(text);
        var head = $"HTTP/1.1 {code} {(code switch { 200 => "OK", 403 => "Forbidden", _ => "Not Found" })}\r\nContent-Type: {type}\r\nContent-Length: {body.Length}\r\n" +
                   "Cache-Control: no-store\r\nConnection: close\r\n\r\n";
        var h = Encoding.ASCII.GetBytes(head);
        await s.WriteAsync(h, 0, h.Length);
        await s.WriteAsync(body, 0, body.Length);
    }
}
