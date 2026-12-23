namespace WithDirector;

internal static class PlayingTimeRoles
{
    const int FirstChoiceKeeper = 21, ImportantPlayer = 23;

    sealed record Role(int ContractValue, int LoanRank, bool AcceptExact = false, string[] Phrases = null, bool CupKeeper = false);

    // Phrases: what an agent says for the role. FM's own texts come in the order of its roles, and the talks answered
    // with the same one (Fletcher 「多くの出場時間」 = バックアッパー, Tzolakis 「最重要カード」 = 正ゴールキーパー)
    static readonly Role Squad = new(20, 0, true, new[] { "シーズンを通じて多くの出場時間" });
    static readonly Role BackupKeeper = new(11, 0, true, new[] { "バックアップ", "正ゴールキーパーに次ぐ" });
    static readonly Role Keeper = new(FirstChoiceKeeper, 1, Phrases: new[] { "最重要カードのほとんどで先発" });
    static readonly Role CupKeeper = new(0, 0, true, new[] { "国内カップ戦要員" }, CupKeeper: true);
    static readonly Role Emergency = new(0, 0, true, new[] { "穴埋め役", "他のキーパー陣が出場できない" });
    static readonly Role Prospect = new(10, 0, true, new[] { "将来有望な若手", "ユースチームで育成", "トップチーム入りを果たすまでのステップ",
        "まだその時ではない", "ゆっくりと成長を重ねる" });

    static readonly Dictionary<string, Role> Roles = new(StringComparer.Ordinal)
    {
        ["スター選手"] = new(24, 3, Phrases: new[] { StarWords }),
        ["重要な選手"] = new(ImportantPlayer, 2, Phrases: new[] { "クラブで最大級の注目" }),
        ["先発レギュラー"] = new(22, 1, Phrases: new[] { "ほとんどの試合で先発" }),
        ["正ゴールキーパー"] = Keeper,
        ["正GK"] = Keeper,
        ["ローテーション"] = new(0, 0, Phrases: new[] { "ローテーション" }),
        ["バックアッパー"] = Squad,
        ["控えゴールキーパー"] = BackupKeeper with { ContractValue = 20, Phrases = BackupKeeper.Phrases.Append("控えゴールキーパー").ToArray() },
        ["バックアップ"] = BackupKeeper,
        ["スーパーサブ"] = new(0, 0, true, new[] { "控え選手として一定のインパクト" }),
        ["カップ戦要員ゴールキーパー"] = CupKeeper,
        ["カップ戦のゴールキーパー"] = CupKeeper,
        ["国内カップ戦要員ゴールキーパー"] = CupKeeper,
        ["大陸カップ戦要員ゴールキーパー"] = CupKeeper,
        ["当落線上の選手"] = new(13, 0, true, new[] { "時折トップチームに入って", "当落線上につける" }),
        ["緊急時の控え"] = Emergency,
        ["トップチーム目前の有望選手"] = new(0, 0, true, new[] { "トップチーム入り目前の有望選手" }),
        ["有望"] = Prospect,
        ["有望選手"] = Prospect,
        ["将来性の高い選手"] = Prospect,
        ["若手"] = Prospect,
    };
    const string StarWords = "スター選手になり";

    internal static bool IsProspect(string label) => ReferenceEquals(Lookup(label), Prospect);

    internal static IEnumerable<string> Labels => Roles.Keys;

    internal static string Normalize(string label) => label?.Replace("(推奨)", "").Replace("（推奨）", "").Trim();

    static Role Lookup(string label) => Roles.GetValueOrDefault(Normalize(label) ?? "");

    internal static bool IsRegular(double? contractValue) => contractValue >= FirstChoiceKeeper;

    internal static bool IsImportant(double? contractValue) => contractValue >= ImportantPlayer;

    internal static bool IsRegular(string label) => IsRegular(Lookup(label)?.ContractValue);

    internal static int LoanRank(string label) => Lookup(label)?.LoanRank ?? 0;

    static bool Has(string advice, string phrase) => advice?.Contains(phrase, StringComparison.Ordinal) == true;

    static bool AsksForCupStarts(string advice) => Has(advice, "カップ戦") && Has(advice, "先発");

    internal static bool MatchesAgent(string advice, string label)
    {
        var role = Lookup(label);
        return role != null && (role.AcceptExact && advice == Normalize(label)
            || role.Phrases?.Any(phrase => Has(advice, phrase)) == true
            || role.CupKeeper && AsksForCupStarts(advice));
    }

    // the roles below a regular's that ask for no steady place
    static readonly string[] Reserve = { "バックアップ", "スーパーサブ", "当落線上の選手", "緊急時の控え", "トップチーム目前の有望選手" };

    internal static (bool CupStarts, bool Star, bool Starter, bool Rotation, bool Depth) AgentDemand(string advice)
    {
        bool cups = AsksForCupStarts(advice);
        bool star = Has(advice, StarWords);
        bool reserve = advice is "バックアッパー" or "当落線上の選手" || Has(advice, "控え") || Has(advice, "出場機会は限ら")
            || Reserve.Any(label => MatchesAgent(advice, label));
        bool starter = !cups && !reserve && (star || Has(advice, "最大級の注目") || Has(advice, "先発")
            || Has(advice, "正ゴールキーパー") || Has(advice, "正GK"));
        bool rotation = !starter && (Has(advice, "ローテーション") || Has(advice, "多くの出場時間"));
        bool depth = reserve || Has(advice, "多くの出場時間");
        return (cups, star, starter, rotation, depth);
    }
}
