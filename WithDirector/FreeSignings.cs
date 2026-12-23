using System.Text.Json;

namespace WithDirector;

// 無所属への契約提示: a free agent has no club to bid to, so the SD goes straight to his contract, by the
// same talks as after an agreed fee (ContractRenewals.OfferForAcquisition). What the club pays at once (loyalty bonus,
// agent fee) has to fit in the transfer budget, the wage in the wage room.
internal static class FreeSignings
{
    const string FileName = "free-signings.json";
    internal const string Preparing = "予備交渉", Offered = "提示中", Unconfirmed = "照合待ち", JoinedLater = "加入予定", Closed = "終了";
    const int TriesPerGroup = 3;
    const int PrepareDays = 3, ReplyDays = 5;

    internal sealed class Row
    {
        public long Id { get; set; }
        public string Name { get; set; }
        public string Group { get; set; }
        public bool DepthSigning { get; set; }
        public string Side { get; set; } // as in Negotiation.Deal
        public DateTime Opened { get; set; }
        public DateTime Since { get; set; } // the day this stage began
        public double WageLimitGbp { get; set; }
        public double UpfrontGbp { get; set; }
        public double EstimateGbp { get; set; }
        public string PlayingTime { get; set; }
        public string Status { get; set; }
        public DateTime? Ended { get; set; }
        public string Note { get; set; }
        public bool PromiseProposed { get; set; }
        public bool PromiseEndAttempted { get; set; }
        public int RoleRefusals { get; set; }
        public DateTime? RoleRefusalDay { get; set; }
        public string AcceptedRole { get; set; }
        public int ContractRefusals { get; set; }
        public DateTime? ContractRefusalDay { get; set; }
        public long SourceClub { get; set; }
        public DateTime? ContractEnd { get; set; }
        public long? ActivityId { get; set; }
        public double CompensationGbp { get; set; }
        internal string Kind => SourceClub == 0 ? "無所属の契約" : "事前契約";
    }

    static (string Save, List<Row> Rows) s_cache;

    static List<Row> Rows
    {
        get
        {
            if (Ctx.SaveKey is not string save) return null;
            if (s_cache.Save == save) return s_cache.Rows;
            try
            {
                var path = SaveFiles.For(save, FileName);
                s_cache = (save, File.Exists(path) ? JsonSerializer.Deserialize<List<Row>>(File.ReadAllText(path)) ?? new() : new());
                return s_cache.Rows;
            }
            catch (Exception error) when (error is JsonException or IOException or UnauthorizedAccessException)
            {
                Log.Error("無所属の契約の台帳：", error);
                return null;
            }
        }
    }

    static bool Store()
    {
        if (Ctx.SaveKey is not string save || Rows is not { } rows) return false;
        try
        {
            SaveFiles.WriteText(SaveFiles.For(save, FileName), JsonSerializer.Serialize(rows, Game.Json));
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Log.Error("無所属の契約の台帳の保存：", error);
            return false;
        }
    }

    // rows of this save as of today (one dated later belongs to a later day of the career than the loaded one)
    static IEnumerable<Row> Current
        => (Rows ?? new()).Where(row => Ctx.CurrentGameDay is DateTime day && row.Opened <= day);

    static IEnumerable<Row> Live => Current.Where(row => row.Status != Closed);
    static IEnumerable<Row> Sent => Live.Where(row => row.Status is Offered or Unconfirmed or JoinedLater);

    static bool NextSeason(DateTime? end) => Ctx.CurrentGameDay is DateTime day && end >= Planner.SeasonStart(day, 1).AddDays(-1);
    internal static bool Open(string group, string side = null)
        => Live.Any(row => row.Group == group && SquadEval.SamePlace(row.Side, side) && !NextSeason(row.ContractEnd));
    internal static bool Pursuing(long playerId) => Live.Any(row => row.Id == playerId);
    internal static IEnumerable<long> PursuedIds(DateTime deadline) =>
        Live.Where(row => !(row.ContractEnd > deadline)).Select(row => row.Id);
    // held only once the contract is out: the talks before it are checked against the room themselves
    internal static double ReservedWeeklyGbp => Sent.Sum(row => row.WageLimitGbp);
    internal static double ReservedFeeGbp => Sent.Sum(row => row.UpfrontGbp);
    internal static IEnumerable<double?> Commitments => Sent.Select(row => (double?)row.EstimateGbp);

    static bool TriedRecently(long playerId, DateTime day)
        => Current.Any(row => row.Id == playerId && (day - (row.Ended ?? row.Opened)).TotalDays < Settings.Current.offerRetryDays);

