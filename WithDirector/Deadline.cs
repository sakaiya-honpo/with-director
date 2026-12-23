namespace WithDirector;

// Remaining days are shown separately from the transfer and wage budget checks.
internal static class Deadline
{
    // a reply takes days and the window's round runs every three: the last two weeks
    internal const int FinalDays = 14;

    internal static int? DaysLeft => ClubContext.DaysToClose is int days && days <= FinalDays ? days : null;

    internal static int? PlanningDays => ClubContext.DaysToClose is int window
        ? DaysAvailable(window, RegistrationSlots.DaysLeft, ClubContext.DaysToMatch) : null;

    internal static int DaysAvailable(int window, int? registration, int? match)
        => Math.Min(window, Math.Min(registration is >= 0 ? registration.Value : window, match is >= 0 ? match.Value : window));

    internal static bool SwitchDue(string group, string side = null) => PlanningDays is >= 0 and <= 3
        && StarterGapPlaces().Any(gap => gap.Group == group && SquadEval.SamePlace(gap.Side, side))
        && !SquadEval.SeasonNeeds.Any(need => need.StatusPending && Transfers.NormalizeOfferGroup(need.Group) == group
            && SquadEval.SamePlace(SquadEval.SideOf(need), side));

    internal static HashSet<string> StarterGaps()
        => SquadEval.Fresh ? SquadEval.SeasonNeeds.Where(need => need.TopPriority)
            .Select(need => Transfers.NormalizeOfferGroup(need.Group)).ToHashSet() : new();

    // the same gaps with a left and a right place apart
    internal static List<(string Group, string Side)> StarterGapPlaces()
        => SquadEval.Fresh ? SquadEval.SeasonNeeds.Where(need => need.TopPriority)
            .GroupBy(need => Transfers.NormalizeOfferGroup(need.Group))
            .SelectMany(needs => SquadEval.Sides(needs).Select(side => (needs.Key, side))).ToList() : new();

    // every position this season still asks for, one who improves the first choice and cover included
    internal static HashSet<string> OpenGroups()
        => SquadEval.Fresh ? SquadEval.SeasonNeeds.Where(need => !need.Injury)
            .Select(need => Transfers.NormalizeOfferGroup(need.Group)).ToHashSet() : new();

    internal static async Task<string> ReadBoardRequestSummary()
    {
        const string club = "human.Club.";
        var scope = Ctx.Scope;
        var data = await Game.Probe(new[] { "MainTeam", "ActiveBoardRequestsCount", "BoardRequestsCount",
            "BoardRequests", "TransferBudget", "TransferBudgetNextSeason", "RemainingWageBudget" }.Select(field => club + field), timeout: 4);
        if (scope.Save == null || scope != Ctx.Scope || data.GetValueOrDefault(club + "MainTeam") as string != scope.Session)
            return "役員会への要求：件数未確認";

        static string Count(object value) => value is double n && n >= 0 && n <= int.MaxValue && n == Math.Truncate(n)
            ? $"{n:0}件" : "未確認";

        var active = Count(data.GetValueOrDefault(club + "ActiveBoardRequestsCount"));
        var total = Count(data.GetValueOrDefault(club + "BoardRequestsCount"));
        string pending = PendingBudgetRequests(data.GetValueOrDefault(club + "BoardRequests"),
            data.GetValueOrDefault(club + "BoardRequestsCount"));
        string Money(string field, bool allowNegative = false)
            => data.GetValueOrDefault(club + field) is double amount && double.IsFinite(amount) && (amount >= 0 || allowNegative)
                ? $"£{amount:N0}" : "未確認";
        return $"役員会への要求：進行中 {active}、履歴 {total}、予算増額の保留 {pending}。今季の移籍予算残り {Money("TransferBudget", true)}、"
            + $"週給余地 {Money("RemainingWageBudget", true)}/週、来季の移籍予算 {Money("TransferBudgetNextSeason")}";
    }

    static string PendingBudgetRequests(object history, object total)
    {
        if (history is not List<object> entries || total is not double count || entries.Count != count) return "未確認";
        var names = new List<string>();
        foreach (var entry in entries)
        {
            if (entry is not Dictionary<string, object> row || row.GetValueOrDefault("name") is not string name)
                return "未確認";
            if (name is not ("移籍予算の増額" or "来季の移籍予算増額")) continue;
            if (row.GetValueOrDefault("Stts") is not double status) return "未確認";
            // FM shows status 0 as 保留中, before ActiveBoardRequestsCount includes the request.
            if (status == 0) names.Add(name);
        }
        return names.Count == 0 ? "0件" : $"{names.Count}件（{string.Join("／", names)}）";
    }

    internal static void Report()
    {
        if (DaysLeft is int days)
            Log.Add($"移籍期限まで{days}日：FMに反映された移籍予算・週給予算とFFPの範囲で判断");
    }
}
