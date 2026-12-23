using System.Globalization;

namespace WithDirector;

internal static partial class SquadEval
{
    internal sealed record RenewalSeason(int Start, int Appearances, double? Rating);

    static async Task ReadRenewalEvidence(List<Player> squad, DateTime today, bool includeForm)
    {
        if (squad.Count == 0) return;
        const string team = "human.Club.MainTeam";
        const string club = "human.Club";
        const string captain = team + ".Captain", viceCaptain = team + ".ViceCaptain";
        var scope = Ctx.Scope;
        if (scope.Save == null || scope.Day != today) return;
        var context = await Game.Probe(new[] { team, club, captain, viceCaptain }, timeout: 2);
        string teamReference = context.GetValueOrDefault(team) as string;
        long teamId = Planner.Id(teamReference);
        long clubId = Planner.Id(context.GetValueOrDefault(club) as string);
        long captainId = Planner.Id(context.GetValueOrDefault(captain) as string);
        long viceCaptainId = Planner.Id(context.GetValueOrDefault(viceCaptain) as string);
        long liveContext = OfferPolicy.TransferActivityId(teamReference, "1198877028");
        if (teamId <= 0 || clubId <= 0 || liveContext <= 0 || teamReference != scope.Session || scope != Ctx.Scope) return;
        foreach (var player in squad)
        {
            player.Captaincy = null;
            player.OtherClubsInterested = 0;
            player.FormalBidder = null;
            if (includeForm) player.RenewalForm.Clear();
        }
        foreach (var player in squad.Where(player => player.Id > 0))
            player.Captaincy = player.Id == captainId ? "主将" : player.Id == viceCaptainId ? "副主将" : null;

        int season = Planner.SeasonStart(today, 0).Year;
        var young = squad.Where(player => player.Id > 0 && player.Age is > 0 and <= 23
            && !player.ClubListed && !player.WantsOut).ToList();
        // the veterans' personality words (who stays on as a squad player for his character)
        var older = squad.Where(player => player.Id > 0 && VeteranAge(player.Age)).ToList();
        foreach (var batch in (includeForm ? squad.Where(player => player.Id > 0) : young.Concat(older)).Where(player => player.SquadIndex >= 0).Chunk(5))
        {
            string prefix = $"djpq.renewals{Guid.NewGuid():N}";
            string Alias(Player player) => $"{prefix}.p{player.SquadIndex}";
            var fields = new List<string>();
            foreach (var player in batch)
            {
                string alias = Alias(player);
                fields.Add(alias);
                if (young.Contains(player)) fields.Add(alias + ".InterestedClubs");
                if (older.Contains(player)) fields.Add(alias + ".Personality");
                if (includeForm) fields.Add(alias + ".CareerStatsPerSeason");
            }
            var data = await Game.ReadRosterFields(batch.Select(player => (Alias(player), Ctx.RosterReference(player.Id))), fields, 2);
            if (scope != Ctx.Scope) return;
            foreach (var player in batch)
            {
                string alias = Alias(player);
                string person = data.GetValueOrDefault(alias) as string;
                if (Planner.Id(person) != player.Id || OfferPolicy.TransferActivityId(person, "1198877028") != liveContext) continue;
                if (data.GetValueOrDefault(alias + ".Personality") is string word && !string.IsNullOrWhiteSpace(word))
                    player.Personality = word.Trim();
                if (data.GetValueOrDefault(alias + ".InterestedClubs") is List<object> clubs)
                    player.OtherClubsInterested = clubs.OfType<string>().Select(Planner.Id)
                        .Where(id => id > 0 && id != clubId).Distinct().Count();
                if (includeForm)
                    player.RenewalForm = ReadRenewalForm(data.GetValueOrDefault(alias + ".CareerStatsPerSeason"), teamId, season);
            }
        }

        var bidders = await OfferPolicy.ReadRenewalBidders(young.Select(player => player.Id).ToHashSet());
        if (scope == Ctx.Scope)
            foreach (var player in young) player.FormalBidder = bidders.GetValueOrDefault(player.Id);
    }

    static List<RenewalSeason> ReadRenewalForm(object value, long teamId, int season)
    {
        var result = new List<RenewalSeason>();
        if (value is not List<object> stats) return result;
        foreach (var row in stats.OfType<Dictionary<string, object>>())
        {
            if (Planner.Id(row.GetValueOrDefault("Team") as string) != teamId
                || row.GetValueOrDefault("r2qY") is not string label || label.Length < 4
                || !int.TryParse(label.AsSpan(0, 4), out int year) || year < season - 2 || year > season
                || row.GetValueOrDefault("ncZ9") is not Dictionary<string, object> league
                || league.GetValueOrDefault("ovAp") is not double appearances || appearances is <= 0 or > 100) continue;
            result.Add(new(year, (int)appearances, Num(league.GetValueOrDefault("ovAR"))));
        }
        return result.OrderByDescending(row => row.Start).ThenByDescending(row => row.Appearances).DistinctBy(row => row.Start).ToList();
    }

