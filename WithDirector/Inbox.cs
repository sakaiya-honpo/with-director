namespace WithDirector;

// The manager's 要対応 messages and their buttons, through the relay.
// Lists: human.Club.MainTeam.Manager.ManagerAllAgendaTasks (offers, meetings...) and ManagerNextMatchTasks (press...).
// Buttons: SpeakTo.Actions.PrimaryNpcWithActions = {" J1h": NPC, "acti": {"Wqt6": [{9hWl label, zcpV, sf3p, BuQp, BuQv, acdt...}]}}
// Pressing one (recorded, replayed OK the same day):
// SendEvent(0x1B, <SpeakTo>, {" J1h": NPC, zcpV, sf3p, BuQp, BuQv, acdt}) with the pressed action's values.
internal static class Inbox
{
    static readonly string[] Lists =
    {
        "human.Club.MainTeam.Manager.ManagerAllAgendaTasks",
        "human.Club.MainTeam.Manager.ManagerNextMatchTasks",
    };

    static readonly string[] Fields = { "NewsTitleString", "NewsBodyString", "NewsItemAction", "DynamicCardId", "UniqueId", "CanRespond", "NewsHasResponded", "NewsPersonSender.Name" };
    const int ListProbeTimeoutSeconds = 2;
    const int ReplyProbeTimeoutSeconds = 5;

    internal sealed class Item
    {
        public string List, Reference; public int Index;
        public long Id; public string Title, Body, From; public double Kind, Card;
        public bool CanRespond, Responded;
        public List<string> Buttons = new();
        // a single transfer offer message: the player and the clubs, from its 「オファーを確認」 button (SUAq).
        // OfferClubRef (kEd5 3) is the buying club: the other club for an offer we receive, our own club for the
        // reply to a bid we sent, where the selling club is OfferSellerRef (kEd5 4, seen on a club's reply).
        public long OfferPlayerRef, OfferClubRef, OfferSellerRef;
        public override string ToString() => $"{Title}（{From}）";
    }

    internal static List<Item> Last = new();

    // Readers that only look may reuse the listing for a few seconds if no action was sent to the game.
    static bool _dirty = true;
    static DateTime _listedAt = DateTime.MinValue;
    static (string Save, string Session, DateTime? Day) _listedScope;
    internal static void MarkDirty() => _dirty = true;

    internal static async Task<List<Item>> Recent(double maxAgeSeconds = 10)
        => !_dirty && _listedScope == Ctx.Scope && (DateTime.UtcNow - _listedAt).TotalSeconds < maxAgeSeconds ? Last : await List();

    static object Var(string name, string path, int? index = null) =>
        index.HasValue ? new { op = "var", name, path, index = index.Value } : new { op = "var", name, path };

    static object NewsRef(string reference) => new { op = "var", name = "n", refText = reference };

    static string RefBody(string value)
    {
        int start = value?.IndexOf('[') ?? -1;
        return start >= 0 && value.EndsWith(']') ? value[(start + 1)..^1] : null;
    }

