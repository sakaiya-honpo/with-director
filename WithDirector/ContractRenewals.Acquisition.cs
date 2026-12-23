using System.Globalization;

namespace WithDirector;

internal static partial class ContractRenewals
{
    // The agent laid out every demand and none was about playing time (Transfers.ScreenAgent).
    internal const string NoPlayingTimeDemand = "出場機会の要望なし";
    // the same, for a player the DoF signs as the new No.1 of his position (Verdict 「今の一番手より上」): the place the
    // DoF planned for him can be promised when the player asks for it (seen: Kayode and Urbig asked for a
    // first-team role at the contract stage although the agent had named none). The club's biggest name is not.
    internal const string NoDemandStarter = "出場機会の要望なし（SDは一番手として獲得）";
    internal const string NoDemandKeeperCover = "出場機会の要望なし（SDは控えGKとして獲得）";
    internal const string YouthApproval = "ユース育成として承認";
    internal const string FringeApproval = "トップ育成・当落線上として承認";
    internal static bool IsDevelopment(string approval) => approval is YouthApproval or FringeApproval;
    internal static bool NoDemand(string advice) => advice is NoPlayingTimeDemand or NoDemandStarter or NoDemandKeeperCover;

    // With no demand from the agent the DoF can offer a known reserve role.
    static readonly string[] ReserveRoles = { "ローテーション", "バックアッパー", "カップ戦のゴールキーパー", "カップ戦要員ゴールキーパー", "国内カップ戦要員ゴールキーパー", "大陸カップ戦要員ゴールキーパー", "控えゴールキーパー", "バックアップ",
        "スーパーサブ", "当落線上の選手", "緊急時の控え" };
    // a No.1 signing: these first, the one closest to what the player asks for
    static readonly string[] StarterRoles = { "重要な選手", "先発レギュラー", "正ゴールキーパー" };
    static readonly string[] KeeperCoverRoles = { "バックアッパー", "控えゴールキーパー", "バックアップ", "カップ戦要員ゴールキーパー",
        "カップ戦のゴールキーパー", "国内カップ戦要員ゴールキーパー", "大陸カップ戦要員ゴールキーパー", "当落線上の選手", "緊急時の控え" };
    static string[] NoDemandRoles(string advice) => advice switch
    {
        NoDemandStarter => StarterRoles.Concat(ReserveRoles).ToArray(),
        NoDemandKeeperCover => KeeperCoverRoles,
        _ => ReserveRoles,
    };

    const string StarPrefix = "最上位として承認：";
    internal static string StarApproval(string advice) => StarPrefix + advice;
    static bool IsStarApproval(string advice) => advice?.StartsWith(StarPrefix, StringComparison.Ordinal) == true;

    const string KeeperCoverPrefix = "控えGKの起用条件：";
    internal static string KeeperCoverApproval(string advice) => advice == null ? NoDemandKeeperCover : KeeperCoverPrefix + advice;

    internal static bool HasKeeperCoverRole(string advice) => KeeperCoverRoles.Any(role => MatchesAcquisitionRole(advice, role));
    const string RoleOptionsPath = "@renewalPre.AgreedPlayingTimeComponentInfo.PossibleValues";

    static IEnumerable<(string Role, double Value, string Label)> AcquisitionRoleOptions(object value)
    {
        var rows = List(value);
        for (int i = 0; rows != null && i < rows.Count; i++)
        {
            var row = Map(rows[i]);
            var option = Map(Field(row, "RowD")) ?? row;
            var label = Display(option);
            if (Field(option, "ptvl") is double number && !string.IsNullOrWhiteSpace(label))
                yield return (PlayingTimeRoles.Normalize(label), number, label);
        }
    }

    // Agent advice is prose. Map only roles whose corresponding FM dropdown label is known.
    internal static bool MatchesAcquisitionRole(string advice, string role)
    {
        if (advice == FringeApproval) return role == "当落線上の選手";
        if (advice == YouthApproval) return PlayingTimeRoles.IsProspect(role);
        // a role below star he asks for himself is less than what was approved
        if (IsStarApproval(advice)) return role == "スター選手" || PlayingTimeRoles.MatchesAgent(advice[StarPrefix.Length..], role);
        if (role == "スター選手") return false;
        if (NoDemand(advice)) return NoDemandRoles(advice).Contains(role);
        if (advice?.StartsWith(KeeperCoverPrefix, StringComparison.Ordinal) == true)
            return KeeperCoverRoles.Contains(role) && PlayingTimeRoles.MatchesAgent(advice[KeeperCoverPrefix.Length..], role);
        return PlayingTimeRoles.MatchesAgent(advice, role);
    }

