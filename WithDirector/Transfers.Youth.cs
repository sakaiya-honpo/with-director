namespace WithDirector;

internal static class Development
{
    internal static bool InRange(double? age) => age is >= 15 and <= 20;

    internal static bool TopProspect(SquadEval.Player p) => InRange(p.Age) && p.Id > 0
        && p.IsLoanIn == false && p.Role != "主力" && p.Level is > 0 and <= 20
        && p.Potential is >= SquadEval.StarterFloor and <= 20 && p.Potential > p.Level;

    internal static string Hold() => !SquadEval.Fresh ? "トップチームの評価待ち"
        : Blocked(SquadEval.Needs) ? "最優先の先発補強が残っているため青田買いを保留" : null;

    internal static bool Blocked(IEnumerable<SquadEval.Need> needs) => needs.Any(n => n.TopPriority);

    internal static double FeeLimit(double budget, double reserved) =>
        double.IsFinite(budget) && double.IsFinite(reserved) && reserved >= 0 ? Math.Max(0, budget - reserved) * SdJudgement.Current.YouthBudgetShare : 0;

    internal static string Approval(string role) => PlayingTimeRoles.MatchesAgent(role, "当落線上の選手")
        ? ContractRenewals.FringeApproval : ContractRenewals.YouthApproval;

    internal static bool AcceptRole(string role, bool detailed) =>
        role == null ? detailed : PlayingTimeRoles.MatchesAgent(role, "有望") || PlayingTimeRoles.MatchesAgent(role, "当落線上の選手");

    // FM's scout range, never hidden CA/PA. Compare the SD's estimate to the current starters.
    internal static double Rating(Verdict.Candidate c, double line, double trust)
    {
        if (!InRange(c.Age) || c.Scouted != true || c.Unemployed != false || c.ValueHi is not (> 0 and < double.PositiveInfinity)
            || c.CaLo is not (> 0 and <= 20) || c.PaLo is not (> 0 and <= 20)) return 0;
        double pa = SdJudgement.Estimate(c.PaLo, c.PaHi, trust) ?? 0;
        double ca = SdJudgement.Estimate(c.CaLo, c.CaHi, 0.5) ?? 0;
        return pa <= 20 && pa >= Math.Max(line, SquadEval.StarterFloor) && pa > ca ? pa : 0;
    }

    internal static double Assess(Verdict.Candidate c)
    {
        if (!InRange(c.Age) || !SquadEval.Fresh) return 0;
        var group = Transfers.OfferGroup(c.Position);
        if (group == "?") return 0;
        double line = SquadEval.Last.Where(row => row.Id > 0 && row.Role == "主力" && row.Level > 0
                && Transfers.NormalizeOfferGroup(row.Group) == group && !Departures.Gone(row.Id))
            .Select(row => row.Level).DefaultIfEmpty(SquadEval.StarterFloor).Min();
        var rating = Rating(c, line, SdJudgement.Current.PotentialTrust);
        return rating > 0 && Verdict.ForDevelopment(c).Verdict is Verdict.Sign or Verdict.Stretch ? rating : 0;
    }

    // One player can appear in both feeds during a promotion. Count him once and keep
    // senior contract/loan decisions in SquadEval, never in the youth release list.
    internal static Dictionary<string, int> Pipeline(IEnumerable<SquadEval.Player> senior, IEnumerable<YouthEval.Prospect> youth)
    {
        var top = senior.Where(p => p.Id > 0).DistinctBy(p => p.Id).ToList();
        var ids = top.Select(p => p.Id).ToHashSet();
        return top.Where(TopProspect).Select(p => Transfers.OfferGroup(p.Position))
            .Concat(youth.Where(p => p.Id > 0 && !ids.Contains(p.Id) && InRange(p.Age) && !p.Intake
                && p.Class != YouthEval.Release && p.Potential >= SquadEval.StarterFloor && p.Potential > p.Level)
                .DistinctBy(p => p.Id).Select(p => Transfers.OfferGroup(p.Position)))
            .GroupBy(g => g).ToDictionary(g => g.Key, g => g.Count());
    }
}

