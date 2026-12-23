namespace WithDirector;

internal static partial class Transfers
{
    internal sealed record AgentScreen(string Status, string Reason, ContractRenewals.AgentAdvice Advice, double? WageUpperGbp = null)
    {
        internal bool Keep => Status == "候補に残す";
    }

    static readonly SemaphoreSlim AgentScreenGate = new(1, 1);
    static readonly Dictionary<string, AgentScreen> LatestAgentScreens = new();
    static (string Save, string Session, DateTime? Day) LatestAgentScope;
    internal static event Action<string> AgentScreenChanged;

    // the same loaded game, on the day of the check or later (a game loaded back to an earlier day drops them)
    static bool StillCurrent((string Save, string Session, DateTime? Day) kept)
        => kept.Save != null && kept.Save == Ctx.SaveKey && kept.Session == Ctx.SaveSession
            && kept.Day is DateTime made && Ctx.CurrentGameDay is DateTime day && day >= made;

    internal static AgentScreen RecentAgentScreen(string playerReference)
    {
        if (playerReference == null) return null;
        lock (LatestAgentScreens)
        {
            // kept until the list is checked again (once a week in a window, once a month outside it): kept for the day
            // only, the days between showed every player as 代理人に未照会 and the offers found no answer
            if (StillCurrent(LatestAgentScope)
                && LatestAgentScreens.GetValueOrDefault(playerReference) is AgentScreen today) return today;
            // a 見送り stays off the list while the agent's answer is still the one reused (not only that day)
            return PassedScreens.TryGetValue((Ctx.SaveKey, playerReference), out var passed) && Ctx.CurrentGameDay is DateTime day
                && day >= passed.Day && (day - passed.Day).TotalDays < PassedDays ? passed.Screen : null;
        }
    }

    const int PassedDays = ShadowDays;
    static readonly Dictionary<(string Save, string Player), (DateTime Day, AgentScreen Screen)> PassedScreens = new();
    static readonly HashSet<string> DetailAttempts = new();
    static (string Save, string Session, DateTime? Day) DetailScope;

    internal static bool RecommendedForInquiry(Target target)
        => IsGradeBOrBetter(target.Player);

    static bool IsGradeBOrBetter(Verdict.Candidate player)
        => player.RecommendationGrade is int numeric ? numeric >= 8
            : ScoutPriority.GradeRank(player.Grade?.Replace('−', '-').Replace('－', '-').Replace('＋', '+'))
                >= ScoutPriority.GradeRank("B");

    internal static bool CanInquire(bool manual)
        => !Game.ReadOnly && SquadEval.AbilitiesReady && (manual || Settings.Current.autoOffer
            && Settings.Current.finalDecision != "delegate");

    internal static IEnumerable<Target> RankByAgentTerms(IEnumerable<Target> targets, Func<Target, bool> fits = null,
        Func<Target, AgentScreen> screen = null)
        => targets.Select(target => (Target: target, Screen: screen == null ? RecentAgentScreen(target.Ref) : screen(target)))
            .OrderBy(row => BrokeDown(row.Target))
            .ThenByDescending(row => fits?.Invoke(row.Target) ?? row.Screen?.Keep == true)
            .ThenByDescending(row => Verdict.RecruitmentRank(row.Target.Player))
            .ThenBy(row => PlayingTimeCommitment(row.Screen))
            .ThenBy(row => RequestedWage(row.Screen?.Advice).Max ?? double.PositiveInfinity)
            .ThenByDescending(row => row.Target.Score)
            .ThenBy(row => row.Target.Player.Name, StringComparer.CurrentCulture)
            .Select(row => row.Target);

    static int PlayingTimeCommitment(AgentScreen screen)
    {
        if (screen?.Advice is not { } advice) return int.MaxValue;
        if (advice.PlayingTime == null && advice.Detailed) return 0;
        var demand = PlayingTimeRoles.AgentDemand(advice.PlayingTime);
        if (demand.Star) return 5;
        if (demand.Starter) return 4;
        if (demand.Rotation) return 3;
        if (demand.CupStarts) return 2;
        return demand.Depth || ContractRenewals.HasKeeperCoverRole(advice.PlayingTime) || PlayingTimeRoles.MatchesAgent(advice.PlayingTime, "有望") ? 1 : int.MaxValue;
    }

