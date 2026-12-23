using System.Text.RegularExpressions;

namespace WithDirector;

// The club's answer to a loan inquiry (card 87, 「…期限付移籍交渉を希望している」; seen): its terms are in the
// negotiation draft, 承諾 and 撤回 are the message's buttons. A counter needs the talk that the message's
// 「オファーを確認」 opens (event 0x1F on the message's SpeakTo, recorded); the draft is then lowered and
// sent with 「オファー」.
internal static partial class LoanBids
{
    const int PlayedFee = 1817201990, BenchFee = 1816415558, PlayedShare = 2003264805, BenchShare = 1816418128, PlayingTime = 1819177076;
    const int LowestShare = 50;
    // the cover promise as each list names it: outfield players, then goalkeepers (Chevalier, Tottenham)
    static readonly string[] CoverRoles = { "バックアッパー", "控えゴールキーパー", "バックアップ" };

    sealed record Terms(double Weekly, string Monthly, double MonthlyShown, double Upfront, bool Over, string Role,
        double Obligation, double Option, List<string> Base, string RoleRef);

    static async Task<Dictionary<string, object>> Fields(string reference, params string[] names)
    {
        var (result, _) = await Game.Rpc(new { op = "var", name = "loanReply", refText = reference },
            new { op = "read", timeout = 5, paths = names.Select(name => "@loanReply." + name).ToArray() });
        return (result.LastOrDefault() as Dictionary<string, object>)
            ?.ToDictionary(row => row.Key[(row.Key.IndexOf('.') + 1)..], row => row.Value) ?? new();
    }

    static string ClauseOf(IEnumerable<string> references, int type)
    {
        var found = references.Where(item => item.Contains($"1131180905:{type},", StringComparison.Ordinal)).ToList();
        return found.Count == 1 ? OfferPolicy.RefBody(found[0]) : null;
    }

    static double? CashOf(Dictionary<string, object> fields)
        => (fields.GetValueOrDefault("TransferOfferClauseCashValue") as Dictionary<string, object>)?.GetValueOrDefault("ptvl") as double?;

    // null when anything the decision needs cannot be read
    static async Task<Terms> ReadTerms(string session)
    {
        var draft = await Fields(session, "TransferOfferType", "TotalMonthlyBudgetCostValueString", "TransferBudgetCostValue",
            "TransferBudgetIsOfferOverBudget", "TransferOfferLoanBaseOptions", "TransferOfferLoanAdditionalClauses",
            "TransferOfferLoanFutureLoanToBuyFees");
        if (draft.GetValueOrDefault("TransferOfferType") is not (double)Loan
            || draft.GetValueOrDefault("TotalMonthlyBudgetCostValueString") is not string monthly
            || Negotiation.MaxMoney(monthly) is not double shown || TransferCurrency.ToPounds(monthly, shown) is not double pounds
            || pounds < 0 || draft.GetValueOrDefault("TransferBudgetCostValue") is not double upfront || upfront < 0
            || draft.GetValueOrDefault("TransferBudgetIsOfferOverBudget") is not bool over
            || draft.GetValueOrDefault("TransferOfferLoanBaseOptions") is not List<object> basics
            || draft.GetValueOrDefault("TransferOfferLoanAdditionalClauses") is not List<object> clauses) return null;

        string roleRef = ClauseOf(clauses.OfType<string>(), PlayingTime), role = null;
        if (roleRef != null)
        {
            role = (await Fields(roleRef, "TransferOfferClauseDropdownValue")).GetValueOrDefault("TransferOfferClauseDropdownValue") as string;
            if (role == null) return null;
        }
        // a purchase the loan binds us to counts as money spent; an option costs nothing until it is taken
        double obligation = 0, option = 0;
        foreach (var item in (draft.GetValueOrDefault("TransferOfferLoanFutureLoanToBuyFees") as List<object>)?.OfType<string>()
                     ?? Enumerable.Empty<string>())
        {
            var fee = await Fields(OfferPolicy.RefBody(item), "Description", "TransferOfferClauseCashValue");
            if (fee.GetValueOrDefault("Description") is not string label || CashOf(fee) is not double cash) return null;
            if (label.Contains("義務", StringComparison.Ordinal)) obligation += Math.Max(0, cash);
            else option += Math.Max(0, cash);
        }
        return new(pounds * 12 / 52, monthly, pounds, upfront, over, role, obligation, option, basics.OfType<string>().ToList(), roleRef);
    }