internal static partial class Transfers
{
    static async Task<string> SubmitYouthOffer(long? onlyPlayer, ISet<string> onlyGroups, Func<Task<bool>> stillCurrent)
    {
        // Explicit replacement searches must not become development bids.
        if (onlyGroups != null || Development.Hold() != null || !YouthEval.Fresh || Ctx.CurrentGameDay is not DateTime day) return null;
        if (await AgentInquiries.OfferBlock(day) != null) return null;
        var senior = SquadEval.Last.Where(row => row.Id > 0 && !Departures.Gone(row.Id)).ToList();
        var pipeline = Development.Pipeline(senior, YouthEval.Last);
        var money = await Finance.Read();
        if (!AcquisitionBudget.CanSpend(money)) return null;
        var viable = (await Candidates()).Where(t => !t.InquiryOnly && Development.InRange(t.Player.Age))
            .Select(t => (Target: t, Group: OfferGroup(t.Player.Position), Id: Planner.Id(t.Ref)))
            .Where(x => x.Group != "?" && x.Id > 0 && (onlyPlayer == null || onlyPlayer == x.Id)
                && !FreeSignings.Pursuing(x.Id) && !LoanBids.Pursuing(x.Id) && !Negotiation.Pursuing(x.Id)
                && !Negotiation.EndedRecently(x.Id, day) && !FreeSignings.Open(x.Group) && !LoanBids.Open(x.Group)
                && !Negotiation.HasOpenIn(x.Group, true) && !Negotiation.HasOpenIn(x.Group, false))
            .Select(x => (x.Target, x.Group, PA: Development.Assess(x.Target.Player)))
            .Where(x => x.PA > 0)
            .Where(x => Verdict.Money(x.Target.Player.ValueText, upper: false) is not double low ||
                low * TransferCurrency.DisplayRate <= Development.FeeLimit(money.TransferBudget, 0))
            .OrderBy(x => BrokeDown(x.Target)).ThenByDescending(x => x.PA - 0.5 * pipeline.GetValueOrDefault(x.Group))
            .ThenByDescending(x => x.Target.Score).Take(3).ToList();
        if (viable.Count == 0 || !await stillCurrent()) return null;
        var reserveWage = Statistics.Median(senior.Where(p => p.Role == "控え" && p.WageGbp > 0 && double.IsFinite(p.WageGbp))
            .Select(p => p.WageGbp).OrderBy(w => w).ToList());
        foreach (var (target, group, pa) in viable)
        {
            if (!await stillCurrent() || Development.Hold() != null) return null;
            var room = AcquisitionBudget.For(money, group);
            double rate = TransferCurrency.DisplayRate;
            double ceiling = Math.Min(Development.FeeLimit(money.TransferBudget, room.FeeReservations * rate),
                target.Player.ValueHi.Value * rate);
            double wage = Math.Min(room.WageForOffer, reserveWage ?? room.WageForOffer * 0.10);
            if (!(ceiling > 0 && wage > 0) || !double.IsFinite(wage)) continue;
            var screen = await ScreenAgent(target, money);
            if (!screen.Keep || screen.WageUpperGbp is not double asked || asked > wage
                || !Development.AcceptRole(screen.Advice.PlayingTime, screen.Advice.Detailed)) continue;
            Log.Add($"青田買い：{target.Player.Name}（{target.Player.Age}歳）潜在★{(pa-10)/2:0.##}、同位置育成候補{pipeline.GetValueOrDefault(group)}人、移籍金上限£{ceiling:N0}、週給上限£{wage:N0}");
            return await MakeOffer(target, screen, stillCurrent, (ceiling, wage));
        }
        return null;
    }
}
