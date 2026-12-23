namespace WithDirector;

// When each player joined, from FM. One signed lately is not put up for sale only for sitting behind others: a year, two
// for a young one under a director who is good with the young. How a signing has turned out is not judged here: the
// manager does that in the team planner.
internal static class NewSignings
{
    static (string Save, string Session) s_scope;
    static readonly Dictionary<long, DateTime> s_joined = new();

    // null: not read, or a day that lies ahead (an older save of the same career)
    internal static DateTime? Joined(long id)
        => s_scope.Save != null && s_scope == (Ctx.SaveKey, Ctx.SaveSession) && s_joined.TryGetValue(id, out var joined)
            && joined <= Ctx.CurrentGameDay ? joined : null;

    // the players not known yet, in one request; one who has left is read again when he comes back
    internal static async Task Refresh(IReadOnlyCollection<SquadEval.Player> squad)
    {
        var scope = Ctx.Scope;
        if (scope.Save == null) return;
        if (s_scope != (scope.Save, scope.Session)) { s_joined.Clear(); s_scope = (scope.Save, scope.Session); }
        var ids = squad.Where(player => player.Id > 0).Select(player => player.Id).ToHashSet();
        foreach (long left in s_joined.Keys.Where(id => !ids.Contains(id)).ToList()) s_joined.Remove(left);
        var asked = ids.Where(id => !s_joined.ContainsKey(id)).Select(id => (Id: id, Alias: $"joined{id}", Reference: Ctx.RosterReference(id)))
            .Where(row => row.Reference != null).ToList();
        if (asked.Count == 0) return;
        var read = await Game.ReadRosterFields(asked.Select(row => (row.Alias, row.Reference)),
            asked.SelectMany(row => new[] { row.Alias, row.Alias + ".ClubJoinDate" }), 3);
        if (scope != Ctx.Scope) return;
        foreach (var row in asked)
            if (Planner.Id(read.GetValueOrDefault(row.Alias) as string) == row.Id
                && FmDate.Read(read.GetValueOrDefault(row.Alias + ".ClubJoinDate") as string) is DateTime joined) s_joined[row.Id] = joined;
    }

    // The manager's word (planner, transfer list, stance), the player's own wish and an unrenewed contract running out
    // come first
    internal static void GiveTime(SquadEval.Player player)
    {
        if (player.SellClass != "積極売却" || player.RegistrationExit || Ctx.CurrentGameDay is not DateTime day
            || Joined(player.Id) is not DateTime joined
            || player.ClubListed || player.WantsOut || Settings.Current.SaleStance(player.Id) != null
            || Planner.Has && player.Plan[1] == null && player.Plan[2] == null
            || player.Contract?.StartsWith("延長しない", StringComparison.Ordinal) == true
                && ContractRadar.Stage(ContractRadar.End(player), day) != null) return;
        int days = (day - joined).Days;
        bool patient = SdJudgement.Current.YouthPatience > 0 && player.Age <= 23;
        if (days >= (patient ? 730 : 365)) return;
        player.SellClass = "高額なら売却";
        if (player.AutoSellClass != null) player.AutoSellClass = player.SellClass;
        player.Why.Add(days < 365 ? "加入から1年たっていないので、こちらからは売りに出さない"
            : "若手指導が高いSDは若い獲得を2年見る。こちらからは売りに出さない");
    }

    // after the evaluation is restored or done: the classes it left
    internal static async Task Protect()
    {
        var scope = Ctx.Scope;
        await Refresh(SquadEval.Last);
        if (scope != Ctx.Scope) return;
        foreach (var player in SquadEval.Last) GiveTime(player);
    }
}
