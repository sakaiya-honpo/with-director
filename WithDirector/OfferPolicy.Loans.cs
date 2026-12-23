using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace WithDirector;

internal static partial class OfferPolicy
{
    enum LoanPhase { Unknown, Pending, WaitingForClub, Contract, Declined }

    static LoanPhase GetLoanPhase(string status, bool? requiresResponse) => (status, requiresResponse) switch
    {
        ("契約" or "承認", _) => LoanPhase.Contract,
        ("拒否" or "契約拒否", _) => LoanPhase.Declined,
        ("交渉済" or "交渉済み", false) => LoanPhase.WaitingForClub,
        ("オファー提示" or "交渉中" or "交渉済" or "交渉済み", true) => LoanPhase.Pending,
        _ => LoanPhase.Unknown,
    };

    static Decision FindPendingLoan(IEnumerable<Decision> rows, Decision selected)
    {
        // FM's edit session is per player and buying club. If it can refer to more than one offer, do not act.
        var expected = selected.LoanIdentity;
        if (expected is not { OfferId: > 0, BuyerId: > 0, SellerId: > 0 }) return null;
        var candidates = rows.Where(row => row.LoanSession != null
            && (expected with { OfferId = 0 }).Matches(row.LoanIdentity)).Take(2).ToList();
        return candidates.Count == 1 && expected.Matches(candidates[0].LoanIdentity)
            && candidates[0].LoanOffer == selected.LoanOffer ? candidates[0] : null;
    }

    static Task<LoanPhase> ReadLoanPhase(Decision row) => ReadReplyPhase(row.LoanOffer, row.LoanIdentity);

    static Task<bool> ConfirmLoanReply(Decision row, LoanPhase expected, bool declineSent = false)
        => ConfirmReply(row.Player, row.LoanOffer, row.LoanIdentity, expected, declineSent);

    // One offer about to be answered, read again with the player's other offers: their state (a club in contract talks)
    // is read, their drafts are not. Each answer read every other club's draft again (Lerma, ten loan offers, about
    // 6.5 s an answer).
    static readonly AsyncLocal<string> s_draftOnly = new();

    static async Task<List<Decision>> ReadForOffer(Decision selected)
    {
        s_draftOnly.Value = selected.LoanOffer;
        try { return await ReadTransferActivity(onlyPlayerId: selected.LoanPlayerId); }
        finally { s_draftOnly.Value = null; }
    }

    static async Task<List<Decision>> ReadTransferActivity(bool includeWaitingSales = false, long? onlyPlayerId = null,
        bool describeSales = false, bool includePendingSales = false)
    {
        var result = new List<Decision>();
        var activity = await ReadActivityIndex(outgoing: true);
        if (activity == null) return result;
        string ourClub = activity.Club;
        long contextId = activity.ContextId, managerId = activity.ManagerId, sellerId = Planner.Id(ourClub);
        foreach (var row in activity.Players)
        {
            long playerId = row.Id;
            if (onlyPlayerId.HasValue && onlyPlayerId.Value != playerId) continue;
            var player = await ReadActivityPlayer(activity, row, "Person.Name", "Person.Age", "TransferOffers");
            var entries = ActivityOfferReferences(activity, row, player);
            if (entries == null || player.GetValueOrDefault("Person.Name") is not string name) continue;
            var age = player.GetValueOrDefault("Person.Age") as double?;
            var squad = SquadEval.Last.FirstOrDefault(row => row.Id == playerId);
            foreach (string offerRef in entries)
            {
                var decision = await ReadOutgoingOffer(ourClub, contextId, managerId, sellerId, playerId, name, age, squad,
                    offerRef, includeWaitingSales, describeSales: describeSales,
                    includePendingSales: includePendingSales);
                if (decision != null) result.Add(decision);
            }
        }
        return result.Count > 0 ? result
            : await ReadHiddenOutgoingOffers(ourClub, contextId, managerId, sellerId, includeWaitingSales, onlyPlayerId,
                describeSales, includePendingSales);
    }

    static async Task<List<Decision>> ReadHiddenOutgoingOffers(string ourClub, long contextId, long managerId, long sellerId,
        bool includeWaitingSales, long? onlyPlayerId, bool describeSales, bool includePendingSales)
    {
        // The direction filter can hide every outgoing row. Memory is used only to find the ids to query in FM.
        // Nothing waiting for our answer: no offer to find there (the scan of FM's memory took about 2 s every review)
        if (!includeWaitingSales && !includePendingSales)
        {
            var (count, _) = await Game.Rpc(new { op = "read", timeout = 3,
                paths = new[] { "human.Club.TransferActivity.TransferOffersRequireResponseCountAll" } });
            if ((count.FirstOrDefault() as Dictionary<string, object>)?.GetValueOrDefault(
                "human.Club.TransferActivity.TransferOffersRequireResponseCountAll") is double waiting && waiting == 0) return new();
        }
        var memory = await Task.Run(Offers.ReadOurs);
        var candidates = memory.Where(offer => offer.Incoming && offer.Live && !offer.Dropped && offer.Id > 0
            && offer.SellerClubRefId == sellerId && offer.BuyerClubRefId > 0 && offer.BuyerClubRefId != sellerId
            && offer.PlayerRefId > 0 && (!onlyPlayerId.HasValue || offer.PlayerRefId == onlyPlayerId))
            .DistinctBy(offer => offer.Id).GroupBy(offer => offer.PlayerRefId);
        var result = new List<Decision>();
        foreach (var group in candidates)
        {
            long playerId = group.Key;
            var player = await ReadOffer($"825307168:28,1198877028:{contextId},1685218662:{playerId}",
                "Name", "Age", "ActiveTransferOffersList");
            if (player.GetValueOrDefault("@sdSale.Name") is not string name
                || player.GetValueOrDefault("@sdSale.ActiveTransferOffersList") is not List<object> active) continue;
            var activeBuyers = active.OfType<Dictionary<string, object>>()
                .Select(row => Planner.Id(row.GetValueOrDefault("16  ") as string)).Where(id => id > 0).ToHashSet();
            if (activeBuyers.Count == 0) continue;
            var age = player.GetValueOrDefault("@sdSale.Age") as double?;
            var squad = SquadEval.Last.FirstOrDefault(row => row.Id == playerId);
            foreach (var offer in group.Where(offer => activeBuyers.Contains(offer.BuyerClubRefId)))
            {
                string identity = $"825307168:134,1198877028:{contextId},1348620377:{managerId},1348825715:{playerId},1668052322:{sellerId},1768842360:{offer.Id}";
                var decision = await ReadOutgoingOffer(ourClub, contextId, managerId, sellerId, playerId, name, age, squad,
                    $"TransferActivityTransferOfferReference[{identity}]", includeWaitingSales,
                    offer.BuyerClubRefId, describeSales, includePendingSales);
                if (decision != null) result.Add(decision);
            }
        }
        return result;
    }

