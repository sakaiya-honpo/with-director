using System.Text.RegularExpressions;

namespace WithDirector;

internal static partial class OfferPolicy
{
    const string OfferCounter = "オファー交渉";
    const int MaxFeeSteps = 24;

    internal static string RefBody(string reference)
    {
        int start = reference?.IndexOf('[') ?? -1;
        return start >= 0 && reference.EndsWith("]") ? reference[(start + 1)..^1] : null;
    }

    static async Task<Dictionary<string, object>> ReadOffer(string reference, params string[] fields)
    {
        var (r, _) = await Game.Rpc(new { op = "var", name = "sdSale", refText = reference },
            new { op = "read", timeout = 3, paths = fields.Select(field => "@sdSale." + field).ToArray() });
        return r.LastOrDefault() as Dictionary<string, object> ?? new();
    }

    internal static async Task<(string Reference, double? Upfront, double? Total, bool Installments)> GuaranteedFee(
        string session, Action<string> describe = null, bool buying = false)
    {
        var row = await ReadOffer(session, "HumanIsBuying", "TransferOfferTransferBaseOptions", "GuaranteedCostBreakdownStringList");
        if (row.GetValueOrDefault("@sdSale.HumanIsBuying") is not bool humanIsBuying || humanIsBuying != buying
            || row.GetValueOrDefault("@sdSale.TransferOfferTransferBaseOptions") is not List<object> entries) return default;
        var matches = entries.OfType<string>().Where(entry => entry.Contains("1131180905:1667330920,", StringComparison.Ordinal)).Take(2).ToList();
        string reference = matches.Count == 1 ? RefBody(matches[0]) : null;
        if (reference == null) return default;
        var cash = await ReadOffer(reference, "TransferOfferClauseCashValue");
        var value = cash.GetValueOrDefault("@sdSale.TransferOfferClauseCashValue") as Dictionary<string, object>;
        double? upfront = value?.GetValueOrDefault("ptvl") as double?;
        var breakdown = row.GetValueOrDefault("@sdSale.GuaranteedCostBreakdownStringList") as List<object>;
        var parsed = TransferClauses.ReadGuaranteedBreakdown(breakdown);
        var total = upfront is >= 0 && TransferClauses.MatchesCash(parsed, value?.GetValueOrDefault("qvJ6") as string)
            ? parsed.InPounds(Settings.Current.gbpPerEuro, nativeCash: upfront) : null;
        if (describe != null)
        {
            describe($"頭金 {value?.GetValueOrDefault("qvJ6")}（£{upfront:N0}）");
            foreach (var term in breakdown?.OfType<Dictionary<string, object>>() ?? Enumerable.Empty<Dictionary<string, object>>())
                describe($"{term.GetValueOrDefault("ptvl")} {term.GetValueOrDefault("qvJ6")}");
            if (total is double verified) describe($"算定した確定移籍金 £{verified:N0}");
        }
        bool installments = breakdown?.OfType<Dictionary<string, object>>()
            .Any(row => (row.GetValueOrDefault("ptvl") as string)?.StartsWith("分割払い", StringComparison.Ordinal) == true) == true;
        return (reference, upfront, total, installments);
    }

    internal sealed record InstallmentClause(string Reference, double Amount);

