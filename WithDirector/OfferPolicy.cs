namespace WithDirector;

// C: the DoF answers the bids for our players that are clearly against the club's policy, and leaves the rest to the
// manager with a recommendation. Only while the manager holds the final decision (when it is delegated, the game's own
// DoF answers). Runs every game day; what it did goes into the DoF's document as 「移籍の自動対応」.
//
// Rules (deliberately few and explainable):
//   a first-team regular (top 11 by the coaches' rating, or inside his position group's starters) → 拒否 (「主力は出さない」)
//   a loan for a young player (21 or under) outside the top 18 → 承諾を推奨 (playing time), left to the manager
//   anything else → left to the manager
// Messages: a single offer has 拒否 / 承諾 / オファーを確認 (player and club ids in the last one); a grouped message for
// one player has 「残りすべての移籍オファーを拒否」 / 承諾. The button values are read fresh each time.
internal static partial class OfferPolicy
{
    internal sealed class Decision { public Inbox.Item Item; public string Player, Verdict, Reason, Kind, LoanOffer, LoanClub; public long LoanPlayerId; public bool Act;
        public string SaleOffer; public bool SaleInstallments; public long PendingSalePlayerId;
        public string LoanSession, LoanClubName;
        public TransferOfferIdentity LoanIdentity;
        public LoanTerms LoanTerms; public bool DevelopmentLoan, PurchaseLoan; public LoanPurchaseTerms PurchaseTerms; public double? PurchaseFloor;
        // a purchase loan whose best possible price stays under this is against the sale policy: the DoF declines it
        public double? PurchaseDeclineBelow; }

    static readonly string[] RejectLabels = { "拒否", "残りすべての移籍オファーを拒否" };

    // A name match is used for display when the notice does not carry an identity.
    static string PlayerIn(Inbox.Item it, IEnumerable<string> names)
    {
        var text = (it.Title ?? "") + " " + (it.Body ?? "");
        var full = names.Where(n => !string.IsNullOrEmpty(n) && text.Contains(n, StringComparison.Ordinal)).ToList();
        if (full.Count != 0) return full.Count == 1 ? full[0] : null;
        var surnames = names.Where(n => !string.IsNullOrEmpty(n)
            && text.Contains(n.Split(' ').Last(), StringComparison.Ordinal)).ToList();
        return surnames.Count == 1 ? surnames[0] : null;
    }

    sealed record Bid(long PlayerId, string Club, string ClubRef, string Amount, bool Loan, string Activity, string OfferRef, string ContractRef, long SellerId)
    {
        internal TransferOfferIdentity Identity => new(PlayerId, Planner.Id(ClubRef), SellerId,
            TransferActivityId(OfferRef, "1768842360"));
    }
    internal static async Task<Dictionary<long, string>> ReadRenewalBidders(HashSet<long> players)
    {
        var bids = await ReadFormalBids(players);
        return bids.Select(row => (row.Key, Bid: row.Value.FirstOrDefault(bid => !bid.Loan && (bid.OfferRef != null || bid.ContractRef != null))))
            .Where(row => row.Bid != null).ToDictionary(row => row.Key, row => row.Bid.Club);
    }