    static void RefreshRenewalDecisions(DateTime today)
    {
        MarkVeterans(Last);
        foreach (var group in Last.GroupBy(player => player.Group))
        {
            var players = group.ToList();
            var wages = players.Where(player => player.WageGbp > 0).Select(player => player.WageGbp).OrderBy(wage => wage).ToList();
            double median = Statistics.Median(wages) ?? 0;
            foreach (var player in players)
            {
                JudgeRenewal(player, players, today, median > 0 && player.WageGbp > median * SdJudgement.Current.HighWageFactor && player.Role != "主力",
                    player.Age > 0 && SdJudgement.Current.IsProspect(player.Age, player.Level, player.Potential));
                ContractRadar.ApplySaleClass(player, today);
                ApplyStance(player);
            }
        }
    }

    // the form lines from the DoF's data analysis (were 15 games and 7.00): a data reader trusts a shorter
    // run and a slightly lower average
    static int RenewalApps => SdJudgement.Current.DataAnalysis >= 15 ? 12 : 15;
    internal static double RenewalRating => Math.Round(7.0 - 0.02 * (SdJudgement.Current.DataAnalysis - 10), 2);

    static void JudgeRenewal(Player player, List<Player> group, DateTime today, bool highWage, bool prospect, List<Player> squad = null)
    {
        player.RenewalWageCeiling = player.WageGbp;
        player.RetentionRenewal = false;
        string Extend(string reason, bool shortTerm = false)
        {
            string prefix = player.Age >= 30 || shortTerm ? "短期で延長" : "延長する";
            string board = BoardPolicy.Current.MaxYears(player.Age) is int cap ? $"、役員会の上限{cap}年" : "";
            return $"{prefix}（{reason}{board}）";
        }
        if (!DateTime.TryParseExact(player.ContractEnd, "d/M/yyyy", CultureInfo.InvariantCulture,
            DateTimeStyles.None, out DateTime end))
        {
            player.Contract = ContractRenewals.RenewalEnd(player) is DateTime expired
                ? Extend($"監督の延長許可あり。{expired:yyyy/M/d}満了、FMで再契約可否を確認", shortTerm: true)
                : "契約満了日を取得できない";
            return;
        }

        bool shortRemaining = end <= today.AddYears(2);
        bool expiring = end <= today.AddYears(1);
        bool regular = player.Role == "主力" && player.Level > 0;
        bool young = player.Age is > 0 and <= 23;
        var nextFirst = Planner.Of(player.Id, 1).Where(slot => slot.place == 1).ToList();
        // a contract ending before next season keeps him off next season's planner anyway: that absence says nothing
        bool futureKnown = Planner.Slots.Any(slot => slot.Season > 0) && end >= Planner.SeasonStart(today, 1);
        bool inFuture = player.Plan[1] != null || player.Plan[2] != null;
        bool keep = inFuture || !futureKnown && regular;
        bool intendedStarter = nextFirst.Count > 0 || Planner.Of(player.Id, 2).Any(slot => slot.place == 1);
        bool thin = nextFirst.Any(slot => slot.slot.Players.Count == 1);
        int until = Array.FindLastIndex(player.Plan, position => position != null);
        bool planNeedsYears = until >= 0 && end < Planner.SeasonStart(today, until + 1).AddDays(-1);

        if (end < today) player.Contract = "契約満了（現契約を確認）";
        else if (Settings.Current.SaleStance(player.Id) == StanceSell) player.Contract = "延長しない（監督が積極売却に指定）";
        else if (player.ClubListed) player.Contract = "延長しない（移籍リスト入り）";
        else if (player.WantsOut) player.Contract = "延長しない（退団の懸念）";
        else if (player.Age <= 0) player.Contract = "年齢を取得できない";
        else
        {
            var form = player.RenewalForm.FirstOrDefault(row => row.Start >= Planner.SeasonStart(today, 0).Year - 1
                && row.Appearances >= RenewalApps);
            var previous = form == null ? null : player.RenewalForm.FirstOrDefault(row => row.Start == form.Start - 1);
            bool breakthrough = young && regular && form != null && previous != null
                && form.Appearances >= previous.Appearances + 8;
            var peers = group.Where(other => other != player && other.Role == "主力" && other.WageGbp > 0)
                .Select(other => other.WageGbp).OrderBy(wage => wage).ToList();
            double peerWage = Statistics.Median(peers) ?? 0;
            bool wageGap = regular && form?.Rating >= RenewalRating && player.WageGbp > 0 && player.WageGbp <= peerWage * 0.85;

            string timing = shortRemaining ? "" : "早期、";
            // a veteran of good character stays on as a squad player, a year at a time
            if (player.Veteran && expiring)
                player.Contract = Extend($"{VeteranWhy(player)}、満了1年以内、短期契約", shortTerm: true);
            else if (young && keep && (player.Role != "余剰" || intendedStarter)
                && (player.FormalBidder != null || player.OtherClubsInterested > 0))
            {
                player.RetentionRenewal = true;
                string interest = player.FormalBidder != null ? $"{player.FormalBidder}から正式オファー"
                    : $"他クラブ{player.OtherClubsInterested}件が関心";
                player.Contract = Extend($"{timing}引き留め、{interest}{(nextFirst.Count > 0 ? "、来季1番手" : "、今後の戦力")}");
            }
            else if (keep && breakthrough)
                player.Contract = Extend($"{timing}若手が主力に定着、リーグ出場{previous.Appearances}→{form.Appearances}試合");
            else if (keep && wageGap)
                player.Contract = Extend($"{timing}好成績と給与の見直し、リーグ{form.Appearances}試合 平均{form.Rating:0.00}、同位置の主力より低い週給");
            else if (shortRemaining && player.Age >= 30 && player.Captaincy != null && (keep || !futureKnown && player.Role == "控え"))
                player.Contract = Extend($"{player.Captaincy}の経験とリーダーシップ{(expiring ? "、満了1年以内" : "")}");
            else if (planNeedsYears && (shortRemaining || nextFirst.Count > 0 && thin))
                player.Contract = Extend($"契約が{Planner.SeasonNames[until]}の計画より先に満了{(thin ? "、来季1番手の後継候補なし" : "")}");
            else if (shortRemaining && nextFirst.Count > 0 && thin && expiring)
                player.Contract = Extend("来季1番手、後継候補なし、満了1年以内");
            else if (shortRemaining && !highWage && (regular || player.Role == "控え" || prospect)
                && (inFuture || !futureKnown || prospect) && (until < 0 || !futureKnown || planNeedsYears)
                && player.IsLoanIn == false && player.Level > 0 && player.WageGbp > 0
                && SquadRights.Retention(player, squad) >= 0.08
                && (regular || prospect || inFuture || SquadRights.Trained(player) && SquadRights.Current.Planning
                    && SquadRights.Others(player.Id, squad) < SquadRights.Current.Target
                    || group.Count(other => other != player && other.Role != "余剰" && !SquadRights.Away(other)
                        && ContractRadar.End(other) is DateTime coverEnd && coverEnd > end) < StartersIn(player.Group) * 2))
                player.Contract = Extend(SquadRights.Explanation(player, squad));
            else if (shortRemaining && futureKnown && !inFuture && !prospect)
                player.Contract = expiring ? "延長しない（来季以降の計画外、満了前に売却検討）" : "延長しない（来季以降の計画外）";
            else if (until >= 0 && !planNeedsYears && futureKnown)
                player.Contract = "現契約を維持（編成計画の期間をカバー）";
            else if (shortRemaining && regular) player.Contract = Extend(expiring ? "主力を確保、満了1年以内" : "主力を確保");
            else if (shortRemaining && prospect) player.Contract = Extend("育成継続、現在能力に対して伸びしろあり");
            else if (shortRemaining && (player.Role == "余剰" || highWage))
                player.Contract = highWage ? "延長しない（給与が役割に見合わない）" : "延長しない（編成上の余剰）";
            // six months out there is no more waiting: kept when the position has no other cover, else let go
            else if (shortRemaining && end <= today.AddMonths(6) && group.Count(other => other != player && other.Role != "余剰"
                    && ContractRadar.End(other) is DateTime until2 && until2 > end) < StartersIn(player.Group) * 2 - 1)
                player.Contract = Extend("満了6か月以内、同じ位置の主力と控えが足りない");
            else if (shortRemaining && end <= today.AddMonths(6)) player.Contract = "延長しない（満了6か月以内、同じ位置の人数は足りる）";
            else if (shortRemaining) player.Contract = "様子見（控え、起用状況を再評価）";
            else player.Contract = $"現契約を維持（満了まで{(end - today).TotalDays / 365.25:0.0}年）";

            if (player.Contract.StartsWith("延長する") || player.Contract.StartsWith("短期で延長"))
            {
                var (ceiling, basis) = WageStructure.RenewalCeiling(player, group);
                player.RenewalWageCeiling = ceiling;
                player.RenewalWageWhy = $"現週給£{player.WageGbp:N0}、{basis}";
            }
        }
    }
}
