using System.Text.RegularExpressions;

namespace WithDirector;

// Read the tactics listed by FM. Each has three seasons and its own eleven places.
// Read only (the manager edits the planner, the app follows it). Path verified on the Tottenham save:
//   /api/probe, vars sp = human.SquadPlanner, siblings SquadPlanType (0 this / 1 next / 2 the one after), TacticIndex from ptvl,
//   PositionIndex (= a slot's Posi bit mask; 0 = the first slot), YearIndex 0, ShowAllPositions (from
//   ShouldShowPositionIssues, required), Judge = human. sp.CurrentPlan = { Byal: slots {Posi, pyNp count, hDEQ depth,
//   YEMA status, D5rA focus advice, WHyU level}, "77  ": PersonReference list of the selected slot, "68  ": its mask }.
// The game caches an answer per node name, so every query uses fresh variable names (a run token), or it returns the
// first answer again (same season and slot every time).
internal static class Planner
{
    internal sealed class Slot
    {
        public int Season, Posi, Count;
        public string Position, Group, Status, Depth;
        public List<long> Players = new(); // person ids (the last number of PersonReference), in the planner's order
    }

    internal static readonly string[] SeasonNames = { "今季", "来季", "再来季" };
    internal static List<Slot> Slots = new();
    internal static Dictionary<int, List<Slot>> OtherTactics = new();
    internal static Dictionary<int, string> Tactics = new();
    internal static int Primary;
    internal static int Preferred => Ctx.SaveKey is string save ? Settings.Current.plannerTacticBySave.GetValueOrDefault(save) : 0;
    internal static List<Slot> ForTactic(int index) => OtherTactics.GetValueOrDefault(index) ?? Slots;
    const string Dropdown = "human.Club.MainTeam.SquadPlannerTacticDropdown";
    internal static async Task<Dictionary<int, string>> ReadTactics()
    {
        var result = new Dictionary<int, string>();
        var data = await Game.Probe(new[] { Dropdown }, timeout: 3);
        if (data.GetValueOrDefault(Dropdown) is List<object> choices)
            foreach (var item in choices.OfType<Dictionary<string, object>>())
                if (item.GetValueOrDefault("ptvl") is double index && index >= 0 && index == (int)index
                    && item.GetValueOrDefault("qvJ6") is string name && !string.IsNullOrWhiteSpace(name))
                    result[(int)index] = name;
        return result;
    }
    internal static DateTime ReadAt;
    internal static void Reset()
    {
        Slots = new();
        OtherTactics = new();
        Tactics = new();
        Names = new();
        Primary = 0;
        ReadAt = default;
        s_keeperScope = default;
    }
    internal static string Describe(SquadEval.Need need) =>
        Tactics.Count > 1 && Tactics.TryGetValue(need.TacticIndex, out string name)
            ? $"{need.Text}（{name}）" : need.Text;

    static int s_run;
    static string s_nameSession;
    internal static Dictionary<long, string> Names = new();   // planned players outside the first-team squad, id → name


    static readonly Dictionary<string, string> Groups = new()
    {
        ["ゴールキーパー"] = "GK", ["センターバック"] = "CB", ["右サイドバック"] = "FB", ["左サイドバック"] = "FB",
        ["右ウイングバック"] = "FB", ["左ウイングバック"] = "FB", ["守備的ミッドフィルダー"] = "DM", ["セントラルミッドフィルダー"] = "CM",
        ["右サイドハーフ"] = "W", ["左サイドハーフ"] = "W", ["右ミッドフィルダー"] = "W", ["左ミッドフィルダー"] = "W",
        ["攻撃的ミッドフィルダー"] = "AM", ["右ウィング"] = "W", ["左ウィング"] = "W", ["右ウイング"] = "W", ["左ウイング"] = "W",
        ["フォワード"] = "ST", ["ストライカー"] = "ST",
    };

    // the planner names an upgrade need after the position with 「改善」 added
    internal static string BasePosition(string position)
        => position.EndsWith("改善", StringComparison.Ordinal) ? position[..^2] : position;

    internal static string PositionGroup(string position)
        => Groups.GetValueOrDefault(BasePosition(position), position);

    internal static long Id(string refText)
        => refText != null && Regex.Match(refText, @"1685218662:(\d+)") is { Success: true } m ? long.Parse(m.Groups[1].Value) : 0;

    static string Request(List<Game.Var> vars, int tactic, int season, int posi)
    {
        var p = $"djpq.pl{Environment.TickCount64}x{Interlocked.Increment(ref s_run)}";
        vars.AddRange(new Game.Var[]
        {
            new() { name = p + ".sp", from = "human.SquadPlanner" },
            new() { name = p + ".SquadPlanType", value = season },
            new() { name = p + ".TacticIndex", value = tactic },
            new() { name = p + ".PositionIndex", value = posi },
            new() { name = p + ".YearIndex", value = 0 },
            new() { name = p + ".ShowAllPositions", from = "human.SquadPlanner.ShouldShowPositionIssues" },
            new() { name = p + ".Judge", from = "human" },
        });
        return p + ".sp.CurrentPlan";
    }

