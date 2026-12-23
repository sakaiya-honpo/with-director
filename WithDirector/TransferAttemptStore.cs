using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace WithDirector;

// One durable record per attempted action, in the app's save folder and verified offer or order.
internal sealed class TransferAttemptStore
{
    internal enum WriteResult { Recorded, Duplicate, Unavailable }
    internal sealed record Attempt(string Club, string Reference, string Action, string Conditions, DateTime? Day,
        double? AskedGbp = null, bool RaisedPurchaseFee = false);

    const string FileName = "transfer-attempts.json";
    internal static readonly TransferAttemptStore Current = new();

    static string SharedPath => Path.Combine(SaveFiles.Root, FileName); // every save's, up to 0.9.11
    static string LegacyPath => Path.Combine(SaveFiles.Root, "loan-counter-attempts.txt");
    readonly object gate = new();

    internal static string Fingerprint(object conditions)
        => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(conditions))));

    static List<Attempt> Load(string club)
    {
        string path = SaveFiles.For(club, FileName);
        bool own = File.Exists(path);
        if (!own && !File.Exists(SharedPath)) return new();
        var rows = JsonSerializer.Deserialize<List<Attempt>>(File.ReadAllText(own ? path : SharedPath))
            ?? throw new JsonException("Attempt records must be an array.");
        // records taken over from another line carry its key
        return rows.Where(row => row != null && (own || row.Club == club)).Select(row => row with { Club = club }).ToList();
    }

    // the save's part of the old shared file becomes its own file
    internal void Materialize(string club)
    {
        lock (gate)
        {
            string path = SaveFiles.For(club, FileName);
            if (!File.Exists(path) && Load(club) is { Count: > 0 } rows) SaveFiles.WriteText(path, JsonSerializer.Serialize(rows));
        }
    }

    internal WriteResult Record(Attempt attempt, params string[] legacyKeys)
    {
        if (string.IsNullOrEmpty(attempt.Club)) return WriteResult.Unavailable;
        lock (gate)
        {
            try
            {
                var entries = Load(attempt.Club);
                // a record dated after the game's day: the save was loaded back to before it, FM never got that send
                if (entries.Any(item => SameCase(item, attempt.Club, attempt.Reference, attempt.Action)
                    && item.Conditions == attempt.Conditions && !(item.Day > attempt.Day))) return WriteResult.Duplicate;
                if (legacyKeys.Length > 0 && File.Exists(LegacyPath)
                    && File.ReadLines(LegacyPath).Any(line => legacyKeys.Contains(line, StringComparer.Ordinal)))
                    return WriteResult.Duplicate;

                entries.Add(attempt);
                SaveFiles.WriteText(SaveFiles.For(attempt.Club, FileName), JsonSerializer.Serialize(entries));
                return WriteResult.Recorded;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
            {
                Log.Error("移籍の送信記録：", error);
                return WriteResult.Unavailable;
            }
        }
    }

    internal IReadOnlyList<Attempt> ForOffer(string club, string reference, string action, string alternateReference = null)
    {
        lock (gate)
        {
            try
            {
                return club == null ? Array.Empty<Attempt>() : Load(club).Where(item => SameCase(item, club, reference, action)
                    || alternateReference != null && SameCase(item, club, alternateReference, action)).ToList();
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
            {
                Log.Error("移籍の送信記録：", error);
                return Array.Empty<Attempt>();
            }
        }
    }

    static bool SameCase(Attempt item, string club, string reference, string action)
        => item != null && item.Club == club && item.Reference == reference && item.Action == action;
}