    internal static async Task<InstallmentClause> ReadSingleInstallment(string session, string cashReference, double expectedAmount)
    {
        const string prefix = "@sdSale.";
        var state = await ReadOffer(session, "HumanIsBuying", "TransferOfferType",
            "TransferOfferTransferBaseOptions", "TransferOfferAdditionalFees");
        long context = TransferActivityId(session, "1198877028");
        if (context <= 0 || state.GetValueOrDefault(prefix + "HumanIsBuying") is not true
            || state.GetValueOrDefault(prefix + "TransferOfferType") is not 1d || expectedAmount <= 0
            || state.GetValueOrDefault(prefix + "TransferOfferTransferBaseOptions") is not List<object> basics)
            return null;
        var extra = state.GetValueOrDefault(prefix + "TransferOfferAdditionalFees") as List<object> ?? new();
        var references = basics.Concat(extra).OfType<string>()
            .Where(item => item.StartsWith("TransferOfferClauseReference[", StringComparison.Ordinal)
                && TransferActivityId(item, "1198877028") == context)
            .Select(RefBody).Where(item => item != null && item != cashReference).Distinct().ToList();
        var matches = new List<InstallmentClause>();
        foreach (var reference in references)
        {
            var clause = await ReadOffer(reference, "Description", "TransferOfferClauseCashValue");
            if (clause.GetValueOrDefault(prefix + "Description") is not string label
                || !label.StartsWith("分割払い", StringComparison.Ordinal)) continue;
            var cash = clause.GetValueOrDefault(prefix + "TransferOfferClauseCashValue") as Dictionary<string, object>;
            if (cash?.GetValueOrDefault("ptvl") is not double amount || !double.IsFinite(amount) || amount <= 0) return null;
            matches.Add(new(reference, amount));
        }
        // the expected amount comes from FM's breakdown, shown rounded (「£1,200万」 for £11,994,276: Madjo's counter
        // was never made, Tottenham); the clause's own amount is exact
        return matches.Count == 1 && Math.Abs(matches[0].Amount - expectedAmount) <= DisplayRounding(expectedAmount) ? matches[0] : null;
    }

    // how far a pound amount FM shows rounded can be from the exact one: FM rounds to a "nice" figure, not to the
    // last 万 (£8,940,000 shown as 「£900万」, £730,684 as 「£72.5万」; Madjo's counter, Tottenham)
    internal static double DisplayRounding(double amount) => Math.Max(0.01, Math.Abs(amount) * 0.03);

