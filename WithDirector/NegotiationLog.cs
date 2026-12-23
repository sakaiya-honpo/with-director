using System.Text.Json;

namespace WithDirector;

internal static class NegotiationLog
{
    // English: the reason as an English FM had it, whose own words are no longer known after a restart
    internal sealed record Entry(string Club, string Case, DateTime? Day, string Player,
        string Kind, string Result, string Reason, string English = null);

    static readonly object Gate = new();
    const string FileName = "negotiation-log.jsonl";
    static string SharedPath => Path.Combine(SaveFiles.Root, FileName); // every save's, up to 0.9.11
    sealed record Book(List<Entry> Entries, Dictionary<string, Entry> Latest);
    static readonly Dictionary<string, Book> Books = new();
    internal static event Action<Entry> Added;

    // Keep the original JSONL intact. Old renewal notifications were inferred, never inbox items.
    internal static string RenewalResult(string player, string reason)
    {
        string text = (reason ?? "").Trim();
        if (text.StartsWith(player + "  ", StringComparison.Ordinal)) text = text[player.Length..].Trim();
        if (text.StartsWith("SD方針：")) return text;
        if (text.StartsWith("契約期間が役員会の上限（") && text.EndsWith("提示は保留（契約期間は監督が調整）。"))
            return "SD方針：" + text.Replace("提示は保留（契約期間は監督が調整）", "未提示");
        if (text.Contains("確定を送ったが")) return "ERROR 送信済み。FMで契約更新を確認できなかった。";
        if (text.Contains("契約の最終確定待ち"))
        {
            text = text.Replace("契約の最終確定待ち。", "").Trim();
            return "ERROR " + (text.Length == 0 ? "旧記録に契約の送信・成立を確認できる情報なし。" : text + " 契約成立は未確認。");
        }
        text = text.Replace("提示は保留（契約期間は監督が調整）", "未提示");
        if (text.Contains("ERROR ")) return text[text.IndexOf("ERROR ", StringComparison.Ordinal)..];
        if (text.Length == 0) return "ERROR 交渉結果を取得できない。";
        if (new[] { "確認できない", "確認できず", "読めない", "できなかった", "できない", "上限を超える",
            "保留", "照合待ち", "未提示", "通らず", "進めなかった", "上限に達した", "未取得", "未確認" }.Any(text.Contains))
            return "ERROR " + text.Replace("提示は保留", "未提示").Replace("保留（", "未提示（").Replace("保留", "未完了");
        return text;
    }

    static Entry ForDisplay(Entry entry)
    {
        if (!entry.Case.StartsWith("renewal:", StringComparison.Ordinal)) return entry;
        if (entry.Result == "交渉結果" && entry.Reason?.Trim() is string old
            && (old == entry.Player + "  契約の最終確定待ち。" || old == "契約の最終確定待ち。"))
            return entry with { Result = "旧記録", Reason = "旧版の記録に提示・成立の証拠なし" };
        var reason = RenewalResult(entry.Player, entry.Reason);
        if (reason.StartsWith("SD方針：")) return entry with { Reason = reason, Result = "条件不適合" };
        return entry with { Reason = reason, Result = reason.StartsWith("ERROR ") ? "ERROR" : entry.Result };
    }

    static IEnumerable<string> SharedLines(string club) => File.Exists(SharedPath)
        ? File.ReadLines(SharedPath).Where(line => line.Contains(club, StringComparison.Ordinal)) : Enumerable.Empty<string>();

    // the save's part of the old shared file becomes its own file
    internal static void Materialize(string club)
    {
        lock (Gate)
        {
            string path = SaveFiles.For(club, FileName);
            if (File.Exists(path)) return;
            var lines = SharedLines(club).ToList();
            if (lines.Count > 0) SaveFiles.WriteText(path, string.Join(Environment.NewLine, lines) + Environment.NewLine);
        }
    }

    static Book Load(string club)
    {
        if (club == null) return new(new(), new());
        if (Books.TryGetValue(club, out var book)) return book;
        var entries = new List<Entry>();
        string path = SaveFiles.For(club, FileName);
        if (File.Exists(path) || File.Exists(SharedPath))
            foreach (string line in File.Exists(path) ? File.ReadLines(path) : SharedLines(club))
            {
                try
                {
                    // records taken over from another line carry its key
                    if (JsonSerializer.Deserialize<Entry>(line) is Entry read && (read with { Club = club }) is var entry
                        && !string.IsNullOrWhiteSpace(entry.Case))
                        if (!entry.Case.StartsWith("renewal-final:", StringComparison.Ordinal)) entries.Add(ForDisplay(entry));
                }
                catch (JsonException) { }
            }
        var latest = new Dictionary<string, Entry>();
        foreach (var entry in entries)
        {
            FmLocale.Remember(entry.Reason, entry.English);
            latest[entry.Case] = entry with { English = null };
        }
        return Books[club] = new(entries, latest);
    }

    internal static List<Entry> Recent(string club)
    {
        lock (Gate)
        {
            return Load(club).Entries.AsEnumerable().Reverse().Take(500).ToList();
        }
    }

    internal static Entry Find(string club, string id)
    {
        lock (Gate)
        {
            return Load(club).Latest.GetValueOrDefault(id);
        }
    }

    internal static void Record(string id, string player, string kind, string result, string reason)
        => Record(Ctx.SaveKey, Ctx.CurrentGameDay, id, player, kind, result, reason);

    internal static void Confirm(string club, string id, string result, string reason)
    {
        var previous = Find(club, id);
        if (previous != null) Record(club, Ctx.CurrentGameDay, id, previous.Player, previous.Kind, result, reason);
    }

    internal static void Record(string club, DateTime? day, string id, string player, string kind, string result, string reason)
    {
        if (Game.ReadOnly || string.IsNullOrWhiteSpace(club) || string.IsNullOrWhiteSpace(id)
            || string.IsNullOrWhiteSpace(player) || string.IsNullOrWhiteSpace(result)) return;
        var entry = new Entry(club, id, day, player, kind, result,
            string.IsNullOrWhiteSpace(reason) ? "理由の記録なし" : reason);
        entry = ForDisplay(entry);
        try
        {
            lock (Gate)
            {
                Materialize(club);
                var book = Load(club);
                if (book.Latest.TryGetValue(id, out var last) && last == (entry with { Day = last.Day })) return;
                string path = SaveFiles.For(club, FileName);
                Directory.CreateDirectory(Path.GetDirectoryName(path));
                string english = AppText.Out(entry.Reason);
                File.AppendAllText(path, JsonSerializer.Serialize(english == entry.Reason ? entry : entry with { English = english }, Game.Json) + Environment.NewLine);
                book.Entries.Add(entry);
                book.Latest[id] = entry;
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Log.Error("交渉ログの保存：", error);
            return;
        }
        Added?.Invoke(entry);
    }
}