    // the playing time the contract talks may promise: what he asks where it fits, the SD's own place for him where he
    // asks for nothing or, as a first-choice keeper, only for the cups
    internal static string RoleTerms(string asked, string reason, string group, bool depth)
    {
        var demand = PlayingTimeRoles.AgentDemand(asked);
        if (demand.Star) return ContractRenewals.StarApproval(asked);
        bool starter = Verdict.AsStarter(reason);
        if (group == "GK" && !starter && (depth || demand.CupStarts)) return ContractRenewals.KeeperCoverApproval(asked);
        return asked != null && !demand.CupStarts ? asked
            : starter ? ContractRenewals.NoDemandStarter : ContractRenewals.NoPlayingTimeDemand;
    }

    // What each cover candidate of a position asks, against the middle of them (Verdict.WagePoints). Only those whose role
    // and terms fit are compared. Returns the score the offers go by.
    internal static Func<Target, double> OfferScore(IEnumerable<Target> pool, Func<Target, AgentScreen> screen = null)
    {
        var points = CoverWagePoints(pool, screen);
        return target => target.Score + points(target, null).Points;
    }

    internal static Func<Target, AgentScreen, (double Points, double? Middle)> CoverWagePoints(IEnumerable<Target> pool,
        Func<Target, AgentScreen> screen = null)
    {
        screen ??= target => RecentAgentScreen(target.Ref);
        double? Ask(Target target, AgentScreen answer)
            => target?.Player?.Position is string position && !target.InquiryOnly && answer is { Keep: true }
                && SquadEval.SigningForDepth(position)
                && Verdict.DepthReason(target.Player, answer.Advice?.PlayingTime) == Verdict.DepthSigningReason
                && RequestedWage(answer.Advice).Max is double wage && wage > 0 && double.IsFinite(wage) ? wage : null;
        var middles = pool.Where(target => target?.Player != null).GroupBy(target => Planner.Id(target.Ref)).Select(same => same.First())
            .Select(target => (Group: OfferGroup(target.Player.Position), Wage: Ask(target, screen(target))))
            .Where(row => row.Wage.HasValue).GroupBy(row => row.Group, row => row.Wage.Value)
            .ToDictionary(group => group.Key, group => Statistics.Median(group.OrderBy(wage => wage).ToList()).Value);
        return (target, answer) => Ask(target, answer ?? screen(target)) is double ask
            && middles.TryGetValue(OfferGroup(target.Player.Position), out var middle)
            ? (Verdict.WagePoints(ask / middle), middle) : (0, null);
    }

    internal static string AgentPlayingTimeLabel(AgentScreen screen) => PlayingTimeCommitment(screen) switch
    {
        0 => "起用の要望なし",
        1 => "控え程度",
        2 => "カップ戦先発",
        3 => "ローテーション",
        4 => "先発クラス",
        5 => "スター待遇",
        _ => "起用の要望を確認中",
    };

    internal static (double? Min, double? Max) RequestedWage(ContractRenewals.AgentAdvice advice, double? euroRate = null)
    {
        string pay = advice?.Wants.FirstOrDefault(want => want.Contains("希望給与") && want.Contains("週給"));
        double rate = euroRate ?? Settings.Current.gbpPerEuro;
        return (TransferCurrency.ToPounds(pay, Verdict.Money(pay, upper: false), rate),
            TransferCurrency.ToPounds(pay, Verdict.Money(pay, upper: true), rate));
    }

    internal static bool HasNegotiableReply(AgentScreen screen)
        => screen?.Advice is { Refuses: false } advice
            && !advice.Interest.Contains("興味なし") && !advice.Interest.Contains("興味がない");

