using System.Text.Json;

namespace WithDirector;

// Transfer plans rank squad needs. Offers share the club budget.
internal static class WindowPlan
{
    const string FileName = "window-plan.json";

    internal sealed record Row(string Area, string Item, string Course, string Reason);
    internal sealed record Plan(DateTime Start, DateTime End, DateTime Made, string NeedKey, double Budget,
        List<string> Groups, List<long> Leaving, List<Row> Rows, string Priorities = null, int Wording = 0);

    const int WordingVersion = 23; // raised when the rows read differently: a stored plan is then drawn again

    // The plan is drawn once a game month, and at once when the
    // positions to fill change or the window it plans for opens or changes. Between, the weekly round only does the
    // sales a window in progress asks for (agents, the list, the price coming down as the deadline nears).
    internal static bool SameMonth(DateTime a, DateTime b) => a.Year == b.Year && a.Month == b.Month;

    static string PriorityKey(List<Priority> priorities) => string.Join(",", priorities.Select(row => row.Group));

    // the positions, and who is being signed at each: a deal opened or closed draws the plan again
    // (Verbruggen was offered as the first choice while the GK row still read only)
    static string PursuitKey(List<Priority> priorities) => PriorityKey(priorities) + ":top=" + string.Join(",", priorities.Where(p => p.Top).Select(p => p.Group)) + (SquadEval.LaterOpen ? "+later" : "") + "|"
        + string.Join(",", priorities.Select(row => string.Join("+", Pursuits(row.Group).Select(deal => $"{row.Group}={deal.Player}:{deal.DepthSigning}:{deal.Status}"))));

    // the signings under way at a position: a first choice or starter before a depth signing, one for each side
    static List<Negotiation.Deal> Pursuits(string group) => Negotiation.Deals
        .Where(deal => !ContractRenewals.IsDevelopment(deal.ApprovedPlayingTime)
            && (deal.Active || deal.Status == "合意") && Transfers.NormalizeOfferGroup(deal.Group) == group)
        .OrderBy(deal => deal.DepthSigning).ToList();

    static (string Course, string Lead) PursuitWords(string group)
    {
        var words = Pursuits(group).Select(deal => PursuitWords(group, deal)).ToList();
        return words.Count == 0 ? (null, null) : (string.Join("、", words.Select(row => row.Course)), string.Concat(words.Select(row => row.Lead)));
    }

    static (string Course, string Lead) PursuitWords(string group, Negotiation.Deal deal)
    {
        string state = deal.Status == "合意" ? "合意済み" : "交渉中";
        long id = OfferPolicy.TransferActivityId(deal.Session, "1348825715");
        if (id > 0 && SigningFitness.ReportBlock(Transfers.Stored(id)) is string medical)
            return ($"自動交渉停止（{deal.Player}）", $"{medical}。既存の提示はFMで確認。");
        if (deal.DepthSigning) return ($"層の強化（{state}：{deal.Player}）", $"{deal.Player}の起用条件は{deal.ApprovedPlayingTime ?? "確認中"}。");
        return group == "GK"
            ? ($"一番手を獲る（{state}：{deal.Player}）", $"一番手の格上げ：{deal.Player}を一番手として獲り、今の一番手は控えに回る。")
            : ($"先発を獲る（{state}：{deal.Player}）", $"{deal.Player}を先発として獲る。");
    }

    static string WhyRedraw(Plan plan, (DateTime Start, DateTime End) window, DateTime today, string priorities)
    {
        if (plan == null) return "計画がない";
        if (plan.Start != window.Start) return "対象の移籍期間が変わった";
        if (plan.Made < window.Start && today >= window.Start) return "移籍期間が始まった";
        if (plan.Priorities?.Split('|')[0] != priorities.Split('|')[0]) return "補強の対象ポジションが変わった";
        if (plan.Priorities != priorities) return "交渉中の補強が変わった";
        if (!SameMonth(plan.Made, today)) return "月が替わった";
        if (plan.Wording != WordingVersion) return "理由の表示を変えた";
        return null;
    }

