namespace WithDirector;

// SD planning preferences. They do not decide FM eligibility or change a registration list.
internal static partial class SquadRights
{
    internal sealed record Profile(double Reputation, bool Europe, string Cup, int Target)
    {
        public bool Large => Reputation >= 7500;
        public bool Playing => Cup != null;
        public bool Planning => Playing || Europe && Reputation >= 7000;
    }
    static (string Save, string Session, Profile Value) snapshot;
    internal static Profile Current => snapshot.Save != null && (snapshot.Save, snapshot.Session) == (Ctx.SaveKey, Ctx.SaveSession)
        ? snapshot.Value : new(0, false, null, 4);

    internal static bool EuropeanCup(string name) => name != null
        && !name.Contains("Youth") && !name.Contains("ユース") && !name.Contains("AFC")
        && new[] { "UEFA Champions League", "UEFA Europa League", "UEFA Conference League", "UEFA Europa Conference League",
            "UEFAチャンピオンズリーグ", "UEFAヨーロッパリーグ", "UEFAカンファレンスリーグ" }
            .Any(cup => name.Replace("UEFA ", "UEFA").Contains(cup.Replace("UEFA ", "UEFA"), StringComparison.OrdinalIgnoreCase));

    internal static async Task Refresh(RegistrationEvidence.Snapshot evidence)
    {
        var scope = Ctx.Scope;
        if (scope.Save == null) return;
        const string rep = "human.Club.Reputation", region = "human.Club.Nation.Continent.Name", cup = "human.Club.ContinentalCompetition";
        var fields = await Game.Probe(new[] { rep, region, cup }, timeout: 3);
        if (scope != Ctx.Scope) return;
        var comp = evidence?.Competitions?.FirstOrDefault(c => EuropeanCup(c.Name));
        string name = comp?.Name;
        if (name == null && fields.GetValueOrDefault(cup) is string reference && reference.Length > 0)
        {
            var read = await Game.Probe(new[] { cup, cup + ".Name" }, timeout: 3);
            if (scope != Ctx.Scope) return;
            if (read.GetValueOrDefault(cup) as string == reference && read.GetValueOrDefault(cup + ".Name") is string n && EuropeanCup(n)) name = n;
        }
        var previous = Current;
        if (fields.GetValueOrDefault(rep) is not double reputation || reputation <= 0) return;
        var rule = comp?.RuleCounts?.FirstOrDefault(r => ClubTrained(r.Name) && r.Limit is > 0 and <= 25);
        var profile = new Profile(reputation, fields.GetValueOrDefault(region) as string is "ヨーロッパ" or "欧州" or "Europe",
            name, rule?.Limit ?? 4);
        snapshot = (scope.Save, scope.Session, profile);
        if (profile != previous)
        {
            Log.Add($"SDの契約方針：{(profile.Large ? "大規模クラブ。解除金付き契約は自動提示しない" : "解除金と投資額を比較")}"
                + (profile.Planning ? $"。{(name ?? "欧州大会への備え")}、自クラブ育成の編成目安{profile.Target}人" : ""));
            Transfers.ForgetShortlist();
        }
    }

    internal static bool ClubTrained(string status) => status?.TrimStart().StartsWith("クラブで育成", StringComparison.Ordinal) == true
        || status?.TrimStart().StartsWith("自クラブで育成", StringComparison.Ordinal) == true;
    internal static string Training(SquadEval.Player p) => p?.Id > 0 ? p.TrainingStatus ??
        Ctx.SquadRaw?.FirstOrDefault(r => r.GetValueOrDefault("Name") as string == p.Name)?.GetValueOrDefault("homegrownstatustext") as string : null;
    internal static bool Trained(SquadEval.Player p) => ClubTrained(Training(p));
    internal static bool Away(SquadEval.Player p) => LoanReview.StillOnLoan(p.Id) || !LoanReview.Returned(p.Id) && p.PlayingTime == "期限付移籍で放出中";
    internal static List<SquadEval.Player> TrainedPlayers(IEnumerable<SquadEval.Player> squad = null) => (squad ?? SquadEval.Last).Where(p => p.IsLoanIn == false && Trained(p)
        && !Departures.Gone(p.Id)).DistinctBy(p => p.Id).ToList();