    internal static async Task<List<Item>> List()
    {
        var saveScope = Ctx.Scope;
        var clock = System.Diagnostics.Stopwatch.StartNew();
        _dirty = false;
        var res = new List<Item>();
        var missing = new Dictionary<string, int>();
        int skippedButtons = 0;
        string run = $"djpq.inbox{Guid.NewGuid():N}";
        void Miss(string field) => missing[field] = missing.GetValueOrDefault(field) + 1;
        var (top, _) = await Game.Rpc(new { op = "read", timeout = ListProbeTimeoutSeconds, paths = Lists });
        var snapshots = top.FirstOrDefault() as Dictionary<string, object>;
        foreach (var list in Lists)
        {
            var refs = snapshots?.GetValueOrDefault(list) as List<object>;
            int n = refs?.Count ?? 0;
            if (refs == null)
            {
                var (lengths, _) = await Game.Rpc(new { op = "len", path = list });
                n = lengths.FirstOrDefault() is double count ? (int)count : 0;
            }
            for (int i = 0; i < Math.Min(n, 20); i++)
            {
                string scope = $"{run}.p{res.Count}";
                string news = scope + ".n", speak = scope + ".s", actions = scope + ".a";
                string primary = actions + ".PrimaryNpcWithActions";
                var entry = new Game.Var { name = news, from = list, index = i };
                string reference = RefBody(refs?.ElementAtOrDefault(i) as string);
                Dictionary<string, object> fields;
                string prefix;
                if (reference != null)
                {
                    prefix = "@n.";
                    var (r, _) = await Game.Rpc(NewsRef(reference),
                        new { op = "read", timeout = ListProbeTimeoutSeconds, paths = Fields.Select(field => prefix + field).ToArray() });
                    fields = r.LastOrDefault() as Dictionary<string, object>;
                }
                else
                {
                    prefix = news + ".";
                    fields = await Game.Probe(Fields.Select(field => prefix + field).Prepend(news), new() { entry }, ListProbeTimeoutSeconds);
                    reference = RefBody(fields.GetValueOrDefault(news) as string);
                }
                object V(string field) => fields?.GetValueOrDefault(prefix + field);
                foreach (string field in Fields)
                    if (V(field) == null) Miss(field);
                var it = new Item
                {
                    List = list, Index = i, Reference = reference,
                    Id = V("UniqueId") is double id ? (long)id : -1,
                    Title = V("NewsTitleString") as string,
                    Body = V("NewsBodyString") as string,
                    From = V("NewsPersonSender.Name") as string,
                    Kind = V("NewsItemAction") is double k ? k : -1,
                    Card = V("DynamicCardId") is double c ? c : -1,
                    CanRespond = V("CanRespond") is bool cr && cr,
                    Responded = V("NewsHasResponded") is bool hr && hr,
                };
                Dictionary<string, object> p = null;
                if (V("CanRespond") is false || V("NewsHasResponded") is true) skippedButtons++;
                else
                {
                    // a message with no talk behind it waited out the whole read on every listing (5 s):
                    // a short look at its SpeakTo first
                    if (reference != null && await Game.HasSpeakTo(reference))
                    {
                        const string actionsPath = "@a.PrimaryNpcWithActions";
                        var (result, _) = await Game.Rpc(NewsRef(reference),
                            Var("s", "@n.SpeakTo"), Var("a", "@s.Actions"),
                            new { op = "read", timeout = ListProbeTimeoutSeconds, paths = new[] { actionsPath } });
                        p = (result.LastOrDefault() as Dictionary<string, object>)?.GetValueOrDefault(actionsPath) as Dictionary<string, object>;
                    }
                    else if (reference == null)
                    {
                        var reply = await Game.Probe(new[] { primary }, new()
                        {
                            entry,
                            new() { name = speak, from = news + ".SpeakTo" },
                            new() { name = actions, from = speak + ".Actions" },
                        }, it.CanRespond ? ReplyProbeTimeoutSeconds : ListProbeTimeoutSeconds);
                        p = reply.GetValueOrDefault(primary) as Dictionary<string, object>;
                    }
                    if (p == null) Miss("PrimaryNpcWithActions");
                }
                if ((p?.GetValueOrDefault("acti") as Dictionary<string, object>)?.GetValueOrDefault("Wqt6") is List<object> acts)
                {
                    it.Buttons = acts.OfType<Dictionary<string, object>>().Select(a => a.GetValueOrDefault("9hWl") as string ?? "?").ToList();
                    // SUAq entries: kEd5 0 = player, 3 = bidding club (seen on 「オファーを確認」)
                    foreach (var a in acts.OfType<Dictionary<string, object>>())
                        foreach (var q in (a.GetValueOrDefault("SUAq") as List<object>)?.OfType<Dictionary<string, object>>() ?? Enumerable.Empty<Dictionary<string, object>>())
                        {
                            var m = System.Text.RegularExpressions.Regex.Match(q.GetValueOrDefault("0JJ4") as string ?? "", @"1685218662:(\d+)\]");
                            if (!m.Success) continue;
                            var kind = q.GetValueOrDefault("kEd5") is double kd ? (int)kd : -1;
                            if (kind == 0 && (q.GetValueOrDefault("0JJ4") as string ?? "").StartsWith("PersonReference")) it.OfferPlayerRef = long.Parse(m.Groups[1].Value);
                            if (kind == 3 && (q.GetValueOrDefault("0JJ4") as string ?? "").StartsWith("ClubReference")) it.OfferClubRef = long.Parse(m.Groups[1].Value);
                            if (kind == 4 && (q.GetValueOrDefault("0JJ4") as string ?? "").StartsWith("ClubReference")) it.OfferSellerRef = long.Parse(m.Groups[1].Value);
                        }
                }
                res.Add(it);
            }
        }
        if (saveScope != Ctx.Scope) return new();
        Last = res;
        _listedScope = saveScope;
        _listedAt = DateTime.UtcNow;
        if (clock.Elapsed.TotalSeconds >= 2.5)
            Log.Add($"受信一覧：{res.Count}件・{clock.Elapsed.TotalSeconds:0.0}秒、返答対象外 {skippedButtons}件"
                + (missing.Count == 0 ? "" : "、未応答 " + string.Join("／", missing.Select(pair => $"{pair.Key} {pair.Value}件"))));
        return res;
    }

    // Resolve the same notification again before sending its action.
    internal static Task<string> Respond(long id, string label) => Respond(id, label, null);

