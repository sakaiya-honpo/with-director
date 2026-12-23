using System.Net.Http;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace WithDirector;

// The game, through the relay inside FM (the DirectorJP plugin, http://127.0.0.1:47827).
// Everything comes back as plain values: string, double, bool, List<object>, Dictionary<string, object>, null.
// References to game objects arrive as text ("PersonReference[...]").
internal static class Game
{
    const string Base = "http://127.0.0.1:47827";
    static readonly HttpClient s_http = new() { Timeout = TimeSpan.FromSeconds(180) };
    // 見るだけモード (WithDirector.exe --readonly): nothing that changes the game is sent
    internal static bool ReadOnly;

    internal static readonly JsonSerializerOptions Json = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    internal sealed class Var
    {
        public string name { get; set; }
        public string from { get; set; }
        public int index { get; set; } = -1;
        public int? value { get; set; } // a number variable (e.g. the planner's SquadPlanType / PositionIndex)
    }

    const long SlowCallMs = 2500;

    static async Task<JsonElement?> Post(string path, object body, CancellationToken cancellation = default)
    {
        try
        {
            var text = body as string ?? JsonSerializer.Serialize(body, Json);
            var clock = System.Diagnostics.Stopwatch.StartNew();
            using var res = await s_http.PostAsync(Base + path, new StringContent(text, Encoding.UTF8, "application/json"), cancellation);
            res.EnsureSuccessStatusCode();
            var s = await res.Content.ReadAsStringAsync();
            // slow round trips name themselves, so the next speed pass works from measurements instead of guesses
            if (clock.ElapsedMilliseconds >= SlowCallMs)
                Log.Add($"遅い問い合わせ {clock.ElapsedMilliseconds:N0}ms {path} {(text.Length > 160 ? text[..160] + "…" : text)}");
            using var doc = JsonDocument.Parse(s);
            return doc.RootElement.Clone();
        }
        catch (Exception e) { Log.Error($"{path}: ", e); return null; }
    }

    static async Task<JsonElement?> Get(string path)
    {
        try
        {
            var s = await s_http.GetStringAsync(Base + path);
            using var doc = JsonDocument.Parse(s);
            return doc.RootElement.Clone();
        }
        catch (Exception e) { Log.Error($"{path}: ", e); return null; }
    }