    // the row of a clause's list that matches, picked as the screen picks it (event 0x7C)
    static async Task<bool> PickRow(string clause, Func<double, string, bool> match)
    {
        var list = (await Fields(clause, "TransferOfferClauseDropdownValueSelectionList"))
            .GetValueOrDefault("TransferOfferClauseDropdownValueSelectionList") as List<object>;
        var rows = list?.OfType<Dictionary<string, object>>().Where(row => row.GetValueOrDefault("726j") is not true)
            .Select(row => row.GetValueOrDefault("RowD") as Dictionary<string, object> ?? row)
            .Where(row => row.GetValueOrDefault("ptvl") is double number && row.GetValueOrDefault("qvJ6") is string label
                && match(number, label)).ToList();
        if (rows is not { Count: 1 }) return false;
        await Game.Rpc(new { op = "var", name = "loanPick", refText = clause },
            new { op = "event", id = "0000007C", target = "@loanPick", data = new { newrecord = rows[0] } },
            new { op = "wait", ms = 600 });
        return (await Fields(clause, "TransferOfferClauseDropdownValue")).GetValueOrDefault("TransferOfferClauseDropdownValue") as string
            == rows[0]["qvJ6"] as string;
    }

    static Task<bool> SetLoanRole(Terms terms, bool starter)
        => terms.RoleRef == null ? Task.FromResult(false)
            : PickRow(terms.RoleRef, (_, label) => starter ? RoleFits(true, label) : CoverRoles.Contains(PlayingTimeRoles.Normalize(label)));

    // what one side (played / on the bench) costs a month: its fee plus our share of his wage
    sealed record Side(string FeeRef, string ShareRef, double Fee, int Share, double FullWage)
    {
        internal double Monthly => Fee + FullWage * Share / 100;
    }

    // From the side's own clauses, in pounds. His whole wage comes from the share's label (「100% (£30,500/週)」): the
    // draft's monthly total is rounded, and working back from it left the counter over its own target (Casadó).
    static async Task<Side> ReadSide(Terms terms, int feeType, int shareType)
    {
        string feeRef = ClauseOf(terms.Base, feeType), shareRef = ClauseOf(terms.Base, shareType);
        if (feeRef == null || shareRef == null) return null;
        var label = (await Fields(shareRef, "TransferOfferClauseDropdownValue")).GetValueOrDefault("TransferOfferClauseDropdownValue") as string;
        var match = Regex.Match(label ?? "", @"^(\d+)%\s*[（(]([^）)]*)/週");
        if (!match.Success || !int.TryParse(match.Groups[1].Value, out int share) || share <= 0
            || Negotiation.MaxMoney(match.Groups[2].Value) is not double shown
            || TransferCurrency.ToPounds(match.Groups[2].Value, shown) is not double weekly
            || CashOf(await Fields(feeRef, "TransferOfferClauseCashValue")) is not double fee) return null;
        return new(feeRef, shareRef, Math.Max(0, fee), share, weekly * 52 / 12 * 100 / share);
    }