    internal static async Task<bool?> ReadResponseState(Item item)
    {
        if (item?.Reference == null || item.Id <= 0) return null;
        var (result, _) = await Game.Rpc(NewsRef(item.Reference),
            new { op = "read", timeout = 2, paths = new[] { "@n.UniqueId", "@n.NewsHasResponded" } });
        return result.LastOrDefault() is Dictionary<string, object> values
            && values.GetValueOrDefault("@n.UniqueId") is double id && (long)id == item.Id
            ? values.GetValueOrDefault("@n.NewsHasResponded") as bool? : null;
    }

    internal static async Task<string> Respond(long id, string label, Func<Item, bool> eligible)
    {
        var items = await List();
        var matches = items.Where(item => item.Id == id && id > 0 && item.CanRespond && !item.Responded)
            .DistinctBy(item => item.Reference ?? $"{item.List}/{item.Index}").ToList();
        if (matches.Count != 1) return $"返答待ちメッセージ {id} を1件に特定できない";
        return await Send(matches[0], label, eligible);
    }

    // a message the caller has just found in a fresh listing: answered without listing the inbox again (each listing
    // reads every message, about 3 s; an answer listed it twice, six loan offers answered on one day took 30 s)
    internal static async Task<string> Respond(Item fresh, string label, Func<Item, bool> eligible)
    {
        if (fresh?.Reference == null || fresh.Id <= 0 || !fresh.CanRespond || fresh.Responded)
            return await Respond(fresh?.Id ?? -1, label, eligible);
        return await Send(fresh, label, eligible);
    }

    static async Task<string> Send(Item it, string label, Func<Item, bool> eligible)
    {
        long id = it.Id;
        if (eligible != null && !eligible(it)) return "通知が途中承諾の条件を満たさない。";
        int k = it.Buttons.IndexOf(label);
        if (k < 0) return $"ボタン「{label}」がない（{string.Join(" / ", it.Buttons)}）";
        var (r, log) = await Game.Rpc(
            it.Reference == null ? Var("n", it.List, it.Index) : NewsRef(it.Reference),
            // no other read under @n first: once a field of the message has answered, SpeakTo does not
            Var("s", "@n.SpeakTo"),
            Var("a", "@s.Actions"),
            Var("p", "@a.PrimaryNpcWithActions"),
            new
            {
                op = "event", id = "0000001B", target = "@n.SpeakTo",
                data = new
                {
                    record = new
                    {
                        @base = new { @ref = "@p", field = new object[] { "acti", "Wqt6", k } },
                        keep = new[] { "zcpV", "sf3p", "BuQp", "BuQv", "acdt" },
                        set = new Dictionary<string, object> { [" J1h"] = new { @ref = "@p", field = new object[] { " J1h" } } },
                    },
                },
            },
            new { op = "wait", ms = 1000 });
        var sent = r.ElementAtOrDefault(4) is bool b && b;
        if (!sent) return "送れなかった：" + string.Join(" / ", log);
        _dirty = true;
        // the message itself is read again; the whole inbox only when it cannot be
        bool still;
        var (check, _) = it.Reference == null ? (new List<object>(), new List<string>())
            : await Game.Rpc(NewsRef(it.Reference), new { op = "read", timeout = 2, paths = new[] { "@n.UniqueId", "@n.NewsHasResponded" } });
        if (check.LastOrDefault() is Dictionary<string, object> row && row.GetValueOrDefault("@n.UniqueId") is double read && (long)read == id
            && row.GetValueOrDefault("@n.NewsHasResponded") is bool answered)
            still = !answered;
        else still = (await List()).Any(x => x.Id == id && !x.Responded);
        Log.Add($"返答: {it.Title}「{label}」→ {(still ? "まだ返答待ち" : "対応済")}");
        return still ? "送ったけど、まだ返答待ちのまま" : "対応済";
    }

    // A club's answer arrives as a message while the talk behind it is closed: its draft can only be edited and sent
    // after the talk is opened from the message, as 「オファーを確認」 does (event 0x1F on its SpeakTo).
    // A talk of ours still standing at 「会話を終了」 (left over from 「オファー」) is ended first.
    internal static async Task<bool> OpenReplyTalk(Item item, string session)
    {
        if (await Game.HasSpeakTo(session))
        {
            var (buttons, _) = await Transfers.SessionButtons(session);
            if (!buttons.SequenceEqual(new[] { "会話を終了" })) return true;
            if (!await Transfers.Press(session, 0)) return false;
            await Task.Delay(800);
        }
        if (item?.Reference == null) return false;
        await Game.Rpc(new { op = "var", name = "replyNews", refText = item.Reference },
            new { op = "var", name = "replyNewsTalk", path = "@replyNews.SpeakTo" },
            new { op = "event", id = "0000001F", target = "@replyNews.SpeakTo" }, new { op = "wait", ms = 2000 });
        if (!await Game.HasSpeakTo(session)) return false;
        var (opened, _) = await Transfers.SessionButtons(session);
        return opened.Count > 0 && !opened.SequenceEqual(new[] { "会話を終了" });
    }