    // a stored plan whose rows still read the old way: drawn again without waiting for the weekly round
    internal static bool OldWording => Current is { } plan && plan.Wording != WordingVersion;

    // the positions to fill changed since the plan was drawn: drawn again the same day, not at the next weekly round
    // (ST joined the needs and the plan kept GK alone)
    internal static bool PrioritiesChanged => SquadEval.Fresh && Current is { } plan && plan.Priorities != PursuitKey(Priorities());

    static (string Save, Plan Value) s_cache;
    static readonly SemaphoreSlim Gate = new(1, 1);

    internal static Plan Current
    {
        get
        {
            if (Ctx.SaveKey is not string save) return null;
            if (s_cache.Save != save) s_cache = (save, Load(save));
            // a finished window's plan, or one from a later day of this career, no longer applies
            return s_cache.Value is { } plan && Ctx.CurrentGameDay is DateTime day && day <= plan.End && day >= plan.Made ? plan : null;
        }
    }

    static Plan Load(string save)
    {
        try
        {
            var path = SaveFiles.For(save, FileName);
            if (!File.Exists(path)) return null;
            return JsonSerializer.Deserialize<Plan>(File.ReadAllText(path)) is { Groups: not null } plan ? plan : null;
        }
        catch (Exception error) when (error is JsonException or IOException or UnauthorizedAccessException)
        {
            Log.Error("移籍期間の計画：", error);
            return null;
        }
    }

    internal static IReadOnlyList<string> LoanGroups() => Current?.Groups ?? new();

    static double BudgetLeft(Plan plan)
        => plan.Budget - AcquisitionBudget.OfferedTotals().Fee * TransferCurrency.DisplayRate
            - LoanBids.ReservedFeeGbp - FreeSignings.ReservedFeeGbp;

    internal static bool Ample => Current is { Budget: > 0 } plan && BudgetLeft(plan) >= plan.Budget * 0.5;
    // A discretionary upgrade must fit the shared budget after pending offers.
    internal static bool UpgradeTarget(Transfers.Target target)
    {
        if (!Ample || SdJudgement.Current.Frugal >= 0.5 || target.InquiryOnly || target.Player.Unemployed == true
            || target.Verdict.Verdict != Verdict.Sign || target.Verdict.Reason != "今の一番手より上"
            || AcquisitionPriorities().Count > 0) return false;
        string group = Transfers.OfferGroup(target.Player.Position);
        if (Current is not { } plan || plan.Groups.Contains(group) || Verdict.PositionSurplus(target.Player.Position)
            || !Verdict.ImprovesCurrentStarter(target.Player)) return false;
        return FeeGbp(target) is double fee && fee > 0 && fee * Headroom <= BudgetLeft(plan);
    }

    // the position's place in the plan's priority; positions outside it come after
    internal static int Order(string group)
    {
        int at = Current?.Groups.IndexOf(group) ?? -1;
        return at < 0 ? int.MaxValue : at;
    }

    static string Pounds(double amount) => $"£{amount:N0}";

    sealed record Priority(string Group, int StarterShortfall, double Rank, bool InjuryOnly, string Why, bool Top, bool Later, string Place);