    internal static bool FutureOpening(string position, DateTime? end)
        => Ctx.CurrentGameDay is DateTime day && end >= Planner.SeasonStart(day, 1).AddDays(-1)
            && SquadEval.Fresh && SquadEval.Needs.Any(need => need.SeasonIndex == 1 && !need.Injury
                && SquadEval.NeedMatchesPosition(need, position));

    static string ProtectCurrentNeeds(Finance.State money, string group, DateTime? end, double upfront, double wage)
    {
        if (!NextSeason(end) || SquadEval.SeasonNeeds.Count == 0 || !SquadEval.Needs.Any(need => need.SeasonIndex == 1
            && Transfers.NormalizeOfferGroup(need.Group) == group)) return null;
        var room = AcquisitionBudget.For(money, group);
        double fees = upfront + room.FeeReservations * TransferCurrency.DisplayRate;
        double weekly = wage;
        foreach (var needs in SquadEval.SeasonNeeds.GroupBy(need => (Group: Transfers.NormalizeOfferGroup(need.Group), Side: SquadEval.SideOf(need))))
        {
            if (Negotiation.AgreedIn(needs.Key.Group, false, needs.Key.Side) || Negotiation.AgreedIn(needs.Key.Group, true, needs.Key.Side)) continue;
            var starterGaps = Deadline.StarterGaps();
            if (!starterGaps.Contains(group) && starterGaps.Contains(needs.Key.Group)) continue; // already reserved in room
            var options = Transfers.CachedCandidates().Where(target => !target.InquiryOnly && target.Verdict.Verdict is Verdict.Sign or Verdict.Stretch
                && needs.Any(need => SquadEval.NeedMatchesPosition(need, target.Player.Position)))
                .Select(target => (Fee: Verdict.Money(target.Player.ValueText, upper: false) * TransferCurrency.DisplayRate,
                    Wage: target.Player.WageGbp * Verdict.WageRaise))
                .Where(option => option.Fee > 0 && option.Wage > 0).OrderBy(option => option.Fee + option.Wage * 52).ToList();
            if (options.Count == 0) return $"{SquadEval.PlaceName(needs.Key.Group, needs.Key.Side)}の今季補強費が未確認。事前契約を保留";
            fees += options[0].Fee.Value;
            weekly += options[0].Wage;
        }
        return fees > money.TransferBudget || weekly > room.WageForOffer ? "今季の要補強に必要な移籍金・週給を確保できない" : null;
    }

    static IEnumerable<Row> Breakdowns(long playerId) => Current.Where(row => row.Id == playerId
        && Negotiation.InCurrentWindow(row.Ended) && (row.PromiseEndAttempted || row.Note == "FMで契約交渉終了を確認"
            || row.Note?.EndsWith("：拒否", StringComparison.Ordinal) == true || row.Note?.EndsWith("：契約拒否", StringComparison.Ordinal) == true));

    internal static bool BrokeDown(long playerId) => playerId > 0 && Breakdowns(playerId).Any();

    // who the SD would offer a contract to for a position: those who cover it, and those he wants outright
    internal static IEnumerable<Transfers.Target> Candidates(IEnumerable<Transfers.Target> targets, string group, bool urgent)
    {
        var score = Transfers.OfferScore(Transfers.CachedCandidates());
        return targets.Where(target => !target.InquiryOnly
                && (target.Player.Unemployed == true || Verdict.PreContractEnd(target.Player, Ctx.CurrentGameDay) != null)
                && Transfers.OfferGroup(target.Player.Position) == group
                && (SquadEval.ActiveNeeds.Any(need => !need.Injury && SquadEval.NeedMatchesPosition(need, target.Player.Position))
                    || FutureOpening(target.Player.Position, Verdict.PreContractEnd(target.Player, Ctx.CurrentGameDay)))
                && (target.Verdict.Verdict == Verdict.Sign || target.Verdict.Verdict == Verdict.Stretch && (urgent || SquadEval.SigningNeeded(target.Player.Position))
                    || Verdict.FreeCover(target.Player) && target.Verdict.Verdict is not (Verdict.Pass or Verdict.ScoutFirst))
                && Planner.Id(target.Ref) is long id && id > 0 && !Departures.Gone(id) && !Negotiation.Pursuing(id))
            .OrderBy(target => Transfers.BrokeDown(target)).ThenByDescending(target => Verdict.RecruitmentRank(target.Player))
            .ThenByDescending(score);
    }

