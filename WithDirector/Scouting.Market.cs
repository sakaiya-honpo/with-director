using System.Text.RegularExpressions;

namespace WithDirector;

// Which leagues are worth scouting from this club: not the big leagues by name but the ones whose
// players we can sign and who are good enough, as many as our scouts can cover.
// · our level: our league's reputation and where our club stands in it
// · reachable: a league not above our level (a player rarely moves to a smaller club)
// · good enough: not far below our level, the line lower for a DoF who trusts potential
// · market size: how close the league's reputation is to our level
// Only the leagues are read (and our own league's clubs): every club of the world was too many.
// The words go to the log, not the numbers (no hidden numbers on screen or in the log).
internal static partial class Scouting
{
    internal sealed class League
    {
        public string Country, Name; public int Div; public double Rep;
        public List<double> Clubs = new(); // read for our own league only
        public bool Kept; public double Score; public string Why;
    }

    internal sealed class MarketView
    {
        public double OwnRep;
        public Dictionary<string, League> Leagues = new();
        public HashSet<string> Important = new();
    }

    static (string Save, string Month, MarketView View) s_market;

    static double Median(IEnumerable<double> values)
    {
        var list = values.OrderBy(x => x).ToList();
        return list.Count == 0 ? 0 : list.Count % 2 == 1 ? list[list.Count / 2] : (list[list.Count / 2 - 1] + list[list.Count / 2]) / 2;
    }

    // read once a month a save (the leagues' clubs hardly move); null when FM does not answer, and the plan keeps its old order
    internal static async Task<MarketView> Market(State s, Action<string> progress = null)
    {
        if (Ctx.SaveKey is not string save || Ctx.CurrentGameDay is not DateTime day) return null;
        string month = $"{day:yyyy-MM}";
        if (s_market.Save == save && s_market.Month == month && s_market.View != null) return s_market.View;
        try
        {
            var (ownRead, _) = await Game.Rpc(new { op = "read", timeout = 10, depth = 1, paths = new[] { "human.Club.Reputation", "human.Club.MainTeam.Division" } });
            var ov = ownRead.FirstOrDefault() as Dictionary<string, object> ?? new();
            if (ov.GetValueOrDefault("human.Club.Reputation") is not double ownRep || ownRep <= 0
                || Regex.Match(ov.GetValueOrDefault("human.Club.MainTeam.Division") as string ?? "", @"1198877028:(\d+)") is not { Success: true } cm)
                return null;
            string ctx = cm.Groups[1].Value;
            var view = new MarketView { OwnRep = ownRep };
            var leagues = new List<League>();
            foreach (var (country, comps) in s.Competitions.Where(kv => !NotCountries.Contains(kv.Key)))
            {
                var names = comps.Where(c => !NotALeague.IsMatch(c) && s.CompIds.ContainsKey(c)).ToList();
                foreach (var (name, div) in names.Take(country == s.Nation ? names.Count : 2).Select((n, i) => (n, i)))
                    leagues.Add(new League { Country = country, Name = name, Div = div });
            }
            // the leagues' reputation, 30 a request; the clubs only of our own league, for where we stand in it
            // (about 1,500 clubs read a month were too many)
            List<string> ownTeams = new();
            for (int start = 0; start < leagues.Count; start += 30)
            {
                var part = leagues.Skip(start).Take(30).ToList();
                var ops = new List<object>();
                var paths = new List<string>();
                for (int i = 0; i < part.Count; i++)
                {
                    ops.Add(new { op = "var", name = $"djpm.c{i}", refText = $"825307168:28,1198877028:{ctx},1685218662:{s.CompIds[part[i].Name]}" });
                    paths.Add($"@djpm.c{i}.Reputation");
                    if (part[i].Name == s.Division) paths.Add($"@djpm.c{i}.TeamList");
                }
                ops.Add(new { op = "read", timeout = 20, depth = 1, paths });
                var (r, _) = await Game.Rpc(ops.ToArray());
                var v = r.LastOrDefault() as Dictionary<string, object> ?? new();
                for (int i = 0; i < part.Count; i++)
                {
                    if (v.GetValueOrDefault($"@djpm.c{i}.Reputation") is double rep) part[i].Rep = rep;
                    foreach (var t in (v.GetValueOrDefault($"@djpm.c{i}.TeamList") as List<object>)?.OfType<string>() ?? Enumerable.Empty<string>())
                        if (Regex.Match(t, @"\[(.+)\]") is { Success: true } tm) ownTeams.Add(tm.Groups[1].Value);
                }
            }
            var home = leagues.FirstOrDefault(l => l.Name == s.Division && l.Rep > 0);
            if (home == null) return null;
            if (ownTeams.Count > 0)
            {
                var ops = new List<object>();
                for (int i = 0; i < ownTeams.Count; i++) ops.Add(new { op = "var", name = $"djpm.t{i}", refText = ownTeams[i] });
                ops.Add(new { op = "read", timeout = 20, paths = Enumerable.Range(0, ownTeams.Count).Select(i => $"@djpm.t{i}.Club.Reputation").ToArray() });
                var (r, _) = await Game.Rpc(ops.ToArray());
                var v = r.LastOrDefault() as Dictionary<string, object> ?? new();
                for (int i = 0; i < ownTeams.Count; i++)
                    if (v.GetValueOrDefault($"@djpm.t{i}.Club.Reputation") is double rep && rep > 0) home.Clubs.Add(rep);
            }

            // Our level: our league's reputation, moved by where our club stands in it (club reputations alone are too
            // close together across the world: J1's clubs read as big as Belgium's).
            double own = home.Rep + (home.Clubs.Count > 0 ? 20 * (ownRep - Median(home.Clubs)) / 1000 : 0);
            // the good-enough line below ours, lower for a DoF who trusts potential
            double gap = 60 + 60 * (SdJudgement.Current.PotentialTrust - 0.5);
            foreach (var league in leagues)
            {
                view.Leagues[league.Name] = league;
                if (league.Country == s.Nation) { league.Kept = true; league.Score = 1000 - league.Div; league.Why = "自国のリーグ"; continue; }
                if (league.Rep <= 0) { league.Why = "評判を読めない"; continue; }
                if (league.Rep < own - gap) { league.Why = "戦力になる水準に届かない"; continue; }
                // a player rarely moves to a smaller club: a league well above ours is out of reach
                if (league.Rep > own + 5) { league.Why = "格上のリーグで獲得は難しい"; continue; }
                double close = 1 - Math.Min(1, Math.Abs(league.Rep - own) / 40);
                league.Score = 0.5 + close;
                league.Kept = true;
                league.Why = close >= 0.6 ? "獲得できる範囲、市場の規模が近い" : "獲得できる範囲";
            }
            // the leagues worth two scouts: the home country's top two, and a third of the scouts' count from the rest
            int strong = Math.Max(1, s.Scouts.Count / 3);
            foreach (var league in leagues.Where(l => l.Kept && l.Country != s.Nation).OrderByDescending(l => l.Score).Take(strong))
                view.Important.Add(league.Name);
            s_market = (save, month, view);
            progress?.Invoke($"リーグの見立て：{leagues.Count(l => l.Kept)}リーグを獲得先の候補にした（読んだ{leagues.Count}リーグ）。2人で見る重要リーグ："
                + string.Join("、", leagues.Where(l => l.Country == s.Nation && l.Div < 2).Select(l => l.Name).Concat(view.Important)));
            return view;
        }
        catch (Exception error)
        {
            progress?.Invoke("リーグの見立てを読めない：" + error.Message);
            return null;
        }
    }

