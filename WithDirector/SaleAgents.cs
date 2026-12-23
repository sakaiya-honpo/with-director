using System.Text.Json;
using System.Text.RegularExpressions;

namespace WithDirector;

// Selling starts with the player's own agent: 移籍 → 「市場の関心を代理人に確認」 (conversation 8005,
// read on Crystal Palace). The agent answers that clubs are interested, or that the player does not want to
// move; to the first the SD answers that he will wait for the offers, and they come without a transfer listing.
// Once per player per transfer window.
internal static class SaleAgents
{
    const string FileName = "sale-agents.json";
    const string LogKind = "代理人に市場の関心を確認";
    const int MustSell = 10000, Selling = 10001, AtOurPrice = 10002, AwaitOffers = 10210;
    internal const string Interest = "関心あり", NoMove = "本人に移籍の意思がない", NoAgent = "代理人がいない";

    // Answer null: the question went out and the reply has not been read yet
    internal sealed record Talk(DateTime Asked, DateTime Window, string Answer, string Said, int Tries = 1);
    const string Other = "ほかの返答";

    static (string Save, Dictionary<long, Talk> Rows) s_cache;

    static Dictionary<long, Talk> Rows(string save)
    {
        if (s_cache.Save == save && s_cache.Rows != null) return s_cache.Rows;
        try
        {
            var path = SaveFiles.For(save, FileName);
            var rows = File.Exists(path) ? JsonSerializer.Deserialize<Dictionary<long, Talk>>(File.ReadAllText(path)) ?? new() : new();
            s_cache = (save, rows);
            return rows;
        }
        catch (Exception error) when (error is JsonException or IOException or UnauthorizedAccessException)
        {
            Log.Error(LogKind + "の記録：", error);
            return null;
        }
    }

    static bool Keep(string save, long id, Talk talk)
    {
        if (Rows(save) is not { } rows) return false;
        if (talk == null) rows.Remove(id);
        else rows[id] = talk;
        try { SaveFiles.WriteText(SaveFiles.For(save, FileName), JsonSerializer.Serialize(rows, Game.Json)); return true; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Log.Error(LogKind + "の記録：", error);
            return false;
        }
    }

    static Talk This(string save, long id, DateTime windowStart, DateTime day)
        => Rows(save)?.GetValueOrDefault(id) is { } talk && talk.Window == windowStart && talk.Asked <= day ? talk : null;

    // what the agent said in this window, for the plan's rows
    internal static string Said(long id, DateTime windowStart)
        => Ctx.SaveKey is string save && Ctx.CurrentGameDay is DateTime day && This(save, id, windowStart, day) is { Answer: not null } talk
            ? $"代理人（{talk.Asked:M/d}）：{talk.Answer}" : null;

    // the agent has had his chance: nothing he can do, or the offers he promised have had their time
    internal static bool Waited(long id, DateTime windowStart, DateTime day)
        => Ctx.SaveKey is string save && This(save, id, windowStart, day) is { Answer: not null } talk
            && (talk.Answer is NoMove or NoAgent || (day - talk.Asked).TotalDays >= (SdJudgement.Current.Frugal >= 0.5 ? 21 : 14));

    static Dictionary<string, object> Map(object value) => value as Dictionary<string, object>;
    static object Key(object value, string key) => Map(value)?.GetValueOrDefault(key);
    static List<object> List(object value) => value as List<object> ?? new();
    static object Ref(string name, string refText) => new { op = "var", name, refText };
    static object Var(string name, string path) => new { op = "var", name, path };
    static object Read(params string[] paths) => new { op = "read", timeout = 4, paths };

    sealed record Screen(object Npc, List<string> Lines, List<object> Groups)
    {
        internal (int Group, int Question) Find(int code)
        {
            for (int group = 0; group < Groups.Count; group++)
            {
                int question = List(Key(Groups[group], "5CDl")).FindIndex(item => Key(item, "even") is 34d
                    && Key(item, "sf3p") is double response && response == code && Key(item, "0xDm") is true);
                if (question >= 0) return (group, question);
            }
            return (-1, -1);
        }
        internal bool Has(int code) => Find(code).Group >= 0;
    }

    static object[] Open(string conversation)
        => new[] { Ref("saleAgent", conversation), Var("saleAgentSpeak", "@saleAgent.SpeakTo"), Var("saleAgentActions", "@saleAgentSpeak.Actions") };

    static async Task<Screen> Look(string conversation, long agent)
    {
        var (reply, _) = await Game.Rpc(Open(conversation).Append(Read("@saleAgentActions.PrimaryNpcWithActions")).ToArray());
        var npc = Key(reply.LastOrDefault(), "@saleAgentActions.PrimaryNpcWithActions");
        if (Planner.Id(Key(npc, " J1h") as string) != agent) return null;
        var lines = List(Key(npc, "90jx")).Select(line => Key(line, "Strn") as string)
            .Where(text => !string.IsNullOrWhiteSpace(text)).ToList();
        return new(npc, lines, List(Key(Key(npc, "acti"), "Wqt6")));
    }

