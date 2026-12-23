namespace WithDirector;

// What FM is waiting on the manager for after the SD's round: transfer messages still unanswered (an offer, a reply,
// an agreement, a final decision). For a window left to the app while the manager only watches the log:
// each one is listed above the log with the SD's latest word on
// that player, and written to the log once when it appears.
internal static class ManagerQueue
{
    internal sealed record Waiting(long Id, string Title, string Why);

    const string Kind = "監督の対応待ち";
    const int FinalDecisionCard = 85;
    static readonly int[] TransferCards = { 19, 25, 60, 82, FinalDecisionCard, 87, 421 };

    // a message the SD is about to answer is not the manager's to wait for: the day's run ends before the replies are
    // dealt with (Hannibal, Casadó, Tottenham), so a message is listed once it has stayed open this long
    static readonly TimeSpan Grace = TimeSpan.FromSeconds(90);

    // still open this long after it appeared: the SD looks at the replies once more, for a change that went unseen
    static readonly TimeSpan Again = TimeSpan.FromSeconds(25);

    static string s_save;
    static readonly HashSet<long> s_rechecked = new();
    static readonly HashSet<long> s_seen = new();
    static readonly Dictionary<long, DateTime> s_open = new();
    internal static List<Waiting> Current { get; private set; } = new();
    internal static event Action<List<Waiting>, int> Changed; // all waiting, how many are new

    static List<Waiting> s_inbox = new();

    static void Publish(int added)
    {
        var rows = s_inbox.ToList();
        if (added == 0 && rows.SequenceEqual(Current)) return;
        Current = rows;
        Changed?.Invoke(rows, added);
    }

    internal static async Task Refresh()
    {
        if (Game.ReadOnly) return;
        var scope = Ctx.Scope;
        if (scope.Save is not string save) return;
        var items = await Inbox.Recent();
        if (scope != Ctx.Scope) return;
        if (s_save != save) { s_save = save; s_seen.Clear(); s_open.Clear(); s_rechecked.Clear(); s_inbox = new(); Current = new(); }
        var log = NegotiationLog.Recent(save);
        var open = items.Where(item => item.Id > 0 && item.CanRespond && !item.Responded && TransferCards.Contains((int)item.Card))
            .DistinctBy(item => item.Id).ToList();
        var now = DateTime.UtcNow;
        foreach (long gone in s_open.Keys.Except(open.Select(item => (long)item.Id)).ToList()) s_open.Remove(gone);
        foreach (var item in open) s_open.TryAdd(item.Id, now);
        if (open.Count(item => (int)item.Card != FinalDecisionCard && now - s_open[item.Id] >= Again
                && s_rechecked.Add(item.Id)) > 0)
            OfferPolicy.Recheck();
        // Keep identified SD negotiations on the regular reply loop, including after a transient read failure.
        var owned = open.Where(item => Negotiation.OwnedReply(item) || Negotiation.OwnedContract(item) || Negotiation.OwnedLoanBack(item)).ToList();
        if (owned.Any(item => now - s_open[item.Id] >= Again))
        {
            OfferPolicy.Recheck();
            foreach (var item in owned) s_open[item.Id] = now;
        }
        open.RemoveAll(owned.Contains);
        // the final decision is the manager's from the start
        var rows = open.Where(item => (int)item.Card == FinalDecisionCard || now - s_open[item.Id] >= Grace)
            .Select(item => new Waiting(item.Id, item.Title ?? "（件名を読めない）", Why(item, log))).ToList();
        var added = rows.Where(row => s_seen.Add(row.Id)).ToList();
        foreach (var row in added)
        {
            Log.Add($"{Kind}：{row.Title}。{row.Why}");
            NegotiationLog.Record($"queue:{row.Id}", row.Title, Kind, "対応待ち", row.Why);
        }
        s_inbox = rows;
        Publish(added.Count);
    }

    // newest first: the SD's latest entry about a player the message names
    static string Why(Inbox.Item item, List<NegotiationLog.Entry> log)
    {
        if ((int)item.Card == FinalDecisionCard) return "最終決定は監督。FMで承認するか取り消すかを選ぶ";
        string text = $"{item.Title} {item.Body}";
        var entry = log.FirstOrDefault(row => row.Kind != Kind && Names(text, row.Player));
        return entry == null ? "SDは返答していない。FMで確認" : $"SDの直近の判断：{entry.Result}（{entry.Reason}）。FMで確認";
    }

    // the whole name, or the family name FM uses in a headline
    static bool Names(string text, string player)
    {
        if (string.IsNullOrWhiteSpace(player)) return false;
        if (text.Contains(player, StringComparison.Ordinal)) return true;
        string family = player.Split(' ')[^1];
        return family.Length >= 4 && family != player && text.Contains(family, StringComparison.Ordinal);
    }
}