    static void Record(Row row, string result, string reason)
    {
        if (Ctx.SaveKey is string save && Ctx.CurrentGameDay is DateTime day)
            NegotiationLog.Record(save, day, $"free:{row.Id}:{row.Opened:yyyyMMdd}", row.Name, row.Kind, result, reason);
    }

    static void Close(Row row, DateTime day, string result, string note)
    {
        (row.Status, row.Ended, row.Note) = (Closed, day, note);
        Store();
        Log.Add($"{row.Kind}：{row.Name} → {result}：{note}");
        Record(row, result, note);
    }

    // every game day: contracts waiting for the player's answer
    internal static async Task Daily()
    {
        var scope = Ctx.Scope;
        if (Game.ReadOnly || scope.Day is not DateTime day) return;
        if (!Live.Any()) return;
        var squad = await ContractRenewals.SquadIds();
        if (squad == null || scope != Ctx.Scope) return;
        var direct = await Negotiation.ActiveOutgoingOffers(Sent.Where(row => row.SourceClub > 0).Select(row => row.Id));
        if (scope != Ctx.Scope) return;
        foreach (var row in Live.ToList())
        {
            if (squad.Contains(row.Id)) { Close(row, day, "加入", "自クラブの選手になった"); continue; }
            if (row.Status == Preparing) continue; // the offer round goes on with it
            if (row.SourceClub > 0 && direct?.GetValueOrDefault(row.Id) is { } activity
                && activity.SellerId == row.SourceClub && (row.ActivityId == null || row.ActivityId == activity.Id))
            {
                if (row.ActivityId == null) { row.ActivityId = activity.Id; Store(); }
                if (activity.Status?.EndsWith(Negotiation.JoinsLater, StringComparison.Ordinal) == true)
                {
                    if (row.Status != JoinedLater)
                    {
                        (row.Status, row.Since) = (JoinedLater, day);
                        Store();
                        Record(row, JoinedLater, $"FM移籍活動 #{activity.Id}：{activity.Status}");
                    }
                    continue;
                }
            }
            if (row.ActivityId is long offerId)
            {
                var previous = await Negotiation.ReadOwnOffer(row.Id, offerId);
                if (scope != Ctx.Scope) return;
                if (previous?.SellerId == row.SourceClub && previous.Status is "拒否" or "契約拒否" or "撤回" or "取消")
                {
                    Close(row, day, "終了", $"FM移籍活動 #{offerId}：{previous.Status}");
                    continue;
                }
            }
            var agent = await ContractRenewals.ReadDirectContract(row.Id);
            if (agent == null || scope != Ctx.Scope) continue;
            if (row.SourceClub > 0 && agent.CurrentClub == OfferPolicy.TransferActivityId(agent.Reference, "1130527075"))
            {
                Close(row, day, "加入", "FMの契約先が自クラブに変わった");
                continue;
            }
            if (row.Status == JoinedLater) continue;
            bool sent = await ContractRenewals.HasSentAcquisitionOffer(agent.Reference);
            if (scope != Ctx.Scope) return;
            if (sent)
            {
                if (row.Status != Offered) { (row.Status, row.Since) = (Offered, day); Store(); }
                continue;
            }
            if (row.SourceClub > 0)
            {
                if (direct == null) continue;
                if (!agent.Unemployed && agent.CurrentClub > 0 && agent.CurrentClub != row.SourceClub)
                    Close(row, day, "終了", "FMの契約先が他クラブに変わった");
                else if (await ContractRenewals.HasEndedAcquisitionPromises(agent.Reference) && scope == Ctx.Scope)
                    Close(row, day, "終了", "FMで契約交渉終了を確認");
                continue;
            }
            if (!agent.Unemployed)
            {
                // signed: by us (the squad list catches up) or by someone else
                if ((day - row.Since).TotalDays >= ReplyDays) Close(row, day, "終了", "無所属ではなくなった。自クラブの加入は確認できない");
                continue;
            }
            if (agent.Willing == true && agent.ReadOnly == false)
            {
                // the talks are open again: he answered with other terms
                (row.Status, row.Since) = (Preparing, day);
                Store();
                Log.Add($"無所属の契約：{row.Name}との交渉が開いている。次のオファー処理で条件を見直す");
                continue;
            }
            if ((day - row.Since).TotalDays >= ReplyDays) Close(row, day, "終了", "FMで交渉が続いていない（拒否・取消）");
        }
    }

