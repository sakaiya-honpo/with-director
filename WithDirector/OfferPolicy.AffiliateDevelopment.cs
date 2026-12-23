namespace WithDirector;

internal static partial class OfferPolicy
{
    internal static bool AutoAffiliateLoansEnabled => !Game.ReadOnly && Settings.Current.AutoAffiliateLoanEnabled
        && Settings.Current.finalDecision != "delegate";

    static bool IsYoungAffiliateCandidate(long player)
    {
        return DevelopmentLoanCandidate(player) && Planner.Has && !SquadEval.InPlanner(player);
    }

    static bool OutsidePlanner(long player) => Planner.Has && !SquadEval.InPlanner(player);

    internal static bool LoanProfile(SquadEval.Player top, YouthEval.Prospect youth, DateTime day, int patience)
    {
        if (top != null)
            return top.Age >= 18 && top.Age <= 21 + patience && top.IsLoanIn == false && top.Role != "主力"
                && !top.RequiredGoalkeeper && !top.SelectedForDepth && !top.Listed && top.IsInjured != true
                && (top.SellClass == "レンタル優先" || Development.TopProspect(top) && top.SellClass is "非売却" or "高額なら売却")
                && ContractRadar.End(top) > day.AddMonths(6);
        return youth is { Age: >= 18, Intake: false, Class: YouthEval.DevLoan }
            && youth.Age <= 21 + patience && youth.ContractEnd > day.AddMonths(6);
    }

    internal static bool DevelopmentLoanCandidate(long player)
    {
        if (player <= 0 || !SquadEval.Fresh || Ctx.CurrentGameDay is not DateTime day || Departures.Gone(player)
            || LoanReview.StillOnLoan(player) || Settings.Current.SaleStance(player) is SquadEval.StanceSell or SquadEval.StanceProtect)
            return false;
        var top = SquadEval.Last.FirstOrDefault(p => p.Id == player);
        var youth = top == null && YouthEval.Fresh ? YouthEval.Last.FirstOrDefault(p => p.Id == player) : null;
        return LoanProfile(top, youth, day, SdJudgement.Current.YouthPatience)
            && (top == null || !SquadRights.Away(top) && !SquadRights.KeepForCup(top));
    }

    internal const string DevelopmentMarket = "development-loan-market";

    internal static bool MeetsAffiliateLoanCriteria(bool outsidePlanner, LoanRelist.Availability availability)
        => availability == LoanRelist.Availability.Available || outsidePlanner && availability == LoanRelist.Availability.Unset;

    internal static async Task OfferAffiliateDevelopmentLoans(Func<bool> canAct)
    {
        if (!AutoAffiliateLoansEnabled || !canAct() || !SquadEval.Fresh) return;
        var scope = Ctx.Scope;
        if (scope.Save is not string save || scope.Day is not DateTime day) return;
        var candidates = SquadEval.Last.Concat(YouthEval.AsSquad).DistinctBy(row => row.Id)
            .Where(row => IsYoungAffiliateCandidate(row.Id)).ToList();
        if (candidates.Count == 0) return;
        var destinations = (await AffiliateDestinations()).Where(row => row.Loan).ToList();
        if (scope != Ctx.Scope) return;
        var window = await ClubContext.WindowFor(day);
        bool inWindow = window.HasValue && day >= window.Value.Start && day <= window.Value.End;
        var availability = await LoanRelist.ReadAvailability(candidates.Select(row => row.Id), scope);
        foreach (var row in candidates)
        {
            if (!AutoAffiliateLoansEnabled || !canAct() || scope != Ctx.Scope) return;
            long player = row.Id;
            if (!MeetsAffiliateLoanCriteria(OutsidePlanner(player), availability.GetValueOrDefault(player))) continue;
            if (!AffiliateLoanDue(save, day, player, destinations)) continue;
            bool Current() => AutoAffiliateLoansEnabled && canAct() && scope == Ctx.Scope
                && IsYoungAffiliateCandidate(player);
            if (!Current()) continue;
            try
            {
                if (destinations.Count > 0 && !(inWindow && MarketNext(save, player, day, window.Value.Start)))
                {
                    string result = await SendAffiliateAction(player, requested: null, loan: true, scope, canAct);
                    if (scope == Ctx.Scope) Log.Add($"提携先への育成貸出：{row.Name}。{result}");
                }
                // A recorded affiliate attempt includes uncertain sends. Never offer twice.
                if (!inWindow || !Current() || !AffiliateLoanDue(save, day, player, destinations)) continue;
                if (!await AffiliateGate.WaitAsync(0)) continue;
                string outcome;
                try
                {
                    if (!Current() || !AffiliateLoanDue(save, day, player, destinations)) continue;
                    outcome = await SaleExecution.OfferDevelopmentLoan(player, scope, Current);
                }
                finally { AffiliateGate.Release(); }
                if (scope != Ctx.Scope) return;
                Log.Add($"育成レンタル：{row.Name}。{outcome}");
                NegotiationLog.Record(save, day, $"development:{player}", row.Name, "育成レンタル", "貸出先探索", outcome);
            }
            catch (Exception ex) { Log.Error($"育成貸出：{row.Name}。", ex); }
        }
    }

    // After an unsuccessful affiliate round, let other clubs compete in the same window.
    static bool MarketNext(string save, long player, DateTime day, DateTime start)
    {
        string id = player.ToString(System.Globalization.CultureInfo.InvariantCulture);
        DateTime? Last(string action) => TransferAttemptStore.Current.ForOffer(save, id, action)
            .Where(a => a.Day >= start && a.Day <= day).Select(a => a.Day).Max();
        return Last(AffiliateLoanRecord) is DateTime previous && previous > (Last(DevelopmentMarket) ?? DateTime.MinValue);
    }

    static bool AffiliateLoanDue(string save, DateTime day, long player, IEnumerable<AffiliateDestination> destinations)
    {
        // Older manual sends used the player/club pair. Include them when checking the same player's recent attempts.
        string playerRef = player.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var attempts = TransferAttemptStore.Current.ForOffer(save, playerRef, AffiliateLoanRecord)
            .Concat(TransferAttemptStore.Current.ForOffer(save, playerRef, DevelopmentMarket))
            .Concat(destinations.SelectMany(club => TransferAttemptStore.Current.ForOffer(save, $"{player}:{club.Id}", AffiliateLoanRecord)));
        return !attempts.Any(row => row.Day is DateTime sent && day >= sent
            && (day - sent).TotalDays < Math.Max(1, Settings.Current.offerRetryDays));
    }

    static async Task<bool> CanStartAffiliateLoan(ActivityIndex activity, long player, long ownClub, long affiliate)
    {
        foreach (var entry in activity.Players.Where(row => row.Id == player))
        {
            var refs = await ReadActivityOfferReferences(activity, entry);
            if (refs == null) return false;
            foreach (var reference in refs)
            {
                var offer = await ReadActivityOffer(reference);
                if (offer == null || offer.SellerId <= 0) return false;
                if (offer.SellerId == ownClub && BlocksAffiliateLoan(offer.BuyerId == affiliate, offer.Status))
                    return false;
            }
        }
        return true;
    }

    internal static bool BlocksAffiliateLoan(bool sameClub, string status) => status switch
    {
        "拒否" or "契約拒否" or "撤回" or "取消" or "成立" => false,
        "オファー提示" or "交渉中" or "交渉済" or "交渉済み" => sameClub,
        _ => true,
    };
}
