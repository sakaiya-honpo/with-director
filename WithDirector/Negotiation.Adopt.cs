using System.Globalization;

namespace WithDirector;

// A club agreement for a signing the ledger does not hold (a bid made outside the app, or one FM's own DoF reopens
// with 「Xの契約交渉を管理」). The SD takes it over and negotiates the player's contract on his own terms: it is never
// handed to FM's DoF, who comes back with it and stops the game (Mbaye;:).
internal static partial class Negotiation
{
    const string StartTalks = "契約交渉を開始", EndTalks = "交渉を打ち切る";
    static readonly HashSet<(string Save, long Item)> UnidentifiedAgreements = new();

    // card 82: the clubs agree. card 60: the talks were started elsewhere and given back to the manager
    static bool IsAgreementNotice(Inbox.Item item) => item.Card is 82 or 60 && item.CanRespond && !item.Responded
        && item.Buttons.Count(label => label == StartTalks) == 1;

    internal static bool OwnedContract(Inbox.Item item)
        => IsAgreementNotice(item) && !Game.ReadOnly && Transfers.AcquisitionEnabled && !LedgerAhead
            && item.OfferPlayerRef > 0 && (LoanBids.Pursuing(item.OfferPlayerRef)
                || Deals.Any(d => (d.Status is "合意" or "提示中") && IsAgreementFor(item, d)));

    // true: something was added to the ledger or ended, so the tracked offers are to be read again
    static async Task<bool> Adopt(Inbox.Item item)
    {
        var scope = Ctx.Scope;
        if (scope.Save == null || Ctx.CurrentGameDay is not DateTime day || LedgerAhead) return false;
        void Unidentified(string why)
        {
            if (UnidentifiedAgreements.Add((scope.Save, item.Id)))
                Log.Add($"獲得契約：「{item.Title}」を引き継げない：{why}。FMで確認");
        }
        if (item.OfferPlayerRef <= 0) { Unidentified("通知から選手を特定できない"); return false; }
        var activity = await OfferPolicy.ReadActivityIndex();
        if (activity == null) return false;
        long buyer = Planner.Id(activity.Club);
        var found = new List<OfferPolicy.ActivityOffer>();
        foreach (var player in activity.Players.Where(player => player.Id == item.OfferPlayerRef))
        {
            var references = await OfferPolicy.ReadActivityOfferReferences(activity, player);
            if (references == null) return false;
            foreach (var reference in references)
            {
                var row = await OfferPolicy.ReadActivityOffer(reference, "SellingClub.Name", "TransferActivityTableFeeString1");
                if (row == null) return false;
                if (row.BuyerId == buyer && row.Status == "契約" && found.All(other => other.Id != row.Id)) found.Add(row);
            }
        }
        if (scope != Ctx.Scope) return false;
        if (found.Count != 1 || item.OfferSellerRef > 0 && item.OfferSellerRef != found[0].SellerId
            || found[0].Get("SellingClub") is not string sellerRef || found[0].Get("SellingClub.Name") is not string seller)
        {
            Unidentified($"FMの移籍活動で契約段階の獲得を1件に特定できない（{found.Count}件）");
            return false;
        }
        var offer = found[0];
        // the SD already ended this one (promises he would not make, or a withdrawal): end it, do not take it up again
        if (Deals.LastOrDefault(d => d.ActivityOfferId == offer.Id) is { Status: "決裂" or "撤回" } ended
            && PlayerId(ended.Session) == offer.PlayerId.ToString(CultureInfo.InvariantCulture))
        {
            if (!item.Buttons.Contains(EndTalks)) return false;
            string done = await Inbox.Respond(item.Id, EndTalks, other => other.Id == item.Id);
            Log.Add($"獲得契約：{ended.Player}：SDが終えた案件のため交渉を打ち切る（{done}）。{ended.Note}");
            return true;
        }
        var activityFee = TableFeeGbp(offer.Get("TransferActivityTableFeeString1") as string);
        var noticeFee = DisplayedAgreedFeeGbp(item.Body);
        if (activityFee is double quoted && noticeFee is double notified && Math.Abs(quoted - notified) > quoted * 0.03)
        { Unidentified("通知と移籍活動の合意額を再照合中"); return false; }
        double? fee = activityFee ?? noticeFee;
        if (fee is not > 0) { Unidentified("合意した移籍金を読めない"); return false; }
        var target = await Transfers.TargetFor(offer.PlayerId);
        if (target == null || scope != Ctx.Scope) { Unidentified("選手の情報を読めない"); return false; }
        target.ClubRef = target.Player.ClubRef = sellerRef;
        target.Player.Club = seller;
        var session = await Transfers.SessionRef(target.Ref, sellerRef);
        if (session == null) { Unidentified("契約交渉の宛先を作れない"); return false; }
        var money = await Finance.Read();
        if (!money.Known || scope != Ctx.Scope) return false; // read again on the next check
        if (NoRoom(money, Transfers.OfferGroup(target.Player.Position)) is string block)
        {
            if (!item.Buttons.Contains(EndTalks)) return false;
            string done = await Inbox.Respond(item.Id, EndTalks, other => other.Id == item.Id);
            Log.Add($"獲得契約：{target.Player.Name}（{seller}）：SDが引き継いだが交渉を打ち切る（{done}）。{block}");
            return true;
        }
        var (terms, why) = await SigningTerms(target);
        if (scope != Ctx.Scope || terms == null && why == null) return false; // read again on the next check
        if (terms == null) { Unidentified(why); return false; }
        double shown = fee.Value / TransferCurrency.DisplayRate;
        string name = target.Player.Name;
        var deal = ManagerDeal(target, session, offer.Id, day, terms);
        (deal.Status, deal.AgreedFeeGbp, deal.Ceiling, deal.Fair) = ("合意", fee, shown, shown);
        (deal.VerifiedEstimateGbp, deal.Tco) = (fee.Value + terms.ContractGbp, shown + (terms.ContractGbp ?? 0) / TransferCurrency.DisplayRate);
        deal.Note = "アプリ外で始まった合意をSDが引き継いだ";
        Deals.Add(deal);
        if (!Save()) { Deals.Remove(deal); return false; }
        Log.Add($"獲得契約：{name}（{seller}）：アプリ外で始まった合意をSDが引き継ぐ。移籍金£{fee:N0}、{terms.Said}");
        LogDeal(deal, "獲得選手の契約", "SDが引き継ぎ", terms.Said);
        return true;
    }
}