    static async Task<bool> Press(string conversation, (int Group, int Question) button)
    {
        var (sent, _) = await Game.Rpc(Open(conversation).Concat(new object[]
        {
            Var("saleAgentNpc", "@saleAgentActions.PrimaryNpcWithActions"),
            new
            {
                op = "event", id = "00000022", target = "@saleAgent.SpeakTo",
                data = new
                {
                    record = new
                    {
                        @base = new { @ref = "@saleAgentNpc", field = new object[] { "acti", "Wqt6", button.Group, "5CDl", button.Question } },
                        keep = new[] { "zcpV", "sf3p", "BuQp", "BuQv", "acdt" },
                        set = new Dictionary<string, object> { [" J1h"] = new { @ref = "@saleAgentNpc", field = new object[] { " J1h" } } },
                    },
                },
            },
            new { op = "wait", ms = 1200 },
        }).ToArray());
        return sent.ElementAtOrDefault(4) is true;
    }

    // FM's own words, without the leave-taking
    static string Words(IEnumerable<string> lines)
        => string.Join("", lines.Where(line => !Regex.IsMatch(line, "^(どうも|ありがとうございました|これでお話が終わり)")));

    static string Classify(Screen screen)
        => screen.Has(AwaitOffers) || screen.Lines.Any(line => line.Contains("適正なオファーが来れば")) ? Interest
            : screen.Lines.Any(line => line.Contains("本人には今のところ興味がありません")) ? NoMove : null;

    internal static async Task Ask(SquadEval.Player player, DateTime windowStart, (string Save, string Session, DateTime? Day) scope)
    {
        if (!SdListing.CanAct || scope != Ctx.Scope || scope.Save is not string save || scope.Day is not DateTime day || player.Id <= 0
            || Settings.Current.SaleStance(player.Id) == SquadEval.StanceProtect || Departures.Gone(player.Id)
            || LoanReview.StillOnLoan(player.Id) || SquadEval.SaleProtected(player) || Rows(save) == null) return;
        var talk = This(save, player.Id, windowStart, day);
        if (talk?.Answer != null) return;
        // a signing of this window is not shopped around
        if ((NewSignings.Joined(player.Id) ?? await SaleExecution.Joined(player.Id)) is DateTime joined && joined >= windowStart.AddMonths(-1)) return;

        var (identity, _) = await Game.Rpc(Read("human"));
        string manager = Key(identity.FirstOrDefault(), "human") as string;
        var context = Regex.Match(manager ?? "", @"1198877028:(\d+),");
        if (!context.Success || Planner.Id(manager) <= 0 || scope != Ctx.Scope) return;
        string person = $"825307168:28,1198877028:{context.Groups[1].Value},1685218662:{player.Id}";
        var (read, _) = await Game.Rpc(Ref("salePlayer", person), Read("@salePlayer.Agent"));
        var held = Map(read.LastOrDefault());
        if (held == null || !held.ContainsKey("@salePlayer.Agent") || scope != Ctx.Scope) return;
        long agent = Planner.Id(held["@salePlayer.Agent"] as string);
        if (agent <= 0)
        {
            Keep(save, player.Id, new(day, windowStart, NoAgent, ""));
            return;
        }
        string conversation = $"825307168:23,846619749:-8388609,879379314:1,1198877028:{context.Groups[1].Value},1226860613:-1,1348620377:{Planner.Id(manager)},1416067175:8005,1767523180:{agent},1985038696:{player.Id}";
        var screen = await Look(conversation, agent);
        if (screen == null || scope != Ctx.Scope) return;

        // the harder the player has to go, the plainer the SD is about it
        int code = player.RegistrationExit ? MustSell : player.SellClass == "積極売却" ? Selling : AtOurPrice;
        // a question whose reply never showed is put once more on a later day, if FM still offers it
        bool asked = false;
        if (screen.Has(code) && (talk == null || talk.Asked < day && talk.Tries < 2))
        {
            if (!await Ctx.MatchesLiveTeam() || scope != Ctx.Scope) return;
            // kept before sending: a question that went out must not be repeated
            talk = new(day, windowStart, null, "", (talk?.Tries ?? 0) + 1);
            if (!Keep(save, player.Id, talk)) return;
            if (!await Press(conversation, screen.Find(code))) { Keep(save, player.Id, null); return; }
            asked = true;
            for (int attempt = 0; attempt < 3; attempt++)
            {
                if (attempt > 0) await Task.Delay(700);
                screen = await Look(conversation, agent);
                if (screen == null || scope != Ctx.Scope) return;
                if (!screen.Has(code)) break;
            }
        }
        // the question gone from the screen and an answer in its place that the app does not know: kept in FM's words
        string answer = Classify(screen) ?? (asked && !screen.Has(code) && Words(screen.Lines).Length > 0 ? Other : null);
        if (answer == null)
        {
            if (asked) Log.Add($"{LogKind}：{player.Name}：返答を読めない（{Words(screen.Lines)}）");
            return;
        }
        string said = Words(screen.Lines);
        if (screen.Has(AwaitOffers))
        {
            if (!await Ctx.MatchesLiveTeam() || scope != Ctx.Scope || !await Press(conversation, screen.Find(AwaitOffers))) return;
            said += "→ オファーを待つと返答";
        }
        Keep(save, player.Id, new(talk?.Asked ?? day, windowStart, answer, said));
        Log.Add($"{LogKind}：{player.Name}：{answer}。{said}");
        NegotiationLog.Record(save, day, $"saleagent:{player.Id}", player.Name, LogKind, answer, said);
    }
}