    static async Task<Dictionary<long, List<Bid>>> ReadFormalBids(HashSet<long> players)
    {
        var byPlayer = new Dictionary<long, List<Bid>>();
        if (players.Count == 0) return byPlayer;
        var activity = await ReadActivityIndex();
        if (activity == null) return byPlayer;
        long ownClubId = Planner.Id(activity.Club);
        string run = $"djpq.sale{Guid.NewGuid():N}";
        foreach (var player in activity.Players.Where(player => players.Contains(player.Id)))
        {
            long playerId = player.Id;
            string entry = $"{run}.p{player.Index}";
            string offers = entry + ".Person.ActiveTransferOffersList";
            var vars = new List<Game.Var> { new() { name = entry, from = activity.Path, index = player.Index } };
            var fields = await ReadActivityPlayer(activity, player, "TransferOffers", "Person.ActiveTransferOffersList");
            if (fields?.GetValueOrDefault("Person.ActiveTransferOffersList") is not List<object> items || items.Count == 0) continue;
            var formal = ActivityOfferReferences(activity, player, fields);
            if (formal == null) continue;
            var live = new List<(long ClubId, bool Loan, LoanPhase Phase, string Ref)>();
            foreach (var reference in formal)
            {
                var state = await ReadActivityOffer(reference, "TransferOfferTypeString");
                if (state == null || state.Get("SellingClub") is not string
                    || state.Get("TransferOfferTypeString") is not string kind) break;
                live.Add((state.SellerId == ownClubId ? state.BuyerId : 0, IsLoan(kind),
                    GetLoanPhase(state.Status, state.RequiresResponse), state.Reference));
            }
            if (live.Count != formal.Count) continue;

            var bids = new List<Bid>();
            for (int j = 0; j < items.Count; j++)
            {
                if (items[j] is not Dictionary<string, object> row
                    || row.GetValueOrDefault("TItc") is not string amount
                    || row.GetValueOrDefault("TOot") is not string kind
                    || row.GetValueOrDefault("16  ") is not string clubRef) break;
                string bid = $"{run}.p{player.Index}b{j}";
                var offerVars = new List<Game.Var>(vars) { new() { name = bid, from = offers, index = j } };
                var club = await Game.Probe(new[] { bid + ".Club", bid + ".Club.Name" }, offerVars, 3);
                if (club.GetValueOrDefault(bid + ".Club") as string != clubRef
                    || club.GetValueOrDefault(bid + ".Club.Name") is not string clubName) break;
                bool loan = IsLoan(kind);
                long clubId = Planner.Id(clubRef);
                var matching = live.Where(state => clubId > 0 && state.ClubId == clubId && state.Loan == loan && state.Phase != LoanPhase.Declined).ToList();
                string offerRef = matching.Count == 1 && matching[0].Phase == LoanPhase.Pending ? matching[0].Ref : null;
                string contractRef = matching.Count == 1 && matching[0].Phase == LoanPhase.Contract ? matching[0].Ref : null;
                bids.Add(new(playerId, clubName, clubRef, amount, loan, player.Reference, offerRef, contractRef, ownClubId));
            }
            if (bids.Count == items.Count && !byPlayer.TryAdd(playerId, bids)) byPlayer[playerId] = new();
        }
        return byPlayer;
    }