    // Lowers one side until its month fits: first the share of his wage, then the monthly fee.
    static async Task<bool> Lower(Terms terms, int feeType, int shareType, double targetMonthly)
    {
        if (await ReadSide(terms, feeType, shareType) is not Side side) return false;
        int lowered = side.Share;
        while (lowered - 10 >= LowestShare && side.Fee + side.FullWage * lowered / 100 > targetMonthly) lowered -= 10;
        double paid = side.Fee;
        if (paid + side.FullWage * lowered / 100 > targetMonthly)
            paid = Math.Floor((targetMonthly - side.FullWage * lowered / 100) / 500) * 500;
        if (paid < 0 || paid == 0 && side.Fee > 0) return false;
        if (lowered != side.Share && !await PickRow(side.ShareRef, (number, _) => number == lowered)) return false;
        return paid == side.Fee || await OfferClauses.SetCash(side.FeeRef, paid);
    }

    // the dearer of the two sides, a month
    static async Task<double?> DearerSide(Terms terms)
        => await ReadSide(terms, PlayedFee, PlayedShare) is Side played && await ReadSide(terms, BenchFee, BenchShare) is Side bench
            ? Math.Max(played.Monthly, bench.Monthly) : null;

    static bool Save(Bid old, Bid changed)
    {
        int at = Rows?.IndexOf(old) ?? -1;
        if (at < 0) return false;
        Rows[at] = changed;
        if (Store()) return true;
        Rows[at] = old;
        return false;
    }

    static string s_held;

    static void Hold(Bid bid, string why)
    {
        string line = $"期限付移籍：{bid.Name}（{bid.Club}）の返事に返答していない。{why}。FMで確認";
        if (line == s_held) return;
        s_held = line;
        Log.Add(line);
        Record(bid, "保留", why);
    }

    // 承諾 and 撤回 are the message's own buttons. Retry only after FM still shows the same unanswered notice.
    static async Task Respond(Bid bid, Bid next, Inbox.Item item, string button, string reason, Func<Inbox.Item, bool> match)
    {
        var scope = Ctx.Scope;
        var recorded = next with { AnsweredNotice = item.Id };
        if (!Save(bid, recorded)) { Hold(bid, "返答の記録を保存できない"); return; }
        string sent = await Inbox.Respond(item.Id, button, match);
        if (scope != Ctx.Scope) return;
        if (sent != "対応済" && await Inbox.ReadResponseState(item) == false && scope == Ctx.Scope)
        {
            if (Save(recorded, bid)) OfferPolicy.Recheck();
            Hold(bid, $"「{button}」の送信後もFMで返答待ち（{sent}）");
            return;
        }
        Log.Add($"期限付移籍：{bid.Name}（{bid.Club}）へ{button}。{reason}。{sent}");
        Record(recorded, button, reason);
    }

    static long ReplySeller(Inbox.Item item) => item.OfferSellerRef > 0 ? item.OfferSellerRef : item.OfferClubRef;

    internal static bool IsLoanReplyNotice(Inbox.Item item, Bid bid)
        => item is { Card: 87, Kind: 40, Id: > 0, CanRespond: true, Responded: false }
            && item.OfferPlayerRef == bid.Id && ReplySeller(item) is > 0 and var seller && (bid.SellerId <= 0 || seller == bid.SellerId)
            && !string.IsNullOrWhiteSpace(bid.Club) && !string.IsNullOrWhiteSpace(bid.Name)
            && (item.Title?.StartsWith(bid.Club + "、", StringComparison.Ordinal) == true
                && (item.Body?.StartsWith($"{bid.Club}は、{bid.Name}の", StringComparison.Ordinal) == true
                    || item.Title.Contains(bid.Name, StringComparison.Ordinal))
                && (item.Body?.Contains("期限付移籍", StringComparison.Ordinal) == true || item.Body?.Contains("期限付き移籍", StringComparison.Ordinal) == true)
                // 「Jarošの契約交渉行われる」 (Liverpool, Tottenham): a loan counter with a fee to buy him later,
                // no club in the title and no word of a loan. The refs name the player and the lender; the body names
                // both; no transfer bid for him is out. The draft's own type is read before any answer (ReadTerms).
                || item.OfferSellerRef > 0 && !Negotiation.Pursuing(bid.Id)
                && item.Body?.StartsWith(bid.Club + "は", StringComparison.Ordinal) == true
                && item.Body.Contains(bid.Name, StringComparison.Ordinal))
            && item.Buttons.Count(label => label == "承諾") == 1 && item.Buttons.Count(label => label == "撤回") == 1;