    // the player's age from the contract session's ids (context and person), null when it cannot be read
    static async Task<double?> PlayerAge(string contractReference)
    {
        var ids = System.Text.RegularExpressions.Regex.Match(contractReference ?? "", @"1198877028:(\d+),.*1348825715:(\d+)");
        if (!ids.Success) return null;
        var (reply, _) = await Game.Rpc(Ref("agePlayer", $"825307168:28,1198877028:{ids.Groups[1].Value},1685218662:{ids.Groups[2].Value}"),
            Read(3, "@agePlayer.Age"));
        return Field(Map(reply.LastOrDefault()), "@agePlayer.Age") as double?;
    }

    internal static async Task<bool> HasSentAcquisitionOffer(string reference)
    {
        var buttons = await ReadStageButtons(reference);
        return buttons.Any(button => button.Label == "会話を終了")
            && !buttons.Any(button => button.Label is Confirm or Propose);
    }

    internal static async Task<bool> HasEndedAcquisitionPromises(string reference)
    {
        string preReference = PreContractReference(new Session(null, reference, null, 0));
        var pre = await ReadPreContract(preReference);
        if (Field(pre, "@renewalPre.IsWillingToEnterNegotiations") is not false
            && Field(pre, "@renewalPre.NegotiationReadOnly") is not true) return false;
        var buttons = await ReadStageButtons(preReference);
        return buttons.Count == 1 && buttons[0].Label == "会話を終了" && buttons[0].Event == 42;
    }

    internal static async Task<string> DescribeAcquisitionPreContract(string reference, string approvedPlayingTime, string group) =>
        await AcquisitionPreContractBlock(reference, approvedPlayingTime, group) ?? "予備交渉の起用条件・約束を確認済み";

    internal static async Task<string> DescribeAcquisitionActions(string reference)
    {
        var session = new Session(null, reference, null, 0);
        string pre = PreContractReference(session);
        var actions = await ReadStageButtons(pre);
        var (result, _) = await Game.Rpc(Ref("renewalPre", pre), Read(3, RoleOptionsPath));
        var roles = AcquisitionRoleOptions(Field(Map(result.LastOrDefault()), RoleOptionsPath)).Select(option => option.Role);
        var draft = await ReadDraft(session);
        return "予備交渉の操作：" + string.Join("、", actions.Select(button => $"{button.Label} (#{button.Event})"))
            + " ／ 起用候補：" + string.Join("、", roles)
            + Environment.NewLine + $"    契約下書き：週給 {draft.WageText}、満了 {draft.Term}、操作 "
            + string.Join("、", draft.Buttons.Select(button => button.Label))
            + " ／ 条項：" + string.Join("、", draft.AddOns.Select(item => $"{item.Name} = {item.Display} (£{item.Cash})"));
    }

    static async Task<string> AcquisitionPreContractBlock(string reference, string approvedPlayingTime, string roleGroup = null,
        string acceptedRole = null, Negotiation.Deal deal = null)
    {
        var pre = await ReadPreContract(PreContractReference(new Session(null, reference, null, 0)));
        var role = PlayingTimeRoles.Normalize(Display(Field(pre, "@renewalPre.AgreedPlayingTime")));
        if (string.IsNullOrWhiteSpace(role)) return "FMの予備交渉で起用区分を取得できない。";
        if (deal != null && SquadContinuity.PromiseHold(deal.Group, role, deal.ExpectedStart) is string hold) return hold;
        if (!MatchesAcquisitionRole(approvedPlayingTime, role) && role != acceptedRole)
            return $"予備交渉の起用区分「{role}」が代理人確認時の条件「{approvedPlayingTime ?? "未取得"}」と合わない。";
        return await PromiseBlock(pre, roleGroup) is string promised ? $"起用区分「{role}」。{promised}" : null;
    }

    static async Task<bool> EditableAcquisitionPromises(Dictionary<string, object> pre, string roleGroup) =>
        Field(pre, "@renewalPre.IsContractNegotiationForTransfer") is true
        && Field(pre, "@renewalPre.NegotiationReadOnly") is false
        && await PromiseBlock(pre, roleGroup) == null;

    // goals a season the DoF costs a goal bonus at, by position group: the high end of a regular's output there, so the
    // clause is never under-costed (Futkeu, Hamburg, the first 得点ボーナス)
    static double SeasonGoals(string group) => group switch
    {
        "ST" => 15, "AM" or "W" or "WM" => 8, "CM" or "DM" or "MF" => 4, "GK" => 0, _ => 2,
    };

