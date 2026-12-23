using System.Text.Json;

namespace WithDirector;

// What a restarted app (a new build, a crash) would otherwise read again on the same FM day: kept per save, tied to the
// FM session (a reloaded game is a new session) and to the game day it was taken on
// (every restart ran the offers, the departures and the scouts' reads again, about 20 s).
// Never a source of decisions on its own: each user says what it compares with FM.
internal static class RestartState
{
    const string FileName = "restart-state.json";

    sealed class Entry
    {
        public string session { get; set; }
        public string day { get; set; }
        public JsonElement value { get; set; }
    }

    static string s_save;
    static Dictionary<string, Entry> s_rows = new();

    static Dictionary<string, Entry> Rows(string save)
    {
        if (s_save == save) return s_rows;
        s_save = save;
        s_rows = new();
        try
        {
            var path = SaveFiles.For(save, FileName);
            if (File.Exists(path)) s_rows = JsonSerializer.Deserialize<Dictionary<string, Entry>>(File.ReadAllText(path), Game.Json) ?? new();
        }
        catch (Exception error) when (error is JsonException or IOException or UnauthorizedAccessException)
        {
            Log.Error("再起動用の保存分：", error);
        }
        return s_rows;
    }

    // maxDays 0 = taken on today; more = taken within that many days (never a later day: a reloaded, earlier game)
    internal static T Get<T>(string name, int maxDays = 0) where T : class
    {
        var (save, session, day) = Ctx.Scope;
        if (save == null || session == null || day is not DateTime today) return null;
        if (!Rows(save).TryGetValue(name, out var entry) || entry.session != session
            || !DateTime.TryParse(entry.day, out var taken) || taken > today || (today - taken).TotalDays > maxDays) return null;
        try { return entry.value.Deserialize<T>(Game.Json); }
        catch (JsonException) { return null; }
    }

    // the day it was taken on, for the log
    internal static DateTime? Taken(string name)
        => Ctx.SaveKey is string save && Rows(save).TryGetValue(name, out var entry) && DateTime.TryParse(entry.day, out var day) ? day : null;

    internal static void Put<T>(string name, T value)
    {
        var (save, session, day) = Ctx.Scope;
        if (save == null || session == null || day is not DateTime today) return;
        var rows = Rows(save);
        if (value == null) rows.Remove(name);
        else rows[name] = new Entry { session = session, day = today.ToString("yyyy-MM-dd"), value = JsonSerializer.SerializeToElement(value, Game.Json) };
        try { SaveFiles.WriteText(SaveFiles.For(save, FileName), JsonSerializer.Serialize(rows, Game.Json)); }
        catch (Exception error) when (error is JsonException or IOException or UnauthorizedAccessException)
        {
            Log.Error("再起動用の保存分：", error);
        }
    }
}
