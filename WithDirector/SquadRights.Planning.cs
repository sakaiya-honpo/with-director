using Player = WithDirector.SquadEval.Player;
namespace WithDirector;

internal static partial class SquadRights
{
    internal static bool Staying(Player p) => p.Id > 0 && !p.ClubListed && !p.WantsOut
        && Settings.Current.SaleStance(p.Id) != SquadEval.StanceSell && !Departures.Gone(p.Id) && !Away(p);

    // Coach ratings use two units per star. Only compare reserves for the same side.
    internal static double DepthBonus(Player p, Profile profile, int clubCount, bool tight)
    {
        if (p.IsLoanIn != false || p.Level <= 0 || !Staying(p)) return 0;
        var training = Training(p);
        if (!RegistrationSlots.IsHomeGrown(training)) return 0;
        if (!ClubTrained(training)) return tight ? 0.55 : 0.25;
        return profile.Planning && clubCount <= profile.Target ? 1 : tight ? 0.85 : 0.6;
    }

    internal static void SelectReserves(List<Player> order, int starters, Profile profile, int clubCount, bool tight)
    {
        int stop = Math.Min(order.Count, starters * 2);
        // Keep first choices and players named in this season's plan in place.
        for (int i = starters; i < stop; i++)
        {
            var incumbent = order[i];
            if (Settings.Current.SaleStance(incumbent.Id) == SquadEval.StanceProtect || incumbent.Rank <= 11 || incumbent.Level <= 0 || incumbent.Plan?[0] != null
                || SquadEval.InPlanner(incumbent.Id) || !Staying(incumbent)) continue;
            var sides = SquadEval.PositionSides(incumbent.Position);
            double merit = incumbent.Level + DepthBonus(incumbent, profile, clubCount, tight);
            var pick = order.Skip(stop).Where(p => p.Rank > 11 && p.Level >= incumbent.Level - 1 && p.Level <= incumbent.Level
                    && sides.All(SquadEval.PositionSides(p.Position).Contains))
                .Select(p => (Player:p, Bonus:DepthBonus(p, profile, clubCount, tight)))
                .Where(x => x.Bonus > 0 && x.Player.Level + x.Bonus >= merit)
                .OrderByDescending(x => x.Player.Level + x.Bonus).ThenByDescending(x => x.Bonus).FirstOrDefault();
            if (pick.Player == null || pick.Bonus <= merit - incumbent.Level + 0.0001) continue;
            int index = order.IndexOf(pick.Player);
            (order[i], order[index]) = (pick.Player, incumbent);
            pick.Player.SelectedForDepth = true;
            pick.Player.Why.Add($"控えに確保（{(Trained(pick.Player) ? "自クラブ育成" : "国内育成")}、{incumbent.Name}との能力差は半星以内）");
        }
    }

    internal static void PlanTraining(List<SquadEval.SeasonAction> actions, IEnumerable<Player> squad,
        IReadOnlyDictionary<long, LoanReview.Evidence> loans, int season, DateTime today, Profile profile)
    {
        var start = season == 0 ? today : Planner.SeasonStart(today, season);
        var end = Planner.SeasonStart(today, season + 1).AddDays(-1);
        var kept = new List<Player>();
        var risks = new List<Player>();
        var returns = new List<Player>();
        foreach (var p in squad.Where(p => p.IsLoanIn == false && p.Id > 0 && RegistrationSlots.IsHomeGrown(Training(p)))
                     .DistinctBy(p => p.Id))
        {
            if (Departures.Gone(p.Id, season)) continue;
            var loan = loans?.GetValueOrDefault(p.Id);
            if (loan != null || Away(p))
            {
                if (season == 0 || (loan?.ContractEnd ?? LoanReview.LoanEnd(p.Id)) is not DateTime back || back > start) continue;
                if (Trained(p) && !p.WantsOut && !p.ClubListed && Settings.Current.SaleStance(p.Id) != SquadEval.StanceSell
                    && ContractRadar.End(p) is DateTime until)
                {
                    if (until >= start) returns.Add(p);
                    else if (until >= start.AddYears(-1)) risks.Add(p);
                }
                continue;
            }
            if (!Staying(p) || p.RegistrationExit || ContractRadar.End(p) is not DateTime expiry || expiry < start)
            {
                if (Trained(p) && (season == 0 || p.Plan?[season] != null || ContractRadar.End(p) >= start.AddYears(-1))) risks.Add(p);
                continue;
            }
            kept.Add(p);
            if (Trained(p) && expiry <= end) risks.Add(p);
        }
        var club = kept.Where(Trained).ToList();
        string names = club.Count == 0 ? "該当者なし" : string.Join("、", club.Select(p => p.Name));
        string why = $"保有選手の残留見込み（期限付加入を除く）。自クラブ育成 {names}。貸出中・復帰予定は別枠。登録資格は別途確認";
        int shortage = profile.Planning ? Math.Max(0, profile.Target - club.Count) : 0;
        if (profile.Planning) why += $"。編成目安{profile.Target}人、あと{shortage}人";
        actions.Add(new("HG", $"国内育成のみ{kept.Count - club.Count}人／自クラブ育成{club.Count}人", null, why));
        if (!profile.Planning) return;
        foreach (var p in risks)
            actions.Add(new(p.Group, kept.Contains(p) ? "契約満了に備える" : "育成枠の代替を検討", p.Name,
                $"自クラブ育成。{(kept.Contains(p) ? "期末までに満了" : "残留を見込まず集計")}。{p.Contract ?? "契約状況を確認"}"));
        foreach (var p in returns)
            actions.Add(new(p.Group, "復帰後の起用を検討", p.Name, "自クラブ育成。貸出終了予定と保有契約を確認。復帰確定後に人数へ反映"));
        if (shortage > 0 && YouthEval.Fresh)
        {
            var known = squad.Select(p => p.Id).ToHashSet();
            foreach (var y in YouthEval.Last.Where(y => y.Id > 0 && !known.Contains(y.Id) && ClubTrained(y.TrainingStatus)
                    && y.Class == YouthEval.Promote && y.ContractEnd >= start && !Departures.Gone(y.Id, season)
                    && !LoanReview.StillOnLoan(y.Id) && loans?.ContainsKey(y.Id) != true
                    && Settings.Current.SaleStance(y.Id) != SquadEval.StanceSell)
                .DistinctBy(y => y.Id).OrderByDescending(y => Planner.Of(y.Id, season).Any()).ThenByDescending(y => y.Level)
                .Take(shortage))
                actions.Add(new(y.Position, "内部昇格を検討", y.Name, $"自クラブ育成。{y.Why}。昇格前の人数には含めない"));
        }
        if (shortage > 0) actions.Add(new("HG", "内部昇格・復帰を優先", null,
            "不足だけで補強枠は増やさない。既存の補強ポジションで元所属の自クラブ育成選手も比較"));
    }
}
