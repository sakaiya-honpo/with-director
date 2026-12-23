using System.Text.RegularExpressions;

namespace WithDirector;

// The promises an agent names before a bid, judged by the position the player is signed for. FM gives one mark to
// promises and to plain news of his contract and club; only a promise the SD would break keeps the bid back.
internal static class AgentPromises
{
    const string LoanAway = "期限付移籍先を見つける";
    static readonly Regex Position = new("好きなポジションの(.+?)で(?:.+として)?起用", RegexOptions.CultureInvariant);

    // his contract running out, or his club being ready to sell him
    static readonly string[] News = { "売却するつもり", "契約満了を迎える", "契約終了", "交渉を始められる日" };

    // the position named in an agent's words (「左ウィング」), as the app's group; null = not known
    internal static string Group(string position)
    {
        bool Has(string part) => position?.Contains(part, StringComparison.Ordinal) == true;
        return Has("ゴールキーパー") ? "GK" : Has("センターバック") ? "CB"
            : Has("サイドバック") || Has("ウイングバック") || Has("ウィングバック") ? "FB"
            : Has("守備的ミッドフィルダー") ? "DM" : Has("攻撃的ミッドフィルダー") ? "AM"
            : Has("センターミッドフィルダー") ? "CM" : Has("ウィング") || Has("ウイング") || Has("サイドミッドフィルダー") || Has("左ミッドフィルダー") || Has("右ミッドフィルダー") ? "W"
            : Has("ストライカー") ? "ST" : null;
    }

    // Broken: a promise the SD would not keep, so he is left. Unknown: one the app cannot judge. Both null = none in the way.
    internal static (string Broken, string Unknown) Against(ContractRenewals.AgentAdvice advice, string group)
    {
        if (advice?.HasPromises != true) return default;
        // an answer kept by an earlier version has no list of its own
        var promises = advice.Promises
            ?? advice.Wants.Where(want => Position.IsMatch(want) || want.Contains(LoanAway) || News.Any(want.Contains)).ToList();
        if (promises.Count == 0) return (null, "約束の内容を読めない");
        string unknown = null;
        foreach (string promise in promises)
        {
            if (News.Any(promise.Contains)) continue;
            if (promise.Contains(LoanAway)) return ("獲得後すぐの貸出を希望。戦力として獲る方針と合わない", null);
            string position = Position.Match(promise).Groups[1].Value, wanted = Group(position);
            if (wanted == null) unknown ??= $"約束「{promise}」を判断できない";
            else if (wanted != Transfers.NormalizeOfferGroup(group)) return ($"{position}での起用の約束を希望。獲る位置と違う", null);
        }
        return (null, unknown);
    }
}
