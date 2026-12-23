using System.Text.RegularExpressions;

namespace WithDirector;

// Scouting range, and recruitment focuses made in bulk to cover the range within the budget.
//
// Range and budget are the manager's settings in the game; the app only reads them.
// Range: human.ScoutingInfo.ScoutingRange (number; ValidScoutingRanges lists 7..1; 4 = the club's country, 5 = its
// region, seen). (Changing it would be SendEvent("7hdl", <human.ScoutingInfo>, {scrg: n}), replayed OK,
// but that is left to the manager.)
//
// Areas a focus can name come from human.Club.MainTeam.PossibleScoutingAreasDropdown, and widen with the range:
// "大会 > <国>" lists the competitions of each country inside the range.
//
// Bulk plan: the club's own country → every league division (top only for a big-five club); every other country in
// range → its top division. One focus per competition, all of them, skipping competitions an open focus already
// covers. Beside them the continental cups, the club's own country's cup and one focus for all youth competitions.
internal static partial class Scouting
{
    static readonly string[] BigFive = { "イングランド", "スペイン", "ドイツ", "イタリア", "フランス" };
    // which countries come first when the budget cannot cover all (league strength, roughly)
    static readonly string[] CountryOrder =
    {
        "イングランド", "スペイン", "ドイツ", "イタリア", "フランス", "ポルトガル", "オランダ", "ベルギー", "ブラジル", "アルゼンチン",
        "トルコ", "スコットランド", "オーストリア", "スイス", "デンマーク", "クロアチア", "セルビア", "チェコ", "ギリシャ", "ウクライナ",
        "アメリカ", "メキシコ", "コロンビア", "ウルグアイ", "ノルウェー", "スウェーデン", "ポーランド", "サウジアラビア", "日本", "韓国",
    };
    // groups under 大会 that are not countries (continental and international competitions)
    // 「北アメリカ」 holds the Canadian Championship, a cup
    internal static readonly string[] NotCountries = { "国際試合", "ヨーロッパ", "アフリカ", "アジア", "南アメリカ", "北アメリカ", "北中米カリブ海", "オセアニア", "世界" };
    // how far the focus list is read: past it a focus would look missing and be made again
    internal const int FocusListCap = 100;
    static readonly Regex NotALeague = new(@"Cup|Copa|Coupe|Pokal|Puchar|Beker|Coppa|Taça|Trophy|Shield|Super ?Cup|Supercopa|Play-?off|U-?\d\d|U\d\d|Youth|Reserve|Women|杯|カップ|ユース|リザーブ|女子|プレーオフ", RegexOptions.IgnoreCase);

    // Competitions beyond the leagues (cups too, the high-profile ones such as the CL and EL,
    // and youth competitions when the DoF's tendencies ask for young players). Names as FM's areas list has them.
    static readonly string[] ContinentalCups =
        { "UEFA Champions League", "UEFA Europa League", "UEFA Conference League", "Copa Libertadores" };
    // each country's main cup (not the lower-league or invitational ones)
    static readonly string[] MainCups =
    {
        "EFL Cup", "DFB-Pokal", "Coppa Italia", "Beker van België", "Copa do Brasil", "Copa Argentina", "Pokalen",
        "Puchar Polski", "Svenska Cupen", "Emperor's Cup", "King's Cup", "Lamar Hunt U.S. Open Cup", "Canadian Championship",
    };
    static readonly string[] YouthCompetitions = { "U-21", "U-20", "U-19" };
    static readonly string[] YouthCountriesWithSameName = { "フランス", "ドイツ", "スペイン" };
    const string YouthFocusName = "ユース大会", CupFocusName = "カップ戦";

    // the leagues worth two scouts:
    // the home country's leagues the plan takes and the other big five's top divisions
    internal static bool Important(State s, string competition)
    {
        if (competition == null || NotALeague.IsMatch(competition)) return false;
        foreach (var (country, comps) in s.Competitions)
        {
            var leagues = comps.Where(c => !NotALeague.IsMatch(c)).ToList();
            int div = leagues.IndexOf(competition);
            if (div < 0) continue;
            if (country == s.Nation) return div < 2;
            // the leagues we sign from, as the market view ranks them; without it the other big five's top divisions
            if (s.Market != null) return s.Market.Important.Contains(competition);
            if (BigFive.Contains(country)) return div == 0;
        }
        return false;
    }

    // each country's leagues in the game's order, the top division first
    static (string Session, Dictionary<string, List<string>> Leagues) s_levels;

    internal static async Task ReadLeagueLevels()
    {
        if (s_levels.Session == Ctx.SaveSession && s_levels.Leagues?.Count > 0) return;
        string session = Ctx.SaveSession;
        const string areas = "human.Club.MainTeam.PossibleScoutingAreasDropdown";
        var read = await Game.Probe(new[] { areas }, timeout: 10);
        if (session != Ctx.SaveSession) return;
        var found = new Dictionary<string, List<string>>();
        WalkTree(read.GetValueOrDefault(areas), new List<string>(), found, new());
        s_levels = (session, found.ToDictionary(pair => pair.Key, pair => pair.Value.Where(name => !NotALeague.IsMatch(name)).ToList()));
    }

    // a division below its country's top one; false when the league or the country is not on the list
    internal static bool LeagueKnown(string country, string division)
        => country != null && division != null && s_levels.Session == Ctx.SaveSession
            && s_levels.Leagues?.GetValueOrDefault(country) is { } leagues && leagues.Contains(division);

    internal static bool LowerLeague(string country, string division)
        => country != null && division != null && s_levels.Session == Ctx.SaveSession
            && s_levels.Leagues?.GetValueOrDefault(country) is { } leagues && leagues.IndexOf(division) > 0;

    // the DoF signs young players for the first team, or pays big for them
    static bool WantsYouth => SdJudgement.Current is var sd && (sd.PreferredMaxAge is <= 24 || sd.YoungMoney > 0 || sd.ManyYouth > 0);

    // continental cups, the own country's cup and (for a DoF who wants youth) one row for the youth competitions
    static void AddOtherCompetitions(List<PlanRow> rows, State s)
    {
        List<PlanRow> Rows(string[] names, string why) => names
            .Select(name => (Name: name, Country: s.Competitions.Where(kv => kv.Value.Contains(name))
                .Select(kv => kv.Key).FirstOrDefault())) // the first in FM's list, the one the plugin takes
            .Where(found => found.Country != null)
            .Select(found => new PlanRow { Country = found.Country, Competition = found.Name, Why = why, OwnNameOnly = true }).ToList();
        // the continental ones right after the home leagues: they carry the most notice
        int at = rows.FindLastIndex(row => row.Why.StartsWith("自国")) + 1;
        var cups = Rows(ContinentalCups, "大陸大会")
            .Concat(Rows(MainCups, "カップ戦").Where(row => row.Country == s.Nation || HasCompetition(s, s.Nation, row.Competition))).ToList();
        // the cups in one focus, as the youth competitions
        if (Ctx.MultiCountryAreas && cups.Count > 1)
            rows.Insert(at, new PlanRow { Country = cups[0].Country, Competition = CupFocusName, FocusName = CupFocusName,
                Parts = cups.Select(row => (row.Competition, row.Country)).ToList(), Why = "カップ戦・大陸大会をまとめて", OwnNameOnly = true });
        else
        {
            rows.InsertRange(at, cups.Where(row => row.Why == "大陸大会"));
            rows.AddRange(cups.Where(row => row.Why == "カップ戦"));
        }
        if (!WantsYouth) return;
        var parts = YouthParts(s);
        if (parts.Count == 0) return;
        rows.Add(new PlanRow { Country = parts[0].Country, Competition = YouthFocusName, FocusName = YouthFocusName,
            Parts = parts, Why = "ユース大会をまとめて（SDの若手の傾向）", OwnNameOnly = true });
    }

    static bool HasCompetition(State s, string country, string competition)
        => country != null && s.Competitions.TryGetValue(country, out var list) && list.Contains(competition);

    // every youth competition the one youth focus names, with the country that tells the same names apart
    static List<(string Competition, string Country)> YouthParts(State s)
    {
        var parts = new List<(string, string)>();
        foreach (string name in YouthCompetitions)
        {
            var countries = s.Competitions.Where(kv => kv.Value.Contains(name)).Select(kv => kv.Key).ToList();
            if (countries.Count == 0) continue;
            var same = name == "U-19" ? YouthCountriesWithSameName.Where(countries.Contains).ToList() : new List<string>();
            parts.AddRange((same.Count > 0 ? same : countries.Take(1).ToList()).Select(country => (name, country)));
        }
        return parts;
    }

    internal static readonly Dictionary<int, string> RangeNames = new()
    {
        [4] = "国内", [5] = "近隣の地域", [6] = "大陸（推定）", [7] = "世界（推定）", [3] = "国内の一部（推定）", [2] = "地元（推定）", [1] = "最小（推定）",
    };

