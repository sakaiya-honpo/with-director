namespace WithDirector;

internal static class AcquisitionBudget
{
    internal sealed record Room(bool CanSpend, double FeeReservations, double WageForList,
        double WageForOffer, string WageBasis);

    static bool IsOffered(Negotiation.Deal deal) => deal.Active;
    static bool IsAgreed(Negotiation.Deal deal) => deal.Status == "合意";
    static bool NeedsWageReserve(Negotiation.Deal deal) => IsAgreed(deal) && deal.ContractOfferState == null;
    static string Group(string group) => Transfers.NormalizeOfferGroup(group);

    internal static bool CanSpend(Finance.State money) => money.CanSpend && money.PassingFfp;

    internal static Room For(Finance.State money, string group)
    {
        group = Group(group);
        var urgent = Departures.Urgent();
        var room = Calculate(money, group, urgent, Departures.Vacated, Negotiation.Deals);
        // loans asked for and not yet answered hold their wages and fee too
        double weekly = LoanBids.ReservedWeeklyGbp + FreeSignings.ReservedWeeklyGbp;
        var gaps = Deadline.StarterGaps();
        double starterFees = 0, starterWages = 0;
        if (!gaps.Contains(group))
        {
            foreach (var (missing, side) in Deadline.StarterGapPlaces())
            {
                if (LoanBids.OpenStarter(missing, side) || Negotiation.AgreedIn(missing, false, side)) continue;
                var quote = Transfers.CachedCandidates().Where(target => Transfers.OfferGroup(target.Player.Position) == missing
                        && target.Verdict.Verdict is Verdict.Sign or Verdict.Stretch && target.Player.WageGbp > 0)
                    .Select(target => (Fee: Verdict.Money(target.Player.ValueText, upper: false), Wage: target.Player.WageGbp * Verdict.WageRaise,
                        Here: side == null || SquadEval.MatchesSide(side, target.Player.Position)))
                    // what the other side costs stands in for one nobody is listed for yet
                    .Where(term => term.Fee is > 0).OrderByDescending(term => term.Here).ThenBy(term => term.Fee * TransferCurrency.DisplayRate + term.Wage * 52).FirstOrDefault();
                if (quote.Fee is not > 0)
                    return room with { FeeReservations = Math.Max(room.FeeReservations, money.TransferBudget / TransferCurrency.DisplayRate),
                        WageForList = 0, WageForOffer = 0, WageBasis = $"{missing}の先発補強費を確認待ち" };
                // Existing bids already reserve cash in Calculate.
                var held = urgent.Contains(group) ? 0 : Negotiation.Deals.Where(deal => deal.Active && Group(deal.Group) == missing && SquadEval.SamePlace(deal.Side, side))
                    .Sum(deal => deal.CashLimit);
                starterFees += Math.Max(0, quote.Fee.Value - held);
                starterWages += quote.Wage;
            }
        }
        weekly += starterWages;
        return room with
        {
            FeeReservations = room.FeeReservations + starterFees
                + (LoanBids.ReservedFeeGbp + FreeSignings.ReservedFeeGbp) / TransferCurrency.DisplayRate,
            WageForList = room.WageForList - weekly, WageForOffer = room.WageForOffer - weekly,
        };
    }

    internal static Room Calculate(Finance.State money, string group, ISet<string> urgent,
        Func<string, List<(string Name, double Wage)>> vacated, IReadOnlyList<Negotiation.Deal> deals)
    {
        bool urgentGroup = urgent.Contains(group);
        double fees = urgentGroup ? 0 : deals.Where(IsOffered).Sum(deal => deal.CashLimit);
        double reserved = deals.Where(NeedsWageReserve).GroupBy(deal => (Group: Group(deal.Group), deal.DepthSigning))
            .Sum(slot => Math.Max(0, slot.GroupBy(deal => deal.Side).Sum(place => place.Max(deal => deal.WageGbp))
                - (!slot.Key.DepthSigning && urgent.Contains(slot.Key.Group) ? vacated(slot.Key.Group).Sum(player => player.Wage) : 0)));
        var leaving = urgentGroup ? vacated(group) : new List<(string Name, double Wage)>();
        double afterDeals = money.WageRoomAfterDeals;
        double list = afterDeals + leaving.Sum(player => player.Wage);
        double send = urgentGroup ? list : afterDeals - reserved;
        string basis = urgentGroup ? $"£{send:N0}＝FMの週給の余地£{afterDeals:N0}"
                + string.Concat(leaving.Select(player => $"＋退団する{player.Name}の£{player.Wage:N0}"))
                + "（提示中は引かない。同じ枠の候補は1人が合意したら残りを撤回）"
            : $"£{send:N0}＝FMの週給の余地£{afterDeals:N0}−合意済みで未契約の週給£{reserved:N0}";
        return new(CanSpend(money), fees, list, send, basis);
    }