    internal static async Task<string> Send(long? onlyPlayer, ISet<string> onlyGroups, Func<Task<bool>> stillCurrent)
    {
        if (Ctx.CurrentGameDay is not DateTime day || Rows == null || !SquadEval.Fresh) return null;
        var results = new List<string>();
        foreach (var row in Live.Where(row => row.Status == Preparing && (onlyPlayer == null || row.Id == onlyPlayer)
                     && (onlyGroups == null || onlyGroups.Contains(row.Group))).ToList())
        {
            if (!await stillCurrent()) return Report();
            if ((day - row.Since).TotalDays >= PrepareDays) { Close(row, day, "見送り", row.Note ?? "正式な提示まで進めない"); continue; }
            results.Add(await Negotiate(row, day, stillCurrent));
        }

        var urgent = Departures.Urgent();
        var needs = SquadEval.ActiveNeeds.Concat(SquadEval.Needs.Where(need => need.SeasonIndex == 1)).Where(need => !need.Injury)
            .GroupBy(need => Transfers.NormalizeOfferGroup(need.Group))
            .Where(group => onlyGroups == null || onlyGroups.Contains(group.Key))
            .OrderByDescending(group => urgent.Contains(group.Key)).ThenBy(group => WindowPlan.Order(group.Key))
            .SelectMany(group => SquadEval.Sides(group).Select(side => (Group: group.Key, Side: side))).ToList();
        if (needs.Count == 0) return Report();
        var targets = (await Transfers.Candidates()).Where(target => onlyPlayer == null || Planner.Id(target.Ref) == onlyPlayer).ToList();
        var outgoing = await Negotiation.PlayersWithOffers(targets.Where(target =>
            Verdict.PreContractEnd(target.Player, day) != null).Select(target => Planner.Id(target.Ref)));
        if (outgoing == null && onlyPlayer == null) Transfers.LeaveRound();
        var clock = System.Diagnostics.Stopwatch.StartNew();
        foreach (var (group, side) in needs)
        {
            foreach (var target in Candidates(targets, group, urgent.Contains(group))
                         .Where(target => side == null || SquadEval.MatchesSide(side, target.Player.Position))
                         .Where(target => NextSeason(Verdict.PreContractEnd(target.Player, day))
                             ? !Live.Any(row => row.Group == group && SquadEval.SamePlace(row.Side, side) && NextSeason(row.ContractEnd)) && FutureOpening(target.Player.Position, Verdict.PreContractEnd(target.Player, day))
                             : !Open(group, side) && !LoanBids.Open(group, side) && !Negotiation.HasOpenIn(group, true, side) && !Negotiation.HasOpenIn(group, false, side))
                         .Where(target => target.Player.Unemployed == true || outgoing?.Contains(Planner.Id(target.Ref)) == false)
                         .Where(target => !TriedRecently(Planner.Id(target.Ref), day) && !Negotiation.EndedRecently(Planner.Id(target.Ref), day))
                         .Take(TriesPerGroup))
            {
                if (clock.Elapsed.TotalSeconds > 60) return Report();
                bool depth = SquadEval.SigningForDepth(target.Player.Position);
                // A free reserve should not pre-empt a viable first-team signing with terms already checked.
                if (onlyPlayer == null && depth && !Verdict.ClearFirstChoice(target.Player)
                    && !NextSeason(Verdict.PreContractEnd(target.Player, day)))
                {
                    var ready = targets.Where(t => !t.InquiryOnly && Transfers.OfferGroup(t.Player.Position) == group
                        && t.Player.Unemployed != true && t.Verdict.Verdict == Verdict.Sign && Verdict.RecruitmentRank(t.Player) > Verdict.RecruitmentRank(target.Player)
                        && Transfers.RecentAgentScreen(t.Ref)?.Keep == true).ToList();
                    if (ready.Count > 0)
                    {
                        var money = await Finance.Read();
                        if (!await stillCurrent()) return Report();
                        if (ready.Any(t => Transfers.OfferBlock(t, money) == null
                            && Transfers.Unrealistic(t, Transfers.RecentAgentScreen(t.Ref), money) == null)) continue;
                    }
                }
                // the depth waits for the first choices, unless the window plan covers it cheaply anyway
                if (!await stillCurrent()) return Report();
                var (opened, text) = await Offer(target, group, side, depth, day, stillCurrent);
                if (text != null) { if (opened) results.Add(text); else Log.Add(text); }
                if (opened) break;
            }
        }
        return Report();
        string Report() => results.Count(text => text != null) == 0 ? null : string.Join(" / ", results.Where(text => text != null));
    }

