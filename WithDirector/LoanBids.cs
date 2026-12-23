using System.Text.Json;

namespace WithDirector;

// 期限付移籍の打診: for the positions the window
// plan covers by a loan, the SD offers for a player his club does not use as a regular. The offer is FM's own: the
// session switched to a loan (event 0x21 data 3, recorded), the DoF's proposed terms, 「オファー」. Sent only
// if the monthly burden fits the wage room and the intended starter or cover role. A draft not sent is put back
// (event 0x78). A club's counter is answered by the SD (LoanBids.Reply.cs).
internal static partial class LoanBids
{
    const string FileName = "loan-bids.json";
    const string LogKind = "期限付移籍の打診";
    internal const string Offered = "提示中", Unconfirmed = "照合待ち", Joining = "加入予定", Closed = "終了", Joined = "FMで成立";
    const string MissingActivity = "FMの移籍活動から消えた（拒否・取消・期限切れ）";
    const int Loan = 3, Permanent = 1;
    const int TriesPerGroup = 5;
    const double ProposedWageShare = 0.9; // the share of his wage the DoF's loan proposals ask the borrower to pay

    internal sealed record Bid(long Id, string Name, string Club, string Group, DateTime Opened, double WeeklyGbp, double FeeGbp,
        string Status, DateTime? Ended, string Note, bool ReplyReported, int Counters = 0, long AnsweredNotice = 0,
        long OfferId = 0, long SellerId = 0, DateTime? MissingSince = null, bool Starter = false, string Side = null);

    static (string Save, List<Bid> Rows) s_cache;

    // loans agreed for the group whose player has not joined yet
    internal static IEnumerable<long> JoiningIn(string group, ISet<long> here)
        => Rows?.Where(bid => bid.Status == Joining && bid.Group == group && !here.Contains(bid.Id)).Select(bid => bid.Id) ?? Array.Empty<long>();

    internal static IEnumerable<long> SigningIds()
        => Rows?.Where(bid => bid.Status == Joining || bid.Status == Closed && bid.Note == Joined).Select(bid => bid.Id) ?? Array.Empty<long>();