    internal static async Task<List<Decision>> Review(bool act)
    {
        if (!await Ctx.Load() || Ctx.SaveKey == null || !await Ctx.MatchesLiveTeam()) return new();
        await ReconcileReplies();
        var res = await ReadTransferActivity(includeWaitingSales: true, includePendingSales: true);
        await CompareLoans(res, act && !Game.ReadOnly);
        var inbox = await Inbox.Recent();
        if (act && !Game.ReadOnly && await ResolveBlockingLoan(res, inbox)) inbox = await Inbox.List();
        res.AddRange(await ContractConcernDecisions(inbox, act));
        if (act) inbox = await Inbox.Recent();

        var squad = SquadEval.Fresh
            ? SquadEval.Last.Concat(YouthEval.AsSquad).Where(player => player.Id > 0).DistinctBy(player => player.Id).ToList()
            : new List<SquadEval.Player>();
        var byId = squad.ToDictionary(player => player.Id);
        var byName = squad.Where(player => !string.IsNullOrEmpty(player.Name)).ToLookup(player => player.Name);
        var names = byName.SelectMany(group => group.Select(player => player.Name)).ToList();
        SquadEval.Player Match(Inbox.Item item)
            => item.OfferPlayerRef > 0 ? byId.GetValueOrDefault(item.OfferPlayerRef)
                : PlayerIn(item, names) is string name ? byName[name].Single() : null;

        var notifications = inbox.Where(item => item.CanRespond && !item.Responded
            && (item.Card == 19 && item.Kind == 40 && item.Buttons.Contains("承諾")
                || item.Card == 25 && item.Kind == 23 && item.Buttons.Any(label => label.Contains("承諾", StringComparison.Ordinal)))
            && item.Buttons.Any(RejectLabels.Contains)
            && !IsLoan(item.Title))
            .Select(item => (Item: item, Player: Match(item))).ToList();
        // a player outside the first-team evaluation (a youth or reserve): the SD has nothing to judge him by, so the
        // offer goes to FM's own DoF with the notice's 「…に委任する」 button instead of being left open (a required
        // task that stops the game)
        foreach (var (item, _) in notifications.Where(row => row.Player == null && squad.Count > 0))
        {
            string delegateLabel = item.Buttons.FirstOrDefault(label => label.EndsWith("に委任する", StringComparison.Ordinal));
            if (delegateLabel == null) continue;
            var d = new Decision { Item = item, Player = item.Title, Verdict = "FMのSDに委任", Reason = "トップチームの評価に入っていない選手。判断材料がないためFMのSDに任せる" };
            if (act && !Game.ReadOnly && CanActOnSale())
                d.Reason += "（" + await Inbox.Respond(item.Id, delegateLabel, other => other.Id == item.Id) + "）";
            res.Add(d);
        }
        notifications = notifications.Where(row => row.Player != null).ToList();
        // an approach to sign him once his contract ends carries no fee: there is nothing to counter, and the SD's
        // counter stayed on hold while FM waited (Hamburg). It goes to FM's own director.
        foreach (var (item, player) in notifications.Where(row => IsPreContractApproach(row.Item)).ToList())
        {
            string delegateLabel = item.Buttons.FirstOrDefault(label => label.EndsWith("に委任する", StringComparison.Ordinal));
            if (delegateLabel == null) continue;
            var d = new Decision { Item = item, Player = player.Name, Verdict = "FMのSDに委任",
                Reason = "現行契約の満了後に加入するためのオファー。移籍金がなく対案の対象がないため、FMの担当者に任せる" };
            if (act && !Game.ReadOnly && CanActOnSale())
                d.Reason += "（" + await Inbox.Respond(item.Id, delegateLabel, other => other.Id == item.Id) + "）";
            res.RemoveAll(row => row.PendingSalePlayerId == player.Id);
            res.Add(d);
            notifications.RemoveAll(row => row.Player.Id == player.Id);
        }
        var pendingSales = res.Where(row => row.PendingSalePlayerId > 0).ToLookup(row => row.PendingSalePlayerId);
        var noticesByPlayer = notifications.ToLookup(row => row.Player.Id);
        var salePlayers = noticesByPlayer.Select(group => group.Key).Concat(pendingSales.Select(group => group.Key)).ToHashSet();
        var formal = await ReadFormalBids(salePlayers);
        foreach (long playerId in salePlayers)
        {
            if (!byId.TryGetValue(playerId, out var player)) continue;
            var group = noticesByPlayer[playerId];
            var activity = pendingSales[playerId];
            if (!formal.TryGetValue(player.Id, out var bids) || bids.Count == 0)
            {
                if (!activity.Any())
                    res.Add(new Decision { Item = group.First().Item, Player = player.Name,
                        Verdict = "SD保留（正式オファーの照合待ち）", Reason = "FMの移籍活動を確認待ち" });
                continue;
            }

            foreach (var bid in bids.Where(bid => !bid.Loan && bid.OfferRef != null).DistinctBy(bid => bid.OfferRef))
            {
                long buyer = Planner.Id(bid.ClubRef);
                var matchingActivity = activity.FirstOrDefault(row => row.SaleOffer == bid.OfferRef);
                var notification = group.FirstOrDefault(row => row.Item.OfferClubRef == buyer).Item
                    ?? group.FirstOrDefault().Item ?? matchingActivity?.Item;
                if (notification == null) continue;
                var decision = new Decision { Item = notification, Player = player.Name, SaleOffer = bid.OfferRef };
                await SaleBaseValue.Note(player); // the SD's price, kept for the window so bids do not move it
                JudgeSale(decision, player, Negotiation.MaxMoney(bid.Amount));
                decision.Reason = $"{bid.Club}。FMオファー #{TransferActivityId(bid.OfferRef, "1768842360")} {bid.Amount}。{decision.Reason}";
                await AdvanceBid(decision, bid, act && !Game.ReadOnly,
                    bids.Where(other => !other.Loan && other.OfferRef != bid.OfferRef).ToList());
                if (matchingActivity != null) res.Remove(matchingActivity);
                res.Add(decision);
            }
        }
        return res;
    }