    static async Task<Decision> ReadOutgoingOffer(string ourClub, long contextId, long managerId, long sellerId,
        long playerId, string name, double? age, SquadEval.Player squad, string offerRef,
        bool includeWaitingSales, long? expectedBuyer = null, bool describeSales = false, bool includePendingSales = false)
    {
        var offer = await ReadActivityOffer(offerRef, "Team.Name", "TransferOfferTypeString", "TransferActivityTableFeeString1",
            "WagePercentagePlaying", "LoanFutureFeesTooltipList", "LoanFutureClausesTooltipList", "LoanToBuyFeesTooltipList");
        if (offer == null || offer.PlayerId != playerId || offer.Get("SellingClub") as string != ourClub
            || offer.Get("TransferOfferTypeString") is not string kind
            || offer.Get("Team.Name") is not string club) return null;
        long offerId = offer.Id, buyerId = offer.BuyerId;
        if (buyerId == sellerId || expectedBuyer.HasValue && buyerId != expectedBuyer) return null;
        string buyer = offer.Get("BuyingClub") as string;
        object Get(string field) => offer.Get(field);
        var requiresResponse = offer.RequiresResponse;
        var status = offer.Status;
        var phase = GetLoanPhase(status, requiresResponse);
        bool negotiatingContract = phase == LoanPhase.Contract;
        bool waitingForClub = phase == LoanPhase.WaitingForClub;
        if (!IsLoan(kind))
        {
            string feeDetail = "";
            if (describeSales && phase == LoanPhase.Pending)
            {
                var feeRows = new List<string>();
                var saleSession = LoanSession(contextId, managerId, playerId, sellerId, buyerId);
                if (saleSession != null) await GuaranteedFee(saleSession, feeRows.Add);
                if (feeRows.Count > 0) feeDetail = $"。保証額の明細 {string.Join("／", feeRows)}";
            }
            if (includePendingSales && phase == LoanPhase.Pending && requiresResponse == true)
                return new Decision
                {
                    Player = name, Item = new Inbox.Item { Title = $"{club}、{name}に移籍オファー" },
                    SaleOffer = offerRef, PendingSalePlayerId = playerId,
                    Verdict = "SDが条件確認", Reason = $"{club}。FMオファー #{offerId}。FM移籍活動に要返答の売却オファー",
                };
            if (includeWaitingSales && waitingForClub || describeSales)
                return new Decision
                {
                    SaleOffer = offerRef, Player = name,
                    Verdict = waitingForClub ? "相手の返答待ち" : status ?? "FMの状態を確認できない",
                    Reason = $"{club}。FMオファー #{offerId}（{kind}）。" + (waitingForClub
                        ? "FMで正式対案後の返答待ち" : $"要返答：{requiresResponse?.ToString() ?? "未確認"}{feeDetail}"),
                    Item = new Inbox.Item { Title = kind },
                };
            return null;
        }
        if (phase == LoanPhase.Declined || (phase == LoanPhase.Unknown && requiresResponse != true)) return null;

        string fee = System.Text.RegularExpressions.Regex.Replace(Get("TransferActivityTableFeeString1") as string ?? "", "<[^>]+>", "");
        string wage = Get("WagePercentagePlaying") is double percent ? $"出場時の相手給与負担 {percent:N0}％" : "給与負担未確認";
        List<string> Rows(string key) => ((Get(key) as List<object>)?.OfType<Dictionary<string, object>>() ?? Enumerable.Empty<Dictionary<string, object>>())
            .Select(row => $"{row.GetValueOrDefault("ptvl")} {row.GetValueOrDefault("qvJ6")}").ToList();
        var (buyLines, extraLines) = SplitLoanClauses(Rows("LoanToBuyFeesTooltipList"), Rows("LoanFutureFeesTooltipList"),
            Rows("LoanFutureClausesTooltipList"));
        bool managedProspect = AutoAffiliateLoansEnabled && IsYoungAffiliateCandidate(playerId);
        string reason = kind.Contains("買取") || buyLines.Count > 0 ? "買取条項付き。SDが起用・給与・買取条件を評価"
            : managedProspect || squad?.SellClass == "レンタル優先" || squad == null && age is <= 21
                ? "育成貸出候補。起用見込みを確認して最終判断"
                : "チームの戦力と起用条件を確認して最終判断";
        bool development = managedProspect || squad?.SellClass == "レンタル優先" || squad == null && age is <= 21;
        bool ordinary = kind == "期限付移籍" && buyLines.Count == 0;
        double? purchaseFloor = squad?.ValueGbp > 0 && squad.SellClass is "積極売却" or "売却推奨"
            ? SaleValuation.Value(squad) * SaleRatio(squad) : null;
        var session = phase == LoanPhase.Pending ? LoanSession(contextId, managerId, playerId, sellerId, buyerId) : null;
        // the draft (four reads) only for the offer being answered when one is (ReadForOffer)
        var detail = session == null || s_draftOnly.Value is string only && only != offerRef ? null : (await ReadLoanDraft(session))?.Terms;
        var purchase = ordinary ? null : AssessLoanPurchase(buyLines);
        string terms = purchase == null ? "" : "、" + purchase.Summary;
        if (extraLines.Count > 0) terms += $"、買取額に含めない条項 {string.Join("、", extraLines)}";
        if (detail != null)
            terms += $"、起用 {detail.Role}、給与負担 出場時{detail.Playing}%／未出場時{detail.Unplayed}%";
        return new Decision
        {
            LoanOffer = offerRef, LoanClub = buyer, LoanPlayerId = playerId, LoanIdentity = offer.Identity,
            LoanSession = session, LoanClubName = club, LoanTerms = detail, DevelopmentLoan = development && ordinary, PurchaseLoan = !ordinary,
            PurchaseTerms = purchase, PurchaseFloor = purchaseFloor, PurchaseDeclineBelow = ordinary ? null : managedProspect ? double.PositiveInfinity : PurchaseDeclineBelow(squad),
            Player = name, Verdict = phase switch
            {
                LoanPhase.Contract => "条件承諾済み",
                LoanPhase.WaitingForClub => "相手の返答待ち",
                LoanPhase.Pending => "SDが条件確認",
                _ => "FMの返答状態を確認待ち",
            },
            Reason = $"{club}。FMオファー #{offerId}。月額 {fee}。{wage}{terms}。" + (status == "承認"
                ? requiresResponse switch { true => "FMで最終承認待ち", false => "FMで承認の反映待ち", _ => "FMで承認段階を確認中" }
                : negotiatingContract ? "契約手続き中" : waitingForClub ? "FMで対案後の返答待ち" : reason),
            Item = new Inbox.Item { Title = kind },
        };
    }
    internal static async Task<List<string>> DescribeTransferActivity()
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var rows = await ReadTransferActivity(includeWaitingSales: true, describeSales: true);
        var lines = new List<string> { $"FM放出の移籍活動 {rows.Count}件、{clock.Elapsed.TotalSeconds:F1}秒" };
        lines.AddRange(rows.Select(row => $"  {row.Player}：{row.Verdict}（{row.Reason}）"));
        return lines;
    }

    // UpperBound: the most the buyer could ever pay under these clauses, whatever order FM applies them in
    // (every amount added up, a payment plan counted in full). null when a clause has no amount we can bound.
    // MinLine: the smallest amount any single clause line carries (a payment plan in full). When it reaches the sale
    // floor, whichever clause ends in a sale pays at least the floor, whatever order FM applies them in.
    internal sealed record LoanPurchaseTerms(string Clauses, double? Guaranteed, string Summary, double? UpperBound = null, double? MinLine = null);

    // The sale rule of the incoming-offer judge (Judge), applied to a purchase: below this share of the market value
    // a sale is refused. 積極売却 is never refused by the DoF (left to the manager below its accept line).
    internal static double? PurchaseDeclineBelow(SquadEval.Player squad) => squad is { ValueGbp: > 0 }
        ? squad.SellClass switch
        {
            "売却不可" => double.PositiveInfinity, // protected by the manager: any purchase clause is declined
            "非売却" or "高額なら売却" or "レンタル優先" => SaleValuation.Floor(squad, SaleRatio(squad) * SaleScale, covered: false),
            "売却推奨" => SaleValuation.Value(squad) * 0.7 * SaleScale,
            _ => null,
        }
        : null;

    // What decides the purchase, and what does not. Money paid to us on top (appearance and award fees) and our own
    // rights (a share of the next sale, a buy-back) leave the price as it is: mixed into it, the 30% sell-on made a
    // £28.5M purchase impossible to judge (PSG→Udogie). A payment schedule belongs to the price. Any
    // other clause (「売却クラブの給与負担」 is a cost to us; an unknown one) stays with the purchase, so it is not
    // accepted unread.
    internal static (List<string> Purchase, List<string> Extra) SplitLoanClauses(IEnumerable<string> toBuy,
        IEnumerable<string> futureFees, IEnumerable<string> futureClauses)
    {
        var fees = futureFees.ToList();
        var clauses = futureClauses.ToList();
        bool Schedule(string line) => TransferClauses.ReadLoanClause(line).Kind == TransferClauses.LoanKind.PaymentSchedule;
        bool OurRight(string line) => TransferClauses.ReadLoanClause(line).Kind == TransferClauses.LoanKind.SellerRight;
        return (toBuy.Concat(fees.Where(Schedule)).Concat(clauses.Where(line => !OurRight(line))).ToList(),
            fees.Where(line => !Schedule(line)).Concat(clauses.Where(OurRight)).ToList());
    }

    internal static LoanPurchaseTerms AssessLoanPurchase(IReadOnlyList<string> clauses)
    {
        var lines = clauses.Select(clause => clause.Trim()).Where(clause => clause.Length > 0)
            .OrderBy(clause => clause, StringComparer.Ordinal).ToList();
        string details = string.Join("、", lines);
        if (lines.Count == 0) return new(details, null, "買取条項の詳細を取得できない");
        var parsed = lines.Select(TransferClauses.ReadLoanClause).ToList();
        double rate = Settings.Current.gbpPerEuro;
        var obligations = parsed.Where(term => term.Kind == TransferClauses.LoanKind.Obligation).ToList();
        if (obligations.Count == 1 && obligations[0].InPounds(rate) is double guaranteed && guaranteed > 0
            && (parsed.Count == 1 || parsed.Count == 2 && parsed.Any(term => TransferClauses.IsPaymentFor(term, obligations[0]))))
            return new(details, guaranteed, $"{details}（保証買取額 £{guaranteed:N0}）", guaranteed, guaranteed);

        var amounts = parsed.Select(term => term.InPounds(rate)).ToList();
        double? upper = null, least = null;
        if (amounts.All(amount => amount is >= 0) && parsed.All(term => term.Kind != TransferClauses.LoanKind.SellerCost))
        {
            double sum = amounts.Sum() ?? 0;
            if (double.IsFinite(sum) && sum > 0) upper = sum;
            if (amounts.All(amount => amount is > 0) && parsed.All(term => term.Kind is
                TransferClauses.LoanKind.Obligation or TransferClauses.LoanKind.ConditionalPurchase)) least = amounts.Min();
        }
        string status = lines.Count > 1 ? "複数条項の適用順を確認待ち" : "保証買取額を確認できない";
        return new(details, null, $"{details}（{status}）", upper, least);
    }

    // A guaranteed buy-out at the floor; or a conditional one (no guarantee) where every clause line alone already
    // reaches the floor: if no condition is met it stays a loan, if one is met the sale is at least the floor.
    internal static bool CanAutoAcceptPurchase(Decision row) => row.PurchaseFloor is double floor
        && (row.PurchaseTerms?.Guaranteed is double guaranteed ? guaranteed >= floor
            : row.PurchaseTerms?.MinLine is double least && least >= floor);

    static bool ConditionalPurchase(Decision row) => row.PurchaseTerms?.Guaranteed == null && CanAutoAcceptPurchase(row);

    internal sealed record LoanTerms(string Role, int Playing, int Unplayed);

    static string LoanSession(string activity, string buyingClub)
    {
        var identity = Regex.Match(activity ?? "", @"1198877028:(\d+),1348620377:(\d+),1348825715:(\d+),\d+:\d+,1668052322:(\d+)");
        if (!identity.Success) return null;
        var g = identity.Groups;
        return LoanSession(long.Parse(g[1].Value), long.Parse(g[2].Value), long.Parse(g[3].Value),
            long.Parse(g[4].Value), Planner.Id(buyingClub));
    }

    static string LoanSession(long context, long manager, long player, long seller, long buyer)
        => buyer <= 0 || buyer == seller ? null
            : $"825307168:137,1097102964:-1,1130527075:{buyer},1131637859:{seller},1194550122:-8388609,1198877028:{context},1348620377:{manager},1348825715:{player}";

    const int MinimumLoanWage = 40;

    // A loan to develop a player is taken for the starts he gets: the club's share of his wage is not asked for (a wage
    // counter lost the loan: Ferrol and Sheffield Wednesday withdrew, Huddersfield, Bromley and Orient came back with the
    // same share and were turned down; one offer in nine got better)
    internal static bool ForDevelopment(Decision row) => row.DevelopmentLoan && !row.PurchaseLoan;
    internal static bool LoanWageOk(Decision row) => ForDevelopment(row)
        || row.LoanTerms.Playing >= MinimumLoanWage && row.LoanTerms.Unplayed >= MinimumLoanWage;
    internal static bool LoanNeedsCounter(Decision row)
        => !row.PurchaseLoan && PlayingTimeRoles.LoanRank(row.LoanTerms.Role) == 0 || !LoanWageOk(row);
    static string LoanLine(Decision row) => ForDevelopment(row) ? "起用は先発以上" : $"起用・給与負担 両方{MinimumLoanWage}％以上";
    sealed record LoanDraft(LoanTerms Terms, string RoleRef, string PlayingRef, string UnplayedRef);
    // A club's offer names both wage shares. A draft of our own has them at 指定なし until someone fills them in.
    sealed record LoanClauses(string Role, string Playing, string Unplayed, string RoleRef, string PlayingRef, string UnplayedRef);

    static int? WageShare(string text) => int.TryParse(Regex.Match(text ?? "", @"^(\d+)%").Groups[1].Value,
        NumberStyles.None, CultureInfo.InvariantCulture, out int value) ? value : null;

    static LoanDraft DraftOf(LoanClauses clauses)
        => clauses != null && WageShare(clauses.Playing) is int play && WageShare(clauses.Unplayed) is int bench
            ? new(new(clauses.Role, play, bench), clauses.RoleRef, clauses.PlayingRef, clauses.UnplayedRef) : null;

    static async Task<LoanDraft> ReadLoanDraft(string session) => DraftOf(await ReadLoanClauses(session));

    static async Task<LoanClauses> ReadLoanClauses(string session)
    {
        var state = await ReadOffer(session, "HumanIsBuying", "TransferOfferLoanAdditionalClauses", "TransferOfferLoanBaseOptions");
        if (state.GetValueOrDefault("@sdSale.HumanIsBuying") is not false
            || state.GetValueOrDefault("@sdSale.TransferOfferLoanAdditionalClauses") is not List<object> clauses
            || state.GetValueOrDefault("@sdSale.TransferOfferLoanBaseOptions") is not List<object> basics) return null;

        string Find(IEnumerable<object> rows, string code) =>
            RefBody(rows.OfType<string>().FirstOrDefault(row => row.Contains($"1131180905:{code},")));
        string roleRef = Find(clauses, "1819177076");
        string playRef = Find(basics, "2003264805");
        string benchRef = Find(basics, "1816418128");
        // the three clauses in one request (three before)
        var refs = new[] { roleRef, playRef, benchRef };
        var ops = new List<object>();
        for (int k = 0; k < refs.Length; k++)
            if (refs[k] != null) ops.Add(new { op = "var", name = "sdLd" + k, refText = refs[k] });
        ops.Add(new { op = "read", timeout = 3, paths = Enumerable.Range(0, refs.Length).Where(k => refs[k] != null)
            .SelectMany(k => new[] { $"@sdLd{k}.Description", $"@sdLd{k}.TransferOfferClauseDropdownValue" }).ToArray() });
        var (values, _) = await Game.Rpc(ops.ToArray());
        var read = values.LastOrDefault() as Dictionary<string, object> ?? new();
        string ReadValue(int k, string label) => refs[k] != null && read.GetValueOrDefault($"@sdLd{k}.Description") as string == label
            ? read.GetValueOrDefault($"@sdLd{k}.TransferOfferClauseDropdownValue") as string : null;
        string role = ReadValue(0, "合意済みの出場時間");
        string playing = ReadValue(1, "出場時の給与率");
        string unplayed = ReadValue(2, "未出場時の給与率");
        return role != null && playing != null && unplayed != null ? new(role, playing, unplayed, roleRef, playRef, benchRef) : null;
    }

    static async Task<bool> SetLoanDropdown(string clause, Func<double, string, bool> match)
    {
        var state = await ReadOffer(clause, "TransferOfferClauseDropdownValueSelectionList");
        if (state.GetValueOrDefault("@sdSale.TransferOfferClauseDropdownValueSelectionList") is not List<object> options) return false;
        var rows = options.OfType<Dictionary<string, object>>()
            .Select(row => row.GetValueOrDefault("RowD") as Dictionary<string, object> ?? row)
            .Where(row => row?.GetValueOrDefault("ptvl") is double number
                && row.GetValueOrDefault("qvJ6") is string label && match(number, label)).ToList();
        if (rows.Count != 1) return false;
        var (result, _) = await Game.Rpc(new { op = "var", name = "sdLoanClause", refText = clause },
            new { op = "event", target = "@sdLoanClause", id = "0000007C", data = new { newrecord = rows[0] } },
            new { op = "wait", ms = 150 });
        return result.ElementAtOrDefault(1) is true;
    }

    static readonly SemaphoreSlim LoanActionGate = new(1, 1);
    const string LoanCounterAction = "loan-counter";
    const string SaleCounterAction = "sale-counter";

    static IEnumerable<TransferAttemptStore.Attempt> CounterAttempts(string save, string offer, TransferOfferIdentity identity, string action)
    {
        if (save == null || identity.IncomingCounterKey(offer) is not string key) return Array.Empty<TransferAttemptStore.Attempt>();
        // records dated after today are from before the save was loaded back: not part of this game
        return TransferAttemptStore.Current.ForOffer(save, key, action, offer)
            .Where(item => !(item.Day > Ctx.CurrentGameDay));
    }

    static string CounterKey(LoanTerms terms, string purchaseClauses)
        => TransferAttemptStore.Fingerprint(new { terms, purchaseClauses });

    // a counter on exactly these received terms is on record: when FM has them open again, the club did not take it up
    static TransferAttemptStore.Attempt SentCounter(string save, string offer, TransferOfferIdentity identity,
        LoanTerms terms, string purchaseClauses, string action)
        => CounterAttempts(save, offer, identity, action)
            .LastOrDefault(item => item.Conditions == CounterKey(terms, purchaseClauses));

    // on the day it was sent FM has had no time to answer
    static bool SentBeforeToday(TransferAttemptStore.Attempt sent)
        => sent.Day is DateTime day && Ctx.CurrentGameDay is DateTime today && today.Date > day.Date;

    static TransferAttemptStore.WriteResult RecordCounterAttempt(string save, string offer, TransferOfferIdentity identity,
        long? noticeId, LoanTerms terms,
        string purchaseClauses, string action, double? askedGbp = null, bool raisedFee = false)
    {
        if (save == null || identity.IncomingCounterKey(offer) is not string reference)
            return TransferAttemptStore.WriteResult.Unavailable;
        string previous = TransferAttemptStore.Fingerprint(new { save, offer, noticeId, terms, purchaseClauses });
        string legacy = TransferAttemptStore.Fingerprint(new { save, offer, noticeId, terms });
        if (TransferAttemptStore.Current.ForOffer(save, offer, action).Any(attempt => attempt.Conditions == previous))
            return TransferAttemptStore.WriteResult.Duplicate;
        string key = CounterKey(terms, purchaseClauses);
        return TransferAttemptStore.Current.Record(new(save, reference, action, key, Ctx.CurrentGameDay, askedGbp, raisedFee), previous, legacy);
    }

    static async Task AdvanceLoanCounter(Decision selected)
    {
        await LoanActionGate.WaitAsync();
        try
        {
            if (Game.ReadOnly) return;
            var rows = await ReadTransferActivity(onlyPlayerId: selected.LoanPlayerId);
            if (!selected.PurchaseLoan && rows.Any(row => row.LoanPlayerId == selected.LoanPlayerId && row.Verdict == "条件承諾済み")) return;
            var live = FindPendingLoan(rows, selected);
            // which offers may be countered is decided by the caller (development, purchase, and a
            // spare squad player's plain loan); here only that the offer is still the one judged
            if (live == null || live.LoanSession == null || live.LoanTerms == null
                || live.LoanTerms != selected.LoanTerms || live.PurchaseTerms != selected.PurchaseTerms)
            {
                selected.Reason += "。FMの受信オファーが判断時と一致しないため対案を出さない";
                return;
            }

            string session = live.LoanSession;
            string offer = RefBody(live.LoanOffer);
            var scope = Ctx.Scope;
            if (offer == null || scope.Save is not string save) return;
            async Task<bool> Pending() => Ctx.Scope == scope && await ReadLoanPhase(live) == LoanPhase.Pending && Ctx.Scope == scope;
            var (buttons, _) = await Transfers.SessionButtons(session);
            // the club answered our counter with a new offer, and FM kept our edited draft (「オファー交渉」 shown,
            // no 「承諾」; seen on Janjić): put the draft back to the club's offer before judging it again
            if (buttons.Contains(OfferCounter) && !buttons.Contains("承諾") && await Pending())
            {
                await Game.Rpc(new { op = "var", name = "sdLoanReset", refText = session },
                    new { op = "event", target = "@sdLoanReset", id = "00000078" }, new { op = "wait", ms = 500 });
                (buttons, _) = await Transfers.SessionButtons(session);
                if (await ReadLoanDraft(session) is { } reset && reset.Terms != live.LoanTerms)
                {
                    selected.Reason += "。FMの下書きを戻したが条件が受信オファーと一致しない";
                    return;
                }
            }
            if (!buttons.Contains("承諾") || buttons.Contains(OfferCounter) || !await Pending())
            {
                selected.Reason += $"。FMの対案開始条件を確認できない（{string.Join("／", buttons)}）";
                // a club's new offer after our counter cannot always be countered again (no 「承諾」 in its talk) and
                // FM waits for an answer, so the DoF answers the terms as they stand. A purchase loan was left open
                // here and stopped the game (Aston Villa→McNeil, Crystal Palace): one that reaches the
                // sale line is taken, any other turned down
                if (!await Pending()) return;
                bool wages = LoanWageOk(live);
                if (live.PurchaseLoan && wages && CanAutoAcceptPurchase(live))
                {
                    string accepted = await AcceptCurrentLoan(selected);
                    selected.Reason += $"。対案を出せず、保証される買取額がSDの売却下限に届くため今の条件で承諾（{accepted}）";
                    if (accepted.StartsWith("条件を承諾。", StringComparison.Ordinal)) selected.Verdict = "条件承諾済み";
                    return;
                }
                string declined = await SendLoanDecline(live, Planner.Id(live.LoanClub));
                selected.Reason += (live.PurchaseLoan && wages ? "。対案を出せず、保証される買取額がSDの売却下限に届かないため見送り"
                    : $"。対案を出せず、条件が基準（{LoanLine(live)}）に届かないため見送り") + $"（{declined}）";
                if (declined == DeclineSent) selected.Verdict = "SDが見送り（基準未満・対案不可）";
                return;
            }

            long clubId = Planner.Id(live.LoanClub);
            if (clubId <= 0) return;
            var notices = (await Inbox.List()).Where(item => IsIncomingLoanNotice(item, live.LoanPlayerId, clubId, live.LoanIdentity.SellerId)).ToList();
            long? noticeId = notices.Count == 1 && notices[0].Id > 0 ? notices[0].Id : null;

            var draft = await ReadLoanDraft(session);
            if (draft?.Terms != live.LoanTerms) return;
            // the same terms are back after our counter: not edited and put back again (that left the offer unanswered
            // and FM standing still), they are turned down
            if (SentCounter(save, offer, live.LoanIdentity, live.LoanTerms,
                    live.PurchaseLoan ? live.PurchaseTerms?.Clauses ?? "" : null, LoanCounterAction) is { } sent)
            {
                if (!SentBeforeToday(sent))
                {
                    selected.Verdict = "対案の結果を照合待ち";
                    selected.Reason += "。この条件への対案を本日送信済み。FMの反映待ち";
                    return;
                }
                selected.Verdict = "対案に応じず";
                string declined = await SendLoanDecline(live, clubId);
                selected.Reason += $"。対案に相手が応じず元の条件のままのため見送り（{declined}）";
                if (declined == DeclineSent) selected.Verdict = "SDが見送り（対案に応じず）";
                return;
            }
            int wageTarget = ForDevelopment(live) ? 0 : SdJudgement.Current.LoanWageCounterPercent;
            var desired = new LoanTerms(
                !live.PurchaseLoan && PlayingTimeRoles.LoanRank(draft.Terms.Role) == 0 ? "先発レギュラー" : draft.Terms.Role,
                Math.Max(wageTarget, draft.Terms.Playing), Math.Max(wageTarget, draft.Terms.Unplayed));
            double? feeTarget = FeeCounterTarget(live);
            if (desired == draft.Terms && feeTarget == null) return;
            bool editing = false;
            bool sending = false;
            bool cannotEdit = false; // FM would not take the DoF's wage share or fee: the offer is turned down instead
            string raised = "";
            try
            {
                editing = true;
                if (draft.Terms.Role != desired.Role)
                {
                    await SetLoanDropdown(draft.RoleRef, (_, label) => label == desired.Role);
                    var changed = (await ReadLoanDraft(session))?.Terms;
                    if (changed == draft.Terms)
                    {
                        desired = desired with { Role = draft.Terms.Role };
                        selected.Reason += "。FMで起用条件を変更できない";
                        if (desired == draft.Terms && feeTarget == null)
                        {
                            cannotEdit = true;
                            return;
                        }
                    }
                    else if (changed != (draft.Terms with { Role = desired.Role }))
                    {
                        selected.Reason += "。FMの起用条件変更を照合できない";
                        return;
                    }
                }
                if (draft.Terms.Playing != desired.Playing
                    && !await SetLoanDropdown(draft.PlayingRef, (value, _) => value == desired.Playing))
                {
                    selected.Reason += "。出場時の給与負担を変更できない";
                    cannotEdit = true;
                    return;
                }
                if (draft.Terms.Unplayed != desired.Unplayed
                    && !await SetLoanDropdown(draft.UnplayedRef, (value, _) => value == desired.Unplayed))
                {
                    selected.Reason += "。未出場時の給与負担を変更できない";
                    cannotEdit = true;
                    return;
                }
                if (feeTarget is double target)
                {
                    raised = await RaisePurchaseFees(session, live.PurchaseTerms, target);
                    if (raised == null)
                    {
                        selected.Reason += "。買取額を書き換えられない";
                        cannotEdit = true;
                        return;
                    }
                }
                if ((await ReadLoanDraft(session))?.Terms != desired || !await Pending()) return;
                (buttons, _) = await Transfers.SessionButtons(session);
                int index = buttons.IndexOf(OfferCounter);
                if (index < 0 || buttons.LastIndexOf(OfferCounter) != index || buttons.Contains("承諾") || scope != Ctx.Scope) return;

                var attempt = RecordCounterAttempt(save, offer, live.LoanIdentity, noticeId, live.LoanTerms,
                    live.PurchaseLoan ? live.PurchaseTerms?.Clauses ?? "" : null, LoanCounterAction, raisedFee: feeTarget != null);
                if (attempt != TransferAttemptStore.WriteResult.Recorded)
                {
                    selected.Reason += attempt == TransferAttemptStore.WriteResult.Duplicate
                        ? "。この受信条件には対案処理の記録あり" : "。送信履歴を保存できないため対案を保留";
                    return;
                }
                sending = true;
                await Transfers.Press(session, index);
                if (await ConfirmLoanReply(live, LoanPhase.WaitingForClub))
                {
                    selected.Verdict = "相手の返答待ち";
                    selected.Reason += $"。起用 {desired.Role}、給与負担 {desired.Playing}%／{desired.Unplayed}%{raised}で正式対案。FM移籍活動で交渉済み";
                }
                else
                {
                    selected.Verdict = "対案の結果を照合待ち";
                    selected.Reason += "。FM移籍活動で対案後の状態をまだ確認できない";
                }
            }
            finally
            {
                if (editing && !sending && await Pending())
                    await Game.Rpc(new { op = "var", name = "sdLoanDraft", refText = session },
                        new { op = "event", target = "@sdLoanDraft", id = "00000078" });
                // no counter possible and FM waits for an answer (Sunderland→Moreira, a purchase loan, Leverkusen):
                // the terms are below the DoF's line, so the offer is turned down with the reason
                if (cannotEdit && !sending && await Pending())
                {
                    string declined = await SendLoanDecline(live, Planner.Id(live.LoanClub));
                    selected.Reason += $"。対案を出せず、条件が基準（{(live.PurchaseLoan ? $"給与負担{MinimumLoanWage}％以上、買取はSDの売却下限以上" : LoanLine(live))}）に届かないため見送り（{declined}）";
                    if (declined == DeclineSent) selected.Verdict = "SDが見送り（基準未満・対案不可）";
                }
            }
        }
        finally { LoanActionGate.Release(); }
    }

    static int FeeCounterRounds(Decision row)
    {
        int legacy = Settings.Current.loanFeeCounters.GetValueOrDefault($"{Ctx.SaveKey}:{row.LoanIdentity.OfferId}");
        return legacy + CounterAttempts(Ctx.SaveKey, RefBody(row.LoanOffer), row.LoanIdentity, LoanCounterAction)
            .Count(attempt => attempt.RaisedPurchaseFee);
    }

    // The purchase fee the DoF asks back: for a player on sale (a sale floor) whose purchase falls short of it, above
    // the floor as far as he negotiates (as a sale counter). Only clauses that are each one amount can be rewritten
    // (a payment schedule or a clause without an amount cannot), and only for the DoF's number of rounds.
    internal static double? FeeCounterTarget(Decision row)
        => row.PurchaseLoan && !CanAutoAcceptPurchase(row) && row.PurchaseFloor is double floor and > 0
            && row.PurchaseTerms is { MinLine: not null } terms && !terms.Clauses.Contains("分割払い")
            && FeeCounterRounds(row) < SdJudgement.Current.Rounds
            ? Math.Ceiling(floor * SdJudgement.Current.SaleAsk) : null;

    // Writes the target into every purchase-fee clause of the talk that is below it: the clause's cash value in pounds,
    // as in the counters on a bid's fee and on a sale (「TransferOfferClauseCashValue」). Each is read back. The talk's
    // clauses must be exactly the ones judged. null = could not be done (the caller puts the draft back).
    static async Task<string> RaisePurchaseFees(string session, LoanPurchaseTerms judged, double target)
    {
        var state = await ReadOffer(session, "TransferOfferLoanFutureLoanToBuyFees");
        var clauses = (state.GetValueOrDefault("@sdSale.TransferOfferLoanFutureLoanToBuyFees") as List<object>)?
            .OfType<string>().Select(RefBody).ToList();
        if (clauses == null || clauses.Count == 0 || clauses.Any(clause => clause == null)
            || clauses.Count != judged.Clauses.Split('、').Length) return null;
        async Task<double?> Cash(string clause)
            => ((await ReadOffer(clause, "TransferOfferClauseCashValue")).GetValueOrDefault("@sdSale.TransferOfferClauseCashValue")
                as Dictionary<string, object>)?.GetValueOrDefault("ptvl") as double?;
        var changes = new List<string>();
        foreach (var clause in clauses)
        {
            if (await Cash(clause) is not double current || current <= 0) return null;
            if (current >= target) continue;
            await Game.Rpc(new { op = "var", name = "sdBuyFee", refText = clause },
                new { op = "set", path = "@sdBuyFee.TransferOfferClauseCashValue", value = target }, new { op = "wait", ms = 400 });
            if (await Cash(clause) is not double written || Math.Abs(written - target) > 1) return null;
            changes.Add($"£{current:N0}→£{written:N0}");
        }
        return changes.Count == 0 ? null : $"、買取額 {string.Join("・", changes)}";
    }

    internal static async Task<List<string>> DescribeAffiliates()
    {
        const string club = "human.Club.";
        var scope = Ctx.Scope;
        var values = await Game.Probe(new[] { club + "MainTeam", club + "AffiliatedClubsCount",
            club + "AffiliatedClubsList", club + "AffiliatedClubsDetailsList" }, timeout: 4);
        if (scope.Save == null || scope != Ctx.Scope || values.GetValueOrDefault(club + "MainTeam") as string != scope.Session
            || values.GetValueOrDefault(club + "AffiliatedClubsCount") is not double count
            || values.GetValueOrDefault(club + "AffiliatedClubsList") is not List<object> references
            || values.GetValueOrDefault(club + "AffiliatedClubsDetailsList") is not List<object> details
            || count != references.Count || count != details.Count)
            return new() { "提携クラブ：FMの一覧を確認できなかった" };

        var lines = new List<string> { $"提携クラブ：FMで確認 {count:0}件" };
        var known = references.OfType<string>().ToHashSet(StringComparer.Ordinal);
        string us = await ClubName("human.Club");
        foreach (var detail in details.OfType<Dictionary<string, object>>())
        {
            if (detail.GetValueOrDefault("16  ") is not string reference || !known.Remove(reference)
                || Planner.Id(reference) is not > 0) continue;
            var terms = Terms(detail);
            string them = await AffiliateName(reference);
            lines.Add($"  {them ?? $"クラブID {Planner.Id(reference)}"}、FMの提携条件 " +
                (terms.Count > 0 ? string.Join("／", terms) : "表示なし")
                + (terms.Any(term => PermitsOutgoingLoan(term, us, them)) ? "（自クラブから貸し出せる）" : ""));
        }
        return lines.Count == count + 1 ? lines : new() { "提携クラブ：FMの一覧と条件欄を照合できなかった" };
    }

    static List<string> Terms(Dictionary<string, object> detail)
        => (detail.GetValueOrDefault("Z13B") as List<object>)?.OfType<string>()
            .Where(term => !string.IsNullOrWhiteSpace(term)).ToList() ?? new();

    static async Task<string> ClubName(string path)
        => (await Game.Probe(new[] { path + ".Name" }, timeout: 3)).GetValueOrDefault(path + ".Name") as string;

    static async Task<string> AffiliateName(string reference)
    {
        int bracket = reference.IndexOf('[');
        if (bracket < 0 || !reference.EndsWith("]", StringComparison.Ordinal)) return null;
        string name = "affiliate" + Planner.Id(reference);
        var (reply, _) = await Game.Rpc(new { op = "var", name, refText = reference[(bracket + 1)..^1] },
            new { op = "read", timeout = 3, paths = new[] { $"@{name}.Name" } });
        return (reply.LastOrDefault() as Dictionary<string, object>)?.GetValueOrDefault($"@{name}.Name") as string;
    }

    // FM's own sentences for a term under which we send players to the affiliate (languages.fmf, read).
    // The mirror sentences (the affiliate sends its youngsters to us) do not match.
    internal static bool PermitsOutgoingLoan(string term, string us, string them)
    {
        if (string.IsNullOrWhiteSpace(term) || string.IsNullOrWhiteSpace(us) || string.IsNullOrWhiteSpace(them)) return false;
        static string Plain(string text) => text.Replace("​", "").Replace(" ", "").Replace("　", "");
        string text = Plain(term), ours = Plain(us), theirs = Plain(them);
        return text.Contains($"{ours}はユース選手に経験を積ませるため、{theirs}に期限付移籍させる")
            || text.Contains($"{ours}は{theirs}に選手を送り込むことができる")
            || text.Contains($"{ours}は{theirs}に選手をレンタル移籍させることができる")
            || text.Contains($"{theirs}は、{ours}に所属する選手を期限付移籍で獲得できる")
            || text.Contains($"ユース選手を{theirs}へ送る") || text.Contains($"控え選手を{theirs}に送る");
    }

    static (string Save, string Session, DateTime? Day, HashSet<long> Clubs) s_fmAffiliates;

    // The affiliates FM lets us loan to, from the club's own affiliation list; read once a game day.
    static async Task<HashSet<long>> FmOutgoingAffiliates((string Save, string Session, DateTime? Day) scope)
    {
        if (s_fmAffiliates.Clubs != null && (s_fmAffiliates.Save, s_fmAffiliates.Session, s_fmAffiliates.Day) == scope)
            return s_fmAffiliates.Clubs;
        const string list = "human.Club.AffiliatedClubsDetailsList";
        var values = await Game.Probe(new[] { list }, timeout: 4);
        var clubs = new HashSet<long>();
        if (values.GetValueOrDefault(list) is not List<object> details) return clubs;
        string us = await ClubName("human.Club");
        var names = new List<string>();
        foreach (var detail in details.OfType<Dictionary<string, object>>())
        {
            if (detail.GetValueOrDefault("16  ") is not string reference || Planner.Id(reference) is not > 0) continue;
            var terms = Terms(detail);
            if (terms.Count == 0) continue;
            string them = await AffiliateName(reference);
            if (!terms.Any(term => PermitsOutgoingLoan(term, us, them))) continue;
            clubs.Add(Planner.Id(reference));
            names.Add(them);
        }
        if (scope != Ctx.Scope) return new();
        s_fmAffiliates = (scope.Save, scope.Session, scope.Day, clubs);
        if (names.Count > 0) Log.Add($"提携クラブ：自クラブから貸し出せる提携先 {string.Join("、", names)}（FMの提携条件）。同条件の育成貸出で優先");
        return clubs;
    }

    static HashSet<long> ReadOutgoingAffiliates(string save)
    {
        if (save == null) return new();
        try
        {
            string path = SaveFiles.For(save, "outgoing-loan-affiliates.json");
            if (!File.Exists(path)) return new();
            return (JsonSerializer.Deserialize<long[]>(File.ReadAllText(path)) ?? Array.Empty<long>())
                .Where(id => id > 0).ToHashSet();
        }
        catch (Exception error) when (error is JsonException or IOException or UnauthorizedAccessException)
        {
            Log.Error("提携クラブの貸出設定：", error);
            return new();
        }
    }

    static async Task CompareLoans(List<Decision> rows, bool act)
    {
        var scope = Ctx.Scope;
        var affiliates = ReadOutgoingAffiliates(scope.Save);
        if (rows.Any(row => row.LoanOffer != null && row.DevelopmentLoan)) affiliates.UnionWith(await FmOutgoingAffiliates(scope));
        foreach (var group in rows.Where(row => row.LoanOffer != null).GroupBy(row => row.LoanPlayerId))
        {
            var squadPlayer = SquadEval.Last.FirstOrDefault(p => p.Id == group.Key);
            if (squadPlayer != null && SquadEval.SaleProtected(squadPlayer))
            {
                foreach (var row in group.Where(row => row.Verdict == "SDが条件確認"))
                {
                    row.Verdict = "SDが見送り（貸出対象外）";
                    row.Reason += "。" + squadPlayer.Why.FirstOrDefault();
                    if (act) row.Reason += "。" + await (row.PurchaseLoan ? DeclinePurchaseLoan(row) : DeclineSquadLoan(row));
                }
                continue;
            }
            // A player of this season's planner goes out on loan only when the manager allowed it: 期限付移籍可 in FM,
            // 積極売却 here, his own listing, or the registration rules that push him out
            // (Bergvall, the planner's second CM, was lent to Ipswich as a 育成貸出)
            bool loanable = false;
            bool planned = SquadEval.InPlanner(group.Key);
            bool development = group.Any(row => row.DevelopmentLoan);
            if ((planned || development) && Settings.Current.SaleStance(group.Key) != SquadEval.StanceSell
                && squadPlayer is not ({ ClubListed: true } or { RegistrationExit: true })
                && group.Any(row => !row.PurchaseLoan && row.Verdict == "SDが条件確認"))
            {
                var allowed = (await LoanRelist.ReadAvailability(new[] { group.Key }, scope)).GetValueOrDefault(group.Key);
                if (scope != Ctx.Scope) return;
                loanable = allowed == LoanRelist.Availability.Available;
                if (development && allowed == LoanRelist.Availability.Unknown)
                {
                    foreach (var row in group.Where(row => !row.PurchaseLoan && row.Verdict == "SDが条件確認"))
                        row.Verdict = "SD保留（期限付移籍の指定を確認中）";
                }
                else if (planned && !loanable || development && allowed == LoanRelist.Availability.Refused)
                    foreach (var row in group.Where(row => !row.PurchaseLoan && row.Verdict == "SDが条件確認"))
                    {
                        row.Verdict = "SDが見送り（貸出不可）";
                        row.Reason += planned ? "。今季のチームプランナーにいて、監督が貸出可にしていない" : "。FMで貸出不可に指定";
                        if (act) row.Reason += "。" + await DeclineSquadLoan(row);
                    }
            }
            if (SquadRights.KeepForCup(squadPlayer))
            {
                foreach (var row in group.Where(row => row.Verdict == "SDが条件確認"))
                {
                    row.Verdict = "SDが見送り（欧州大会の自クラブ育成枠）";
                    row.Reason += "。" + SquadRights.Explanation(squadPlayer);
                    if (act) row.Reason += "。" + await (row.PurchaseLoan ? DeclinePurchaseLoan(row) : DeclineSquadLoan(row));
                }
                continue;
            }
            var purchaseOffers = group.Where(row => row.PurchaseLoan && row.Verdict == "SDが条件確認")
                .OrderByDescending(row => row.PurchaseTerms?.Guaranteed).ToList();
            foreach (var row in purchaseOffers)
            {
                // the best the buyer could pay is still below the sale rule: no wage or role terms change that
                if (ShouldDeclinePurchase(row))
                {
                    row.Verdict = "SDが買取付き貸出の見送りを判断";
                    row.Reason += double.IsPositiveInfinity(row.PurchaseDeclineBelow.Value)
                        ? "。育成・売却不可の方針により買取付き貸出を見送る"
                        : $"。買取の最大額 £{row.PurchaseTerms.UpperBound:N0} がSDの売却基準 £{row.PurchaseDeclineBelow:N0} に届かない";
                    if (!act) continue;
                    var declined = await DeclinePurchaseLoan(row);
                    row.Reason += "。" + declined;
                    if (declined == DeclineSent) row.Verdict = "SDが買取付き貸出を見送り";
                    continue;
                }
                if (row.LoanTerms == null)
                {
                    row.Verdict = "SD保留（起用・給与条件を取得できない）";
                    continue;
                }
                await ProcessLoan(row, act, allowPurchase: !group.Any(other => other.Verdict == "条件承諾済み"));
            }
            if (group.Any(row => row.Verdict == "条件承諾済み"))
            {
                foreach (var row in group.Where(row => !row.PurchaseLoan && row.Verdict == "SDが条件確認"))
                    row.Verdict = "他の貸出先と契約手続き中";
                // The SD has already chosen a club for this player: answer the other loan offers with a refusal
                // instead of leaving them open (FM makes them a required task that stops the game).
                if (act)
                    foreach (var row in group.Where(row => row.Verdict is "他の貸出先と契約手続き中" or "SD保留（他クラブと契約手続き中）").ToList())
                    {
                        string result = await DeclineRivalLoan(row);
                        row.Reason += "。" + result;
                        if (result == DeclineSent) row.Verdict = "SDが見送り（他クラブと契約手続き中）";
                    }
                continue;
            }

            // a plain loan offer for a squad player (not a development loan) had no rule and stayed 「SDが条件確認」, a
            // required task that stopped FM (Crewe→Dorrington, seen). The squad decides:
            // a spare player (余剰, for sale, レンタル優先, or outside the first-team evaluation) is loaned like a
            // development loan; a player the squad needs is kept and the offer refused.
            bool spare = squadPlayer == null || loanable || squadPlayer.Role == "余剰"
                || squadPlayer.SellClass is "積極売却" or "売却推奨" or "レンタル優先"
                // a penalty expected: a squad player who is not a regular may go out on loan to shed his wage
                || Finance.PenaltyExpected && squadPlayer.Role != "主力";
            // a youth player (YouthEval): loaned only as 育成レンタル / 放出 / 様子見; a prospect the club develops itself
            // or one going up to the first team is kept, and every loan offer for him refused
            if (squadPlayer == null && !YouthEval.LoanAllowed(group.Key, out var youthWhy))
            {
                foreach (var row in group.Where(row => row.LoanTerms != null && row.Verdict == "SDが条件確認").ToList())
                {
                    row.Verdict = "SDが見送り（ユースで育てる）";
                    row.Reason += $"。ユース評価：{youthWhy}。クラブに残す";
                    if (act) row.Reason += "。" + await DeclineSquadLoan(row);
                }
                continue;
            }
            var plain = group.Where(row => !row.DevelopmentLoan && !row.PurchaseLoan && row.LoanTerms != null && row.Verdict == "SDが条件確認").ToList();
            if (!spare)
                foreach (var row in plain)
                {
                    row.Verdict = "SDが見送り（戦力として残す）";
                    row.Reason += $"。戦力として残す（{squadPlayer.Role}、{squadPlayer.SellClass}、{squadPlayer.Group}{squadPlayer.GroupRank}番手）";
                    if (!act) continue;
                    string result = await DeclineSquadLoan(row);
                    row.Reason += "。" + result;
                }
            bool Preferred(Decision row) => row.DevelopmentLoan && affiliates.Contains(Planner.Id(row.LoanClub))
                && PlayingTimeRoles.LoanRank(row.LoanTerms.Role) > 0
                && LoanWageOk(row);
            var candidates = group.Where(row => (row.DevelopmentLoan || spare && plain.Contains(row)) && row.LoanTerms != null && row.Verdict == "SDが条件確認")
                .OrderByDescending(row => PlayingTimeRoles.LoanRank(row.LoanTerms.Role))
                .ThenByDescending(row => Math.Min(row.LoanTerms.Playing, row.LoanTerms.Unplayed))
                .ThenByDescending(row => row.LoanTerms.Playing)
                .ThenByDescending(Preferred)
                .ToList();
            if (candidates.Count == 0 || scope != Ctx.Scope) continue;
            var selected = candidates[0];
            if (Preferred(selected))
                selected.Reason += "。自クラブから貸し出せる提携先として優先";
            await ProcessLoan(selected, act);
        }
    }

    static async Task ProcessLoan(Decision row, bool act, bool allowPurchase = false)
    {
        if (LoanNeedsCounter(row) || allowPurchase && FeeCounterTarget(row) != null)
        {
            row.Verdict = "対案候補";
            if (act) await AdvanceLoanCounter(row);
            return;
        }
        if (row.PurchaseLoan && (!allowPurchase || !CanAutoAcceptPurchase(row)))
        {
            row.Verdict = !allowPurchase ? "SD保留（他クラブと契約手続き中）"
                : row.PurchaseTerms?.Guaranteed == null ? "SD保留（保証買取額を確認できない）"
                : row.PurchaseFloor == null ? "SD保留（売却対象・下限を確認）"
                : "SD保留（保証買取額が売却下限未満）";
            if (row.PurchaseFloor is double floor) row.Reason += $"。SDの売却下限 £{floor:N0}";
            // FM waits for an answer (a required task that stops the game): an offer whose guaranteed purchase the SD
            // can't establish is turned down rather than left open (Everton→Adarabioyo, two purchase clauses)
            // Every hold but 「他クラブと契約手続き中」 (answered by the rival path) ends in a refusal with its reason:
            // no guarantee (Adarabioyo), guarantee below the sale floor (Wolves→Bentancur), not a player for sale.
            if (act && allowPurchase)
            {
                string why = row.Verdict switch
                {
                    "SD保留（保証買取額を確認できない）" => "保証される買取額を確定できない",
                    "SD保留（売却対象・下限を確認）" => "売却対象の選手ではない",
                    _ => "保証される買取額がSDの売却下限に届かない",
                };
                string declined = await DeclineSquadLoan(row);
                row.Reason += $"。{why}ため見送り（{declined}）";
                if (declined == DeclineSent) row.Verdict = $"SDが見送り（{why}）";
            }
            return;
        }
        row.Verdict = !row.PurchaseLoan ? "貸出を推奨" : ConditionalPurchase(row) ? "条件付き買取の貸出を推奨" : "買取義務付き貸出を推奨";
        if (!act) return;
        var accepted = await AcceptLoan(row);
        row.Reason += "。" + accepted;
        if (accepted.StartsWith("条件を承諾。", StringComparison.Ordinal))
            row.Verdict = "条件承諾済み";
    }

    internal static bool ShouldDeclinePurchase(Decision row) => row.PurchaseLoan && row.PurchaseDeclineBelow is double below
        && (double.IsPositiveInfinity(below) || row.PurchaseTerms?.UpperBound is double best && best < below);

    const string DeclineSent = "見送りを送信。";

    // Declines one purchase loan that fails the sale rule, after reading it again: the same offer, the same clauses,
    // still waiting for our answer. The single-offer notice (card 19) is answered when there is one; otherwise the
    // offer's own negotiation screen is used, as for an accept.
    static async Task<string> DeclinePurchaseLoan(Decision selected)
    {
        if (Game.ReadOnly || !Settings.Current.autoReject || Settings.Current.finalDecision == "delegate") return "自動オファー対応がオフ。";
        await LoanActionGate.WaitAsync();
        try
        {
            var live = await ReadForOffer(selected);
            var target = FindPendingLoan(live, selected);
            long clubId = Planner.Id(target?.LoanClub);
            if (target == null || clubId <= 0 || target.Verdict != "SDが条件確認") return "現在の期限付きオファーを確認できない。";
            if (target.PurchaseTerms != selected.PurchaseTerms || target.PurchaseDeclineBelow != selected.PurchaseDeclineBelow
                || !ShouldDeclinePurchase(target))
                return "買取条件が変わったため再評価待ち。";
            if (await ReadLoanPhase(target) != LoanPhase.Pending)
                return "FMで返答できる状態ではない。";
            return await SendLoanDecline(target, clubId);
        }
        finally { LoanActionGate.Release(); }
    }

    // Declines one loan offer for a player who is already in contract talks with another club, after reading the
    // player's offers again: the same offer and terms, still waiting for our answer, and another club still in contract.
    static async Task<string> DeclineRivalLoan(Decision selected)
    {
        if (Game.ReadOnly || !Settings.Current.autoReject || Settings.Current.finalDecision == "delegate") return "自動オファー対応がオフ。";
        await LoanActionGate.WaitAsync();
        try
        {
            var live = await ReadForOffer(selected);
            var target = FindPendingLoan(live, selected);
            long clubId = Planner.Id(target?.LoanClub);
            if (target == null || clubId <= 0 || target.Verdict != "SDが条件確認") return "現在の期限付きオファーを確認できない。";
            if (!live.Any(row => row.LoanPlayerId == target.LoanPlayerId && row.LoanOffer != target.LoanOffer && row.Verdict == "条件承諾済み"))
                return "他クラブの契約手続きを確認できない。";
            if (target.LoanTerms != selected.LoanTerms || target.PurchaseTerms != selected.PurchaseTerms)
                return "貸出条件が変わったため再評価待ち。";
            if (await ReadLoanPhase(target) != LoanPhase.Pending)
                return "FMで返答できる状態ではない。";
            return await SendLoanDecline(target, clubId);
        }
        finally { LoanActionGate.Release(); }
    }

    // a loan offer for a player the squad keeps: refused as it stands, like a rival offer but with no other club chosen
    static async Task<string> DeclineSquadLoan(Decision selected)
    {
        if (Game.ReadOnly || !Settings.Current.autoReject || Settings.Current.finalDecision == "delegate") return "自動オファー対応がオフ。";
        await LoanActionGate.WaitAsync();
        try
        {
            var live = await ReadForOffer(selected);
            var target = FindPendingLoan(live, selected);
            long clubId = Planner.Id(target?.LoanClub);
            if (target == null || clubId <= 0 || target.Verdict != "SDが条件確認") return "現在の期限付きオファーを確認できない。";
            if (await ReadLoanPhase(target) != LoanPhase.Pending) return "FMで返答できる状態ではない。";
            return await SendLoanDecline(target, clubId);
        }
        finally { LoanActionGate.Release(); }
    }

    // The single-offer notice (card 19) when there is one; otherwise the offer's own negotiation screen
    // (a grouped notice, card 25, has no per-club refusal).
    static async Task<string> SendLoanDecline(Decision target, long clubId)
    {
        bool Eligible(Inbox.Item item) => IsIncomingLoanNotice(item, target.LoanPlayerId, clubId, target.LoanIdentity.SellerId)
            && item.Buttons.Count(label => label == "拒否") == 1;
        var found = (await Inbox.List()).Where(Eligible).ToList();
        if (found.Count > 1) return "個別の通知を一意に確認できない。";
        bool sent;
        if (found.Count == 1)
        {
            sent = await Inbox.Respond(found[0], "拒否", Eligible) == "対応済";
        }
        else
        {
            if (target.LoanSession == null) return "個別のオファー交渉画面を確認できない。";
            var (buttons, _) = await Transfers.SessionButtons(target.LoanSession);
            int decline = buttons.IndexOf("拒否");
            // the club's own offer shows 「承諾」; a club's new offer after our counter, with FM keeping our edited
            // draft, shows 「オファー交渉」 instead (Preston→Melia: buttons オファー交渉／条件を提案／拒否／
            // 説得／市場の関心): its single 「拒否」 still turns the club's offer down
            bool received = buttons.Contains("承諾") != buttons.Contains(OfferCounter);
            if (decline < 0 || decline != buttons.LastIndexOf("拒否") || !received
                || buttons.Contains("移籍を延期") || buttons.Contains("キャンセル"))
                return "個別の拒否ボタンを確認できない。";
            sent = await Transfers.Press(target.LoanSession, decline);
        }
        return await ConfirmLoanReply(target, LoanPhase.Declined, declineSent: sent)
            ? DeclineSent : "FM移籍活動で見送りの結果を照合待ち。";
    }

    static async Task<string> AcceptLoan(Decision selected)
    {
        if (Game.ReadOnly || selected?.LoanOffer == null || selected.LoanPlayerId <= 0) return "期限付きオファーを選ぶ。";
        await LoanActionGate.WaitAsync();
        try { return await AcceptCurrentLoan(selected); }
        finally { LoanActionGate.Release(); }
    }

    static async Task<string> AcceptCurrentLoan(Decision selected)
    {
        var live = await ReadForOffer(selected);
        if (live.Any(row => row.LoanPlayerId == selected.LoanPlayerId && row.Verdict == "条件承諾済み"))
            return "この選手は契約手続き中。";
        var target = FindPendingLoan(live, selected);
        long clubId = Planner.Id(target?.LoanClub);
        if (target == null || clubId <= 0) return "現在の期限付きオファーを確認できない。";
        // which offers may be accepted is decided by the caller (development, purchase, and a spare squad player's
        // plain loan: Cambridge→Dorrington was stopped here as 「条件が変わった」)
        if (target.PurchaseLoan != selected.PurchaseLoan || target.LoanTerms != selected.LoanTerms)
            return "貸出条件が変わったため再評価待ち。";
        var (actions, _) = await Transfers.SessionButtons(target.LoanSession);
        // an edited draft left in the talk (「オファー交渉」 shown, no 「承諾」; Everton→Salinas, Leverkusen):
        // put it back to the club's offer once, then judge again
        if (actions.Contains(OfferCounter) && !actions.Contains("承諾"))
        {
            await Game.Rpc(new { op = "var", name = "sdAcceptReset", refText = target.LoanSession },
                new { op = "event", target = "@sdAcceptReset", id = "00000078" }, new { op = "wait", ms = 500 });
            (actions, _) = await Transfers.SessionButtons(target.LoanSession);
            if ((await ReadLoanDraft(target.LoanSession))?.Terms != selected.LoanTerms)
                return "FMの下書きを戻したが条件が受信オファーと一致しない。";
        }
        // the talk itself may have no 「承諾」 while the single notice does (Salinas): the notice answers it below
        bool talkAccepts = actions.Contains("承諾") && !actions.Contains(OfferCounter);
        if (target.PurchaseLoan
            && (!CanAutoAcceptPurchase(target) || target.PurchaseTerms != selected.PurchaseTerms
                || target.PurchaseFloor != selected.PurchaseFloor))
            return "買取条件が変わったため再評価待ち。";
        bool Eligible(Inbox.Item item) => IsIncomingLoanNotice(item, target.LoanPlayerId, clubId, target.LoanIdentity.SellerId);
        var found = (await Inbox.List()).Where(Eligible).ToList();
        if (found.Count > 1) return "個別の承諾通知を一意に確認できない。";
        if (found.Count == 0 && !talkAccepts)
            return $"FMの受信条件を承諾できる状態ではない（{string.Join("／", actions)}）。";
        var state = await ReadActivityOffer(target.LoanOffer, "CanAcceptOffer");
        if (state == null || !target.LoanIdentity.Matches(state.Identity) || state.Get("CanAcceptOffer") is not true
            || GetLoanPhase(state.Status, state.RequiresResponse) != LoanPhase.Pending)
            return "現在のオファーを承諾できない。";
        string reply;
        if (found.Count == 1)
            reply = await Inbox.Respond(found[0], "承諾", Eligible);
        else
        {
            // A grouped inbox card has no per-club action. Use only the exact live offer edit session.
            if (target.LoanSession == null) return "個別のオファー交渉画面を確認できない。";
            var (buttons, _) = await Transfers.SessionButtons(target.LoanSession);
            int accept = buttons.IndexOf("承諾");
            if (accept < 0 || buttons.LastIndexOf("承諾") != accept || !buttons.Contains("拒否")
                || buttons.Contains(OfferCounter) || buttons.Contains("移籍を延期") || buttons.Contains("キャンセル"))
                return "個別の途中承諾ボタンを確認できない。";
            if ((await ReadLoanDraft(target.LoanSession))?.Terms != selected.LoanTerms)
                return "貸出条件が変わったため再評価待ち。";
            reply = await Transfers.Press(target.LoanSession, accept) ? "個別オファーの承諾を送信" : "送信を確認できない";
        }
        return await ConfirmLoanReply(target, LoanPhase.Contract)
            ? "条件を承諾。契約手続き中。"
            : $"FM移籍活動で承諾後の状態を照合待ち。{reply}";
    }

    // FM uses card 19 for an individual offer, and card 85 for the final transfer decision.
    static bool IsIncomingLoanNotice(Inbox.Item item, long playerId, long clubId, long sellerId = 0) =>
        item.Kind == 40 && item.Card == 19 && item.CanRespond && !item.Responded
        && new TransferOfferIdentity(playerId, clubId, sellerId).MatchesIncomingNotice(item)
        && item.Buttons.Contains("オファーを確認") && item.Buttons.Contains("承諾")
        && !item.Buttons.Contains("移籍を延期") && IsLoan(item.Title);

    static bool IsLoan(string value) => value != null && (value.Contains("期限付") || value.Contains("レンタル"));
}