    const string GameDate = "game.CurrentGameDate";
    static readonly string[] RequiredTasks = { "game.ImmediateUserRequiredTask", "game.FutureUserRequiredTask" };
    const int AdvancePresses = 3, AdvanceSameReads = 4, AdvancePollMs = 750, AdvanceWaitSeconds = 180;

    // FM's 「進行」 (0x0D) on the game object. Sent through the relay it does not open the waiting messages as the screen
    // does, so with unread messages the date stays: they are then marked read (0x63 on human) and 進行 is sent again
    // (Bayer test save: stayed after a plain press and moved to 09-08 after this).
    // Nothing is answered here and a match is never skipped. Returns whether the date moved and the line shown to the
    // manager. stop: asked before each further press (the switch was turned off while waiting).
    internal static async Task<(bool Moved, string Line)> Continue(Func<bool> stop = null, Action<string> status = null)
    {
        string before = await ReadGameDate();
        if (before == null) return (false, "FMの日付を読めないため、進行を送らなかった");
        for (int press = 0; press < AdvancePresses; press++)
        {
            if (stop?.Invoke() == true) return (false, "自動進行：オフ（日付は変わっていない）");
            if (!await Ctx.MatchesLiveTeam()) return (false, "FMのセーブか担当チームを確認できず、進行を中断");
            var advance = new { op = "event", id = "0000000D", target = "game" };
            status?.Invoke("FMに進行を送信中…");
            var sending = System.Diagnostics.Stopwatch.StartNew();
            var (result, _) = press == 0
                ? await Game.Rpc(advance)
                : await Game.Rpc(new { op = "event", id = "00000063", target = "human" }, advance);
            bool sent = result.LastOrDefault() is true;
            Log.Add($"FMへの進行送信：{sending.Elapsed.TotalSeconds:0.00}秒（{(sent ? "受付済み" : "受付未確認")}）");
            if (!sent) return (false, "FMへ進行を送れなかった");
            status?.Invoke("進行送信済み。FMの日付更新待ち…");
            string now = await WaitForGameDate(before);
            if (now == null) return (false, "FMへ進行を送ったが、日付を読み直せない。FM画面を確認");
            if (now != before)
                return (true, $"FMを進行：{FmDate.Read(before):yyyy/M/d} → {FmDate.Read(now):yyyy/M/d}"
                    + (press > 0 ? "（未読メッセージを既読にして進行）" : ""));
        }
        var waiting = await WaitingForManager();
        return (false, waiting != null ? $"FMが要対応で停止：{waiting}" : "FMへ進行を送ったが、日付が変わらない。FM画面を確認");
    }

    // The required task FM shows in place of 「次へ」, as a text that changes when the task does (null: none).
    // Read = false: FM did not answer.
    internal static async Task<(bool Read, string Task)> RequiredTask()
    {
        var (rows, _) = await Game.Rpc(new { op = "read", timeout = 3, paths = RequiredTasks });
        if (rows.FirstOrDefault() is not Dictionary<string, object> tasks || tasks.Count == 0) return (false, null);
        var blocking = RequiredTasks.Select(path => tasks.GetValueOrDefault(path) as Dictionary<string, object>)
            .Where(task => task?.GetValueOrDefault("5yYr") is string label && label != "次へ")
            .Select(task => $"{task["5yYr"]}|{task.GetValueOrDefault("110 ")}").ToList();
        return (true, blocking.Count == 0 ? null : string.Join("／", blocking));
    }

    static async Task<string> ReadGameDate()
        => (await Game.Probe(new[] { GameDate }, timeout: 2)).GetValueOrDefault(GameDate) is string date
            && FmDate.Read(date) != null ? date : null;

    // The new date value; the old one once FM has answered with it several times in a row; null when it stops answering.
    // While FM processes a day the reads fail, and those do not count.
    static async Task<string> WaitForGameDate(string before)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        int same = 0;
        while (clock.Elapsed.TotalSeconds < AdvanceWaitSeconds)
        {
            await Task.Delay(AdvancePollMs);
            string now = await ReadGameDate();
            if (now == null) { same = 0; continue; }
            if (now != before) return now;
            if (++same >= AdvanceSameReads) return before;
        }
        return null;
    }

    // The unanswered message FM is stopped on, when it names a required task.
    static async Task<string> WaitingForManager()
    {
        if ((await RequiredTask()).Task == null) return null;
        MarkDirty();
        return (await List()).FirstOrDefault(item => item.CanRespond && !item.Responded
            && item.Buttons.Any(button => button != "配信頻度の変更"))?.ToString();
    }
}
