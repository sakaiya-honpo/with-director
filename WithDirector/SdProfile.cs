namespace WithDirector;

// The in-game sporting director as the app's judgements depend on him (the core of with Director):
// his attributes and tendencies, from the profile the plugin keeps in the DoF's document (/api/doc 「DoF本人」).
// The plugin reads the visible attributes (1..20, with the post's JobType = 10) and the tendency lists (Goos = tends to,
// JcrC = tends not to). Hidden values (選手獲得, 心理戦, 万能性, tendency strengths …) are not in the relay: Hidden
// stays empty until they are read from memory by the person's unique id (Uid, the editor's ID).
internal static class SdProfile
{
    internal sealed record Tendency(int Id, string Text);

    internal sealed class Profile
    {
        public long Uid;
        public string Name, Role, Personality;
        public Dictionary<string, int> Attributes = new();
        public Dictionary<string, int> Hidden = new();
        public List<Tendency> TendsTo = new(), TendsNotTo = new();
        // tendency id → strength (1..20) from memory; includes tendencies the relay's list does not show
        public Dictionary<int, int> TendencyStrength = new();
        public int? Strength(int id) => TendencyStrength.TryGetValue(id, out int s) ? s : null;
        public string FetchedAt;

        // an attribute by its screen name (or hidden name); null when the SD's profile did not give it
        public int? Attr(string name) => Attributes.TryGetValue(name, out int v) ? v : Hidden.TryGetValue(name, out int h) ? h : null;
    }

    // The tendencies that bear on a DoF's work, by FM's own id. The wording differs between the editor, the profile and
    // the language FM runs in, so the judgement goes by id, never by the text.
    internal const int DomesticBased = 1, YoungMoney = 2, ManyYouth = 3, SignsU24 = 4, OnePlayerBudget = 5, LowerLeague = 24,
        LoanMarket = 25, PaysUpfront = 58, BigNames = 59, Frugal = 64, SecondTeam = 66, LoansProspects = 67, NoAnalysts = 69,
        YoungForProfit = 92, SignsU22 = 93, BuyBacks = 98, Versatile = 99, Leaders = 100;

    // FM lists a strength of 15 and more as "tends to" and one under 6 as "tends not to"; between them it shows neither.
    internal const int ShownFrom = 15, HeldFrom = 6;

