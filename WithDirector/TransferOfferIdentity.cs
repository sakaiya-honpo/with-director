namespace WithDirector;

// FM supplies different subsets of these IDs in a notice, a talk and a formal offer.
internal readonly record struct TransferOfferIdentity(long PlayerId, long BuyerId, long SellerId, long OfferId = 0)
{
    internal bool Matches(TransferOfferIdentity actual)
        => PlayerId > 0 && PlayerId == actual.PlayerId
            && (BuyerId == 0 || BuyerId == actual.BuyerId)
            && (SellerId == 0 || SellerId == actual.SellerId)
            && (OfferId == 0 || OfferId == actual.OfferId);

    internal static TransferOfferIdentity FromSession(string session, long? offerId = null)
        => new(OfferPolicy.TransferActivityId(session, "1348825715"),
            OfferPolicy.TransferActivityId(session, "1130527075"),
            OfferPolicy.TransferActivityId(session, "1131637859"), offerId ?? 0);

    internal string IncomingCounterKey(string reference)
    {
        long manager = OfferPolicy.TransferActivityId(reference, "1348620377");
        if (manager <= 0 || PlayerId <= 0 || BuyerId <= 0 || SellerId <= 0 || BuyerId == SellerId || OfferId <= 0
            || OfferPolicy.TransferActivityId(reference, "825307168") != 134
            || OfferPolicy.TransferActivityId(reference, "1348825715") != PlayerId
            || OfferPolicy.TransferActivityId(reference, "1668052322") != SellerId
            || OfferPolicy.TransferActivityId(reference, "1768842360") != OfferId) return null;
        return FormattableString.Invariant($"fm-offer:{manager}:{PlayerId}:{BuyerId}:{SellerId}:{OfferId}");
    }

    internal bool MatchesIncomingNotice(Inbox.Item item)
        => BuyerId > 0 && new TransferOfferIdentity(PlayerId, BuyerId, item.OfferSellerRef > 0 ? SellerId : 0)
            .Matches(new(item.OfferPlayerRef, item.OfferClubRef, item.OfferSellerRef));
}