    internal static async Task<bool> Connected()
    {
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            using var res = await s_http.GetAsync(Base + "/api/state", cts.Token);
            return res.IsSuccessStatusCode;
        }
        catch { return false; }
    }

    // This endpoint requests a fresh read of FM's context and does not change the save.
    internal static async Task RequestContextRefresh()
    {
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            using var body = new StringContent("{}", Encoding.UTF8, "application/json");
            using var reply = await s_http.PostAsync(Base + "/api/fetch", body, timeout.Token);
            reply.EnsureSuccessStatusCode();
        }
        catch (Exception error) when (error is HttpRequestException or OperationCanceledException)
        {
            Log.Error("スカッド能力評価の再取得：", error);
        }
    }

    // Read paths, with temporary variables first (names must start with "djpq.").
    internal static async Task<Dictionary<string, object>> Probe(IEnumerable<string> paths, List<Var> vars = null, int timeout = 8,
        CancellationToken cancellation = default)
    {
        var r = await Post("/api/probe", new { vars = vars ?? new List<Var>(), paths = paths.ToList(), timeout }, cancellation);
        if (r is not JsonElement e || !e.TryGetProperty("result", out var res)) return new();
        return Plain(res) as Dictionary<string, object> ?? new();
    }

    // A player with no club (a free agent) never answers the fields under his club, and one unanswered path holds the
    // whole read to its timeout (4 s and 8 s a player): the club is asked first, its fields only when there
    // is one. The second question costs about 0.1 s, so a club's fields are asked once a day. player = the path the
    // paths hang from.
    internal static async Task<Dictionary<string, object>> ProbePlayer(IEnumerable<string> paths, List<Var> vars, int timeout, string player)
    {
        string club = player + ".Club";
        var all = paths.ToList();
        var under = all.Where(path => path.StartsWith(club + ".", StringComparison.Ordinal)).ToList();
        var result = await Probe(all.Except(under).Append(player).Append(club).Distinct(), vars, timeout);
        if (under.Count == 0 || result.GetValueOrDefault(club) is not string reference) return result;
        var today = (Ctx.SaveSession, Ctx.CurrentGameDay);
        if (s_clubDay != today) { s_clubFields.Clear(); s_clubDay = today; }
        var unknown = new List<string>();
        foreach (var path in under)
            if (s_clubFields.TryGetValue(reference + path[club.Length..], out var kept)) result[path] = kept;
            else unknown.Add(path);
        if (unknown.Count == 0) return result;
        var rest = await Probe(unknown.Append(player).Append(club), vars, timeout);
        if (rest.GetValueOrDefault(player) as string != result.GetValueOrDefault(player) as string
            || rest.GetValueOrDefault(club) as string != reference) return result;
        foreach (var path in unknown)
            if (rest.GetValueOrDefault(path) is { } value) result[path] = s_clubFields[reference + path[club.Length..]] = value;
        return result;
    }

    static (string Session, DateTime? Day) s_clubDay;
    static readonly Dictionary<string, object> s_clubFields = new(); // club reference + field → what FM answered

    // ProbePlayer for many players at once, in requests of `chunk` players: the same answers, a third of the time
    // (15 candidates with the full read: 2.6 s one by one, 0.9 s together). Each item has its own variables
    // (distinct names); items whose variables clash are read one by one. A silent field holds its request to the
    // timeout once for the whole request instead of once a player.
    internal static async Task<List<Dictionary<string, object>>> ProbePlayers(
        IReadOnlyList<(IEnumerable<string> Paths, List<Var> Vars, string Player)> items, int timeout, int chunk = 15)
    {
        var results = new List<Dictionary<string, object>>(items.Count);
        for (int start = 0; start < items.Count; start += chunk)
        {
            var part = items.Skip(start).Take(chunk).Select(item =>
            {
                string club = item.Player + ".Club";
                var all = item.Paths.ToList();
                var under = all.Where(path => path.StartsWith(club + ".", StringComparison.Ordinal)).ToList();
                return (item.Vars, item.Player, Club: club, All: all, Under: under);
            }).ToList();
            var vars = part.SelectMany(item => item.Vars ?? new()).ToList();
            bool clash = vars.GroupBy(v => v.name).Any(group => group.Select(v => (v.from, v.index, v.value)).Distinct().Count() > 1)
                || part.Select(item => item.Player).Distinct().Count() != part.Count;
            if (clash || part.Count == 1)
            {
                foreach (var item in part) results.Add(await ProbePlayer(item.All, item.Vars, timeout, item.Player));
                continue;
            }
            vars = vars.GroupBy(v => v.name).Select(group => group.First()).ToList();
            var first = await Probe(part.SelectMany(item => item.All.Except(item.Under).Append(item.Player).Append(item.Club)).Distinct(),
                vars, timeout);
            var today = (Ctx.SaveSession, Ctx.CurrentGameDay);
            if (s_clubDay != today) { s_clubFields.Clear(); s_clubDay = today; }
            var rows = new List<Dictionary<string, object>>();
            var unknown = new List<string>();
            foreach (var item in part)
            {
                var row = new Dictionary<string, object>();
                foreach (var path in item.All.Except(item.Under).Append(item.Player).Append(item.Club))
                    if (first.TryGetValue(path, out var value)) row[path] = value;
                if (item.Under.Count > 0 && row.GetValueOrDefault(item.Club) is string reference)
                    foreach (var path in item.Under)
                        if (s_clubFields.TryGetValue(reference + path[item.Club.Length..], out var kept)) row[path] = kept;
                        else unknown.Add(path);
                rows.Add(row);
            }
            if (unknown.Count > 0)
            {
                var asked = part.Where(item => item.Under.Any(unknown.Contains)).ToList();
                var rest = await Probe(unknown.Concat(asked.SelectMany(item => new[] { item.Player, item.Club })).Distinct(), vars, timeout);
                for (int k = 0; k < part.Count; k++)
                {
                    var item = part[k];
                    var row = rows[k];
                    if (!item.Under.Any(unknown.Contains) || row.GetValueOrDefault(item.Club) is not string reference
                        || rest.GetValueOrDefault(item.Player) as string != row.GetValueOrDefault(item.Player) as string
                        || rest.GetValueOrDefault(item.Club) as string != reference) continue;
                    foreach (var path in item.Under.Where(unknown.Contains))
                        if (rest.GetValueOrDefault(path) is { } value) row[path] = s_clubFields[reference + path[item.Club.Length..]] = value;
                }
            }
            results.AddRange(rows);
        }
        return results;
    }

    // The relay's op list (see Relay.cs in the plugin). Returns (results, log).
    internal static Task<(List<object> results, List<string> log)> Rpc(params object[] ops) => Rpc(default, ops);

    static async Task<(List<object> results, List<string> log)> Rpc(CancellationToken cancellation, params object[] ops)
    {
        if (ReadOnly && ops.Any(o => JsonSerializer.Serialize(o, Json) is var t && (t.Contains("\"op\":\"event\"") || t.Contains("\"op\":\"set\""))))
        {
            Log.Add("見るだけモード：ゲームを変える操作は送らなかった");
            return (new(), new() { "readonly" });
        }
        // anything sent to the game may change the messages waiting: the cached inbox listing is no longer trusted
        if (ops.Any(o => JsonSerializer.Serialize(o, Json) is var t && (t.Contains("\"op\":\"event\"") || t.Contains("\"op\":\"set\""))))
            Inbox.MarkDirty();
        var r = await Post("/api/rpc", new { ops }, cancellation);
        if (r is not JsonElement e) return (new(), new() { "no answer" });
        var results = e.TryGetProperty("results", out var rs) ? Plain(rs) as List<object> ?? new() : new();
        var log = e.TryGetProperty("log", out var lg) ? (Plain(lg) as List<object> ?? new()).Select(x => x?.ToString()).ToList() : new();
        foreach (var l in log) Log.Add("rpc: " + l);
        return (results, log);
    }

    internal static async Task<Dictionary<string, object>> ReadRosterFields(IEnumerable<(string Alias, string Reference)> players,
        IEnumerable<string> paths, int timeout, CancellationToken cancellation = default)
    {
        var ops = players.Where(player => OfferPolicy.RefBody(player.Reference) != null)
            .Select(player => (object)new { op = "var", name = player.Alias, refText = OfferPolicy.RefBody(player.Reference) }).ToList();
        var asked = paths.Distinct().Select(path => path.StartsWith("human.", StringComparison.Ordinal) ? path : "@" + path).ToArray();
        if (ops.Count == 0) return new();
        ops.Add(new { op = "read", timeout, paths = asked });
        var (result, _) = await Rpc(cancellation, ops.ToArray());
        return result.LastOrDefault() is Dictionary<string, object> values
            ? values.ToDictionary(item => item.Key.TrimStart('@'), item => item.Value) : new();
    }

    // Several items of one list in one round trip. Each request costs about one FM frame whatever it reads (one player
    // with 9 fields 72 ms, 30 players with 9 fields 88 ms), so a squad read one by one spent seconds on
    // waiting alone. The results keep the single-item keys ("@p.Name"), null where FM did not give the item. An item
    // whose key path did not answer in the batch is asked again alone, as before.
    internal static async Task<List<Dictionary<string, object>>> ReadEach(string listPath, IReadOnlyList<int> indexes,
        IReadOnlyList<string> paths, string key, int timeout, string var = "p", int chunk = 25, string listField = null,
        bool teamContext = false)
    {
        string bare = "@" + var;
        string Renamed(string path, string name) => path == bare ? "@" + name
            : path.StartsWith(bare + ".", StringComparison.Ordinal) ? "@" + name + path[bare.Length..] : path;
        object Bind(int index, string name) => listField == null ? new { op = "var", name, path = listPath, index }
            : new { op = "var", name, path = listPath, index, field = new[] { listField } };
        object[] context = teamContext ? new object[] { new { op = "var", name = "team", path = "human.Club.MainTeam" } } : Array.Empty<object>();
        var rows = new List<Dictionary<string, object>>(indexes.Count);
        for (int start = 0; start < indexes.Count; start += chunk)
        {
            var part = indexes.Skip(start).Take(chunk).ToList();
            var ops = new List<object>(context);
            var asked = new List<string>();
            for (int k = 0; k < part.Count; k++)
            {
                string name = var + "x" + k;
                ops.Add(Bind(part[k], name));
                asked.AddRange(paths.Select(path => Renamed(path, name)));
            }
            ops.Add(new { op = "read", timeout, paths = asked });
            var (r, _) = await Rpc(ops.ToArray());
            var all = r.LastOrDefault() as Dictionary<string, object>;
            for (int k = 0; k < part.Count; k++)
            {
                string name = var + "x" + k;
                Dictionary<string, object> row = null;
                if (all?.GetValueOrDefault(Renamed(key, name)) != null)
                {
                    row = new Dictionary<string, object>();
                    foreach (var path in paths)
                        if (all.TryGetValue(Renamed(path, name), out var value)) row[path] = value;
                }
                else if (part.Count > 1)
                {
                    var (single, _) = await Rpc(context.Append(Bind(part[k], var)).Append(new { op = "read", timeout, paths }).ToArray());
                    row = single.LastOrDefault() as Dictionary<string, object>;
                    if (row?.GetValueOrDefault(key) == null) row = null;
                }
                rows.Add(row);
            }
        }
        return rows;
    }

    internal static async Task<bool> HasSpeakTo(string reference)
    {
        if (string.IsNullOrWhiteSpace(reference)) return false;
        const string path = "@talk.SpeakTo";
        var (result, _) = await Rpc(new { op = "var", name = "talk", refText = reference },
            new { op = "read", timeout = 1, paths = new[] { path } });
        return (result.LastOrDefault() as Dictionary<string, object>)?.GetValueOrDefault(path) != null;
    }

    internal static async Task<Dictionary<string, object>> Context()
    {
        if (await Get("/api/context") is not JsonElement e) return null;
        FmLocale.Notice(e);
        return Plain(e) as Dictionary<string, object>;
    }

    internal sealed record ContractConversationState(string status, string[] choices, string[] text);

    internal static async Task<ContractConversationState> ContractConversation(string player, string choice = null)
    {
        if (choice != null && ReadOnly) return null;
        if (choice != null) Inbox.MarkDirty();
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(4));
        try
        {
            using var client = new System.Net.Sockets.TcpClient();
            await client.ConnectAsync(System.Net.IPAddress.Loopback, 47829, limit.Token);
            var stream = client.GetStream();
            using var writer = new StreamWriter(stream, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
            using var reader = new StreamReader(stream, Encoding.UTF8, leaveOpen: true);
            await writer.WriteLineAsync(JsonSerializer.Serialize(new { player, choice }, Json)).WaitAsync(limit.Token);
            var result = await reader.ReadLineAsync().WaitAsync(limit.Token);
            return result == null ? null : JsonSerializer.Deserialize<ContractConversationState>(result, Json);
        }
        catch (Exception error) when (error is IOException or System.Net.Sockets.SocketException or OperationCanceledException or JsonException)
        {
            return null;
        }
    }

    internal static async Task<Dictionary<string, object>> RecordUi(bool on)
        => (await Post("/api/record", new { on })) is JsonElement e ? Plain(e) as Dictionary<string, object> : null;

    internal static async Task<string> ContractSchema()
    {
        string[] types = { "PreContractPromisesEditSessionReference", "PreContractPromisesEditSessionBaseComponentReference",
            "PreContractPromisesEditSessionCoreComponentReference", "ContractEditSessionReference" };
        var output = new StringBuilder();
        foreach (string type in types)
        {
            using var properties = await s_http.PostAsync(Base + "/api/dumptype", new StringContent("FM.UI." + type, Encoding.UTF8, "text/plain"));
            var schema = await properties.Content.ReadAsStringAsync();
            var codes = schema.Split('\n').Select(line => line.Split('\t')[0]).Where(code => code.Length is 4 or 8);
            using var names = await s_http.PostAsync(Base + "/api/propname", new StringContent(string.Join('\n', codes), Encoding.UTF8, "text/plain"));
            output.AppendLine(type).AppendLine(await names.Content.ReadAsStringAsync());
        }
        return output.ToString();
    }

    internal static async Task<Dictionary<string, object>> Doc()
        => (await Get("/api/doc")) is JsonElement e ? Plain(e) as Dictionary<string, object> : null;

    internal static async Task<Dictionary<string, object>> State()
        => (await Get("/api/state")) is JsonElement e ? Plain(e) as Dictionary<string, object> : null;

    internal static async Task<List<object>> Responsibilities(int tab)
    {
        var r = await Post("/api/deleg/list", new { tab });
        return r is JsonElement e && e.ValueKind == JsonValueKind.Array ? Plain(e) as List<object> : null;
    }

    // The plugin's recruitment-focus writer (FocusWriter.Spec as JSON). Returns its result text.
    // condition: the filter conditions the focus gets (none = the draft is emptied of conditions first)
    internal static async Task<string> CreateFocus(object spec, FocusConditions.Condition condition = null)
    {
        if (ReadOnly) { Log.Add("見るだけモード：フォーカスは作らなかった"); return "readonly"; }
        spec = FmLocale.Focus(spec);
        if (!await FocusConditions.Clear()) return "作成の下書きの条件を外せたと確認できないので作らない";
        try
        {
            if (condition != null && await FocusConditions.Apply(condition) is { } why) return why;
            // with a condition the plugin only builds the draft; the value and the creation go together (FocusConditions)
            object body = spec;
            if (condition != null)
            {
                var built = JsonSerializer.SerializeToNode(spec, Json)!.AsObject();
                built["dryRun"] = true;
                body = built;
            }
            var r = await Post("/api/focus/create", body);
            string result = r is JsonElement e && e.TryGetProperty("result", out var x) ? x.ToString() : "no answer";
            if (condition == null) return result;
            if (!result.Contains("dry run: not created", StringComparison.Ordinal)) return result;
            return result.Replace("dry run: not created", await FocusConditions.CreateHeld(condition));
        }
        finally
        {
            if (condition != null && !await FocusConditions.Clear()) Log.Add("フォーカス作成の下書きに条件が残っている（次の作成の前にもう一度外す）");
        }
    }

    // A player menu action sent the way the menu sends it (plugin /api/actions/one). player = a squad player's name, or any
    // player's reference as numbers only ("825307168:28,1198877028:<ctx>,1685218662:<id>"). run = false only reads it.
    internal static async Task<string> ActionOne(string player, string key, bool run)
    {
        if (run && ReadOnly) { Log.Add("見るだけモード：行動は送らなかった"); return "readonly"; }
        if (run) Inbox.MarkDirty();
        var r = await Post("/api/actions/one", new { player, key, run });
        return r?.ToString() ?? "no answer";
    }

    internal static async Task<Dictionary<string, object>> ReadMenuAction(string subject, string key)
    {
        string response = await ActionOne(subject, key, run: false);
        try
        {
            using var json = JsonDocument.Parse(response);
            return Plain(json.RootElement) is Dictionary<string, object> root
                && root.GetValueOrDefault("read") is Dictionary<string, object> read
                && read.GetValueOrDefault("djpa.act.ActionTitle") is string title && !string.IsNullOrWhiteSpace(title)
                && read.GetValueOrDefault("djpa.act.itms") is not null ? read : null;
        }
        catch (JsonException) { return null; }
    }

    internal static object Plain(JsonElement e) => Plain(e, null);

    static object Plain(JsonElement e, string key) => e.ValueKind switch
    {
        JsonValueKind.String => FmLocale.In(e.GetString(), key),
        JsonValueKind.Number => e.GetDouble(),
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        JsonValueKind.Array => e.EnumerateArray().Select(item => Plain(item, key)).ToList(),
        JsonValueKind.Object => e.EnumerateObject().GroupBy(p => p.Name).ToDictionary(g => g.Key, g => Plain(g.First().Value, g.Key)),
        _ => null,
    };

    // Readable text of a value: records joined, references and "-" dropped.
    internal static string Flat(object v) => v switch
    {
        null => null,
        string s when s.Contains("Reference[") => null,
        Dictionary<string, object> d => string.Join(" / ", d.Values.Select(Flat).Where(x => !string.IsNullOrEmpty(x) && x != "False" && x != "0" && x != "-")),
        List<object> l => string.Join(" / ", l.Select(Flat).Where(x => !string.IsNullOrEmpty(x))),
        double d => d.ToString(System.Globalization.CultureInfo.InvariantCulture),
        _ => v.ToString(),
    } is string t && t.Length > 0 ? t : null;
}