    // ask = false: judge only an answer the agent has already given (for the list); null when there is none.
    // anytime: the question cannot wait for a transfer window (AgentInquiries)
    // again: a candidate for a position in need, asked anew after this many days (AgentInquiries.ReaskDue)
    internal static async Task<AgentScreen> ScreenAgent(Target target, Finance.State finance, bool ask = true, bool anytime = false, int? again = null)
    {
        var scope = Ctx.Scope;
        await AgentScreenGate.WaitAsync();
        try
        {
            if (scope != Ctx.Scope) return ask ? new("保留", "FMのセーブ・日付が変わった", null) : null;
            string issue = null;
            var advice = await ContractRenewals.ConsultAcquisitionAgent(target.Ref, ask: ask, onIssue: text => issue = text, anytime: anytime, again: again);
            // only reading, and he has not been asked yet: nothing to record
            if (!ask && advice == null) return null;
            // The first question often leaves the playing time out (43 of 55). Ask the detailed
            // question once for those, as was done by hand for Satpayev, before holding them for it.
            if (DetailScope != scope)
            {
                DetailScope = scope;
                DetailAttempts.Clear();
            }
            if (ask && scope == Ctx.Scope && advice is { PlayingTime: null, Refuses: false, Detailed: false }
                && DetailAttempts.Add(target.Ref))
            {
                var before = advice.AnsweredOn;
                advice = await ContractRenewals.ConsultAcquisitionAgent(target.Ref, detailed: true, anytime: anytime) ?? advice;
                // the first question was put again, and he left it out again: now the follow-up can be asked
                if (scope == Ctx.Scope && advice is { PlayingTime: null, Refuses: false, Detailed: false } && advice.AnsweredOn > before)
                    advice = await ContractRenewals.ConsultAcquisitionAgent(target.Ref, detailed: true, anytime: anytime) ?? advice;
            }
            return Judge(target, finance, advice, issue, scope);
        }
        finally { AgentScreenGate.Release(); }
    }

    // an answer kept from before, judged on today's squad and finances without going to FM
    internal static async Task<AgentScreen> ScreenKept(Target target, Finance.State finance, AgentAnswers.Kept kept)
    {
        var scope = Ctx.Scope;
        await AgentScreenGate.WaitAsync();
        try { return Judge(target, finance, kept.Advice, kept.Issue, scope); }
        finally { AgentScreenGate.Release(); }
    }

    static AgentScreen Judge(Target target, Finance.State finance, ContractRenewals.AgentAdvice advice, string issue,
        (string Save, string Session, DateTime? Day) scope)
    {
        string group = OfferGroup(target.Player.Position);
        string reason = SquadEval.SigningForDepth(target.Player.Position) ? Verdict.DepthReason(target.Player, advice?.PlayingTime) : target.Verdict.Reason;
        var result = EvaluateAgent(reason, advice, AcquisitionBudget.For(finance, group).WageForList, Settings.Current.gbpPerEuro, group,
            starEligible: target.Player.Scouted == true && FitsStarPromise(target.Player.CaLo),
            wageCap: WageStructure.SigningCap(reason));
        if (advice == null && issue != null) result = result with { Reason = issue };
        // his previous contract: a demand far over the usual move rise is written into the reason
        if (result.Keep && target.Player.WageGbp > 0 && result.WageUpperGbp is double asked
            && asked > target.Player.WageGbp * (WageStructure.MoveRaise + 0.3))
            result = result with { Reason = result.Reason + $"、前契約£{target.Player.WageGbp:N0}の{asked / target.Player.WageGbp:0.0}倍を希望（通常の移籍は{WageStructure.MoveRaise:0.00}倍）" };
        if (target.Ref != null && scope.Save != null && scope.Day.HasValue && scope == Ctx.Scope)
        {
            bool changed;
            lock (LatestAgentScreens)
            {
                if (!StillCurrent(LatestAgentScope)) LatestAgentScreens.Clear();
                LatestAgentScope = scope;
                var previous = LatestAgentScreens.GetValueOrDefault(target.Ref);
                LatestAgentScreens[target.Ref] = result;
                if (result.Status == "見送り") PassedScreens[(scope.Save, target.Ref)] = (scope.Day.Value, result);
                else if (result.Status == "候補に残す") PassedScreens.Remove((scope.Save, target.Ref));
                changed = previous?.Status != result.Status || previous?.Reason != result.Reason
                    || previous?.Advice?.Interest != result.Advice?.Interest
                    || !(previous?.Advice?.Wants ?? new List<string>()).SequenceEqual(result.Advice?.Wants ?? new List<string>());
            }
            if (changed) AgentScreenChanged?.Invoke(target.Ref);
        }
        return result;
    }

    internal static bool FitsStarPromise(double? playerLevel)
    {
        if (!SquadEval.Fresh || playerLevel is not > 0 || !double.IsFinite(playerLevel.Value)) return false;
        var active = SquadEval.Last.Where(row => !Departures.Gone(row.Id)).ToList();
        return active.Count >= 11 && active.All(row => row.Level > 0 && double.IsFinite(row.Level))
            && playerLevel >= active.Max(row => row.Level);
    }

