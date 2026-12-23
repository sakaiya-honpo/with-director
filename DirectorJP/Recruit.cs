using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace DirectorJP;

// Reads the team planner (squad plan per season) and the club's recruitment focuses, read-only, through Probe.Query.
// Runs after each squad fetch. Results go to Board (cleared when the manager changes club).
internal static class Recruit
{
    static volatile bool s_running;

    // What a focus can be pointed at: region / competition names from the dropdown, and the club's scouts.
    static async Task ReadFocusChoices()
    {
        try
        {
            const string T = "human.Club.MainTeam";
            var (r, _) = await Probe.Query(null, new[] { T + ".PossibleScoutingAreasDropdown", T + ".StaffScoutList" }, 10);
            var groups = new Dictionary<string, List<string>>();
            void Walk(object n, List<string> path)
            {
                if (n is List<object> l) { foreach (var x in l) Walk(x, path); return; }
                if (n is not Dictionary<string, object> d) return;
                if (d.GetValueOrDefault("RowD") is Dictionary<string, object> row) { Walk(d.GetValueOrDefault("4E3T"), new List<string>(path) { row.GetValueOrDefault("qvJ6")?.ToString() }); return; }
                var name = d.GetValueOrDefault("qvJ6")?.ToString();
                if (name == null || path.Count == 0 || path[0] is "直近の選択" or "国" or "Recently Selected" or "Nation") return; // countries: any country name works
                var key = string.Join(" > ", path);
                if (!groups.TryGetValue(key, out var g)) groups[key] = g = new List<string>();
                if (!g.Contains(name)) g.Add(name);
            }
            Walk(r.GetValueOrDefault(T + ".PossibleScoutingAreasDropdown"), new List<string>());
            var scouts = new List<string>();
            int n = r.GetValueOrDefault(T + ".StaffScoutList") is List<object> sl ? sl.Count : 0;
            for (int i = 0; i < Math.Min(n, 30); i++)
            {
                var (sr, _) = await Probe.Query(new List<Probe.VarSpec> { new() { name = "djpq.s", from = T + ".StaffScoutList", index = i } }, new[] { "djpq.s.Name", "djpq.s.JobString" }, 5);
                var nm = sr.GetValueOrDefault("djpq.s.Name")?.ToString();
                if (nm != null) scouts.Add(nm);
            }
            Board.StoreFocusChoices(new Dictionary<string, object>
            {
                ["地域・大会（この名前で指定）"] = groups.ToDictionary(kv => kv.Key, kv => (object)string.Join("、", kv.Value)),
                ["国"] = "国名でも指定できる（例：ドイツ、イングランド、ブラジル）",
                ["スカウト"] = scouts,
            });
        }
        catch (Exception e) { Plugin.Log.LogWarning($"recruit: focus choices: {e.Message}"); }
    }

    // ---- transfer activity log (Phase 0/1): one line per change, with the focuses whose pools hold the player ----
    static string s_lastLog;

    static string PersonId(string s)
    {
        if (string.IsNullOrEmpty(s)) return null;
        var m = System.Text.RegularExpressions.Regex.Match(s, @"1685218662:(\d+)");
        return m.Success ? m.Groups[1].Value : s;
    }

    // focus label + pool kind -> person ids in that pool (推薦 = recommended by scouts, 現在 = current pool, 惜しい = near miss)
    static async Task<Dictionary<string, HashSet<string>>> ReadFocusPools()
    {
        var res = new Dictionary<string, HashSet<string>>();
        const string L = "human.ScoutingInfo.RecruitmentFocusesList";
        var (lr, _) = await Probe.Query(null, new[] { L }, 8);
        int n = lr.GetValueOrDefault(L) is List<object> l ? l.Count : 0;
        for (int i = 0; i < Math.Min(n, 20); i++)
        {
            var vars = new List<Probe.VarSpec> { new() { name = "djpq.f", from = L, index = i } };
            var (r, _) = await Probe.Query(vars, new[] { "djpq.f.RecommendedPlayerPool", "djpq.f.CurrentPlayerPool", "djpq.f.NearMissPlayerPool", "djpq.f.RecruitmentFocusAreasListString", "djpq.f.RecruitmentFocusFiltersList", "djpq.f.UniqueId" }, 8);
            var filters = Conv.FilterText(r.GetValueOrDefault("djpq.f.RecruitmentFocusFiltersList"), 3) ?? "";
            var label = $"#{r.GetValueOrDefault("djpq.f.UniqueId")} {r.GetValueOrDefault("djpq.f.RecruitmentFocusAreasListString")} {filters}".Trim();
            foreach (var (path, kind) in new[] { ("djpq.f.RecommendedPlayerPool", "推薦"), ("djpq.f.CurrentPlayerPool", "現在"), ("djpq.f.NearMissPlayerPool", "惜しい") })
                if (r.GetValueOrDefault(path) is List<object> pool && pool.Count > 0)
                    res[label + ":" + kind] = pool.Select(x => PersonId(x?.ToString())).Where(x => x != null).ToHashSet();
        }
        return res;
    }