    // Number left if this player is sold. Loaned players count only after a return that FM confirms.
    internal static int Others(long except = 0, IEnumerable<SquadEval.Player> squad = null) => TrainedPlayers(squad).Count(p => p.Id != except && !Away(p)
        && Settings.Current.SaleStance(p.Id) != SquadEval.StanceSell && !p.ClubListed && !p.WantsOut);
    internal static double Premium(Profile profile, int others)
        => !profile.Planning ? 0 : others < profile.Target ? (profile.Playing ? 0.25 : 0.10)
            : others == profile.Target ? (profile.Playing ? 0.10 : 0.05) : 0;
    internal static double TrainingPremium(string status, Profile profile, int others, bool tight)
        => !RegistrationSlots.IsHomeGrown(status) ? 0 : (tight ? 0.08 : 0.04)
            + (ClubTrained(status) ? 0.06 + Premium(profile, others) : 0);

    internal static double Retention(SquadEval.Player p, IEnumerable<SquadEval.Player> squad = null)
    {
        var status = Training(p);
        return TrainingPremium(status, Current, ClubTrained(status) ? Others(p.Id, squad) : 0, RegistrationSlots.DomesticTight);
    }
    internal static double Premium(SquadEval.Player p)
    {
        if (p?.IsLoanIn != false || p.ClubListed || p.WantsOut || Settings.Current.SaleStance(p.Id) == SquadEval.StanceSell
            || p.YearsLeft is >= 0 and <= 1 && ContractRadar.NotRenewing(p)) return 0;
        double value = Retention(p);
        bool reduce = p.Role == "余剰" && !WantsReturn(p, SdJudgement.Current)
            || p.HighWageForRole || p.OutsideFuturePlan;
        return reduce ? value * 0.5 : value;
    }
    internal static string Explanation(SquadEval.Player p, IEnumerable<SquadEval.Player> squad = null)
    {
        string domestic = RegistrationSlots.DomesticTight ? "国外育成枠に余裕なし" : "国内育成枠";
        if (!Trained(p)) return $"国内育成（{domestic}）";
        return !Current.Planning ? $"自クラブ育成（{domestic}）"
            : $"自クラブ育成（{(Current.Playing ? "欧州大会" : "欧州大会への備え")}、本人以外に残る見込み{Others(p.Id, squad)}人、目安{Current.Target}人）";
    }
    internal static double ReturnBonus(string training) => 4 * TrainingPremium(training, Current,
        ClubTrained(training) ? Others() : 0, RegistrationSlots.DomesticTight);

    internal static bool WantsReturn(SquadEval.Player p, SdJudgement.Lens lens)
        => p != null && p.Age > 0 && p.Level > 0 && (lens.WantsBuyBack(p.Age, p.Level, p.Potential)
            || p.Age <= 23 && p.Potential > p.Level && (Trained(p) || p.Plan?.Skip(1).Any(x => x != null) == true));
    internal static bool KeepForCup(SquadEval.Player p) => Current.Playing && p != null && !p.RegistrationExit
        && p.Role is "主力" or "控え" && Trained(p) && Others(p.Id) < Current.Target && Premium(p) > 0 && !Finance.PenaltyExpected;
    internal static double ReturnPrice(SquadEval.Player player, double fee, SdJudgement.Lens lens)
        => OfferClauses.Round(fee * (Trained(player) ? Math.Min(1.75, lens.BuyBackMultiple) : lens.BuyBackMultiple));
    internal static string ReleaseBlock(Profile profile, string clause)
        => !ContractRenewals.IsReleaseClause(clause) ? null : profile.Reputation <= 0 ? "ERROR クラブ規模を確認できない。解除条項付き契約は未提示。" : profile.Large
            ? $"SD方針：大規模クラブのため「{clause}」付きでは自動提示しない。解除条項なしで再交渉が必要。" : null;
}