    // Put current starter shortages ahead of longer-term planner needs, then consider cover and
    // what threatens the first choice; between equals, the weaker first choice
    static List<Priority> Priorities()
    {
        var today = Ctx.CurrentGameDay ?? DateTime.Today;
        var squad = SquadEval.Last.Where(player => player.Id > 0 && !Departures.Gone(player.Id) && !SquadRights.Away(player)).ToList();
        var injured = InjuryCover.Last.Select(injury => injury.Id).ToHashSet();
        var result = new List<(Priority Row, double Level)>();
        foreach (var group in SquadEval.Needs.GroupBy(need => Transfers.NormalizeOfferGroup(need.Group)))
        {
            var planned = group.Where(need => !need.Injury).ToList();
            bool now = planned.Any(need => need.SeasonIndex == 0);
            // only a later season: not pursued while this season has needs or money is short (SquadEval.LaterOpen)
            bool later = !group.Any(need => need.SeasonIndex == 0);
            bool vacant = planned.Any(need => need.SeasonIndex == 0 && need.Vacant);
            bool primaryNow = planned.Any(need => need.SeasonIndex == 0 && !SquadEval.IsDepthNeed(need));
            bool primaryLater = planned.Any(need => need.SeasonIndex > 0 && !SquadEval.IsDepthNeed(need));
            // this season before the later ones: a need of this season, cover included, is above a first choice wanted only
            // later (再来季のGKが今季のST不足より上に来た); a later first choice adds to a need of now
            double tier = vacant ? 6 : primaryNow ? 4 : now ? (primaryLater ? 3.5 : 3) : primaryLater ? 2.5 : planned.Count > 0 ? 1 : 1.5;
            var source = planned.OrderBy(n => n.SeasonIndex).ThenByDescending(n => n.TopPriority).ThenBy(SquadEval.IsDepthNeed).FirstOrDefault();
            using var tactic = new SquadEval.TacticScope(source?.TacticIndex ?? Planner.Primary);
            var elsewhere = SquadEval.StartersElsewhere(group.Key);
            var own = squad.Where(player => SquadEval.UsedIn(player, group.Key) && !elsewhere.Contains(player.Id)).ToList();
            var starters = own.Where(player => player.Role == "主力").ToList();
            int wanted = SquadEval.Places(group.Key);
            var hands = SquadEval.Hands(group.Key);
            var promotable = SquadEval.PromotableIds(group.Key, hands);
            int incoming = SquadEval.Incoming(group.Key);
            int cover = Math.Max(0, hands.Count(player => !injured.Contains(player.Id)) + promotable.Count + incoming - wanted);
            // one side at a time (FB, W): the thinnest place decides
            var usable = hands.Where(player => !injured.Contains(player.Id)).Select(player => player.Id).Concat(promotable).ToHashSet();
            string thinPlace = null;
            if (SquadEval.ThinnestPlace(group.Key, usable) is { } place && Math.Max(0, place.Cover) < cover)
            {
                cover = Math.Max(0, place.Cover);
                thinPlace = place.Position;
            }
            // whoever can be fielded here, the planner's players of other positions included; those in the planner are no
            // departure risk before a deal is agreed
            var fielded = hands.Where(player => !injured.Contains(player.Id)).ToList();
            int available = fielded.Count + incoming;
            int likelyExits = fielded.Count(SquadEval.OnHisWayOut);
            // a long absence alone does not move a position up the order: it gets cover, not a paid signing
            int starterShortfall = planned.Count == 0 || later ? 0 : Math.Max(0, wanted - (available - likelyExits));
            var why = new List<string>();
            if (starterShortfall > 0)
                why.Add($"今季の先発{wanted}枠に対し起用候補{available}人"
                    + (likelyExits > 0 ? $"（うち退団リスク{likelyExits}人）" : "")
                    + $"。先発が{starterShortfall}人不足する見込み");
            // this season leftmost, a long absence included: it is what set the place in the order; the same line once
            // (two forwards read alike)
            why.AddRange(planned.OrderBy(need => need.SeasonIndex).DistinctBy(need => (need.Season, need.Text)).Take(2)
                .Concat(group.Where(need => need.Injury).Take(1)).OrderBy(need => need.SeasonIndex)
                .Select(need => need.Injury ? need.Text : $"{need.Season} {Planner.Describe(need)}"));
            double rank = tier * 10;
            if (cover == 0 && !later) { rank += 3; why.Add(thinPlace != null ? $"{thinPlace}は実質1人で控えがいない" : "控えがいない"); }
            rank += Math.Max(0, wanted - cover);
            var threats = new List<string>();
            if (starters.Any(player => player.Age > SdJudgement.Current.ResaleAge)) threats.Add("主力の年齢が高い");
            if (starters.Any(player => ContractRadar.Last.Any(item => item.Id == player.Id && item.Course != ContractRadar.Extend))) threats.Add("主力の契約が1年以内");
            if (starters.Any(player => player.Listed || player.WantsOut)) threats.Add("主力に退団の可能性");
            rank += 2 * threats.Count;
            var atRisk = own.Where(p => p.IsLoanIn == false && p.Role is "主力" or "控え" && SquadRights.Trained(p)
                && (p.Listed || p.WantsOut || p.RegistrationExit || Settings.Current.SaleStance(p.Id) == SquadEval.StanceSell
                    || ContractRadar.End(p) is DateTime until && until <= today.AddYears(1) && ContractRadar.NotRenewing(p)))
                .FirstOrDefault(p => SquadRights.Others(p.Id) < SquadRights.Current.Target);
            if (SquadRights.Current.Planning && atRisk != null && planned.Count > 0)
            {
                rank += SquadRights.Current.Playing ? 2 : 1;
                why.Add($"{atRisk.Name}の退団で自クラブ育成が目安を下回る。昇格・復帰も検討");
            }
            if (starters.Any(player => injured.Contains(player.Id))) { rank += 2; why.Add("主力が長期離脱"); }
            why.AddRange(threats);
            if (primaryLater && !primaryNow) why.Add("来季以降の主力の補強になる");
            // a left or a right place by its own name: the other side may have all it needs
            var named = (later || planned.Count == 0 ? group : planned.Where(need => need.SeasonIndex == 0))
                .Select(need => need.Position == null ? null : Planner.BasePosition(need.Position)).Distinct().ToList();
            string label = named.Count == 1 && named[0] is string only && (only.StartsWith('左') || only.StartsWith('右')) ? only : group.Key;
            result.Add((new(group.Key, starterShortfall, rank, planned.Count == 0, string.Join("、", why), group.Any(n => n.TopPriority), later, label), starters.Count == 0 ? 0 : starters.Average(player => player.Level)));
        }
        return result.OrderByDescending(row => row.Row.Top).ThenBy(row => row.Row.Later).ThenByDescending(row => row.Row.StarterShortfall).ThenByDescending(row => row.Row.Rank).ThenBy(row => row.Level).ThenBy(row => row.Row.Group)
            .Select(row => row.Row).ToList();
    }

