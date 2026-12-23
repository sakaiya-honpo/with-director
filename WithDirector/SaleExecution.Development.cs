namespace WithDirector;

internal static partial class OfferPolicy
{
    // What the player is offered around with: the wage shares as FM words them (指定なし: left to the clubs)
    internal sealed record MarketTerms(string Role, string Playing, string Unplayed);

    internal static bool DevelopmentTermsOk(MarketTerms terms, bool noPurchase)
        => noPurchase && terms != null && PlayingTimeRoles.IsRegular(terms.Role);

    // Asks for the starts only; the wage share stays as FM drafts it. null = ready, otherwise what could not be done
    internal static async Task<string> PrepareDevelopmentTerms(string session, Func<bool> current)
    {
        var draft = await ReadLoanClauses(session);
        if (!current()) return "処理中に日付か設定が変わった";
        if (draft == null) return "FMの貸出条件（起用・給与負担）を読めない";
        if (PlayingTimeRoles.IsRegular(draft.Role)) return null;
        if (!await SetLoanDropdown(draft.RoleRef, (_, label) => label == "先発レギュラー"))
            return $"FMの起用の選択肢から先発レギュラーを選べない（現在 {draft.Role}）";
        draft = await ReadLoanClauses(session);
        return !current() ? "処理中に日付か設定が変わった"
            : PlayingTimeRoles.IsRegular(draft?.Role) ? null : $"起用を先発レギュラーにしたがFMに反映されない（現在 {draft?.Role ?? "未取得"}）";
    }

    internal static async Task<MarketTerms> DevelopmentTerms(string session)
        => await ReadLoanClauses(session) is { } draft ? new(draft.Role, draft.Playing, draft.Unplayed) : null;
}

internal static partial class SaleExecution
{
    // TransferRoom is a solicitation only. The actual club offers go through CompareLoans.
    internal static async Task<string> OfferDevelopmentLoan(long player, (string Save, string Session, DateTime? Day) scope,
        Func<bool> current)
    {
        if (!current() || !await Gate.WaitAsync(0)) return "別の移籍操作中";
        string session = null, listed = "";
        bool edited = false, dispatched = false;
        try
        {
            if (!await Ctx.Load() || !current() || scope.Day is not DateTime day ||
                await Resolve(player, development: true) is not { IsLoanIn: false } id) return "所属の確認待ち";
            async Task<bool> Clear()
            {
                var activity = await OfferPolicy.ReadActivityIndex();
                if (activity == null || activity.ManagerId != id.Manager || Planner.Id(activity.Club) != id.Club ||
                    activity.ContextId != OfferPolicy.TransferActivityId(scope.Session, "1198877028")) return false;
                foreach (var row in activity.Players.Where(p => p.Id == player))
                {
                    var offers = await OfferPolicy.ReadActivityOfferReferences(activity, row);
                    if (offers == null) return false;
                    foreach (var reference in offers)
                    {
                        var offer = await OfferPolicy.ReadActivityOffer(reference);
                        if (offer == null || offer.PlayerId != player || OfferPolicy.BlocksAffiliateLoan(true, offer.Status))
                            return false;
                    }
                }
                return current();
            }
            async Task<LoanRelist.Availability> Status() =>
                (await LoanRelist.ReadAvailability(new[] { player }, scope)).GetValueOrDefault(player);
            if (!await Clear()) return "進行中の移籍案件または確認待ち";
            var status = await Status();
            if (!current() || !OfferPolicy.MeetsAffiliateLoanCriteria(true, status)) return "貸出指定を確認できないか貸出不可";
            if (status == LoanRelist.Availability.Unset && Settings.Current.autoListing)
            {
                var result = await LoanRelist.MakeAvailable(player, scope, () => current() && Settings.Current.autoListing);
                if (result is not { Result: "掲載" or "掲載済み" } || !current()) return "期限付移籍可の確認待ち";
                listed = "期限付移籍可。";
            }
            session = id.Offer;
            if (!await LoanBids.Clean(session) || !current()) return listed + "FMで下書きを編集中";
            edited = true;
            await LoanBids.SetType(session, 3);
            async Task<bool> PlainLoan() => await LoanField(session, "TransferOfferType") is 3d
                && await LoanField(session, BuyFees) is List<object> { Count: 0 };
            if (!await PlainLoan())
                return listed + "未送信。" + (await LoanField(session, "TransferOfferType") is not 3d ? "FMのオファーの種類を期限付移籍にできない"
                    : await LoanField(session, BuyFees) is List<object> fees ? $"FMの下書きに買取条項が{fees.Count}件ある" : "FMの買取条項の欄を読めない");
            if (await OfferPolicy.PrepareDevelopmentTerms(session, current) is string unready) return $"{listed}未送信。{unready}";
            if (!await Ctx.Load() || !current() || await Resolve(player, development: true) != id ||
                !await Clear() || !OfferPolicy.MeetsAffiliateLoanCriteria(true, await Status()))
                return listed + "所属・移籍案件・貸出指定の再確認待ち";
            int send = SendIndex(await OfferActions(session));
            var terms = await OfferPolicy.DevelopmentTerms(session);
            if (send < 0 || !OfferPolicy.DevelopmentTermsOk(terms, await PlainLoan()) || !current())
                return listed + "送信条件が未確認";
            var record = TransferAttemptStore.Current.Record(new(scope.Save, player.ToString(System.Globalization.CultureInfo.InvariantCulture),
                OfferPolicy.DevelopmentMarket, TransferAttemptStore.Fingerprint(new { day, terms }), day));
            if (record != TransferAttemptStore.WriteResult.Recorded) return listed + "重複または送信記録を確認できない";
            dispatched = true;
            string resultText = await Transfers.Press(session, send) ? "打診をFMが受理" : "送信結果を照合待ち";
            return $"{listed}TransferRoom：{resultText}。{terms.Role}、給与負担 {terms.Playing}／{terms.Unplayed}、買取なし";
        }
        finally
        {
            try { if (edited && !dispatched && scope == Ctx.Scope) await LoanBids.Revert(session); }
            finally { Gate.Release(); }
        }
    }
}