    const string OpenTalks = "契約交渉を開始", DropTalks = "交渉を打ち切る";

    static string Unwanted(Bid bid)
    {
        if (!SquadEval.Fresh) return null;
        var needs = SquadEval.SeasonNeeds.Where(need => Transfers.NormalizeOfferGroup(need.Group) == bid.Group
            && SquadEval.SamePlace(SquadEval.SideOf(need), bid.Side)).ToList();
        if (bid.Starter && SquadContinuity.PromiseHold(bid.Group, "先発レギュラー") is string hold) return hold;
        if (needs.Count == 0) return $"{SquadEval.PlaceName(bid.Group, bid.Side)}は今季の補強の対象から外れた";
        if (needs.Any(need => need.Starter) != bid.Starter)
            return bid.Starter ? $"{SquadEval.PlaceName(bid.Group, bid.Side)}の先発補強が解消した" : $"{SquadEval.PlaceName(bid.Group, bid.Side)}は先発レギュラーが必要で、打診は控えとしての条件";
        return null;
    }

    // 「Juventus、Zhegrovaへの各種オファーを承諾」 (card 25, seen): several clubs' offers were accepted, ours
    // among them, and the buyer opens the talks or leaves them
    static bool IsAcceptedNotice(Inbox.Item item, Bid bid)
        => item.Card == 25 && item.Id > 0 && item.CanRespond && !item.Responded
            && item.Buttons.Contains(OpenTalks) && item.Buttons.Contains(DropTalks)
            && item.Title?.Contains("オファーを承諾", StringComparison.Ordinal) == true
            && item.Title.Contains(bid.Name.Split(' ')[^1], StringComparison.Ordinal)
            && item.Body?.Contains(bid.Club, StringComparison.Ordinal) == true;

    // FM also uses the normal transfer agreement card for an incoming loan.
    // Match the saved loan offer number before considering any club/player action.
    internal static bool MatchesLoanAgreement(Inbox.Item item, Bid bid, OfferPolicy.ActivityOffer offer)
        => item is { Id: > 0, Card: 82 or 60, CanRespond: true, Responded: false }
            && bid.Status is Offered or Unconfirmed && bid.Id > 0 && bid.Id == item.OfferPlayerRef
            && offer is { Id: > 0, BuyerId: > 0, SellerId: > 0, Status: "契約" }
            && offer.Id == bid.OfferId && offer.PlayerId == bid.Id && offer.SellerId == bid.SellerId
            && (item.OfferSellerRef <= 0 || item.OfferSellerRef == offer.SellerId)
            && (item.OfferSellerRef <= 0 || item.OfferClubRef <= 0 || item.OfferClubRef == offer.BuyerId)
            && item.Buttons.Count(label => label == OpenTalks) == 1;

    internal static async Task<bool> HandleLoanAgreement(Inbox.Item item)
    {
        var scope = Ctx.Scope;
        var bids = Live.Where(b => b.Id == item.OfferPlayerRef).ToList();
        if (bids.Count == 0) return false;
        if (Game.ReadOnly || !Transfers.AcquisitionEnabled || bids.Count != 1 || Negotiation.Pursuing(item.OfferPlayerRef)) return true;
        var bid = bids[0];
        if (bid.AnsweredNotice == item.Id || bid.Status == Joining) return true;
        var offers = await Negotiation.ActiveOutgoingOffers(new[] { bid.Id });
        if (scope != Ctx.Scope) return true;
        var offer = offers?.GetValueOrDefault(bid.Id);
        if (!MatchesLoanAgreement(item, bid, offer))
        {
            Hold(bid, "期限付移籍の合意通知とオファー番号・所属元・契約段階を照合待ち");
            return true;
        }
        await AnswerAccepted(bid, item, offer);
        return true;
    }

