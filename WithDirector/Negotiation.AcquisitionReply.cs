using System.Text.RegularExpressions;

namespace WithDirector;

internal static partial class Negotiation
{
    internal sealed record AcquisitionCounter(double Demand, long? NoticeId, string PreviousStatus, bool? PreviouslyRequiredResponse);
    internal sealed record PendingAcquisitionReply(string Reference, string Status, string Reason, double? FeeGbp,
        AcquisitionCounter Counter = null, DateTime? SentOn = null);

    static bool IsOpenOffer(string status)
        => status is "オファー提示" or "交渉中" or "交渉済" or "交渉済み";

    static async Task<OfferPolicy.ActivityOffer> FindAcquisitionReplyOffer(Deal deal)
    {
        if (Game.ReadOnly || LedgerAhead || !deal.Active || deal.PendingReply != null) return null;
        var expected = TransferOfferIdentity.FromSession(deal.Session, deal.ActivityOfferId);
        if (expected is not { OfferId: > 0, PlayerId: > 0, BuyerId: > 0, SellerId: > 0 }) return null;
        var activity = await OfferPolicy.ReadActivityIndex();
        if (activity == null || !MatchesAcquisitionClub(deal.Session, expected, Planner.Id(activity.Club), activity.ManagerId)
            || OfferPolicy.TransferActivityId(deal.Session, "1198877028") != activity.ContextId) return null;
        var (reference, _) = await OfferPolicy.FindActivityOffer(activity, expected);
        var offer = await OfferPolicy.ReadActivityOffer(reference);
        return offer != null && expected.Matches(offer.Identity) && IsOpenOffer(offer.Status) ? offer : null;
    }

    static async Task<bool> SubmitAcquisitionReply(Deal deal, OfferPolicy.ActivityOffer offer,
        string status, string reason, Func<Task> send, double? feeGbp = null, AcquisitionCounter counter = null)
    {
        if (Game.ReadOnly || LedgerAhead || !deal.Active || deal.PendingReply != null || !Deals.Contains(deal)) return false;
        if (status is "合意" or "対案" && AcquisitionHold(deal) is string blocked)
        {
            ReportHold(deal, blocked);
            return false;
        }
        // Save before dispatch so a lost relay result or app restart cannot send the same action again.
        var pending = new PendingAcquisitionReply(offer.Reference, status, reason, feeGbp, counter, Ctx.CurrentGameDay);
        deal.PendingReply = pending;
        deal.ReplyAbsences = 0;
        if (!Save())
        {
            deal.PendingReply = null;
            ReportHold(deal, "返答の記録を保存できないため送信を保留");
            return false;
        }
        try { await send(); }
        catch (Exception error) { Log.Error($"交渉：{deal.Player}：送信結果が不明：", error); }

        bool confirmed = await OfferPolicy.PollReply(() => ConfirmAcquisitionReply(deal, pending));
        if (ReferenceEquals(deal.PendingReply, pending))
            LogDeal(deal, "獲得オファー", "照合待ち", $"{reason}。FMオファー #{offer.Id} の結果を次回確認");
        return confirmed;
    }

    static async Task ReconcilePendingAcquisitionReplies()
    {
        if (Game.ReadOnly || LedgerAhead) return;
        foreach (var deal in Deals.Where(deal => deal.PendingReply != null).ToList())
            if (deal.PendingReply is { } pending && await ConfirmAcquisitionReply(deal, pending) == null) await SettleGoneReply(deal, pending);
    }

    // How a reply ends whose offer left FM's transfer activity: FM's own record says it at once, otherwise after two days
    // (FM can hide an offer for a moment while it is being processed). null = not settled yet
    static string GoneReplyStatus(string requested, Offers.Offer record, bool listed, bool waiting, DateTime? since, DateTime day)
    {
        string called = requested is "撤回" or "決裂" ? requested : "終了";
        return listed ? null
            : record?.Dropped == true ? called
            : record?.Done == true ? "成立"
            : record?.Failed == true ? "決裂"
            : !waiting && since is DateTime first && (day - first).TotalDays >= 2 ? called : null;
    }

