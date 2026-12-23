using System.Globalization;

namespace WithDirector;

// The bids the manager makes himself in FM. The SD takes them over and negotiates them like the app's own: he answers the
// club's terms, then makes the player's contract. Whether the player is wanted is the manager's decision, so the plan does
// not stop them.
internal static partial class Negotiation
{
    static readonly HashSet<(string Save, long Offer)> UnreadManagerBids = new();

    // no money for a signing: the reason, or null
    static string NoRoom(Finance.State money, string group)
    {
        var room = AcquisitionBudget.For(money, group);
        return !room.CanSpend ? "財政：" + string.Join("、", money.Warnings) : !(room.WageForList > 0) ? "週給の余地がない" : null;
    }

    internal sealed record Signing(string Group, bool Depth, string PlayingTime, double? StarLevel, double WageGbp, double? ContractGbp, string Said);

    // The SD's terms for a signing begun outside the app: what the agent asks where it fits the squad, otherwise the place
    // the SD has for him; the wage never over the band of that place or the room left. (null, null) = read again later
    static async Task<(Signing Terms, string Why)> SigningTerms(Transfers.Target target)
    {
        var scope = Ctx.Scope;
        string group = Transfers.OfferGroup(target.Player.Position);
        bool depth = SquadEval.SigningForDepth(target.Player.Position);
        string reason = depth ? Verdict.DepthSigningReason : target.Verdict.Reason;
        var money = await Finance.Read();
        if (!money.Known) return default;
        if (NoRoom(money, group) is string block) return (null, block);
        var room = AcquisitionBudget.For(money, group);
        var screen = await Transfers.ScreenAgent(target, money, anytime: true); // the talks are already open
        if (scope != Ctx.Scope) return default;
        string asked = screen.Advice?.PlayingTime;
        if (depth && screen.Keep) reason = Verdict.DepthReason(target.Player, asked);
        bool star = screen.Keep && PlayingTimeRoles.AgentDemand(asked).Star;
        var cost = await ContractRenewals.AcquisitionCost(target.Ref);
        if (scope != Ctx.Scope) return default;
        double want = Transfers.RequestedWage(screen.Advice).Max ?? cost?.WageGbp ?? Verdict.ExpectedWageGbp(target.Player);
        double top = Math.Min(WageStructure.SigningCap(reason) ?? double.PositiveInfinity, room.WageForList);
        double limit = want > 0 ? Math.Min(want, top) : top;
        if (!(limit > 0) || !double.IsFinite(limit)) return (null, "週給の上限を決められない");
        double? contract = cost is { WageGbp: > 0, HasAddOns: true }
            ? cost.FixedGbp * Math.Max(1, limit / cost.WageGbp) + cost.AppearanceGbp : null;
        string place = Verdict.AsStarter(reason) ? "一番手として迎える" : depth ? "控えとして迎える" : "ローテーション・控えの扱いで迎える";
        string grounds = screen.Keep ? "代理人の希望は起用方針に合う"
            : $"代理人の条件はそのままでは合わない（{screen.Reason}）ので、SDの条件を出して交渉する";
        string pay = $"週給の上限£{limit:N0}" + (want > limit ? $"（希望£{want:N0}より下。{WageStructure.RoleOfSigning(reason)}の給与の帯と週給の余地から）" : "");
        return (new(group, depth, Transfers.RoleTerms(screen.Keep ? asked : null, reason, group, depth),
            star && target.Player.Scouted == true ? target.Player.CaLo : null, limit, contract, $"{place}、{pay}。{grounds}"), null);
    }

    static Deal ManagerDeal(Transfers.Target target, string session, long offerId, DateTime day, Signing terms) => new()
    {
        ByManager = true, Session = session, Player = target.Player.Name, Club = target.Player.Club, Group = terms.Group,
        DepthSigning = terms.Depth, Side = SquadEval.SideFor(target.Player.Position), ActivityOfferId = offerId,
        Opened = day.ToString("yyyy/M/d", CultureInfo.InvariantCulture), OfferCurrencyRate = TransferCurrency.DisplayRate,
        Score = target.Score, WageGbp = terms.WageGbp, ApprovedContractWageGbp = terms.WageGbp,
        ApprovedPlayingTime = terms.PlayingTime, ApprovedStarLevel = terms.StarLevel,
        SquadAtOffer = SquadEval.Fresh ? SquadEval.KnownPlayers(Planner.Id(target.Ref)) : null,
    };

    // The table shows the manager's own figure until the club answers with terms of its own
    static double? ManagerFigure(string status, bool? requiresResponse, double? shown)
        => status == "オファー提示" && requiresResponse == false ? shown : null;