    // the talks are opened only while the position is still wanted
    static async Task AnswerAccepted(Bid bid, Inbox.Item item, OfferPolicy.ActivityOffer agreement = null)
    {
        if (!Transfers.AcquisitionEnabled || !SquadEval.Fresh || Ctx.CurrentGameDay is not DateTime day) return;
        var scope = Ctx.Scope;
        string unwanted = Unwanted(bid);
        bool wanted = unwanted == null;
        if (wanted && WindowPlan.AcquisitionHold(bid.Group, bid.Id, agreed: agreement != null) is string blocked) { Hold(bid, blocked); return; }
        string button = wanted ? OpenTalks : DropTalks;
        bool Match(Inbox.Item other) => other.Id == item.Id && other.Buttons.Count(label => label == button) == 1
            && (agreement == null ? IsAcceptedNotice(other, bid) : MatchesLoanAgreement(other, bid, agreement));
        if (!Match(item)) { Hold(bid, $"通知の「{button}」を確認できない"); return; }
        string done = await Inbox.Respond(item.Id, button, other => scope == Ctx.Scope && Transfers.AcquisitionEnabled && Match(other));
        if (scope != Ctx.Scope) return;
        bool answered = done == "対応済" || await Inbox.ReadResponseState(item) == true;
        if (scope != Ctx.Scope) return;
        if (!answered)
        {
            Hold(bid, $"承諾の通知に「{button}」を返せない（{done}）");
            return;
        }
        string why = wanted ? $"{bid.Group}の補強が必要なので{button}" : $"{unwanted ?? $"{bid.Group}は補強の対象から外れた"}ので{button}";
        if (!wanted) { Finish(bid, day, "撤回", why); return; }
        if (!Save(bid, bid with { AnsweredNotice = item.Id, Note = why, MissingSince = null }))
            Hold(bid, "契約交渉開始済み。台帳への保存失敗");
        Log.Add($"期限付移籍：{bid.Name}（{bid.Club}）→ {why}（{done}）");
        Record(bid, "交渉開始", why);
    }

