using System.Text.RegularExpressions;

namespace WithDirector;

// Scouting: players turned up by the recruitment focuses or our knowledge → the DoF decides whether
// more scouting is worth it (Verdict.ScoutWorth: need, age policy, the optimistic end of the star ranges, value vs budget)
// → the scouts are asked. The game's grade is never the reason, it only orders the requests. Only players not known
// well enough yet («十分な知識» or better is enough), a few a day, each player once a month at most.
// Paths (names from the plugin's /api/propname): a person's ScoutRecommendationGrade (contexts human + team),
// ShortScoutRecommendation, ScoutRecommendation, IsBeingScouted, TransferValueRange '3q D' = knowledge {AcVl, text}.
// The request: the player menu action PersonScoutPlayersClub (1467054661, key 57717A45) sent with event 0x2C and a record
// built here (see Request; recorded: one send, the confirmation already inside the data).
internal static class ScoutPriority
{
    internal sealed class Entry
    {
        public string Ref, Name, Club, Grade, Short, Knowledge;
        public long Id;
        public int Rank;
        public bool BeingScouted, Go;
        public string Why;
        public Verdict.Candidate Cand;
        public override string ToString() => $"{Name}（{Club}、{Cand?.Age}歳、{Cand?.Position}）推薦{Grade ?? Short ?? "?"}・知識{Knowledge}{(BeingScouted ? "・スカウト中" : "")}"
            + (Why != null ? $"　SD：{(Go ? "続行" : "見送り")}（{Why}）" : "");
    }

    // "A+" 12 … "A" 11, "A-" 10, "B+" 9 … "E-" 0; text without a letter grade → -1
    internal static int GradeRank(string g)
    {
        var m = Regex.Match(g ?? "", @"(?<![A-Za-z])([A-E])([+\-]?)(?![A-Za-z])");
        if (!m.Success) return -1;
        int b = (4 - (m.Groups[1].Value[0] - 'A')) * 3 + 1;
        return b + (m.Groups[2].Value == "+" ? 1 : m.Groups[2].Value == "-" ? -1 : 0);
    }

    // the short recommendation text → the grade number FM gives with it (非常に良い = 8 seen beside each other on
    // Rıdvan Yılmaz, Hamburg); the order of the texts is FM's own
    static readonly Dictionary<string, int> ShortRank = new()
    {
        ["最優先"] = 12, ["非常に優秀"] = 11, ["とても優秀"] = 10, ["優秀"] = 9, ["非常に良い"] = 8,
    };

    static bool KnownEnough(string text) => text != null && (text.Contains("十分") || text.Contains("豊富"));

    // The players of a list path (e.g. the scouting centre), with what the scouts say about them.
    internal static async Task<List<Entry>> Read(string listPath, int max)
    {
        var res = new List<Entry>();
        var (lr, _) = await Game.Rpc(new { op = "len", path = listPath });
        int n = lr.FirstOrDefault() is double d ? (int)d : 0;
        for (int j = 0; j < Math.Min(n, max); j++)
        {
            var p = $"djpq.sp{Environment.TickCount64 % 100000}x{j}";
            var vars = new List<Game.Var>
            {
                new() { name = p + ".x", from = listPath, index = j },
                new() { name = p + ".team", from = "human.Club.MainTeam" },
                new() { name = p + ".human", from = "human" },
                new() { name = p + ".Team", from = "human.Club.MainTeam" },
            };
            var x = p + ".x.";
            // ScoutRecommendationGrade takes FM 6–8 s per player (40 players a day = minutes, Hamburg): the short
            // text answers at once and carries the same order; the number is read only for a text not in the table
            var r = await Game.ProbePlayer(new[] { x + "Name", x + "Club.Name", x + "ShortScoutRecommendation", x + "TransferValueRange", x + "IsBeingScouted" }, vars, 6, p + ".x");
            if (r.GetValueOrDefault(x + "Name") is not string name) continue;
            var kn = (r.GetValueOrDefault(x + "TransferValueRange") as Dictionary<string, object>)?.GetValueOrDefault("3q D") as Dictionary<string, object>;
            var refText = r.GetValueOrDefault(p + ".x") as string;
            var e = new Entry
            {
                Ref = refText == null ? null : Regex.Match(refText, @"\[(.*)\]").Groups[1].Value,
                Id = Planner.Id(refText), Name = name, Club = r.GetValueOrDefault(x + "Club.Name") as string,
                Short = r.GetValueOrDefault(x + "ShortScoutRecommendation") as string,
                Knowledge = kn?.GetValueOrDefault("text") as string,
                BeingScouted = r.GetValueOrDefault(x + "IsBeingScouted") is true,
            };
            // the grade comes as a number (4, 7, 10 …, higher = better); a letter grade text as a fallback
            if (e.Short != null && ShortRank.TryGetValue(e.Short, out int known)) e.Rank = known;
            else
            {
                var g = await Game.Probe(new[] { x + "ScoutRecommendationGrade" }, vars, 10);
                e.Grade = Game.Flat(g.GetValueOrDefault(x + "ScoutRecommendationGrade"));
                e.Rank = double.TryParse(e.Grade, out var gn) ? (int)gn : Math.Max(GradeRank(e.Grade), GradeRank(e.Short));
            }
            // what the scouts have so far (position, age, star ranges, value) and the DoF's call on more scouting
            e.Cand = await Verdict.ReadPlayer(new List<Game.Var>
            {
                new() { name = "djpq.Team", from = "human.Club.MainTeam" },
                new() { name = "djpq.Player", from = listPath, index = j },
            }, "スカウト判断", Ctx.CurrentClubName);
            if (e.Cand == null) continue; // our own player
            if (!KnownEnough(e.Knowledge)) (e.Go, e.Why) = Verdict.ScoutWorth(e.Cand, e.Rank);
            res.Add(e);
        }
        return res;
    }

