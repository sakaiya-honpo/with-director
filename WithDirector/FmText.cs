using System.Text;
using System.Text.RegularExpressions;

namespace WithDirector;

// FM's English texts led back to the Japanese ones the app judges by, at the one place they come in (Game.Plain). What has
// no counterpart (names of people and clubs) stays as it is. A Japanese FM passes through untouched.
internal sealed class FmText
{
    sealed record Pattern(string[] Literals, string[] Names, string Japanese, int Letters);

    // English text without variables → its Japanese ones, the most used first
    readonly Dictionary<string, List<string>> whole = new(StringComparer.Ordinal);
    // the rarest word of each text with variables → those texts
    readonly Dictionary<string, List<Pattern>> patterns = new(StringComparer.OrdinalIgnoreCase);
    readonly Dictionary<string, string> known = new(StringComparer.Ordinal);
    // the Japanese text without variables → the English one used most
    readonly Dictionary<string, string> back = new(StringComparer.Ordinal);
    readonly object gate = new();

    static readonly Regex Tag = new(@"\[%(?<kind>[a-z_]+)(?:#(?<id>[A-Za-z0-9_]+))?(?:\s?-\s?(?<form>[^\]]*))?\]|\{[A-Za-z]*\}", RegexOptions.Compiled);
    static readonly Regex Word = new(@"[A-Za-z]{2,}", RegexOptions.Compiled);
    static readonly Regex Pronoun = new(@"^(?:he|him|his|himself|i|me|my|myself|you|your|yourself|mine|yours|we|us|our|they|them|their|man|boy|lad|guy)$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    static readonly Regex Number = new(@"^-?\d[\d,.]*(?:st|nd|rd|th)?$|^(?:a|an|one|two|three|four|five|six|seven|eight|nine|ten|eleven|twelve|first|second|third|fourth|fifth)$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    internal FmText(IEnumerable<IReadOnlyDictionary<uint, string>> englishes, IReadOnlyDictionary<uint, string> japanese)
    {
        var made = new List<(Pattern Pattern, List<string> Words)>();
        var uses = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var seen = new HashSet<(string, string)>();
        var pairs = new Dictionary<(string English, string Japanese), int>();
        foreach (var (number, source) in englishes.SelectMany(english => english))
        {
            if (!japanese.TryGetValue(number, out var target) || target.Length == 0 || source.Length == 0) continue;
            string from = Clean(source), to = Clean(target);
            pairs[(from, to)] = pairs.GetValueOrDefault((from, to)) + 1;
            if (!seen.Add((from, to))) { if (whole.TryGetValue(from, out var again)) again.Add(to); continue; }
            if (!Tag.IsMatch(from))
            {
                if (!Tag.IsMatch(to)) (whole.TryGetValue(from, out var list) ? list : whole[from] = new()).Add(to);
                continue;
            }
            var pattern = Make(from, to);
            var words = pattern.Literals.SelectMany(part => Word.Matches(part).Select(m => m.Value)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            if (pattern.Letters < 3 || words.Count == 0) continue;
            foreach (var word in words) uses[word] = uses.GetValueOrDefault(word) + 1;
            made.Add((pattern, words));
        }
        foreach (var list in whole.Values)
        {
            if (list.Count < 2) continue;
            var ordered = list.GroupBy(text => text).OrderByDescending(group => group.Count()).Select(group => group.Key).ToList();
            list.Clear();
            list.AddRange(ordered);
        }
        // the one FM has most often; of equals no abbreviation, then the shorter
        foreach (var group in pairs.Where(pair => pair.Key.Japanese.Length > 1 && !Tag.IsMatch(pair.Key.Japanese) && !Tag.IsMatch(pair.Key.English)).GroupBy(pair => pair.Key.Japanese))
            back[group.Key] = group.OrderByDescending(pair => pair.Value).ThenBy(pair => pair.Key.English.Length < 4).ThenBy(pair => pair.Key.English.Length).First().Key.English;
        foreach (var (pattern, words) in made)
        {
            string rarest = words.MinBy(word => uses[word]);
            (patterns.TryGetValue(rarest, out var list) ? list : patterns[rarest] = new()).Add(pattern);
        }
    }

    // invisible marks and the tags FM fills with nothing
    static string Clean(string text)
        => Tag.Replace(text.Replace("\u200b", ""), m => m.Groups["form"].Value.EndsWith("hidden", StringComparison.Ordinal) ? "" : m.Value);

    static Pattern Make(string from, string to)
    {
        var literals = new List<string>();
        var names = new List<string>();
        int at = 0;
        foreach (Match m in Tag.Matches(from))
        {
            literals.Add(from[at..m.Index]);
            at = m.Index + m.Length;
            names.Add(NameOf(m));
        }
        literals.Add(from[at..]);
        return new(literals.ToArray(), names.ToArray(), to, literals.Sum(part => part.Count(char.IsLetter)));
    }

    // English says person where Japanese says male; null = a word of English grammar, with nothing in the Japanese
    static string NameOf(Match tag)
    {
        if (!tag.Groups["kind"].Success || Pronoun.IsMatch(tag.Groups["form"].Value)) return null;
        string kind = tag.Groups["kind"].Value switch
        {
            "male" or "female" => "person",
            var other when other.StartsWith("male_", StringComparison.Ordinal) => other[5..],
            var other => other,
        };
        return kind + "#" + tag.Groups["id"].Value;
    }

    // "D/WB (R), AM (C)": the same in both languages
    static readonly Regex Place = new(@"^(?:GK|(?:D|WB|DM|M|AM|ST)(?:/(?:D|WB|DM|M|AM|ST))*(?: \([RLC]+\))?)(?:, (?:GK|(?:D|WB|DM|M|AM|ST)(?:/(?:D|WB|DM|M|AM|ST))*(?: \([RLC]+\))?))*$", RegexOptions.Compiled);

    internal string Translate(string text, string key = null)
    {
        if (string.IsNullOrEmpty(text) || text.Length > 4000 || text.Contains("Reference[") || !text.Any(c => c is >= 'a' and <= 'z' or >= 'A' and <= 'Z')) return text;
        string hint = FmTextHints.Of(key);
        if (Place.IsMatch(text)) return text;
        if (hint == FmTextHints.Skip) return FmTextHints.Competition(text) ?? Money(text);
        if (hint == FmTextHints.Place) return FocusNames.FromFm(text) ?? Exact(text) ?? text;
        if (hint == FmTextHints.People)
            return Exact(text) ?? string.Join("、", Regex.Split(text, ", | and ").Select(part => Exact(part) ?? part));
        if (hint == FmTextHints.Language) return string.Join("、", text.Split(", ").Select(Spoken));
        lock (gate)
        {
            if (known.TryGetValue(hint + "\n" + text, out var done)) return done;
            if (known.Count > 20000) known.Clear();
            return known[hint + "\n" + text] = Find(text, hint, 0) ?? Money(text);
        }
    }

    internal string Back(string japanese) => back.GetValueOrDefault(japanese);

    // the country, region or competition of exactly this name
    string Exact(string name)
        => FmTextHints.Competition(name) ?? (whole.TryGetValue(name, out var texts) ? texts[0] : FmTextHints.Missing(name));

    // "German (Good)"
    string Spoken(string text)
    {
        var m = Regex.Match(text, @"^(.+?)(?: \((.+)\))?$");
        string name = m.Groups[1].Value, level = m.Groups[2].Value;
        return (whole.TryGetValue(name, out var texts) ? texts.FirstOrDefault(t => t.EndsWith('語')) ?? name : name)
            + (level.Length == 0 ? "" : $"（{level switch { "Fluent" => "流暢", "Good" => "良好", "Basic" => "基礎レベル", _ => level }}）");
    }

    // "6 days - 2 weeks"
    static readonly Regex Span = new(@"^(\d+)(?: (day|week|month|year)s?)?(?: - (\d+) (day|week|month|year)s?)?$", RegexOptions.Compiled);
    static string Days(string text)
    {
        if (Span.Match(text) is not { Success: true } m || !m.Groups[2].Success && !m.Groups[4].Success) return null;
        static string Unit(Group unit) => unit.Value switch { "day" => " 日", "week" => " 週間", "month" => " か月間", "year" => " 年", _ => "" };
        return m.Groups[1].Value + Unit(m.Groups[2]) + (m.Groups[3].Success ? $" - {m.Groups[3].Value}{Unit(m.Groups[4])}" : "");
    }

    static readonly string[] Counts = { "one", "two", "three", "four", "five", "six", "seven", "eight", "nine", "ten", "eleven", "twelve" };
    static string Figure(string value)
        => Array.IndexOf(Counts, value.ToLowerInvariant()) is >= 0 and var index ? (index + 1).ToString()
            : value is "a" or "an" ? "1" : Regex.Replace(value, @"(?<=\d)(?:st|nd|rd|th)$", "");

    // "a left winger"
    string Bare(string value, string hint, int depth)
        => Regex.Match(value, "^an? ([a-z].*)$") is { Success: true } m
            ? Find(m.Groups[1].Value, hint, depth + 1) ?? Find(char.ToUpperInvariant(m.Groups[1].Value[0]) + m.Groups[1].Value[1..], hint, depth + 1) : null;

    string Find(string text, string hint, int depth)
    {
        string trimmed = text.Trim();
        if (trimmed.Length == 0) return text;
        if (FmTextHints.Country(trimmed) is string country)
            return whole.TryGetValue(country, out var named) ? named[0] : FmTextHints.Missing(country);
        if (whole.TryGetValue(trimmed, out var choices)) return FmTextHints.Choose(trimmed, choices, hint);
        if ((FmTextHints.Competition(trimmed) ?? FmTextHints.Missing(trimmed) ?? Days(trimmed)) is string known) return known;
        if (depth > 3 || !Word.IsMatch(trimmed)) return null;
        Pattern best = null;
        Dictionary<string, string> values = null;
        foreach (string word in Word.Matches(trimmed).Select(m => m.Value).Distinct(StringComparer.OrdinalIgnoreCase))
            if (patterns.TryGetValue(word, out var list))
                foreach (var pattern in list)
                    if ((best == null || pattern.Letters > best.Letters || pattern.Letters == best.Letters && pattern.Names.Length < best.Names.Length)
                        && Fits(pattern, trimmed) is { } found) { best = pattern; values = found; }
        if (best != null)
            return Tag.Replace(best.Japanese, m => NameOf(m) is string name && values.TryGetValue(name, out var value)
                ? name.StartsWith("number#", StringComparison.Ordinal) ? Figure(value) : Find(value, name.StartsWith("nation", StringComparison.Ordinal) ? "" : hint, depth + 1) ?? Bare(value, hint, depth) ?? Money(value) : "");
        if (trimmed.Length > 1 && trimmed[^1] == ')' && !trimmed.Contains('(')) // the rest of a text split at its " ("
            return Find(trimmed[..^1], hint, depth + 1) is string inside ? inside + "）" : null;
        foreach (var split in new[] { "\n", "：", "（", "）", "／", "・", " / ", ". ", " (", ", ", " and " }) // several of FM's texts in one
        {
            var parts = trimmed.Split(split);
            if (parts.Length < 2) continue;
            var each = parts.Select((part, i) => Find(split == ". " && i < parts.Length - 1 ? part + "." : part, hint, depth + 1)).ToList();
            if (each.All(part => part == null)) continue;
            if (split == " (" && each[^1] == null && parts[^1].EndsWith(')')) each[^1] = Money(parts[^1][..^1]) + "）";
            return string.Join(split switch { ". " => "", ", " or " and " => "、", " (" => "（", _ => split }, each.Select((part, i) => part ?? Money(parts[i])));
        }
        return null;
    }

    static Dictionary<string, string> Fits(Pattern pattern, string text)
    {
        var parts = pattern.Literals;
        // at least a quarter of the text is the pattern's own: "[person] and [person]" is not any sentence with "and"
        if (pattern.Letters * 4 < text.Count(char.IsLetter) || !text.StartsWith(parts[0], StringComparison.Ordinal)
            || !text.EndsWith(parts[^1], StringComparison.Ordinal)) return null;
        var values = new Dictionary<string, string>();
        int at = parts[0].Length, last = text.Length - parts[^1].Length;
        for (int i = 0; i < pattern.Names.Length; i++)
        {
            int next = i == pattern.Names.Length - 1 ? last
                : parts[i + 1].Length == 0 ? at : text.IndexOf(parts[i + 1], at, StringComparison.Ordinal);
            if (next < at || next > last) return null;
            string value = text[at..next];
            if (value.Length > 60 || value.Contains('\n') || value.Count(c => c == '(') != value.Count(c => c == ')')) return null;
            if (pattern.Names[i] is string name)
            {
                if (name.StartsWith("number#", StringComparison.Ordinal) && !Number.IsMatch(value)
                    || name.StartsWith("cash#", StringComparison.Ordinal) && !value.Any(char.IsDigit)) return null;
                if (name.StartsWith("nation#", StringComparison.Ordinal) && value.Contains('(')) return null;
                if (value.Length == 0 && parts[i + 1].Length > 0) return null;
                if (value.Length > 0 && !values.TryAdd(name, value) && values[name] != value) return null;
            }
            else if (value.Length > 10) return null;
            at = next + (i == pattern.Names.Length - 1 ? 0 : parts[i + 1].Length);
        }
        return values;
    }

    // £2.6M p/w → £260万/週, as a Japanese FM writes it
    static readonly Regex MoneyText = new(@"(?<sign>[£€$¥]|[A-Z]{1,3}\$?)(?<number>\d[\d,]*(?:\.\d+)?)(?<unit>[KMB]|bn)?(?![A-Za-z0-9])", RegexOptions.Compiled);
    internal static string Money(string text)
        => MoneyText.Replace(text, m =>
        {
            if (!m.Groups["unit"].Success || !decimal.TryParse(m.Groups["number"].Value.Replace(",", ""),
                System.Globalization.NumberStyles.Number, System.Globalization.CultureInfo.InvariantCulture, out var number)) return m.Value;
            number *= m.Groups["unit"].Value switch { "K" => 1_000m, "M" => 1_000_000m, _ => 1_000_000_000m };
            string sign = m.Groups["sign"].Value;
            static string Short(decimal value) => value.ToString("#,0.##", System.Globalization.CultureInfo.InvariantCulture);
            return number >= 100_000_000m ? $"{sign}{Short(number / 100_000_000m)}億"
                : number >= 10_000m ? $"{sign}{Short(number / 10_000m)}万" : $"{sign}{Short(number)}";
        }).Replace(" p/w", "/週").Replace(" per week", "/週").Replace(" p/a", "/年").Replace(" per annum", "/年");
}