    // (talks opened, what to say)
    static async Task<(bool, string)> Offer(Transfers.Target target, string group, string side, bool depth, DateTime day, Func<Task<bool>> stillCurrent)
    {
        string name = target.Player.Name;
        long id = Planner.Id(target.Ref);
        bool free = target.Player.Unemployed == true;
        long source = free ? 0 : Planner.Id(target.Player.ContractClubRef);
        var end = free ? null : Verdict.PreContractEnd(target.Player, day);
        string kind = free ? "無所属の契約" : "事前契約";
        (bool, string) Hold(string why) => (false, $"{kind}：{name}。{why}");
        if (Verdict.DepthBlock(target.Player) is string insufficient) return Hold(insufficient);
        if (SigningFitness.ReportBlock(target.Player) is string medical) return Hold(medical);
        if (RegistrationSlots.DeadlineSigningBlock(id, target.Player, end) is string blocked) return Hold(blocked);
        var agent = await ContractRenewals.ReadDirectContract(id);
        if (agent == null || !agent.Matches(source, end)) return Hold("FMで契約元・契約満了日を確認できない");
        if (!agent.CanNegotiate || !free && (!agent.TransferTalks || !await ContractRenewals.HasDirectContractAction(agent.Reference)))
            return Hold("FMで契約交渉が可能な状態を確認できない");
        if (await ContractRenewals.HasSentAcquisitionOffer(agent.Reference)) return Hold("FMに返事待ちの提示がある");
        var money = await Finance.Read();
        var room = AcquisitionBudget.For(money, group);
        if (!room.CanSpend) return Hold("財政：" + string.Join("、", money.Warnings));
        // a player without a club can be signed on any day
        var screen = await Transfers.ScreenAgent(target, money, anytime: true);
        if (!screen.Keep) return Hold(screen.Reason);
        string role = screen.Advice.PlayingTime;
        if (PlayingTimeRoles.AgentDemand(role).Star) return Hold("スター待遇の要望には応じない");
        string playingTime = Transfers.RoleTerms(role, depth ? Verdict.DepthReason(target.Player, role) : target.Verdict.Reason, group, depth);
        // the most the SD pays him: what his agent asks for, or FM's own draft when the agent names no figure
        if (await ContractRenewals.DraftEstimate(agent.Reference, group, screen.WageUpperGbp) is not { } estimate)
            return Hold("契約の下書きから費用を確認できない");
        var directTerms = free ? (Start: (DateTime?)null, Compensation: (double?)0)
            : await ContractRenewals.DirectContractTerms(agent.Reference);
        if (!free && (directTerms.Start is not DateTime starts || starts < end))
            return Hold("現契約の満了以降に加入する条件をFMで確認できない");
        if (directTerms.Compensation is not double fee) return Hold("FMで補償金を確認できない");
        double wage = screen.WageUpperGbp ?? estimate.Wage;
        if (Breakdowns(id).Any(row => row.PlayingTime == playingTime && row.WageLimitGbp == wage && row.UpfrontGbp == estimate.Upfront + fee))
            return Hold(Transfers.RepeatReason);
        if (ProtectCurrentNeeds(money, group, end, estimate.Upfront + fee, wage) is string reserve) return Hold(reserve);
        if (wage > room.WageForOffer) return Hold($"週給£{wage:N0}が枠を超える（{room.WageBasis}）");
        double transferRoom = money.TransferBudget - room.FeeReservations * TransferCurrency.DisplayRate;
        if (estimate.Upfront + fee > transferRoom) return Hold($"契約金・代理人報酬・補償金£{estimate.Upfront + fee:N0}が移籍予算に収まらない");
        if (AcquisitionBudget.AcquisitionCostBlock(Settings.Current.acquisitionCostLimitGbp, estimate.Total + fee,
                AcquisitionBudget.CostCommitments()) is string over) return Hold(over);
        if (await SigningFitness.Check(id) is string injury) return Hold(injury);
        if (!await stillCurrent()) return (false, null);
        var row = new Row
        {
            Id = id, Name = name, Group = group, Side = side, DepthSigning = depth, Opened = day, Since = day, WageLimitGbp = wage,
            UpfrontGbp = estimate.Upfront + fee, EstimateGbp = estimate.Total + fee, PlayingTime = playingTime, Status = Preparing,
            SourceClub = source, ContractEnd = end, CompensationGbp = fee,
        };
        // recorded before anything is sent: an unclear step is checked in FM, never started twice
        Rows.Add(row);
        if (!Store()) { Rows.Remove(row); return Hold("送信記録を保存できない"); }
        return (true, await Negotiate(row, day, stillCurrent));
    }

