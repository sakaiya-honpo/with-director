namespace WithDirector;

internal static partial class OfferPolicy
{
    const string ContractConcernKind = "契約要望";
    const string ContractConcernTitle = "が個人的な問題に関する話し合いを希望";
    const string OpenAttempt = "面談の開始を照合待ち", ReplyAttempt = "返答を照合待ち";
    static readonly SemaphoreSlim ContractConcernGate = new(1, 1);

    internal static bool IsContractConcern(Inbox.Item item)
        => item is { Id: > 0, Card: 388, Kind: 1, CanRespond: true, Responded: false, OfferPlayerRef: > 0 }
            && item.Title?.EndsWith(ContractConcernTitle, StringComparison.Ordinal) == true
            && item.Body?.Contains("契約条件の改善交渉開始について話し合いたい", StringComparison.Ordinal) == true;

    internal static Decision AssessContractConcern(Inbox.Item item, SquadEval.Player player, bool renewalAllowed)
    {
        string playerName = player?.Name ?? item.Title[..^ContractConcernTitle.Length];
        var decision = new Decision { Item = item, Player = playerName, Kind = ContractConcernKind };
        if (player?.Id != item.OfferPlayerRef || ContractRenewals.Plan(new[] { player }).SingleOrDefault() is not { } review)
        {
            decision.Verdict = "SD保留";
            decision.Reason = "同じ選手の契約評価を確認できない";
            return decision;
        }

        decision.Verdict = review.Renew ? "SDは契約見直しを推奨"
            : player.Contract.StartsWith("延長しない", StringComparison.Ordinal) ? "SDは更新見送りを推奨"
            : player.Contract.StartsWith("現契約を維持", StringComparison.Ordinal) ? "SDは現契約の維持を推奨" : "SDは契約判断を保留";
        decision.Reason = review.Renew
            ? $"{player.Contract}。{(renewalAllowed ? "更新交渉の許可あり。条件を確認してから進める" : "更新交渉の許可待ち。選手には交渉開始を約束しない")}"
            : player.Contract;
        return decision;
    }

    internal static string ContractConcernChoice(SquadEval.Player player, bool allowed, double? wageRoom)
    {
        if (player?.Contract == null) return null;
        if (player.Contract.StartsWith("現契約を維持", StringComparison.Ordinal) && player.YearsLeft > 2)
            return "keep_contract";
        if (!ContractRenewals.Plan(new[] { player }).Any(row => row.Renew)) return null;
        if (wageRoom is <= 0) return "no_wage_room";
        // the player asking for talks reopens them: the retry wait after the last try does not hold back a permitted renewal
        // (許可しているのにオファーせず選手が不満)
        return allowed && wageRoom is > 0 && ContractRenewals.PermittedCeiling(player) >= player.WageGbp && player.WageGbp > 0
            ? "talk_soon" : null;
    }

    static bool ContractConcernEnabled => !Game.ReadOnly && Settings.Current.autoReject
        && Settings.Current.finalDecision != "delegate";

    static async Task<List<Decision>> ContractConcernDecisions(IEnumerable<Inbox.Item> items, bool act)
    {
        var decisions = new List<Decision>();
        var scope = Ctx.Scope;
        foreach (var item in items.Where(IsContractConcern).DistinctBy(item => item.Id))
        {
            if (scope != Ctx.Scope) break;
            var player = SquadEval.AbilitiesReady ? SquadEval.Find(item.OfferPlayerRef) : null;
            bool allowed = Settings.Current.RenewalPermitted(item.OfferPlayerRef);
            var decision = AssessContractConcern(item, player, allowed);
            decisions.Add(decision);
            if (act && ContractConcernEnabled && player != null && await ContractConcernGate.WaitAsync(0))
            {
                try { await AnswerContractConcern(decision, player); }
                finally { ContractConcernGate.Release(); }
            }
        }
        return decisions;
    }

