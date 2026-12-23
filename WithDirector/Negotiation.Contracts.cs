using System.Text.RegularExpressions;

namespace WithDirector;

internal static partial class Negotiation
{
    internal const string AwaitingContractSendConfirmation = "送信結果を照合待ち";
    internal const string AwaitingPlayerResponse = "本人の返答待ち";

    static string AcquisitionContractReference(string transferSession)
    {
        var session = Regex.Match(transferSession ?? "",
            @"\A825307168:137,1097102964:-1,1130527075:(\d+),1131637859:(\d+),1194550122:-8388609,1198877028:(\d+),1348620377:(\d+),1348825715:(\d+)\z");
        var ids = session.Groups;
        return session.Success ? $"825307168:20,1130527075:{ids[1].Value},1198877028:{ids[3].Value},1348620377:{ids[4].Value},1348825715:{ids[5].Value}" : null;
    }

    static bool CanAdvanceContract(Deal deal) => deal.Status == "合意"
        && deal.AgreedFeeGbp is > 0 && double.IsFinite(deal.AgreedFeeGbp.Value)
        && TransferFeeHold(deal, TransferCurrency.DisplayRate) == null
        && deal.ApprovedContractWageGbp is > 0 && double.IsFinite(deal.ApprovedContractWageGbp.Value)
        && deal.VerifiedEstimateGbp is > 0 && double.IsFinite(deal.VerifiedEstimateGbp.Value)
        && !string.IsNullOrWhiteSpace(deal.ApprovedPlayingTime)
        && deal.ActivityOfferId > 0 && deal.ContractOfferState == null;

    // The agreed bid of the same group that goes first: one whose contract offer is already out, else the one with
    // the higher score (the older offer id on a tie).
    static Deal LeadingInGroup(Deal deal) => deal.ByManager || deal.Group is null or "?" ? null : Deals.FirstOrDefault(other => other != deal
        && SameSlot(other, deal) && other.Status == "合意"
        && (other.ContractOfferState != null || CanAdvanceContract(other)
            && (other.Score > deal.Score || other.Score == deal.Score && other.ActivityOfferId < deal.ActivityOfferId)));

    // an agreed signing whose contract offer the app still has to send
    internal static bool ContractStepPending => Deals.Any(deal => deal.ContractOfferState == null && CanAdvanceContract(deal)
        && deal.AcquisitionCostHoldDay != Ctx.CurrentGameDay && LeadingInGroup(deal) == null && AcquisitionHold(deal) == null);

    static async Task<string> BeforeAcquisition(Deal deal)
    {
        if (AcquisitionHold(deal) is string blocked) return blocked;
        if (!long.TryParse(PlayerId(deal.Session), out long id)) return "ERROR 獲得選手を照合できない";
        return await SigningFitness.Check(id) ?? AcquisitionHold(deal);
    }

    static string AcquisitionHold(Deal deal)
    {
        long id = long.TryParse(PlayerId(deal.Session), out long parsed) ? parsed : 0;
        // a bid from before this was kept counts those who come from now on
        if (deal.SquadAtOffer == null && SquadEval.Fresh) deal.SquadAtOffer = SquadEval.KnownPlayers(id);
        if (deal.ByManager) return TransferFeeHold(deal, TransferCurrency.DisplayRate)
            ?? SigningFitness.ReportBlock(Transfers.Stored(id)) ?? RegistrationSlots.DeadlineSigningBlock(id);
        return TransferFeeHold(deal, TransferCurrency.DisplayRate)
            ?? WindowPlan.AcquisitionHold(deal.Group, id, youth: ContractRenewals.IsDevelopment(deal.ApprovedPlayingTime),
                agreed: deal.Status == "合意", squadThen: deal.SquadAtOffer);
    }

    internal static string TransferFeeHold(Deal deal, double displayRate)
    {
        double limit = deal.Limit * (deal.OfferCurrencyRate ?? displayRate);
        if (!(deal.Ceiling > 0) || !double.IsFinite(deal.Ceiling) || !(limit > 0) || !double.IsFinite(limit))
            return "提示時の移籍金上限を確認できないため自動交渉を保留";
        // what the manager agreed himself is his decision
        if (!deal.ByManager && deal.AgreedFeeGbp is double fee && (!double.IsFinite(fee) || Math.Round(fee, 2) > Math.Round(limit, 2)))
            return "合意した移籍金が上限を超えるため選手契約を保留";
        return null;
    }