    static List<Bid> Rows
    {
        get
        {
            if (Ctx.SaveKey is not string save) return new();
            if (s_cache.Save == save) return s_cache.Rows;
            try
            {
                var path = SaveFiles.For(save, FileName);
                s_cache = (save, File.Exists(path) ? JsonSerializer.Deserialize<List<Bid>>(File.ReadAllText(path)) ?? new() : new());
                return s_cache.Rows;
            }
            catch (Exception error) when (error is JsonException or IOException or UnauthorizedAccessException)
            {
                Log.Error("期限付移籍の台帳：", error);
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
            Log.Error("期限付移籍の台帳の保存：", error);
            return false;
        }
    }

    // a bid of this save as of today (one dated later belongs to a later day of the career than the loaded one)
    static IEnumerable<Bid> Current
        => (Rows ?? new()).Where(bid => Ctx.CurrentGameDay is DateTime day && bid.Opened <= day);

    static IEnumerable<Bid> Breakdowns(long playerId) => Current.Where(bid => bid.Id == playerId
        && Negotiation.InCurrentWindow(bid.Ended) && bid.Note is "FMの移籍活動で確認（拒否）" or "FMの移籍活動で確認（契約拒否）");

    internal static bool BrokeDown(long playerId) => playerId > 0 && Breakdowns(playerId).Any();

    static IEnumerable<Bid> Live => Current.Where(bid => bid.Status != Closed);

    internal static bool Open(string group, string side = null) => Live.Any(bid => bid.Group == group && SquadEval.SamePlace(bid.Side, side));
    internal static bool OpenStarter(string group, string side = null) => Live.Any(bid => bid.Group == group && SquadEval.SamePlace(bid.Side, side) && bid.Starter);
    internal static bool Pursuing(long playerId) => Live.Any(bid => bid.Id == playerId);
    internal static IEnumerable<long> PursuedIds() => Live.Select(bid => bid.Id);
    internal static double ReservedWeeklyGbp => Live.Sum(bid => bid.WeeklyGbp);
    internal static double ReservedFeeGbp => Live.Sum(bid => bid.FeeGbp);

    internal static double? ReplacementCost(string group, DateTime day, DateTime end)
        => Live.Where(bid => bid.Group == group && bid.Starter && bid.Opened <= day && bid.WeeklyGbp > 0)
            .Select(bid => (double?)(bid.FeeGbp + bid.WeeklyGbp * (end - day).TotalDays / 7)).Min();

    static bool TriedRecently(long playerId, DateTime day)
        => Current.Any(bid => bid.Id == playerId && (day - (bid.Ended ?? bid.Opened)).TotalDays < Settings.Current.offerRetryDays);

    static double? MedianStarterWage()
    {
        var wages = SquadEval.Last.Where(player => player.Role == "主力" && player.WageGbp > 0).Select(player => player.WageGbp)
            .OrderBy(wage => wage).ToList();
        return Statistics.Median(wages);
    }

    static bool StarterLoan(string position)
        => SquadEval.Fresh && SquadEval.SeasonNeeds.Any(need => need.Starter && SquadEval.NeedMatchesPosition(need, position));

    static double? WageCeiling(bool starter) => starter ? WageStructure.Cap("主力") : MedianStarterWage();

    static bool RoleFits(bool starter, string role)
        => starter ? PlayingTimeRoles.LoanRank(role) == 1 : !PlayingTimeRoles.IsRegular(role);

    // The draft gives the actual fee, wage share and compulsory purchase cost for a loan.
    internal static IEnumerable<Transfers.Target> Candidates(IEnumerable<Transfers.Target> targets, string group)
    {
        double? coverWage = WageCeiling(false), starterWage = WageCeiling(true);
        return targets.Where(target => !target.InquiryOnly && Transfers.OfferGroup(target.Player.Position) == group
                && target.Verdict.Verdict != Verdict.ScoutFirst && SigningFitness.ReportBlock(target.Player) == null
                && Verdict.MatchBlock(target.Player) == null
                // a position with no regular: a loan only of one the SD would sign as a starter, not a stopgap backup
                && (StarterLoan(target.Player.Position) ? target.Verdict.Verdict is Verdict.Sign or Verdict.Stretch : Verdict.LoanCover(target.Player))
                && Planner.Id(target.Ref) is long id && id > 0 && !Departures.Gone(id) && !Negotiation.Pursuing(id)
                && !(!target.Player.ListedForLoan && !Verdict.TransferListed(target.Player)
                    && (StarterLoan(target.Player.Position) ? starterWage : coverWage) is double wage
                    && target.Player.WageGbp * ProposedWageShare > wage))
            .OrderBy(Transfers.BrokeDown).ThenByDescending(target => target.Player.ListedForLoan)
            // the club's own listing and 余剰人員 (rank 3) before a listing at the player's request
            .ThenByDescending(target => target.Player.TransferStatus == "可" || target.Player.ClubRoleRank == 3)
            .ThenByDescending(target => Verdict.LoanRank(target.Player)).ThenBy(target => target.Player.Age);
    }

    static void Record(Bid bid, string result, string reason)
    {
        if (Ctx.SaveKey is string save && Ctx.CurrentGameDay is DateTime day)
            NegotiationLog.Record(save, day, $"loanbid:{bid.Id}:{bid.Opened:yyyyMMdd}", bid.Name, LogKind, result, reason);
    }

    static void Replace(Bid old, Bid changed)
    {
        int at = Rows?.IndexOf(old) ?? -1;
        if (at < 0) return;
        Rows[at] = changed;
        Store();
    }

    // every game day: what FM still shows, replies waiting for the SD, and who has joined
    internal static async Task Daily()
    {
        var scope = Ctx.Scope;
        if (Game.ReadOnly || scope.Day is not DateTime day) return;
        var tracked = Current.GroupBy(bid => bid.Id).Select(group => group.MaxBy(bid => bid.Opened))
            .Where(bid => bid.Status != Closed || bid.Note == MissingActivity && bid.OfferId > 0).ToList();
        if (tracked.Count == 0) return;
        var inbox = await Inbox.Recent();
        if (scope != Ctx.Scope) return;
        var live = tracked.Where(bid => bid.Status != Closed).ToList();
        var shown = await Negotiation.ActiveOutgoingOffers(live.Select(bid => bid.Id));
        if (scope != Ctx.Scope) return;
        var squad = live.Count == 0 ? null : await ContractRenewals.SquadIds();
        if (scope != Ctx.Scope) return;
        foreach (var bid in tracked)
        {
            if (squad?.Contains(bid.Id) == true) { Finish(bid, day, "加入", "加入"); continue; }
            var replies = bid.Status == Joining ? new() : inbox.Where(item => IsLoanReplyNotice(item, bid)).DistinctBy(item => item.Id).ToList();
            if (replies.Count > 0)
            {
                if (replies.Count != 1) { Hold(bid, "期限付移籍の返答を1件に特定できない"); continue; }
                var reply = replies[0];
                if (reply.Id == bid.AnsweredNotice) continue;
                var current = bid with { Status = Offered, Ended = null, Note = null, ReplyReported = true, MissingSince = null };
                if (current != bid && !Save(bid, current)) { Hold(bid, "返答待ちを台帳に戻せない"); continue; }
                if (!bid.ReplyReported || bid.Status == Closed)
                {
                    Log.Add($"期限付移籍：{bid.Name}（{bid.Club}）の返事が届いた");
                    Record(current, "返事あり", $"{bid.Club}から返事");
                }
                await Answer(current, reply);
                if (scope != Ctx.Scope) return;
                continue;
            }
            if (bid.Status == Closed) continue;
            // the lender has accepted ours among others and FM waits: the SD answers, not the manager
            var accepted = bid.Status == Joining ? new() : inbox.Where(item => IsAcceptedNotice(item, bid)).ToList();
            if (accepted.Count == 1)
            {
                await AnswerAccepted(bid, accepted[0]);
                if (scope != Ctx.Scope) return;
                continue;
            }
            if (shown == null || squad == null) continue;
            var offer = shown.GetValueOrDefault(bid.Id);
            bool agreed = offer?.Status?.EndsWith(Negotiation.JoinsLater, StringComparison.Ordinal) == true;
            if (offer != null && !agreed)
            {
                if (bid.Status == Joining) continue;
                if (bid.SellerId > 0 && bid.SellerId != offer.SellerId) continue;
                var current = bid with { Status = Offered, ReplyReported = false, OfferId = offer.Id, SellerId = offer.SellerId, MissingSince = null };
                if (current != bid) Replace(bid, current);
                continue;
            }
            // gone from the list: an agreement for the next window is still readable under its number
            offer ??= await Negotiation.ReadOwnOffer(bid.Id, bid.OfferId);
            if (scope != Ctx.Scope) return;
            if (offer != null && bid.SellerId > 0 && offer.SellerId != bid.SellerId) continue;
            if (offer?.Status == "成立") { Finish(bid, day, "加入", Joined); continue; }
            if (offer?.Status is "拒否" or "契約拒否" or "撤回" or "取消")
            { Finish(bid, day, "終了", $"FMの移籍活動で確認（{offer.Status}）"); continue; }
            if (offer?.Status?.EndsWith(Negotiation.JoinsLater, StringComparison.Ordinal) == true)
            {
                if (bid.Status == Joining) continue;
                Log.Add($"期限付移籍：{bid.Name}（{bid.Club}）→ 合意（{offer.Status}）。このポジションはこれで埋まる扱い");
                Record(bid, Joining, offer.Status);
                Replace(bid, bid with { Status = Joining, OfferId = offer.Id, SellerId = offer.SellerId, Note = offer.Status, MissingSince = null });
                continue;
            }
            // A new reply can reach the inbox after a counter drops out of Transfer Activity.
            if (bid.MissingSince is not DateTime since) { Replace(bid, bid with { MissingSince = day }); continue; }
            if ((day - since).TotalDays < 3) continue;
            Finish(bid, day, "終了", bid.Status == Joining ? "合意していた加入がなくなった" : MissingActivity);
        }
    }

    static void Finish(Bid bid, DateTime day, string result, string note)
    {
        Log.Add($"期限付移籍：{bid.Name}（{bid.Club}）→ {note}");
        Record(bid, result, note);
        Replace(bid, bid with { Status = Closed, Ended = day, Note = note });
    }

    internal static async Task<string> Send(ISet<string> onlyGroups, Func<Task<bool>> stillCurrent)
    {
        if (Ctx.CurrentGameDay is not DateTime day || Rows == null) return null;
        // past the registration deadline no loan can come in: no probing
        if (!RegistrationSlots.WindowOpen) return null;
        var groups = WindowPlan.LoanGroups().Concat(Deadline.StarterGaps().Where(group => Deadline.SwitchDue(group))).Distinct()
            .Where(group => onlyGroups == null || onlyGroups.Contains(group))
            .SelectMany(group => SquadEval.SeasonNeeds.Where(need => Transfers.NormalizeOfferGroup(need.Group) == group).ToList() is { Count: > 0 } needs // a loan is for this season only
                ? SquadEval.Sides(needs).Select(side => (Group: group, Side: side)) : Enumerable.Empty<(string Group, string Side)>())
            .Where(place => place is var (group, side) && !Open(group, side) && !FreeSignings.Open(group, side) && !Negotiation.AgreedIn(group, false, side)
                && (!SdJudgement.Current.AvoidLoans && Deadline.SwitchDue(group, side) || !Negotiation.HasOpenIn(group, true, side) && !Negotiation.HasOpenIn(group, false, side))).ToList();
        if (groups.Count == 0) return null;
        var money = await Finance.Read();
        if (!AcquisitionBudget.CanSpend(money)) return null; // the purchase round reports the finances
        var targets = await Transfers.Candidates();
        var wanted = groups.ToDictionary(place => place, place => Candidates(targets, place.Group)
            .Where(target => SquadEval.SeasonNeeds.Any(need => SquadEval.NeedMatchesPosition(need, target.Player.Position)
                && SquadEval.SamePlace(SquadEval.SideOf(need), place.Side))
                && (place.Side == null || SquadEval.MatchesSide(place.Side, target.Player.Position))).ToList());
        var outgoing = await Negotiation.PlayersWithOffers(wanted.Values.SelectMany(list => list).Select(target => Planner.Id(target.Ref)));
        if (outgoing == null)
        {
            Transfers.LeaveRound();
            return "FMの移籍活動を確認できない。期限付移籍の打診は次の日付でやり直す。";
        }
        var results = new List<string>();
        var clock = System.Diagnostics.Stopwatch.StartNew();
        foreach (var group in groups)
        {
            if (wanted[group].Count == 0) { Log.Add($"期限付移籍：{SquadEval.PlaceName(group.Group, group.Side)}の貸出候補がいない"); continue; }
            if (wanted[group].Any(target => outgoing.Contains(Planner.Id(target.Ref)))) continue;
            foreach (var target in wanted[group].Where(target => !TriedRecently(Planner.Id(target.Ref), day)
                         && !Negotiation.EndedRecently(Planner.Id(target.Ref), day)).Take(TriesPerGroup))
            {
                if (clock.Elapsed.TotalSeconds > 60) return Report();
                if (!await stillCurrent()) return Report();
                var (done, text) = Pursuing(Planner.Id(target.Ref)) ? (false, null) : await Offer(target, group.Group, group.Side, day, stillCurrent);
                if (text != null) { if (done) results.Add(text); else Log.Add(text); }
                if (done) break;
            }
        }
        return Report();
        string Report() => results.Count == 0 ? null : string.Join(" / ", results);
    }

    static async Task<Dictionary<string, object>> Draft(string session)
    {
        string[] names = { "TransferOfferType", "CanMakeLoanOffer", "CanUndo", "TransferBudgetCostValue",
            "TotalMonthlyBudgetCostValueString", "TransferBudgetIsOfferOverBudget" };
        var (read, _) = await Game.Rpc(new { op = "var", name = "loanDraft", refText = session },
            new { op = "read", timeout = 5, paths = names.Select(name => "@loanDraft." + name).ToArray() });
        return (read.LastOrDefault() as Dictionary<string, object>)
            ?.ToDictionary(row => row.Key[(row.Key.IndexOf('.') + 1)..], row => row.Value) ?? new();
    }

    internal static async Task SetType(string session, int type)
        => await Game.Rpc(new { op = "var", name = "loanType", refText = session },
            new { op = "event", id = "00000021", target = "@loanType", data = type }, new { op = "wait", ms = 1200 });

    // a draft left as a loan is put back before a purchase is written into it
    internal static async Task<bool> EnsurePermanent(string session)
    {
        var draft = await Draft(session);
        if (draft.GetValueOrDefault("TransferOfferType") is not double type) return false;
        if (type == Permanent) return true;
        await SetType(session, Permanent);
        return (await Draft(session)).GetValueOrDefault("TransferOfferType") is (double)Permanent;
    }

    // no change of the director's own is waiting in this draft, so what the app writes there can be taken back
    internal static async Task<bool> Clean(string session) => (await Draft(session)).GetValueOrDefault("CanUndo") is false;

    // a draft the app wrote and did not send goes back to FM's own (event 0x78): left as it is, it would block later bids
    internal static async Task Revert(string session)
    {
        try
        {
            if ((await Draft(session)).GetValueOrDefault("CanUndo") is not true) return;
            await Game.Rpc(new { op = "var", name = "loanUndo", refText = session },
                new { op = "event", id = "00000078", target = "@loanUndo" }, new { op = "wait", ms = 800 });
        }
        catch (Exception error) { Log.Error("交渉の下書きを戻せない：", error); }
    }

    // (sent, what to say)
    static async Task<(bool, string)> Offer(Transfers.Target target, string group, string side, DateTime day, Func<Task<bool>> stillCurrent)
    {
        string name = target.Player.Name;
        bool starter = StarterLoan(target.Player.Position);
        if (starter && SquadContinuity.PromiseHold(group, "先発レギュラー") is string promise) return (false, promise);
        long id = Planner.Id(target.Ref);
        if (RegistrationSlots.DeadlineSigningBlock(id, target.Player) is string blocked)
            return (false, $"期限付移籍を打診しない：{name}。{blocked}");
        if (!await Transfers.UseContractClub(target)) return (false, $"期限付移籍を打診しない：{name}。所属元のクラブを確認できない");
        var session = await Transfers.SessionRef(target.Ref, target.ClubRef);
        if (session == null) return (false, null);
        var (buttons, _) = await Transfers.SessionButtons(session);
        if (buttons.Count == 0) return (false, $"期限付移籍を打診しない：{name}。交渉が開かない");
        var draft = await Draft(session);
        if (draft.GetValueOrDefault("CanMakeLoanOffer") is false) return Skip("FMで期限付移籍を打診できない");
        if (draft.GetValueOrDefault("CanMakeLoanOffer") is not true) return (false, $"期限付移籍を打診しない：{name}。打診できるか確認できない");
        if (draft.GetValueOrDefault("CanUndo") is not false) return (false, $"期限付移籍を打診しない：{name}。編集中の下書きがある");
        if (!await stillCurrent()) return (false, null);
        bool sent = false;
        try
        {
            await SetType(session, Loan);
            if ((await Draft(session)).GetValueOrDefault("TransferOfferType") is not (double)Loan)
                return (false, $"期限付移籍を打診しない：{name}。期限付移籍の下書きに切り替えられない");
            (buttons, var advice) = await Transfers.SessionButtons(session);
            foreach (var line in advice) Log.Add($"SDの助言（{name}・期限付移籍）：{line}");
            int proposal = buttons.FindIndex(button => button.EndsWith("の提案", StringComparison.Ordinal));
            if (proposal < 0)
            {
                // the DoF proposes no terms when he sees no deal to be had; the button is also gone when the draft
                // already holds them (seen), which shows as a monthly cost
                string unwilling = advice.FirstOrDefault(line => line.Contains("渋"));
                if (unwilling != null
                    || Negotiation.MaxMoney((await Draft(session)).GetValueOrDefault("TotalMonthlyBudgetCostValueString") as string) is not > 0)
                    return Skip("SDが貸出の条件を出さない" + (unwilling != null ? $"（{unwilling.TrimEnd('。')}）" : ""));
            }
            else if (!await Transfers.Press(session, proposal)) return (false, $"期限付移籍を打診しない：{name}。SDの提案条件を入れられない");

            var terms = await ReadTerms(session);
            if (terms == null)
                return (false, $"期限付移籍を打診しない：{name}。下書きの費用を確認できない");
            if (!RoleFits(starter, terms.Role))
            {
                if (!await SetLoanRole(terms, starter) || await ReadTerms(session) is not { } updated || !RoleFits(starter, updated.Role))
                    return Skip(starter ? "先発レギュラーの起用条件を設定できない" : "控えの起用条件を設定できない");
                terms = updated;
            }
            var money = await Finance.Read();
            var room = AcquisitionBudget.For(money, group);
            double? ceiling = WageCeiling(starter);
            double weeklyLimit = Math.Min(room.WageForOffer, ceiling ?? room.WageForOffer);
            double feeRoom = money.TransferBudget - room.FeeReservations * TransferCurrency.DisplayRate;
            double weekly = terms.Weekly, fee = terms.Upfront + terms.Obligation;
            if (room.CanSpend && !terms.Over && fee <= feeRoom && weeklyLimit > 0 && weekly > weeklyLimit)
            {
                double targetMonthly = weeklyLimit * 52 / 12;
                if (await Lower(terms, PlayedFee, PlayedShare, targetMonthly)
                    && await Lower(terms, BenchFee, BenchShare, targetMonthly)
                    && await ReadTerms(session) is { } reduced && RoleFits(starter, reduced.Role)
                    && await DearerSide(reduced) is double month)
                {
                    terms = reduced;
                    weekly = month * 12 / 52;
                    fee = terms.Upfront + terms.Obligation;
                }
            }
            string purpose = starter ? "先発補強" : "控え補強";
            string refuse = !room.CanSpend ? "財政：" + string.Join("、", money.Warnings)
                : terms.Over ? "FMが移籍予算超過と表示する条件"
                : fee > feeRoom ? "移籍予算に収まらない"
                : weekly > room.WageForOffer ? $"週あたりの負担£{weekly:N0}が週給の枠を超える（{room.WageBasis}）"
                : weekly > ceiling ? $"{purpose}の週負担£{weekly:N0}が役割別上限£{ceiling:N0}を超える"
                : null;
            if (Breakdowns(id).Any(previous => previous.WeeklyGbp == weekly && previous.FeeGbp == fee))
                return (false, $"期限付移籍を打診しない：{name}。{Transfers.RepeatReason}");
            var bid = new Bid(id, name, target.Player.Club, group, day, weekly, fee, Unconfirmed, null, null, false,
                SellerId: Planner.Id(target.ClubRef), Starter: starter, Side: side);
            if (refuse != null)
            {
                Rows.Add(bid with { Status = Closed, Ended = day, Note = refuse });
                Store();
                Record(bid, "見送り", refuse);
                return (false, $"期限付移籍を打診しない：{name}。{refuse}");
            }

            (buttons, _) = await Transfers.SessionButtons(session);
            int send = buttons.IndexOf("オファー");
            if (send < 0 || buttons.LastIndexOf("オファー") != send) return (false, $"期限付移籍を打診しない：{name}。「オファー」を特定できない");
            var existing = await Negotiation.ActiveOutgoingPlayers(new[] { id });
            if (existing == null || existing.Contains(id) || !await stillCurrent()) return (false, null);
            if ((WindowPlan.AcquisitionPriorityHold(group, target.Player.Position) ?? RegistrationSlots.DeadlineSigningBlock(id, target.Player)) is string full)
                return (false, $"期限付移籍を打診しない：{name}。{full}");
            if (await SigningFitness.Check(id) is string injury) return (false, $"期限付移籍を打診しない：{name}。{injury}");
            if (starter && (!await Negotiation.ClearForStarterLoan(group, side) || !await stillCurrent()))
                return (false, "先発ローンの条件確認済み。既存案件のFM状態を照合待ち");
            var final = await ReadTerms(session);
            if (final == null || final.Over || final.Role != terms.Role || final.Weekly != terms.Weekly
                || final.MonthlyShown != terms.MonthlyShown || final.Upfront != terms.Upfront || final.Obligation != terms.Obligation
                || final.Option != terms.Option || !final.Base.SequenceEqual(terms.Base) || !await stillCurrent()) return (false, null);
            (buttons, _) = await Transfers.SessionButtons(session);
            if (buttons.IndexOf("オファー") != send || buttons.LastIndexOf("オファー") != send) return (false, null);
            // recorded before it goes out: an unclear send is checked in FM, never repeated
            Rows.Add(bid);
            if (!Store()) { Rows.Remove(bid); return (false, $"期限付移籍を打診しない：{name}。送信記録を保存できない"); }
            sent = true;
            try { await Transfers.Press(session, send); }
            catch (Exception error) { Log.Error($"期限付移籍の送信結果が不明：{name}。", error); }
            string summary = $"{target.Player.Club}へ{SquadEval.PlaceName(group, side)}の{purpose}として打診。月の負担 {terms.Monthly}、移籍予算の負担£{fee:N0}";
            bool confirmed = await OfferPolicy.PollReply(async () =>
                (await Negotiation.ActiveOutgoingPlayers(new[] { id }))?.Contains(id) == true ? true : null);
            if (confirmed) Replace(bid, bid with { Status = Offered });
            Record(bid, confirmed ? Offered : Unconfirmed, summary);
            return (true, $"期限付移籍を打診：{name}（{summary}）{(confirmed ? "" : "。FMで照合待ち")}");
        }
        finally { if (!sent) await Revert(session); }

        // noted, so the next round asks someone else
        (bool, string) Skip(string why)
        {
            Rows.Add(new(id, name, target.Player.Club, group, day, 0, 0, Closed, day, why, false, Starter: starter, Side: side));
            Store();
            Record(Rows[^1], "見送り", why);
            return (false, $"期限付移籍を打診しない：{name}。{why}");
        }
    }
}
