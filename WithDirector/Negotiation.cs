using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace WithDirector;

// The DoF runs the club-to-club negotiations itself, up to the point of decision or a breakdown.
// - only one formal offer per position group; older parallel bids can still be reconciled;
// - the ceiling is the DoF's own advice when the negotiation was opened (「€X万を超える額は出さず」);
// - when the selling club answers with its demands (button 「要求を承諾」): accept if the expected total
// (「移籍にかかる想定総額は€X万」) is within the ceiling and the offer is not over the transfer budget, otherwise withdraw;
// - once one offer of a group is agreed, the other offers of that group are withdrawn;
// - after the fee is agreed the deal goes on to the player's terms, where the final decision follows the setting.
// The open negotiations are kept in %APPDATA%\WithDirector\negotiations.json (the session identity is all that is needed).
internal static partial class Negotiation
{
    const string FmCancellation = "FMの移籍活動で取消を確認";
    const string MissingOfferPrefix = "FMの移籍活動にオファー（#";

    internal sealed class Deal
    {
        public string Session { get; set; }
        public string Player { get; set; }
        public string Club { get; set; }
        public string Group { get; set; }
        public double? OfferCurrencyRate { get; set; }
        internal double Rate => OfferCurrencyRate is > 0 ? OfferCurrencyRate.Value
            : VerifiedEstimateGbp is > 0 && Tco > 0 ? VerifiedEstimateGbp.Value / Tco : TransferCurrency.DisplayRate;
        public double Ceiling { get; set; }
        public double Fair { get; set; }      // what the player should cost: the scouts' top value × his transfer status
        public double? DepthFeeCeiling { get; set; }
        public bool DepthSigning { get; set; }
        public string Side { get; set; }      // 「左」/「右」: the place he is signed for; null = the whole group
        // made by the manager in FM: negotiated like the app's own, but the plan's priorities and the other deals of the
        // position do not hold it
        public bool ByManager { get; set; }
        public double? OpeningFeeGbp { get; set; }
        public double? ManagerBid { get; set; } // what he offered himself (display currency): the limit is never under it
        public double Limit => Math.Max(ManagerBid ?? 0,
            DepthFeeCeiling is > 0 ? Math.Min(DepthFeeCeiling.Value, OfferLimit(Ceiling, Fair)) : OfferLimit(Ceiling, Fair));
        public string Status { get; set; } = "提示中";   // 提示中 / 合意 / 決裂 / 撤回 / 終了
        public string Opened { get; set; }
        public string Note { get; set; }
        public double Score { get; set; }
        public double WageGbp { get; set; }   // the weekly wage we expect to pay him (GBP), counted against the wage room
        public double Tco { get; set; }       // 総保有コスト at the limit (display currency)     // Verdict.Score when the offer was made (to swap for a clearly better player)
        public double? VerifiedEstimateGbp { get; set; }
        // a bid paid partly in instalments: the most paid now (display currency, null = the whole limit) and what goes
        // into each later season (GBP)
        public double? UpfrontLimit { get; set; }
        public double DeferredPerSeason { get; set; }
        internal double CashLimit => UpfrontLimit is double cash ? Math.Min(cash, Limit) : Limit;
        public long? ActivityOfferId { get; set; }
        public bool InitialSendPending { get; set; }
        public PendingAcquisitionReply PendingReply { get; set; }
        internal int ReplyAbsences;
        public double? ApprovedContractWageGbp { get; set; }
        public string ApprovedPlayingTime { get; set; }
        public double? ApprovedStarLevel { get; set; }
        public double? AgreedFeeGbp { get; set; }
        public string ContractOfferState { get; set; }
        public bool AcquisitionPromiseProposed { get; set; }
        public bool AcquisitionPromiseEndAttempted { get; set; }
        // the agent answered with a role above the DoF's: how many game days he has, the last of them
        public int AcquisitionRoleRefusals { get; set; }
        public DateTime? AcquisitionRoleRefusalDay { get; set; }
        // the contract talks that ended over the money: how many game days, the last of them
        public int ContractRefusals { get; set; }
        public DateTime? ContractRefusalDay { get; set; }
        public DateTime? ExpectedStart { get; set; }
        // who was at the club or on his way when the offer was made (SquadEval.FilledByAnother)
        public List<long> SquadAtOffer { get; set; }
        public string AcceptedRole { get; set; } // the agent's role the DoF took after his own was refused
        public DateTime? ContractMissingSince { get; set; }
        // counters the DoF has sent to the club's demands for this bid (the fee written down to his limit)
        public int Counters { get; set; }
        // the club's demand (expected total) the last counter answered: the same demand is not countered twice
        public double? CounteredDemand { get; set; }
        public long? CounteredNotice { get; set; } // the reply message a counter was already sent for
        internal string LastContractReport;
        internal string LastHoldReport;
        internal DateTime? AcquisitionCostHoldDay;
        public string SellerHold { get; set; } // the seller's reason while it holds the agreed transfer
        // the game day the bid ended in 決裂 / 撤回, for the wait before the same player is bid for again
        public string Closed { get; set; }
        public bool Active => Status == "提示中";
    }

    const double FairStretch = 1.2;
    // The lower of FM's advised ceiling and the fee allowed by the player's market value.
    internal static double OfferLimit(double sdCeiling, double fair)
        => sdCeiling > 0 && fair > 0 ? Math.Min(sdCeiling, fair * FairStretch) : sdCeiling > 0 ? sdCeiling : fair * FairStretch;
    // A player whose talks failed, were withdrawn or cancelled in FM is left alone for a while, so the same terms are not sent and
    // withdrawn day after day. Older records have no closing day: the day the bid was opened counts.
    internal static bool EndedRecently(long playerId, DateTime today) => playerId > 0 && Deals.Any(d =>
        StartsRetryWait(d.Status, d.Note)
        && long.TryParse(PlayerId(d.Session), out var id) && id == playerId
        && DateTime.TryParseExact(string.IsNullOrWhiteSpace(d.Closed) ? d.Opened : d.Closed,
            "yyyy/M/d", CultureInfo.InvariantCulture, DateTimeStyles.None, out var ended)
        && today.Date >= ended && (today.Date - ended).Days < Settings.Current.offerRetryDays);

    // Only confirmed breakdowns count. The manager cancelling a bid or a missing activity row
    // starts the normal wait, but says nothing about whether the seller refused these terms.
    internal static bool InCurrentWindow(DateTime? ended)
        => ended is DateTime date && WindowPlan.Current is { } plan && Ctx.CurrentGameDay is DateTime today
            && date.Date >= plan.Start.Date && date.Date <= today.Date && date.Date <= plan.End.Date;

    static IEnumerable<Deal> Breakdowns(long playerId)
    {
        if (playerId <= 0 || WindowPlan.Current == null) yield break;
        string key = playerId.ToString(CultureInfo.InvariantCulture);
        foreach (var d in Deals)
            if ((d.Status == "決裂" || d.Status == "終了" && d.AcquisitionPromiseEndAttempted)
                && DateTime.TryParseExact(string.IsNullOrWhiteSpace(d.Closed) ? d.Opened : d.Closed,
                    "yyyy/M/d", CultureInfo.InvariantCulture, DateTimeStyles.None, out var ended)
                && InCurrentWindow(ended) && PlayerId(d.Session) == key)
                yield return d;
    }

    internal static bool BrokeDown(long playerId) => Breakdowns(playerId).Any();

    // Compare every failed bid, not just the latest. Older ledgers only have the ceiling.
    // Once the fee was agreed, the player's terms are what must change.
    internal static bool RepeatsBreakdown(long playerId, double limitGbp, double? openingGbp, double? wageGbp, string role)
    {
        foreach (var d in Breakdowns(playerId))
        {
            if (d.AcquisitionPromiseEndAttempted || d.AgreedFeeGbp.HasValue || d.ContractRefusals > 0 || d.AcquisitionRoleRefusals > 0)
            {
                if (d.ApprovedPlayingTime == role && d.ApprovedContractWageGbp == wageGbp) return true;
            }
            else if (Math.Round(limitGbp) <= Math.Round(d.Limit * d.Rate)
                || openingGbp is double opening && d.OpeningFeeGbp is double previous && Math.Round(opening) <= Math.Round(previous))
                return true;
        }
        return false;
    }

    // Replies can close a deal between day changes. The next acquisition pass covers both dates.
    internal static HashSet<string> RecentlyClosedGroups(DateTime day)
        => Deals.Where(deal => StartsRetryWait(deal.Status, deal.Note)
                && DateTime.TryParseExact(deal.Closed, "yyyy/M/d", CultureInfo.InvariantCulture, DateTimeStyles.None, out var closed)
                && closed.Date >= day.Date.AddDays(-1) && closed.Date <= day.Date
                && !string.IsNullOrWhiteSpace(deal.Group))
            .Select(deal => Transfers.NormalizeOfferGroup(deal.Group)).ToHashSet();

    static bool StartsRetryWait(string status, string note) => status is "決裂" or "撤回"
        || status == "終了" && (note == FmCancellation || note?.StartsWith(MissingOfferPrefix, StringComparison.Ordinal) == true);
    internal static double StatusFactor(string status) => status switch
    {
        null => 1.0,
        var s when s.Contains("売却不可") || s.Contains("放出不可") || s.Contains("非売") => 1.7,
        var s when s.Contains("解除") => 0.5,
        // FM's own short marks too: 「可」 listed, 「リ掲（希）」 listed at his request
        var s when s == "可" || s.StartsWith("リ掲", StringComparison.Ordinal) || s.Contains("移籍リスト") => 0.7,
        _ => 1.0,
    };

    const string LedgerFile = "negotiations.json";
    static List<Deal> s_deals;
    static string s_dealsKey;
    static bool s_dealsAvailable;