    static async Task<Dictionary<string, object>> Plan(int tactic, int season, int posi, int timeout = 10, CancellationToken cancellation = default)
    {
        var vars = new List<Game.Var>();
        string path = Request(vars, tactic, season, posi);
        var r = await Game.Probe(new[] { path }, vars, timeout, cancellation);
        return r.GetValueOrDefault(path) as Dictionary<string, object>;
    }

    internal static bool SameSlot(Slot a, Slot b) => a != null && a.Season == b.Season && a.Posi == b.Posi
        && a.Position == b.Position && a.Group == b.Group && a.Count == b.Count && a.Status == b.Status
        && a.Depth == b.Depth && a.Players.SequenceEqual(b.Players);

    internal static async Task<bool> Read(IReadOnlyDictionary<long, string> squadNames, int preferred, bool changesOnly = false)
    {
        var scope = Ctx.Scope;
        var watch = System.Diagnostics.Stopwatch.StartNew();
        string session = changesOnly ? s_nameSession : await ManagerReview.CurrentSession();
        if (session == null) return false;
        var tactics = await ReadTactics();
        if (tactics.Count == 0 || scope != Ctx.Scope)
        {
            Log.Add("プランナー：戦術一覧を取得できない");
            return false;
        }
        int primary = tactics.ContainsKey(preferred) ? preferred : tactics.Keys.First();
        var plans = tactics.Keys.ToDictionary(key => key, _ => new List<Slot>());
        var refsById = new Dictionary<long, string>();
        // One summary per formation and season. The first entry already contains that place's players.
        var vars = new List<Game.Var>();
        var headers = new Dictionary<(int Tactic, int Season), string>();
        foreach (int tactic in plans.Keys)
            for (int season = 0; season < SeasonNames.Length; season++)
                headers[(tactic, season)] = Request(vars, tactic, season, 0);
        var overview = await Game.Probe(headers.Values, vars, timeout: 4);
        if (scope != Ctx.Scope) return false;
        var pending = new List<(int Tactic, Slot Slot)>();
        bool AddPlayers(Slot slot, object data)
        {
            if (data is not List<object> refs) return false;
            foreach (var value in refs)
            {
                if (value is not string reference) return false;
                long id = Id(reference);
                if (id <= 0) return false;
                slot.Players.Add(id);
                if ((!changesOnly || !Names.ContainsKey(id)) && Regex.Match(reference, @"\[(.*)\]") is { Success: true } match)
                    refsById[id] = match.Groups[1].Value;
            }
            // FM's depth count can exclude planned players (e.g. a player out on loan).
            return slot.Count == 0 || slot.Players.Count > 0;
        }
        foreach (var ((tactic, season), path) in headers)
        {
            if (overview.GetValueOrDefault(path) is not Dictionary<string, object> first
                || first.GetValueOrDefault("Byal") is not List<object> { Count: > 0 } rows)
            {
                Log.Add($"プランナー：{tactics[tactic]} {SeasonNames[season]}が読めない");
                return false;
            }
            foreach (object row in rows)
            {
                if (row is not Dictionary<string, object> s || s.GetValueOrDefault("Posi") is not double posi
                    || s.GetValueOrDefault("pyNp") is not double count) return false;
                string advice = s.GetValueOrDefault("D5rA") as string ?? "";
                int i = advice.IndexOf('の');
                string pos = i > 0 ? advice[..i] : "?";
                var slot = new Slot
                {
                    Season = season, Posi = (int)posi, Position = pos, Group = PositionGroup(pos), Count = (int)count,
                    Status = s.GetValueOrDefault("YEMA") as string, Depth = s.GetValueOrDefault("hDEQ") as string,
                };
                plans[tactic].Add(slot);
                if (ReferenceEquals(row, rows[0]) && first.GetValueOrDefault("77  ") is List<object> players)
                {
                    if (!AddPlayers(slot, players)) return false;
                }
                else pending.Add((tactic, slot));
            }
        }
        // Counts cannot reveal a swap or a change of order. Read only the ordered references, never
        // another copy of all eleven places for each player list. An empty place may omit Players.
        foreach (var batch in pending.Chunk(20))
        {
            vars.Clear();
            var requests = batch.ToDictionary(item => item.Slot, item =>
                Request(vars, item.Tactic, item.Slot.Season, item.Slot.Posi) + (item.Slot.Count == 0 ? "" : ".Players"));
            var answers = await Game.Probe(requests.Values, vars, timeout: 4);
            if (scope != Ctx.Scope) return false;
            foreach (var (slot, path) in requests)
            {
                if (!answers.TryGetValue(path, out object raw)) return false;
                if (slot.Count == 0)
                {
                    if (raw is not Dictionary<string, object> empty) return false;
                    raw = empty.GetValueOrDefault("77  ") ?? new List<object>();
                }
                if (!AddPlayers(slot, raw)) return false;
            }
        }
        int changed = 0;
        bool layoutChanged = primary != Primary || !tactics.SequenceEqual(Tactics);
        if (changesOnly)
        {
            foreach (var (index, current) in plans)
            {
                if (!Tactics.ContainsKey(index)) { changed += current.Count; continue; }
                var previous = ForTactic(index);
                changed += Math.Max(0, previous.Count - current.Count);
                for (int i = 0; i < current.Count; i++)
                    if (i < previous.Count && SameSlot(previous[i], current[i])) current[i] = previous[i];
                    else changed++;
            }
        }
        // names of planned players outside the first-team squad (youth, loaned out): the relay's refText takes the
        // numbers only, without the type name ("825307168:28,1198877028:<ctx>,1685218662:<id>"), checked
        var names = session == s_nameSession ? new Dictionary<long, string>(Names) : new();
        foreach (var id in refsById.Keys)
            if (squadNames.TryGetValue(id, out var name)) names[id] = name;
        foreach (var (id, reference) in refsById.Where(entry => !names.ContainsKey(entry.Key)).Take(40))
        {
            var (r, _) = await Game.Rpc(new { op = "var", name = "pp", refText = reference }, new { op = "read", timeout = 5, paths = new[] { "@pp.Name" } });
            if ((r.LastOrDefault() as Dictionary<string, object>)?.GetValueOrDefault("@pp.Name") is string nm) names[id] = nm;
        }
        var identity = await Game.Probe(new[] { "human", "human.Club.MainTeam", "game.CurrentGameDate" }, timeout: 3);
        if (session != identity.GetValueOrDefault("human") as string || scope != Ctx.Scope
            || scope.Session != identity.GetValueOrDefault("human.Club.MainTeam") as string
            || scope.Day != FmDate.Read(identity.GetValueOrDefault("game.CurrentGameDate") as string))
        {
            Log.Add("プランナー：FMのセーブを照合できない");
            return false;
        }
        if (changesOnly)
        {
            Log.Add($"プランナー差分：{changed}枠変更、{watch.ElapsedMilliseconds}ms");
            if (!layoutChanged && changed == 0) { ReadAt = DateTime.Now; return true; }
        }
        s_nameSession = session;
        Names = names;
        Primary = primary;
        Tactics = tactics;
        Slots = plans[primary];
        plans.Remove(primary);
        OtherTactics = plans;
        s_keeperScope = default;
        ReadAt = DateTime.Now;
        Log.Add($"プランナー：基準 {tactics[primary]}、補強判定 {string.Join(" / ", tactics.Values)}");
        return true;
    }