    static (double Cost, string Hold) AcquisitionAddOnCost(IEnumerable<AddOn> addOns, double days, double agreedFee, double weeklyWageGbp = 0,
        string group = null)
    {
        double years = days / 365.25;
        double matches = Math.Round(years * 30, MidpointRounding.AwayFromZero);
        double cost = 0, resaleShare = 0;
        double? minimumRelease = null;
        bool hasResaleShare = false;
        foreach (var item in addOns)
        {
            if (SquadRights.ReleaseBlock(SquadRights.Current, item.Name) is string blocked) return (0, blocked);
            if (item.Name == "次回売却時の支払い率")
            {
                string rate = item.Display?.Trim();
                if (hasResaleShare || rate == null || !rate.EndsWith('%')
                    || !double.TryParse(rate[..^1], NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out resaleShare)
                    || resaleShare is < 0 or > 100 || !double.IsFinite(resaleShare))
                    return (0, "次回売却時の支払い率を確認できない。");
                hasResaleShare = true;
                continue;
            }
            // a clause given as a rate, not an amount (「毎年の昇給 10%」 held Simons until his talks lapsed, Leverkusen):
            // costed on his wage instead of waiting for an amount that never comes
            if (item.Cash is not double && item.Name is string rateName && Rate(item.Display) is double pct)
            {
                if (rateName.Contains("減給")) continue; // a cut costs the club nothing
                if (rateName.Contains("昇給"))
                {
                    if (weeklyWageGbp <= 0) return (0, $"条項の費用を見積もれない（週給未確認）：{rateName}。");
                    int whole = (int)Math.Ceiling(years);
                    double yearly = weeklyWageGbp * 52;
                    // 毎年の昇給 compounds each contract year; any other rise is costed as if it applied for the whole term
                    cost += rateName.Contains("毎年")
                        ? Enumerable.Range(1, Math.Max(0, whole - 1)).Sum(y => yearly * (Math.Pow(1 + pct / 100, y) - 1))
                        : yearly * years * pct / 100;
                    continue;
                }
            }
            if (item.Cash is not double cash || cash < 0 || !double.IsFinite(cash))
                return (0, $"条項の金額を確認待ち：{item.Name ?? "名称未確認"}。");
            // by what the clause pays for (a name list stopped every new label, 得点ボーナス on Futkeu):
            // per match, per goal, once a season (a title, a place, a qualification, an international season), once
            string name = item.Name ?? "";
            if (IsReleaseClause(name))
                minimumRelease = Math.Min(minimumRelease ?? cash, cash);
            else if (name.Contains("得点"))
                cost += cash * SeasonGoals(group) * years;
            else if (name.Contains("ベンチ") || name.Contains("無失点") || name.Contains("アシスト")
                || name.Contains("出場") && !name.Contains("出場権"))
                cost += cash * matches;
            else if (name.Contains("契約金") || name.Contains("サインオン") || name.Contains("加入"))
                cost += cash;
            // anything else is costed as if it were paid every season of the contract: the most it can cost
            else cost += cash * Math.Ceiling(years);
        }
        static double? Rate(string display) => display?.Trim() is string d && d.EndsWith('%')
            && double.TryParse(d[..^1], NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var v) && v is >= 0 and <= 100 ? v : null;
        if (minimumRelease is double release && release * (1 - resaleShare / 100) < agreedFee)
            return (0, "解除条項の手取りがクラブ間で合意した移籍金を下回る。");
        return (cost, null);
    }

