using System.Collections;
using System.Text.Json;

namespace WithDirector;

// What FM itself says about a player's mood and the manager's promises to him (や約束も
// 読んで。必ず合意する必要も無いし、破断もいい。けど状況把握は必須). Kudus asked for a new contract and was promised talks while
// the SD went on reading an agent's refusal from a month before; his teammates then turned on the club.
// Read once per game day: the team's happiness-issue list with each player's HappinessNegatives ([{name: text}], verified),
// and the manager's active promises. The shape of a promise is not verified yet: every text in it is kept,
// and the raw shape is written to the log once per save so it can be checked.
internal static partial class SquadEval
{
    const string IssuesList = "human.Club.MainTeam.HappinessIssuesPlayers";
    static readonly string[] HumanPromisePaths = { "human.HumanActivePromisesMadeList", "human.HumanPlayerPromises" };
    static readonly Dictionary<long, string> s_situationLogged = new();
    static string s_situationSave, s_shapeSave;
    static (string Save, DateTime Day)? s_situationRead;

    // the texts anywhere in a value FM returned (records, lists), without references and bare numbers
    static IEnumerable<string> Texts(object value)
    {
        switch (value)
        {
            case string text:
                text = text.Trim();
                if (text.Length >= 2 && !text.Contains("Reference[", StringComparison.Ordinal) && text.Any(char.IsLetter))
                    yield return text;
                break;
            case Dictionary<string, object> record:
                foreach (var text in record.Values.SelectMany(Texts)) yield return text;
                break;
            case IEnumerable list:
                foreach (var item in list) foreach (var text in Texts(item)) yield return text;
                break;
        }
    }

    static string Shape(object value)
    {
        try
        {
            string json = JsonSerializer.Serialize(value, new JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
            return json.Length > 400 ? json[..400] + "…" : json;
        }
        catch (Exception error) when (error is NotSupportedException or InvalidOperationException) { return value?.GetType().Name ?? "null"; }
    }

    // one promise (seen, Tottenham): qEjH kind 「出場時間の適度な増加」, Iv5a what was promised,
    // dqiL 「開始日（23/8/2027）- 期限日（22/10/2027）」, HuBD days left, adP2 how the player feels about it, ekSJ the player
    // (in the manager's list; the manager in the player's own). The days left are not kept: the text would change daily.
    static (long Player, string Text)? Promise(object value)
    {
        if (value is not Dictionary<string, object> row || row.GetValueOrDefault("qEjH") is not string kind) return null;
        string period = row.GetValueOrDefault("dqiL") as string, feeling = row.GetValueOrDefault("adP2") as string;
        string text = kind + (string.IsNullOrWhiteSpace(period) ? "" : $"（{period}）")
            + (string.IsNullOrWhiteSpace(feeling) ? "" : $"。本人：{feeling}");
        return (Planner.Id(row.GetValueOrDefault("ekSJ") as string), text);
    }

    static List<(long Player, string Text)> Promises(object list)
        => (list as IEnumerable)?.Cast<object>().Select(Promise).Where(p => p != null).Select(p => p.Value).ToList() ?? new();

    // a happiness issue: [{name: text}]; any other shape keeps its texts, without dates
    static IEnumerable<string> ConcernTexts(object value)
        => Texts(value).Where(text => !text.StartsWith("GameDate", StringComparison.Ordinal));

    // force: read again on the same game day (after the squad was read anew)
    internal static async Task RefreshSituations(bool force = false)
    {
        var scope = Ctx.Scope;
        if (scope.Save is not string save || scope.Day is not DateTime day || Last.Count == 0) return;
        if (!force && s_situationRead == (save, day)) return;
        s_situationRead = (save, day);
        if (s_situationSave != save) { s_situationSave = save; s_situationLogged.Clear(); }

        var concerns = new Dictionary<string, List<string>>();
        var promises = new Dictionary<string, List<string>>();
        var (lr, _) = await Game.Rpc(new { op = "len", path = IssuesList });
        if (scope != Ctx.Scope) return;
        int n = lr.FirstOrDefault() is double d ? (int)d : 0;
        if (n > 0)
        {
            var rows = await Game.ReadEach(IssuesList, Enumerable.Range(0, Math.Min(n, 30)).ToList(),
                new[] { "@u.Name", "@u.HappinessNegatives", "@u.ActivePromisesMadeByManager" },
                // a player with nothing to complain of leaves HappinessNegatives unanswered, which holds the whole read to its
                // timeout (5 s every time); FM answers the rest within 0.1 s
                "@u.Name", timeout: 2, var: "u");
            if (scope != Ctx.Scope) return;
            var shapes = new List<string>();
            foreach (var row in rows)
            {
                if (row?.GetValueOrDefault("@u.Name") is not string name) continue;
                var negatives = row.GetValueOrDefault("@u.HappinessNegatives");
                concerns[name] = ConcernTexts(negatives).Distinct().ToList();
                var own = Promises(row.GetValueOrDefault("@u.ActivePromisesMadeByManager")).Select(p => p.Text).Distinct().ToList();
                if (own.Count > 0) promises[name] = own;
                if (shapes.Count < 3)
                    shapes.Add($"{name}：{Shape(negatives)}");
            }
            if (s_shapeSave != save)
                Log.Add($"診断：不満の一覧 {n}人。不満の形：" + (shapes.Count == 0 ? "読めない" : string.Join(" ／ ", shapes)));
        }

        // the manager's own list covers players without a happiness issue (a promise made before he complained)
        var (hr, _) = await Game.Rpc(new { op = "read", paths = HumanPromisePaths, timeout = 3 });
        if (scope != Ctx.Scope) return;
        var human = hr.LastOrDefault() as Dictionary<string, object>;
        var managerPromises = HumanPromisePaths.SelectMany(path => Promises(human?.GetValueOrDefault(path))).ToList();
        s_shapeSave = save;

        foreach (var player in Last)
        {
            player.Concerns = concerns.GetValueOrDefault(player.Name) ?? new();
            player.Promises = (promises.GetValueOrDefault(player.Name) ?? new())
                .Concat(managerPromises.Where(p => p.Player == player.Id && player.Id > 0).Select(p => p.Text)).Distinct().ToList();
            string now = player.SituationText;
            string before = s_situationLogged.GetValueOrDefault(player.Id);
            if (now == before) continue;
            if (now != null) s_situationLogged[player.Id] = now; else s_situationLogged.Remove(player.Id);
            if (now != null)
                Log.Add($"選手の状況（FM）：{player.Name}：{now}"
                    + (player.WantsNewContract ? Settings.Current.RenewalPermitted(player.Id)
                        ? "。延長許可あり：代理人に聞き直して交渉する（合意・破談はSDの判断）"
                        : "。延長は許可されていない：監督の判断待ち" : ""));
            else if (before != null) Log.Add($"選手の状況（FM）：{player.Name}：不満・約束の表示が消えた");
        }
    }
}