    // id → name, from the game's own table (game_plugin.dll). Ids missing here have no text in FM either.
    internal static readonly Dictionary<int, string> TendencyNames = new()
    {
        [1] = "国内を拠点とする選手と契約する",
        [2] = "若手との契約に大金を費やす",
        [3] = "多くの若手選手と契約する",
        [4] = "トップチーム用にU-24選手と契約する",
        [5] = "選手1人に多くの予算を費やす",
        [6] = "大人数のトップチームを抱える",
        [15] = "優先度の低いカップ戦に若手選手を起用する",
        [16] = "控えのゴールキーパーを選択する",
        [17] = "早々に戦術を変更する",
        [19] = "好みの戦術に選手をはめる",
        [20] = "ターゲットフォワードを使う",
        [21] = "カウンター攻撃を使う",
        [22] = "代表チームに国内選手を選出する",
        [24] = "下位リーグ所属選手と契約する",
        [25] = "レンタル移籍市場を利用する",
        [27] = "経験豊富な監督を雇う",
        [31] = "外国籍の監督を雇う",
        [33] = "クラブ内から監督を登用する",
        [34] = "若い監督を雇う",
        [35] = "元選手を監督として雇う",
        [36] = "クラブと同じ国から監督を雇う",
        [37] = "同胞を監督に雇う",
        [38] = "セットプレイに頼る",
        [39] = "トップチームの移籍・契約を担当するスポーツディレクターを雇う",
        [40] = "ユースチームの移籍・契約を担当するスポーツディレクターを雇う",
        [48] = "ジェスチャー： 観客を盛り立てる",
        [49] = "ジェスチャー： 審判団に抗議する",
        [50] = "ジェスチャー： 静かに座る",
        [51] = "ジェスチャー： テクニカルエリアを歩き回る",
        [52] = "ジェスチャー： スタンドに座る",
        [53] = "服装：スーツ",
        [54] = "服装： トレーニングウェア",
        [55] = "服装： カジュアル",
        [57] = "アシスタントマネージャーを置かずに運営する",
        [58] = "前払い",
        [59] = "知名度重視の契約を目指す",
        [60] = "昇格の場合、大幅な昇給を提示",
        [61] = "降格の場合、大幅な減給を提示",
        [62] = "下位リーグで働く意欲あり",
        [63] = "国内カップ戦では、トップチーム以外のゴールキーパーを使用",
        [64] = "移籍予算に関して倹約家",
        [65] = "大陸カップ戦では、トップチーム以外のゴールキーパーを使用",
        [66] = "セカンドチームの選手として契約する",
        [67] = "有望選手を期限付移籍させる",
        [69] = "アナリストを利用しない",
        [72] = "リーグ戦より国内カップ戦を優先",
        [73] = "リーグ戦より大陸カップ戦を優先",
        [75] = "創造性を尊重する",
        [76] = "マンマークを使う",
        [77] = "守備ラインを上げる",
        [78] = "リードを奪ったら引いて守る",
        [79] = "控え選手を使う",
        [80] = "クロスを使う",
        [81] = "アンダーラップを狙う",
        [82] = "オーバーラップを狙う",
        [84] = "エリア内までボールをつなぐ",
        [85] = "後ろから組み立てる",
        [87] = "対戦相手をインサイドに追い込む",
        [89] = "サイド攻撃重視",
        [90] = "激しいプレスを使う",
        [91] = "カウンタープレスを使う",
        [92] = "若手を多く獲得し、選手売却による利益を追求",
        [93] = "トップチーム用にU-22選手と契約する",
        [94] = "サポーターの意見を考慮",
        [95] = "クロス阻止を狙う",
        [96] = "セットプレイコーチに委任",
        [97] = "インサイドキックが得意なウィングを起用",
        [98] = "買い戻し条項を使用",
        [99] = "ユーティリティープレーヤーと契約",
        [100] = "チームに経験豊富なリーダーがいる",
    };

    internal static string TendencyName(int id) => TendencyNames.TryGetValue(id, out var name) ? name : $"傾向{id}";

    internal static Profile Last { get; private set; }

    static Dictionary<string, object> Map(object value) => value as Dictionary<string, object>;
    static IEnumerable<Dictionary<string, object>> Rows(object value) => (value as List<object>)?.OfType<Dictionary<string, object>>() ?? Enumerable.Empty<Dictionary<string, object>>();

    // The club's staff posts: records {QKws = job id, "17 !" = job name, cwnt = filled, prls = [people or null]}.
    const string StaffJobs = "human.Club.MainTeam.StaffRecruitmentSubGroup.StaffSubGroupJobsData";
    static readonly (int Id, System.Text.RegularExpressions.Regex Name)[] DirectorJobs =
    {
        (10, new("スポーツディレクター|フットボールディレクター|ディレクター・オブ・フットボール|Director of Football|Sporting Director")),
        (88, new("テクニカルディレクター|Technical Director")), // only when no SD / DoF is in the post
    };

    internal sealed record Post(int Index, string Role, string Person);

    // The person who does the DoF's work: the first filled SD / DoF post, else the technical director. An empty post
    // still lists one null person (Hamburg, after the SD left).
    internal static Post FindPost(List<object> groups)
    {
        foreach (var job in DirectorJobs)
            for (int i = 0; i < (groups?.Count ?? 0); i++)
            {
                var row = Map(groups[i]);
                var role = row?.GetValueOrDefault("17 !") as string ?? "";
                if (row == null || !(row.GetValueOrDefault("QKws") is double id && (int)id == job.Id || job.Name.IsMatch(role))) continue;
                var person = (row.GetValueOrDefault("prls") as List<object>)?.OfType<string>()
                    .FirstOrDefault(text => text.StartsWith("PersonReference["));
                if (person != null) return new(i, role, person["PersonReference[".Length..].TrimEnd(']'));
            }
        return null;
    }

    static string s_noDirector;
    internal static bool Vacant => s_noDirector == NoOne; // nobody in either post
    const string NoOne = "SD・テクニカルディレクターがいない";

