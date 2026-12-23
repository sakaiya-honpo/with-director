using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace WithDirector;

// A folder of records taken back to a game day: what came after it has not happened in the loaded game.
internal static class SaveTrim
{
    // the field that says on which day a row was made
    static readonly (string File, string Field)[] Rows =
    {
        ("agent-answers.json", "On"), ("agent-inquiries.json", "Asked"), ("candidates.json", "Day"), ("shadow-list.json", "Checked"),
        ("loan-history.json", "Observed"), ("loan-recalls.json", "Asked"), ("sale-agents.json", "Asked"), ("sale-base-values.json", "Noted"),
        ("sale-sd-values.json", "Noted"), ("signing-reviews.json", "Joined"), ("loan-bids.json", "Opened"), ("free-signings.json", "Opened"),
        ("negotiations.json", "Opened"), ("transfer-attempts.json", "Day"),
    };
    // one reading of the whole club, made again when it is missing
    static readonly (string File, string Field)[] Whole =
        { ("window-plan.json", "Made"), ("squad-eval.json", "Day"), ("registration-rules-fm.json", "Day") };

    static readonly Regex DayLine = new(@"^\S+ (?:日付が変わった：|New date: )(\d{4}/\d{1,2}/\d{1,2})", RegexOptions.CultureInvariant);