    static bool IsPreContractApproach(Inbox.Item item)
        => item.Body?.Contains("契約の満了後に加入", StringComparison.Ordinal) == true;

    // The sale classes of the squad evaluation decide (no absolute guard on regulars):
    // the fee in the message against the SD's own price of the player (SaleValuation: FM's value, the market, his
    // contract and age), plus the five checks of a sale. A sale class's acceptance line in multiples of that price,
    // before the FFP adjustment. Contract and age are in the price itself, so the lines are plain.
    internal static double SaleLine(string sellClass) => sellClass switch
    {
        "積極売却" => 0.6, "売却推奨" => 0.9, "非売却" => 2.0, _ => 1.25,
    };

    // the DoF's negotiating counts once, in the counter's ask (SdJudgement.SaleAsk), not in the floor as well
    // (Kudus £1.72億)
    internal static double HighPriceSaleRatio(SquadEval.Player player) => SaleLine("高額なら売却");

    internal static double SaleScale => Finance.PenaltyExpected ? Finance.PenaltySaleRelief : 1;

    // this player's line: the replacement's price where one applies, and lower as the deadline nears for one who has to go
    internal static double SaleRatio(SquadEval.Player player, SaleReplacement.Plan plan = null)
    {
        double usual = plan?.Ratio ?? SaleLine(player.SellClass);
        return player.RegistrationExit
            ? RegistrationSlots.ExitRatio(usual, RegistrationSlots.DaysLeft, SdJudgement.Current.Frugal)
            : usual * (1 + SquadRights.Premium(player));
    }

    static void JudgeSale(Decision d, SquadEval.Player p, double? fee, SaleReplacement.Plan plan = null)
    {
        double value = SaleValuation.Value(p) / TransferCurrency.DisplayRate;
        // a £0 bid (no fee clause at all) is no sale: turned down, not countered (Schmidt £0 stayed 「SDが対案」 and on
        // hold day after day, Hamburg)
        double ratio = fee is double f && f > 0 && value > 0 ? f / value : -1;
        int left = p.GroupSize - 1;
        var checks = $"売却後{p.Group}は{left}人、{(p.Why.Contains("代わりがいない") ? "代わりなし" : "代わりあり")}、週給£{p.WageGbp:N0}が浮く、提示{(fee is double ff ? ff.ToString("N0") : "?")}／SD評価額{value:N0}（{(ratio > 0 ? ratio.ToString("0.00") + "倍" : "比較不可")}）";
        string V(string verdict, bool act = false) { d.Verdict = verdict; d.Act = act; return verdict; }
        double k = SaleScale;
        double highPriceCounterLine = 0.80 * k;
        // a first-team player without a stand-in is not sold under what replacing him costs
        double replacementLine = SaleValuation.ReplacementFloor(p, plan?.Covered == true) is double cost && value > 0
            ? cost / TransferCurrency.DisplayRate / value : 0;
        double Line(string sellClass) => sellClass == p.SellClass
            ? Math.Max(SaleRatio(p, plan) * k, replacementLine) : (plan?.Ratio ?? SaleLine(sellClass)) * k;
        if (p.SellClass == "売却不可") V("拒否", true);
        // every verdict ends in an answer FM accepts (a received offer is a required task that stops the game):
        // 承諾を推奨 goes on to the acceptance in AdvanceBid for every class, 対案 to the counter
        else if (ratio < 0) V("拒否", true);
        else switch (p.SellClass)
        {
            case "非売却": V(ratio >= Line("非売却") ? "承諾を推奨" : "拒否", ratio < Line("非売却")); break;
            case "売却推奨": V(ratio >= Line("売却推奨") ? "承諾を推奨" : ratio >= 0.7 * k ? "SDが対案" : "拒否", ratio < 0.7 * k); break;
            case "高額なら売却": V(ratio >= Line("高額なら売却") ? "承諾を推奨" : ratio >= highPriceCounterLine ? "SDが対案" : "拒否", ratio < highPriceCounterLine); break;
            case "積極売却": V(ratio >= Line("積極売却") ? "承諾を推奨" : "SDが対案"); break;
            default: V(ratio >= Line(p.SellClass) ? "承諾を推奨" : "拒否", ratio < Line(p.SellClass)); break; // レンタル優先の完全移籍 など
        }
        // the rule the verdict came from, in the log (Van de Ven 1.4倍 was turned down with no stated reason)
        string scale = Finance.PenaltyExpected ? $"（FFP未達で×{Finance.PenaltySaleRelief:0.0}）" : "";
        string rule = p.SellClass switch
        {
            "売却不可" => "売却不可の選手は拒否",
            "非売却" => $"非売却はSD評価額の{Line("非売却"):0.00}倍以上で承諾、未満は拒否{scale}",
            "売却推奨" => $"売却推奨はSD評価額の{Line("売却推奨"):0.00}倍以上で承諾、{0.7 * k:0.00}倍以上は対案、未満は拒否{scale}",
            "高額なら売却" => $"高額なら売却はSD評価額の{Line("高額なら売却"):0.00}倍以上で承諾、{highPriceCounterLine:0.00}倍以上は対案、未満は拒否{scale}",
            "積極売却" => $"積極売却はSD評価額の{Line("積極売却"):0.00}倍以上で承諾、未満は対案{scale}",
            _ => $"{p.SellClass}はSD評価額の{Line(p.SellClass):0.00}倍以上で承諾、未満は拒否{scale}",
        };
        if (!p.RegistrationExit && SquadRights.Premium(p) is double extra && extra > 0)
            rule += $"。{SquadRights.Explanation(p)}、売却基準に{extra:P0}上乗せ";
        if (ratio < 0) rule = "金額をSD評価額と比べられないので見送り";
        if (replacementLine > SaleRatio(p, plan) * k && p.SellClass != "売却不可") rule += "（代役の費用を下回らない線）";
        if (p.RegistrationExit)
            rule += "。大会登録の枠を超えるので放出する選手"
                + (RegistrationSlots.DaysLeft is int days ? $"（締切まであと{days}日。近づくほど承諾の線を下げる）" : "");
        d.Reason = $"{p.SellClass}（{p.Role}、{p.Age}歳）。{checks}。判断基準：{rule}"
            + (plan == null ? "" : $"。{plan.Reason}") + $"。{SaleValuation.Describe(p)}";
    }