    // FM can open the pre-contract with no role chosen (「未選択」, Kayode: the talk stopped there and the fee
    // agreement lapsed with the day). The DoF picks the role himself, from FM's list: FM's recommended one when the
    // agent's terms allow it, otherwise the first his terms allow in the DoF's order. The dropdown is written like a
    // screen does (a held binding, then the option's row; seen on a renewal pre-contract).
    static async Task<string> ChooseAcquisitionRole(string reference, Negotiation.Deal deal, Func<Task<bool>> stillEligible)
    {
        var pre = await ReadPreContract(reference);
        var current = PlayingTimeRoles.Normalize(Display(Field(pre, "@renewalPre.AgreedPlayingTime")));
        if (RoleOk(deal, current) || deal.AcquisitionPromiseProposed) return null;
        if (Field(pre, "@renewalPre.IsContractNegotiationForTransfer") is not true
            || Field(pre, "@renewalPre.NegotiationReadOnly") is not false) return null;
        var (read, _) = await Game.Rpc(Ref("renewalPre", reference), Read(3, RoleOptionsPath));
        var rows = List(Field(Map(read.LastOrDefault()), RoleOptionsPath));
        if (rows == null) return null;
        var options = new List<(int Index, string Role, bool Recommended)>();
        for (int i = 0; i < rows.Count; i++)
        {
            var option = Map(Field(Map(rows[i]), "RowD")) ?? Map(rows[i]);
            string label = Display(option);
            if (Field(option, "ptvl") is double && !string.IsNullOrWhiteSpace(label)
                && RoleOk(deal, PlayingTimeRoles.Normalize(label)))
                options.Add((i, PlayingTimeRoles.Normalize(label), label.Contains("推奨")));
        }
        if (options.Count == 0)
            return $"FMの起用区分の選択肢に、代理人確認時の条件「{deal.ApprovedPlayingTime ?? "未取得"}」に合うものがない。";
        var order = NoDemand(deal.ApprovedPlayingTime) ? NoDemandRoles(deal.ApprovedPlayingTime) : Array.Empty<string>();
        var pick = options.FirstOrDefault(option => option.Recommended);
        if (pick.Role == null)
            pick = options.OrderBy(option => Array.IndexOf(order, option.Role) is int at && at >= 0 ? at : int.MaxValue).First();
        if (!await stillEligible()) return "現在の獲得案件の契約段階を確認できない。";
        const string path = "@renewalPre.AgreedPlayingTime";
        await Game.Rpc(Ref("renewalPre", reference), new { op = "hold", path, timeout = 4 },
            new { op = "set", path, value = new { @ref = RoleOptionsPath, index = pick.Index, field = new[] { "RowD" } } },
            new { op = "wait", ms = 800 });
        var after = PlayingTimeRoles.Normalize(Display(Field(await ReadPreContract(reference), path)));
        if (after != pick.Role) return $"起用区分「{pick.Role}」を選んだがFMに反映されない（現在「{current ?? "未取得"}」）。";
        Log.Add($"獲得契約：{deal.Player}：起用区分「{current ?? "未取得"}」を「{pick.Role}」にした"
            + (pick.Recommended ? "（FMの推奨で、代理人の条件に合う）。" : $"（代理人の条件「{deal.ApprovedPlayingTime}」に合う区分）。"));
        return null;
    }

    // The role written into the dropdown changes only what this app's reads see: an action sent in a later request
    // carried FM's own role (Musah, Crystal Palace: 「バックアッパー」 chosen, 「重要な選手」 proposed, and
    // the talks held until the window closed; the same as the recruitment focus conditions). So the role
    // is written again, held, in the request that sends the action.
    static async Task<bool> SendWithRole(string reference, ActionButton button, string role)
    {
        var (read, _) = await Game.Rpc(Ref("renewalPre", reference), Read(3, RoleOptionsPath));
        var rows = List(Field(Map(read.LastOrDefault()), RoleOptionsPath));
        int index = -1;
        for (int i = 0; rows != null && i < rows.Count && role != null; i++)
        {
            var option = Map(Field(Map(rows[i]), "RowD")) ?? Map(rows[i]);
            if (Field(option, "ptvl") is double && PlayingTimeRoles.Normalize(Display(option)) == role) { index = i; break; }
        }
        if (index < 0) return await SendAction(reference, button);
        const string path = "@renewalPre.AgreedPlayingTime";
        var ops = new List<object>
        {
            Ref("renewalPre", reference), new { op = "hold", path, timeout = 4 },
            new { op = "set", path, value = new { @ref = RoleOptionsPath, index, field = new[] { "RowD" } } },
            new { op = "wait", ms = 800 },
        };
        ops.AddRange(ActionOps(reference, button));
        var (result, _) = await Game.Rpc(ops.ToArray());
        return result.ElementAtOrDefault(8) is true;
    }