    static async Task LogTransfers(List<Dictionary<string, object>> entries)
    {
        try
        {
            var club = Board.CurrentClub_;
            if (club == null) return;
            var pools = await ReadFocusPools();
            foreach (var e in entries)
            {
                var id = e["id"] as string;
                e["inFocusPool"] = pools.Where(kv => id != null && kv.Value.Contains(id)).Select(kv => kv.Key).ToList();
            }
            var opt = new System.Text.Json.JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
            var body = System.Text.Json.JsonSerializer.Serialize(entries, opt);
            var key = club + "|" + body; // per club: a new club always gets its first line
            if (key == s_lastLog) return;
            s_lastLog = key;
            var line = new Dictionary<string, object>
            {
                ["day"] = Board.CurrentGameDay?.ToString("yyyy-MM-dd"),
                ["club"] = Board.CurrentClubName,
                ["real"] = System.DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
                ["entries"] = entries,
            };
            var dir = System.IO.Path.Combine(BepInEx.Paths.BepInExRootPath, "DirectorJP", "board");
            System.IO.Directory.CreateDirectory(dir);
            System.IO.File.AppendAllText(System.IO.Path.Combine(dir, $"transfer_log_{club}.jsonl"), System.Text.Json.JsonSerializer.Serialize(line, opt) + "\n", new System.Text.UTF8Encoding(false));
        }
        catch (Exception e) { Plugin.Log.LogWarning($"recruit: transfer log: {e.Message}"); }
    }

    // ---- squad in / out, per game day ----
    static List<string> s_prevSquad;
    static string s_prevSquadTeam;
    static readonly List<string> s_recentMoves = new(); // newest first, "2026-07-16 入：Name" / "出：Name"

