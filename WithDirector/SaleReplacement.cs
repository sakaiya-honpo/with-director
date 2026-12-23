namespace WithDirector;

internal static class SaleReplacement
{
    internal sealed record Plan(double Ratio, string Reason, bool Covered = false);
    internal sealed record Candidate(string Name, double Level, string Source, string Training = null);
    const double HalfStar = 1.0;

    static bool Classic(SquadEval.Player player) => player.Role == "主力" && player.SellClass == "高額なら売却";

    // who would be left at the position after the sale
    static int LeftAfter(SquadEval.Player player)
    {
        string group = Transfers.NormalizeOfferGroup(player.Group);
        return SquadEval.Last.Count(row => row.Id > 0 && row.Id != player.Id && (group == "GK" ? row.Group == "GK" : SquadEval.UsedIn(row, group))
            && !Departures.Gone(row.Id) && !SquadRights.Away(row)
            && (SquadEval.PlannedIn(group).Contains(row.Id) || Verdict.MatchReady(row.Position, row.Level)));
    }

    // a sale that leaves the position without its starters and one more (Maddison to Chelsea left AM with one player and
    // no replacement in sight, Tottenham): it needs a replacement too, whatever the sale class
    static bool Thins(SquadEval.Player player)
        => player.SellClass is not ("売却不可" or "非売却") && LeftAfter(player) < SquadEval.StartersIn(player.Group) + 1;

    // someone who has to go, by the manager's order or because the league list cannot hold him, waits for no stand-in
    // and carries no higher price for the lack of one (Maddison, 積極売却: £27m countered at £62m, Tottenham)
    static bool Ordered(SquadEval.Player player)
        => player.RegistrationExit || Settings.Current.SaleStance(player.Id) == SquadEval.StanceSell;

    static bool Applies(SquadEval.Player player)
        => !Ordered(player) && (Classic(player) || Thins(player)) && double.IsFinite(player.Level) && player.Level > 0;

    internal static Plan Price(SquadEval.Player player, IEnumerable<Candidate> replacements)
    {
        if (!Applies(player)) return null;
        var best = replacements.Where(candidate => double.IsFinite(candidate.Level) && candidate.Level > 0
                && candidate.Level >= player.Level - HalfStar)
            .OrderByDescending(candidate => candidate.Level + Math.Min(1, SquadRights.ReturnBonus(candidate.Training)))
            .ThenByDescending(candidate => SquadRights.ClubTrained(candidate.Training)).FirstOrDefault();
        if (best != null && RegistrationSlots.IsHomeGrown(best.Training))
            best = best with { Source = best.Source + (SquadRights.ClubTrained(best.Training) ? "・自クラブ育成" : "・国内育成") };
        if (!Classic(player))
        {
            double usual = OfferPolicy.SaleLine(player.SellClass);
            string thin = $"売ると{player.Group}は{LeftAfter(player)}人";
            return best == null
                ? new(Math.Max(usual, 1.5), $"{thin}になり、同等か半星以内の代役を確認できないので高額でなければ売らない")
                : new(usual, $"{thin}になるが、代役 {best.Name}（{best.Source}）", true);
        }
        double timing = OfferPolicy.HighPriceSaleRatio(player);
        if (best == null) return new(timing + (Thins(player) ? 0.15 : 0), "同等か半星以内の代役を確認できない" 
            + (Thins(player) ? "。売却後に層が薄くなるため上積み" : ""));
        bool expiring = player.YearsLeft is >= 0 and <= 1;
        double ratio = player.YearsLeft > 2 ? timing : Math.Min(timing, best.Level >= player.Level || expiring ? 0.9 : 1.1);
        return new(ratio, Covered: true, Reason: $"代役 {best.Name}（{best.Source}、{(best.Level >= player.Level ? "同等以上" : "半星以内")}）"
            + (expiring ? "、契約残り1年以内" : ""));
    }