    // Daily: act only when the manager holds the final decision and the setting is on.
    static (string Club, DateTime? Day, string Content)? _lastReport;

    internal static async Task<List<string>> Daily()
    {
        bool act = Settings.Current.autoReject && Settings.Current.finalDecision != "delegate";
        var ds = await Review(act);
        var lines = ds.Select(d => $"{d.Player}：{d.Verdict}（{d.Reason}）—「{d.Item.Title}」").ToList();
        foreach (var decision in ds)
        {
            long offer = TransferActivityId(decision.LoanOffer ?? decision.SaleOffer, "1768842360");
            string id = offer > 0 ? $"incoming:{offer}" : $"notice:{decision.Item.Id}:{decision.Player}";
            string kind = decision.Kind ?? (decision.PurchaseLoan ? "買取条件付き貸出"
                : decision.LoanOffer != null || IsLoan(decision.Item.Title) ? "貸出"
                : decision.SaleInstallments ? "売却（分割払い付き）" : "売却");
            NegotiationLog.Record(id, decision.Player, kind, decision.Verdict, decision.Reason);
        }
        var report = (Ctx.SaveKey, Ctx.CurrentGameDay, string.Join("\n", lines));
        if (lines.Count > 0 && _lastReport != report)
        {
            _lastReport = report;
            foreach (var l in lines) Log.Add("移籍：" + l);
        }
        if (lines.Count == 0) _lastReport = null;
        return lines;
    }

    // Between game days the 15-second timer used to run the whole review every time, which in a transfer window means
    // hundreds of round trips that keep the game's single main thread busy. Now it runs only when something it looks at
    // changed (messages waiting, offer activity, required tasks), or after a quiet spell as a safety net.
    static string _tickPrint;
    static DateTime _tickAt = DateTime.MinValue;
    const double TickFallbackSeconds = 600; // was 45: the whole review every 45 s kept FM busy for nothing