    static async Task DiffSquad()
    {
        try
        {
            var team = Board.CurrentTeam;
            if (team == null) return;
            var tcs = new TaskCompletionSource<List<string>>();
            MainLoop.MainThread.Enqueue(() => Fetch.QuickSquad(r => tcs.TrySetResult(r)));
            var done = await Task.WhenAny(tcs.Task, Task.Delay(20000));
            var names = done == tcs.Task ? tcs.Task.Result : null;
            if (names == null || names.Count == 0) { Plugin.Log.LogInfo("recruit: squad names not read"); return; }
            if (s_prevSquadTeam != team) { s_prevSquadTeam = team; s_prevSquad = names; s_recentMoves.Clear(); Plugin.Log.LogInfo($"recruit: squad baseline {names.Count} players"); return; }
            var prev = s_prevSquad ?? new List<string>();
            var arrivals = names.Except(prev).ToList();
            var departures = prev.Except(names).ToList();
            s_prevSquad = names;
            if (arrivals.Count == 0 && departures.Count == 0) return;
            var day = Board.CurrentGameDay?.ToString("yyyy-MM-dd");
            foreach (var x in arrivals) s_recentMoves.Insert(0, $"{day} 入：{x}");
            foreach (var x in departures) s_recentMoves.Insert(0, $"{day} 出：{x}");
            while (s_recentMoves.Count > 12) s_recentMoves.RemoveAt(s_recentMoves.Count - 1);
            Plugin.Log.LogInfo($"recruit: squad change in={string.Join(",", arrivals)} out={string.Join(",", departures)}");
            var opt = new System.Text.Json.JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
            var club = Board.CurrentClub_;
            if (club == null) return;
            var line = new Dictionary<string, object> { ["type"] = "squad", ["day"] = day, ["club"] = Board.CurrentClubName, ["real"] = System.DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"), ["in"] = arrivals, ["out"] = departures };
            var dir = System.IO.Path.Combine(BepInEx.Paths.BepInExRootPath, "DirectorJP", "board");
            System.IO.Directory.CreateDirectory(dir);
            System.IO.File.AppendAllText(System.IO.Path.Combine(dir, $"transfer_log_{club}.jsonl"), System.Text.Json.JsonSerializer.Serialize(line, opt) + "\n", new System.Text.UTF8Encoding(false));
        }
        catch (Exception e) { Plugin.Log.LogWarning($"recruit: squad diff: {e.Message}"); }
    }

    static System.DateTime? s_trDay;
    static string s_trTeam;
    static volatile bool s_trBusy;

    // Once per game day (and per team): read transfer activity again, which also appends to the log when it changed.
    internal static void TickTransfers()
    {
        var today = Board.CurrentGameDay;
        var team = Board.CurrentTeam;
        if (today == null || team == null || s_trBusy) return;
        if (s_trDay == today && s_trTeam == team) return;
        s_trDay = today; s_trTeam = team;
        Task.Run(async () =>
        {
            s_trBusy = true;
            try { await RefreshTransfers(); await DiffSquad();  } finally { s_trBusy = false; }
        });
    }

    // ---- transfer activity (offers in / out, interest, window) ----
    static readonly System.Threading.SemaphoreSlim s_trGate = new(1, 1);

    // Plain text of a record's values (no ids, no "-"), for offers / interest rows.
    static string Vals(object o) => o is Dictionary<string, object> d
        ? string.Join("・", d.Values.Select(v => v?.ToString()).Where(v => !string.IsNullOrEmpty(v) && v != "-" && !v.Contains("Reference[")))
        : o?.ToString();

    internal static async Task RefreshTransfers()
    {
        if (!await s_trGate.WaitAsync(0)) return;
        try
        {
            const string TA = "human.Club.TransferActivity";
            const string W = "human.Club.MainTeam.Manager.TransferWindowData";
            var baseVars = new List<Probe.VarSpec> { new() { name = "djpq.ta", from = TA } };
            var (top, _) = await Probe.Query(baseVars, new[] { "djpq.ta.TransferActivityPlayerListAll", "djpq.ta.TransferOffersRequireResponseCountAll", W + ".StartDate", W + ".EndDate", W + ".TransferWindowStatus" }, 8);
            int n = top.GetValueOrDefault("djpq.ta.TransferActivityPlayerListAll") is List<object> l ? l.Count : 0;
            var players = new List<object>();
            var logEntries = new List<Dictionary<string, object>>();
            for (int i = 0; i < Math.Min(n, 15); i++)
            {
                var vars = new List<Probe.VarSpec>(baseVars) { new() { name = "djpq.p", from = "djpq.ta.TransferActivityPlayerListAll", index = i } };
                const string P = "djpq.p.Person";
                var (pr, _) = await Probe.Query(vars, new[] { P, P + ".Name", P + ".Age", P + ".Club.Name", P + ".TransferStatusDetails.TransferStatusDescription.Text", P + ".ActiveTransferOffersList", P + ".ActiveTransferOffersAndAllInterestsList" }, 8);
                async Task<List<string>> Rows(string listPath, int count)
                {
                    var rows = new List<string>();
                    for (int j = 0; j < Math.Min(count, 6); j++)
                    {
                        var v2 = new List<Probe.VarSpec>(vars) { new() { name = "djpq.o", from = listPath, index = j } };
                        var (or, _) = await Probe.Query(v2, new[] { "djpq.o", "djpq.o.Club.Name" }, 6);
                        var club = or.GetValueOrDefault("djpq.o.Club.Name")?.ToString();
                        var vals = Vals(or.GetValueOrDefault("djpq.o"));
                        rows.Add(string.Join("：", new[] { club, vals }.Where(x => !string.IsNullOrEmpty(x))));
                    }
                    return rows;
                }
                int no = pr.GetValueOrDefault(P + ".ActiveTransferOffersList") is List<object> ol ? ol.Count : 0;
                int ni = pr.GetValueOrDefault(P + ".ActiveTransferOffersAndAllInterestsList") is List<object> il ? il.Count : 0;
                var offers = await Rows(P + ".ActiveTransferOffersList", no);
                var interest = await Rows(P + ".ActiveTransferOffersAndAllInterestsList", ni);
                logEntries.Add(new Dictionary<string, object>
                {
                    ["name"] = pr.GetValueOrDefault(P + ".Name"),
                    ["age"] = pr.GetValueOrDefault(P + ".Age"),
                    ["club"] = pr.GetValueOrDefault(P + ".Club.Name"),
                    ["status"] = pr.GetValueOrDefault(P + ".TransferStatusDetails.TransferStatusDescription.Text"),
                    ["id"] = PersonId(pr.GetValueOrDefault(P)?.ToString()),
                    ["entry"] = (top.GetValueOrDefault("djpq.ta.TransferActivityPlayerListAll") as List<object>)?.ElementAtOrDefault(i)?.ToString(),
                    ["offers"] = offers,
                    ["interest"] = interest,
                });
                players.Add(new Dictionary<string, object>
                {
                    ["選手"] = pr.GetValueOrDefault(P + ".Name"),
                    ["年齢"] = pr.GetValueOrDefault(P + ".Age"),
                    ["所属"] = pr.GetValueOrDefault(P + ".Club.Name"),
                    ["移籍ステータス"] = pr.GetValueOrDefault(P + ".TransferStatusDetails.TransferStatusDescription.Text"),
                    ["届いているオファー"] = offers.Count > 0 ? offers : null,
                    ["関心・交渉"] = interest.Count > 0 ? interest : null,
                });
            }
            var res = new Dictionary<string, object>
            {
                ["移籍市場"] = $"{Board.DateText(top.GetValueOrDefault(W + ".StartDate"))} 〜 {Board.DateText(top.GetValueOrDefault(W + ".EndDate"))}",
                ["返答が必要なオファー"] = top.GetValueOrDefault("djpq.ta.TransferOffersRequireResponseCountAll"),
                ["動きのある選手"] = players,
            };
            lock (s_recentMoves) if (s_recentMoves.Count > 0) res["最近のスカッドの出入り"] = s_recentMoves.ToList();
            Board.StoreTransfers(res);
            await LogTransfers(logEntries);
            Plugin.Log.LogInfo($"recruit: transfer activity {players.Count} players");
        }
        catch (Exception e) { Plugin.Log.LogWarning($"recruit: transfers: {e.Message}"); }
        finally { s_trGate.Release(); }
    }

    // ---- registration timing: the game's registration windows, not a clock ----
    static string s_regTeam;
    static DateTime? s_regRecheck;      // game day of the next window change (or the next day while a window is open)
    static volatile bool s_regRunning;

    static async Task RefreshRegistration()
    {
        if (s_regRunning) return;
        s_regRunning = true;
        try
        {
            var reg = await ReadRegistration();
            Board.StoreRegistration(reg);
            s_regRecheck = NextCheck(reg);
            Plugin.Log.LogInfo($"recruit: registration read on {Board.CurrentGameDay?.ToString("yyyy-MM-dd")}, next check {s_regRecheck?.ToString("yyyy-MM-dd")}");
        }
        catch (Exception e) { Plugin.Log.LogWarning($"recruit: registration: {e.Message}"); }
        finally { s_regRunning = false; }
    }

    // "11日後に再開" → that day; an open window ("受付中" or "あとN日") → tomorrow (signings move the counts daily).
    static DateTime? NextCheck(object reg)
    {
        var today = Board.CurrentGameDay;
        if (today == null) return null;
        DateTime? next = null;
        if (reg is Dictionary<string, object> d && d.GetValueOrDefault("大会ごとの登録規定") is List<object> comps)
            foreach (var c in comps.OfType<Dictionary<string, object>>())
            {
                var w = c.GetValueOrDefault("登録期間")?.ToString() ?? "";
                DateTime cand;
                var m = System.Text.RegularExpressions.Regex.Match(w, @"(\d+)\s*日後に再開|Reopens in (\d+) day");
                if (m.Success) cand = today.Value.AddDays(Math.Max(1, int.Parse(m.Groups[m.Groups[1].Success ? 1 : 2].Value)));
                else cand = today.Value.AddDays(1); // open (or unknown): look again tomorrow
                if (next == null || cand < next) next = cand;
            }
        return next ?? today.Value.AddDays(1);
    }

    // Called from the panel's periodic update: re-read when the game date reaches the next check.
    internal static void TickRegistration()
    {
        var today = Board.CurrentGameDay;
        if (today == null || s_regRecheck == null || s_regRunning || Board.CurrentTeam != s_regTeam) return;
        if (today.Value < s_regRecheck.Value) return;
        s_regRecheck = null;
        Task.Run(RefreshRegistration);
    }

    // Planner seasons as the screen's tabs: 0 = this season, 1 = next season, 2 = the one after.
    static readonly (int type, string label)[] Seasons = { (0, "今シーズン"), (1, "来シーズン"), (2, "再来シーズン") };

    static readonly string[] FocusFields =
    {
        "RecruitmentFocusFiltersList", "RecruitmentFocusCreatedByString", "RecruitmentFocusCreationDateShortString",
        "RecruitmentFocusAreasListString", "RecruitmentFocusScoutsListString", "Priority", "TransferDealType",
        "IsFocusComplete", "IsFocusStruggling", "IsRecommendedFocus", "CurrentPlayerPoolCount", "RecommendedPlayerPoolCount",
        "MinAge", "MaxAge", "PlayerCurrentAbility", "PlayerPotentialAbility", "UniqueId",
    };

    internal static void Start()
    {
        if (s_running) return;
        s_running = true;
        Task.Run(async () =>
        {
            try
            {
                // registration: only on the first run for a team; afterwards when the registration window changes (TickRegistration)
                var team = Board.CurrentTeam;
                if (team != s_regTeam) { s_regTeam = team; await RefreshRegistration(); }
                await RefreshTransfers();
                await ReadFocusChoices();
                var planner = await ReadPlanner();
                var focuses = await ReadFocuses();
                Board.StoreRecruit(planner, focuses);
                Plugin.Log.LogInfo($"recruit: planner {planner?.Count ?? 0} seasons, {focuses?.Count ?? 0} focuses");
            }
            catch (Exception e) { Plugin.Log.LogWarning($"recruit: {e.Message}"); }
            finally { s_running = false; }
        });
    }

    static async Task<List<Dictionary<string, object>>> ReadPlanner()
    {
        var res = new List<Dictionary<string, object>>();
        foreach (var (type, label) in Seasons)
        {
            var vars = new List<Probe.VarSpec>
            {
                new() { name = "djpq.sp", from = "human.SquadPlanner" },
                new() { name = "djpq.SquadPlanType", value = type },
                new() { name = "djpq.TacticIndex", value = 0 },
                new() { name = "djpq.PositionIndex", value = 0 },
                new() { name = "djpq.YearIndex", value = 0 },
                new() { name = "djpq.ShowAllPositions", from = "human.SquadPlanner.ShouldShowPositionIssues" }, // required, though not obvious
                new() { name = "djpq.Judge", from = "human" },
            };
            var (r, log) = await Probe.Query(vars, new[] { "djpq.sp.CurrentPlan", "djpq.sp.OverviewIssuesHeader", "djpq.sp.OverviewIssuesDetails" }, 10);
            foreach (var l in log) Plugin.Log.LogInfo("recruit: " + l);
            if (!r.TryGetValue("djpq.sp.CurrentPlan", out var plan) || plan is not Dictionary<string, object> p) continue;
            var rows = new List<object>();
            if (p.TryGetValue("Byal", out var slots) && slots is List<object> sl)
                foreach (var s in sl.OfType<Dictionary<string, object>>())
                    rows.Add(new Dictionary<string, object>
                    {
                        ["ポジション"] = PositionFrom(s.GetValueOrDefault("D5rA") as string),
                        ["状況"] = s.GetValueOrDefault("YEMA"),
                        ["層の厚さ"] = s.GetValueOrDefault("hDEQ"),
                        ["人数"] = s.GetValueOrDefault("pyNp"),
                        ["レベル"] = s.GetValueOrDefault("WHyU") is Dictionary<string, object> w ? w.GetValueOrDefault("MinV") : null,
                        ["採用フォーカスの必要性"] = s.GetValueOrDefault("D5rA"),
                    });
            res.Add(new Dictionary<string, object>
            {
                ["シーズン"] = label,
                ["総評"] = r.GetValueOrDefault("djpq.sp.OverviewIssuesHeader"),
                ["問題点"] = r.GetValueOrDefault("djpq.sp.OverviewIssuesDetails"),
                ["ポジション別"] = rows,
            });
        }
        return res;
    }

    // Squad registration rules per competition (homegrown quotas, nationality minimums, squad size) and the
    // league's compliance summary. Read-only, as on the 大会登録 screen.
    static async Task<object> ReadRegistration()
    {
        const string T = "human.Club.MainTeam";
        var (top, _) = await Probe.Query(null, new[] { T + ".SquadRegistrationRulesCompliance", T + ".SquadRegistrationComps" }, 10);
        var res = new Dictionary<string, object>();
        if (top.TryGetValue(T + ".SquadRegistrationRulesCompliance", out var comp) && comp is List<object> cl)
            res["リーグの登録要件（現状）"] = cl.OfType<Dictionary<string, object>>().Select(d => d.GetValueOrDefault("Jm4n")?.ToString()).Where(x => x != null).ToList();
        int n = top.TryGetValue(T + ".SquadRegistrationComps", out var cs) && cs is List<object> clist ? clist.Count : 0;
        var comps = new List<object>();
        string[] fields = { "Competition.Name", "SquadSelectionRules", "ExtraSquadRules", "MaxSquadSize", "RegisteredPlayersCount", "RuleWarningStrings", "IsWindowOpen", "RegistrationDaysLeft" };
        for (int i = 0; i < Math.Min(n, 8); i++)
        {
            var vars = new List<Probe.VarSpec> { new() { name = "djpq.c", from = T + ".SquadRegistrationComps", index = i } };
            var (r, _) = await Probe.Query(vars, fields.Select(f => "djpq.c." + f), 10);
            object V(string f) => r.GetValueOrDefault("djpq.c." + f);
            var rules = (V("SquadSelectionRules") as List<object>)?.OfType<Dictionary<string, object>>()
                .Select(d => $"{d.GetValueOrDefault("S6e3")}：{d.GetValueOrDefault("p0zv")}（{d.GetValueOrDefault("Jm4n")}）").ToList();
            comps.Add(new Dictionary<string, object>
            {
                ["大会"] = V("Competition.Name"),
                ["枠の内訳"] = Slots(V("SquadSelectionRules") as List<object>, V("MaxSquadSize"), V("RegisteredPlayersCount")),
                // counted as the game counts against the limit (the squad-limit rule), not RegisteredPlayersCount
                ["登録人数"] = $"{RuleHave(V("SquadSelectionRules") as List<object>, 9) ?? V("RegisteredPlayersCount")}/{V("MaxSquadSize")}",
                ["規定"] = rules,
                ["補足"] = (V("ExtraSquadRules") as string)?.Trim(),
                ["状態"] = V("RuleWarningStrings"),
                ["登録期間"] = V("IsWindowOpen") is bool open && open ? "受付中" : V("RegistrationDaysLeft"),
            });
        }
        res["大会ごとの登録規定"] = comps;
        Plugin.Log.LogInfo($"recruit: registration {comps.Count} competitions");
        return res;
    }

    // Homegrown rules are not minimums to reach: they reserve part of the squad list. Squad of 25 with "8 trained in
    // the country, 4 of them at the club" = 17 open places + 4 club-trained-only + 4 for anyone trained in the country.
    // Places reserved for homegrown players the club does not have stay empty, so the real limit drops.
    // Rule types (ssrt): 9 squad maximum, 38 club-trained, 39 trained in the country, 212 nationals.
    static object RuleHave(List<object> rules, int type) =>
        rules?.OfType<Dictionary<string, object>>().FirstOrDefault(x => x.GetValueOrDefault("ssrt") is double t && (int)t == type)?.GetValueOrDefault("ABIc");

    static string Slots(List<object> rules, object maxObj, object regObj)
    {
        if (rules == null) return null;
        (int have, int need)? Rule(int type)
        {
            var d = rules.OfType<Dictionary<string, object>>().FirstOrDefault(x => x.GetValueOrDefault("ssrt") is double t && (int)t == type);
            if (d == null) return null;
            var m = System.Text.RegularExpressions.Regex.Match(d.GetValueOrDefault("p0zv")?.ToString() ?? "", @"(\d+)\s*/\s*(\d+)");
            return m.Success ? (int.Parse(m.Groups[1].Value), int.Parse(m.Groups[2].Value)) : null;
        }
        int max = maxObj is double mx ? (int)mx : Rule(9)?.need ?? 0;
        // the squad-limit rule counts what the game counts against the limit (Bundesliga: 44, while RegisteredPlayersCount said 32)
        int reg = Rule(9)?.have ?? (regObj is double rg ? (int)rg : 0);
        var club = Rule(38); var nation = Rule(39); var nat = Rule(212);
        if (max <= 0) return null;
        var parts = new List<string>();
        if (nation.HasValue || club.HasValue)
        {
            int clubNeed = club?.need ?? 0, clubHave = club?.have ?? 0;
            int hgNeed = Math.Max(nation?.need ?? 0, clubNeed);
            int nationHave = Math.Max(nation?.have ?? 0, clubHave); // trained in the country includes club-trained
            int open = max - hgNeed;
            int clubUsed = Math.Min(clubHave, clubNeed);
            int otherUsed = Math.Min(nationHave - clubUsed, hgNeed - clubNeed);
            int real = open + clubUsed + otherUsed;
            parts.Add($"登録上限{max} = 自由枠{open}（国籍・育成を問わない）＋ホームグロウン専用{hgNeed}（うちクラブ育成専用{clubNeed}、国内育成なら誰でも{hgNeed - clubNeed}）");
            parts.Add($"今のホームグロウン：クラブ育成{clubHave}人、国内育成（クラブ育成含む）{nationHave}人 → 埋められる専用枠は{clubUsed + otherUsed}/{hgNeed}");
            if (clubUsed + otherUsed < hgNeed) parts.Add($"専用枠のうち{hgNeed - clubUsed - otherUsed}つは該当選手がいないので空いたまま（使えない）");
            parts.Add($"実質の登録上限{real}人、登録済み{reg}人 → " + (reg >= real
                ? $"空きなし。国外育成の選手を入れるなら誰かを外す必要がある"
                : $"あと{real - reg}人（自由枠の残りは最大{Math.Max(0, Math.Min(real - reg, open))}）"));
        }
        if (nat.HasValue) parts.Add($"自国籍選手{nat.Value.have}人（必要{nat.Value.need}人）→ 他国籍の選手を登録できるのは最大{max - nat.Value.need}人");
        return string.Join("。", parts);
    }

    // "センターバックの採用フォーカスへの…" / "ゴールキーパーの質を上げるため…" -> the position before the first の
    static string PositionFrom(string text)
    {
        if (string.IsNullOrEmpty(text)) return null;
        int i = text.IndexOf('の');
        return i > 0 ? text.Substring(0, i) : null;
    }

    static async Task<List<Dictionary<string, object>>> ReadFocuses()
    {
        var (lr, _) = await Probe.Query(null, new[] { "human.ScoutingInfo.RecruitmentFocusesList" }, 10);
        if (!lr.TryGetValue("human.ScoutingInfo.RecruitmentFocusesList", out var lo) || lo is not List<object> list) return null;
        var res = new List<Dictionary<string, object>>();
        for (int i = 0; i < Math.Min(list.Count, 20); i++)
        {
            var vars = new List<Probe.VarSpec> { new() { name = "djpq.f", from = "human.ScoutingInfo.RecruitmentFocusesList", index = i } };
            var (r, _) = await Probe.Query(vars, FocusFields.Select(f => "djpq.f." + f), 10);
            var d = new Dictionary<string, object>();
            foreach (var f in FocusFields)
                if (r.TryGetValue("djpq.f." + f, out var v) && v != null) d[f] = v;
            if (d.Count > 0) res.Add(d);
        }
        return res;
    }
}