    // The agent answered with a role above the DoF's:
    // the DoF proposes his own role again, once a game day, on deadline day at every answer (there is no day after it,
    // and the talks lapsed with one proposal sent). After as many answers as his
    // persistence allows (SdJudgement.Rounds, one more than his extra rounds) he takes the player's role only for one he
    // would have given it anyway (a star candidate: at least the best of the squad; or a player above the current first
    // choice), and otherwise ends the talks. null = the role is taken, the talks go on.
    static async Task<string> AnswerHigherRole(string reference, string contractReference, Negotiation.Deal deal, string role,
        Func<Task<bool>> stillEligible, Func<bool, bool> recordPromiseAction)
    {
        string asked = $"代理人が起用区分「{role ?? "未取得"}」で返答した（SDの条件 {deal.ApprovedPlayingTime ?? "未取得"}）";
        if (Ctx.CurrentGameDay is not DateTime today) return asked + "。日付を確認できない";
        if (RefusalCounts(deal, today, ClubContext.DaysToClose == 0))
        {
            deal.AcquisitionRoleRefusals++;
            deal.AcquisitionRoleRefusalDay = today.Date;
        }
        else if (deal.AcquisitionPromiseProposed) return asked + $"。今日は提案し直し済み（{deal.AcquisitionRoleRefusals}回目）";
        int tolerated = 1 + SdJudgement.Current.Rounds;
        if (deal.AcquisitionRoleRefusals > tolerated)
        {
            if (!IsDevelopment(deal.ApprovedPlayingTime) && await WorthHisRole(contractReference, role) is string why)
            {
                deal.AcceptedRole = role;
                Log.Add($"獲得契約：{deal.Player}：{asked}。{deal.AcquisitionRoleRefusals}回同じ返答、{why}ので選手の要求を受け入れる");
                return null;
            }
            var cancel = (await ReadStageButtons(reference)).FirstOrDefault(button => button.Label == "交渉中止" && button.Event == 42);
            if (cancel == null) return asked + $"。{deal.AcquisitionRoleRefusals}回目なので交渉を終えるが、FMに交渉中止の操作がない";
            if (!await stillEligible() || !recordPromiseAction(true)) return asked + "。交渉中止の前に案件を確認できない";
            return await SendAction(reference, cancel)
                ? asked + $"。{deal.AcquisitionRoleRefusals}回同じ返答で、スター候補でも一番手以上でもないので交渉を中止（破断）。FMの結果を照合待ち"
                : asked + "。交渉中止の送信結果を照合待ち";
        }
        // propose his own role again: the role is chosen anew and sent with the proposal in one request
        deal.AcquisitionPromiseProposed = false;
        if (await ChooseAcquisitionRole(reference, deal, stillEligible) is string block)
        {
            deal.AcquisitionPromiseProposed = true;
            return asked + "。提案し直せない：" + block;
        }
        var proposal = (await ReadStageButtons(reference)).SingleOrDefault(button => button.Label == "約束を提案" && button.Event == 20);
        string mine = PlayingTimeRoles.Normalize(Display(Field(await ReadPreContract(reference), "@renewalPre.AgreedPlayingTime")));
        if (proposal == null || !MatchesAcquisitionRole(deal.ApprovedPlayingTime, mine))
        {
            deal.AcquisitionPromiseProposed = true;
            return asked + $"。FMに提案し直す操作がない（{deal.AcquisitionRoleRefusals}回目、{tolerated}回を超えたら判断）";
        }
        if (!await stillEligible() || !recordPromiseAction(false)) { deal.AcquisitionPromiseProposed = true; return asked + "。提案し直す前に案件を確認できない"; }
        if (!await SendWithRole(reference, proposal, mine)) return asked + "。提案し直した結果を照合待ち";
        return asked + $"。起用区分「{mine}」で提案し直した（{deal.AcquisitionRoleRefusals}回目、{tolerated}回を超えたらスター候補などのみ受け入れ、他は交渉中止）";
    }

    // one answer a game day is counted; on deadline day every answer to a proposal sent
    internal static bool RefusalCounts(Negotiation.Deal deal, DateTime today, bool deadlineDay)
        => deal.AcquisitionRoleRefusalDay?.Date != today.Date || deadlineDay && deal.AcquisitionPromiseProposed;

    internal static void RoleAgreed(Negotiation.Deal deal)
    {
        deal.AcquisitionRoleRefusals = 0;
        deal.AcquisitionRoleRefusalDay = null;
        deal.AcquisitionPromiseProposed = false;
    }

    // Talks that ended over the money count once a game day, on deadline day each time. Past the DoF's persistence he ends
    // them, and the position is open to the next candidate.
    internal static bool CountContractRefusal(Negotiation.Deal deal, DateTime today, bool deadlineDay)
    {
        if (deal.ContractRefusalDay?.Date != today.Date || deadlineDay)
        {
            deal.ContractRefusals++;
            deal.ContractRefusalDay = today.Date;
        }
        return ContractRefusalsSpent(deal);
    }

    static bool ContractRefusalsSpent(Negotiation.Deal deal) => deal.ContractRefusals > 1 + SdJudgement.Current.Rounds;

    static async Task<string> ContractRefused(Session session, Negotiation.Deal deal, string result,
        Func<Task<bool>> stillEligible, Func<bool, bool> recordPromiseAction, Action holdForToday)
    {
        if (Ctx.CurrentGameDay is not DateTime today) return result;
        bool deadline = ClubContext.DaysToClose == 0;
        if (CountContractRefusal(deal, today, deadline))
            return await BreakOffContract(session, deal, stillEligible, recordPromiseAction)
                ?? result + $"{deal.ContractRefusals}回合意できないので、次に交渉中止の操作が出た時に終える";
        if (!deadline) holdForToday();
        return result + $"契約で合意できないのは{deal.ContractRefusals}回目、{1 + SdJudgement.Current.Rounds}回を超えたら交渉中止";
    }

