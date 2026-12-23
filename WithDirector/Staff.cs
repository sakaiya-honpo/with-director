namespace WithDirector;

// The club's scouts and what they know of each country.
// human.Club.MainTeam.ScoutAssignments.StaffScoutList = [Person]; per scout, Person.ScoutingKnowledgeList =
// [{Nnat: Nation, qU8p: percent 0..100, J2r9: label (完全 / 基本的 / 最低限 …)}] — only answers with the variables
// "Team", "Club" and "Human" beside the person (read on a live save).
internal static class Staff
{
    const string List = "human.Club.MainTeam.ScoutAssignments.StaffScoutList";

    internal sealed class Scout
    {
        public string Name;
        public Dictionary<string, double> Knows = new(); // country → percent
        public double Of(string country) => country != null && Knows.TryGetValue(country, out var v) ? v : 0;
        public override string ToString() => $"{Name}（{string.Join("、", Knows.OrderByDescending(k => k.Value).Take(4).Select(k => $"{k.Key}{k.Value:0}%"))}）";
    }

    static object Ctx(string name, string path) => new { op = "var", name, path };
    static readonly Dictionary<string, string> s_nations = new(); // NationReference text → name

    // what the scouts know changes slowly: kept per save for a week, read again sooner when the number of scouts changes
    // (about 4 s at every restart, 40 s once when FM was busy)
    internal sealed record KeptScout(string Name, Dictionary<string, double> Knows);
    const string StateName = "scouts";

    internal static async Task<List<Scout>> ReadScouts()
    {
        var res = new List<Scout>();
        var (lr, _) = await Game.Rpc(new { op = "len", path = List });
        int n = lr.FirstOrDefault() is double d ? (int)d : 0;
        if (n > 0 && RestartState.Get<List<KeptScout>>(StateName, maxDays: 7) is { } kept && kept.Count == Math.Min(n, 25))
            return kept.Select(scout => new Scout { Name = scout.Name, Knows = new(scout.Knows ?? new()) }).ToList();
        for (int i = 0; i < Math.Min(n, 25); i++)
        {
            // one request per scout: the person with its contexts, his knowledge list, then every nation's name
            // several fields under one variable: the plugin's probe (the relay answers only the first of them)
            string prefix = $"djpq.staff{Environment.TickCount64}x{i}";
            string person = prefix + ".Person";
            var v = await Game.Probe(new[] { person + ".Name", person + ".ScoutingKnowledgeList" }, new List<Game.Var>
            {
                new() { name = person, from = List, index = i },
                new() { name = prefix + ".Team", from = "human.Club.MainTeam" },
                new() { name = prefix + ".Club", from = "human.Club" },
                new() { name = prefix + ".Human", from = "human" },
            });
            var s = new Scout { Name = v.GetValueOrDefault(person + ".Name") as string };
            var rows = (v.GetValueOrDefault(person + ".ScoutingKnowledgeList") as List<object>)?.OfType<Dictionary<string, object>>().ToList() ?? new();
            // nation names: one request each (the relay answers a path only once per request), only for what a scout
            // knows well enough to matter, and each nation only once (cached by its reference)
            for (int k = 0; k < Math.Min(rows.Count, 40); k++)
            {
                if (rows[k].GetValueOrDefault("qU8p") is not double pct || pct < Settings.Current.minKnowledge) continue;
                var key = rows[k].GetValueOrDefault("Nnat") as string;
                if (key == null) continue;
                if (!s_nations.TryGetValue(key, out var nation))
                {
                    var (nr, _) = await Game.Rpc(
                        new { op = "var", name = "Person", path = List, index = i },
                        Ctx("Team", "human.Club.MainTeam"), Ctx("Club", "human.Club"), Ctx("Human", "human"),
                        new { op = "var", name = "n", path = "@Person.ScoutingKnowledgeList", field = new object[] { k, "Nnat" } },
                        new { op = "read", paths = new[] { "@n.Name" } });
                    nation = (nr.LastOrDefault() as Dictionary<string, object>)?.GetValueOrDefault("@n.Name") as string;
                    if (nation != null) s_nations[key] = nation;
                }
                if (nation != null) s.Knows[nation] = pct;
            }
            if (s.Name != null) res.Add(s);
        }
        if (res.Count == Math.Min(n, 25) && res.Count > 0) RestartState.Put(StateName, res.Select(scout => new KeptScout(scout.Name, scout.Knows)).ToList());
        return res;
    }

    // The scout who knows a country best (at least `min` percent), or null.
    internal static Scout BestFor(List<Scout> scouts, string country, double min = 30) =>
        scouts.Where(s => s.Of(country) >= min).OrderByDescending(s => s.Of(country)).FirstOrDefault();
}