    internal static HashSet<string> AcquisitionPriorities() => SquadEval.Fresh
        ? SquadEval.ActiveNeeds.Select(need => Transfers.NormalizeOfferGroup(need.Group)).ToHashSet()
        : new();

    // position: a place whose first choice is being read again holds only those who would play there
    internal static string AcquisitionPriorityHold(string group, string position = null)
    {
        if (SquadEval.Fresh && SquadEval.SeasonNeeds.Any(need => need.StatusPending && Transfers.NormalizeOfferGroup(need.Group) == Transfers.NormalizeOfferGroup(group)
            && (position == null || SquadEval.NeedMatchesPosition(need, position))))
            return "先発候補の状態を再確認中。代替候補の調査を継続";
        var priorities = AcquisitionPriorities();
        return priorities.Count > 0 && !priorities.Contains(Transfers.NormalizeOfferGroup(group))
            ? "補強の優先対象が残っているため、計画外の獲得を保留" : null;
    }

    internal static string AcquisitionHold(string group, long id, DateTime? joining = null, bool youth = false, bool agreed = false,
        ICollection<long> squadThen = null)
    {
        var candidate = Transfers.Stored(id);
        if (SigningFitness.ReportBlock(candidate) is string medical) return medical;
        if (youth) return Development.Hold() ?? RegistrationSlots.DeadlineSigningBlock(id, candidate, joining);
        if (SquadEval.Fresh && candidate?.Position != null && Verdict.DepthBlock(candidate) is string insufficient) return insufficient;
        // The clubs have agreed for this position and it is still short without him: his own arrival, or the position FM
        // now prints first, does not stop it (Bontempo, agreed as a DM, was held as a surplus CM on deadline day and the
        // deal lapsed)
        if (agreed && SquadEval.Fresh && SquadEval.ShortWithoutOne(group)) return RegistrationSlots.DeadlineSigningBlock(id, candidate, joining);
        // An agreed signing is taken to his contract. Only another player who came after the offer and fills the position
        // stops him, not his own place in the count, nor a need that moved to another position
        if (agreed && SquadEval.Fresh && squadThen != null)
            return SquadEval.FilledByAnother(group, id, candidate?.Position, squadThen) is string other
                ? $"オファーの後に{other}の加入で{group}が埋まったため保留" : RegistrationSlots.DeadlineSigningBlock(id, candidate, joining);
        if (AcquisitionPriorityHold(group, candidate?.Position) is string priority && !(candidate?.Position is string pos && FreeSignings.FutureOpening(pos, joining))) return priority;
        if (SquadEval.Fresh && candidate?.Position is string position
            && !AcquisitionPriorities().Contains(Transfers.NormalizeOfferGroup(group))
            && !SquadEval.Needs.Any(need => SquadEval.NeedMatchesPosition(need, position)) && Verdict.PositionSurplus(position))
            return "現在の補強計画の対象外で選手層が足りているため保留";
        return RegistrationSlots.DeadlineSigningBlock(id, candidate, joining);
    }