    internal static async Task<Plan> Find(SquadEval.Player player, double? guaranteedGbp, long context)
    {
        if (!Applies(player)) return null;
        var options = new List<Candidate>();
        if (SquadEval.Fresh)
        {
            string group = Transfers.NormalizeOfferGroup(player.Group);
            bool ReturningCover(SquadEval.Player row) => LoanReview.Returned(row.Id)
                && !row.Listed && !row.WantsOut && row.Role != "主力"
                && Planner.Of(row.Id, 0).Any(entry => entry.place <= 2 && Transfers.NormalizeOfferGroup(entry.slot.Group) == group);
            options.AddRange(SquadEval.Last.Where(row => row.Id != player.Id && row.Id > 0 && (row.Role == "控え" || ReturningCover(row))
                && row.SellClass != "積極売却" && Transfers.NormalizeOfferGroup(row.Group) == group && !Departures.Gone(row.Id)
                && !SquadRights.Away(row) && Verdict.MatchReady(row.Position, row.Level))
                .Select(row => new Candidate(row.Name, row.Level, LoanReview.Returned(row.Id) && !row.Listed && !row.WantsOut
                    ? "貸出終了後の現スカッド評価" : "現スカッドの控え", SquadRights.Training(row))));
            if (YouthEval.Fresh)
                options.AddRange(YouthEval.Last.Where(row => row.Id > 0 && Transfers.OfferGroup(row.Position) == group
                    && Verdict.MatchReady(row.Position, row.Level)
                    && !Departures.Gone(row.Id) && !LoanReview.StillOnLoan(row.Id) && (row.Class == YouthEval.Promote
                        || row.Class == YouthEval.Develop && Planner.Of(row.Id, 1).Any()))
                    .Select(row => new Candidate(row.Name, row.Level, "ユースの昇格・来季計画", row.TrainingStatus)));

            // a signing or loan already being negotiated for the position
            options.AddRange(Transfers.CachedCandidates().Where(target => Transfers.OfferGroup(target.Player.Position) == group
                    && Verdict.MatchBlock(target.Player) == null && SigningFitness.ReportBlock(target.Player) == null
                    && (Negotiation.Pursuing(Planner.Id(target.Ref)) || LoanBids.Pursuing(Planner.Id(target.Ref))))
                .Select(target => (target.Player.Name, target.Player.Homegrown, Level: Verdict.CoverAbility(target.Player)))
                .Where(row => row.Level is > 0)
                .Select(row => new Candidate(row.Name, row.Level.Value, "獲得・期限付移籍の交渉中", row.Homegrown)));

            if (guaranteedGbp is > 0 && context > 0)
            {
                var ready = Transfers.CachedCandidates().Where(target => Transfers.OfferGroup(target.Player.Position) == group
                    && Verdict.MatchBlock(target.Player) == null && SigningFitness.ReportBlock(target.Player) == null
                        && OfferPolicy.TransferActivityId(target.Ref, "1198877028") == context
                        && !Negotiation.Pursuing(Planner.Id(target.Ref)))
                    .Select(target => (Target: target, Agent: Transfers.RecentAgentScreen(target.Ref)))
                    .Where(row => row.Agent is { Keep: true, WageUpperGbp: > 0 }).ToList();
                if (ready.Count > 0)
                {
                    var scope = Ctx.Scope;
                    var money = await Finance.Read();
                    if (scope != Ctx.Scope) return Price(player, Array.Empty<Candidate>());
                    if (money.Known && money.PassingFfp)
                    {
                        double wageRoom = AcquisitionBudget.For(money, group).WageForList;
                        foreach (var (target, agent) in ready)
                        {
                            var candidate = target.Player;
                            double cap = Negotiation.OfferLimit(0,
                                (candidate.ValueHi ?? 0) * Negotiation.StatusFactor(candidate.TransferStatus)) * TransferCurrency.DisplayRate;
                            var level = Verdict.CoverAbility(candidate);
                            if (cap > 0 && cap <= money.TransferBudget + guaranteedGbp.Value && agent.WageUpperGbp <= wageRoom
                                && level is > 0)
                                options.Add(new(candidate.Name, level.Value, "代理人・移籍予算を確認済み", candidate.Homegrown));
                        }
                    }
                }
            }
        }
        return Price(player, options);
    }
}