    static DateTime? Date(JsonNode node)
        => node is JsonValue value && value.TryGetValue(out string text) && Regex.IsMatch(text, @"\A\d{4}[-/]\d{1,2}([-/]\d|\z)")
            && DateTime.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out var date) ? date.Date : null;

    static bool After(JsonNode node, DateTime day) => Date(node) is DateTime date && date > day.Date;

    static IEnumerable<JsonObject> Objects(JsonNode root) => root switch
    {
        JsonArray rows => rows.OfType<JsonObject>(),
        JsonObject rows => rows.Select(pair => pair.Value).OfType<JsonObject>(),
        _ => Enumerable.Empty<JsonObject>(),
    };

    static JsonNode Read(string path) => File.Exists(path) ? JsonNode.Parse(File.ReadAllText(path)) : null;

    internal static DateTime? LastDay(string folder)
    {
        var days = new List<DateTime>();
        foreach (var (file, field) in Rows)
        {
            try
            {
                foreach (var row in Objects(Read(Path.Combine(folder, file))))
                    days.AddRange(new[] { Date(row[field]), Date(row["Closed"]), Date(row["Ended"]) }.OfType<DateTime>());
            }
            catch (JsonException) { }
        }
        string log = Path.Combine(folder, "log.txt");
        if (File.Exists(log))
            foreach (string line in File.ReadLines(log))
                if (LoggedDay(line) is DateTime day) days.Add(day);
        return days.Count > 0 ? days.Max() : null;
    }

    internal static void Trim(string folder, DateTime day)
    {
        foreach (var (file, field) in Rows)
            Change(folder, file, root =>
            {
                if (root is JsonArray list)
                {
                    for (int i = list.Count - 1; i >= 0; i--)
                        if (list[i] is JsonObject row && After(row[field], day)) list.RemoveAt(i);
                }
                else if (root is JsonObject map)
                    foreach (string id in map.Where(pair => pair.Value is JsonObject row && After(row[field], day)).Select(pair => pair.Key).ToList())
                        map.Remove(id);
                foreach (var row in Objects(root)) Reopen(file, row, day);
            });
        foreach (string file in new[] { "sd-listings.json" })
            Change(folder, file, root => DropLater(root as JsonObject, day));
        foreach (var (file, field) in Whole)
        {
            string path = Path.Combine(folder, file);
            bool keep = false;
            try { keep = Read(path) is JsonObject row && !After(row[field], day); } catch (JsonException) { }
            if (!keep) File.Delete(path);
        }
        File.Delete(Path.Combine(folder, "restart-state.json")); // tied to the game as it was loaded then
        TrimLines(Path.Combine(folder, "negotiation-log.jsonl"), line =>
        {
            try { return !After((JsonNode.Parse(line) as JsonObject)?["Day"], day); } catch (JsonException) { return false; }
        });
        TrimLog(Path.Combine(folder, "log.txt"), day);
    }

    // a deal that ended after the day was still open on it. FM's transfer activity says how far it is (a bid, or agreed)
    static void Reopen(string file, JsonObject row, DateTime day)
    {
        foreach (string field in new[] { "FollowedUp", "MissingSince", "ContractMissingSince" })
            if (After(row[field], day)) row[field] = null;
        foreach (var (count, last) in new[] { ("AcquisitionRoleRefusals", "AcquisitionRoleRefusalDay"), ("RoleRefusals", "RoleRefusalDay"),
            ("ContractRefusals", "ContractRefusalDay") })
            if (After(row[last], day)) (row[count], row[last]) = (0, null);
        if (file == "negotiations.json" && After(row["Closed"], day))
        {
            row["Status"] = "提示中";
            foreach (string field in new[] { "Closed", "Note", "PendingReply", "AgreedFeeGbp", "ContractOfferState", "SellerHold", "AcceptedRole" })
                if (row.ContainsKey(field)) row[field] = null;
            foreach (string field in new[] { "AcquisitionPromiseProposed", "AcquisitionPromiseEndAttempted", "InitialSendPending" })
                if (row.ContainsKey(field)) row[field] = false;
        }
        if (file == "loan-bids.json" && After(row["Ended"], day))
            (row["Status"], row["Ended"], row["Note"]) = (LoanBids.Offered, null, null);
        if (file == "free-signings.json")
        {
            if (After(row["Ended"], day))
            {
                (row["Status"], row["Ended"], row["Note"]) = (FreeSignings.Offered, null, null);
                (row["PromiseProposed"], row["PromiseEndAttempted"]) = (false, false);
            }
            if (After(row["Since"], day)) row["Since"] = day.ToString("yyyy-MM-dd'T'00:00:00", CultureInfo.InvariantCulture);
        }
    }

    // dates held as plain values: save settings, and lists of player → day
    internal static void DropLater(JsonObject map, DateTime day)
    {
        if (map == null) return;
        foreach (var (name, value) in map.ToList())
            if (After(value, day)) map.Remove(name);
            else if (value is JsonObject inner) DropLater(inner, day);
    }

    static void Change(string folder, string file, Action<JsonNode> change)
    {
        string path = Path.Combine(folder, file);
        if (!File.Exists(path)) return;
        JsonNode root;
        try { root = Read(path); }
        catch (JsonException error) { Log.Error("セーブの記録の整理：", error); File.Delete(path); return; }
        if (root == null) return;
        change(root);
        File.WriteAllText(path, root.ToJsonString(Game.Json));
    }

    static void TrimLines(string path, Func<string, bool> keep)
    {
        if (File.Exists(path)) File.WriteAllLines(path, File.ReadAllLines(path).Where(keep));
    }

    internal static DateTime? LoggedDay(string line) => DayLine.Match(line) is { Success: true } match
        && DateTime.TryParseExact(match.Groups[1].Value, "yyyy/M/d", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day) ? day : null;

    // the log names the day at the end of its round: the lines before that line are the day's
    internal static void TrimLog(string path, DateTime day)
    {
        if (!File.Exists(path)) return;
        var kept = new List<string>();
        var round = new List<string>();
        DateTime? last = null;
        foreach (string line in File.ReadLines(path))
        {
            round.Add(line);
            if (LoggedDay(line) is not DateTime named) continue;
            if (named <= day.Date) kept.AddRange(round);
            round.Clear();
            last = named;
        }
        if (last == null || last <= day.Date) kept.AddRange(round);
        File.WriteAllLines(path, kept);
    }
}