    static async Task AdvanceBid(Decision decision, Bid bid, bool act, List<Bid> alternatives)
    {
        var scope = Ctx.Scope;
        var player = SquadEval.Find(bid.PlayerId);
        string offer = RefBody(bid.OfferRef);
        string session = LoanSession(bid.Activity, bid.ClubRef);
        if (player == null || offer == null || session == null
            || TransferActivityId(bid.ClubRef, "1198877028") != TransferActivityId(bid.Activity, "1198877028")
            || await ReadSalePhase(bid) != LoanPhase.Pending) return;
        async Task Reject()
        {
            if (!CanActOnSale() || await ReadSalePhase(bid, requiresOriginalStatus: true) != LoanPhase.Pending) return;
            var (result, _) = await Game.Rpc(new { op = "var", name = "sdReject", refText = offer },
                new { op = "event", id = "3769516A", target = "@sdReject" });
            if (await ConfirmSaleReply(bid, LoanPhase.Declined))
            {
                decision.Verdict = "SDが見送り";
                decision.Reason += "。FM移籍活動で拒否を確認";
            }
            else if (result.ElementAtOrDefault(1) is true)
                decision.Reason += "。拒否操作の応答あり、FMで照合待ち";
            else decision.Reason += "。拒否操作の応答を確認できない";
        }

        if (act && player.Group == "GK" && SquadEval.Last.Any(keeper => keeper.Id == player.Id))
            await SquadEval.RefreshSaleAvailability(force: true);
        if (scope != Ctx.Scope) return;
        long context = TransferActivityId(bid.OfferRef, "1198877028");
        var (result, _) = await Game.Rpc(
            new { op = "var", name = "sdSalePlayer", refText = $"825307168:28,1198877028:{context},1685218662:{player.Id}" },
            new { op = "read", timeout = 2, paths = new[] { "@sdSalePlayer.Club", "@sdSalePlayer.ContractClub" } });
        if (scope != Ctx.Scope) return;
        var owner = result.LastOrDefault() as Dictionary<string, object>;
        bool? loanIn = SquadEval.LoanInByOwnership(bid.Identity.SellerId,
            Planner.Id(owner?.GetValueOrDefault("@sdSalePlayer.Club") as string),
            Planner.Id(owner?.GetValueOrDefault("@sdSalePlayer.ContractClub") as string));
        if (player.RequiredGoalkeeper || loanIn == true)
        {
            decision.Verdict = "拒否";
            decision.Reason = player.RequiredGoalkeeper ? "プランナーと負傷状況から必要なGKとして残す" : "FMで期限付移籍で加入中";
            if (act) await Reject();
            return;
        }
        if (loanIn == null)
        {
            decision.Verdict = "SD保留";
            decision.Reason += "。FMで契約の所属を確認できない";
            return;
        }

        var (buttons, _) = await Transfers.SessionButtons(session);
        // the club answered our counter with a new bid and FM kept our edited draft (「オファー交渉」 and no 「承諾」; Capaldo,
        // Hamburg, as Janjić's loan): the draft goes back to the club's bid before it is judged
        if (act && buttons.Contains(OfferCounter) && !buttons.Contains("承諾") && await ReadSalePhase(bid) == LoanPhase.Pending)
        {
            await Game.Rpc(new { op = "var", name = "sdSaleReset", refText = session },
                new { op = "event", target = "@sdSaleReset", id = "00000078" }, new { op = "wait", ms = 500 });
            (buttons, _) = await Transfers.SessionButtons(session);
        }
        var (cashRef, upfront, amount, installments) = await GuaranteedFee(session);
        if (scope != Ctx.Scope) return;
        if (!bid.Loan && scope.Day is DateTime saleDay && SquadContinuity.Retain(player, saleDay, amount) is string retain)
        {
            if (amount is not >= 0 || retain.Contains("未確認") || retain.Contains("再取得"))
            {
                decision.Verdict = "保留";
                decision.Reason = retain;
                decision.Act = false;
                return;
            }
            decision.Verdict = "拒否";
            decision.Reason = retain;
            decision.Act = true;
            if (act) await Reject();
            return;
        }
        decision.SaleInstallments = installments;
        var replacement = await SaleReplacement.Find(player, amount, TransferActivityId(bid.OfferRef, "1198877028"));
        await SaleBaseValue.Note(player);
        double saleFloor = SaleValuation.Floor(player, SaleRatio(player, replacement) * SaleScale, replacement?.Covered == true);
        // An edited draft shows 「オファー交渉」. Its terms are not the received bid.
        // the club came back with the terms of our own counter (Capaldo £2.4m): the talk keeps our draft with no
        // 「承諾」, the notice has it. The draft is the club's bid now: judged, and answered on the notice.
        if (buttons.Contains(OfferCounter) && !buttons.Contains("承諾") && act && CanActOnSale()
            && decision.Item?.Buttons?.Contains("承諾") == true && amount is double offered
            && await ReadSalePhase(bid) == LoanPhase.Pending)
        {
            double floor = saleFloor;
            // what the DoF asked himself is what he takes: the value can move in between (Capaldo, his counter £2.4m
            // turned down at a new floor £2.46m)
            long countered = TransferActivityId(bid.OfferRef, "1768842360");
            if (Ctx.SaveKey is string thisSave)
            {
                var last = CounterAttempts(thisSave, RefBody(bid.OfferRef), bid.Identity, SaleCounterAction).LastOrDefault();
                if (last?.AskedGbp is double asked && replacement == null) floor = Math.Min(floor, asked);
                else if (replacement == null && player.SellClass != "売却不可" && offered < floor
                    && Settings.Current.saleCounterAsked.TryGetValue($"{thisSave}:{countered}", out double legacyAsked)
                    && offered >= legacyAsked)
                {
                    decision.Verdict = "SD保留";
                    decision.Reason += "。旧台帳の対案額が現在のFMオファーと同じ案件か確認待ち";
                    return;
                }
            }
            bool take = player.SellClass != "売却不可" && offered >= floor;
            string label = take ? "承諾" : decision.Item.Buttons.Contains("拒否") ? "拒否" : null;
            if (label != null)
            {
                await Game.Rpc(new { op = "var", name = "sdSaleReset2", refText = session },
                    new { op = "event", target = "@sdSaleReset2", id = "00000078" });
                string sent = await Inbox.Respond(decision.Item.Id, label,
                    other => other.Id == decision.Item.Id && bid.Identity.MatchesIncomingNotice(other));
                bool confirmed = await ConfirmSaleReply(bid, take ? LoanPhase.Contract : LoanPhase.Declined);
                decision.Verdict = confirmed ? take ? "SDが再提示を承諾" : "SDが見送り" : "返答の結果を照合待ち";
                decision.Act = false;
                decision.Reason = $"{bid.Club}。FMオファー #{TransferActivityId(bid.OfferRef, "1768842360")}。対案に応じた再提示 £{offered:N0}、SDの下限 £{floor:N0}"
                    + $"。通知で「{label}」（{sent}）" + (replacement == null ? "" : $"。{replacement.Reason}");
                return;
            }
        }
        if (buttons.Contains(OfferCounter))
        {
            decision.Verdict = "SD保留";
            decision.Reason = $"{bid.Club}。FMオファー #{TransferActivityId(bid.OfferRef, "1768842360")}。FMの下書きが編集中。受信した条件を確認待ち";
            return;
        }
        if ((installments || replacement != null) && amount is double guaranteed)
        {
            JudgeSale(decision, player, guaranteed / TransferCurrency.DisplayRate, replacement);
            string terms = installments ? "（分割込み）" : "";
            decision.Reason = $"{bid.Club}。FMオファー #{TransferActivityId(bid.OfferRef, "1768842360")}。確定移籍金 £{guaranteed:N0}{terms}。{decision.Reason}";
        }
        else if (installments && player.SellClass != "売却不可")
        {
            decision.Verdict = "SD保留";
            decision.Reason += "。分割払い込みの確定移籍金を確認できない";
            return;
        }

        if (replacement != null && amount == null && Negotiation.MaxMoney(bid.Amount) > 0)
        {
            decision.Verdict = "SD保留";
            decision.Act = false;
            decision.Reason += "。主力売却の確定額を確認できない";
            return;
        }

        // a rejection needs no fee clause: a £0 bid has none to read, and was left open as 「保証額を確認できず保留」
        // while FM waited (Bomers, Hamburg)
        if (bid.Loan || player.ValueGbp <= 0 || decision.Verdict is not ("承諾を推奨" or "SDが対案"))
        {
            if (decision.Act && act) await Reject();
            return;
        }
        if (cashRef == null || !buttons.Contains("承諾")) return;
        if (amount == null || upfront == null)
        {
            decision.Reason += "。保証額を確認できず保留";
            return;
        }
        double minimum = saleFloor;
        bool competingSale = alternatives.Count != 0;
        if (alternatives.Count == 1 && alternatives[0].ContractRef != null
            && LoanSession(alternatives[0].Activity, alternatives[0].ClubRef) is string rivalSession)
        {
            var other = alternatives[0];
            var rival = await ReadActivityOffer(other.ContractRef);
            if (rival != null && (other.Identity with { OfferId = TransferActivityId(other.ContractRef, "1768842360") }).Matches(rival.Identity)
                && rival.Status == "契約"
                && (await GuaranteedFee(rivalSession)).Total is double rivalAmount)
            {
                minimum = Math.Max(minimum, rivalAmount);
                decision.Reason += $"。{other.Club}の契約中オファーの保証額 £{rivalAmount:N0}";
            }
        }
        // Several clubs at once (Belocian: Roma, Brighton, PSG, Freiburg, Leverkusen — every one over the
        // floor and none answered, a required task that stopped FM): the best guaranteed fee is taken; once one of
        // them is in contract, every other one is refused.
        string beatenBy = null;
        bool rivalInContract = false;
        if (competingSale)
        {
            foreach (var other in alternatives)
            {
                if (LoanSession(other.Activity, other.ClubRef) is not string otherSession) continue;
                var otherOffer = await ReadActivityOffer(other.OfferRef);
                if (otherOffer != null && other.Identity.Matches(otherOffer.Identity)
                    && otherOffer.Status == "契約")
                    rivalInContract = true;
                if ((await GuaranteedFee(otherSession)).Total is double otherAmount && otherAmount > amount) beatenBy ??= $"{other.Club}（£{otherAmount:N0}）";
            }
        }
        // Keep the cash figure on a fair bid if the only counter is a buy-back.
        bool seekReturn = false;
        if (amount >= minimum && amount < minimum * 1.15 && !competingSale && !installments
            && !player.RegistrationExit && !Finance.PenaltyExpected && !player.WantsOut
            && Settings.Current.SaleStance(player.Id) != SquadEval.StanceSell
            && SquadRights.WantsReturn(player, SdJudgement.Current)
            && !CounterAttempts(Ctx.SaveKey, offer, bid.Identity, SaleCounterAction).Any()
            && await OfferClauses.Present(session, OfferClauses.BuyBack) is { Count: 0 }
            && await OfferClauses.MenuRow(session, OfferClauses.BuyBack) != null)
        {
            if (scope != Ctx.Scope) return;
            seekReturn = true;
            decision.Reason += "。将来の復帰に備え、保証額を維持して買い戻しを打診";
            decision.Verdict = "SDが対案";
            decision.Act = false;
        }
        if (amount >= minimum && !seekReturn)
        {
            decision.Verdict = !competingSale ? "売却条件を承諾可能" : rivalInContract || beatenBy != null ? "SDが見送り（他クラブの条件が上）" : "SDが最良の条件を承諾";
            decision.Act = false;
            decision.Reason = $"{bid.Club}。FMオファー #{TransferActivityId(bid.OfferRef, "1768842360")}。現在の保証額 £{amount:N0}、SDの下限 £{minimum:N0}。{player.SellClass}の条件を満たす"
                + (replacement == null ? "" : $"。{replacement.Reason}")
                + (competingSale ? rivalInContract ? "。他クラブと契約手続き中" : beatenBy != null ? $"。{beatenBy}の方が高い" : $"。競合{alternatives.Count}件の中で保証額が最も高い" : "");
            if (act && competingSale && (rivalInContract || beatenBy != null) && CanActOnSale())
            {
                // FM wants an answer to every one of them at once (Roma stayed a required task while Freiburg's acceptance
                // was still being processed): a lower offer is refused straight away
                await Reject();
            }
            else if (act)
                await AcceptSaleOffer(decision, bid, session, amount.Value);
            return;
        }

        if (!act || !CanActOnSale()) return;
        if (decision.Act)
        {
            await Reject();
            return;
        }
        // Our counter on exactly this offer is on record and the club's own terms are open again: they did not take it
        // up. Raising the draft once more and putting it back left the offer unanswered and FM standing still
        // (Tape, Werder Bremen and Wolfsburg, Bayer).
        if (SentCounter(Ctx.SaveKey, offer, bid.Identity, null,
                FormattableString.Invariant($"sale:{amount.Value:0}"), SaleCounterAction) is { } ownCounter)
        {
            if (!SentBeforeToday(ownCounter))
            {
                decision.Verdict = "対案の結果を照合待ち";
                decision.Reason += "。この条件への対案を本日送信済み。FMの反映待ち";
                return;
            }
            decision.Verdict = "対案に応じず";
            decision.Reason += $"。対案{(ownCounter.AskedGbp is double wanted ? $"（£{wanted:N0}）" : "")}に相手が応じず、保証額 £{amount:N0} は下限 £{minimum:N0} 未満のまま";
            await Reject();
            return;
        }

        double expected = amount.Value;
        var counterScope = Ctx.Scope;
        long offerId = TransferActivityId(bid.OfferRef, "1768842360");
        string Fee(double? value) => value is double number ? $"£{number:N0}" : "取得不可";
        string stop = null;
        bool sending = false, edited = false;
        // put the draft back when nothing was sent, so the next read judges the club's own offer again
        async Task Restore()
        {
            if (sending || !edited || await ReadSalePhase(bid) != LoanPhase.Pending) return;
            await Game.Rpc(new { op = "var", name = "sdSaleDraft", refText = session },
                new { op = "event", target = "@sdSaleDraft", id = "00000078" });
            edited = false;
        }
        try
        {
        // the counter asks above the floor as far as the DoF negotiates (交渉20 → 15% over, 10 → 5%); accepting stays at the floor.
        // The appearance bonus is part of that ask, not on top of it (Kudus £1.72億 was £1.47億 guaranteed
        // and Man City's own £2,450万 bonus): the buyer's bonus is kept and the guaranteed part asks that much less; with
        // none, the DoF's own 10% bonus comes out of the ask. The guaranteed part never goes under the floor.
        double ask = seekReturn ? expected : minimum * SdJudgement.Current.SaleAsk;
        double theirBonus = await OfferClauses.AppearanceBonus(session) ?? 0;
        double ownBonus = seekReturn || theirBonus > 0 ? 0 : OfferClauses.Round(Math.Min(ask * 0.1, Math.Max(0, ask - minimum)));
        double target = seekReturn ? expected : Math.Max(minimum, ask - theirBonus - ownBonus);
        Log.Add($"売却対案 #{offerId} {decision.Player} 目標：合計 {Fee(ask)}（SD評価額 {Fee(SaleValuation.Value(player))}）＝ 確定 {Fee(target)}"
            + (theirBonus > 0 ? $" ＋ 相手の出場数ボーナス {Fee(theirBonus)}" : ownBonus > 0 ? $" ＋ 出場数ボーナス {Fee(ownBonus)}" : ""));
        if (installments)
        {
            if (!CanActOnSale() || !await Ctx.MatchesLiveTeam() || await ReadSalePhase(bid) != LoanPhase.Pending)
                return;
            double requestedUpfront = Math.Ceiling(upfront.Value + target - amount.Value);
            edited = true;
            var (changed, _) = await Game.Rpc(new { op = "var", name = "sdAmount", refText = cashRef },
                new { op = "set", path = "@sdAmount.TransferOfferClauseCashValue", value = requestedUpfront },
                new { op = "wait", ms = 400 });
            var after = await GuaranteedFee(session);
            Log.Add($"売却対案 #{offerId} {decision.Player} 増額後：FM応答 {(changed.ElementAtOrDefault(1) is true ? "あり" : "未確認")}、指定頭金 {Fee(requestedUpfront)}、FM頭金 {Fee(after.Upfront)}、確定総額 {Fee(after.Total)}。承諾下限 {Fee(minimum)}、交渉目標 {Fee(target)}");
            if (after.Upfront is double actual && actual > upfront.Value && after.Total is double total && after.Installments
                && Math.Abs((total - actual) - (amount.Value - upfront.Value)) < 0.01)
                expected = total;
            else
                stop = "増額後の頭金と分割総額を照合できない";
        }
        else
        {
        // one write of the target instead of up to 24 presses of FM's +step (9 presses and about 3 s a counter, Esse);
        // the presses below stay for an amount FM does not take as written
        if (!seekReturn && CanActOnSale() && OfferClauses.RoundUp(target) is var wanted && wanted > expected)
        {
            edited = true;
            var (written, _) = await Game.Rpc(new { op = "var", name = "sdAmount", refText = cashRef },
                new { op = "set", path = "@sdAmount.TransferOfferClauseCashValue", value = wanted },
                new { op = "wait", ms = 400 });
            var after = await GuaranteedFee(session);
            Log.Add($"売却対案 #{offerId} {decision.Player} 増額：FM応答 {(written.ElementAtOrDefault(1) is true ? "あり" : "未確認")}、指定 {Fee(wanted)}、頭金 {Fee(after.Upfront)}、確定総額 {Fee(after.Total)}。直前 {Fee(expected)}、承諾下限 {Fee(minimum)}、交渉目標 {Fee(target)}");
            if (after.Total is double total && total > expected) expected = total;
        }
        for (int step = 0; step < MaxFeeSteps && expected < target; step++)
        {
            if (!CanActOnSale()) return;
            edited = true;
            var (bumped, _) = await Game.Rpc(new { op = "var", name = "sdAmount", refText = cashRef },
                new { op = "event", id = "00000033", target = "@sdAmount" }, new { op = "wait", ms = 150 });
            bool bumpOk = bumped.ElementAtOrDefault(1) is true;
            var after = await GuaranteedFee(session);
            Log.Add($"売却対案 #{offerId} {decision.Player} 増額{step + 1}回目：FM応答 {(bumpOk ? "あり" : "なし")}、頭金 {Fee(after.Upfront)}、確定総額 {Fee(after.Total)}。直前 {Fee(expected)}、承諾下限 {Fee(minimum)}、交渉目標 {Fee(target)}");
            if (!bumpOk || after.Total is not double next || next <= expected)
            {
                stop = !bumpOk ? "頭金増額の応答を確認できない" : after.Total == null
                    ? "増額後の確定総額を取得できない" : "増額後の確定総額が直前の金額を超えない";
                break;
            }
            expected = next;
        }
        }
        // a player the DoF expects to grow is not sold clean: his share of the next sale, and a buy-back where it is worth it
        if (stop == null && expected >= minimum && CanActOnSale() && await ReadSalePhase(bid) == LoanPhase.Pending)
        {
            edited = true;
            var clauses = await OfferClauses.ProtectSale(session, player, expected, buyBack: true, appearance: ownBonus, returnOnly: seekReturn);
            if (clauses == null) stop = "売却条項の変更を照合できない";
            else if (seekReturn && !clauses.Any(x => x.StartsWith("買い戻し額"))) stop = "買い戻しを付けられない";
            else if (clauses.Count > 0)
            {
                decision.Reason += "。売却条項を追加：" + string.Join("、", clauses);
                Log.Add($"売却対案 #{offerId} {decision.Player} 条項：{string.Join("、", clauses)}");
            }
        }
        (buttons, _) = await Transfers.SessionButtons(session);
        int counter = buttons.IndexOf(OfferCounter);
        bool uniqueCounter = counter >= 0 && counter == buttons.LastIndexOf(OfferCounter);
        Log.Add($"売却対案 #{offerId} {decision.Player} 送信前：確定総額 {Fee(expected)}、承諾下限 {Fee(minimum)}、交渉ボタン {(uniqueCounter ? "取得" : "特定できない")}（{(buttons.Count == 0 ? "なし" : string.Join("／", buttons))}）");
        if (stop == null && uniqueCounter && expected >= minimum)
        {
            var phase = await ReadSalePhase(bid);
            var verified = (await GuaranteedFee(session)).Total;
            if (!CanActOnSale() || phase != LoanPhase.Pending || verified != expected || counterScope != Ctx.Scope)
            {
                decision.Verdict = "対案保留";
                decision.Reason += $"。送信直前の再照合で停止（状態 {phase}、確定総額 {Fee(verified)}、下書き {Fee(expected)}）";
                Log.Add($"売却対案 #{offerId} {decision.Player}：{decision.Reason}");
                return;
            }
            // recorded before sending: the same received offer is not countered twice, even after a restart
            if (counterScope.Save is not string save) return;
            var attempt = RecordCounterAttempt(save, offer, bid.Identity, null, null, FormattableString.Invariant($"sale:{amount.Value:0}"),
                SaleCounterAction, askedGbp: expected);
            if (attempt != TransferAttemptStore.WriteResult.Recorded)
            {
                decision.Verdict = "対案保留";
                decision.Reason += attempt == TransferAttemptStore.WriteResult.Duplicate
                    ? "。この受信条件への対案は送信済みのため保留" : "。送信履歴を保存できないため対案を保留";
                return;
            }
            sending = true;
            bool dispatched = await Transfers.Press(session, counter);
            if (await ConfirmSaleReply(bid, LoanPhase.WaitingForClub))
            {
                decision.Verdict = "SDが対案送信";
                decision.Reason += $"。保証額 £{expected:N0} で正式対案。FM移籍活動で相手の返答待ち";
            }
            else
            {
                decision.Verdict = "対案の結果を照合待ち";
                decision.Reason += dispatched ? "。対案操作の応答あり、FMで照合待ち" : "。対案操作の応答を確認できない";
            }
            return;
        }

        decision.Verdict = "対案保留";
        decision.Reason += $"。確定総額 {Fee(expected)}、承諾下限 {Fee(minimum)}、交渉ボタン {(uniqueCounter ? "取得" : "特定できない")}"
            + (stop != null ? $"。{stop}" : "");
        await Restore();
        if (seekReturn && CanActOnSale() && counterScope == Ctx.Scope
            && await ReadSalePhase(bid, requiresOriginalStatus: true) == LoanPhase.Pending
            && (await GuaranteedFee(session)).Total == amount && (await Transfers.SessionButtons(session)).Item1.Contains("承諾"))
        {
            decision.Reason += "。買い戻し交渉不可。元の保証額を再確認し通常の売却判断に戻す";
            await AcceptSaleOffer(decision, bid, session, amount.Value);
            return;
        }
        if (!seekReturn && !installments && buttons.Contains("拒否")) await Reject();
        }
        finally { await Restore(); }
    }

