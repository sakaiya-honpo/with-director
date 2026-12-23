namespace WithDirector;

// A reply FM had not applied when the short wait ended (照合待ち). It is read again at the next reviews until FM
// shows how it ended, so the log says what happened. This only reads: nothing is sent again from here.
internal static partial class OfferPolicy
{
    sealed record Awaited(string Save, string Player, string Offer, TransferOfferIdentity Identity, LoanPhase Expected, bool DeclineSent);

    static readonly Dictionary<string, Awaited> AwaitedReplies = new();

    const int ReplyReadAttempts = 3;

    // null means FM has not shown the result yet. A terminal result ends the poll early.
    internal static async Task<bool> PollReply(Func<Task<bool?>> read)
    {
        for (int attempt = 0; attempt < ReplyReadAttempts; attempt++)
        {
            if (attempt > 0) await Task.Delay(750 * attempt);
            if (await read() is bool result) return result;
        }
        return false;
    }

    static async Task<LoanPhase> ReadReplyPhase(string offer, TransferOfferIdentity expected)
    {
        if (expected is not { OfferId: > 0, BuyerId: > 0, SellerId: > 0 }) return LoanPhase.Unknown;
        var state = await ReadActivityOffer(offer);
        return state != null && expected.Matches(state.Identity)
            ? GetLoanPhase(state.Status, state.RequiresResponse) : LoanPhase.Unknown;
    }

    static Task<bool> ReplyOfferAbsent(Awaited item)
        => OfferAbsentFromActivity(item.Identity.PlayerId, item.Identity.OfferId, TransferActivityId(item.Offer, "1198877028"),
            TransferActivityId(item.Offer, "1348620377"));

    static async Task<bool> ConfirmReply(string player, string offer, TransferOfferIdentity identity,
        LoanPhase expected, bool declineSent = false)
    {
        if (offer == null || identity is not { OfferId: > 0, BuyerId: > 0, SellerId: > 0, PlayerId: > 0 }
            || Ctx.SaveKey is not string save) return false;
        var item = new Awaited(save, player ?? "?", offer, identity, expected, declineSent);
        int consecutiveAbsences = 0;
        if (await PollReply(async () =>
        {
            if (save != Ctx.SaveKey) return false;
            var phase = await ReadReplyPhase(offer, identity);
            if (save != Ctx.SaveKey) return false;
            if (phase == expected) return true;
            if (phase is LoanPhase.Contract or LoanPhase.Declined) return false;
            if (expected == LoanPhase.Declined && declineSent && phase == LoanPhase.Unknown && await ReplyOfferAbsent(item))
            {
                if (++consecutiveAbsences == 2) return save == Ctx.SaveKey;
            }
            else consecutiveAbsences = 0;
            return null;
        })) return true;
        if (save == Ctx.SaveKey)
            lock (AwaitedReplies)
                AwaitedReplies[offer] = item;
        return false;
    }

    static async Task ReconcileReplies()
    {
        List<Awaited> waiting;
        lock (AwaitedReplies) waiting = AwaitedReplies.Values.ToList();
        foreach (var item in waiting)
        {
            string result = null;
            if (item.Save != Ctx.SaveKey) result = "";
            else
            {
                var phase = await ReadReplyPhase(item.Offer, item.Identity);
                if (phase == item.Expected) result = Describe(phase);
                else if (phase is LoanPhase.Contract or LoanPhase.Declined) result = "意図と違う状態：" + Describe(phase);
                else if (item.Expected == LoanPhase.Declined && item.DeclineSent && phase == LoanPhase.Unknown
                    && await ReplyOfferAbsent(item))
                {
                    await Task.Delay(750);
                    if (await ReplyOfferAbsent(item)) result = "見送り（移籍活動から消えた）";
                }
                if (item.Save != Ctx.SaveKey) result = "";
            }
            if (result == null) continue;
            lock (AwaitedReplies)
            {
                if (!AwaitedReplies.TryGetValue(item.Offer, out var latest) || !ReferenceEquals(latest, item)) continue;
                AwaitedReplies.Remove(item.Offer);
            }
            if (result.Length > 0)
            {
                long offerId = item.Identity.OfferId;
                Log.Add($"移籍：{item.Player}：照合待ちの返答をFMで確認：{result}（FMオファー #{offerId}）");
                NegotiationLog.Confirm(item.Save, $"incoming:{offerId}", result, $"FM移籍活動で返答を確認。FMオファー #{offerId}。");
            }
        }

        static string Describe(LoanPhase phase) => phase switch
        {
            LoanPhase.Contract => "契約段階", LoanPhase.Declined => "拒否", LoanPhase.WaitingForClub => "相手の返答待ち", _ => "返答待ち",
        };
    }
}