    // Asks the scouts to watch one player: event 0x2C to the action PersonScoutPlayersClub with a record built like the
    // menu's (verified on Ronald: IsBeingScouted false → true). The action's own data (itms) does not answer
    // outside the menu, so the record is made here; the scouts' own lists (lisC/lisS) are left out and the game picks.
    static readonly Regex Num = new(@"1685218662:(-?\d+)"), CtxRx = new(@"1198877028:(-?\d+)");
    internal static async Task<bool> Request(Entry e)
    {
        var (hr, _) = await Game.Rpc(new { op = "read", paths = new[] { "human", "human.Club", "human.Club.MainTeam" } });
        var h = hr.FirstOrDefault() as Dictionary<string, object> ?? new();
        string Id(string k) => Num.Match(h.GetValueOrDefault(k) as string ?? "") is { Success: true } m ? m.Groups[1].Value : null;
        string human = Id("human"), club = Id("human.Club"), team = Id("human.Club.MainTeam");
        var ctx = CtxRx.Match(e.Ref ?? "") is { Success: true } cm ? cm.Groups[1].Value : null;
        if (new[] { human, club, team, ctx }.Any(x => x == null) || e.Id == 0) return false;
        object R(long v) => new { newrecord = new Dictionary<string, object> { ["dref"] = v } };
        object L(long v) => new { list = new { @base = new { @ref = "human.Club.MainTeam.StaffScoutList" }, items = new[] { R(v) } } };
        var data = new { newrecord = new Dictionary<string, object>
        {
            ["Tcon"] = R(long.Parse(club)), ["dreL"] = L(e.Id), ["ptSc"] = L(e.Id), ["piFA"] = true, ["ctxt"] = R(long.Parse(team)),
            ["CnSH"] = false, ["AlSC"] = 0, ["CnAc"] = 0, ["NoSc"] = false, ["NPSc"] = false, ["Hhum"] = R(long.Parse(human)),
            ["dfma"] = 100, ["AsDU"] = 100, ["wrCo"] = true,
        } };
        var (r, _) = await Game.Rpc(
            new { op = "var", name = "a", refText = $"825307168:1,1198877028:{ctx},1633904996:1467054661" },
            new { op = "event", id = "0000002C", target = "@a", data },
            new { op = "wait", ms = 1500 },
            new { op = "var", name = "q", refText = e.Ref },
            new { op = "read", timeout = 5, paths = new[] { "@q.IsBeingScouted" } });
        return (r.LastOrDefault() as Dictionary<string, object>)?.GetValueOrDefault("@q.IsBeingScouted") is true;
    }

    static (string Save, DateTime Day) s_lastRun;

    // Monthly individual scout requests.
    internal static async Task<string> Daily()
    {
        if (!Settings.Current.autoScoutRequest || Ctx.SaveKey == null) return null;
        var today = Ctx.CurrentGameDay ?? DateTime.Today;
        if (s_lastRun.Save != Ctx.SaveKey && Settings.Current.scoutPriorityDayBySave.GetValueOrDefault(Ctx.SaveKey) is string kept
            && DateTime.TryParse(kept, out var keptDay)) s_lastRun = (Ctx.SaveKey, keptDay);
        if (s_lastRun.Save == Ctx.SaveKey && today >= s_lastRun.Day && WindowPlan.SameMonth(s_lastRun.Day, today)) return null;
        s_lastRun = (Ctx.SaveKey, today);
        Settings.Current.scoutPriorityDayBySave[Ctx.SaveKey] = today.ToString("yyyy-MM-dd");
        Settings.Save();
        var all = await Read(Transfers.CentreList, 40);
        var asked = Settings.Current.scoutRequestedBySave.TryGetValue(Ctx.SaveKey, out var a) ? a : Settings.Current.scoutRequestedBySave[Ctx.SaveKey] = new();
        bool Recently(long id) => asked.TryGetValue(id.ToString(), out var day) && DateTime.TryParse(day, out var dd) && (today - dd).TotalDays < 30;
        var want = all.Where(e => e.Go && !e.BeingScouted && e.Ref != null && !Recently(e.Id))
                      .OrderByDescending(e => e.Rank + (e.Cand == null ? 0 : Verdict.PriorityPoints(e.Cand, SdJudgement.Current) + Verdict.TendencyPoints(e.Cand, SdJudgement.Current)))
                      .ThenByDescending(e => e.Cand?.CaHi ?? 0).Take(Settings.Current.scoutRequestsPerDay).ToList();
        var done = new List<string>();
        foreach (var e in want)
        {
            bool ok = await Request(e);
            if (ok) asked[e.Id.ToString()] = today.ToString("yyyy-MM-dd");
            done.Add((ok ? "スカウトを依頼：" : "スカウト依頼に失敗：") + e);
        }
        if (done.Count > 0) Settings.Save();
        return done.Count == 0 ? null : string.Join(" / ", done);
    }
}
