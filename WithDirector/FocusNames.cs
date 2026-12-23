namespace WithDirector;

// The names the app gives its recruitment focuses: told by the Japanese ones inside the app, written in English into an English FM.
// Both are known again whichever language the save was played in. FM takes 25 letters.
internal static class FocusNames
{
    static readonly Dictionary<string, string> Fixed = new(StringComparer.Ordinal)
    {
        ["ユース大会"] = "Youth competitions", ["カップ戦"] = "Cups",
        ["市場 まとめ"] = "Market: Available",
        ["市場 契約残り1年"] = "Market: 1 year left", ["市場 未契約"] = "Market: Unattached", ["市場 契約満了"] = "Market: Expired",
        ["市場 移籍可"] = "Market: Transfer listed", ["市場 期限付移籍可"] = "Market: Loan listed",
    };
    static readonly Dictionary<string, string> Needs = new(StringComparer.Ordinal)
    {
        ["要補強 "] = "Need: ", ["来季補強 "] = "Next: ", ["控え補強 "] = "Cover: ",
    };
    // the first of two spellings is the one read back
    static readonly (string Japanese, string English)[] Positions =
    {
        ("ゴールキーパー", "Goalkeeper"), ("右サイドバック", "Right Back"), ("左サイドバック", "Left Back"), ("センターバック", "Centre Back"),
        ("右ウイングバック", "Right Wing-Back"), ("右ウィングバック", "Right Wing-Back"), ("左ウイングバック", "Left Wing-Back"), ("左ウィングバック", "Left Wing-Back"),
        ("守備的ミッドフィルダー", "Defensive Mid"), ("右サイドハーフ", "Right Mid"), ("右ミッドフィルダー", "Right Mid"),
        ("左サイドハーフ", "Left Mid"), ("左ミッドフィルダー", "Left Mid"), ("セントラルミッドフィルダー", "Central Mid"),
        ("右ウイング", "Right Wing"), ("右ウィング", "Right Wing"), ("左ウイング", "Left Wing"), ("左ウィング", "Left Wing"),
        ("攻撃的ミッドフィルダー", "Attacking Mid"), ("ストライカー", "Striker"), ("フォワード", "Forward"),
    };

    internal static string ToFm(string japanese)
    {
        if (Fixed.TryGetValue(japanese, out var name)) return name;
        foreach (var (prefix, own) in Needs)
            if (japanese.StartsWith(prefix, StringComparison.Ordinal))
                return own + (Positions.FirstOrDefault(p => p.Japanese == japanese[prefix.Length..]).English ?? japanese[prefix.Length..]);
        return null;
    }

    // the same focus: two spellings of a position have one English name
    internal static bool Same(string one, string other)
        => one == other || one != null && other != null && ToFm(one) is string name && name == ToFm(other);

    internal static string FromFm(string english)
    {
        foreach (var (name, own) in Fixed) if (own == english) return name;
        foreach (var (prefix, own) in Needs)
            if (english.StartsWith(own, StringComparison.Ordinal)
                && Positions.FirstOrDefault(p => p.English == english[own.Length..]).Japanese is string position) return prefix + position;
        return null;
    }
}