    // the league focuses our scouts can carry beside the other ones (cups, youth, condition, need and the manager's)
    static int LeagueSlots(State s)
        => Math.Max(0, s.Scouts.Count * Settings.Current.leagueFocusesPerScout
            - (3 + NeedTargets(SquadEval.Needs).Count + s.UserFocuses));

    // the plan's league rows from the market view: home first, then the best prospects, as many as the scouts carry;
    // a country FM lets name only as a country comes after the leagues. The rest stay in the plan's log with the reason.
    static List<PlanRow> MarketRows(State s, Func<string, int> rank)
    {
        var rows = new List<PlanRow>();
        foreach (var l in s.Market.Leagues.Values.Where(l => l.Kept).OrderByDescending(l => l.Country == s.Nation).ThenBy(l => l.Country == s.Nation ? l.Div : 0)
                     .ThenByDescending(l => l.Score))
            rows.Add(new PlanRow { Country = l.Country, Competition = l.Name, Div = l.Div,
                Why = l.Country == s.Nation ? $"自国の{l.Div + 1}部" : $"その国の{l.Div + 1}部：{l.Why}" });
        foreach (string country in CountryOrder.Where(s.Countries.Contains).Where(country => !s.Market.Leagues.Values.Any(l => l.Country == country)))
            rows.Add(new PlanRow { Country = country, Competition = country, Div = 0, Why = "その国（リーグを大会で選べないため国で）" });
        int slots = LeagueSlots(s);
        int taken = 0;
        foreach (var row in rows)
        {
            if (row.Why.StartsWith("自国")) { taken++; continue; }
            if (++taken > slots) { row.Skip = true; row.SkipWhy = "スカウトの人数に対して優先度が低い"; }
        }
        rows.AddRange(s.Market.Leagues.Values.Where(l => !l.Kept).OrderBy(l => rank(l.Country)).ThenBy(l => l.Div)
            .Select(l => new PlanRow { Country = l.Country, Competition = l.Name, Div = l.Div, Why = $"その国の{l.Div + 1}部", Skip = true, SkipWhy = l.Why }));
        return rows;
    }
}
