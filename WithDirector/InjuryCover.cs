using System.Text.RegularExpressions;

namespace WithDirector;

// 長期離脱の緊急補強 (roadmap 4-4): every game day the squad's injuries as FM shows them (CurrentInjury: the
// injury's name inDe, the expected return takg 「4 - 7 か月間」). When a long absence leaves a position short, the SD
// chooses how to cover it: a youth player up, a loanee back, a loan in or a free player. Those moves are the manager's
// to carry out in FM; the position joins the acquisition list's needs, but no paid offer is made for it.
internal static class InjuryCover
{
    internal const string Promote = "昇格", Recall = "呼び戻し", LoanIn = "レンタル", Free = "フリー", Search = "候補探し",
        Squad = "現有戦力で対応";
    const string LogKind = "長期離脱";
    const int LongDays = 90; // three months and more is a long absence

    internal sealed record Injury(long Id, string Name, string Group, string Detail, string Estimate, int Days,
        string Course, string Reason);

    static (string Save, string Session, DateTime Day, List<Injury> Rows) s_last;
    // every injured player's expected days out, as read today
    static (string Save, string Session, DateTime Day, Dictionary<long, int> Days) s_out;

    // out for a short while only (under three months), as read today: still the starter he is
    // (Simons, a regular, out a few days and the AM place read as empty)
    internal static bool ReadToday
        => (s_out.Save, s_out.Session, (DateTime?)s_out.Day) == (Ctx.SaveKey, Ctx.SaveSession, Ctx.CurrentGameDay) && s_out.Days != null;

    internal static bool ShortInjury(long id)
        => (s_out.Save, s_out.Session) == (Ctx.SaveKey, Ctx.SaveSession) && Ctx.CurrentGameDay is DateTime today
            && (today - s_out.Day).TotalDays is >= 0 and < 8 // the day's needs are first read before the day's injuries
            && s_out.Days != null && s_out.Days.TryGetValue(id, out int days) && days < LongDays;

    internal static IReadOnlyList<Injury> Last
        => (s_last.Save, s_last.Session) == (Ctx.SaveKey, Ctx.SaveSession) && Ctx.CurrentGameDay is DateTime today
            && s_last.Rows != null && (today - s_last.Day).TotalDays is >= 0 and < 8 ? s_last.Rows : Array.Empty<Injury>();

    // the positions the acquisition list should also look at
    internal static IEnumerable<(string Group, string Text)> CoverNeeds()
        => Last.Where(injury => injury.Course is LoanIn or Free or Search).GroupBy(injury => injury.Group)
            .Select(group => (group.Key, $"{group.Key}：{string.Join("、", group.Select(injury => $"{injury.Name}が{injury.Estimate}の離脱"))}"));

    // 「4 - 8 日」「3 - 4 週間」「4 - 7 か月間」「3 週間 - 2 か月間」 → days (shortest, longest)
    internal static (int Shortest, int Longest)? ParseDays(string text)
    {
        text = Regex.Replace(text ?? "", @"\p{Cf}", ""); // FM's strings may carry zero-width characters
        var found = Regex.Matches(text, @"(\d+)\s*(日|週間|週|か月|カ月|ヶ月|ケ月|年)?").Take(2)
            .Select(match => (Number: int.Parse(match.Groups[1].Value), Unit: match.Groups[2].Value)).ToList();
        if (found.Count == 0) return null;
        static int Factor(string unit) => unit switch { "日" => 1, "週" or "週間" => 7, "年" => 365, "" => 0, _ => 30 };
        int last = Factor(found[^1].Unit);
        if (last == 0) return null;
        int first = Factor(found[0].Unit) is int own && own > 0 ? own : last;
        return (found[0].Number * first, found[^1].Number * last);
    }

    static string Group(string group) => Transfers.NormalizeOfferGroup(group);

    static (string Course, string Detail) Choose(SquadEval.Player injured, string group, IReadOnlySet<long> absent)
    {
        var youth = YouthEval.Fresh ? YouthEval.Last.Where(player => player.Class == YouthEval.Promote
                && Transfers.OfferGroup(player.Position) == group && !Departures.Gone(player.Id))
            .OrderByDescending(player => player.Level).FirstOrDefault() : null;
        if (youth != null) return (Promote, $"{youth.Name}（{youth.Team}、{youth.Age}歳）はトップチームで使える");
        var loanee = SquadEval.Last.Where(player => !absent.Contains(player.Id) && Group(player.Group) == group
                && LoanReview.Recallable(player.Id) && player.Level >= injured.Level - 2)
            .OrderByDescending(player => player.Level).FirstOrDefault();
        if (loanee != null) return (Recall, $"貸出中の{loanee.Name}を呼び戻せる");
        var loan = LoanBids.Candidates(Transfers.CachedCandidates(), group).FirstOrDefault();
        var free = Transfers.CachedCandidates().Where(target => Transfers.OfferGroup(target.Player.Position) == group
            && Verdict.FreeCover(target.Player)).OrderByDescending(target => Verdict.LoanRank(target.Player)).FirstOrDefault();
        // a frugal director looks at a free player before paying a loan's wage share
        var sd = SdJudgement.Current;
        bool freeFirst = sd is { Frugal: >= 0.5, LoanMarket: false } || sd.AvoidLoans && free != null && loan != null
            && Verdict.LoanRank(free.Player) >= Verdict.LoanRank(loan.Player) + sd.LoanPriority;
        var order = freeFirst ? new[] { (Free, free), (LoanIn, loan) } : new[] { (LoanIn, loan), (Free, free) };
        foreach (var (course, target) in order)
            if (target != null)
                return (course, $"{target.Player.Name}（{target.Player.Club}、{target.Player.Age}歳）が"
                    + (course == Free ? "無所属" : target.Player.ListedForLoan ? "期限付移籍リストに掲載" : "所属の余剰（貸出候補）"));
        return (Search, "昇格・呼び戻し・レンタル・フリーの候補が今はない。獲得リストで探す");
    }