    internal sealed class State
    {
        public int Range; public List<int> ValidRanges = new(); public double Budget; public string Nation, Division;
        public bool FocusCapacityReached;
        public bool? StaffAtFullCapacity;
        public Dictionary<string, List<string>> Competitions = new(); // country → competitions, in the game's order
        public Dictionary<string, long> CompIds = new();               // competition name → CompReference id
        // 「国 > <大陸>」 countries FM lets a focus name (not those it marks 「この国には適当な選手なし」)
        public HashSet<string> Countries = new();
        public List<string> OpenFocusAreas = new();
        public List<string> UserFocusAreas = new();
        public int UserFocuses; // open focuses the user made (not the app's), counted against the scouts' capacity
        public Dictionary<string, int> OpenScoutLoad = new(); // scout name → open focuses already on him (counted before new ones)
        public List<Staff.Scout> Scouts = new();
        public MarketView Market; // which leagues we can sign from (Scouting.Market); null = not read
        // countries in range that no scout knows well enough
        public List<string> Unknown = new();
    }

    internal static async Task<State> Read()
    {
        var (r, _) = await Game.Rpc(new
        {
            op = "read",
            paths = new[]
            {
                "human.ScoutingInfo.ScoutingRange", "human.Club.MainTeam.Manager.ScoutingInfo.ValidScoutingRanges", "human.ScoutingInfo.ScoutingBudget",
                "human.Club.Nation.Name", "human.Club.MainTeam.Division.Name", "human.ScoutingInfo.HasReachedRecruitmentFocusCapacity",
                "human.Club.MainTeam.PossibleScoutingAreasDropdown", "human.ScoutingInfo.IsStaffAtFullCapacity",
            },
            timeout = 15,
        });
        var v = r.FirstOrDefault() as Dictionary<string, object> ?? new();
        var s = new State
        {
            Range = v.GetValueOrDefault("human.ScoutingInfo.ScoutingRange") is double rg ? (int)rg : 0,
            ValidRanges = (v.GetValueOrDefault("human.Club.MainTeam.Manager.ScoutingInfo.ValidScoutingRanges") as List<object>)?.OfType<double>().Select(x => (int)x).ToList() ?? new(),
            Budget = v.GetValueOrDefault("human.ScoutingInfo.ScoutingBudget") is double b ? b : 0,
            Nation = v.GetValueOrDefault("human.Club.Nation.Name") as string,
            Division = v.GetValueOrDefault("human.Club.MainTeam.Division.Name") as string,
            StaffAtFullCapacity = v.GetValueOrDefault("human.ScoutingInfo.IsStaffAtFullCapacity") as bool?,
            FocusCapacityReached = v.GetValueOrDefault("human.ScoutingInfo.HasReachedRecruitmentFocusCapacity") is bool c && c,
        };
        WalkTree(v.GetValueOrDefault("human.Club.MainTeam.PossibleScoutingAreasDropdown"), new List<string>(), s.Competitions, s.CompIds);
        WalkCountries(v.GetValueOrDefault("human.Club.MainTeam.PossibleScoutingAreasDropdown"), false, s.Countries);
        s.Scouts = await Staff.ReadScouts();
        s.Market = await Market(s, Log.Add);
        s.Unknown = s.Competitions.Keys.Where(c => Staff.BestFor(s.Scouts, c, Settings.Current.minKnowledge) == null).ToList();

        // the open focuses, read now (the plugin's copy is only refreshed when its panel fetches)
        const string FL = "human.ScoutingInfo.RecruitmentFocusesList";
        var (lr, _) = await Game.Rpc(new { op = "len", path = FL });
        int nf = lr.FirstOrDefault() is double d ? (int)d : 0;
        for (int i = 0; i < Math.Min(nf, FocusListCap); i++)
        {
            // fresh names each time (the game answers a node name from its cache), team beside it for the scouts' names
            var fp = $"djpq.of{Environment.TickCount64 % 100000}x{i}";
            var fr = await Game.Probe(new[] { fp + ".f.IsFocusComplete", fp + ".f.RecruitmentFocusAreasListString", fp + ".f.RecruitmentFocusScoutsListString" },
                new List<Game.Var> { new() { name = fp + ".f", from = FL, index = i }, new() { name = fp + ".team", from = "human.Club.MainTeam" } });
            var fv = fr.ToDictionary(kv => kv.Key.Replace(fp + ".f.", "djpq.f."), kv => kv.Value);
            if (fv.GetValueOrDefault("djpq.f.IsFocusComplete") is not true)
                foreach (var sc in (fv.GetValueOrDefault("djpq.f.RecruitmentFocusScoutsListString") as string ?? "").Split(new[] { "、", ",", "および" }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                    s.OpenScoutLoad[sc] = s.OpenScoutLoad.GetValueOrDefault(sc) + 1;
            if (fv.GetValueOrDefault("djpq.f.IsFocusComplete") is bool done && done) continue;
            var a = fv.GetValueOrDefault("djpq.f.RecruitmentFocusAreasListString") as string;
            if (!string.IsNullOrWhiteSpace(a)) s.OpenFocusAreas.AddRange(a.Split(new[] { "、", ",", "/", "および" }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        }
        return s;
    }

    // the dropdown: {RowD: {qvJ6: group name}, 4E3T: [children]} … leaves {qvJ6: name}
    static void WalkTree(object n, List<string> path, Dictionary<string, List<string>> comps, Dictionary<string, long> ids)
    {
        if (n is List<object> l) { foreach (var x in l) WalkTree(x, path, comps, ids); return; }
        if (n is not Dictionary<string, object> d) return;
        if (d.GetValueOrDefault("RowD") is Dictionary<string, object> row)
        {
            WalkTree(d.GetValueOrDefault("4E3T"), new List<string>(path) { row.GetValueOrDefault("qvJ6") as string }, comps, ids);
            return;
        }
        var name = d.GetValueOrDefault("qvJ6") as string;
        if (name == null || path.Count < 2 || path[0] != "大会") return;
        var country = path[1];
        if (!comps.TryGetValue(country, out var list)) comps[country] = list = new List<string>();
        if (!list.Contains(name)) list.Add(name);
        // the leaf carries the competition reference: ptvl.dref
        if ((d.GetValueOrDefault("ptvl") as Dictionary<string, object>)?.GetValueOrDefault("dref") is double dref) ids[name] = (long)dref;
    }

    // the dropdown's 「国」 group: {RowD: 国, 4E3T: [{RowD: 大陸, 4E3T: [{qvJ6: country, ptvl, 726j: true + hint when unsuitable}]}]}
    static void WalkCountries(object n, bool inside, HashSet<string> countries)
    {
        if (n is List<object> l) { foreach (var x in l) WalkCountries(x, inside, countries); return; }
        if (n is not Dictionary<string, object> d) return;
        if (d.GetValueOrDefault("RowD") is Dictionary<string, object> row)
        {
            if (inside || row.GetValueOrDefault("qvJ6") as string == "国") WalkCountries(d.GetValueOrDefault("4E3T"), true, countries);
            return;
        }
        if (inside && d.GetValueOrDefault("qvJ6") is string name && d.GetValueOrDefault("ptvl") != null && d.GetValueOrDefault("726j") is not true)
            countries.Add(name);
    }

    internal sealed class PlanRow
    {
        public string Country, Competition, FocusName, Why, Scout, Second; public int Div; public bool Skip, InPlan, OwnNameOnly; public string SkipWhy;
        // made even when FM shows its staff at full capacity: a replacement of a focus just completed, the combined cups and
        // youth, the home leagues and the important ones (four important leagues completed for a two-scout
        // focus were never made again, FM showing its staff full)
        public bool Force;
        public List<(string Competition, string Country)> Parts; // several competitions in this one focus
    }

    internal static void CountUserFocuses(State state, IEnumerable<FocusRebuild.Open> open)
    {
        var manual = open.Where(focus => !Settings.Current.Managed.Contains(focus.Id)).ToList();
        state.UserFocuses = manual.Count;
        state.UserFocusAreas = manual.Select(focus => focus.Areas).Where(area => !string.IsNullOrWhiteSpace(area))
            .SelectMany(area => area.Split(new[] { "、", ",", "/", "および" }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            .ToList();
    }

    internal static List<PlanRow> Plan(State s)
    {
        var rows = new List<PlanRow>();
        bool big = s.Nation != null && BigFive.Contains(s.Nation);
        int Rank(string country) => country == s.Nation ? -1 : Array.IndexOf(CountryOrder, country) is int i && i >= 0 ? i : 999;
        if (s.Market != null) rows = MarketRows(s, Rank);
        else foreach (var (country, comps) in s.Competitions.Where(kv => !NotCountries.Contains(kv.Key)).OrderBy(kv => Rank(kv.Key)))
        {
            var leagues = comps.Where(c => !NotALeague.IsMatch(c)).ToList();
            if (leagues.Count == 0) continue;
            bool home = country == s.Nation;
            // wide: the home country's leagues (a big-five club: top two),
            // the strongest countries' top two divisions, the rest their top division
            bool strong = Rank(country) < Settings.Current.secondDivisionCountries;
            var take = home ? (big ? leagues.Take(2).ToList() : leagues) : leagues.Take(strong ? 2 : 1).ToList();
            for (int ci = 0; ci < take.Count; ci++)
                rows.Add(new PlanRow
                {
                    Country = country, Competition = take[ci], Div = ci, Why = (home ? "自国の" : "その国の") + (ci + 1) + "部",
                });
        }
        // a country whose leagues FM does not list (they are not running in this save) is named as a country instead,
        // only then
        if (s.Market == null)
        {
            foreach (string country in CountryOrder.Where(s.Countries.Contains).Where(country => !rows.Any(row => row.Country == country)))
                rows.Add(new PlanRow { Country = country, Competition = country, Div = 0, Why = "その国（リーグを大会で選べないため国で）" });
            // priority (spec 1.4): the home leagues, the strong countries' top divisions, their second divisions, then the rest
            int Tier(PlanRow r) => r.Why.StartsWith("自国") ? 0 : Rank(r.Country) < Settings.Current.secondDivisionCountries ? 1 + Math.Min(r.Div, 1) : 3;
            rows = rows.OrderBy(Tier).ThenBy(r => r.Div).ThenBy(r => Rank(r.Country)).ToList();
        }
        AddOtherCompetitions(rows, s);
        // market focuses: one per competition, one for every
        // competition of the plan. A scout takes several focuses, so there is no count limit;
        // creating stops when FM reports the staff at full capacity (CreateAll).
        foreach (var r in rows)
        {
            if (r.Skip) continue; // left out by the market view or the scouts' count
            if (r.Parts != null && !Ctx.MultiCountryAreas)
            {
                r.Skip = true;
                r.SkipWhy = "FMを再起動してプラグインが新しくなってから一つにまとめて作る";
                continue;
            }
            if (s.UserFocusAreas.Any(area => Covers(area, r)))
            {
                r.Skip = true;
                r.SkipWhy = "手動フォーカスがカバー";
                continue;
            }
            r.InPlan = true; // an open focus on it keeps its place
            if (s.OpenFocusAreas.Any(a => Covers(a, r))) { r.Skip = true; r.SkipWhy = "この国・大会のフォーカスが進行中"; }
        }
        if (s.Scouts.Count > 0) // the least loaded scouts first, as many focuses each as it takes
        {
            AssignScouts(rows, s.Scouts, s.OpenScoutLoad, int.MaxValue, Settings.Current.assignByKnowledge);
            // the important leagues are made with two scouts, the second the best informed of the rest
            foreach (var r in rows.Where(r => r.Scout != null && r.Parts == null && Important(s, r.Competition)))
                r.Second = s.Scouts.Where(x => x.Name != r.Scout).OrderByDescending(x => x.Of(r.Country))
                    .ThenBy(x => s.OpenScoutLoad.GetValueOrDefault(x.Name)).FirstOrDefault()?.Name;
            foreach (var r in rows.Where(r => r.Scout != null && r.Parts?.Count >= 3))
                r.Second = s.Scouts.Where(x => x.Name != r.Scout).OrderBy(x => s.OpenScoutLoad.GetValueOrDefault(x.Name)).FirstOrDefault()?.Name;
            foreach (var r in rows.Where(r => r.Why.StartsWith("自国") || r.Second != null || r.Parts != null)) r.Force = true;
        }
        return rows;
    }

    internal static void AssignScouts(List<PlanRow> rows, List<Staff.Scout> scouts,
        Dictionary<string, int> openLoad, int maxPerScout, bool preferKnowledge)
    {
        var load = new Dictionary<string, int>(openLoad);
        var unassigned = rows.Where(row => !row.Skip).ToList();
        while (unassigned.Count > 0)
        {
            var available = scouts.Where(scout => load.GetValueOrDefault(scout.Name) < maxPerScout).ToList();
            if (available.Count == 0) break;
            int least = available.Min(scout => load.GetValueOrDefault(scout.Name));
            var lightest = available.Where(scout => load.GetValueOrDefault(scout.Name) == least);
            // Match the least-loaded scouts first, strongest country matches before fallback assignments.
            var match = unassigned.SelectMany(row => lightest.Select(scout => (Row: row, Scout: scout,
                    Knowledge: preferKnowledge ? scout.Of(row.Country) : 0)))
                .OrderByDescending(pair => pair.Knowledge).First();
            match.Row.Scout = match.Scout.Name;
            if (preferKnowledge && match.Knowledge < Settings.Current.minKnowledge)
                match.Row.Why += "（詳しい空き担当がいないので代わり）";
            load[match.Scout.Name] = least + 1;
            unassigned.Remove(match.Row);
        }
        foreach (var row in unassigned)
        {
            row.Skip = true;
            row.SkipWhy = "上限内で空いている担当がいない";
        }
    }

    // The template each bulk focus gets; position bits as the plugin's focus writer takes them.
    // an open focus's area covers a planned competition when it names the competition, its country, or a group of countries
    static readonly Dictionary<string, string[]> AreaGroups = new()
    {
        ["UK & アイルランド"] = new[] { "イングランド", "スコットランド", "ウェールズ", "北アイルランド", "アイルランド" },
    };

    // a cup or youth row is covered only by its own name: a country's focus is not its cup's
    static bool Covers(string area, PlanRow r) =>
        r.FocusName != null ? area == r.FocusName : area == r.Competition || !r.OwnNameOnly
        && (area == r.Country || area != null && AreaGroups.TryGetValue(area, out var g) && g.Contains(r.Country));

    // several competitions in one (the old packed form, or a run that overlapped another), or none at all
    static string Trim25(string s) => s == null ? null : s.Length > 25 ? s.Substring(0, 25) : s;
    // a focus known by its name, not its areas
    static bool IsNamedFocus(FocusRebuild.Open focus) => focus.Name is YouthFocusName or CupFocusName;

    // the app's focuses from the older plan, told by the names it gave them: one youth competition each
    // (「ドイツ U-19」 came to carry 「U-19 , U-18 およびU-19」 and is one of them too)
    static readonly Regex SingleYouthName = new(@"^(?:\S+ )?U-?\d\d$");
    static bool IsSingleYouth(FocusRebuild.Open o)
        => o.Name != YouthFocusName && o.Name != null && SingleYouthName.IsMatch(o.Name)
            && (YouthCompetitions.Contains(o.Areas) || o.Areas?.Contains("U-") == true);

    // one cup each, from before the cups were put in one focus
    static bool IsSingleCup(FocusRebuild.Open o)
        => o.Name != CupFocusName && (ContinentalCups.Contains(o.Areas) || MainCups.Contains(o.Areas)) && o.Name == Trim25(o.Areas);

    // another country's cup
    static bool IsForeignCup(FocusRebuild.Open o, State s)
        => MainCups.Contains(o.Areas) && o.Name == Trim25(o.Areas) && s.Competitions.ContainsKey(s.Nation ?? "")
            && !HasCompetition(s, s.Nation, o.Areas);

    // The older plan's surplus focuses are completed: other countries'
    // cups at once, the single youth ones when the one youth focus is open in their place.
    static async Task Consolidate(State s, List<FocusRebuild.Open> open, HashSet<long> needIds, string save, DateTime day,
        List<string> done, Action<string> progress)
    {
        async Task<bool> Complete(IEnumerable<FocusRebuild.Open> surplus, string why)
        {
            foreach (var focus in surplus.ToList())
            {
                if (!await Ctx.Load() || Ctx.SaveKey != save || Ctx.CurrentGameDay != day) return false;
                await Game.Rpc(new { op = "event", id = "00000035", target = "human.ScoutingInfo", data = (int)focus.Id }, new { op = "wait", ms = 600 });
                progress($"{focus.Name}：フォーカスを完了にした（{why}）");
                open.Remove(focus);
            }
            return true;
        }
        // a focus the manager made can carry the same name: never his
        static bool Ours(FocusRebuild.Open focus) => Settings.Current.Managed.Contains(focus.Id);
        // the cups first: they free the staff the youth focus needs
        if (!await Complete(open.Where(o => Ours(o) && IsForeignCup(o, s)), "カップ戦は自国のみ")) return;
        if (!Ctx.MultiCountryAreas) return;
        // one focus for the youth competitions and one for the cups. With FM's
        // staff at full capacity the combined one cannot be made while the single ones stand (「ユース大会 作る」
        // planned at every check, never made): the singles are completed first then, and the combined one is made in
        // their place (made again the next day when FM still refuses).
        foreach (var (name, isSingle) in new (string, Func<FocusRebuild.Open, bool>)[] { (CupFocusName, IsSingleCup), (YouthFocusName, IsSingleYouth) })
        {
            var singles = open.Where(o => Ours(o) && isSingle(o)).ToList();
            if (singles.Count == 0) continue;
            if (open.All(o => o.Name != name))
            {
                var row = MarketPlan(s, open.Except(singles).ToList(), needIds).FirstOrDefault(r => r.FocusName == name);
                if (row is not { Skip: false }) continue;
                // made beside FM's full staff, the singles completed only once it is listed (the singles
                // completed first were lost when the creation failed)
                row.Force = true;
                var made = await CreateAll(new List<PlanRow> { row }, MarketTemplate(), save, day, progress);
                done.AddRange(made.Messages);
                var listed = (await FocusRebuild.ReadOpen()).Where(o => o.Name == name).ToList();
                if (listed.Count == 0)
                {
                    progress($"{name}：まとめたフォーカスを作れなかった。次の日付で作り直す");
                    continue;
                }
                open.AddRange(listed);
            }
            await Complete(singles, $"{name}は一つのフォーカスにまとめた");
        }
    }

    internal sealed class Template
    {
        public int[] posi = Settings.Current.focusPositions;
        public bool anyPosition;
        public int minAge = Settings.Current.focusMinAge, maxAge = Settings.Current.focusMaxAge;
        public double ability = Settings.Current.focusAbility, potential = Settings.Current.focusPotential;
        public int priority = Settings.Current.focusPriority; // 0 最優先, 1 スタンダード, 2 継続
    }

    static Template MarketTemplate() => new()
    {
        posi = Array.Empty<int>(), anyPosition = true, priority = 2, // 継続
        minAge = 15, maxAge = 50, ability = 0.5, potential = 0.5,
    };

    // Daily: the focuses the range and budget call for, made where missing. Returns what was done (empty = nothing to do).
    static readonly SemaphoreSlim s_keepGate = new(1, 1);

    // Only retire obsolete needs. Balance adjusts staffing without losing the focus.
    internal static async Task<int> RetireNeedFocuses(string save, DateTime day, List<string> done, Action<string> progress)
    {
        if (Game.ReadOnly || !Settings.Current.autoFocus || !SquadEval.Fresh || !Planner.Has || !RegistrationSlots.CoverKnown
            || !InjuryCover.ReadToday) return 0;
        var needFocuses = Settings.Current.NeedFocusIds(save);
        var wanted = NeedTargets(SquadEval.Needs).ToDictionary(t => t.Posi);
        int retired = 0;
        var sent = new List<FocusRebuild.Open>();
        var open = (await FocusRebuild.ReadOpen(includeScouts: true)).Where(o => IsNeedFocusName(o.Name)).ToList();
        foreach (var focus in open)
        {
            int posi = NeedFocusPosi(focus.Name);
            if (posi == 0) continue;
            if (!Settings.Current.Managed.Contains(focus.Id)) continue;
            string why = "補強の判定から外れた";
            if (wanted.TryGetValue(posi, out var target))
            {
                // one focus a position: the right name (its priority), the remembered one first (the old 最優先
                // DM focus stayed open beside its スタンダード one)
                var keep = open.Where(o => FocusNames.Same(o.Name, target.Name))
                    .OrderByDescending(o => needFocuses.TryGetValue(posi, out long mine) && mine == o.Id).FirstOrDefault();
                if (focus.Id == keep?.Id) continue;
                why = FocusNames.Same(focus.Name, target.Name) ? "同じフォーカスが重複している" : $"今は{target.Name}（{target.PriorityText}）にする";
            }
            if (!await Ctx.Load() || Ctx.SaveKey != save || Ctx.CurrentGameDay != day) return -1;
            await Game.Rpc(new { op = "event", id = "00000035", target = "human.ScoutingInfo", data = (int)focus.Id }, new { op = "wait", ms = 400 });
            foreach (var entry in needFocuses.Where(entry => entry.Value == focus.Id).ToList()) needFocuses.Remove(entry.Key);
            Settings.Current.Managed.Remove(focus.Id);
            sent.Add(focus);
            retired++;
            done.Add($"{focus.Name}（#{focus.Id}）：{why}ので完了にした");
            progress(done[^1]);
        }
        if (sent.Count > 0)
        {
            // FM can leave it open: it stays the app's and is tried again at the next check
            var left = (await FocusRebuild.ReadOpen()).Select(o => o.Id).ToHashSet();
            foreach (var focus in sent.Where(o => left.Contains(o.Id)))
            {
                Settings.Current.Managed.Add(focus.Id);
                progress($"{focus.Name}（#{focus.Id}）：完了を送ったがFMではまだ進行中。次の確認でもう一度完了にする");
            }
        }
        if (retired > 0) Settings.Save();
        return retired;
    }

    internal static async Task<List<string>> Keep(Action<string> progress)
    {
        if (!await s_keepGate.WaitAsync(0)) { progress("フォーカスの処理は実行中なので今回は飛ばす"); return new(); }
        try { return await KeepOnce(progress); } finally { s_keepGate.Release(); }
    }

    const int CountRule = 14, CheckMonths = 3;
    static string FocusRulesKey => $"#{CountRule}" + (Ctx.MultiCountryAreas ? "-country" : "");

    // Compare local state only. The weekly transfer round never triggers a focus review.
    internal static bool MonthlyReviewDue(string save, DateTime day)
    {
        // The last staff read also covers the upgrade from versions without a separate monthly stamp.
        var last = Settings.Current.scoutReviewBySave.TryGetValue(save, out var saved) ? saved
            : RestartState.Taken("scouts");
        return last == null || last > day || !WindowPlan.SameMonth(last.Value, day);
    }

    static async Task<List<string>> KeepOnce(Action<string> progress)
    {
        if (!Settings.Current.autoFocus || Game.ReadOnly) return new();
        var done = new List<string>();
        if (Ctx.SaveKey is not string save || Ctx.CurrentGameDay is not DateTime day) return done;
        // every 3 game months (monthly before),
        // at once for a position newly in need or a change of the count rules
        // 4: cups, continental ones, youth; 5: the DoF's tendencies are really read; 6: home leagues lost to a removed
        // focus that FM still listed (Hamburg); 7: the market focuses with a condition; 8: own cup only,
        // youth in one focus; 9: a country named when FM does not list its leagues
        // 10: the cups in one focus, the youth singles completed first when FM is at full staff
        // 11: the leagues chosen by what we can sign, the focuses past the plan completed
        // 12: the one-time rebuild below
        // 13: FM's staff warning no longer stops the plan
        // 14: the market focuses with a condition in one

        // which competitions are wanted depends on the DoF: without him read, youth focuses would be taken away
        if (!SdJudgement.Loaded)
        {
            progress("SDを読めていないためフォーカスの確認は次の機会に行う");
            return done;
        }
        string rules = FocusRulesKey;
        string month = $"{day:yyyy-MM}" + rules;
        // need focuses made under older conditions are made again without waiting for the next check
        bool outdated = NeedRulePending(save);
        bool read = SquadEval.Fresh && Planner.Has && (SquadEval.LastDay == day || SquadEval.PlannerCheckedToday);
        bool newNeed = read && Settings.Current.needPosiCheckedBySave.GetValueOrDefault(save) is List<int> asked
            && NeedTargets(SquadEval.Needs).Any(target => !asked.Contains(target.Key));
        // a position in need without its focus (one completed as obsolete) is made at once
        bool missingNeed = read && NeedTargets(SquadEval.Needs).Any(target => !Settings.Current.NeedFocusIds(save).ContainsKey(target.Posi));
        // A saved id can outlive its focus. Check the live list before skipping the plan.
        if (read && !missingNeed && !newNeed && !outdated && SquadEval.Needs.Count > 0)
        {
            var currentNeeds = NeedTargets(SquadEval.Needs);
            var active = await FocusRebuild.ReadOpen(requireComplete: true);
            if (active == null || Ctx.SaveKey != save || Ctx.CurrentGameDay != day) return done;
            var known = Settings.Current.NeedFocusIds(save);
            missingNeed = currentNeeds.Any(t => !active.Any(o => known.TryGetValue(t.Posi, out var savedId) && o.Id == savedId && FocusNames.Same(o.Name, t.Name)));
        }
        if (!outdated && !newNeed && !missingNeed && CheckedWithin(Settings.Current.focusCheckedBySave.GetValueOrDefault(save), rules, day, CheckMonths))
        {
            // A startup or manual review can rebalance scouts before the next quarterly plan.
            var current = await Read();
            if (current.Scouts.Count > 0) await ShareScouts(current, progress);
            return done;
        }
        // the need focuses follow the planner: without today's reading, nothing is judged (retried the next day)
        if (!read)
        {
            progress("プランナーを読めていないためフォーカスの確認は次の日付で行う");
            return done;
        }
        // the app's own market focuses that still carry several competitions (the old packed form) are removed, so that
        // every competition gets its own named focus; focuses the user made are never touched
        var managed = Settings.Current.Managed;
        var needFocuses = Settings.Current.NeedFocusIds(save);
        var s = await Read();
        // an unanswered read would make an empty plan and remove every app focus: change nothing then
        if (s.Competitions.Count == 0 || s.Scouts.Count == 0 || s.Budget <= 0)
        {
            progress($"大会・スカウト・予算を読み取れないためフォーカスは変更しない（大会の国{s.Competitions.Count}、スカウト{s.Scouts.Count}人、予算{s.Budget:N0}）");
            return done;
        }
        var open = await FocusRebuild.ReadOpen(requireComplete: true);
        if (open == null || Ctx.SaveKey != save || Ctx.CurrentGameDay != day) return done;
        // Snapshot only managed IDs from the previous release. Never retire a replacement on a partial retry.
        if (outdated && !Settings.Current.oldNeedFocusIdsBySave.ContainsKey(save))
        {
            Settings.Current.oldNeedFocusIdsBySave[save] = needFocuses.Values.Where(managed.Contains).Distinct().ToList();
            if (!Settings.TrySave()) return done;
        }
        // once a save: the app's own open focuses completed and made again by today's rules. Never the manager's:
        // it would wipe the focuses of anyone who starts using the app.
        const string RebuildRule = "r1";
        if (Settings.Current.focusRebuildBySave.GetValueOrDefault(save) != RebuildRule)
        {
            var own = open.Where(focus => managed.Contains(focus.Id) || needFocuses.ContainsValue(focus.Id)).ToList();
            foreach (var focus in own)
            {
                if (!await Ctx.Load() || Ctx.SaveKey != save || Ctx.CurrentGameDay != day) return done;
                await Game.Rpc(new { op = "event", id = "00000035", target = "human.ScoutingInfo", data = (int)focus.Id }, new { op = "wait", ms = 300 });
                Settings.Current.Managed.Remove(focus.Id);
            }
            needFocuses.Clear();
            Settings.Current.focusRebuildBySave[save] = RebuildRule;
            Settings.Current.marketFocusCheckedBySave.Remove(save);
            Settings.Save();
            if (own.Count > 0)
            {
                done.Add($"フォーカスを今の規則で作り直すため、アプリが作った{own.Count}件を完了にした");
                progress(done[^1]);
            }
            var gone = own.Select(o => o.Id).ToHashSet();
            open = (own.Count > 0 ? await FocusRebuild.ReadOpen() : open).Where(o => !gone.Contains(o.Id)).ToList(); // FM lists them a moment longer
        }
        AdoptNeedFocuses(open, needFocuses, progress);
        // The manager's own focuses are not taken in any more: they are never touched.
        // The app's own may be completed and made again: those past the plan are completed before the new ones are made.
        await Consolidate(s, open, needFocuses.Values.ToHashSet(), save, day, done, progress);
        CountUserFocuses(s, open);

        // 1. the positions in need: one each, when none is open (by the remembered id, or by its name)
        foreach (var gone in needFocuses.Where(entry => open.All(o => o.Id != entry.Value)).ToList())
            needFocuses.Remove(gone.Key); // completed or removed in the game
        var wanted = NeedTargets(SquadEval.Needs, progress); // all of them: no slot limit
        if (await RetireNeedFocuses(save, day, done, progress) < 0) return done;
        var needIds = needFocuses.Values.ToHashSet();
        bool complete = await CreateNeedFocuses(s, save, day, wanted, needFocuses, done, progress);
        // 2. the market focus with conditions (short contract, free, listed, available for loan), when missing.
        // One whose value FM does not keep is tried again at the next monthly check, not every day: the attempt rewrites
        // the draft the manager may be editing.
        await KeepConditionFocus(s, open, save, day, done, progress);
        // 3. the market focuses (継続): every 3 months, one per competition of the plan that has none
        var plan = MarketPlan(s, open, needIds);
        bool marketDue = !MarketCheckedWithin(save, day, 3);
        bool created = true;
        if (marketDue && plan.Any(r => !r.Skip))
        {
            progress("市場調査型 A：継続、ポジション不問、15〜50歳、能力・潜在とも★0.5");
            var market = await CreateAll(plan, MarketTemplate(), save, day, progress);
            done.AddRange(market.Messages);
            complete &= market.Confirmed;
            created = market.Confirmed;
        }
        // the app's focuses past the plan, once the new ones are made (a failed creation leaves them)
        if (marketDue && created)
        {
            var past = PastPlan(await FocusRebuild.ReadOpen(), plan, needFocuses.Values.ToHashSet());
            foreach (var focus in past)
            {
                if (!await Ctx.Load() || Ctx.SaveKey != save || Ctx.CurrentGameDay != day) return done;
                await Game.Rpc(new { op = "event", id = "00000035", target = "human.ScoutingInfo", data = (int)focus.Id }, new { op = "wait", ms = 400 });
                Settings.Current.Managed.Remove(focus.Id);
            }
            if (past.Count > 0)
            {
                Settings.Save();
                done.Add($"計画から外れたアプリのフォーカス{past.Count}件を完了にした：" + string.Join("、", past.Select(o => o.Name ?? o.Areas)));
                progress(done[^1]);
            }
        }
        if (marketDue && complete) Settings.Current.marketFocusCheckedBySave[save] = $"{day:yyyy-MM}{MarketRule}";
        // a need focus that could not be made is tried again on the next day
        if (complete)
        {
            Settings.Current.focusCheckedBySave[save] = month;
            if (Settings.Current.conditionMode != "manual")
            {
                Settings.Current.needFocusRuleBySave[save] = NeedFocusRule;
                Settings.Current.oldNeedFocusIdsBySave.Remove(save);
            }
            Settings.Current.needPosiCheckedBySave[save] = wanted.Select(target => target.Key).ToList();
        }
        else Settings.Current.focusCheckedBySave.Remove(save);
        Settings.Save();
        progress($"フォーカスの確認（{day:yyyy-MM}）：要補強{wanted.Count}件" + (wanted.Count > 0 ? "（" + string.Join("、", wanted.Select(t => t.Position)) + "）" : "")
            + (marketDue ? "、市場調査も確認" : $"、市場調査は3か月ごと（前回 {Settings.Current.marketFocusCheckedBySave.GetValueOrDefault(save)}）")
            + (complete ? $"。次の確認は{CheckMonths}か月後（新しい要補強が出たらその時）" : "。作れなかったものは次の確認で再試行"));
        await ShareScouts(await Read(), progress);
        return done;
    }

    // Where the cheap ways to fill a squad are: no area (the whole scouting range), any position, any age. It
    // is made also when FM says the staff is at capacity (said in the log).
    static async Task<bool> KeepConditionFocus(State s, List<FocusRebuild.Open> open, string save, DateTime day,
        List<string> done, Action<string> progress)
    {
        if (open.All(o => o.Name != FocusConditions.Market.Focus) && !await CreateConditionFocus(s, save, day, done, progress)) return false;
        // the five it stands for; the manager's own stay
        foreach (var focus in open.Where(o => FocusConditions.Former.Contains(o.Name) && Settings.Current.Managed.Contains(o.Id)).ToList())
        {
            if (!await Ctx.Load() || Ctx.SaveKey != save || Ctx.CurrentGameDay != day) return false;
            await Game.Rpc(new { op = "event", id = "00000035", target = "human.ScoutingInfo", data = (int)focus.Id }, new { op = "wait", ms = 600 });
            Settings.Current.Managed.Remove(focus.Id);
            Settings.Save();
            open.Remove(focus);
            done.Add($"{focus.Name}：フォーカスを完了にした（{FocusConditions.Market.Focus}に入っている）");
            progress(done[^1]);
        }
        return true;
    }

    static async Task<bool> CreateConditionFocus(State s, string save, DateTime day, List<string> done, Action<string> progress)
    {
        var condition = FocusConditions.Market;
        var t = MarketTemplate();
        if (await StaffAtFullCapacity())
            progress($"FMはスタッフの上限と表示しているが、{condition.Focus}は作る（結果が届くのは遅くなる可能性）");
        var scout = s.Scouts.OrderBy(x => s.OpenScoutLoad.GetValueOrDefault(x.Name)).ThenByDescending(x => x.Of(s.Nation)).FirstOrDefault();
        var before = (await FocusRebuild.ReadOpen()).Select(o => o.Id).ToHashSet();
        if (!await Ctx.Load() || Ctx.SaveKey != save || Ctx.CurrentGameDay != day) return false;
        progress($"{condition.Focus}（継続。契約残り1年・契約満了・未契約・移籍可・期限付移籍可のどれか）のフォーカスを作成中…");
        if (!await DraftHasNoArea())
        {
            progress($"{condition.Focus}：作成の下書きに地域が残っているか確認できないので作らない");
            return false;
        }
        var result = await Game.CreateFocus(new
        {
            posi = t.posi, anyPosition = t.anyPosition, minAge = t.minAge, maxAge = t.maxAge, ability = t.ability, potential = t.potential, priority = t.priority,
            includeScouted = true, name = condition.Focus, // no areas
            scouts = scout == null ? null : new[] { scout.Name },
        }, condition);
        done.Add($"{condition.Focus}：{result}"); progress(done[^1]);
        if (result?.Contains("create ok", StringComparison.Ordinal) != true) return false;
        // FM lists a new focus a few seconds late
        FocusRebuild.Open made = null;
        for (int attempt = 0; attempt < 5 && made == null; attempt++)
        {
            if (attempt > 0) await Task.Delay(1000);
            made = (await FocusRebuild.ReadOpen()).FirstOrDefault(o => !before.Contains(o.Id) && o.Name == condition.Focus);
        }
        if (made == null) { progress($"{condition.Focus}：作成したフォーカスを一覧で確認できない"); return false; }
        if (!await FocusConditions.Carries(made, condition))
        {
            // without its conditions it would be an unlimited search under a name that says otherwise: take it back
            await Game.Rpc(new { op = "event", id = "00000035", target = "human.ScoutingInfo", data = (int)made.Id }, new { op = "wait", ms = 600 });
            progress($"{condition.Focus}：作成したフォーカスに条件が付いたと確認できないので完了にした");
            return false;
        }
        if (!Settings.Current.Managed.Contains(made.Id)) Settings.Current.Managed.Add(made.Id);
        Settings.Save();
        progress($"{condition.Focus}：作成と条件を確認");
        return true;
    }

    // the market focuses were checked within these game months
    static bool MarketCheckedWithin(string save, DateTime day, int months)
        => CheckedWithin(Settings.Current.marketFocusCheckedBySave.GetValueOrDefault(save), MarketRule, day, months);
    // a change of what the market plan holds checks it again at once: #c = countries whose leagues FM does not list
    const string MarketRule = "#e"; // d: the market view (Scouting.Market), the plan's surplus completed

    // "yyyy-MM" + suffix, not older than these game months (nor after today: an earlier save loaded)
    static bool CheckedWithin(string stored, string suffix, DateTime day, int months)
        => stored?.EndsWith(suffix, StringComparison.Ordinal) == true
           && DateTime.TryParseExact(stored[..^suffix.Length] + "-01", "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture,
               System.Globalization.DateTimeStyles.None, out var at)
           && (day.Year - at.Year) * 12 + day.Month - at.Month is int elapsed && elapsed >= 0 && elapsed < months;

    // The scouts evened out, then the important league focuses with room for one scout only made again with two,
    // then evened out once more. The old focus is
    // completed first: FM's staff is at full capacity and refuses a new one beside it. When FM still refuses, the next
    // day's check makes it again (the market plan is opened for it).
    internal static async Task ShareScouts(State s, Action<string> progress)
    {
        if (s.Scouts.Count < 2) return;
        await FocusRebuild.Balance(s, progress);
        if (FocusRebuild.Narrow.Count == 0 || Game.ReadOnly || Ctx.SaveKey is not string save || Ctx.CurrentGameDay is not DateTime day) return;
        var needIds = Settings.Current.NeedFocusIds(save).Values.ToHashSet();
        int made = 0;
        foreach (var focus in FocusRebuild.Narrow.Where(focus => !needIds.Contains(focus.Id)).ToList())
        {
            string competition = focus.Areas;
            string country = s.Competitions.FirstOrDefault(pair => pair.Value.Contains(competition)).Key;
            var two = s.Scouts.OrderByDescending(scout => scout.Of(country)).ThenBy(scout => s.OpenScoutLoad.GetValueOrDefault(scout.Name)).Take(2).ToList();
            if (country == null || two.Count < 2) continue;
            if (!await Ctx.Load() || Ctx.SaveKey != save || Ctx.CurrentGameDay != day) return;
            // the new one first, the old completed only once the new one is listed: a failed creation lost four leagues
            var row = new PlanRow { Country = country, Competition = competition, Why = "重要リーグ（2人担当）", OwnNameOnly = true,
                Scout = two[0].Name, Second = two[1].Name, Force = true };
            var result = await CreateAll(new List<PlanRow> { row }, MarketTemplate(), save, day, progress);
            if (result.Confirmed && result.Messages.Count > 0 && result.Messages.All(text => !text.Contains("止めた")))
            {
                await Game.Rpc(new { op = "event", id = "00000035", target = "human.ScoutingInfo", data = (int)focus.Id }, new { op = "wait", ms = 600 });
                progress($"{focus.Name ?? competition}：2人担当のフォーカスを作ったので古い方を完了にした");
                made++;
                progress($"{competition}：{two[0].Name}・{two[1].Name}の2人担当で作り直した");
            }
            else
            {
                progress($"{competition}：2人担当で作れなかったので、今のフォーカスのまま");
            }
        }
        if (made > 0) await FocusRebuild.Balance(await Read(), progress);
    }

    static async Task<(List<string> Messages, bool Confirmed)> CreateAll(List<PlanRow> plan, Template t,
        string save, DateTime day, Action<string> progress)
    {
        var res = new List<string>();
        bool confirmed = true;
        // the open focuses read once, and the new ones looked for once all are made (one read and up to ten seconds of
        // waiting a focus before)
        var before = (await FocusRebuild.ReadOpen()).Select(o => o.Id).ToHashSet();
        var made = new List<PlanRow>();
        foreach (var r in plan.Where(x => !x.Skip))
        {
            // (HasReachedRecruitmentFocusCapacity is not a limit: the user makes focuses past it)
            // FM's own word that the staff cannot take more: past it, focuses are reported to run late
            // FM's 「スタッフ不足」 is a warning that results come later, not a limit: the plan's count (the scouts × the
            // focuses one carries) decides
            string name = r.FocusName ?? r.Competition;
            var areas = r.Parts?.Select(part => part.Competition).ToArray() ?? new[] { r.Competition };
            progress($"{name} のフォーカスを作成中…");
            if (!await Ctx.Load() || Ctx.SaveKey != save || Ctx.CurrentGameDay != day)
                return (res, false);
            var result = await Game.CreateFocus(new
            {
                posi = t.posi, anyPosition = t.anyPosition, minAge = t.minAge, maxAge = t.maxAge, ability = t.ability, potential = t.potential, priority = t.priority,
                areas, includeScouted = true, // 「他の採用フォーカスで見つけた結果を含む」
                name, areaCountries = r.Parts?.Select(part => part.Country).ToArray(),
                scouts = r.Scout == null ? null : r.Second == null ? new[] { r.Scout } : new[] { r.Scout, r.Second },
            });
            if (result?.Contains("create ok", StringComparison.Ordinal) == true) made.Add(r);
            else confirmed = false;
            res.Add($"{name}：{result}");
            progress(res[^1]);
        }
        // FM lists a new focus a few seconds late (seen): unrecorded, the app's own focus would count as the
        // manager's from then on
        for (int attempt = 0; attempt < 6 && made.Count > 0; attempt++)
        {
            if (attempt > 0) await Task.Delay(1000);
            if (!await Ctx.Load() || Ctx.SaveKey != save || Ctx.CurrentGameDay != day) return (res, false);
            var added = (await FocusRebuild.ReadOpen()).Where(o => !before.Contains(o.Id)).ToList();
            foreach (var r in made.ToList())
            {
                var mine = added.Where(o => (r.Parts != null || o.Areas == r.Competition) && o.Name == Trim25(r.FocusName ?? r.Competition)).ToList();
                if (mine.Count != 1) continue;
                if (!Settings.Current.Managed.Contains(mine[0].Id)) Settings.Current.Managed.Add(mine[0].Id);
                made.Remove(r);
            }
        }
        confirmed &= made.Count == 0 && Settings.TrySave();
        return (res, confirmed);
    }
}

// Tidying up: the open focuses are completed and the plan is made again in as many focuses as the game allows,
// several competitions to a focus when needed (grouped by the scout who knows them, the rest shared out).
internal static class FocusRebuild
{
    internal const string FocusList = "human.ScoutingInfo.RecruitmentFocusesList";

    // the important league focuses the last Balance found with room for one scout only (made again with two)
    internal static List<Open> Narrow = new();

    internal sealed class Open { public long Id; public int Index, Priority = -1; public string Areas, Name, Status, Scouts; }

    internal static async Task<List<Open>> ReadOpen(bool includeStatus = false, bool includeScouts = false, bool requireComplete = false)
    {
        var res = new List<Open>();
        var (lr, _) = await Game.Rpc(new { op = "len", path = FocusList });
        int n = lr.FirstOrDefault() is double d ? (int)d : 0;
        // every focus in one request, 25 a request (one request a focus before; read three times for each focus created).
        // The name binds only with the context variable Team beside the focus.
        var fields = new List<string> { "UniqueId", "IsFocusComplete", "RecruitmentFocusAreasListString", "Name" };
        if (includeStatus) fields.Add("FocusStatusString");
        if (includeScouts) fields.AddRange(new[] { "RecruitmentFocusScoutsListString", "Priority" });
        if (requireComplete && (lr.FirstOrDefault() is not double || n < 0 || n > 512)) return null;
        int count = requireComplete ? n : Math.Min(n, Scouting.FocusListCap);
        string run = $"djpq.open{Environment.TickCount64}";
        var values = new Dictionary<string, object>();
        for (int start = 0; start < count; start += 25)
        {
            var part = Enumerable.Range(start, Math.Min(25, count - start)).ToList();
            var vars = part.SelectMany(i => new List<Game.Var> { new() { name = $"{run}x{i}.Team", from = "human.Club.MainTeam" },
                new() { name = $"{run}x{i}.f", from = FocusList, index = i } }).ToList();
            foreach (var (key, value) in await Game.Probe(part.SelectMany(i => fields.Select(field => $"{run}x{i}.f.{field}")), vars))
                values[key] = value;
        }
        for (int i = 0; i < count; i++)
        {
            string focus = $"{run}x{i}.f";
            object Get(string field) => values.GetValueOrDefault(focus + "." + field);
            if (requireComplete && (Get("IsFocusComplete") is not bool || Get("UniqueId") is not double
                || (Get("IsFocusComplete") is false && Get("Name") is not string))) return null;
            if (Get("IsFocusComplete") is true || Get("UniqueId") is not double id) continue;
            res.Add(new Open
            {
                Id = (long)id, Index = i, Areas = Get("RecruitmentFocusAreasListString") as string,
                Name = Get("Name") as string,
                Status = Get("FocusStatusString") as string,
                Scouts = Get("RecruitmentFocusScoutsListString") as string, Priority = Get("Priority") is double priority ? (int)priority : -1,
            });
        }
        return res;
    }

    internal sealed class Group { public List<string> Competitions = new(); public List<string> Scouts = new(); public List<string> Countries = new(); public long? Replace; }

    // rows to at most `slots` focuses
    internal static List<Group> Pack(List<Scouting.PlanRow> rows, int slots)
    {
        var groups = new List<Group>();
        foreach (var g in rows.Where(r => r.Scout != null).GroupBy(r => r.Scout))
            groups.Add(new Group { Competitions = Names(g).ToList(), Countries = g.Select(r => r.Country).ToList(), Scouts = new() { g.Key } });
        var rest = rows.Where(r => r.Scout == null).ToList();
        int free = Math.Max(1, slots - groups.Count);
        if (rest.Count > 0)
            for (int k = 0; k < free; k++)
            {
                var part = rest.Where((r, i) => i % free == k).ToList();
                if (part.Count > 0) groups.Add(new Group { Competitions = Names(part).ToList(), Countries = part.Select(r => r.Country).ToList() });
            }
        // too many: merge the two smallest until they fit
        while (groups.Count > slots && groups.Count > 1)
        {
            var o = groups.OrderBy(g => g.Competitions.Count).Take(2).ToList();
            o[0].Competitions.AddRange(o[1].Competitions); o[0].Countries.AddRange(o[1].Countries); o[0].Scouts.AddRange(o[1].Scouts);
            groups.Remove(o[1]);
        }
        return groups;
    }

    static IEnumerable<string> Names(IEnumerable<Scouting.PlanRow> rows)
        => rows.SelectMany(r => r.Parts?.Select(part => part.Competition) ?? new[] { r.Competition }).Distinct();

    const int PadAreas = 10, PadScouts = 3; // room kept in a new focus so it can be retargeted in memory later

    internal static async Task<List<string>> Run(Action<string> progress)
    {
        var log = new List<string>();
        void Say(string x) { log.Add(x); progress(x); }
        var s = await Scouting.Read();
        // the focuses with a condition are not part of the area plan: left as they are
        var needIds = Ctx.SaveKey is string save ? Settings.Current.NeedFocusIds(save).Values.ToHashSet() : new HashSet<long>();
        var open = (await ReadOpen()).Where(o => !FocusConditions.IsOurs(o.Name)
            && !needIds.Contains(o.Id) && !Scouting.IsNeedFocusName(o.Name)).ToList();
        int slots = s.FocusCapacityReached ? open.Count : Math.Max(open.Count, 7);
        s.OpenFocusAreas.Clear(); // the plan without counting the open focuses as coverage: they are retargeted
        // a country named in place of its leagues has no competition id to retarget: left to the daily check
        var rows = Scouting.Plan(s).Where(r => !r.Skip && (r.Parts != null || s.CompIds.ContainsKey(r.Competition))).ToList();
        if (rows.Count == 0) { Say("作るものがない"); return log; }
        var groups = Pack(rows, slots);
        var rules = await FocusRules.Decide();
        if (!rules.Valid) { Say("条件が決まらないので止めた：" + string.Join("／", rules.Why)); return log; }
        var t = rules.Template;
        var scoutIds = await ScoutRefIds();
        Say($"枠{slots}件に{rows.Count}大会を{groups.Count}件でまとめる。条件：{string.Join("／", rules.Why)}");

        // 1. the open focuses are rewritten in place (memory): areas, scouts, conditions
        var todo = new List<Group>();
        for (int i = 0; i < groups.Count; i++)
        {
            var g = groups[i];
            if (i >= open.Count) { todo.Add(g); continue; }
            var copies = FocusMem.Locate((int)open[i].Id);
            var comps = g.Competitions.Select(c => s.CompIds.GetValueOrDefault(c)).ToList();
            string ra = copies.Count == 0 ? "見つからない" : comps.Any(x => x == 0) ? "大会番号がない" : FocusMem.SetAreas(copies, comps);
            if (ra != "ok") { Say($"書き換えできず（{ra}）：{open[i].Areas} → 作り直す"); g.Replace = open[i].Id; todo.Add(g); continue; }
            var sc = g.Scouts.Distinct().Select(n => scoutIds.GetValueOrDefault(n)).Where(x => x != 0).ToList();
            var rs = sc.Count > 0 ? FocusMem.SetScouts(copies, sc) : "ok";
            FocusMem.SetConditions(copies, t.minAge, t.maxAge, t.ability, t.potential);
            Say($"書き換え：{open[i].Areas} → {string.Join("、", g.Competitions)}（{(sc.Count > 0 ? string.Join("、", g.Scouts.Distinct()) : "スカウトはそのまま")}{(rs == "ok" ? "" : "、スカウト：" + rs)}）");
        }

        // 2. what did not fit is made through the game, with spare room, then trimmed in memory
        foreach (var g in todo)
        {
            if (g.Replace is long old)
            {
                await Game.Rpc(new { op = "event", id = "00000035", target = "human.ScoutingInfo", data = (int)old }, new { op = "wait", ms = 300 });
                Say($"完了：{old}");
            }
            var before = (await ReadOpen()).Select(o => o.Id).ToHashSet();
            var padAreas = g.Competitions.Concat(Names(rows).Where(c => !g.Competitions.Contains(c))).Take(Math.Max(PadAreas, g.Competitions.Count)).ToArray();
            var padScouts = g.Scouts.Count == 0 ? null : g.Scouts.Distinct().Concat(s.Scouts.Select(x => x.Name).Where(n => !g.Scouts.Contains(n))).Take(PadScouts).ToArray();
            var result = await Game.CreateFocus(new
            {
                posi = t.posi, anyPosition = t.anyPosition, minAge = t.minAge, maxAge = t.maxAge, ability = t.ability, potential = t.potential, priority = t.priority,
                areas = padAreas, scouts = padScouts, includeScouted = true,
            });
            var made = (await ReadOpen()).FirstOrDefault(o => !before.Contains(o.Id));
            if (made == null) { Say($"作成できず：{string.Join("、", g.Competitions)} → {result.Split(" | ")[0]}"); continue; }
            var copies = FocusMem.Locate((int)made.Id);
            var trimA = FocusMem.SetAreas(copies, g.Competitions.Select(c => s.CompIds.GetValueOrDefault(c)).ToList());
            var trimS = padScouts == null ? "ok" : FocusMem.SetScouts(copies, g.Scouts.Distinct().Select(n => scoutIds.GetValueOrDefault(n)).Where(x => x != 0).ToList());
            Say($"作成：{string.Join("、", g.Competitions)}（枠を{padAreas.Length}地域で確保、整える：地域 {trimA}、スカウト {trimS}）");
        }
        return log;
    }

    // The open focuses shared out over every scout by what each knows
    // (five scouts hired later had nothing while others carried five each).
    // The home leagues and the other big five's top divisions get two scouts, the rest one. Every scout takes at most an even share; the focuses whose country few scouts
    // know are placed first, each with whoever knows its country best and still has room, its present scouts when they
    // know it as well. A market focus (no country) fills the room left. FM's own copy is rewritten in memory as the
    // area plan does. Run during focus reviews.
    internal static async Task<List<string>> Balance(Scouting.State s, Action<string> progress)
    {
        var said = new List<string>();
        Narrow = new();
        if (Game.ReadOnly || s.Scouts.Count < 2) return said;
        var open = await ReadOpen(includeScouts: true);
        var names = s.Scouts.Select(scout => scout.Name).ToHashSet();
        var scouts = s.Scouts.ToDictionary(scout => scout.Name);
        var load = s.Scouts.ToDictionary(scout => scout.Name, _ => 0);
        // FM joins the last name with 「および」 (「Peter BraundおよびRob MacKenzie」): read as one name, a focus of two
        // looked like one or none, and more scouts were put on it (「担当スカウト多すぎ」)
        static List<string> Split(string text) => (text ?? "").Split(new[] { "、", ",", "および" },
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
        // a focus's country: that of its first competition (a market focus has none)
        var countryOf = s.Competitions.Where(pair => !Scouting.NotCountries.Contains(pair.Key))
            .SelectMany(pair => pair.Value.Select(competition => (competition, pair.Key)))
            .GroupBy(pair => pair.competition).ToDictionary(group => group.Key, group => group.First().Key);
        List<string> Areas(Open focus) => (focus.Areas ?? "").Split(new[] { "、", ",", "/", "および" },
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
        var items = open.Select(focus =>
        {
            var areas = Areas(focus);
            return (Focus: focus, Now: Split(focus.Scouts).Where(names.Contains).ToList(),
                Country: areas.Select(area => countryOf.GetValueOrDefault(area)).FirstOrDefault(country => country != null),
                // an important league two; a focus over several competitions one for every two of them, three at most
                Want: areas.Count > 1 ? Math.Min(3, (areas.Count + 1) / 2) : areas.Count == 1 && Scouting.Important(s, areas[0]) ? 2 : 1);
        }).Where(item => item.Now.Count > 0).ToList();
        var needs = items.Where(item => Scouting.IsNeedFocusName(item.Focus.Name)).ToList();
        items = items.Except(needs).ToList();
        var save = Ctx.SaveKey;
        var day = Ctx.CurrentGameDay;
        bool CanAdjustNeed(Open focus) => save != null && day != null && Settings.Current.autoFocus
            && Settings.Current.Managed.Contains(focus.Id) && Scouting.NeedFocusPosi(focus.Name) > 0
            && Settings.Current.NeedFocusIds(save).TryGetValue(Scouting.NeedFocusPosi(focus.Name), out var known) && known == focus.Id;
        var toAdjust = needs.Where(x => x.Focus.Priority is 0 or 1 && x.Now.Count != Scouting.NeedScoutCount(x.Focus.Priority) && x.Now.Count == Split(x.Focus.Scouts).Count
            && CanAdjustNeed(x.Focus)).ToList();
        if (items.Count == 0 && toAdjust.Count == 0) return said;
        // every focus found in memory first, in one pass off the window's thread (one search a focus froze
        // the window for minutes, 「おちた」, and missed 15 of 23). A focus not found keeps its scouts and its load;
        // one with room for a single scout gets one.
        var ids = await ScoutRefIds();
        var expected = items.Concat(toAdjust).ToDictionary(item => (int)item.Focus.Id,
            item => item.Now.Select(name => ids.GetValueOrDefault(name)).Where(id => id != 0).ToHashSet());
        var located = await Task.Run(() => FocusMem.LocateAll(expected));
        if (toAdjust.Count > 0)
        {
            if (!await Ctx.Load() || Ctx.SaveKey != save || Ctx.CurrentGameDay != day) return said;
            foreach (var item in toAdjust)
            {
                var focus = item.Focus;
                int key = (int)focus.Id;
                if (!CanAdjustNeed(focus) || expected[key].Count != item.Now.Count) continue;
                int required = Scouting.NeedScoutCount(focus.Priority);
                var chosen = item.Now.Concat(s.Scouts.OrderBy(x => s.OpenScoutLoad.GetValueOrDefault(x.Name))
                    .ThenByDescending(x => x.Of(s.Nation)).Select(x => x.Name))
                    .Where(n => ids.GetValueOrDefault(n) > 0).Distinct().Take(required).ToArray();
                if (chosen.Length != required) continue;
                var result = FocusMem.SetScouts(located[key], chosen.Select(n => ids[n]).ToArray());
                progress($"{focus.Name} #{key}：担当{required}人 {string.Join("・", chosen)}（{result}）");
            }
            var after = await ReadOpen(includeScouts: true);
            foreach (var item in toAdjust)
            {
                var row = after.FirstOrDefault(x => x.Id == item.Focus.Id && x.Name == item.Focus.Name);
                progress($"{item.Focus.Name}：変更後のFM担当 {row?.Scouts ?? "未確認"}");
                if (row != null)
                {
                    item.Now.Clear();
                    item.Now.AddRange(Split(row.Scouts).Where(names.Contains));
                }
            }
        }
        foreach (var item in needs)
            foreach (var name in item.Now) load[name]++;
        // a focus carrying more scouts than the plan gives it was set so in FM by the manager: left as it is
        // (Quentmeier, Koch-Mujezinovic and Madir chosen together on the focus screen)
        var stay = items.Where(item => located[(int)item.Focus.Id].Count == 0
            || item.Now.Count > item.Want && !Settings.Current.Managed.Contains(item.Focus.Id)).ToList();
        foreach (var item in stay)
            foreach (var name in item.Now) load[name]++;
        if (stay.Count > 0)
            progress($"スカウト担当：FMのメモリで見つからない、または監督が複数人にしたフォーカス{stay.Count}件はそのまま（{string.Join("、", stay.Select(item => item.Focus.Name ?? item.Focus.Areas))}）");
        items = items.Except(stay).Select(item => item with
        {
            Want = Math.Min(item.Want, located[(int)item.Focus.Id].Min(copy => copy.ScoutCap)),
        }).ToList();
        var narrow = items.Where(item => item.Want == 1 && Scouting.Important(s, item.Focus.Areas)).Select(item => item.Focus).ToList();
        Narrow = narrow.Where(focus => Settings.Current.Managed.Contains(focus.Id)).ToList();
        if (narrow.Count > 0) progress($"スカウト担当：2人に増やす席がないフォーカス（{string.Join("、", narrow.Select(focus => focus.Name ?? focus.Areas))}）。2人担当で作り直す");

        int total = load.Values.Sum() + items.Sum(item => item.Want);
        int cap = (total + s.Scouts.Count - 1) / s.Scouts.Count;
        var plan = new Dictionary<long, List<string>>();
        int Knowers(string country) => s.Scouts.Count(scout => scout.Of(country) >= Settings.Current.minKnowledge);
        // the scarcest knowledge first: a country only one scout knows is given to him before others fill his room;
        // a country nobody knows, and then the market focuses, take what is left
        foreach (var item in items.OrderBy(item => item.Country == null ? 2 : Knowers(item.Country) > 0 ? 0 : 1)
                     .ThenBy(item => item.Country == null ? 0 : Knowers(item.Country))
                     .ThenByDescending(item => item.Want))
        {
            var chosen = new List<string>();
            for (int k = 0; k < item.Want; k++)
            {
                var to = s.Scouts.Where(scout => load[scout.Name] < cap && !chosen.Contains(scout.Name))
                    .OrderByDescending(scout => item.Country == null ? 0 : scout.Of(item.Country))
                    .ThenByDescending(scout => item.Now.Contains(scout.Name))
                    .ThenBy(scout => load[scout.Name]).FirstOrDefault();
                if (to == null) break;
                chosen.Add(to.Name);
                load[to.Name]++;
            }
            if (chosen.Count > 0) plan[item.Focus.Id] = chosen;
        }
        // nobody left without a focus: an idle scout joins the focus he knows
        // best that has a free seat, the ones with several competitions first
        foreach (var idle in s.Scouts.Where(scout => load[scout.Name] == 0).ToList())
        {
            var seat = items.Where(item => Areas(item.Focus).Count > 0 && plan.TryGetValue(item.Focus.Id, out var c) && !c.Contains(idle.Name)
                    && c.Count < located[(int)item.Focus.Id].Min(copy => copy.ScoutCap))
                .OrderByDescending(item => item.Country == null ? 0 : idle.Of(item.Country))
                .ThenByDescending(item => Areas(item.Focus).Count)
                .ThenBy(item => plan[item.Focus.Id].Count).FirstOrDefault();
            if (seat.Focus == null) continue;
            plan[seat.Focus.Id].Add(idle.Name);
            load[idle.Name]++;
        }

        int moved = 0, failed = 0;
        foreach (var (focus, now, country, _) in items)
        {
            if (!plan.TryGetValue(focus.Id, out var target) || target.ToHashSet().SetEquals(now)) continue;
            var toIds = target.Select(name => ids.GetValueOrDefault(name)).Where(id => id != 0).ToList();
            var copies = located[(int)focus.Id];
            string result = toIds.Count != target.Count ? "スカウトの番号がない" : FocusMem.SetScouts(copies, toIds);
            string what = $"{focus.Name ?? focus.Areas} {string.Join("・", now)} → {string.Join("・", target)}";
            if (result != "ok")
            {
                failed++;
                progress($"担当の付け替えができない：{what}（{result}）");
                continue;
            }
            moved++;
            said.Add(what);
            string knows = country == null ? "" : "（" + string.Join("、", target.Select(name => $"{name}は{country}の知識 {Knowledge(scouts[name].Of(country))}")) + "）";
            progress($"担当の付け替え：{what}{knows}");
        }
        if (moved + failed > 0)
        {
            var count = s.Scouts.ToDictionary(scout => scout.Name, _ => 0);
            foreach (var name in (await ReadOpen(includeScouts: true)).SelectMany(focus => Split(focus.Scouts)).Where(count.ContainsKey))
                count[name]++;
            progress($"スカウトの担当を割り振り直した：{moved}件" + (failed > 0 ? $"（できなかった {failed}件）" : "") + "。FMでの担当 "
                + string.Join("、", count.OrderByDescending(pair => pair.Value).Select(pair => $"{pair.Key} {pair.Value}件")));
        }
        return said;
    }


    // words, not the percent (画面とログに内部数値を出さない)
    static string Knowledge(double percent) => percent >= 90 ? "十分" : percent >= Settings.Current.minKnowledge ? "あり" : percent > 0 ? "少し" : "なし";

    // scout name → PersonReference id (from the staff scout list)
    static async Task<Dictionary<string, long>> ScoutRefIds()
    {
        var res = new Dictionary<string, long>();
        var (r, _) = await Game.Rpc(new { op = "read", paths = new[] { "human.Club.MainTeam.ScoutAssignments.StaffScoutList" } });
        var refs = ((r.FirstOrDefault() as Dictionary<string, object>)?.GetValueOrDefault("human.Club.MainTeam.ScoutAssignments.StaffScoutList") as List<object>)?.Select(x => x as string).ToList() ?? new();
        for (int i = 0; i < refs.Count; i++)
        {
            var m = System.Text.RegularExpressions.Regex.Match(refs[i] ?? "", @"1685218662:(\d+)");
            if (!m.Success) continue;
            var v = await Game.Probe(new[] { "djpq.sx.Name" }, new List<Game.Var> { new() { name = "djpq.sx", from = "human.Club.MainTeam.ScoutAssignments.StaffScoutList", index = i } });
            if (v.GetValueOrDefault("djpq.sx.Name") is string n) res[n] = long.Parse(m.Groups[1].Value);
        }
        return res;
    }
}