    // what next season's budget still takes in instalments, as far as the DoF spends ahead (GBP a season)
    internal static double SeasonRoom(Finance.State money, Negotiation.Deal excluding = null)
        => money.NextTransferBudget is double next && next > 0
            ? Math.Max(0, next * SdJudgement.Current.DeferShare
                - Negotiation.Deals.Where(deal => deal != excluding && (IsOffered(deal) || IsAgreed(deal))).Sum(deal => deal.DeferredPerSeason))
            : 0;

    // the most a cover signing may cost: what our own cover is worth (the middle one). When at least half the budget remains after pending offers (WindowPlan.Ample), the SD reaches higher, to the dearest cover
    // of the squad. A frugal one bargains lower (the opening offer), but his thrift does not leave the position empty.
    internal static double? DepthLimitFor(string group, Verdict.Candidate candidate)
    {
        var limit = DepthFeeLimit(group);
        if (Verdict.RecruitmentRank(candidate) == 0) return limit;
        var regular = SquadEval.Last.Where(row => row.Role == "主力" && Group(row.Group) == group
            && row.ValueGbp > 0 && double.IsFinite(row.ValueGbp) && !Departures.Gone(row.Id) && !SquadRights.Away(row))
            .Select(row => row.ValueGbp).OrderBy(value => value).ToList();
        return regular.Count > 0 && Statistics.Median(regular) is double value ? Math.Max(limit ?? 0, value) : limit;
    }

    internal static double? DepthFeeLimit(string group, bool? ample = null)
    {
        var peers = SquadEval.Last.Where(row => row.Role == "控え" && row.ValueGbp > 0 && double.IsFinite(row.ValueGbp)).ToList();
        var local = peers.Where(row => Group(row.Group) == group).ToList();
        var values = (local.Count > 0 ? local : peers).Select(row => row.ValueGbp).OrderBy(value => value).ToList();
        if (values.Count == 0) return null;
        if (!(ample ?? WindowPlan.Ample)) return Statistics.Median(values);
        return peers.Max(row => row.ValueGbp);
    }

    internal static (double Fee, double Wages, double Cost) OfferedTotals()
    {
        var offered = Negotiation.Deals.Where(IsOffered).ToList();
        return (offered.Sum(deal => deal.Limit), offered.Sum(deal => deal.WageGbp), offered.Sum(deal => deal.Tco));
    }

    internal static IEnumerable<double?> CostCommitments(Negotiation.Deal excluding = null)
        => Negotiation.Deals.Where(deal => deal != excluding && (IsOffered(deal) || IsAgreed(deal)))
            .Select(deal => deal.VerifiedEstimateGbp).Concat(FreeSignings.Commitments);

    internal static string AcquisitionCostBlock(double? limit, double? proposed, IEnumerable<double?> outstanding)
    {
        if (!limit.HasValue) return null;
        if (!double.IsFinite(limit.Value) || limit.Value <= 0) return "総保有コストの上限設定を確認する。";
        if (proposed is not double cost || !double.IsFinite(cost) || cost <= 0)
            return "今回の総保有コストを確認できない。";
        double exposure = 0;
        foreach (var item in outstanding)
        {
            if (item is not double value || !double.IsFinite(value) || value <= 0)
                return "進行中の案件に総保有コスト未確認のものがある。";
            exposure += value;
        }
        return Math.Round(exposure + cost, 2) > Math.Round(limit.Value, 2)
            ? $"総保有コスト：進行中£{exposure:N0}＋今回£{cost:N0}が上限£{limit:N0}を超える。"
            : null;
    }
}