internal static class Log
{
    static readonly object Gate = new();
    internal static event Action<string, string> Added;
    static string PathFor(string save) => save == null ? Path.Combine(SaveFiles.Root, "connection.log") : SaveFiles.For(save, "log.txt");

    static readonly string UserFolder = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    // Windows error texts name the user's folder: kept out of everything the app writes
    internal static string Hide(string text) => string.IsNullOrEmpty(text) || UserFolder.Length == 0 ? text
        : text.Replace(UserFolder, "%USERPROFILE%", StringComparison.OrdinalIgnoreCase);

    internal static void Add(string s)
    {
        string save = Ctx.SaveKey;
        var line = $"{DateTime.Now:HH:mm:ss} {Hide(AppText.Out(s))}";
        lock (Gate)
        {
            try
            {
                string path = PathFor(save);
                Directory.CreateDirectory(Path.GetDirectoryName(path));
                File.AppendAllText(path, line + Environment.NewLine);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
        Added?.Invoke(save, line);
    }

    // a line in the log, and the whole error in the error record (ErrorLog)
    internal static void Error(string text, Exception error)
    {
        Add(text + error.Message);
        ErrorLog.Write(text, error);
    }

    // FM is not laid out as the app knows it (a new FM build, as a rule): no exception, but an update has to know
    internal static void Fault(string text)
    {
        Add(text);
        ErrorLog.Write(text, null);
    }

    internal static string[] Recent(string save)
    {
        lock (Gate)
        {
            try
            {
                string path = PathFor(save);
                static IEnumerable<string> Lines(string file) => File.Exists(file) ? File.ReadLines(file) : Enumerable.Empty<string>();
                var previous = save == null ? Enumerable.Empty<string>() : Lines(Path.Combine(SaveFiles.Root, $"log_{save}.txt"));
                return previous.Concat(Lines(path)).TakeLast(500).ToArray();
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return Array.Empty<string>(); }
        }
    }
}