    static async Task Answer(Bid bid, Inbox.Item item)
    {
        if (!Transfers.AcquisitionEnabled || item.Id <= 0 || item.Id == bid.AnsweredNotice
            || Ctx.CurrentGameDay is not DateTime day) return;
        var scope = Ctx.Scope;
        var (top, _) = await Game.Rpc(new { op = "read", timeout = 4, paths = new[] { "human", "human.Club" } });
        var human = top.FirstOrDefault() as Dictionary<string, object>;
        var context = Regex.Match(human?.GetValueOrDefault("human") as string ?? "", @"1198877028:(\d+),");
        long own = Planner.Id(human?.GetValueOrDefault("human.Club") as string);
        long seller = ReplySeller(item);
        bool Match(Inbox.Item other) => IsLoanReplyNotice(other, bid)
            && Negotiation.IsReplyToBid(other, bid.Id, seller, own, bid.Name, bid.Club);
        if (scope != Ctx.Scope || !context.Success || own <= 0 || seller <= 0 || !Match(item)) { Hold(bid, "どの打診の返事か確認できない"); return; }
        // a loan no longer wanted is withdrawn, not left unanswered (FM waits on it): the position left this season's
        // needs, or nobody there is a regular and he is not one the SD would start (Knauff's reply held
        // after W left the plan; Osula, a fringe forward, asked for where a starter is wanted)
        if (Unwanted(bid) is string gone)
        {
            await Respond(bid, bid with { Status = Closed, Ended = day, Note = gone }, item, "撤回", gone, Match);
            return;
        }
        if (WindowPlan.AcquisitionHold(bid.Group, bid.Id) is string blocked) { Hold(bid, blocked); return; }
        string player = $"825307168:28,1198877028:{context.Groups[1].Value},1685218662:{bid.Id}";
        var session = await Transfers.SessionRef(player, $"825307168:28,1198877028:{context.Groups[1].Value},1685218662:{seller}");
        if (session == null) { Hold(bid, "交渉の下書きを特定できない"); return; }
        var terms = await ReadTerms(session);
        if (terms == null) { Hold(bid, "相手の条件を読み取れない"); return; }
        var money = await Finance.Read();
        if (!money.Known || scope != Ctx.Scope) { Hold(bid, "財政を読み取れない"); return; }

        var lens = SdJudgement.Current;
        var room = AcquisitionBudget.For(money, bid.Group);
        // this bid's own reservation is given back before its new terms are measured
        double weeklyRoom = room.WageForOffer + bid.WeeklyGbp;
        double ceiling = Math.Min(weeklyRoom, WageCeiling(bid.Starter) ?? weeklyRoom);
        double feeRoom = money.TransferBudget - room.FeeReservations * TransferCurrency.DisplayRate + bid.FeeGbp;
        bool fits = room.CanSpend && !terms.Over && terms.Upfront + terms.Obligation <= feeRoom;
        bool roleFits = RoleFits(bid.Starter, terms.Role);
        bool within = fits && roleFits && terms.Weekly <= ceiling;
        string purpose = bid.Starter ? "先発補強" : "控え補強";
        string theirs = $"相手の条件 月の負担{terms.Monthly}、移籍予算から£{terms.Upfront:N0}"
            + (terms.Obligation > 0 ? $"、買取義務£{terms.Obligation:N0}" : terms.Option > 0 ? $"、買取オプション£{terms.Option:N0}" : "")
            + (terms.Role != null ? $"、出場時間の約束 {terms.Role}" : "");
        var accepted = bid with { Status = Offered, WeeklyGbp = terms.Weekly, FeeGbp = terms.Upfront + terms.Obligation };

        if (within && (bid.WeeklyGbp <= 0 || terms.Weekly <= bid.WeeklyGbp * lens.LoanStretch))
        {
            await Respond(bid, accepted, item, "承諾", $"{theirs}。当方の提示に近く、{purpose}の予算と起用条件に収まる", Match);
            return;
        }
        string failed = null;
        if (fits && bid.Counters < lens.Rounds && terms.Weekly <= ceiling * lens.CounterReach)
        {
            double target = Math.Min(ceiling, bid.WeeklyGbp > 0 ? bid.WeeklyGbp : ceiling);
            var (dispatched, why) = await SendCounter(bid, item, session, terms, target, Match);
            if (dispatched) return;
            failed = why;
        }
        if (within)
        {
            await Respond(bid, accepted, item, "承諾",
                $"{theirs}。{purpose}の予算と起用条件に収まる（{(failed == null ? "対案の回数は使い切った" : "対案は書けない：" + failed)}）", Match);
            return;
        }
        // a withdrawal cannot be taken back: a counter the app could not write is left to the manager
        if (failed != null) { Hold(bid, $"{theirs}。対案を送れない：{failed}"); return; }
        string refuse = !room.CanSpend ? "財政：" + string.Join("、", money.Warnings)
            : !fits ? "移籍予算に収まらない"
            : !roleFits ? $"出場時間の約束（{terms.Role ?? "なし"}）が{purpose}の条件に合わない"
            : $"週負担が{purpose}の上限£{ceiling:N0}を超える";
        await Respond(bid, bid with { Status = Closed, Ended = day, Note = refuse }, item, "撤回", $"{theirs}。{refuse}", Match);
    }