    // FM shows a bid the app has ended for a while: it is the manager's again only when FM's record still has it out days later
    static bool OutAgain(string endedOn, DateTime day, Offers.Offer record)
        => record is { Dropped: false, Failed: false, Done: false }
            && DateTime.TryParseExact(endedOn, "yyyy/M/d", CultureInfo.InvariantCulture, DateTimeStyles.None, out var ended)
            && (day.Date - ended).TotalDays >= 2;

    // Purchases of ours under way in FM that no list of the app holds
    static async Task AdoptManagerBids()
    {
        var scope = Ctx.Scope;
        if (!Transfers.AcquisitionEnabled || scope.Save == null || scope.Day is not DateTime day) return;
        var activity = await OfferPolicy.ReadActivityIndex();
        if (activity == null) return;
        long buyer = Planner.Id(activity.Club);
        // a player on loan here can be bought: only our own are left out
        var ours = SquadEval.Last.Where(row => row.IsLoanIn != true).Select(row => row.Id).Concat(YouthEval.Last.Select(row => row.Id)).ToHashSet();
        foreach (var player in activity.Players.DistinctBy(player => player.Id))
        {
            if (ours.Contains(player.Id) || Pursuing(player.Id) || LoanBids.Pursuing(player.Id) || FreeSignings.Pursuing(player.Id)) continue;
            foreach (var reference in await OfferPolicy.ReadActivityOfferReferences(activity, player) ?? Array.Empty<string>())
            {
                var offer = await OfferPolicy.ReadActivityOffer(reference, "SellingClub.Name", "TransferOfferType", "TransferActivityTableFeeString1");
                if (scope != Ctx.Scope) return;
                if (offer == null || offer.BuyerId != buyer || offer.SellerId <= 0 || offer.SellerId == buyer || !IsOpenOffer(offer.Status)
                    || offer.Get("TransferOfferType") is not 1d) continue;
                var ended = Deals.LastOrDefault(deal => deal.ActivityOfferId == offer.Id && PlayerId(deal.Session) == $"{offer.PlayerId}");
                if (ended != null && !OutAgain(ended.Closed ?? ended.Opened, day, await Task.Run(() => Offers.ReadOne(offer.Id)))) continue;
                if (await AdoptBid(offer, day) is string why && UnreadManagerBids.Add((scope.Save, offer.Id)))
                    Log.Add($"交渉：監督のオファー（{offer.Get("SellingClub.Name")}、#{offer.Id}）を引き継げない：{why}。次の確認でやり直す");
                if (scope != Ctx.Scope) return;
            }
        }
    }

    // null = taken over, or nothing to say yet
    static async Task<string> AdoptBid(OfferPolicy.ActivityOffer offer, DateTime day)
    {
        var scope = Ctx.Scope;
        if (offer.Get("SellingClub") is not string sellerRef || offer.Get("SellingClub.Name") is not string seller) return "相手クラブを読めない";
        var target = await Transfers.TargetFor(offer.PlayerId);
        if (target == null) return "選手の情報を読めない";
        target.ClubRef = target.Player.ClubRef = sellerRef;
        target.Player.Club = seller;
        var session = await Transfers.SessionRef(target.Ref, sellerRef);
        if (session == null) return "交渉の宛先を作れない";
        var (terms, why) = await SigningTerms(target);
        if (terms == null || scope != Ctx.Scope) return why;
        double rate = TransferCurrency.DisplayRate;
        double? own = ManagerFigure(offer.Status, offer.RequiresResponse,
            TableFeeGbp(offer.Get("TransferActivityTableFeeString1") as string)) / rate;
        var (_, advice) = await Transfers.SessionButtons(session);
        if (scope != Ctx.Scope || Pursuing(offer.PlayerId)) return null;
        double fair = FairPrice(advice, (target.Player.ValueHi ?? 0) * StatusFactor(target.Player.TransferStatus));
        double ceiling = Ceiling(advice) ?? (fair > 0 ? fair * FairStretch : own ?? 0);
        if (!(ceiling > 0)) return "移籍金の上限を決められない";
        var deal = ManagerDeal(target, session, offer.Id, day, terms);
        (deal.Ceiling, deal.Fair, deal.ManagerBid) = (ceiling, fair, own);
        deal.VerifiedEstimateGbp = deal.Limit * rate + terms.ContractGbp;
        deal.Tco = deal.Limit + (terms.ContractGbp ?? 0) / rate;
        Deals.Add(deal);
        if (!Save()) { Deals.Remove(deal); return "記録を保存できない"; }
        string said = $"{(own is double bid ? $"監督の提示 {Fmt(bid)}、" : "")}移籍金の上限 {Fmt(deal.Limit)}、{terms.Said}";
        Log.Add($"交渉：{deal.Player}（{seller}）：監督が出したオファーをSDが引き継いで交渉する。{said}");
        LogDeal(deal, "獲得オファー", "SDが引き継ぎ", said);
        return null;
    }
}