    static async Task<string> Negotiate(Row row, DateTime day, Func<Task<bool>> stillCurrent)
    {
        if (WindowPlan.AcquisitionHold(row.Group, row.Id, row.ContractEnd) is string blocked)
            return $"{row.Kind}：{row.Name}。{blocked}";
        var agent = await ContractRenewals.ReadDirectContract(row.Id);
        if (agent == null || !agent.Matches(row.SourceClub, row.ContractEnd))
            return $"{row.Kind}：{row.Name}の契約状態を確認できない";
        var deal = new Negotiation.Deal
        {
            ExpectedStart = row.ContractEnd, Player = row.Name, Group = row.Group, Side = row.Side, DepthSigning = row.DepthSigning, ApprovedPlayingTime = row.PlayingTime,
            ApprovedContractWageGbp = row.WageLimitGbp, AgreedFeeGbp = row.CompensationGbp, VerifiedEstimateGbp = row.EstimateGbp,
            AcquisitionPromiseProposed = row.PromiseProposed,
            AcquisitionPromiseEndAttempted = row.PromiseEndAttempted,
            AcquisitionRoleRefusals = row.RoleRefusals, AcquisitionRoleRefusalDay = row.RoleRefusalDay, AcceptedRole = row.AcceptedRole,
            ContractRefusals = row.ContractRefusals, ContractRefusalDay = row.ContractRefusalDay,
        };
        bool sending = false;
        async Task<bool> Eligible() => await stillCurrent() && row.Status == Preparing
            && WindowPlan.AcquisitionHold(row.Group, row.Id, row.ContractEnd) == null
            && (await ContractRenewals.ReadDirectContract(row.Id)) is { } live && live.Reference == agent.Reference
            && live.Matches(row.SourceClub, row.ContractEnd) && (row.SourceClub == 0 || live.TransferTalks);
        async Task<string> CheckUpfront(double contract)
        {
            var terms = row.SourceClub == 0 ? (Start: (DateTime?)null, Compensation: (double?)0)
                : await ContractRenewals.DirectContractTerms(agent.Reference);
            if (row.SourceClub > 0 && (terms.Start is not DateTime starts || starts < row.ContractEnd))
                return "現契約の満了以降に加入する条件を再確認できない。";
            double? fee = terms.Compensation;
            if (fee != row.CompensationGbp) return "FMの補償金が変わったか確認できない。";
            var money = await Finance.Read();
            var budget = AcquisitionBudget.For(money, row.Group);
            double total = contract + fee.Value;
            if (!budget.CanSpend || !double.IsFinite(total) || total < 0
                || total > money.TransferBudget - budget.FeeReservations * TransferCurrency.DisplayRate)
                return "契約金・代理人報酬・補償金が現在の移籍予算に収まらない。";
            if (ProtectCurrentNeeds(money, row.Group, row.ContractEnd, total, row.WageLimitGbp) is string reserve) return reserve;
            row.UpfrontGbp = total;
            return null;
        }
        bool Keep(string state)
        {
            var before = (row.Status, row.Since);
            (row.Status, row.Since) = (state == Negotiation.AwaitingPlayerResponse ? Offered : Unconfirmed, day);
            if (!Store())
            {
                (row.Status, row.Since) = before;
                return false;
            }
            sending = true;
            return true;
        }
        bool Promise(bool ending)
        {
            if (ending) row.PromiseEndAttempted = true; else row.PromiseProposed = true;
            return Store();
        }
        string result;
        try { result = await ContractRenewals.OfferForAcquisition(deal, agent.Reference, Eligible, Keep, Promise, () => { }, CheckUpfront); }
        catch (Exception error) { result = (sending ? "送信結果が不明：" : "交渉が進まない：") + error.Message; }
        (row.RoleRefusals, row.RoleRefusalDay, row.PromiseProposed, row.AcceptedRole, row.ContractRefusals, row.ContractRefusalDay)
            = (deal.AcquisitionRoleRefusals, deal.AcquisitionRoleRefusalDay, deal.AcquisitionPromiseProposed, deal.AcceptedRole,
                deal.ContractRefusals, deal.ContractRefusalDay);
        row.Note = result;
        Store();
        Record(row, row.Status, result);
        return $"{row.Kind}：{row.Name}（{row.Group}）：{result}";
    }
}
