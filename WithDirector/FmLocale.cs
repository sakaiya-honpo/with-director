using System.Text.Json;

namespace WithDirector;

// The language FM is shown in, and the way its texts come in: Japanese as they are, English through FmText.
internal static class FmLocale
{
    static readonly object Gate = new();
    static FmText s_text;
    static bool s_failed;

    internal static bool English { get; private set; } = Settings.Current.fmEnglish
        ?? System.Globalization.CultureInfo.CurrentUICulture.TwoLetterISOLanguageName != "ja";
    internal static SynchronizationContext Window;

    // a squad's morale words are always there and always in FM's language
    internal static void Notice(JsonElement context)
    {
        if (context.ValueKind != JsonValueKind.Object || !context.TryGetProperty("squad", out var squad) || squad.ValueKind != JsonValueKind.Array) return;
        string word = squad.EnumerateArray().Select(player => player.ValueKind == JsonValueKind.Object
                && player.TryGetProperty("MoraleString", out var morale) && morale.ValueKind == JsonValueKind.String ? morale.GetString() : null)
            .FirstOrDefault(text => !string.IsNullOrWhiteSpace(text) && text.Any(char.IsLetter));
        if (word == null) return;
        bool english = word.All(c => c < 128);
        if (english == English && Settings.Current.fmEnglish != null) return;
        bool changed = english != English;
        English = english;
        Settings.Current.fmEnglish = english;
        Settings.Save();
        Log.Add(english ? "FMの表示言語：英語" : "FMの表示言語：日本語");
        if (!changed) return;
        if (Window != null) Window.Post(_ => AppText.Renew(), null); else AppText.Renew();
    }

    internal static string In(string text, string key)
    {
        if (!English || text == null) return text;
        Recorder.Note(key, text);
        string japanese = Text()?.Translate(text, key) ?? text;
        if (key == "qvJ6" && japanese != text) Choices[japanese] = text;
        if (japanese != text)
        {
            if (Origins.Count > 50000) Origins.Clear();
            Origins[japanese] = text;
        }
        return japanese;
    }

    // what FM said, by the Japanese the app was given for it
    static readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> Origins = new(StringComparer.Ordinal);
    internal static void Remember(string japanese, string english)
    {
        if (japanese != null && english != null && !japanese.Contains('\n')) Origins[japanese] = english;
    }

    internal static string Own(string japanese)
        => Origins.TryGetValue(japanese, out var said) ? said
            : FocusNames.ToFm(japanese) is string focus && focus.All(c => c < '\u3000') ? focus : Ready()?.Back(japanese);

    // FM's own word for a choice of its lists (a country, a competition), as it was read
    static readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> Choices = new(StringComparer.Ordinal);
    internal static string Out(string japanese) => English && japanese != null && Choices.TryGetValue(japanese, out var own) ? own : japanese;

    // the description of a focus for the plugin, in FM's words
    internal static object Focus(object spec)
    {
        if (!English) return spec;
        var node = JsonSerializer.SerializeToNode(spec, Game.Json)!.AsObject();
        foreach (string list in new[] { "areas", "areaCountries" })
            if (node[list] is System.Text.Json.Nodes.JsonArray items)
                node[list] = new System.Text.Json.Nodes.JsonArray(items.Select(item => (System.Text.Json.Nodes.JsonNode)Out((string)item)).ToArray());
        if ((string)node["name"] is string name) node["name"] = FocusNames.ToFm(name) ?? Out(name);
        return node;
    }

    // the words of the screen do not wait for FM's language file
    static bool s_asked;
    static FmText Ready()
    {
        if (s_text == null && !s_asked) { s_asked = true; Task.Run(Text); }
        return s_text;
    }

    static FmText Text()
    {
        if (s_text != null || s_failed) return s_text;
        lock (Gate)
        {
            if (s_text != null || s_failed) return s_text;
            try
            {
                ErrorLog.FmBuild(); // notes where FM is
                if (Settings.Current.fmFolder is not string folder) return null;
                var texts = FmLanguage.Read(FmLanguage.FileIn(folder), "english", "english (us)", "japanese");
                return s_text = new FmText(new[] { texts[0], texts[1] }, texts[2]);
            }
            catch (Exception error)
            {
                s_failed = true;
                Log.Error("FMの言語ファイルを読めなかった：", error);
                return null;
            }
        }
    }

    // --record-texts: every text FM sent, once, for checking the way back to Japanese
    static class Recorder
    {
        static readonly bool On = Environment.GetCommandLineArgs().Contains("--record-texts");
        static readonly HashSet<string> Seen = new();

        internal static void Note(string key, string text)
        {
            if (!On || text.Contains("Reference[") || !text.Any(char.IsLetter)) return;
            string line = JsonSerializer.Serialize(new Dictionary<string, string> { [key?[(key.LastIndexOf('.') + 1)..] ?? ""] = text }, Game.Json);
            lock (Seen)
                if (Seen.Add(line)) File.AppendAllText(Path.Combine(SaveFiles.Root, "texts.jsonl"), line + "\n");
        }
    }
}
