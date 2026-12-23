namespace WithDirector;

// The club's wage structure.
// From the squad evaluation: the wage band of each role (主力 / 控え / 余剰) — its median and its top. A signing or a
// renewal may reach the top of its role's band plus the club's tolerance, subject to the budget.
internal static class WageStructure
{
    internal sealed record Band(string Role, int Count, double Median, double Top);

    static List<SquadEval.Player> Squad => SquadEval.Last.Where(p => p.WageGbp > 0).ToList();

    internal static Band For(string role)
    {
        var wages = Squad.Where(p => p.Role == role).Select(p => p.WageGbp).OrderBy(w => w).ToList();
        return Statistics.Median(wages) is double median ? new Band(role, wages.Count, median, wages[^1]) : null;
    }

    internal const double Tolerance = 0.25;

    // the most a player of this role may earn here; null when the squad has no such band yet
    internal static double? Cap(string role) => For(role) is { } band ? band.Top * (1 + Tolerance) : null;

    internal static (double Ceiling, string Reason) RenewalCeiling(SquadEval.Player player, IEnumerable<SquadEval.Player> position)
    {
        bool Peer(SquadEval.Player row) => row != player && row.Id != player.Id && row.Role == player.Role
            && row.WageGbp > 0 && double.IsFinite(row.WageGbp);
        var peers = position.Where(Peer).ToList();
        string source = "同位置・同役割";
        if (peers.Count == 0)
        {
            peers = Squad.Where(Peer).ToList();
            source = "同役割";
        }
        if (peers.Count == 0) return (player.WageGbp, "同役割に比較対象がなく現週給を上限にする");

        // the SD's own valuation, not FM's value: FM's moves with bids and the player can change it
        static double? Worth(SquadEval.Player row) => SaleValuation.For(row) is { Value: > 0 } e && double.IsFinite(e.Value) ? e.Value : null;
        double? own = Worth(player);
        var comparable = own is double mine ? peers.Where(row => Worth(row) is double)
            .OrderBy(row => Math.Abs(Math.Log(mine / Worth(row).Value))).Take(3).ToList() : new();
        static double Median(IEnumerable<double> values) => Statistics.Median(values.OrderBy(value => value).ToList()).Value;
        double reference = Median((comparable.Count > 0 ? comparable : peers).Select(row => row.WageGbp));
        double market = comparable.Count == 0 ? 1
            : Math.Clamp(own.Value / Median(comparable.Select(row => Worth(row).Value)), 0.75, 1.25);
        double ceiling = Math.Min(reference * market, Cap(player.Role) ?? double.PositiveInfinity);
        string basis = $"{source}の週給中央値£{reference:N0}";
        if (comparable.Count > 0) basis += market < 1 ? "、SD評価額が比較対象より低い分を下げる"
            : market > 1 ? "、SD評価額が比較対象より高い分を上げる" : "";
        return (ceiling, $"{basis}、{Describe(player.Role)} → 上限£{ceiling:N0}");
    }

    // the role a signing comes in for, from the verdict's reason
    internal static string RoleOfSigning(string verdictReason) => Verdict.AsStarter(verdictReason) ? "主力" : "控え";

    // What a signing may earn. While most of the budget is unspent, cover may cost what the middle one of the regulars
    // earns, the same line a loan for cover has.
    internal static double? SigningCap(string verdictReason)
    {
        string role = RoleOfSigning(verdictReason);
        return Cap(role) is not double cap ? null
            : role == "控え" && WindowPlan.Ample ? Math.Max(cap, For("主力")?.Median ?? 0) : cap;
    }

    internal static string Describe(string role)
        => For(role) is { } band
            ? $"{role}{band.Count}人の週給 中央値£{band.Median:N0}・最高£{band.Top:N0}、上限£{band.Top * (1 + Tolerance):N0}"
            : $"{role}の週給の帯なし";

    internal const double MoveRaise = 1.3;
}