    // The manager can call an offer off in FM while the app still waits for the result of its reply. FM then drops the
    // row without a final state, and the bid would hold its place in the squad for good.
    static async Task SettleGoneReply(Deal deal, PendingAcquisitionReply pending)
    {
        var scope = Ctx.Scope;
        bool StillPending() => scope.Save != null && scope == Ctx.Scope && !LedgerAhead
            && ReferenceEquals(deal.PendingReply, pending) && Deals.Contains(deal);
        var expected = TransferOfferIdentity.FromSession(deal.Session, deal.ActivityOfferId);
        if (scope.Day is not DateTime day || expected is not { OfferId: > 0, PlayerId: > 0, BuyerId: > 0, SellerId: > 0 }) return;
        // FM has no list at all when nothing is going on
        var activity = await OfferPolicy.ReadActivityIndex() ?? await OfferPolicy.ReadActivityIndex(outgoing: true);
        if (!StillPending() || activity == null
            || !MatchesAcquisitionClub(deal.Session, expected, Planner.Id(activity.Club), activity.ManagerId)) return;
        var record = await Task.Run(() => Offers.ReadOne(expected.OfferId));
        if (record != null && (record.Incoming || !expected.Matches(new(record.PlayerRefId, record.BuyerClubRefId, record.SellerClubRefId, record.Id))))
            record = null;
        bool listed = !await GoneFromActivity(activity, expected, record);
        bool waiting = !listed && (await Inbox.Recent(0)).Any(item => MatchesDeal(item, deal));
        if (!StillPending()) return;
        if (listed)
        {
            if (deal.ContractMissingSince == null) return;
            deal.ContractMissingSince = null;
            Save();
            return;
        }
        if (deal.ContractMissingSince is not DateTime since || since > day) deal.ContractMissingSince = day;
        if (GoneReplyStatus(pending.Status, record, listed, waiting, deal.ContractMissingSince, day) is string status)
        {
            if (status == "成立" && pending.FeeGbp is > 0) deal.AgreedFeeGbp = pending.FeeGbp;
            deal.PendingReply = null;
            deal.ReplyAbsences = 0;
            deal.ContractMissingSince = null;
            Close(deal, status, status switch
            {
                "成立" => "FMの記録で成立を確認",
                "決裂" when record?.Failed == true => "FMの記録で不成立を確認",
                "撤回" or "決裂" => $"{pending.Reason}（FMの移籍活動から消えたことを確認）",
                _ when record?.Dropped == true => $"{MissingOfferPrefix}{expected.OfferId}）が無く、取り下げを確認。次の候補へ進む",
                _ => $"{MissingOfferPrefix}{expected.OfferId}）が無いことを再確認。次の候補へ進む",
            });
        }
        Save();
    }

    // Off FM's list. An empty list can be a filtered one, so it counts only with FM's own record of the withdrawal
    static async Task<bool> GoneFromActivity(OfferPolicy.ActivityIndex activity, TransferOfferIdentity expected, Offers.Offer record)
        => activity.Players.Count == 0 ? record?.Dropped == true
            : (await OfferPolicy.FindActivityOffer(activity, expected, allowMissingPlayer: true)).Absent;

    static string AcquisitionReplyStatus(string observed, string requested) => observed switch
    {
        "契約" or "労働許可" or "承認" => "合意",
        "成立" => "成立",
        "拒否" or "契約拒否" => "決裂",
        "取消" or "撤回" => requested is "撤回" or "決裂" ? requested : "終了",
        _ => null,
    };

    // The pre-send state can itself be 交渉済. A changed state with no action required is the proof of dispatch.
    static bool CounterStartedFrom(string status, bool? requiresResponse)
        => requiresResponse == true || (status is "オファー提示" or "交渉中");

