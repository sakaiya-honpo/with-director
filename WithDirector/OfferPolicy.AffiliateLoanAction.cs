namespace WithDirector;

internal static partial class OfferPolicy
{
    const long AffiliateLoanActionId = 1348090160; // PersonMovePlayersToAffiliates, observed in FM's confirmation event
    const string AffiliateLoanItems = "@affiliateAction.Items";

    internal sealed record AffiliateLoanChoice(AffiliateDestination Destination, string Role, int MenuIndex, int ChoiceIndex);

    static object[] AffiliateLoanContext(long context, long player)
    {
        return new object[]
        {
            new { op = "var", name = "affiliateAction", refText = $"825307168:1,1198877028:{context},1633904996:{AffiliateLoanActionId}" },
            new { op = "var", name = "affiliatePlayer", refText = $"825307168:28,1198877028:{context},1685218662:{player}" },
            new { op = "var", name = "affiliateAction.Human", path = "human" },
            new { op = "var", name = "affiliateAction.Team", path = "human.Club.MainTeam" },
            new { op = "set", path = "@affiliateAction.Records", value = new
                { list = new { @base = new { @ref = "human.Club.MainTeam.Players" }, items = new[] { new { @ref = "@affiliatePlayer" } } } } },
        };
    }

    static async Task<AffiliateLoanChoice> ReadAffiliateLoanChoice(long context, long player, IEnumerable<AffiliateDestination> destinations)
    {
        var (response, _) = await Game.Rpc(AffiliateLoanContext(context, player).Append(
            new { op = "read", timeout = 3, paths = new[] { AffiliateLoanItems, "@affiliateAction.Human", "@affiliateAction.Team" } }).ToArray());
        var fields = response.LastOrDefault() as Dictionary<string, object>;
        if (fields == null) return null;
        long manager = Planner.Id(fields.GetValueOrDefault("@affiliateAction.Human") as string);
        long team = Planner.Id(fields.GetValueOrDefault("@affiliateAction.Team") as string);
        return ReadAffiliateLoanChoices(fields.GetValueOrDefault(AffiliateLoanItems), player, manager, team, destinations)
            .OrderByDescending(choice => PlayingTimeRoles.LoanRank(choice.Role)).FirstOrDefault();
    }

    internal static IEnumerable<AffiliateLoanChoice> ReadAffiliateLoanChoices(object items, long player, long manager, long team,
        IEnumerable<AffiliateDestination> destinations)
    {
        if (items is not List<object> menus || player <= 0 || manager <= 0 || team <= 0) yield break;
        static Dictionary<string, object> Map(object value) => value as Dictionary<string, object>;
        static bool IsDbRef(object value, long id) => Map(value)?.GetValueOrDefault("dref") is double n && n == id;

        for (int i = 0; i < menus.Count; i++)
        {
            var menu = Map(menus[i]);
            if (menu?.GetValueOrDefault("id  ") is not (double and AffiliateLoanActionId)
                || menu.GetValueOrDefault("4E3T") is not List<object> children) continue;
            for (int k = 0; k < children.Count; k++)
            {
                var row = Map(Map(children[k])?.GetValueOrDefault("RowD"));
                if (row?.GetValueOrDefault("726j") is not false || row.GetValueOrDefault("even") is not 44d
                    || row.GetValueOrDefault("id  ") is not (double and AffiliateLoanActionId)
                    || row.GetValueOrDefault("text") is not string label
                    || row.GetValueOrDefault("acdt") is not Dictionary<string, object> data
                    || !IsDbRef(data.GetValueOrDefault("Ttea"), team) || !IsDbRef(data.GetValueOrDefault("Hhum"), manager)
                    || !IsDbRef(data.GetValueOrDefault("dref"), player) || data.GetValueOrDefault("wrCo") is not true
                    || data.GetValueOrDefault("dreL") is not List<object> { Count: 1 } players || !IsDbRef(players[0], player)
                    || Map(data.GetValueOrDefault("WvSj")) is not { } dialog
                    || dialog.GetValueOrDefault("id  ") as string != "Confirm1348090160"
                    || dialog.GetValueOrDefault("namf") as string != "提携クラブへの期限付移籍を提案"
                    || dialog.GetValueOrDefault("desc") is not string text) continue;
                var matching = destinations.Where(club => club.Loan && label == $"{club.Name}のチームプランに組み込む"
                    && text.Contains($"の{club.Name}へのレンタル移籍", StringComparison.Ordinal)).Take(2).ToList();
                if (matching.Count != 1) continue;
                string role = AffiliateLoanRole(text, matching[0].Name);
                yield return new(matching[0], role, i, k);
            }
        }
    }

    internal static string AffiliateLoanRole(string confirmation, string club)
    {
        string prefix = $"{club}は、";
        const string start = "レンタル期間中、", end = "として扱うという条件を提示";
        var offers = (confirmation ?? "").Split('\n').Where(line => line.StartsWith(prefix, StringComparison.Ordinal)
            && line.Contains(start, StringComparison.Ordinal) && line.Contains(end, StringComparison.Ordinal));
        var offer = offers.Take(2).ToList();
        if (offer.Count != 1) return null;
        string line = offer[0];
        int from = line.IndexOf(start, StringComparison.Ordinal) + start.Length;
        int to = line.IndexOf(end, from, StringComparison.Ordinal);
        return to > from ? PlayingTimeRoles.Normalize(line[from..to]) : null;
    }

    static async Task<bool> SendAffiliateLoanChoice(long context, long player, AffiliateLoanChoice choice)
    {
        var ops = AffiliateLoanContext(context, player).Append(new
        {
            op = "event", id = "0000002C", target = "@affiliateAction",
            data = new { @ref = AffiliateLoanItems, index = choice.MenuIndex, field = new object[] { "4E3T", choice.ChoiceIndex, "RowD", "acdt" } },
        }).ToArray();
        var (reply, _) = await Game.Rpc(ops);
        return reply.LastOrDefault() is true;
    }
}