    // the fee a candidate would take, in pounds, from FM's value and his transfer status
    static double? FeeGbp(Transfers.Target target)
        => Verdict.Money(target.Player.ValueText, upper: false) * Negotiation.StatusFactor(target.Player.TransferStatus)
            * TransferCurrency.DisplayRate;

    const double Headroom = 1.2; // the bid's own limit goes this far over a fair price

    // the players planned to leave: the SD's 積極売却, as long as the position keeps its starters and one more
    static (List<SquadEval.Player> Leave, List<SquadEval.Player> Wait) Sales()
    {
        var stay = SquadEval.Last.Where(player => player.Id > 0 && !Departures.Gone(player.Id) && !SquadRights.Away(player)).ToList();
        var leave = new List<SquadEval.Player>();
        var wait = new List<SquadEval.Player>();
        foreach (var player in stay.Where(player => player.SellClass == "積極売却").OrderBy(player => player.Level))
        {
            int left = stay.Count(other => (player.Group == "GK" ? other.Group == "GK" : SquadEval.UsedIn(other, Transfers.NormalizeOfferGroup(player.Group)))
                && other != player && !leave.Contains(other));
            bool expiring = ContractRadar.Last.Any(item => item.Id == player.Id && item.Course == ContractRadar.Sell);
            // one the league list cannot hold goes anyway: he was chosen with the position keeping its starters
            int minimum = player.Group == "GK" ? SquadEval.MinimumGoalkeepers : SquadEval.StartersIn(player.Group) + 1;
            if (player.RegistrationExit || expiring || left >= minimum) leave.Add(player);
            else wait.Add(player);
        }
        return (leave, wait);
    }

    static string Offering(SquadEval.Player player)
        => Settings.Current.autoListing && SdListing.OutOfUse(player) ? "クラブへ売り込む（決まらなければ掲載）" : "クラブへ売り込む（掲載はしない）";