    // (dispatched, why not)
    static async Task<(bool, string)> SendCounter(Bid bid, Inbox.Item item, string session, Terms terms, double target,
        Func<Inbox.Item, bool> match)
    {
        var scope = Ctx.Scope;
        if (!await Inbox.OpenReplyTalk(item, session)) return (false, "返事の交渉を開けない");
        var (buttons, advice) = await Transfers.SessionButtons(session);
        if (buttons.Count(label => label == "オファー") != 1) return (false, $"「オファー」がない（{string.Join("／", buttons)}）");
        // this talk is our own bid: a draft left in it is a counter the app did not get to send (a restart in the
        // middle of one, Chevalier/PSG: the reply stayed unanswered and FM could not go on). Take it back.
        if (!await Clean(session))
        {
            await Revert(session);
            if (!await Clean(session)) return (false, "編集中の下書きがある");
            Log.Add($"期限付移籍：{bid.Name}（{bid.Club}）の送れなかった下書きを戻して、対案を作り直す");
        }
        bool sent = false;
        try
        {
            // what stands in the draft now is what gets rewritten: a draft taken back need not read like the reply did
            // (Chevalier came back with 正ゴールキーパー where PSG had asked for バックアップ)
            var draft = await ReadTerms(session);
            if (draft == null) return (false, "下書きを読み取れない");
            if (!RoleFits(bid.Starter, draft.Role) && !await SetLoanRole(draft, bid.Starter))
                return (false, "出場時間の約束を直せない");
            // FM shows the month rounded: the share that gives our own offer back must not be missed by the rounding
            double targetMonthly = target * 52 / 12 * 1.01;
            if (draft.Weekly > target && (!await Lower(draft, PlayedFee, PlayedShare, targetMonthly)
                    || !await Lower(draft, BenchFee, BenchShare, targetMonthly)))
                return (false, "給与率と月額を下げられない");
            var after = await ReadTerms(session);
            double? dearer = after != null && draft.Weekly > target ? await DearerSide(after) : null;
            if (after == null || after.Over || (dearer ?? after.MonthlyShown) > targetMonthly * 1.005
                || draft.Weekly > target && dearer == null
                || !RoleFits(bid.Starter, after.Role)
                || after.Upfront > terms.Upfront + 0.5 || after.Obligation > terms.Obligation + 0.5
                || after.Weekly >= terms.Weekly && RoleFits(bid.Starter, terms.Role))
                return (false, $"書いた条件を読み戻せない（読み戻した月の負担 {after?.Monthly ?? "取得不可"}、出場時間の約束 {after?.Role ?? "なし"}）");
            // the exact month where the sides were lowered; the draft's total is a rounded one
            double weekly = dearer is double month ? month * 12 / 52 : after.Weekly;
            (buttons, _) = await Transfers.SessionButtons(session);
            int send = buttons.IndexOf("オファー");
            if (send < 0 || buttons.LastIndexOf("オファー") != send || scope != Ctx.Scope) return (false, "「オファー」を特定できない");
            var countered = bid with { Status = Unconfirmed, Counters = bid.Counters + 1, AnsweredNotice = item.Id,
                WeeklyGbp = weekly, FeeGbp = after.Upfront + after.Obligation };
            if (!Save(bid, countered)) return (false, "送信記録を保存できない");
            sent = true;
            try { await Transfers.Press(session, send); }
            catch (Exception error) { Log.Error($"期限付移籍の対案の送信結果が不明：{bid.Name}。", error); }
            bool confirmed = await OfferPolicy.PollReply(async () =>
            {
                var items = await Inbox.List();
                return items.Any(other => other.Id == item.Id && match(other)) ? null : true;
            });
            if (confirmed) Replace(countered, countered with { Status = Offered });
            string reason = $"月の負担 {terms.Monthly} → {after.Monthly}、出場時間 {after.Role ?? "なし"} で対案（{countered.Counters}/{SdJudgement.Current.Rounds}回目）";
            Log.Add($"期限付移籍：{bid.Name}（{bid.Club}）へ{reason}{(confirmed ? "。FMで送信確認" : "。FMで照合待ち")}");
            Record(countered, "対案", reason);
            return (true, null);
        }
        finally { if (!sent && scope == Ctx.Scope) await Revert(session); }
    }
}