    static async Task AnswerContractConcern(Decision decision, SquadEval.Player player)
    {
        var scope = Ctx.Scope;
        if (scope.Save is not string save || scope.Day is not DateTime day) return;
        var item = decision.Item;
        string key = $"contract-concern:{item.Id}:{player.Id}";
        string name = player.Name;
        var previous = NegotiationLog.Find(save, key);
        if (previous?.Result is ReplyAttempt or "面談に返答済み" or "FMで返答の結果を確認")
        {
            decision.Verdict = previous.Result;
            decision.Reason = previous.Reason;
            return;
        }

        async Task<string> Choose()
        {
            if (!SquadEval.AbilitiesReady || scope != Ctx.Scope || !ContractConcernEnabled
                || Ctx.RosterReference(player.Id) == null || Departures.Gone(player.Id) || LoanReview.StillOnLoan(player.Id)) return null;
            double? wageRoom = null;
            if (ContractRenewals.Plan(new[] { player }).Any(row => row.Renew))
            {
                var money = await Finance.Read();
                if (scope != Ctx.Scope) return null;
                if (money.Known && double.IsFinite(money.WageRoomAfterDeals))
                    wageRoom = money.WageRoomAfterDeals <= 0 || money.PassingFfp ? money.WageRoomAfterDeals : null;
            }
            return ContractConcernChoice(player, Settings.Current.RenewalPermitted(player.Id), wageRoom);
        }

        string choice = await Choose();
        if (choice == null || !await ContractRenewals.CurrentTermsReady(player.Id) || scope != Ctx.Scope) return;
        var current = await Game.ContractConversation(name);
        if (scope != Ctx.Scope) return;
        if (current == null)
        {
            decision.Reason += "。FMの会話中継を確認待ち";
            return;
        }
        if (current.status == "closed" && previous == null && item.Reference != null)
        {
            var labels = item.Buttons.Where(value => value.EndsWith("と新契約について協議", StringComparison.Ordinal)).Take(2).ToList();
            if (labels.Count != 1) return;
            string label = labels[0];
            NegotiationLog.Record(save, day, key, name, ContractConcernKind, OpenAttempt, label);
            if (NegotiationLog.Find(save, key)?.Result != OpenAttempt) return;
            await Inbox.Respond(item.Id, label, fresh => ContractConcernEnabled && scope == Ctx.Scope
                && IsContractConcern(fresh) && fresh.Reference == item.Reference && fresh.OfferPlayerRef == player.Id);
            current = await Game.ContractConversation(name);
        }
        if (current?.status != "open" || current.choices == null || !current.choices.Contains(choice))
        {
            if (current != null) decision.Reason += "。FMで対応できる返答を確認待ち";
            return;
        }
        if (!await Ctx.Load() || !await Ctx.MatchesLiveTeam() || scope != Ctx.Scope || await Choose() != choice
            || await Inbox.ReadResponseState(item) != false || scope != Ctx.Scope) return;
        int index = Array.IndexOf(current.choices, choice);
        string text = current.text?.ElementAtOrDefault(index) ?? choice;
        NegotiationLog.Record(save, day, key, name, ContractConcernKind, ReplyAttempt, text);
        if (NegotiationLog.Find(save, key)?.Result != ReplyAttempt) return;
        var sent = await Game.ContractConversation(name, choice);
        decision.Verdict = "FMで返答の結果を確認";
        decision.Reason = text;
        if (sent?.status == "clicked" && scope == Ctx.Scope)
        {
            for (int attempt = 0; attempt < 3 && scope == Ctx.Scope; attempt++)
            {
                await Task.Delay(500);
                if (await Inbox.ReadResponseState(item) != true) continue;
                decision.Verdict = "面談に返答済み";
                break;
            }
        }
        NegotiationLog.Record(save, day, key, name, ContractConcernKind, decision.Verdict, decision.Reason);

        if (choice != "talk_soon" || decision.Verdict != "面談に返答済み" || scope != Ctx.Scope || !ContractConcernEnabled
            || !Settings.Current.RenewalPermitted(player.Id) || await ManagerReview.CurrentSession() is not string session) return;
        // once per request (the key above), not held by the retry wait: a promised talk has to happen
        if (scope != Ctx.Scope) return;
        Settings.Current.MarkRenewalTried(player.Id, day);
        Settings.Save();
        string renewal = await ManagerReview.ExecuteCareer(save, day, session,
            new ManagerReview.Proposal("延長", player.Id, name, player.Contract), Log.Add);
        Log.Add($"契約要望後の延長交渉：{name}：{renewal}");
        NegotiationLog.Record(save, day, $"renewal:{player.Id}", name, "契約延長", "面談後の交渉結果", renewal);
    }
}