    // Read from the game itself (the posts, then that person), not from the plugin's DoF document: the document kept
    // the dismissed SD's attributes under the technical director's post (Hamburg).
    internal static async Task<Profile> Read()
    {
        var (staff, _) = await Game.Rpc(new { op = "read", timeout = 10, paths = new[] { StaffJobs } });
        var groups = Map(staff.FirstOrDefault())?.GetValueOrDefault(StaffJobs) as List<object>;
        if (groups == null) return null; // not answered: the lens already made stays
        if (FindPost(groups) is not { } post) { Note(NoOne); return null; }
        string[] lists = { "AttributesCoachingKnowledge", "AttributesCoachingMental", "AttributesCoaching", "AttributesScouting" };
        var paths = new[] { "Name", "Personality", "UniqueId" }.Concat(lists).Select(p => "@dof." + p).ToArray();
        // the attribute properties take the post's job id from "JobType" beside the person, as the profile screen has it
        var (reply, _) = await Game.Rpc(new { op = "var", name = "dof", refText = post.Person },
            new { op = "var", name = "JobType", path = StaffJobs, index = post.Index, field = new[] { "QKws" } },
            new { op = "read", timeout = 10, paths });
        var values = Map(reply.LastOrDefault());
        var profile = new Profile
        {
            Name = values?.GetValueOrDefault("@dof.Name") as string,
            Role = post.Role,
            Personality = values?.GetValueOrDefault("@dof.Personality") as string,
            Uid = values?.GetValueOrDefault("@dof.UniqueId") is double uid ? (long)uid : 0,
            FetchedAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
        };
        foreach (var row in lists.SelectMany(list => Rows(values?.GetValueOrDefault("@dof." + list))))
            if (row.GetValueOrDefault("name") is string name && row.GetValueOrDefault("ptvl") is double value)
                profile.Attributes.TryAdd(name, (int)value);
        if (profile.Name == null || profile.Attributes.Count == 0) { Note($"{post.Role}の能力値を読めない"); return null; }
        s_noDirector = null;
        await ReadTendencies(profile);
        // hidden values and tendency strengths: memory, by the person's unique id (off the UI thread)
        await Task.Run(() => SdMemory.Apply(profile));
        Last = profile;
        return profile;
    }

    static void Note(string why)
    {
        if (s_noDirector == why) return;
        s_noDirector = why;
        Log.Add("SD：" + why);
    }

    // The tendency lists come only with the plugin's DoF document: taken when it is the same person.
    static async Task ReadTendencies(Profile profile)
    {
        var data = Map(Map((await Game.Doc())?.GetValueOrDefault("DoF本人"))?.GetValueOrDefault("データ"));
        if (data?.GetValueOrDefault("unid") is not double uid || (long)uid != profile.Uid
            || data.GetValueOrDefault("Name") is string shown && shown != profile.Name) return;
        Tendency Tend(Dictionary<string, object> row) => row.GetValueOrDefault("100 ") is double id ? new((int)id, row.GetValueOrDefault("Strn") as string) : null;
        profile.TendsTo = Rows(data.GetValueOrDefault("Goos")).Select(Tend).Where(t => t != null).ToList();
        profile.TendsNotTo = Rows(data.GetValueOrDefault("JcrC")).Select(Tend).Where(t => t != null).ToList();
    }

    // How strongly the DoF holds a tendency (1..20); null when he does not have it, or tends not to (under 6).
    // Without the memory's strengths, one on FM's "tends to" list counts as the least that list shows.
    internal static int? Held(Profile p, int id)
        => p.Strength(id) is int strength ? strength >= HeldFrom ? strength : null
            : p.TendsTo.Any(t => t.Id == id) ? ShownFrom : null;

    // one line for logs and the DoF's document
    internal static string Summary(Profile p) => p == null ? "SDのプロフィールなし"
        // tendencies whose meaning is not confirmed are only an id: left out
        : $"{p.Name}（{p.Role}）" + (p.TendsTo.Where(t => t.Text != null && t.Text != $"傾向{t.Id}").Select(t => t.Text).ToList()
            is { Count: > 0 } named ? "　傾向：" + string.Join("／", named) : "");
}