    static string CourseAction(string course) => course switch
    {
        Promote => "昇格はFMで行う", Recall => "呼び戻しは自チーム画面から", LoanIn => "週次の移籍計画に載せて打診する",
        Free => "契約はFMで行う", _ => "",
    };

    internal static async Task Daily()
    {
        var scope = Ctx.Scope;
        if (scope.Save is not string save || scope.Day is not DateTime today || !SquadEval.Fresh) return;
        await SquadEval.Reindex();
        if (scope != Ctx.Scope) return;
        var players = SquadEval.Last.Where(player => player.Id > 0 && player.SquadIndex >= 0 && !Departures.Gone(player.Id)
            && !LoanReview.StillOnLoan(player.Id)).ToList();
        var injured = new List<(SquadEval.Player Player, string Detail, string Estimate, int Days)>();
        var unread = new HashSet<long>(); // an unanswered read is not "fit": what was known of him stays
        foreach (var batch in players.Chunk(8))
        {
            string root = $"djpq.injury{Guid.NewGuid():N}";
            var rows = batch.Select(player => (Player: player, Alias: $"{root}.p{player.SquadIndex}")).ToList();
            var data = await Game.ReadRosterFields(rows.Select(row => (row.Alias, Ctx.RosterReference(row.Player.Id))),
                rows.SelectMany(row => new[] { row.Alias, row.Alias + ".IsInjured" }), 3);
            if (scope != Ctx.Scope) return;
            foreach (var (player, alias) in rows)
            {
                if (Planner.Id(data.GetValueOrDefault(alias) as string) != player.Id
                    || data.GetValueOrDefault(alias + ".IsInjured") is not bool hurt) { unread.Add(player.Id); continue; }
                // kept on the player: the needs are judged again below, and on a day without an evaluation every regular
                // still carried yesterday's reading and counted as unavailable (eight positions 「主力0人」)
                player.ObserveInjury(hurt, today);
                if (!hurt) continue;
                string one = $"djpq.injured{Guid.NewGuid():N}.p";
                var detail = await Game.ReadRosterFields(new[] { (one, Ctx.RosterReference(player.Id)) },
                    new[] { one, one + ".CurrentInjury" }, 4);
                if (scope != Ctx.Scope) return;
                if (Planner.Id(detail.GetValueOrDefault(one) as string) != player.Id
                    || detail.GetValueOrDefault(one + ".CurrentInjury") is not Dictionary<string, object> injury
                    || injury.GetValueOrDefault("takg") is not string estimate || ParseDays(estimate) is not { } span)
                {
                    Log.Add($"長期離脱の確認：{player.Name}の負傷の復帰予定を読めない");
                    unread.Add(player.Id);
                    continue;
                }
                // the longer a data reader takes the medical estimate toward its far end
                double trust = Math.Clamp(0.5 + (SdJudgement.Current.DataAnalysis - 10) / 40.0, 0.25, 0.75);
                injured.Add((player, injury.GetValueOrDefault("inDe") as string ?? "負傷", estimate.Trim(),
                    (int)Math.Round(span.Shortest + (span.Longest - span.Shortest) * trust)));
            }
        }
        var longTerm = injured.Where(row => row.Days >= LongDays && row.Player.Role is "主力" or "控え").ToList();
        var absent = injured.Where(row => row.Days >= LongDays).Select(row => row.Player.Id).ToHashSet();
        var result = new List<Injury>();
        foreach (var (player, detail, estimate, days) in longTerm.OrderByDescending(row => row.Player.Level))
        {
            string group = Group(player.Group);
            int starters = SquadEval.StartersIn(group), fit = players.Count(other => SquadEval.UsedIn(other, group) && !absent.Contains(other.Id));
            string course = Squad, how = "同じ位置の人数は先発の2倍あるので、新しい補強はしない";
            if (fit < starters * 2) (course, how) = Choose(player, group, absent);
            string action = CourseAction(course);
            result.Add(new(player.Id, player.Name, group, detail, estimate, days, course,
                $"{detail}、復帰予定 {estimate}。同じ位置で出られるのは{fit}人（先発{starters}人）。{how}{(action.Length > 0 ? "。" + action : "")}"));
        }
        result.AddRange(Last.Where(injury => unread.Contains(injury.Id)));
        string before = string.Join("|", CoverNeeds().Select(need => need.Group));
        s_last = (save, scope.Session, today, result);
        s_out = (save, scope.Session, today, injured.ToDictionary(row => row.Player.Id, row => row.Days));
        SquadEval.NeedsAfterRegistration(); // a short injury no longer empties a starting place
        Log.Add($"負傷の確認：{players.Count - unread.Count}/{players.Count}人を読んだ。故障中{injured.Count}人、うち対応を決める長期離脱{result.Count}人");
        foreach (var injury in result)
            NegotiationLog.Record(save, today, $"injury:{injury.Id}", injury.Name, LogKind, injury.Course, injury.Reason);
        if (string.Join("|", CoverNeeds().Select(need => need.Group)) == before) return;
        SquadEval.ReadNeeds();
        Transfers.ForgetShortlist();
        foreach (var (_, text) in CoverNeeds()) Log.Add($"長期離脱の穴：{text}。獲得リストに需要を追加（有料の正式オファーは出さない）");
    }
}
