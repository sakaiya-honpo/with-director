namespace WithDirector;

internal static partial class YouthEval
{
    // The intake is a separate FM list. New names in the U18 squad can also be transfers or players returning from loans.
    internal static async Task<HashSet<long>> ReadIntake()
    {
        var scope = Ctx.Scope;
        long context = OfferPolicy.TransferActivityId(scope.Session, "1198877028");
        if (context <= 0) return null;
        const string teamPath = "human.Club.MainTeam", countPath = "human.Club.YouthCandidatesCount";
        const string listPath = "human.Club.AllYouthCandidates";
        var read = await Game.Probe(new[] { teamPath, countPath, listPath }, timeout: 3);
        return scope == Ctx.Scope && read.GetValueOrDefault(teamPath) as string == scope.Session
            && read.GetValueOrDefault(countPath) is double count
            ? ReadIntakeIds(read.GetValueOrDefault(listPath), context, count) : null;
    }

    internal static HashSet<long> ReadIntakeIds(object ranked, long context, double count)
    {
        if (ranked is not List<object> list || list.Count != count) return null;
        var ids = new HashSet<long>();
        foreach (var item in list)
        {
            string candidate = item as string
                ?? (item as Dictionary<string, object>)?.GetValueOrDefault("pers") as string;
            if (candidate?.StartsWith("PersonReference[", StringComparison.Ordinal) != true
                || OfferPolicy.TransferActivityId(candidate, "1198877028") != context
                || Planner.Id(candidate) is not > 0 || !ids.Add(Planner.Id(candidate))) return null;
        }
        return ids;
    }
}
