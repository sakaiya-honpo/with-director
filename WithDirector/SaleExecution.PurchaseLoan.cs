namespace WithDirector;

internal static partial class SaleExecution
{
    const string BuyMenu = "TransferOfferLoanAvailableFutureLoanToBuyFees";
    const string BuyFees = "TransferOfferLoanFutureLoanToBuyFees";

    internal static bool MatchesPurchase(string label, bool mandatory) => mandatory
        ? label?.Trim() is "買取義務金" or "買取義務" or "Mandatory Future Fee"
        : label?.Trim() is "買取オプション" or "買取オプション金" or "任意買取金額" or "Optional Future Fee";

    static async Task<object> LoanField(string reference, string field)
    {
        string path = "@saleLoan." + field;
        var (result, _) = await Game.Rpc(Ref("saleLoan", reference), Read(path));
        return Key(result.LastOrDefault(), path);
    }

    static async Task<string> PurchaseClause(string session, bool mandatory, bool add)
    {
        if (await LoanField(session, BuyFees) is not List<object> fees) return null;
        if (fees.Count == 0 && add)
        {
            if (await LoanField(session, BuyMenu) is not List<object> menu) return null;
            var matches = menu.Select(Map).Where(item => item != null && item.GetValueOrDefault("726j") is not true)
                .Select(item => Map(item.GetValueOrDefault("RowD")) ?? item)
                .Where(row => row.GetValueOrDefault("ptvl") is double && MatchesPurchase(row.GetValueOrDefault("qvJ6") as string, mandatory)).ToList();
            if (matches.Count != 1) return null;
            await Game.Rpc(Ref("saleLoan", session), new { op = "event", target = "@saleLoan", id = "0000007A", data = new { newrecord = matches[0] } },
                new { op = "wait", ms = 700 });
            return await PurchaseClause(session, mandatory, false);
        }
        if (fees.Count != 1 || OfferPolicy.RefBody(fees[0] as string) is not string clause) return null;
        return MatchesPurchase(await LoanField(clause, "Description") as string, mandatory) ? clause : null;
    }

    internal static async Task<string> OfferPurchaseLoan(long playerId, bool mandatory, double price,
        (string Save, string Session, DateTime? Day) scope, bool automatic = false)
    {
        string kind = mandatory ? "買取義務付きレンタル" : "買取オプション付きレンタル";
        if (Game.ReadOnly || !double.IsFinite(price) || price <= 0 || !await Gate.WaitAsync(0)) return "貸出の売り込みを保留";
        string session = null;
        bool edited = false, dispatched = false;
        try
        {
            bool Allowed() => !Game.ReadOnly && scope == Ctx.Scope && scope.Save != null && scope.Day.HasValue
                && Settings.Current.SaleStance(playerId) != SquadEval.StanceProtect
                && (!automatic || Settings.Current.autoListing && SdListing.CanAct);
            if (!await Ctx.Load() || !Allowed() || await Resolve(playerId) is not { IsLoanIn: false } id
                || SquadEval.Find(playerId) is not { RequiredGoalkeeper: false } player) return "自クラブの売却可能な選手を確認できない";
            if (automatic && (!player.Listed || !(SdListing.OutOfUse(player) || Settings.Current.SaleStance(playerId) == SquadEval.StanceSell)
                || (await Actual(id)).Status != 0)) return "掲載状態を確認待ち";
            var activity = await OfferPolicy.ReadActivityIndex(outgoing: true);
            if (activity == null || Planner.Id(activity.Club) != id.Club) return "進行中の売却・貸出案件を照合待ち";
            foreach (var row in activity.Players.Where(row => row.Id == playerId))
            {
                var offers = await OfferPolicy.ReadActivityOfferReferences(activity, row);
                if (offers == null || offers.Count > 0) return "既存の移籍案件を優先。売り込みを保留";
            }
            session = id.Offer;
            if (!Allowed() || !await LoanBids.Clean(session)) return "FMの貸出下書きを確認待ち";
            edited = true;
            await LoanBids.SetType(session, 3);
            if (await LoanField(session, "TransferOfferType") is not 3d || !Allowed()) return "貸出への切替を確認できない";
            var clause = await PurchaseClause(session, mandatory, true);
            if (clause == null || !await OfferClauses.SetCash(clause, price)) return $"{kind}の条項・金額をFMで確認できない。未送信";
            if (!await Ctx.Load() || !Allowed() || await Resolve(playerId) != id || await LoanField(session, "TransferOfferType") is not 3d
                || await PurchaseClause(session, mandatory, false) != clause || await OfferClauses.Cash(clause) != price)
                return "貸出条件の再照合待ち";
            int send = SendIndex(await OfferActions(session));
            if (send < 0 || !Allowed()) return "TransferRoomの送信操作を確認できない";
            var record = TransferAttemptStore.Current.Record(new(scope.Save, $"{id.Manager}:{id.Club}:{id.Id}", "transfer-room-loan",
                TransferAttemptStore.Fingerprint(new { mandatory, price, Deadline = scope.Day?.AddDays(ClubContext.DaysToClose ?? 0) }), scope.Day));
            if (record != TransferAttemptStore.WriteResult.Recorded) return "同条件の送信記録を確認待ち";
            dispatched = true;
            string result = await Transfers.Press(session, send) ? "送信操作をFMが受理" : "送信結果を照合待ち";
            return $"{kind} £{price:N0}：{result}";
        }
        catch (Exception error) { return $"{kind}：{error.Message}"; }
        finally
        {
            try { if (edited && !dispatched && scope == Ctx.Scope) await LoanBids.Revert(session); }
            finally { Gate.Release(); }
        }
    }
}