    // act: carry out what the plan asks today (the listings); false = only draw it up
    internal static async Task Refresh(bool act, bool redraw = false)
    {
        if (!await Gate.WaitAsync(0)) return;
        try
        {
            var scope = Ctx.Scope;
            if (scope.Save is not string save || scope.Day is not DateTime today || !SquadEval.Fresh) return;
            SquadEval.NeedsAfterSignings();
            await SquadEval.RefreshSaleAvailability(force: redraw);
            await RegistrationSlots.Refresh();
            if (scope != Ctx.Scope) return;
            if (await ClubContext.WindowFor(today) is not { } window)
            {
                Log.Add("移籍期間の計画：移籍期間を読めないため作らない");
                return;
            }
            var money = await Finance.Read();
            if (scope != Ctx.Scope) return;
            if (!money.Known) { Log.Add("移籍期間の計画：財政を読めないため前の案のまま"); return; }
            bool open = window.Start <= today && today <= window.End;
            if (!ContractRadar.HasRead) await ContractRadar.Daily(); // a plan drawn up after a restart
            if (scope != Ctx.Scope) return;
            var registration = RegistrationSlots.Report();
            var priorities = Priorities();
            double budget = Math.Max(0, money.TransferBudget);
            string priorityKey = PursuitKey(priorities);
            var (leave, wait) = Sales();
            // everyone the SD wants to sell
            // the agents are asked only for those to go: the manager's 積極売却 and the registration's; オファー次第 waits for bids
            var selling = leave.Concat(SquadEval.Last.Where(player => Settings.Current.SaleStance(player.Id) == SquadEval.StanceSell))
                .Where(player => !SquadEval.SaleProtected(player)).Distinct().ToList();
            // done before the rows are drawn, so that they show the list and the agents as they now stand
            if (act && open)
            {
                await SdListing.Review(window.Start, scope);
                // his own agent first
                foreach (var player in selling)
                {
                    if (scope != Ctx.Scope) return;
                    await SaleAgents.Ask(player, window.Start, scope);
                }
                // the transfer list only for those the club will neither field nor register, as the last resort
                foreach (var player in leave)
                {
                    if (scope != Ctx.Scope) return;
                    await SdListing.Once(player, window.Start, window.End, player.RegistrationExit ? RegistrationSlots.WhyExit : "起用も登録もしない放出対象", scope);
                }
                if (scope != Ctx.Scope) return;
            }
            if (!redraw && RegistrationSlots.DaysLeft != 0
                && Current?.Leaving?.SequenceEqual(leave.Select(player => player.Id)) == true
                && WhyRedraw(Current, (window.Start, window.End), today, priorityKey) == null)
            {
                if (act && open) await PushSales(selling, scope);
                return;
            }
            var rows = new List<Row>();
            double expected = leave.Sum(SaleValuation.Value);
            rows.Add(new("予算", open ? "今の移籍期間" : "次の移籍期間", $"{window.Start:yyyy/M/d}〜{window.End:yyyy/M/d}",
                $"移籍予算 {Pounds(budget)}、週給の余地 {Pounds(money.WageRoomAfterDeals)}/週。放出予定のSD評価額の合計 {Pounds(expected)}（入金が確定するまで予算に入れない）"
                + (money.CanSpend ? "" : "。今は補強を止める：" + string.Join("、", money.Warnings))));
            rows.AddRange(registration);
            bool prioritizeSales = RegistrationSlots.DeadlineOver;
            for (int i = 0; i < priorities.Count; i++)
            {
                var need = priorities[i];
                var (course, lead) = PursuitWords(need.Group);
                rows.Add(new("獲得", $"{(need.Top ? "最優先" : need.Later ? "来季以降" : "優先")}：{need.Place}",
                    prioritizeSales ? "放出優先" : course ?? (need.Later ? (SquadEval.LaterOpen ? "来季以降の補強（余裕があるので検討）" : "来季以降：保留")
                        : need.InjuryOnly ? "負傷中の穴埋め" : "補強候補を検討"),
                    (prioritizeSales ? "登録締切日。登録枠が要る獲得は保留。" : "") + lead + need.Why
                    + (need.Later && !SquadEval.LaterOpen ? "。今季の補強が済み、予算に余裕がある時だけ獲る" : "")));
            }
            rows.Add(new("獲得", "青田買い（15〜20歳）", priorities.Any(n => n.Top) ? "先発補強待ち" : "育成候補を検討",
                "トップ・Uチームの育成状況とスカウト評価を比較。移籍金は交渉分を除いた残り予算の10％以内。"));
            string Ground(SquadEval.Player player, string fallback)
                => string.Join("、", player.Why.DefaultIfEmpty(fallback))
                    + (SaleAgents.Said(player.Id, window.Start) is string said ? "。" + said : "");
            foreach (var player in leave)
                rows.Add(new("放出", player.Name, player.Listed ? "掲載中"
                        : SdListing.Ordered(player.Id) ? Offering(player)
                        : Settings.Current.autoListing && SdListing.OutOfUse(player) ? "代理人に当たる（決まらなければ掲載）" : "代理人に当たって売り先を探す",
                    Ground(player, "SDの売却方針が積極売却")));
            foreach (var player in wait)
                rows.Add(new("放出", player.Name, player.Listed ? "掲載中（打診があれば売る）"
                        : SdListing.Ordered(player.Id) ? Offering(player) : "打診があれば売る",
                    Ground(player, "SDの売却方針が積極売却") + "。出すと同じ位置の人数が足りなくなる"));
            foreach (var player in SquadEval.Last.Where(player => player.SellClass == "売却推奨" && !Departures.Gone(player.Id)
                    && !SquadRights.Away(player)))
                rows.Add(new("放出", player.Name, player.Listed ? "掲載中" : "打診があれば売る",
                    Ground(player, "SDの売却方針が売却推奨")));
            foreach (var player in SquadEval.Last.Where(player => player.SellClass == "レンタル優先" && !SquadRights.Away(player)
                    && !Departures.Gone(player.Id) && !(Planner.Has && !SquadEval.InPlanner(player.Id)
                        && OfferPolicy.DevelopmentLoanCandidate(player.Id))))
                rows.Add(new("貸出", player.Name, "出場機会のある貸出を受ける", string.Join("、", player.Why.DefaultIfEmpty("育成のための貸出"))));
            foreach (var p in SquadEval.Last.Concat(YouthEval.AsSquad).DistinctBy(p => p.Id)
                .Where(p => OfferPolicy.DevelopmentLoanCandidate(p.Id) && Planner.Has && !SquadEval.InPlanner(p.Id)))
            {
                rows.Add(new("貸出", p.Name, OfferPolicy.AutoAffiliateLoansEnabled ? "育成貸出先を探す" : "育成貸出候補（自動打診オフ）",
                    $"{p.Age}歳・{p.Role}。提携先優先、先発レギュラー以上、買取なし。移籍期間中はTransferRoomも利用"));
            }
            foreach (var item in ContractRadar.Last)
                rows.Add(new("契約", item.Name, item.Course, $"{item.Stage}（{item.End:yyyy/M/d}）。{item.Reason}"));
            foreach (var injury in InjuryCover.Last)
                rows.Add(new("負傷", injury.Name, injury.Course, injury.Reason));

            var groups = priorities.Select(need => need.Group).ToList();
            string needKey = PriorityKey(priorities);
            var previousAny = Current;
            var previous = previousAny is { } kept && kept.Start == window.Start ? kept : null;
            var plan = new Plan(window.Start, window.End, today, needKey, budget, groups, leave.Select(player => player.Id).ToList(), rows,
                priorityKey, WordingVersion);
            try { SaveFiles.WriteText(SaveFiles.For(save, FileName), JsonSerializer.Serialize(plan, Game.Json)); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { Log.Error("移籍期間の計画：", error); }
            s_cache = (save, plan);
            if (previous?.NeedKey != needKey)
            {
                string title = previous == null ? "移籍期間の計画を作成" : "移籍期間の計画を改定";
                string summary = groups.Count == 0 ? "なし" : string.Join("、", groups.Select((group, i) => $"{i + 1}.{group}"));
                Log.Add($"{title}：{window.Start:yyyy/M/d}〜、予算{Pounds(budget)}、順位 {summary}"
                    + $"、放出予定{leave.Count}人（うち掲載中{leave.Count(player => player.Listed)}人）");
                NegotiationLog.Record(save, today, $"windowplan:{window.Start:yyyyMMdd}", "移籍期間の計画", "移籍計画",
                    previous == null ? "作成" : "改定", summary);
            }
            Log.Add($"移籍期間の計画：見直した（{WhyRedraw(previousAny, (window.Start, window.End), today, priorityKey) ?? "作り直しの指示"}）。次の見直しは翌月");
            if (act && open) await PushSales(selling, scope);
        }
        finally { Gate.Release(); }
    }

    // a listing alone brought no bid for most of them (Tottenham): the listed are offered to the clubs too,
    // and the price asked for one who has to go comes down as the deadline nears. Those the manager wants sold are offered
    // without a listing
    static async Task PushSales(List<SquadEval.Player> selling, (string, string, DateTime?) scope)
    {
        foreach (var player in selling.Where(SdListing.MayOffer).ToList())
        {
            if (scope != Ctx.Scope) return;
            await SdListing.Push(player, scope);
        }
    }
}