    internal static AgentScreen EvaluateAgent(string squadReason, ContractRenewals.AgentAdvice advice, double wageRoom,
        double euroRate, string group = null, bool starEligible = false, double? wageCap = null)
    {
        AgentScreen Hold(string reason) => new("保留", reason, advice);
        AgentScreen Pass(string reason) => new("見送り", reason, advice);
        if (advice == null) return Hold("代理人の回答を確認できない");
        if (advice.Refuses || advice.Interest.Contains("興味なし") || advice.Interest.Contains("興味がない"))
            return Pass("選手に加入の意思がない");
        // a DoF strong at player recruitment (hidden 選手獲得 14+) goes on and persuades him; others wait
        if (advice.Interest == "きわめて微妙" && !SdJudgement.Current.PersuadesLukewarm) return Hold("加入への関心が低い");

        var (lower, upper) = RequestedWage(advice, euroRate);
        if (lower is not > 0 || upper is not > 0 || !double.IsFinite(wageRoom))
            return Hold("希望週給を比較できない");
        double minimum = lower.Value, maximum = upper.Value;
        if (minimum > wageRoom)
            return Pass($"希望週給の下限 £{minimum:N0} が給与枠 £{wageRoom:N0} を超える");
        // the wage structure: the role he comes in for caps his wage; the finances above stay first
        string signingRole = WageStructure.RoleOfSigning(squadReason);
        string structure = "";
        if ((wageCap ?? WageStructure.Cap(signingRole)) is double structureCap)
        {
            if (minimum > structureCap)
                return Pass(structureCap > WageStructure.Cap(signingRole)
                    ? $"希望週給の下限 £{minimum:N0} が、予算に余裕がある時の控えの上限 £{structureCap:N0}（主力の週給の中央値）を超える"
                    : $"希望週給の下限 £{minimum:N0} が給与体系を崩す（{WageStructure.Describe(signingRole)}）");
            if (maximum > structureCap) structure = $"、給与体系で上限£{structureCap:N0}（{signingRole}の帯）";
            maximum = Math.Min(maximum, structureCap);
        }

        string role = advice.PlayingTime;
        var (cups, star, starter, rotation, depth) = PlayingTimeRoles.AgentDemand(role);
        // every demand was laid out and none is about playing time: no promise to fit, he takes what the squad gives
        bool noDemand = role == null && advice.Detailed;
        bool cover = squadReason == Verdict.DepthSigningReason;
        bool keeperCover = cover && group == "GK";
        bool keeperRole = group == "GK" && ContractRenewals.HasKeeperCoverRole(role);
        bool youth = PlayingTimeRoles.MatchesAgent(role, "有望");
        if (cover && (starter || star || keeperCover && rotation))
            return Pass(keeperCover ? "正GKが残るため、控え・カップ戦要員の条件のみ" : "先発確約はできない。ローテーション以下の条件が必要");
        if (star && squadReason == Verdict.UpgradeReason) return Pass("層の強化でスター待遇は確約しない");
        if (star && !starEligible) return Pass("スター選手の希望。チーム全体で最上位になる根拠を確認できない");
        if (starter && !Verdict.AsStarter(squadReason))
            return Pass(star ? "スター選手の扱いを希望。SDの評価で現在の一番手を上回らない" : "先発を希望。SDの評価で現在の一番手を上回らない");
        if (rotation && !depth && squadReason == "控えとして計算できる")
            return Pass("継続的な出場を希望。編成上は控え");
        if (maximum > wageRoom) return Hold($"希望週給の上限 £{maximum:N0} が給与枠 £{wageRoom:N0} を超える");
        // the cups are less than a first-choice keeper gets, and what the keeper behind him is signed for
        if (cups && group != "GK") return Hold("カップ戦での先発の要望を判断できない");
        var promise = AgentPromises.Against(advice, group);
        if (promise.Broken != null) return Pass(promise.Broken);
        if (promise.Unknown != null) return Hold(promise.Unknown);
        if (!starter && !rotation && !depth && !noDemand && !keeperRole && !youth) return Hold("希望する出場機会を確認できない");
        // the contract talk can only promise a role the app can match: a bid that would stop there is not sent
        if (!noDemand && (keeperCover ? !keeperRole : !keeperRole && !youth
            && !PlayingTimeRoles.Labels.Any(label => ContractRenewals.MatchesAcquisitionRole(star ? ContractRenewals.StarApproval(role) : role, label))))
            return Hold("希望する出場機会を契約の起用区分に対応づけられない");
        return new("候補に残す", $"希望週給 £{minimum:N0}〜£{maximum:N0}{structure}、" + (noDemand ? "出場機会の要望なし（全要望を確認）" : "起用方針に合う"), advice, maximum);
    }
}