    // null when FM shows no way to end the talks at this stage
    static async Task<string> BreakOffContract(Session session, Negotiation.Deal deal, Func<Task<bool>> stillEligible,
        Func<bool, bool> recordPromiseAction)
    {
        string pre = PreContractReference(session);
        static ActionButton Cancel(IEnumerable<ActionButton> buttons)
            => buttons.FirstOrDefault(button => button.Label == "交渉中止" && button.Event == 42);
        string reference = session.Reference;
        var cancel = Cancel((await ReadDraft(session)).Buttons);
        if (cancel == null) (reference, cancel) = (pre, Cancel(await ReadStageButtons(pre)));
        if (cancel == null) return null;
        if (!await stillEligible() || !recordPromiseAction(true)) return "契約条件が合わない。交渉中止の前に案件を確認できない";
        return await SendAction(reference, cancel)
            ? $"契約条件で{deal.ContractRefusals}回合意できず、交渉を中止。FMの結果を照合待ち" : "交渉中止の送信結果を照合待ち。";
    }

    // why the DoF would give him the role he asks, or null: a star candidate, or a player above the current first choice
    static async Task<string> WorthHisRole(string contractReference, string role)
    {
        var id = System.Text.RegularExpressions.Regex.Match(contractReference ?? "", @"1348825715:(\d+)");
        if (!id.Success || await Transfers.TargetFor(long.Parse(id.Groups[1].Value)) is not { } target) return null;
        if (SquadContinuity.PromiseHold(Transfers.OfferGroup(target.Player.Position), role) != null) return null;
        if (Transfers.FitsStarPromise(target.Player.CaLo)) return "スター選手候補（SDの評価でチーム最上位）な";
        if (role != "スター選手" && Verdict.AsStarter(target.Verdict?.Reason))
            return "SDの評価で今の一番手より上な";
        return null;
    }

    static bool RoleOk(Negotiation.Deal deal, string role)
        => SquadContinuity.PromiseHold(deal.Group, role, deal.ExpectedStart) == null
            && (MatchesAcquisitionRole(deal.ApprovedPlayingTime, role) || role != null && role == deal.AcceptedRole);

