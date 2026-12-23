namespace WithDirector;

internal static class ManagerReview
{
    internal sealed record Proposal(string Kind, long PlayerId, string Name, string Reason);
    internal static List<Proposal> SquadProposals(List<SquadEval.Player> squad)
    {
        var proposals = squad.Where(p => p.Id > 0 && p.SellClass is "積極売却" or "売却推奨")
            .Select(p => new Proposal("売却", p.Id, p.Name, string.Join("。", p.Why.Prepend($"{p.SellClass}。{p.Role}・{p.Group} {p.GroupRank}/{p.GroupSize}"))))
            .ToList();
        proposals.AddRange(ContractRenewals.Plan(squad).Where(row => row.Renew).Select(RenewalProposal));
        return proposals;
    }

    internal static async Task<string> CurrentSession()
    {
        var (result, _) = await Game.Rpc(new { op = "read", timeout = 2, paths = new[] { "human" } });
        return (result.FirstOrDefault() as Dictionary<string, object>)?.GetValueOrDefault("human") as string;
    }

    internal static async Task<string> ExecuteSale(string club, DateTime day, string expectedSession, Proposal proposal, bool offer)
    {
        if (proposal.Kind != "売却") return "売却提案を選ぶ。";
        if (Game.ReadOnly) return "読み取り専用。実行は保留。";
        if (await CheckSession(club, day, expectedSession) is string block) return block;
        var squad = await SquadEval.Read();
        if (!SquadProposals(squad).Contains(proposal)) return "売却候補かSDの理由が変わった。提案を読み直す。";
        if (await CheckSession(club, day, expectedSession) is string changed) return changed;
        return await SaleExecution.Execute(proposal.PlayerId, offer, Ctx.Scope);
    }

    internal static async Task<string> ExecuteCareer(string club, DateTime day, string expectedSession,
        Proposal proposal, Action<string> progress)
    {
        if (proposal.Kind != "延長") return "延長提案を選ぶ。";
        Task<string> Check() => CheckSession(club, day, expectedSession);
        if (await Check() is string blocked) return blocked;
        if (Game.ReadOnly) return "読み取り専用。実行は保留。";

        var squad = YouthEval.WithContracts(await SquadEval.Read());
        var row = ContractRenewals.Plan(squad).FirstOrDefault(candidate => candidate.Renew
            && RenewalProposal(candidate) == proposal);
        if (row == null) return "延長候補かSDの理由が変わった。提案を読み直す。";
        if (await Check() is string renewalBlock) return renewalBlock;
        string result = "延長の確認を完了。結果はログ。";
        await ContractRenewals.ConsultBatch(new[] { row }, line =>
        {
            if (!line.StartsWith("  ", StringComparison.Ordinal)) result = line;
            progress(line);
        }, negotiate: true, sessionBlock: Check);
        return result;
    }

    internal static Proposal RenewalProposal(ContractRenewals.Row row)
        => new("延長", row.Player.Id, row.Player.Name, row.Player.Contract);

    internal const string DayMoved = "クラブか日付が変わった。提案を読み直す。", SaveMoved = "FMのセーブが変わった。提案を読み直す。";

    internal static async Task<string> CheckSession(string club, DateTime day, string expectedSession)
    {
        if (!await Ctx.Load() || Ctx.SaveKey != club || Ctx.CurrentGameDay != day)
            return DayMoved;
        var session = await CurrentSession();
        return session != null && session == expectedSession ? null : SaveMoved;
    }
}