    static bool CanActOnSale() => !Game.ReadOnly && Settings.Current.autoReject && Settings.Current.finalDecision != "delegate";

    static async Task<LoanPhase> ReadSalePhase(Bid bid, bool requiresOriginalStatus = false, bool requiresAcceptButton = false)
    {
        var fields = new List<string>();
        if (requiresOriginalStatus) fields.Add("TransferOfferStatus");
        if (requiresAcceptButton) fields.Add("CanAcceptOffer");
        var state = await ReadActivityOffer(bid.OfferRef, fields.ToArray());
        if (state == null || !bid.Identity.Matches(state.Identity)
            || requiresOriginalStatus && state.Get("TransferOfferStatus") is not 1d
            || requiresAcceptButton && state.Get("CanAcceptOffer") is not true) return LoanPhase.Unknown;
        return GetLoanPhase(state.Status, state.RequiresResponse);
    }

    static Task<bool> ConfirmSaleReply(Bid bid, LoanPhase expected)
        => ConfirmReply(SquadEval.Last.FirstOrDefault(row => row.Id == bid.PlayerId)?.Name, bid.OfferRef, bid.Identity, expected);

    static async Task AcceptSaleOffer(Decision decision, Bid bid, string session, double amount)
    {
        bool Eligible(Inbox.Item item) => item.Kind == 40 && item.Card == 19 && item.CanRespond && !item.Responded
            && bid.Identity.MatchesIncomingNotice(item)
            && item.Buttons.Contains("オファーを確認") && item.Buttons.Contains("承諾")
            && !item.Buttons.Contains("移籍を延期") && !IsLoan(item.Title);

        var notices = (await Inbox.List()).Where(Eligible).ToList();
        if (notices.Count > 1)
        {
            decision.Reason += "。売却オファー通知が複数あり承諾対象を特定できない";
            return;
        }
        if (!CanActOnSale() || await ReadSalePhase(bid, requiresAcceptButton: true) != LoanPhase.Pending) return;

        if ((await GuaranteedFee(session)).Total != amount)
        {
            decision.Reason += "。保証額が変わったため再評価待ち";
            return;
        }
        string result;
        if (notices.Count == 1)
            result = await Inbox.Respond(notices[0], "承諾", Eligible);
        else
        {
            var (buttons, _) = await Transfers.SessionButtons(session);
            int accept = buttons.IndexOf("承諾");
            if (accept < 0 || accept != buttons.LastIndexOf("承諾") || buttons.Contains("移籍を延期")
                || buttons.Contains(OfferCounter) || !CanActOnSale()
                || await ReadSalePhase(bid, requiresOriginalStatus: true, requiresAcceptButton: true) != LoanPhase.Pending)
            {
                decision.Reason += "。FM移籍活動で個別の途中承諾ボタンを確認待ち";
                return;
            }
            result = await Transfers.Press(session, accept) ? "移籍活動から送信" : "移籍活動での操作を照合待ち";
        }
        if (await ConfirmSaleReply(bid, LoanPhase.Contract))
            decision.Verdict = "条件承諾済み";
        else decision.Verdict = "承諾の結果を照合待ち";
        decision.Reason += $"。売却条件の途中承諾操作（{result}）";
    }
}