    static async Task<string> PrepareAcquisitionPromises(Session session, Negotiation.Deal deal,
        Func<Task<bool>> stillEligible, Func<bool, bool> recordPromiseAction)
    {
        string reference = PreContractReference(session);
        if (ContractRefusalsSpent(deal))
            return await BreakOffContract(session, deal, stillEligible, recordPromiseAction)
                ?? $"契約条件で{deal.ContractRefusals}回合意できないので、次に交渉中止の操作が出た時に終える";
        if (await ChooseAcquisitionRole(reference, deal, stillEligible) is string roleBlock) return roleBlock;
        var buttons = await ReadStageButtons(reference);
        var proposal = buttons.SingleOrDefault(button => button.Label == "約束を提案" && button.Event == 20);
        bool canFinalize = buttons.Count(button => button.Label == "約束の最終決定" && button.Event == 41) == 1;
        if (proposal == null && !canFinalize) return null;
        var pre = await ReadPreContract(reference);
        var role = PlayingTimeRoles.Normalize(Display(Field(pre, "@renewalPre.AgreedPlayingTime")));
        bool roleMatches = RoleOk(deal, role);
        if (proposal == null && roleMatches) return null;
        if (!await stillEligible()) return "現在の獲得案件の契約段階を確認できない。";
        if (!await EditableAcquisitionPromises(pre, session.RolePromiseGroup)) return "予備交渉の編集可否と約束を確認待ち。";
        if (proposal != null && deal.AcquisitionPromiseProposed)
        {
            if (deal.AcquisitionPromiseEndAttempted) return "起用条件が合わず交渉中止。FMの結果を照合待ち。";
            var (response, _) = await Game.Rpc(Ref("renewalPre", reference), Read(3, RoleOptionsPath));
            var allowed = AcquisitionRoleOptions(Field(Map(response.LastOrDefault()), RoleOptionsPath)).ToList();
            if (allowed.Count != 1 || allowed[0].Role != role || RoleOk(deal, role))
                return "予備交渉の提案済み。代理人の返答・新しい条件を確認待ち。";
            // only his role is left to choose: nothing to propose again, so he is taken only where he is worth it
            if (!IsDevelopment(deal.ApprovedPlayingTime) && await WorthHisRole(session.Reference, role) is string worth)
            {
                deal.AcceptedRole = role;
                Log.Add($"獲得契約：{deal.Player}：代理人が起用区分「{role}」のみを求めた。{worth}ので選手の要求を受け入れる");
                // his role is proposed in turn (the proposal is sent again, this time in his role)
                deal.AcquisitionPromiseProposed = false;
                return await PrepareAcquisitionPromises(session, deal, stillEligible, recordPromiseAction);
            }
            var cancel = (await ReadStageButtons(reference)).SingleOrDefault(button => button.Label == "交渉中止" && button.Event == 42);
            if (cancel == null || !await stillEligible() || !recordPromiseAction(true))
                return $"代理人の起用条件「{role}」がSDの条件と合わない。FMで交渉中止を確認待ち。";
            var sent = await SendAction(reference, cancel);
            return sent ? $"代理人が起用区分「{role}」のみを求めたため交渉を中止。FMの結果を照合待ち。"
                : "交渉中止の送信結果を照合待ち。";
        }
        if (!roleMatches)
        {
            // Urbig's draft returned the edited role, but FM finalized the original role on the same offer.
            if (await AnswerHigherRole(reference, session.Reference, deal, role, stillEligible, recordPromiseAction) is string answer) return answer;
            roleMatches = true;
        }

        // The finalization action belongs to OpenNegotiation, which checks the role and promises again.
        if (proposal == null) return null;

        if (!await stillEligible()) return "予備交渉の提案前に案件を確認できない。";
        if (await AcquisitionPreContractBlock(session.Reference, deal.ApprovedPlayingTime, session.RolePromiseGroup, deal.AcceptedRole, deal) is string block) return block;
        pre = await ReadPreContract(reference);
        buttons = await ReadStageButtons(reference);
        proposal = buttons.SingleOrDefault(button => button.Label == "約束を提案" && button.Event == 20);
        if (proposal == null || !await EditableAcquisitionPromises(pre, session.RolePromiseGroup)) return "予備交渉の提案条件が変わった。再評価待ち。";
        if (!recordPromiseAction(false)) return "予備交渉の送信記録を保存できない。";
        if (!await SendWithRole(reference, proposal, PlayingTimeRoles.Normalize(Display(Field(pre, "@renewalPre.AgreedPlayingTime")))))
            return "予備交渉を提案した結果を照合待ち。";
        Log.Add($"獲得契約：{deal.Player}：予備交渉の条件を提案。");
        buttons = await ReadStageButtons(reference);
        return buttons.Any(button => button.Label is "約束の最終決定" or "契約の交渉")
            ? null : "予備交渉の提案済み。代理人の返答・新しい条件を確認待ち。";
    }