    static async Task<string> TickPrint()
    {
        var (r, _) = await Game.Rpc(
            new { op = "len", path = "human.Club.MainTeam.Manager.ManagerAllAgendaTasks" },
            new { op = "len", path = "human.Club.MainTeam.Manager.ManagerNextMatchTasks" },
            new { op = "len", path = "human.Club.TransferActivity.TransferActivityPlayerListAll" },
            new { op = "read", timeout = 3, paths = new[] { OutgoingTransferActivity,
                "human.Club.TransferActivity.TransferOffersRequireResponseCountAll",
                "game.ImmediateUserRequiredTask", "game.FutureUserRequiredTask" } });
        return r.Count < 4 ? null : System.Text.Json.JsonSerializer.Serialize(r, Game.Json);
    }

    // the day's run reads everything itself: note what FM showed before it, so the next tick waits for a change
    internal static async Task TickSeen()
    {
        _tickPrint = await TickPrint();
        _tickAt = DateTime.UtcNow;
    }

    // look again at the next tick although nothing seems to have changed
    internal static void Recheck()
    {
        _tickPrint = null;
        Inbox.MarkDirty();
    }

    // a change in the transfers, without the time fallback (the day's check, RefreshAll). The agenda and the match tasks
    // are left out: they change every day (press, matches) and made every day a 「変化あり」 day of 7 s.
    static string _dayPrint;
    static bool s_dayPrintRestored;
    internal static async Task<bool> Changed()
    {
        var (r, _) = await Game.Rpc(
            new { op = "len", path = "human.Club.TransferActivity.TransferActivityPlayerListAll" },
            new { op = "read", timeout = 3, paths = new[] { OutgoingTransferActivity,
                "human.Club.TransferActivity.TransferOffersRequireResponseCountAll",
                "game.ImmediateUserRequiredTask", "game.FutureUserRequiredTask" } });
        string print = r.Count < 2 ? null : System.Text.Json.JsonSerializer.Serialize(r, Game.Json);
        // a restarted app compares with the print its last finished run of this FM day took (before that run's work):
        // the same print means nothing new to answer, and the offers and departures are not read again
        // not while FM is stopped on a message: what the last run held back is tried again (Madjo's reply, held by a
        // fault, stayed unanswered after the fixed app restarted, Tottenham)
        bool stopped = (r.ElementAtOrDefault(1) as Dictionary<string, object>)?.GetValueOrDefault("game.FutureUserRequiredTask")
            is Dictionary<string, object> task && task.GetValueOrDefault("110 ") is string news
            && news.StartsWith("NewsItemReference[", StringComparison.Ordinal);
        if (_dayPrint == null && !s_dayPrintRestored && !stopped)
        {
            s_dayPrintRestored = true;
            _dayPrint = RestartState.Get<string>("dayPrint");
            if (print != null && print == _dayPrint) Log.Add("再起動前と同じFMの状態（移籍の動き・要対応）：今日の返答と放出の確認は済んでいるので読み直さない");
        }
        bool changed = print == null || print != _dayPrint;
        _dayPrint = print;
        if (changed) Inbox.MarkDirty();
        return changed;
    }

    // after a day's run finished: what it started from is kept for a restart on the same FM day. A weekly round does not
    // take the print, so it is dropped and a restart that day reads everything again.
    internal static void KeepDayPrint(bool taken) => RestartState.Put("dayPrint", taken ? _dayPrint : null);

    internal static async Task<bool> TickDue()
    {
        var print = await TickPrint();
        bool changed = print == null || print != _tickPrint;
        if (changed) Inbox.MarkDirty();
        if (!changed && (DateTime.UtcNow - _tickAt).TotalSeconds <= TickFallbackSeconds) return false;
        // keep the print from before the replies are dealt with: whatever FM sends meanwhile differs from it and is read
        // at the next tick. Taken afterwards it swallowed a club's immediate answer to our counter, which then waited
        // for some other change (Chevalier/PSG, 3.5 minutes)
        _tickPrint = print;
        _tickAt = DateTime.UtcNow;
        return true;
    }

}