    internal static List<Deal> Deals
    {
        get
        {
            if (Ctx.SaveKey is not string save) return new();
            if (s_deals != null && s_dealsKey == save) return s_deals;
            s_dealsKey = save;
            s_dealsAvailable = false;
            try
            {
                var path = SaveFiles.ReadFrom(save, LedgerFile, $"negotiations_{save}.json");
                s_deals = File.Exists(path) ? JsonSerializer.Deserialize<List<Deal>>(File.ReadAllText(path))
                    ?? throw new JsonException("獲得台帳の形式を確認できない。") : new();
                if (s_deals.Any(deal => deal == null)) throw new JsonException("獲得台帳に空の案件がある。");
                s_dealsAvailable = true;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
            {
                s_deals = new();
                Log.Error("交渉台帳の読み取り：", error);
            }
            foreach (var deal in s_deals.Where(row => row.Group == "WB")) deal.Group = "FB";
            return s_deals;
        }
    }

    static bool Save()
    {
        if (Ctx.SaveKey is not string save) return false;
        try
        {
            var deals = Deals;
            if (!s_dealsAvailable || s_dealsKey != save) return false;
            SaveFiles.WriteText(SaveFiles.For(save, LedgerFile),
                JsonSerializer.Serialize(deals, new JsonSerializerOptions { WriteIndented = true, Encoder = Game.Json.Encoder }));
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Log.Error("交渉台帳の保存：", error);
            return false;
        }
    }

    // "€3,100万" / "€1.5億" / "£800万" / "€950,000" → the number (in the user's display currency).
    internal static double? Money(string text, string after)
    {
        var m = Regex.Match(text ?? "", Regex.Escape(after) + @"[^€£$¥0-9]*[€£$¥]\s*([\d,\.]+)\s*(億|万|千)?");
        if (!m.Success || !double.TryParse(m.Groups[1].Value.Replace(",", ""), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var v)) return null;
        return m.Groups[2].Value switch { "億" => v * 1e8, "万" => v * 1e4, "千" => v * 1e3, _ => v };
    }

    // The DoF words his ceiling in several ways (all seen in the log): 「€Xを超える額は出さず／出すべきではない」
    // 「€Xを超える金額は提示しないでください」「€Xは超えないようにしましょう」「上限を€Xに設定しましょう」.
    // The opening bid in the same sentence (「まずは€Y…」) has none of these around it.
    static readonly Regex CeilingText = new(
        @"[€£$¥]\s*(?<v>[\d,\.]+)\s*(?<u>億|万|千)?(?:を超える金?額は(?:出さ|出すべきではない|提示しない)|[をは](?:超えない(?:ように|でください)|上回らないように)|を上限とし)"
        + @"|上限を\s*[€£$¥]\s*(?<v>[\d,\.]+)\s*(?<u>億|万|千)?に設定");

    // The DoF's fair price, the base of every bid (Balde was
    // 妥当€5,300万 and agreed at €7,100万 under the old fair-price model). Wordings seen in the log:
    // 「最初のオファーは€5,300万が妥当そう」「まずは総額€6,700万のオファーを示す」.
    static readonly Regex SdFairText = new(
        @"[€£$¥]\s*(?<v>[\d,\.]+)\s*(?<u>億|万)?(?:が妥当|のオファーを示)");

    internal static double? SdFair(IEnumerable<string> advice)
    {
        foreach (var a in advice)
        {
            var m = SdFairText.Match(a ?? "");
            if (m.Success && double.TryParse(m.Groups["v"].Value.Replace(",", ""), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var v))
                return m.Groups["u"].Value switch { "億" => v * 1e8, "万" => v * 1e4, "千" => v * 1e3, _ => v };
        }
        return null;
    }

    // the fair price a bid is held to: the DoF's own when he states one, else the scouts' value model
    internal static double FairPrice(IEnumerable<string> advice, double scoutFair)
        => SdFair(advice) is double sd && sd > 0 ? sd : scoutFair;

    internal static double? Ceiling(IEnumerable<string> advice)
    {
        double? ceiling = null;
        foreach (var a in advice)
        {
            foreach (Match m in CeilingText.Matches(a ?? ""))
            {
                if (!double.TryParse(m.Groups["v"].Value.Replace(",", ""), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var v)) continue;
                double amount = m.Groups["u"].Value switch { "億" => v * 1e8, "万" => v * 1e4, "千" => v * 1e3, _ => v };
                if (double.IsFinite(amount) && amount > 0) ceiling = Math.Min(ceiling ?? amount, amount);
            }
        }
        return ceiling;
    }

    static double? TransferAmountGbp(string text, double? amount)
        => amount is > 0 ? TransferCurrency.ToPounds(text, amount) : null;

    const string FeeValue = @"(?<currency>[£€])\s*(?<number>(?:\d{1,3}(?:,\d{3})+|\d+)(?:\.\d+)?)\s*(?<unit>億|万|千|[mMkK]|bn)?(?![\d,.万億千A-Za-z])";

    // The fee column of FM's transfer activity: 「£5,200万 (£1.22億)」 with add-ons (the total in brackets), 「£360万」 alone
    // without any. A loan's 「£2.3千（£4.6千）/月」 is neither
    static double? TableFeeGbp(string fee)
    {
        string text = Regex.Replace(fee ?? "", "<[^>]+>", "").Normalize(System.Text.NormalizationForm.FormKC);
        return DisplayedAgreedFeeGbp(Regex.Match(text, @"^\s*" + FeeValue + @"\s*$") is { Success: true } alone ? $"総額{alone.Value.Trim()}" : text);
    }

    // Only the seller's reply to our identified bid (card 87). A plain asking price is not
    // evidence of an agreement. Reject partial prices and multi-amount notices here.
    static double? ReplyDemandGbp(string body)
    {
        string text = Regex.Replace(body ?? "", "<[^>]+>", "").Normalize(System.Text.NormalizationForm.FormKC).Trim();
        var single = Regex.Match(text, @"^[^£€。\r\n]+の移籍金として\s*(?<price>" + FeeValue + @")\s*を希望している。?$");
        return single.Success ? TableFeeGbp(single.Groups["price"].Value) : DisplayedAgreedFeeGbp(text);
    }

    static double? DisplayedAgreedFeeGbp(string fee)
    {
        string text = Regex.Replace(fee ?? "", "<[^>]+>", "").Normalize(System.Text.NormalizationForm.FormKC);
        const string value = FeeValue;
        var totals = Regex.Matches(text, @"(?:(?:想定総額|総額|条件込み|最大移籍金)\s*(?:は|が|で|の)?\s*[:=]?\s*" + value
            + @"|(?:この)?移籍金は最終的に\s*" + value + @"(?=\s*まで(?:上がる|増加)))");
        Match pair = Regex.Match(text, @"^\s*[£€]\s*[\d,.]+\s*[億万千]?\s*\(\s*" + value + @"\s*\)\s*$");
        double? result = null;
        foreach (Match match in pair.Success ? new[] { pair } : totals.Cast<Match>())
        {
            if (!double.TryParse(match.Groups["number"].Value, NumberStyles.Number, CultureInfo.InvariantCulture, out var number)) return null;
            double scale = match.Groups["unit"].Value switch { "億" => 1e8, "万" => 1e4, "千" or "K" or "k" => 1e3, "M" or "m" => 1e6, "bn" => 1e9, _ => 1 };
            var amount = TransferAmountGbp(match.Groups["currency"].Value, number * scale);
            if (amount is not > 0 || result.HasValue && result != amount) return null;
            result = amount;
        }
        return result;
    }

    static async Task<bool?> OverBudget(string session)
    {
        var (r, _) = await Game.Rpc(new { op = "var", name = "o", refText = session },
            new { op = "read", paths = new[] { "@o.TransferBudgetIsOfferOverBudget" } });
        return (r.LastOrDefault() as Dictionary<string, object>)?.GetValueOrDefault("@o.TransferBudgetIsOfferOverBudget") as bool?;
    }

    static string Fmt(double? v) => v is double d ? (d >= 1e8 ? $"{d / 1e8:0.##}億" : $"{d / 1e4:N0}万") : "?";

    // Reserve the slot and budget before dispatch. An ambiguous relay result is reconciled in FM, never retried.
    internal static Deal PrepareInitialOffer(string session, Transfers.Target t, double ceiling, double fair, double tco,
        double? wageGbp, double? verifiedEstimateGbp, double? approvedContractWageGbp, string approvedPlayingTime, double? approvedStarLevel, bool depthSigning, double? depthFeeCeiling,
        double? upfrontLimit = null, double deferredPerSeason = 0, string side = null, double? openingFeeGbp = null)
    {
        var expected = TransferOfferIdentity.FromSession(session);
        if (!(ceiling > 0) || !double.IsFinite(ceiling) || !Transfers.AcquisitionEnabled || Ctx.CurrentGameDay is not DateTime day || Ctx.SaveKey == null
            || expected is not { PlayerId: > 0, BuyerId: > 0, SellerId: > 0 }
            || expected.PlayerId != Planner.Id(t.Ref) || expected.BuyerId == expected.SellerId || Pursuing(expected.PlayerId))
            return null;
        var deal = new Deal
        {
            Session = session, Player = t.Player.Name, Club = t.Player.Club,
            InitialSendPending = true, OpeningFeeGbp = openingFeeGbp,
            ApprovedContractWageGbp = approvedContractWageGbp,
            ApprovedPlayingTime = approvedPlayingTime,
            ApprovedStarLevel = approvedStarLevel,
            DepthSigning = depthSigning, Side = side,
            DepthFeeCeiling = depthFeeCeiling,
            UpfrontLimit = upfrontLimit, DeferredPerSeason = deferredPerSeason,
            Group = Transfers.OfferGroup(t.Player.Position),
            SquadAtOffer = SquadEval.Fresh ? SquadEval.KnownPlayers(expected.PlayerId) : null,
            Ceiling = ceiling, OfferCurrencyRate = TransferCurrency.DisplayRate,
            Fair = fair, Score = t.Score, WageGbp = wageGbp ?? Verdict.ExpectedWageGbp(t.Player), Tco = tco, VerifiedEstimateGbp = verifiedEstimateGbp, Opened = day.ToString("yyyy/M/d", CultureInfo.InvariantCulture),
        };
        Deals.Add(deal);
        if (Save()) return deal;
        Deals.Remove(deal);
        return null;
    }

    internal static async Task<bool> ConfirmInitialOffer(Deal deal)
    {
        var scope = Ctx.Scope;
        bool confirmed = await OfferPolicy.PollReply(async () =>
        {
            if (scope != Ctx.Scope || !Deals.Contains(deal)) return false;
            await RestorePendingOffers(deal);
            return scope != Ctx.Scope ? false : deal.ActivityOfferId > 0 ? true : null;
        });
        if (!confirmed && scope == Ctx.Scope && Deals.Contains(deal) && deal.InitialSendPending)
            LogDeal(deal, "獲得オファー", "照合待ち", $"{deal.Club}への初回送信をFM移籍活動で確認中。");
        return confirmed;
    }

    internal static bool Pursuing(string playerName) => Deals.Any(d => d.Player == playerName && (d.Active || d.Status == "合意"));
    internal static bool Pursuing(long playerId) => playerId > 0 && Deals.Any(d =>
        (d.Active || d.Status == "合意") && long.TryParse(PlayerId(d.Session), out var id) && id == playerId);
    internal static bool HasOpenIn(string group, bool depthSigning, string side = null) => Deals.Any(deal =>
        Transfers.NormalizeOfferGroup(deal.Group) == group && deal.DepthSigning == depthSigning && SquadEval.SamePlace(deal.Side, side)
        && (deal.Active || deal.Status == "合意"));
    // A position with regulars wants cover only: a signing still out from when it wanted a starter fills that place too
    internal static bool PlaceTaken(string group, bool depthSigning, string side = null) => HasOpenIn(group, depthSigning, side)
        || depthSigning && HasOpenIn(group, false, side);
    // the first-team signings agreed, and those who have joined
    internal static IEnumerable<long> SigningIds() => Deals.Where(d => d.Status is "合意" or "成立" && !ContractRenewals.IsDevelopment(d.ApprovedPlayingTime))
        .Select(d => long.TryParse(PlayerId(d.Session), out var id) ? id : 0);
    // the players of the signings under way or agreed
    internal static IEnumerable<long> PursuedIds() => Deals.Where(d => d.Active || d.Status == "合意")
        .Select(d => long.TryParse(PlayerId(d.Session), out var id) ? id : 0);

    internal static bool AgreedIn(string group, bool depthSigning, string side = null) => Deals.Any(d => d.Group == group && d.DepthSigning == depthSigning
        && SquadEval.SamePlace(d.Side, side) && d.Status == "合意");
    static bool AgreedFor(Deal deal) => !deal.ByManager && AgreedIn(deal.Group, deal.DepthSigning, deal.Side);
    static bool SameSlot(Deal deal, Deal other) => deal.Group == other.Group && deal.DepthSigning == other.DepthSigning
        && SquadEval.SamePlace(deal.Side, other.Side);
    static string PlaceOf(Deal deal) => SquadEval.PlaceName(deal.Group, deal.Side);

    // A demand up to this far over the DoF's limit is countered; further off, the bid is withdrawn.
    // Rounds by the DoF's negotiating: the better he is, the longer he holds out.
    // from the DoF: 交渉 sets how far over the limit he still counters, 交渉 + 意志の強さ how many times
    static double CounterReach => SdJudgement.Current.CounterReach;
    static int MaxCounters => SdJudgement.Current.Rounds;

    // The counter: the fee clause of the bid's session written down so the expected total meets the limit, then
    // 「オファー交渉」. Recorded on an unsent offer screen: the fee is the cash clause
    // (TransferOfferTransferBaseOptions entry 1131180905:1667330920) and its TransferOfferClauseCashValue takes a number
    // in pounds (the screen's −/＋ are events 0x34/0x33 on the clause).
    static double? CounterUpfront(double upfront, double guaranteed, double maximum, double excess, double discount)
    {
        if (!double.IsFinite(upfront) || !double.IsFinite(guaranteed) || !double.IsFinite(maximum)
            || !double.IsFinite(excess) || !double.IsFinite(discount)
            || upfront <= 0 || guaranteed < upfront || maximum <= 0 || excess < 0 || discount < 0) return null;
        double target = Math.Min(upfront - excess, maximum - (guaranteed - upfront));
        if (target < 1) return null;
        target = Math.Max(1, Math.Floor(target - discount));
        return target < upfront ? target : null;
    }

    // the guaranteed total is read from FM's breakdown, whose instalments are shown rounded: compared within that rounding
    static bool CounterReadbackMatches(double target, double expectedTotal, double maximum, double? upfront, double? guaranteed)
        => upfront == target && guaranteed is double actual && actual <= maximum + OfferPolicy.DisplayRounding(maximum)
            && Math.Abs(actual - expectedTotal) <= OfferPolicy.DisplayRounding(expectedTotal);

    internal static (double Cash, double Installment)? CounterCashAndInstallment(double cash, double total, double maximum,
        double excess, double discount)
    {
        if (!new[] { cash, total, maximum, excess, discount }.All(double.IsFinite)
            || cash < 1 || total - cash < 1 || maximum <= 0 || excess < 0 || discount < 0) return null;
        double allowed = Math.Floor(Math.Min(maximum, total - excess) - discount);
        if (allowed < 2 || allowed >= total) return null;
        double upfront = Math.Max(1, Math.Floor(allowed * (cash / total)));
        double installment = allowed - upfront;
        return upfront <= cash && installment >= 1 && installment < total - cash ? (upfront, installment) : null;
    }

    // Amounts in the reply and the native FM draft are checked before changing the head payment.
    static async Task<string> CounterDemand(Deal d, double demand, double? gbpPerUnit = null, double? expectedFee = null,
        long? noticeId = null)
    {
        var scope = Ctx.Scope;
        var offer = await FindAcquisitionReplyOffer(d);
        if (scope != Ctx.Scope || offer == null || !CounterStartedFrom(offer.Status, offer.RequiresResponse))
            return "対案を作れない（送信前のFMオファー状態を特定できない）";
        var before = await OfferPolicy.GuaranteedFee(d.Session, buying: true);
        if (scope != Ctx.Scope || before.Reference == null || before.Upfront is not double current || before.Total is not double held)
            return "対案を作れない（頭金と分割込みの確定額を確認できない）";
        // The reply names the whole fee, conditional payments included: it is checked against the draft's own total, not
        // the guaranteed part (Hannibal, £15.75m against £10.34m guaranteed: no bid had ever been countered)
        double? whole = await Transfers.DraftTotalGbp(d.Session);
        if (expectedFee is double named && (named <= 0 || whole is not double shown || Math.Abs(shown - named) > named * 0.03))
            return $"対案を作れない（下書きの想定総額 {(whole is double w ? $"£{w:N0}" : "取得不可")} が相手の提示£{named:N0}と合わない）";
        double rate = gbpPerUnit ?? d.Rate;
        double cap = d.Limit * rate;
        double discount = d.Counters == 0 ? cap * SdJudgement.Current.AcquisitionOpeningDiscount : 0;
        double excess = Math.Max(0, (demand - d.Limit) * rate);
        double? target = CounterUpfront(current, held, cap, excess, discount);
        OfferPolicy.InstallmentClause installment = null;
        double installmentTarget = held - current;
        if (target == null && before.Installments && CounterCashAndInstallment(current, held, cap, excess, discount) is { } split)
        {
            installment = await OfferPolicy.ReadSingleInstallment(d.Session, before.Reference, held - current);
            if (installment != null) (target, installmentTarget) = (split.Cash, split.Installment);
        }
        // the cash part would not fit the money left: paid partly in instalments, never above the counter's total
        var money = await Finance.Read();
        if (!money.Known) return "対案を作れない（財政を読み取れない）";
        OfferClauses.Split spread = null;
        if ((target ?? current) > money.TransferBudget)
        {
            double wanted = Math.Floor(Math.Min(cap, held - excess) - discount);
            spread = OfferClauses.Plan(wanted, money.TransferBudget, AcquisitionBudget.SeasonRoom(money, d), SdJudgement.Current);
            if (spread == null) return $"対案を作れない（総額 £{wanted:N0} は分割でも今の予算と来季以降に収まらない）";
            (target, installment) = (spread.Upfront, null);
            installmentTarget = spread.Deferred;
        }
        if (target is not double targetCash)
            return "対案を作れない（頭金と分割払いを上限内に調整する下書きを確認できない）";

        async Task<bool> SameReply()
        {
            if (scope != Ctx.Scope) return false;
            var live = await FindAcquisitionReplyOffer(d);
            return scope == Ctx.Scope && live != null && live.Identity == offer.Identity
                && live.Status == offer.Status && live.RequiresResponse == offer.RequiresResponse;
        }
        async Task<string> RestoreDraft(string reason)
        {
            if (!await SameReply()) return $"対案を送れない（{reason}）。下書きはFMで確認";
            await Game.Rpc(new { op = "var", name = "cr", refText = d.Session }, new { op = "event", target = "@cr", id = "00000078" });
            return $"対案を送れない（{reason}）。下書きを戻した";
        }
        if (!await Ctx.MatchesLiveTeam() || !await SameReply()) return "対案を作れない（セーブか案件が変わった）";
        string cashRef = before.Reference;
        async Task EditCash(string reference, double amount)
            => await Game.Rpc(new { op = "var", name = "cc", refText = reference },
                new { op = "set", path = "@cc.TransferOfferClauseCashValue", value = amount }, new { op = "wait", ms = 400 });
        if (spread != null)
        {
            if (await OfferClauses.Apply(d.Session, spread) == null) return await RestoreDraft("分割払いの下書きを書いて読み戻せない");
        }
        else
        {
            if (installment != null)
            {
                var liveInstallment = await OfferPolicy.ReadSingleInstallment(d.Session, cashRef, installment.Amount);
                if (liveInstallment != installment || !await SameReply()) return "対案を作れない（分割払いの下書きが変わった）";
                await EditCash(installment.Reference, installmentTarget);
                if (!await SameReply()) return "対案を送れない（FMの返答状況が変わった）。下書きはFMで確認";
            }
            if (targetCash != current) await EditCash(cashRef, targetCash);
        }
        // the breakdown shows the instalments rounded: the edited instalment is checked by its clause's exact amount
        async Task<bool> InstallmentHeld()
            => installment == null
                || (await OfferPolicy.ReadSingleInstallment(d.Session, cashRef, installmentTarget))?.Amount == installmentTarget;
        var after = await OfferPolicy.GuaranteedFee(d.Session, buying: true);
        if (after.Reference != cashRef || (spread == null
                ? !CounterReadbackMatches(targetCash, installmentTarget + targetCash, cap, after.Upfront, after.Total)
                    || !await InstallmentHeld()
                : after.Total is not double spreadTotal || spreadTotal > cap * 1.005))
            return await RestoreDraft("変更後の頭金と分割込みの確定額を確認できない");
        // the whole fee after the change, conditional payments included, is what the limit is set against
        var addOns = new List<string>();
        if (expectedFee != null)
        {
            double? changedWhole = await Transfers.DraftTotalGbp(d.Session);
            if (spread == null && changedWhole is double observed && double.IsFinite(observed) && observed > cap * 1.01
                && after.Upfront is double confirmedCash
                && OfferClauses.Round(confirmedCash - (observed - cap)) is double adjustedCash
                && adjustedCash > 0 && adjustedCash < confirmedCash && await SameReply())
            {
                await EditCash(cashRef, adjustedCash);
                after = await OfferPolicy.GuaranteedFee(d.Session, buying: true);
                if (after.Reference != cashRef
                    || !CounterReadbackMatches(adjustedCash, installmentTarget + adjustedCash, cap, after.Upfront, after.Total)
                    || !await InstallmentHeld())
                    return await RestoreDraft("追加調整後の頭金と分割込みの確定額を確認できない");
                targetCash = adjustedCash;
                changedWhole = await Transfers.DraftTotalGbp(d.Session);
            }
            if (changedWhole is not double verifiedTotal || !double.IsFinite(verifiedTotal) || verifiedTotal > cap * 1.01)
                return await RestoreDraft(changedWhole is double actual
                    ? $"変更後の想定総額 £{actual:N0} が上限 £{cap:N0} を超える"
                    : "変更後の想定総額を読み直せない");
            if (whole is double requested && verifiedTotal < requested && verifiedTotal <= cap && await SameReply())
            {
                double bonus;
                (addOns, bonus) = await OfferClauses.AcquisitionAddOns(d.Session, verifiedTotal, cap - verifiedTotal);
                if (addOns == null) return await RestoreDraft("追加条項が確認できない");
                if (addOns.Count > 0)
                {
                    var withAddOns = await OfferPolicy.GuaranteedFee(d.Session, buying: true);
                    if (withAddOns != after || await Transfers.DraftTotalGbp(d.Session) is not double total
                        || !double.IsFinite(total) || total < verifiedTotal + bonus || total > cap)
                        return await RestoreDraft("追加条項込みの想定総額か確定額を照合できない");
                }
            }
        }

        if (installment != null
            && await OfferPolicy.ReadSingleInstallment(d.Session, cashRef, installmentTarget) != installment with { Amount = installmentTarget })
            return await RestoreDraft("変更後の分割条項を確認できない");
        var (buttons, _) = await Transfers.SessionButtons(d.Session);
        // a talk opened from the club's message sends with 「オファー」; 「オファー交渉」 is the live talk's button
        string send = buttons.Contains("オファー交渉") ? "オファー交渉" : "オファー";
        int k = buttons.IndexOf(send);
        if (k < 0 || buttons.LastIndexOf(send) != k)
            return await RestoreDraft($"ボタン {string.Join("／", buttons)}");
        if (!await SameReply()) return "対案を送れない（FMの返答状況が変わった）。下書きはFMで確認";
        bool dispatched = false;
        string terms = spread != null ? $"{spread}に組み替え"
            : installment == null ? $"頭金を£{current:N0}から£{targetCash:N0}に変更"
            : $"頭金£{targetCash:N0}と分割£{installmentTarget:N0}に変更";
        if (addOns.Count > 0) terms += "、追加条項 " + string.Join("、", addOns);
        string cause = demand > d.Limit ? $"相手の要求 想定総額{Fmt(demand)}が上限{Fmt(d.Limit)}を超えるため" : "相手の条件の頭金が移籍予算の残りを超えるため";
        string reason = $"{cause}、{terms}して対案（{d.Counters + 1}/{MaxCounters}回目）";
        bool confirmed = await SubmitAcquisitionReply(d, offer, "対案", reason, async () =>
        {
            dispatched = true;
            await Transfers.Press(d.Session, k);
        }, counter: new(demand, noticeId, offer.Status, offer.RequiresResponse));
        if (!dispatched) return await RestoreDraft("送信記録ができない");
        if (spread != null)
        {
            d.UpfrontLimit = spread.Upfront / rate;
            d.DeferredPerSeason = spread.PerSeason;
            Save();
        }
        return confirmed ? $"{reason}。FMで送信確認" : d.PendingReply != null ? $"{reason}。FMで照合待ち" : $"{reason}。FMで別の結果を確認";
    }

    static async Task<bool> PressLabel(string session, string label)
    {
        var (buttons, _) = await Transfers.SessionButtons(session);
        int k = buttons.IndexOf(label);
        return k >= 0 && k == buttons.LastIndexOf(label) && await Transfers.Press(session, k);
    }

    internal static async Task<bool> ClearForStarterLoan(string group, string side)
    {
        bool Here(Deal row) => row.Group == group && SquadEval.SamePlace(row.Side, side);
        if (AgreedIn(group, false, side) || AgreedIn(group, true, side)) return false;
        foreach (var deal in Deals.Where(row => Here(row) && row.Active).ToList())
        {
            var offer = await FindAcquisitionReplyOffer(deal);
            if (offer?.RequiresResponse != false || offer.Status != "オファー提示"
                || !DateTime.TryParseExact(deal.Opened, "yyyy/M/d", CultureInfo.InvariantCulture, DateTimeStyles.None, out var opened)
                || Ctx.CurrentGameDay <= opened || SdJudgement.Current.AvoidLoans || !Deadline.SwitchDue(group, side) || deal.PendingReply != null || deal.InitialSendPending
                || !await Withdraw(deal, "撤回", "先発補強の切替日。条件を確認した期限付移籍へ切替")) return false;
        }
        return !Deals.Any(row => Here(row) && (row.Active || row.Status == "合意"));
    }

    static async Task<bool> Withdraw(Deal deal, string status, string reason)
    {
        if (deal.PendingReply != null) return false;
        var offer = await FindAcquisitionReplyOffer(deal);
        if (offer == null)
        {
            ReportHold(deal, "撤回前にオファーID・選手・買い手・売り手が一致するFMの行を確認できない");
            return false;
        }
        var (buttons, _) = await Transfers.SessionButtons(deal.Session);
        int withdraw = buttons.IndexOf("オファーを撤回");
        if (withdraw >= 0 && withdraw != buttons.LastIndexOf("オファーを撤回")) return false;
        return await SubmitAcquisitionReply(deal, offer, status, reason, async () =>
        {
            if (withdraw >= 0)
            {
                if (await Transfers.Press(deal.Session, withdraw)) await PressLabel(deal.Session, "会話を終了");
                return;
            }
            // The edit session can be closed while the bid waits for the club. The matched activity row has its own action.
            await Game.Rpc(new { op = "var", name = "wd", refText = OfferPolicy.RefBody(offer.Reference) },
                new { op = "event", id = "3769516A", target = "@wd" });
        });
    }

    static void Close(Deal d, string status, string note)
    {
        d.Status = status; d.Note = note;
        if (StartsRetryWait(status, note))
            d.Closed = Ctx.CurrentGameDay?.ToString("yyyy/M/d", CultureInfo.InvariantCulture);
        Log.Add($"交渉：{d.Player}（{d.Club}）→ {status}：{note}");
        LogDeal(d, "獲得オファー", status, note);
    }

    static void LogDeal(Deal deal, string kind, string result, string reason)
        => NegotiationLog.Record($"{kind}:{PlayerId(deal.Session)}:{deal.Club}:{deal.Opened}",
            deal.Player, kind, result, reason);

    // the largest amount named in a text (「€2,950万を求めています」「最終的に€42,500,000まで」 → 42,500,000)
    internal static double? MaxMoney(string text)
    {
        double? best = null;
        foreach (Match m in Regex.Matches(text ?? "", @"[€£$¥]\s*([\d,\.]+)\s*(億|万|千)?"))
            if (double.TryParse(m.Groups[1].Value.Replace(",", ""), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var v))
            {
                v = m.Groups[2].Value switch { "億" => v * 1e8, "万" => v * 1e4, "千" => v * 1e3, _ => v };
                if (best == null || v > best) best = v;
            }
        return best;
    }

    internal static string PlayerId(string session) => Regex.Match(session ?? "", @"1348825715:(\d+)") is { Success: true } m ? m.Groups[1].Value : null;

    // A bid that waits for the manager or for data: say why once (again only when the reason changes).
    static void ReportHold(Deal d, string reason)
    {
        if (reason == d.LastHoldReport) return;
        d.LastHoldReport = reason;
        Log.Add($"交渉：{d.Player}（{d.Club}）：{reason}");
        LogDeal(d, "獲得オファー", "保留", reason);
    }

    // A reply can arrive without the game day changing: answer it from the messages (spec 2.1).
    internal static async Task CheckReplies()
    {
        await ReconcilePendingAcquisitionReplies();
        await AdoptManagerBids();
        if (!Transfers.AcquisitionEnabled || !Deals.Any(deal => deal.Active && deal.PendingReply == null)) return;
        var inbox = await Inbox.Recent();
        foreach (var deal in Deals.Where(row => row.Active).ToList())
            if (await AnswerByMessage(deal, inbox)) inbox = await Inbox.List();
    }

    // After the clubs agree, FM may ask to open the talks with the player (card 82, 「契約交渉を開始」) and stops the game
    // until it is answered (seen on Urbig). The SD opens them itself; the contract is then made by
    // AdvancePlayerContracts like any other. Only for the agreed bid of its group that goes first.
    static bool IsAgreementFor(Inbox.Item item, Deal deal)
    {
        var expected = TransferOfferIdentity.FromSession(deal.Session);
        return expected.Matches(new(
            item.OfferPlayerRef > 0 ? item.OfferPlayerRef :
                !string.IsNullOrWhiteSpace(deal.Player) && item.Body?.Contains(deal.Player, StringComparison.Ordinal) == true
                    ? expected.PlayerId : 0,
            item.OfferClubRef > 0 && item.OfferSellerRef > 0 ? item.OfferClubRef : expected.BuyerId,
            item.OfferSellerRef > 0 ? item.OfferSellerRef : expected.SellerId));
    }

    // true: the ledger changed (an agreement taken over or ended), so the tracked offers are to be read again
    internal static async Task<bool> StartAgreedContractTalks()
    {
        if (Game.ReadOnly || !Transfers.AcquisitionEnabled) return false;
        bool changed = false;
        // with nothing agreed or out, the listing the other checks made is recent enough
        var inbox = await Inbox.Recent(Deals.Any(d => d.Active || d.Status == "合意") ? 10 : 30);
        if (await AnswerLoanBacks(inbox)) inbox = await Inbox.List();
        // FM waits on every card 82 and 60 (a required task that stops the game). An agreement the app did not start is
        // taken over by the SD (Adopt); a second agreement in a position already agreed is ended with 「交渉を打ち切る」.
        foreach (var item in inbox.Where(IsAgreementNotice).ToList())
        {
            var matchingDeals = Deals.Where(d => (d.Status is "合意" or "提示中") && IsAgreementFor(item, d)).Take(2).ToList();
            if (matchingDeals.Count > 1) continue;
            var deal = matchingDeals.SingleOrDefault();
            if (deal == null)
            {
                if (await LoanBids.HandleLoanAgreement(item)) continue;
                if (RegistrationSlots.DeadlineSigningBlock(item.OfferPlayerRef) != null) continue;
                if (!await Adopt(item)) continue;
                changed = true;
                inbox = await Inbox.List();
            }
            else if (deal.Status == "合意" && LeadingInGroup(deal) is Deal leader && item.Buttons.Contains(EndTalks))
            {
                string done = await Inbox.Respond(item.Id, EndTalks, other => other.Id == item.Id);
                Close(deal, "撤回", $"{PlaceOf(deal)}は{leader.Player}で先に合意したため、選手との交渉を打ち切る（{done}）");
                Save();
                changed = true;
                inbox = await Inbox.List();
            }
            // given back after the talks had gone elsewhere: the SD starts them again from the beginning
            else if (deal.Status == "合意" && item.Card == 60 && deal.ContractOfferState != null)
            {
                deal.ContractOfferState = null;
                deal.AcquisitionPromiseProposed = deal.AcquisitionPromiseEndAttempted = false;
                Save();
            }
        }
        var agreed = Deals.Where(d => d.Status == "合意" && d.ContractOfferState == null && LeadingInGroup(d) == null).ToList();
        // The seller can hold an agreed transfer until its own replacement signs (「移籍が延期に」, Hannibal / Burnley),
        // and FM stops the game until it is answered. Waiting keeps the deal and sends nothing new; FM cancels
        // the offer when the replacement does not come in time.
        static bool IsSellerHold(Inbox.Item item) => item.CanRespond && !item.Responded
            && item.Title?.Contains("移籍が延期", StringComparison.Ordinal) == true
            && item.Buttons.Count(label => label == "延期を承諾") == 1;
        foreach (var item in inbox.Where(IsSellerHold).ToList())
        {
            var held = Deals.Where(d => d.Status == "合意" && !string.IsNullOrWhiteSpace(d.Player) && !string.IsNullOrWhiteSpace(d.Club)
                && item.Body?.Contains(d.Player, StringComparison.Ordinal) == true
                && item.Body.Contains(d.Club, StringComparison.Ordinal)).Take(2).ToList();
            if (held.Count != 1) continue;
            string reason = item.Body.Trim().Split('\n')[0].Trim();
            string done = await Inbox.Respond(item.Id, "延期を承諾", IsSellerHold);
            held[0].SellerHold = reason;
            Save();
            Log.Add($"獲得契約：{held[0].Player}：「{item.Title}」→ 延期を承諾して合意を保つ（{done}）。{reason}");
            inbox = await Inbox.List();
        }
        foreach (var d in agreed)
        {
            bool Matches(Inbox.Item item) => IsAgreementNotice(item)
                && IsAgreementFor(item, d)
                && Deals.Count(deal => (deal.Status is "合意" or "提示中") && IsAgreementFor(item, deal)) == 1
                && !string.IsNullOrWhiteSpace(d.Club) && item.Body?.Contains(d.Club, StringComparison.Ordinal) == true;
            var found = inbox.Where(Matches).ToList();
            if (found.Count != 1)
            {
                if (found.Count > 1) ReportHold(d, "契約交渉の開始通知を1件に特定できない。FMで確認");
                continue;
            }
            if (await BeforeAcquisition(d) is string blocked) { ReportHold(d, blocked); continue; }
            string result = await Inbox.Respond(found[0].Id, StartTalks, Matches);
            Log.Add($"獲得契約：{d.Player}：契約交渉を開始（{result}）");
            changed = true;
            inbox = await Inbox.List();
        }
        return changed;
    }

    // The selling club's reply to our bid (card 87). Its button names the selling club apart from the buying one, which
    // is our own club (OfferSellerRef / OfferClubRef). Without the refs, the title's club name decides.
    internal static bool IsReplyToBid(Inbox.Item item, long playerId, long sellerId, long ownClubId, string player, string club)
    {
        if (item.Kind != 40 || item.Card != 87 || !item.CanRespond || item.Responded
            || item.Buttons.Count(label => label == "承諾") != 1 || item.Buttons.Count(label => label == "撤回") != 1
            || sellerId <= 0 || ownClubId <= 0) return false;
        long noticePlayer = item.OfferPlayerRef > 0 ? item.OfferPlayerRef
            : !string.IsNullOrWhiteSpace(player) && item.Body?.Contains(player, StringComparison.Ordinal) == true ? playerId : 0;
        // Card 87 can put the seller in the club slot when the dedicated seller slot is absent.
        long noticeSeller = item.OfferSellerRef > 0 ? item.OfferSellerRef : item.OfferClubRef;
        long noticeBuyer = item.OfferSellerRef > 0 && item.OfferClubRef > 0 ? item.OfferClubRef : ownClubId;
        if (noticeSeller <= 0 && !string.IsNullOrWhiteSpace(club)
            && item.Title?.StartsWith(club + "、", StringComparison.Ordinal) == true) noticeSeller = sellerId;
        return new TransferOfferIdentity(playerId, ownClubId, sellerId).Matches(new(noticePlayer, noticeBuyer, noticeSeller));
    }

    static bool MatchesDeal(Inbox.Item item, Deal deal)
    {
        var key = TransferOfferIdentity.FromSession(deal.Session);
        return IsReplyToBid(item, key.PlayerId, key.SellerId, key.BuyerId, deal.Player, deal.Club);
    }

    internal static bool OwnedReply(Inbox.Item item) => !Game.ReadOnly && Settings.Current.autoOffer
        && Settings.Current.finalDecision != "delegate" && !LedgerAhead && item.Card == 87
        && Deals.Where(deal => deal.Active && MatchesDeal(item, deal)).Take(2).ToList() is { Count: 1 } matched
        && matched[0].ActivityOfferId > 0;

    // A confirmed price beyond even the counter range rules out signing regardless of a changing priority.
    internal static bool BeyondCounter(double draft, double? notice, double limit, double reach)
        => double.IsFinite(draft) && notice is double stated && double.IsFinite(stated)
            && double.IsFinite(limit) && limit > 0 && reach >= 1 && Math.Abs(draft - stated) <= draft * 0.03
            && Math.Min(draft, stated) > limit * reach;

    // The club's answer to an offer sent with 「オファー」 comes as a message (buttons 撤回 / 承諾, the total in its text).
    static async Task<bool> AnswerByMessage(Deal d, List<Inbox.Item> inbox)
    {
        if (Game.ReadOnly || d.PendingReply != null) return false;
        var identity = TransferOfferIdentity.FromSession(d.Session);
        long playerId = identity.PlayerId;
        bool MatchesReply(Inbox.Item item) => MatchesDeal(item, d)
            && Deals.Count(deal => deal.Active && MatchesDeal(item, deal)) == 1;
        var matches = inbox.Where(MatchesReply).ToList();
        if (matches.Count != 1)
        {
            // a reply about this player that does not match stops the game unanswered: say so
            if (matches.Count > 1 || inbox.Any(item => item.Card == 87 && item.CanRespond && !item.Responded && item.OfferPlayerRef == playerId))
                ReportHold(d, $"相手の返事を1件に特定できないため返答していない（一致{matches.Count}件）。FMで確認");
            return false;
        }
        var it = matches[0];
        if (d.CounteredNotice == it.Id) return false;
        var scope = Ctx.Scope;
        var identified = await FindAcquisitionReplyOffer(d);
        if (scope != Ctx.Scope || identified == null || !CounterStartedFrom(identified.Status, identified.RequiresResponse) || !await Inbox.OpenReplyTalk(it, d.Session))
        { ReportHold(d, "相手の返答に対応するFMオファーを開けない。再照合待ち"); return false; }
        double? feeGbp = await Transfers.DraftTotalGbp(d.Session);
        var stated = ReplyDemandGbp(it.Body);
        if (scope != Ctx.Scope || feeGbp is not > 0
            || stated is double announced && Math.Abs(announced - feeGbp.Value) > feeGbp.Value * 0.03)
        { ReportHold(d, $"FMの返答総額を再照合。交渉画面£{feeGbp:N0}、通知£{stated:N0}"); return false; }
        double cap = d.Limit * d.Rate;
        bool outside = TransferFeeHold(d, TransferCurrency.DisplayRate) == null
            && BeyondCounter(feeGbp.Value, stated, cap, CounterReach);
        if (!outside && await BeforeAcquisition(d) is string blocked) { ReportHold(d, blocked); return false; }
        double? total = feeGbp / d.Rate;
        var money = await Finance.Read();
        // a withdrawal cannot be taken back: without the figures or a limit, send nothing
        if (!money.Known || d.Limit <= 0 || !double.IsFinite(cap) || cap <= 0)
        {
            ReportHold(d, !money.Known ? "財政を読み取れないため返答を保留" : "上限を決められないため返答を保留");
            return false;
        }
        // the budget is in pounds, and so is the total read with the reply's own currency
        bool overBudget = feeGbp.Value > money.TransferBudget;
        bool canSpend = AcquisitionBudget.CanSpend(money);
        // terms we may answer with a counter (or read the instalments of): the talk behind the message is opened first.
        // Closed, it gave no send button, and its draft still held our own offer (Lammens, 1-year test)
        if (scope != Ctx.Scope) return false;
        double seasonRoom = AcquisitionBudget.SeasonRoom(money, d), perSeason = 0;
        if (overBudget)
        {
            // terms already in instalments: only the cash part has to fit the money left, if later seasons can carry the rest
            var paid = await OfferPolicy.GuaranteedFee(d.Session, buying: true);
            if (paid.Installments && paid.Upfront is double now && paid.Total is double all
                && Math.Abs(all - feeGbp.Value) <= feeGbp.Value * 0.03 && now <= money.TransferBudget
                && (all - now) / SdJudgement.Current.InstallmentCount <= seasonRoom)
                (overBudget, perSeason) = (false, (all - now) / SdJudgement.Current.InstallmentCount);
        }
        bool ok = total.Value <= d.Limit && !overBudget && canSpend && !AgreedFor(d);
        // this reply already has the DoF's counter and is still listed: wait for the club, never withdraw on it
        if (d.CounteredNotice == it.Id) return false;
        // not far over the limit: the fee written down so the total meets the limit, and sent back, as on a demand in
        // the talk (the replies by message could only be taken or withdrawn: Charles at 1.23× was withdrawn)
        double gbpPerUnit = feeGbp.Value / total.Value;
        bool canSplit = OfferClauses.Plan(Math.Min(feeGbp.Value, d.Limit * gbpPerUnit), money.TransferBudget, seasonRoom, SdJudgement.Current) != null;
        if (!outside && !ok && canSpend && !AgreedFor(d)
            && total.Value <= d.Limit * CounterReach && d.Counters < MaxCounters
            && (total.Value > d.Limit && d.Limit * gbpPerUnit <= money.TransferBudget
                || (overBudget || total.Value > d.Limit) && canSplit))
        {
            var counter = await CounterDemand(d, total.Value, gbpPerUnit, feeGbp, it.Id);
            Log.Add($"交渉：{d.Player}（{d.Club}）→ {counter}");
            if (!counter.StartsWith("対案を作れない") && !counter.StartsWith("対案を送れない"))
                return true;
            // inside the DoF's reach but the counter could not be made: nothing is sent (a withdrawal cannot be taken
            // back, and our own fault lost four keepers); it is reported for the manager
            ReportHold(d, $"対案の範囲内だが送れないため返答を保留。{counter}");
            return false;
        }
        if (!ok && canSpend && !AgreedFor(d)
            && (stated is not > 0 || stated <= d.Limit * d.Rate && total > d.Limit
                || stated <= money.TransferBudget && overBudget))
        { ReportHold(d, "撤回前に相手の要求総額と予算判定を再照合中"); return false; }
        var offer = await FindAcquisitionReplyOffer(d);
        if (scope != Ctx.Scope || !Transfers.AcquisitionEnabled || offer == null || offer.Id != identified.Id
            || !CounterStartedFrom(offer.Status, offer.RequiresResponse))
        {
            ReportHold(d, "返答前にオファーID・選手・買い手・売り手が一致するFMの行を確認できない");
            return false;
        }
        if (outside && (ok || !BeyondCounter(feeGbp.Value, stated, d.Limit * d.Rate, CounterReach))) return false;
        string reason = ok ? $"相手の条件 総額{Fmt(total)}（上限{Fmt(d.Limit)}）を承諾"
            : AgreedFor(d) ? $"{PlaceOf(d)}は他の選手で合意済み" : !canSpend ? "財政：" + string.Join("、", money.Warnings)
            : overBudget ? $"移籍予算を超える（相手の条件 総額{Fmt(total)}）"
            : $"相手の条件 総額{Fmt(total)}が上限{Fmt(d.Limit)}を超える";
        if (ok && perSeason > 0) d.DeferredPerSeason = perSeason;
        bool confirmed = await SubmitAcquisitionReply(d, offer, ok ? "合意" : "決裂", reason,
            async () => Log.Add($"交渉：{d.Player}への返答：{await Inbox.Respond(it.Id, ok ? "承諾" : "撤回", MatchesReply)}"),
            ok ? feeGbp : null);
        return confirmed || d.PendingReply != null;
    }

    internal const string JoinsLater = "加入";

    internal static async Task<HashSet<long>> ActiveOutgoingPlayers(IEnumerable<long> players)
        => (await ReadActiveOutgoing(players))?.Keys.ToHashSet();

    // the same for a round over many players. One reading FM leaves unanswered is read once more, and a player whose own
    // offers stay unreadable is left out alone (counted as having one); null = the whole list stays unread
    internal static async Task<HashSet<long>> PlayersWithOffers(IEnumerable<long> players)
    {
        var ids = players.ToHashSet();
        var unread = new HashSet<long>();
        var active = await ReadActiveOutgoing(ids, unread);
        if (active == null || unread.Count > 0)
        {
            await Task.Delay(1500);
            unread.Clear();
            active = await ReadActiveOutgoing(ids, unread);
        }
        if (active == null) return null;
        if (unread.Count > 0) Log.Add($"FMの移籍活動：{unread.Count}人のオファーを読めない。その選手だけ見送り、次の日付でやり直す。");
        return active.Keys.Concat(unread).ToHashSet();
    }

    internal static Task<Dictionary<long, OfferPolicy.ActivityOffer>> ActiveOutgoingOffers(IEnumerable<long> players)
        => ReadActiveOutgoing(players);

    // an offer of ours by its number: it stays readable after leaving the activity list (an accepted loan for the next
    // window reads 「1/1/2029加入」)
    internal static async Task<OfferPolicy.ActivityOffer> ReadOwnOffer(long playerId, long offerId)
    {
        if (playerId <= 0 || offerId <= 0) return null;
        var (identity, _) = await Game.Rpc(new { op = "read", timeout = 3, paths = new[] { "human", "human.Club" } });
        if (identity.FirstOrDefault() is not Dictionary<string, object> data
            || data.GetValueOrDefault("human") is not string human || data.GetValueOrDefault("human.Club") is not string club)
            return null;
        long manager = Planner.Id(human), buyer = Planner.Id(club);
        var context = Regex.Match(human, @"1198877028:(\d+)");
        if (!context.Success || manager <= 0 || buyer <= 0) return null;
        string reference = $"825307168:134,1198877028:{context.Groups[1].Value},1348620377:{manager},1348825715:{playerId},1668052322:{buyer},1768842360:{offerId}";
        var offer = await OfferPolicy.ReadActivityOffer($"TransferActivityTransferOfferReference[{reference}]");
        return offer != null && offer.PlayerId == playerId && offer.BuyerId == buyer ? offer : null;
    }

    static async Task<Dictionary<long, OfferPolicy.ActivityOffer>> ReadActiveOutgoing(IEnumerable<long> players,
        ISet<long> unread = null)
    {
        var ids = players.Where(id => id > 0).ToHashSet();
        var active = new Dictionary<long, OfferPolicy.ActivityOffer>();
        if (ids.Count == 0) return active;
        var activity = await OfferPolicy.ReadActivityIndex();
        if (activity == null) return null;
        long ourClub = Planner.Id(activity.Club);
        foreach (var player in activity.Players.Where(player => ids.Contains(player.Id)))
        {
            var references = await OfferPolicy.ReadActivityOfferReferences(activity, player);
            if (references == null)
            {
                if (unread == null) return null;
                unread.Add(player.Id);
                continue;
            }
            foreach (var reference in references)
            {
                var offer = await OfferPolicy.ReadActivityOffer(reference);
                if (offer == null)
                {
                    if (unread == null) return null;
                    unread.Add(player.Id);
                    continue;
                }
                if (offer.BuyerId != ourClub) continue;
                if (offer.Status is "拒否" or "契約拒否" or "撤回" or "取消" or "成立") continue;
                if (offer.Status is not ("オファー提示" or "契約" or "交渉中" or "交渉済" or "交渉済み" or "労働許可" or "承認")
                        && offer.Status?.EndsWith(JoinsLater, StringComparison.Ordinal) != true // agreed, joins later
                    || active.TryGetValue(player.Id, out var existing) && existing.Identity != offer.Identity)
                {
                    if (unread == null) return null;
                    unread.Add(player.Id);
                    continue;
                }
                active[player.Id] = offer;
            }
        }
        return active;
    }

    static async Task RestorePendingOffers(Deal only = null)
    {
        var scope = Ctx.Scope;
        if (Game.ReadOnly || scope.Save == null || LedgerAhead) return;
        var unconfirmed = Deals.Where(deal => (only == null || only == deal) && (deal.Active && deal.ActivityOfferId == null
            || deal.Status == "終了" && deal.Note == "交渉が閉じた（ゲーム側で終わった）"))
            .Select(deal => (Deal: deal, Id: long.TryParse(PlayerId(deal.Session), out var id) ? id : 0)).ToList();
        var active = await ReadActiveOutgoing(unconfirmed.Select(row => row.Id));
        if (active == null || active.Count == 0 || scope != Ctx.Scope) return;
        long contextId = OfferPolicy.TransferActivityId(scope.Session, "1198877028");
        bool changed = false;
        foreach (var (deal, id) in unconfirmed)
        {
            var expected = TransferOfferIdentity.FromSession(deal.Session, deal.ActivityOfferId);
            if (active.TryGetValue(id, out var offer) && expected.BuyerId > 0 && expected.SellerId > 0
                && expected.Matches(offer.Identity) && contextId > 0
                && OfferPolicy.TransferActivityId(offer.Reference, "1198877028") == contextId
                && MatchesAcquisitionClub(deal.Session, expected, offer.BuyerId, OfferPolicy.TransferActivityId(offer.Reference, "1348620377"))
                && unconfirmed.Count(row => row.Id == id && TransferOfferIdentity.FromSession(row.Deal.Session,
                    row.Deal.ActivityOfferId).Matches(offer.Identity)) == 1
                && !Deals.Any(other => other != deal && (other.Active || other.Status == "合意")
                    && other.ActivityOfferId == offer.Id))
            {
                deal.ActivityOfferId ??= offer.Id;
                deal.Session = Regex.Replace(deal.Session, @"1198877028:\d+", FormattableString.Invariant($"1198877028:{contextId}"));
                if (deal.InitialSendPending)
                {
                    deal.InitialSendPending = false;
                    LogDeal(deal, "獲得オファー", "提示中",
                        $"{deal.Club}への初回送信をFM移籍活動で確認（#{offer.Id}）。移籍金の上限 {Fmt(deal.Limit)}。");
                }
                if (!deal.Active) Close(deal, "提示中", "FMの移籍活動で提示中を確認");
                changed = true;
            }
        }
        if (changed) Save();
    }

    // A dropped or old bid can disappear along with its player's row. Check both views before releasing its budget.
    static async Task CloseMissingOffers(List<Deal> deals, IReadOnlyDictionary<Deal, Offers.Offer> dropped = null)
    {
        var scope = Ctx.Scope;
        deals = deals.Where(deal => deal.PendingReply == null).ToList();
        if (deals.Count == 0) return;
        var shown = (await ReadTrackedOffers(deals)).Select(row => row.Deal).ToHashSet();
        var activity = await OfferPolicy.ReadActivityIndex() ?? (dropped?.Count > 0 ? await OfferPolicy.ReadActivityIndex(outgoing: true) : null);
        if (activity == null) return;
        long buyer = Planner.Id(activity.Club);
        foreach (var deal in deals)
        {
            var expected = TransferOfferIdentity.FromSession(deal.Session, deal.ActivityOfferId);
            var record = dropped?.GetValueOrDefault(deal);
            if (shown.Contains(deal) || expected is not { OfferId: > 0, PlayerId: > 0, SellerId: > 0 }
                || !MatchesAcquisitionClub(deal.Session, expected, buyer, activity.ManagerId)) continue;
            if (!await GoneFromActivity(activity, expected, record)) continue;
            await Task.Delay(750);
            if (record == null && !await OfferPolicy.OfferAbsentFromActivity(expected.PlayerId, expected.OfferId, activity.ContextId, activity.ManagerId,
                allowMissingPlayer: true)) continue;
            if (scope != Ctx.Scope) return;
            // FM can hide the club offer while the player's contract is being processed, including on deadline day.
            if (deal.Status == "合意" && record == null && scope.Day is DateTime day)
            {
                if (deal.ContractMissingSince is not DateTime since || since > day)
                {
                    deal.ContractMissingSince = day;
                    ReportHold(deal, "移籍活動から一時的に消えたため、選手契約と移籍予算の確保を維持して再照合");
                    continue;
                }
                if ((day - since).TotalDays < 2) continue;
            }
            Close(deal, "終了", $"{MissingOfferPrefix}{expected.OfferId}）が無いことを再確認。次の候補へ進む");
        }
    }

    static async Task<List<(Deal Deal, string Status, string ContextId, string Reference)>> ReadTrackedOffers(IEnumerable<Deal> deals)
    {
        var matches = new List<(Deal, string, string, string)>();
        var tracked = deals.Where(deal => deal.ActivityOfferId > 0).ToList();
        if (tracked.Count == 0) return matches;
        var (identity, _) = await Game.Rpc(new { op = "read", timeout = 3, paths = new[] { "human", "human.Club" } });
        if (identity.FirstOrDefault() is not Dictionary<string, object> data
            || data.GetValueOrDefault("human") is not string human || data.GetValueOrDefault("human.Club") is not string club)
            return matches;
        long manager = Planner.Id(human), buyer = Planner.Id(club);
        var context = Regex.Match(human, @"1198877028:(\d+)");
        if (!context.Success || manager <= 0 || buyer <= 0) return matches;
        foreach (var deal in tracked)
        {
            var expected = TransferOfferIdentity.FromSession(deal.Session, deal.ActivityOfferId);
            if (expected is not { PlayerId: > 0, SellerId: > 0 } || !MatchesAcquisitionClub(deal.Session, expected, buyer, manager)) continue;
            string reference = $"825307168:134,1198877028:{context.Groups[1].Value},1348620377:{manager},1348825715:{expected.PlayerId},1668052322:{buyer},1768842360:{expected.OfferId}";
            var offer = await OfferPolicy.ReadActivityOffer($"TransferActivityTransferOfferReference[{reference}]");
            if (offer == null || !expected.Matches(offer.Identity) || string.IsNullOrWhiteSpace(offer.Status)) continue;
            matches.Add((deal, offer.Status, context.Groups[1].Value, reference));
        }
        return matches;
    }

    static DateTime? FutureLedgerDate(string value, DateTime? asOf)
        => asOf is DateTime day && DateTime.TryParseExact(value, "yyyy/M/d", CultureInfo.InvariantCulture,
            DateTimeStyles.None, out var date) && date > day.Date ? date : null;

    static DateTime? FutureLedgerDate(Deal deal, DateTime? asOf)
        => deal.PendingReply?.SentOn is DateTime sent && asOf is DateTime day && sent.Date > day.Date
            ? sent.Date : FutureLedgerDate(deal.Closed, asOf) ?? FutureLedgerDate(deal.Opened, asOf);

    internal static DateTime? LatestFutureLedgerDate(IEnumerable<Deal> deals, DateTime? asOf)
        => deals.Select(deal => FutureLedgerDate(deal, asOf)).Max();

    internal static bool LedgerAhead => Ctx.SaveKey != null
        && LatestFutureLedgerDate(Deals, Ctx.CurrentGameDay).HasValue;

    internal static async Task<List<string>> CompareTrackedOffers(bool currentOnly = false)
    {
        var day = Ctx.CurrentGameDay;
        var today = day?.ToString("yyyy/M/d", CultureInfo.InvariantCulture);
        var future = Deals.Select(deal => (Deal: deal, Date: FutureLedgerDate(deal, day)))
            .Where(item => item.Date.HasValue).ToDictionary(item => item.Deal, item => item.Date.Value);
        var tracked = currentOnly ? Deals.Where(deal => deal.Active || deal.Status == "合意"
            || today != null && deal.Closed == today || future.ContainsKey(deal)).ToList() : Deals.ToList();
        if (tracked.Count == 0) return new() { "  台帳に記録なし" };
        var matches = (await ReadTrackedOffers(tracked)).ToDictionary(row => row.Deal);
        var squadIds = new HashSet<long>();
        if (tracked.Any(deal => deal.Status == "成立" && !matches.ContainsKey(deal)))
            squadIds = await ContractRenewals.SquadIds() ?? new();
        var lines = new List<string>();
        if (future.Count > 0) lines.Add("  獲得の自動処理を保留：台帳にFMのゲーム内日付より後の記録あり");
        foreach (var deal in tracked)
        {
            var match = matches.GetValueOrDefault(deal);
            var fm = match.Status;
            var result = future.TryGetValue(deal, out var futureDate)
                ? $"台帳の日付 {futureDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)} はFMのゲーム内日付より後（照合保留）"
                : (deal.Status, fm) switch
            {
                ("提示中", "オファー提示" or "交渉中") or ("合意", "契約" or "労働許可" or "承認")
                    or ("決裂", "拒否" or "契約拒否") => "一致",
                ("終了" or "撤回", "取消") => "一致",
                ("決裂", "契約") when deal.AcquisitionPromiseEndAttempted => "予備交渉の終了を確認済み",
                ("提示中" or "合意", "取消") => "状態差あり",
                ("提示中", "契約" or "拒否" or "契約拒否") or ("合意", "拒否" or "契約拒否") => "状態差あり",
                ("成立", null) when long.TryParse(PlayerId(deal.Session), out long playerId) && squadIds.Contains(playerId)
                    => "FMの自チーム所属を確認",
                (_, null) when deal.InitialSendPending => "初回送信の結果を照合待ち",
                (_, null) when deal.ActivityOfferId is not > 0 => "FMオファーID未記録",
                (_, null) => "FMで未確認",
                _ => "FMの表示を確認",
            };
            var status = fm == null ? "" : $" ／ FM {fm}";
            if (deal.PendingReply is { } pending) status += $" ／ 返答 {pending.Status}の結果を照合待ち";
            var id = deal.ActivityOfferId is > 0 ? $"（#{deal.ActivityOfferId}）" : "";
            string contract = deal.Status == "合意"
                ? deal.ContractOfferState ?? (fm == "契約" && deal.AgreedFeeGbp is not > 0 ? "合意総額を確認待ち" : null)
                : null;
            lines.Add($"  {deal.Player} {deal.Club}{id}　台帳 {deal.Status}{status}　{result}" + (contract == null ? "" : $" ／ 選手契約 {contract}"));
            if (fm == "契約" && deal.Status == "合意" && (deal.ContractOfferState == null || !currentOnly) && match.ContextId != null
                && AcquisitionContractReference(Regex.Replace(deal.Session, @"1198877028:\d+", $"1198877028:{match.ContextId}")) is string reference)
            {
                if (deal.ContractOfferState == null)
                    lines.Add("    " + await ContractRenewals.DescribeAcquisitionPreContract(reference, deal.ApprovedPlayingTime, deal.Group));
                if (!currentOnly) lines.Add("    " + await ContractRenewals.DescribeAcquisitionActions(reference));
            }
            else if (deal.Status == "終了" && !string.IsNullOrWhiteSpace(deal.Note))
                lines.Add($"    台帳の終了根拠：{deal.Note}");
        }
        return lines;
    }

    static async Task<List<Deal>> ReadTrackedContractOffers(
        List<(Deal Deal, string Status, string ContextId, string Reference)> activity = null)
    {
        var scope = Ctx.Scope;
        var contracts = new List<Deal>();
        bool changed = false;
        activity ??= await ReadTrackedOffers(Deals.Where(TrackContractActivity));
        if (scope != Ctx.Scope) return contracts;
        foreach (var (deal, status, contextId, reference) in activity)
        {
            if (deal.PendingReply != null) continue;
            if (status is "契約" or "労働許可" or "承認" or "成立")
            {
                changed |= deal.ContractMissingSince.HasValue;
                deal.ContractMissingSince = null;
                if (deal.Status == "終了")
                {
                    deal.Closed = null;
                    Close(deal, "合意", "同じFMオファーの選手契約段階を再確認");
                    changed = true;
                }
            }
            // FM allocates a new reference context on load. Rebind only after the saved offer matches.
            string session = Regex.Replace(deal.Session, @"1198877028:\d+", $"1198877028:{contextId}");
            changed |= session != deal.Session;
            deal.Session = session;
            if (status is "拒否" or "契約拒否")
            {
                Close(deal, "決裂", "FMの移籍活動で拒否を確認");
                changed = true;
            }
            else if (status is "取消" or "撤回")
            {
                if (deal.SellerHold != null)
                    Log.Add($"獲得契約：{deal.Player}：売り手が保留したまま取消になり不成立。保留の理由：{deal.SellerHold}");
                Close(deal, "終了", FmCancellation);
                changed = true;
            }
            else if (status == "成立")
            {
                Close(deal, "成立", "FMの移籍活動で成立を確認");
                changed = true;
            }
            else if (status is "労働許可" or "承認")
            {
                if (deal.Active)
                {
                    Close(deal, "合意", "FMの移籍活動で選手の契約合意を確認");
                    changed = true;
                }
                string contractState = status == "労働許可" ? "本人合意・労働許可待ち" : "FMの最終承認段階";
                if (deal.ContractOfferState != contractState)
                {
                    deal.ContractOfferState = contractState;
                    changed = true;
                    Log.Add($"獲得契約：{deal.Player}：FMの移籍活動で{contractState}を確認");
                    LogDeal(deal, "獲得選手の契約", contractState, "FMの移籍活動で確認。");
                }
            }
            else if (status is "契約")
            {
                if (deal.Active)
                {
                    Close(deal, "合意", "FMの移籍活動で選手契約段階を確認");
                    changed = true;
                }
                if (deal.ContractOfferState == null || deal.AgreedFeeGbp is not > 0 || deal.AcquisitionCostHoldDay.HasValue)
                {
                    var (result, _) = await Game.Rpc(new { op = "var", name = "sdTracked", refText = reference },
                        new { op = "read", timeout = 3, paths = new[] { "@sdTracked.TransferActivityTableFeeString1" } });
                    if ((result.LastOrDefault() as Dictionary<string, object>)?.GetValueOrDefault("@sdTracked.TransferActivityTableFeeString1") is string fee
                        && TableFeeGbp(fee) is double total && scope == Ctx.Scope
                        && (deal.AgreedFeeGbp is not > 0 || Math.Abs(deal.AgreedFeeGbp.Value - total) > total * 0.03))
                    {
                        Log.Add($"獲得契約：{deal.Player}の合意額を同じFMオファーで照合 £{deal.AgreedFeeGbp:N0} → £{total:N0}");
                        deal.AgreedFeeGbp = total;
                        deal.AcquisitionCostHoldDay = null;
                        changed = true;
                    }
                }
                contracts.Add(deal);
            }
        }
        if (changed && !Game.ReadOnly) Save();
        return contracts;
    }

    static bool TrackContractActivity(Deal deal) => deal.Active || deal.Status == "合意"
        || deal.Status == "終了" && deal.AgreedFeeGbp is > 0
        && deal.Note?.StartsWith(MissingOfferPrefix, StringComparison.Ordinal) == true
        && DateTime.TryParseExact(deal.Closed, "yyyy/M/d", CultureInfo.InvariantCulture, DateTimeStyles.None, out var closed)
        && Ctx.CurrentGameDay is DateTime day && day >= closed && (day - closed).TotalDays <= 2;

    // The seller of a bid we track is the one FM holds on that offer. A bid recorded with another club (a borrowing
    // club) is put right: the replies, the offer's memory record and the talk are all matched on it.
    static async Task AlignSellers()
    {
        if (Game.ReadOnly) return;
        var deals = Deals.Where(deal => (deal.Active || deal.Status == "合意") && deal.ActivityOfferId is > 0
            && deal.PendingReply == null).ToList();
        if (deals.Count == 0) return;
        var activity = await OfferPolicy.ReadActivityIndex();
        if (activity == null) return;
        long buyer = Planner.Id(activity.Club);
        bool changed = false;
        foreach (var group in deals.GroupBy(deal => PlayerId(deal.Session)))
        {
            if (!long.TryParse(group.Key, out long playerId)) continue;
            var players = activity.Players.Where(player => player.Id == playerId).Take(2).ToList();
            if (players.Count != 1) continue;
            var references = await OfferPolicy.ReadActivityOfferReferences(activity, players[0]);
            if (references == null) continue;
            foreach (var deal in group)
            {
                var expected = TransferOfferIdentity.FromSession(deal.Session, deal.ActivityOfferId);
                if (expected.SellerId <= 0 || !MatchesAcquisitionClub(deal.Session, expected, buyer, activity.ManagerId)) continue;
                var candidates = references.Where(reference => OfferPolicy.ActivityOfferId(reference, activity, playerId)
                    == expected.OfferId).Distinct().Take(2).ToList();
                if (candidates.Count != 1) continue;
                var offer = await OfferPolicy.ReadActivityOffer(candidates[0], "SellingClub.Name");
                // Only a known offer can correct its old seller. The other three IDs must agree.
                if (offer == null || !(expected with { SellerId = 0 }).Matches(offer.Identity) || offer.SellerId <= 0
                    || offer.SellerId == expected.SellerId || offer.Get("SellingClub.Name") is not string name) continue;
                Log.Add($"交渉：{deal.Player}の相手クラブをFMのオファー#{offer.Id}に合わせる（{deal.Club}→{name}）");
                deal.Session = Regex.Replace(deal.Session, @"1131637859:\d+", $"1131637859:{offer.SellerId}");
                deal.Club = name;
                changed = true;
            }
        }
        if (changed) Save();
    }

    static bool MatchesAcquisitionClub(string session, TransferOfferIdentity expected, long buyer, long manager)
        => buyer > 0 && expected.BuyerId == buyer && manager > 0
            && OfferPolicy.TransferActivityId(session, "1348620377") == manager;

    static bool OutsideOfferGracePeriod(Deal deal) => Ctx.CurrentGameDay is DateTime today
        && DateTime.TryParse(deal.Opened, out var opened) && (today - opened).TotalDays >= 7;

    internal static async Task ReconcileBeforeNewOffers()
    {
        if (LedgerAhead) return;
        await RestorePendingOffers();
        await ReconcilePendingAcquisitionReplies();
        await AdoptManagerBids();
        var tracked = Deals.Where(deal => (deal.Active || deal.Status == "合意") && deal.ActivityOfferId is > 0).ToList();
        if (tracked.Count == 0) return;
        await ReadTrackedContractOffers();
        await CloseMissingOffers(tracked.Where(deal => (deal.Active || deal.Status == "合意")
            && OutsideOfferGracePeriod(deal)).ToList());
        if (!Game.ReadOnly) Save();
    }

    // Every day: answer the demands of the selling clubs, and withdraw the rest of a group once one is agreed.
    internal static async Task Daily()
    {
        if (LedgerAhead) return;
        await AlignSellers();
        await RestorePendingOffers();
        await ReconcilePendingAcquisitionReplies();
        await AdoptManagerBids();
        var activity = await ReadTrackedOffers(Deals.Where(TrackContractActivity));
        await ReadTrackedContractOffers(activity);
        var confirmed = activity.Where(row => row.Status is "オファー提示" or "交渉中" or "交渉済" or "交渉済み"
            or "契約" or "労働許可" or "承認" or "取消" or "撤回" or "拒否" or "契約拒否" or "成立")
            .Select(row => row.Deal).ToHashSet();
        var missing = new List<Deal>();
        var dropped = new Dictionary<Deal, Offers.Offer>();
        // Memory only fills gaps in the transfer activity, including completed offers no longer listed there.
        try
        {
            // the memory scan (about 10,000 offers) is only needed to settle bids we are tracking, and it runs off the UI thread
            var tracked = Deals.Where(deal => (deal.Active || deal.Status == "合意") && !confirmed.Contains(deal)
                && deal.PendingReply == null).ToList();
            var mem = tracked.Count > 0 ? await Task.Run(Offers.ReadOurs) : new List<Offers.Offer>();
            foreach (var d in tracked)
            {
                var expected = TransferOfferIdentity.FromSession(d.Session, d.ActivityOfferId);
                if (expected is not { OfferId: > 0, PlayerId: > 0, BuyerId: > 0, SellerId: > 0 }) continue;
                var matches = mem.Where(offer => !offer.Incoming && expected.Matches(new(offer.PlayerRefId,
                    offer.BuyerClubRefId, offer.SellerClubRefId, offer.Id))).Take(2).ToList();
                if (matches.Count > 1) continue;
                var rec = matches.SingleOrDefault();
                // After a week FM may have kept a stale memory record.
                bool outsideGracePeriod = OutsideOfferGracePeriod(d);
                if (rec?.Done == true) Close(d, "成立", $"移籍が成立（{rec.BuyerClub}←{rec.SellerClub}、移籍金{rec.Fee:N0}）");
                else if (rec?.Failed == true) Close(d, "決裂", "相手が拒否した（メモリの記録）");
                else if (rec?.Agreed == true && d.Active) Close(d, "合意", $"合意済み・未実行（発効{rec.Effective:yyyy/M/d}）");
                else if (d.Active && (rec?.Dropped == true || outsideGracePeriod)
                    || d.Status == "合意" && (rec == null && outsideGracePeriod || rec?.Dropped == true))
                    missing.Add(d);
                if (rec?.Dropped == true) dropped[d] = rec;
            }
        }
        catch (Exception e) { Log.Error("交渉：メモリの記録を読めなかった：", e); }
        await CloseMissingOffers(missing, dropped);
        if (!Transfers.AcquisitionEnabled)
        {
            if (!Game.ReadOnly) Save();
            return;
        }
        var inbox = Deals.Any(x => x.Active) ? await Inbox.Recent() : new();
        foreach (var d in Deals.Where(x => x.Active).ToList())
            if (await AnswerByMessage(d, inbox)) inbox = await Inbox.List();
        foreach (var d in Deals.Where(deal => deal.Active && deal.PendingReply == null).ToList())
        {
            // Card 87 owns its draft until answered. Never dispatch a second reply through the talk.
            if (inbox.Any(item => MatchesDeal(item, d))) continue;
            var (buttons, advice) = await Transfers.SessionButtons(d.Session);
            if (buttons.Count == 0) continue;
            if (buttons.SequenceEqual(new[] { "会話を終了" })) continue; // sent with 「オファー」: the answer comes as a message
            if (!buttons.Contains("要求を承諾")) continue; // still waiting for the club
            if (await BeforeAcquisition(d) is string blocked) { ReportHold(d, blocked); continue; }
            var talkScope = Ctx.Scope;
            var feeGbp = await Transfers.DraftTotalGbp(d.Session);
            var total = feeGbp / d.Rate;
            var stated = DisplayedAgreedFeeGbp(string.Join(" ", advice));
            if (talkScope != Ctx.Scope) return;
            if (feeGbp is not > 0 || stated is double amount && Math.Abs(amount - feeGbp.Value) > feeGbp.Value * 0.03)
            { ReportHold(d, "相手の要求総額とFMの交渉画面を再照合中"); continue; }
            var over = await OverBudget(d.Session);
            if (feeGbp == null || over == null) continue;
            var finance = await Finance.Read();
            if (!finance.Known || d.Limit <= 0)
            {
                ReportHold(d, !finance.Known ? "財政を読み取れないため返答を保留" : "上限を決められないため返答を保留");
                continue;
            }
            bool canPay = AcquisitionBudget.CanSpend(finance);
            bool ok = total is double t && t <= d.Limit && over == false && canPay;
            if (ok && !AgreedFor(d))
            {
                var offer = await FindAcquisitionReplyOffer(d);
                if (offer == null)
                {
                    ReportHold(d, "要求の承諾前に一致するFMの移籍活動を確認できない");
                    continue;
                }
                await SubmitAcquisitionReply(d, offer, "合意",
                    $"想定総額{Fmt(total)}（上限{Fmt(d.Limit)}：SD{Fmt(d.Ceiling)}・妥当額{Fmt(d.Fair)}×{FairStretch}）で要求を承諾",
                    async () => { await PressLabel(d.Session, "要求を承諾"); }, feeGbp);
            }
            else if (!AgreedFor(d) && canPay && total is double demand
                && demand <= d.Limit * CounterReach && d.Counters < MaxCounters && d.CounteredDemand != demand
                && (over == false || OfferClauses.Plan(Math.Min(feeGbp.Value, d.Limit * d.Rate), finance.TransferBudget,
                    AcquisitionBudget.SeasonRoom(finance, d), SdJudgement.Current) != null))
            {
                // not far over the limit: the DoF writes the fee down to his limit and sends it back (粘る)
                var sent = await CounterDemand(d, demand, expectedFee: feeGbp);
                Log.Add($"交渉：{d.Player}（{d.Club}）→ {sent}");
                if (sent.StartsWith("対案を作れない") || sent.StartsWith("対案を送れない")) ReportHold(d, sent);
            }
            else
            {
                if (canPay && !AgreedFor(d)
                    && (stated is not > 0 || stated <= d.Limit * d.Rate && total > d.Limit
                        || stated <= finance.TransferBudget && over == true))
                { ReportHold(d, "撤回前に相手の要求総額と予算判定を再照合中"); continue; }
                var why = AgreedFor(d) ? $"{PlaceOf(d)}は他の選手で合意済み"
                    : over == true ? $"移籍予算を超える（想定総額{Fmt(total)}）"
                    : !finance.CanSpend ? "財政：" + string.Join("、", finance.Warnings)
                    : $"想定総額{Fmt(total)}が上限{Fmt(d.Limit)}（SD{Fmt(d.Ceiling)}・妥当額{Fmt(d.Fair)}×{FairStretch}）を超える";
                await Withdraw(d, "決裂", why);
            }
        }
        await AdvanceAcceptedPlayerContracts();
        // one agreed → the others of its group are withdrawn
        foreach (var agreedDeal in Deals.Where(x => x.Status == "合意").ToList())
            foreach (var d in Deals.Where(deal => SameSlot(agreedDeal, deal) && deal.Active && !deal.ByManager && deal.PendingReply == null).ToList())
                await Withdraw(d, "撤回", $"{PlaceOf(d)}は同じ役割の他の選手で合意したため撤回");
        Save();
    }
}