    internal static async Task<string> OfferForAcquisition(Negotiation.Deal deal, string reference,
        Func<Task<bool>> stillEligible, Func<string, bool> record, Func<bool, bool> recordPromiseAction, Action holdCostForToday,
        Func<double, Task<string>> checkDirectUpfront = null)
    {
        if (!await NegotiationGate.WaitAsync(0)) return "ほかの契約交渉中。";
        try
        {
            if (IsStarApproval(deal.ApprovedPlayingTime) && !Transfers.FitsStarPromise(deal.ApprovedStarLevel))
                return "スター選手として現在のチーム最上位になる根拠を再確認できない。提示は保留。";
            var session = new Session(null, reference, null, 0) { RolePromiseGroup = deal.Group };
            bool RoleAllowed(string role) => RoleOk(deal, role);
            async Task<string> Check()
            {
                if (!Transfers.AcquisitionEnabled
                    || !await stillEligible()) return "現在の獲得案件の契約段階を確認できない。";
                return await AcquisitionPreContractBlock(reference, deal.ApprovedPlayingTime, deal.Group, deal.AcceptedRole, deal);
            }
            if (!Transfers.AcquisitionEnabled) return "獲得の自動対応を確認できない。";
            if (await PrepareAcquisitionPromises(session, deal, stillEligible, recordPromiseAction) is string preparation) return preparation;
            if (await Check() is string block) return block;
            double? age = await PlayerAge(reference);
            if (age is not > 0 && BoardPolicy.Current.Caps.Any(cap => cap.Hard))
                return "年齢を取得できないため役員会の契約期間上限を確認待ち。";
            string unaffordable = null;
            async Task<string> CheckCost(Draft draft)
            {
                // The contract is on the table, so his playing time is agreed: the refusals before it are settled. FM opens
                // the next talks with its own role again, which is no new refusal.
                RoleAgreed(deal);
                // the board's cap on contract length for his age (a line from 重要度 4)
                if (ContractDays(draft, Ctx.CurrentGameDay) is double days && BoardPolicy.ContractBlock(age, days) is string capped
                    && BoardPolicy.Current.Caps.Any(c => age >= c.FromAge && c.Hard))
                    return capped + "。";
                var cost = EstimateCost(draft, Ctx.CurrentGameDay);
                if (cost is not { HasAddOns: true } || !double.IsFinite(cost.WageGbp) || cost.WageGbp <= 0)
                    return "契約期間・週給・費用・条項を読み取れない。再確認待ち。";
                if (cost.WageGbp > deal.ApprovedContractWageGbp)
                    return unaffordable = $"契約の週給 £{cost.WageGbp:N0}がSDの上限 £{deal.ApprovedContractWageGbp.Value:N0}を超える。";
                if (checkDirectUpfront != null && await checkDirectUpfront(draft.LoyaltyGbp.Value + draft.AgentFeeGbp.Value) is string directBlock)
                    return directBlock;
                var addOnCost = AcquisitionAddOnCost(draft.AddOns, ContractDays(draft, Ctx.CurrentGameDay).Value, deal.AgreedFeeGbp.Value, cost.WageGbp,
                    deal.Group);
                if (addOnCost.Hold != null) return addOnCost.Hold;
                double total = deal.AgreedFeeGbp.Value + cost.FixedGbp + addOnCost.Cost;
                // the estimate at the club offer had the wage only, no bonuses: the DoF allows his wage tolerance over it
                // (with the exact line every 得点ボーナス stopped the contract, Futkeu)
                double allowed = deal.VerifiedEstimateGbp.Value * (1 + WageStructure.Tolerance);
                if (!double.IsFinite(total) || Math.Round(total, 2) > Math.Round(allowed, 2))
                {
                    return unaffordable = $"契約を含む総保有コスト £{total:N0}（移籍金 £{deal.AgreedFeeGbp.Value:N0}、固定 £{cost.FixedGbp:N0}、条項 £{addOnCost.Cost:N0}）が"
                        + $"提示時の見積もり £{deal.VerifiedEstimateGbp.Value:N0}の許容額 £{allowed:N0} を超える。"
                        + " FMの条項：" + string.Join("、", draft.AddOns.Select(item =>
                            $"{item.Name} {item.Display ?? (item.Cash is double cash ? $"£{cash:N0}" : "金額未確認")}")) + "。";
                }
                var money = await Finance.Read();
                if (!AcquisitionBudget.CanSpend(money) || !double.IsFinite(money.WageRoomAfterDeals)
                    || cost.WageGbp > AcquisitionBudget.For(money, deal.Group).WageForList)
                    return "現在の財政・週給枠では提示できない。";
                return AcquisitionBudget.AcquisitionCostBlock(Settings.Current.acquisitionCostLimitGbp, total,
                    Negotiation.Deals.Where(row => row != deal && (row.Active || row.Status == "合意")).Select(row => row.VerifiedEstimateGbp));
            }
            async Task<string> Submit(Draft draft)
            {
                if (await Check() is string blocked) return blocked;
                if (await CheckCost(draft) is string costBlock) return costBlock;
                var live = await ReadDraft(session);
                if (!Settled(live) || live.Wage != draft.Wage || live.EndDateCode != draft.EndDateCode
                    || live.LoyaltyGbp != draft.LoyaltyGbp || live.AgentFeeGbp != draft.AgentFeeGbp
                    || live.HasAddOns != draft.HasAddOns || !live.AddOns.SequenceEqual(draft.AddOns))
                    return "契約内容が変わった。再評価待ち。";
                var send = live.Buttons.Where(button => button.Label == Confirm && button.Event == 41).ToList();
                if (send.Count != 1 || !record(Negotiation.AwaitingContractSendConfirmation)) return "正式オファーの送信条件または保存を確認できない。";
                if (!await SendAction(reference, send[0])) return "正式オファーの送信結果を照合待ち。";
                if (!await HasSentAcquisitionOffer(reference) || !record(Negotiation.AwaitingPlayerResponse))
                    return "正式オファーの送信結果を照合待ち。";
                return $"正式オファーを送信。週給 {draft.WageText}、本人の返答待ち。";
            }

            var lines = new List<string>();
            void Say(string line) { lines.Add(line); Log.Add($"獲得契約：{deal.Player}：{line}"); }
            List<string> Stop(string line) { lines.Add(line); return lines; }
            string result = (await NegotiateTerms(session, deal.ApprovedContractWageGbp.Value, RoleAllowed, Check, Say, Stop, Submit, CheckCost)).Last();
            return result == unaffordable || result is LimitRefused or TalksClosed or RoundsSpent
                ? await ContractRefused(session, deal, result, stillEligible, recordPromiseAction, holdCostForToday) : result;
        }
        finally { NegotiationGate.Release(); }
    }
}