    // where a player stands in a season's plan: the slots they are in, with their place (1 = first choice)
    internal static List<(Slot slot, int place)> Of(long id, int season)
        => Slots.Where(s => s.Season == season).Select(s => (s, s.Players.IndexOf(id) + 1)).Where(x => x.Item2 > 0).ToList();

    internal static bool Has => Slots.Count > 0;

    static (string Save, string Session, DateTime? Day) s_keeperScope;
    static List<long> s_keeperOrder = new();

    internal static IReadOnlyList<long> GoalkeeperOrder => s_keeperScope == Ctx.Scope
        ? s_keeperOrder : Slots.FirstOrDefault(slot => slot.Season == 0 && slot.Group == "GK")?.Players ?? new List<long>();

    internal static async Task RefreshGoalkeeperOrder(CancellationToken cancellation)
    {
        if (SquadEval.PlannerCheckedToday && Has) return;
        var scope = Ctx.Scope;
        int tactic = Preferred;
        var first = await Plan(tactic, 0, 0, 2, cancellation);
        if (scope != Ctx.Scope || first?.GetValueOrDefault("Byal") is not List<object> positions) return;
        var keeper = positions.OfType<Dictionary<string, object>>().FirstOrDefault(slot =>
            slot.GetValueOrDefault("D5rA") is string advice && advice.StartsWith("ゴールキーパーの", StringComparison.Ordinal));
        if (keeper?.GetValueOrDefault("Posi") is not double posi) return;
        var plan = ReferenceEquals(keeper, positions[0]) ? first : await Plan(tactic, 0, (int)posi, 2, cancellation);
        if (scope != Ctx.Scope || plan == null) return;
        if (plan.GetValueOrDefault("77  ") is List<object> refs)
            s_keeperOrder = refs.OfType<string>().Select(Id).Where(id => id > 0).ToList();
        else if (keeper.GetValueOrDefault("pyNp") is double count && count == 0)
            s_keeperOrder = new();
        else return;
        s_keeperScope = scope;
    }

    // the first day of a season (0 = the current one), by the English calendar (July)
    internal static DateTime SeasonStart(DateTime today, int season)
        => new DateTime(today.Month >= 7 ? today.Year : today.Year - 1, 7, 1).AddYears(season);

    internal static IEnumerable<string> Report(IReadOnlyDictionary<long, string> squadIds)
    {
        foreach (var g in Slots.GroupBy(s => s.Season))
        {
            yield return $"【プランナー {SeasonNames[g.Key]}】";
            foreach (var s in g)
                yield return $"  {s.Position}（{s.Status}、層{s.Depth}）：" + string.Join("、", s.Players.Select(id => squadIds.GetValueOrDefault(id) ?? (Names.TryGetValue(id, out var nm) ? nm + "（トップチーム外）" : $"#{id}")));
        }
    }
}