    internal static async Task CheckPlayerContracts()
    {
        // also with nothing tracked: an agreement made outside the app stops FM until the SD takes it over (Mbaye's
        // card waited unanswered while the ledger held nothing open)
        if (!Transfers.AcquisitionEnabled) return;
        await AdvanceAcceptedPlayerContracts();
    }

    static async Task AdvanceAcceptedPlayerContracts()
    {
        var contracts = await ReadTrackedContractOffers();
        if (await StartAgreedContractTalks()) contracts = await ReadTrackedContractOffers();
        if (contracts.Count > 0) await AdvancePlayerContracts(contracts, await Inbox.Recent());
    }

    static async Task AdvancePlayerContracts(IEnumerable<Deal> contracts, IEnumerable<Inbox.Item> inbox)
    {
        if (!Transfers.AcquisitionEnabled) return;
        var save = (Club: Ctx.SaveKey, Day: Ctx.CurrentGameDay);
        if (save.Club == null || save.Day == null) return;
        var agreed = contracts.Where(deal => deal.Status == "合意").ToList();
        foreach (var deal in agreed.Where(row => row.ContractOfferState == null && row.VerifiedEstimateGbp is not > 0
            && row.AgreedFeeGbp is > 0 && row.ApprovedContractWageGbp is > 0))
        {
            if (!long.TryParse(PlayerId(deal.Session), out var id)) continue;
            var target = await Transfers.TargetFor(id);
            if (target == null || Planner.Id(target.Ref) != id) continue;
            var cost = await ContractRenewals.AcquisitionCost(target.Ref);
            if (cost is not { HasAddOns: true, WageGbp: > 0 } || save != (Ctx.SaveKey, Ctx.CurrentGameDay) || !Deals.Contains(deal)) continue;
            var rate = deal.OfferCurrencyRate ?? TransferCurrency.DisplayRate;
            deal.VerifiedEstimateGbp = deal.AgreedFeeGbp + cost.FixedGbp * Math.Max(1, deal.ApprovedContractWageGbp.Value / cost.WageGbp) + cost.AppearanceGbp;
            deal.Tco = deal.VerifiedEstimateGbp.Value / rate;
            deal.OfferCurrencyRate = rate;
            Save();
        }
        // say why an agreed bid does not reach the contract talk (once per reason)
        foreach (var deal in agreed.Where(deal => deal.ContractOfferState == null && !CanAdvanceContract(deal)))
        {
            if (TransferFeeHold(deal, TransferCurrency.DisplayRate) is string feeHold)
            {
                ReportHold(deal, feeHold);
                continue;
            }
            var missing = new List<string>();
            if (deal.AgreedFeeGbp is not > 0) missing.Add("合意した移籍金の総額");
            if (deal.ApprovedContractWageGbp is not > 0) missing.Add("代理人の週給上限");
            if (deal.VerifiedEstimateGbp is not > 0) missing.Add("提示時の総費用の見積もり");
            if (string.IsNullOrWhiteSpace(deal.ApprovedPlayingTime)) missing.Add("起用の希望");
            if (deal.ActivityOfferId is not > 0) missing.Add("FMのオファーID");
            ReportHold(deal, $"選手契約は手動で確認：{string.Join("、", missing)}が無い");
        }
        foreach (var deal in agreed.Where(deal => CanAdvanceContract(deal) || deal.ContractOfferState == AwaitingContractSendConfirmation))
        {
            if (deal.ContractOfferState == null && inbox.Any(item => IsAgreementNotice(item) && IsAgreementFor(item, deal))) continue;
            string expectedSession = deal.Session;
            string reference = AcquisitionContractReference(expectedSession);
            if (reference == null) continue;
            if (deal.AcquisitionPromiseEndAttempted)
            {
                if (await ContractRenewals.HasEndedAcquisitionPromises(reference) && await Ctx.Load()
                    && save == (Ctx.SaveKey, Ctx.CurrentGameDay) && deal.Session == expectedSession && Deals.Contains(deal))
                {
                    var previous = (deal.Status, deal.Note, deal.Closed);
                    deal.Status = "決裂";
                    deal.Note = deal.ContractRefusals > 0 && deal.AcquisitionRoleRefusals == 0
                        ? "契約条件が合わず、FMで交渉の終了を確認" : "起用条件が合わず、FMで予備交渉の終了を確認";
                    deal.Closed = Ctx.CurrentGameDay?.ToString("yyyy/M/d");
                    if (Save())
                    {
                        Log.Add($"交渉：{deal.Player}（{deal.Club}）→ {deal.Status}：{deal.Note}");
                        LogDeal(deal, "獲得選手の契約", deal.Status, deal.Note);
                    }
                    else (deal.Status, deal.Note, deal.Closed) = previous;
                }
                continue;
            }
            // one signing per group (spec 1.4): a second agreed bid in the same group gets no contract offer
            if (deal.ContractOfferState == null && LeadingInGroup(deal) is Deal leader)
            {
                ReportHold(deal, $"{PlaceOf(deal)}は{leader.Player}の契約を先に進めているため、正式提示は保留");
                continue;
            }
            bool Record(string state)
            {
                if (save != (Ctx.SaveKey, Ctx.CurrentGameDay) || deal.Session != expectedSession || !Deals.Contains(deal)) return false;
                string previous = deal.ContractOfferState;
                deal.ContractOfferState = state;
                if (Save()) return true;
                deal.ContractOfferState = previous;
                return false;
            }
            if (deal.ContractOfferState == AwaitingContractSendConfirmation)
            {
                // A restart may have happened after sending but before saving the response stage.
                // This branch only reconciles the already-attempted send, never dispatches it again.
                if (await ContractRenewals.HasSentAcquisitionOffer(reference) && Record(AwaitingPlayerResponse))
                {
                    Log.Add($"獲得契約：{deal.Player}：FMで本人の返答待ちを再確認");
                    LogDeal(deal, "獲得選手の契約", "本人の返答待ち", "FMで契約オファー送信を確認。");
                }
                continue;
            }
            if (deal.AcquisitionCostHoldDay == save.Day) continue;
            if (await BeforeAcquisition(deal) is string blocked) { ReportHold(deal, blocked); continue; }
            async Task<bool> StillEligible()
            {
                if (!await Ctx.Load() || save != (Ctx.SaveKey, Ctx.CurrentGameDay) || !CanAdvanceContract(deal)
                    || AcquisitionHold(deal) != null) return false;
                return (await ReadTrackedContractOffers()).Contains(deal) && deal.Session == expectedSession;
            }
            bool RecordPromiseAction(bool end)
            {
                if (save != (Ctx.SaveKey, Ctx.CurrentGameDay) || deal.Session != expectedSession
                    || !Deals.Contains(deal) || (end ? deal.AcquisitionPromiseEndAttempted : deal.AcquisitionPromiseProposed)) return false;
                if (end) deal.AcquisitionPromiseEndAttempted = true;
                else deal.AcquisitionPromiseProposed = true;
                if (Save()) return true;
                if (end) deal.AcquisitionPromiseEndAttempted = false;
                else deal.AcquisitionPromiseProposed = false;
                return false;
            }
            void HoldCostForToday()
            {
                if (save == (Ctx.SaveKey, Ctx.CurrentGameDay) && deal.Session == expectedSession)
                    deal.AcquisitionCostHoldDay = save.Day;
            }
            var refusals = (deal.AcquisitionRoleRefusals, deal.AcquisitionRoleRefusalDay, deal.AcquisitionPromiseProposed, deal.AcceptedRole,
                deal.ContractRefusals, deal.ContractRefusalDay);
            var result = await ContractRenewals.OfferForAcquisition(deal, reference, StillEligible, Record,
                RecordPromiseAction, HoldCostForToday);
            if (refusals != (deal.AcquisitionRoleRefusals, deal.AcquisitionRoleRefusalDay, deal.AcquisitionPromiseProposed, deal.AcceptedRole,
                deal.ContractRefusals, deal.ContractRefusalDay)) Save();
            if (result != deal.LastContractReport)
            {
                deal.LastContractReport = result;
                Log.Add($"獲得契約：{deal.Player}：{result}");
                LogDeal(deal, "獲得選手の契約", deal.ContractOfferState ?? "条件確認中", result);
            }
        }
    }
}
