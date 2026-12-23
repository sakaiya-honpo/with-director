using System.Globalization;

namespace WithDirector;

// Youth contracts running out: FM opens the same contract talks for a youth player as for the first team,
// so one worth keeping with six months or less left joins the renewal list. Talks start only where the manager asks for
// them there, as for any renewal.
internal static partial class YouthEval
{
    static async Task JudgeContracts(List<Prospect> prospects, List<SquadEval.Player> asSquad, DateTime today)
    {
        var wages = prospects.Select(p => p.WageGbp).Where(wage => wage > 0).OrderBy(wage => wage).ToList();
        double usual = Statistics.Median(wages) ?? 0;
        foreach (var player in asSquad)
        {
            var prospect = prospects.FirstOrDefault(p => p.Id == player.Id);
            if (prospect?.ContractEnd is not DateTime end || end < today || end > today.AddMonths(6)) continue;
            player.ContractEnd = end.ToString("d/M/yyyy", CultureInfo.InvariantCulture);
            player.WageGbp = prospect.WageGbp;
            if (prospect.Class is not (Promote or DevLoan or Develop))
            {
                player.Contract = prospect.Class == Release ? "延長しない（ユース、満了で放出）" : "様子見（ユース、満了前に再評価）";
                continue;
            }
            player.PlayingTime = await ReadPlayingTime(prospect.Ref);
            player.Contract = $"延長する（ユース、満了6か月以内、{prospect.Class}）";
            // the usual wage of the youth teams is the line: a player already above it keeps his own
            player.RenewalWageCeiling = Math.Max(prospect.WageGbp, usual) * (1 + WageStructure.Tolerance);
            player.RenewalWageWhy = $"現週給£{prospect.WageGbp:N0}、ユースの週給の中央値£{usual:N0}を基準";
        }
    }

    static async Task<string> ReadPlayingTime(string reference)
    {
        int open = reference?.IndexOf('[') ?? -1;
        if (open < 0 || !reference.EndsWith("]", StringComparison.Ordinal)) return null;
        const string path = "@youthContract.FullContract.AgreedPlayingTime";
        var (read, _) = await Game.Rpc(new { op = "var", name = "youthContract", refText = reference[(open + 1)..^1] },
            new { op = "read", timeout = 4, paths = new[] { path } });
        var value = (read.LastOrDefault() as Dictionary<string, object>)?.GetValueOrDefault(path) as Dictionary<string, object>;
        return value?.GetValueOrDefault("qvJ6") as string;
    }

    // the player's reference in this FM load, for his contract talks
    internal static string ReferenceOf(long playerId)
        => Fresh ? Last.FirstOrDefault(p => p.Id == playerId)?.Ref : null;

    // the first team and the youth players whose contracts are up for a decision
    internal static List<SquadEval.Player> WithContracts(IEnumerable<SquadEval.Player> squad)
    {
        var first = squad.ToList();
        var ids = first.Select(p => p.Id).ToHashSet();
        first.AddRange(AsSquad.Where(p => p.Contract != null && !ids.Contains(p.Id)));
        return first;
    }
}