    // After a counter FM lists the offer as 交渉済 or again as オファー提示 (seen, Hannibal): either one, with no
    // action required, once the state differs from the one before the send.
    static bool CounterReachedClub(OfferPolicy.ActivityOffer offer, AcquisitionCounter counter)
        => IsOpenOffer(offer.Status) && offer.RequiresResponse == false
            && CounterStartedFrom(counter.PreviousStatus, counter.PreviouslyRequiredResponse)
            && (counter.PreviouslyRequiredResponse == true || offer.Status != counter.PreviousStatus);

    static async Task<bool?> ConfirmAcquisitionReply(Deal deal, PendingAcquisitionReply pending)
    {
        var scope = Ctx.Scope;
        bool StillPending() => scope.Save != null && scope == Ctx.Scope && !LedgerAhead
            && ReferenceEquals(deal.PendingReply, pending) && Deals.Contains(deal);
        if (!StillPending()) return false;
        var expected = TransferOfferIdentity.FromSession(deal.Session, deal.ActivityOfferId);
        var activity = await OfferPolicy.ReadActivityIndex();
        if (!StillPending()) return false;
        if (activity == null || !MatchesAcquisitionClub(deal.Session, expected, Planner.Id(activity.Club), activity.ManagerId)
            || expected is not { OfferId: > 0, PlayerId: > 0, BuyerId: > 0, SellerId: > 0 })
        {
            deal.ReplyAbsences = 0;
            return null;
        }

        bool originalContext = OfferPolicy.ActivityOfferId(pending.Reference, activity, expected.PlayerId) == expected.OfferId;
        string reference = originalContext ? pending.Reference : (await OfferPolicy.FindActivityOffer(activity, expected)).Reference;
        if (!StillPending()) return false;
        if (reference == null)
        {
            deal.ReplyAbsences = 0;
            return null;
        }
        var offer = await OfferPolicy.ReadActivityOffer(reference);
        if (!StillPending()) return false;
        string liveSession = originalContext ? deal.Session
            : Regex.Replace(deal.Session, @"1198877028:\d+", FormattableString.Invariant($"1198877028:{activity.ContextId}"));
        string status = offer != null && expected.Matches(offer.Identity)
            ? AcquisitionReplyStatus(offer.Status, pending.Status) : null;
        if (offer != null && expected.Matches(offer.Identity) && pending.Counter is { } counter && CounterReachedClub(offer, counter))
        {
            deal.Session = liveSession;
            deal.PendingReply = null;
            deal.Counters++;
            deal.CounteredDemand = counter.Demand;
            deal.CounteredNotice = counter.NoticeId;
            Save();
            LogDeal(deal, "獲得オファー", "対案確認", $"{pending.Reason}（FM移籍活動で相手の返答待ちを確認）");
            return true;
        }
        // FM can keep the old 交渉済 reference readable after the reply and removal from the live list.
        bool stale = offer != null && expected.Matches(offer.Identity) && IsOpenOffer(offer.Status);
        if (originalContext && status == null && (pending.Status is "撤回" or "決裂") && (offer == null || stale))
        {
            // FM can remove a withdrawn offer before publishing a final state.
            var (_, absent) = await OfferPolicy.FindActivityOffer(activity, expected, allowMissingPlayer: true);
            if (absent && stale && (await Inbox.Recent(0)).Any(item => MatchesDeal(item, deal))) absent = false;
            if (!StillPending()) return false;
            deal.ReplyAbsences = absent ? deal.ReplyAbsences + 1 : 0;
            if (deal.ReplyAbsences >= 2) status = pending.Status;
        }
        else deal.ReplyAbsences = 0;
        if (status == null) return null;

        bool confirmed = status == pending.Status || pending.Status == "合意" && status == "成立";
        deal.Session = liveSession;
        if (confirmed && pending.FeeGbp is > 0) deal.AgreedFeeGbp = pending.FeeGbp;
        deal.PendingReply = null;
        deal.ReplyAbsences = 0;
        string reason = confirmed
            ? $"{pending.Reason}（FM移籍活動で確認）"
            : $"送信意図 {pending.Status}。FM移籍活動で {status} を確認";
        Close(deal, status, reason);
        Save();
        return confirmed;
    }
}
