using System.Text;
using System.Text.RegularExpressions;

namespace WithDirector;

// The app's own words in English. Inside, the app thinks and keeps its records in Japanese; a text is led over at the last
// step, where it is shown or written to a log. texts-en.tsv holds every text of the source beside its English, with {0} where
// the source puts a value in. A shown text is made of several of them: the cheapest way to cover it is taken. What came from
// FM goes back to FM's own words.
internal static class AppText
{
    sealed record Template(string[] Parts, int[] Holes, string English, int Weight);

    static readonly Lazy<(Dictionary<string, string> Whole, Dictionary<int, List<Template>> Templates, List<string> Words)> Table = new(Load);
    static readonly Dictionary<string, string> Done = new(StringComparer.Ordinal);
    static readonly Dictionary<string, (string Text, int Cost)> Known = new(StringComparer.Ordinal);
    static readonly List<string> Partly = new(); // of this call
    static readonly object Gate = new();

    // the window's language: what was chosen, else FM's
    internal static bool English => Settings.Current.appEnglish ?? FmLocale.English;
    internal static event Action Changed; // raised on the window's thread
    internal static void Renew() => Changed?.Invoke();

    internal static void Choose(bool english)
    {
        if (english == English) return;
        Settings.Current.appEnglish = english == FmLocale.English ? null : english; // FM's own language again: follow FM
        Settings.Save();
        Log.Add(english ? "アプリの表示言語：英語" : "アプリの表示言語：日本語");
        Renew();
    }

    internal static string Out(string text)
    {
        if (!English || string.IsNullOrEmpty(text) || !text.Any(Foreign)) return text;
        lock (Gate)
        {
            if (Done.TryGetValue(text, out var done)) return done;
            string english = string.Join("\n", text.Replace("\r\n", "\n").Split('\n').Select(Line));
            // FM may yet say what is missing here: only what is whole is kept
            foreach (string part in Partly) Known.Remove(part);
            Partly.Clear();
            if (Known.Count > 50000) Known.Clear();
            if (Done.Count > 20000) Done.Clear();
            if (!english.Any(Letter)) Done[text] = english;
            return english;
        }
    }

    static string Line(string line)
    {
        if (!line.Any(Foreign)) return line;
        string body = line.TrimStart(), english = Tidy(Cover(Money(body), 0).Text);
        if (Foreign(body[0])) english = Raise(english);
        return line[..(line.Length - body.Length)].Replace('　', ' ') + english;
    }

    // kana, kanji and the full-width signs
    static bool Foreign(char c) => c is >= '\u3000' and <= '\u30ff' or >= '\u3400' and <= '\u9fff' or >= '\uff00' and <= '\uffef' or '々';
    static bool Letter(char c) => c is >= '\u3041' and <= '\u30fa' or >= '\u30fc' and <= '\u30ff' or >= '\u3400' and <= '\u9fff' or '々';

    static string Raise(string text) => text.Length > 0 && char.IsLower(text[0]) ? char.ToUpperInvariant(text[0]) + text[1..] : text;

    static string Tidy(string text)
    {
        text = Regex.Replace(text, @"(?<=\S) +(?=[.,:;)])(?!\.\.)", "");
        text = Regex.Replace(text, @"\( +", "(");
        text = Regex.Replace(text, @" +=  +|  += +", " = ");
        text = Regex.Replace(text, @"\.(?: ?\.)+(?!\.)", m => m.Value == "..." ? "..." : ".");
        text = Regex.Replace(text, @"(?:, ){2,}", ", ");
        text = Regex.Replace(text, @": ?[.,](?= |$)", ":");
        text = Regex.Replace(text, @"(?<=[a-z]):(?=[A-Z£€])", ": ");
        text = Regex.Replace(text, @"(?<=[A-Za-z0-9])\((?=[A-Za-z£€])(?![a-z]\))", " (");
        return Regex.Replace(text, @"\)(?=[A-Za-z0-9£€(/])", ") ").TrimEnd();
    }

    // £260万/週 → £2.6M/week
    static readonly Regex MoneyText = new(@"(?<sign>[£€$¥]|[A-Z]{1,3}\$?)(?<number>\d[\d,]*(?:\.\d+)?)(?<unit>億|万|千)(?:(?<rest>\d[\d,]*)(?<small>万|千)?)?", RegexOptions.Compiled);
    static string Money(string text)
        => MoneyText.Replace(text, m =>
        {
            var culture = System.Globalization.CultureInfo.InvariantCulture;
            static decimal Size(string unit) => unit switch { "億" => 100_000_000m, "万" => 10_000m, "千" => 1_000m, _ => 1m };
            if (!decimal.TryParse(m.Groups["number"].Value.Replace(",", ""), System.Globalization.NumberStyles.Number, culture, out var amount)) return m.Value;
            amount *= Size(m.Groups["unit"].Value);
            if (m.Groups["rest"].Success && decimal.TryParse(m.Groups["rest"].Value.Replace(",", ""), out var rest)) amount += rest * Size(m.Groups["small"].Value);
            string Short(decimal value) => value.ToString("#,0.##", culture);
            return m.Groups["sign"].Value + (amount >= 1_000_000_000m ? Short(amount / 1_000_000_000m) + "B"
                : amount >= 1_000_000m ? Short(amount / 1_000_000m) + "M" : amount >= 10_000m ? Short(amount / 1_000m) + "K" : Short(amount));
        }).Replace("/週", "/week").Replace("/年", "/year").Replace("/月", "/month");

    // ---------------------------------------------------------------- the table

    static readonly Regex Hole = new(@"\{(\d+)\}", RegexOptions.Compiled);

    static (Dictionary<string, string>, Dictionary<int, List<Template>>, List<string>) Load()
    {
        var whole = new Dictionary<string, string>(StringComparer.Ordinal);
        var made = new List<Template>();
        var uses = new Dictionary<int, int>();
        using var reader = new StreamReader(typeof(AppText).Assembly.GetManifestResourceStream("texts-en.tsv"), Encoding.UTF8);
        while (reader.ReadLine() is string row)
        {
            int tab = row.IndexOf('\t');
            if (tab <= 0) continue;
            string japanese = Money(row[..tab].Replace("\\n", "\n").Replace("\\\"", "\"")), english = row[(tab + 1)..].Replace("\\n", "\n").Replace("\\\"", "\"");
            (japanese, english) = (japanese.TrimStart(' ', '　'), japanese[0] is ' ' or '　' ? english.TrimStart(' ') : english); // a line is looked up without its indent
            if (!Hole.IsMatch(japanese)) { whole[japanese] = english; continue; }
            var parts = new List<string>();
            var holes = new List<int>();
            int at = 0;
            foreach (Match m in Hole.Matches(japanese))
            {
                parts.Add(japanese[at..m.Index]);
                holes.Add(int.Parse(m.Groups[1].Value));
                at = m.Index + m.Length;
            }
            parts.Add(japanese[at..]);
            int weight = parts.Sum(part => part.Count(Letter));
            if (weight == 0) continue;
            var template = new Template(parts.ToArray(), holes.ToArray(), english, weight);
            made.Add(template);
            foreach (int pair in Pairs(template).Distinct()) uses[pair] = uses.GetValueOrDefault(pair) + 1;
        }
        var index = new Dictionary<int, List<Template>>();
        foreach (var template in made)
        {
            int rarest = Pairs(template).MinBy(pair => uses[pair]);
            (index.TryGetValue(rarest, out var list) ? list : index[rarest] = new()).Add(template);
        }
        return (whole, index, whole.Keys.Where(key => key.Count(Letter) >= 2 && !key.Any(c => c is '。' or '、' or '\n')).OrderByDescending(key => key.Length).ToList());
    }

    // two letters next to each other; a text with a single letter is found by that one
    static IEnumerable<int> Pairs(Template template)
    {
        bool any = false;
        foreach (string part in template.Parts)
            for (int i = 1; i < part.Length; i++) { any = true; yield return part[i - 1] << 16 | part[i]; }
        if (!any) yield return template.Parts.SelectMany(part => part).First(Letter);
    }

    // ---------------------------------------------------------------- covering

    const int Unknown = 40; // a letter nothing knows

    static readonly Dictionary<char, string> Signs = new()
    {
        ['。'] = ". ", ['、'] = ", ", ['：'] = ": ", ['（'] = " (", ['）'] = ")", ['／'] = " / ", ['・'] = " · ", ['　'] = "   ", ['「'] = "\"", ['」'] = "\"",
        ['『'] = "\"", ['』'] = "\"", ['｜'] = "|", ['％'] = "%", ['＋'] = "+", ['＝'] = " = ", ['〜'] = "–", ['～'] = "–", ['［'] = "[", ['］'] = "]", ['【'] = "[", ['】'] = "]",
        ['，'] = ", ", ['．'] = ". ", ['！'] = "!", ['？'] = "?", ['￥'] = "¥", ['－'] = "-",
    };

    // the text cut at its signs; the cheapest row of known texts from one cut to another
    static (string Text, int Cost) Cover(string text, int depth)
    {
        if (text.Length == 0 || !text.Any(Foreign)) return (text, 0);
        if (Known.TryGetValue(text, out var known)) return known;
        if (Direct(text, depth) is { } whole && whole.Cost <= 1) return Keep(text, whole);
        Known[text] = (text, text.Count(Letter) * Unknown + 1); // asked again from inside itself
        var cuts = new List<int> { 0 };
        for (int i = 0; i < text.Length; i++)
            if (Signs.ContainsKey(text[i]) || text[i] is ' ' or '(' or ')' or '/' or '→' or '·' or '|')
            {
                if (cuts[^1] != i) cuts.Add(i);
                cuts.Add(i + 1);
            }
        if (cuts[^1] != text.Length) cuts.Add(text.Length);
        int n = cuts.Count - 1;
        var best = new (string Text, int Cost, int Next)[n + 1];
        best[n] = ("", 0, n);
        for (int from = n - 1; from >= 0; from--)
        {
            best[from].Cost = int.MaxValue;
            for (int to = from + 1; to <= n; to = to - from == 24 && to < n ? n : to + 1) // long ones only to the end
            {
                string span = text[cuts[from]..cuts[to]];
                (string Text, int Cost)? piece = to == from + 1 ? Piece(span, depth) : from == 0 && to == n || span.Any(Letter) ? Direct(span, depth) : null;
                if (piece is not { } found || found.Cost + best[to].Cost > best[from].Cost) continue; // of equals the longest
                best[from] = (found.Text, found.Cost + best[to].Cost, to);
            }
        }
        var line = new StringBuilder();
        for (int at = 0; at < n; at = best[at].Next)
        {
            string piece = best[at].Text;
            bool opens = line.Length > 1 && line[^1] == ' ' && line[^2] == '.';
            line.Append(opens && Foreign(text[cuts[at]]) ? Raise(piece) : piece);
        }
        return Keep(text, (line.ToString(), best[0].Cost));
    }

    static (string Text, int Cost) Keep(string text, (string Text, int Cost) found)
    {
        if (found.Text.Any(Letter)) Partly.Add(text);
        return Known[text] = found;
    }

    // one piece between two signs: known, or put together from the words in it
    static (string Text, int Cost) Piece(string span, int depth)
    {
        if (!span.Any(Foreign)) return (span, 0);
        if (span.Length == 1 && Signs.TryGetValue(span[0], out var sign)) return (sign, 1);
        if (Direct(span, depth) is { } found) return found;
        // a name of FM's with its number: 「マレーシア96%」
        if (Regex.Match(span, @"\d[\d,.]*[%％]?$") is { Success: true, Index: > 0 } number && Direct(span[..number.Index], depth) is { } named && !named.Text.Any(Letter))
            return (named.Text.TrimEnd() + " " + number.Value.Replace('％', '%'), named.Cost + 2);
        foreach (string word in Table.Value.Words)
        {
            int at = span.IndexOf(word, StringComparison.Ordinal);
            if (at < 0 || word.Length == span.Length || Runs(span, at) || Runs(span, at + word.Length)) continue;
            var (before, left) = Piece(span[..at], depth);
            var (after, right) = Piece(span[(at + word.Length)..], depth);
            // half of a sentence in each language helps nobody
            if (before.Any(Letter) || after.Any(Letter)) continue;
            string middle = Table.Value.Whole[word];
            return (before + (before.Length > 0 && char.IsLetterOrDigit(before[^1]) ? " " : "") + middle
                + (after.Length > 0 && char.IsLetterOrDigit(after[0]) && middle.Length > 0 && middle[^1] != ' ' ? " " : "") + after, left + right + 12);
        }
        return (span, span.Count(Letter) * Unknown + 1);
    }

    // the same kind of letter on both sides: the middle of a word
    static bool Runs(string text, int at)
    {
        static int Kind(char c) => c is >= '\u3041' and <= '\u309f' ? 1 : c is >= '\u30a0' and <= '\u30ff' ? 2 : Letter(c) ? 3 : 0;
        return at > 0 && at < text.Length && Kind(text[at]) is var kind && kind != 0 && kind == Kind(text[at - 1]);
    }

    // a whole text of the table or of FM, or a text of the table with its values
    static (string Text, int Cost)? Direct(string span, int depth)
    {
        if (Table.Value.Whole.TryGetValue(span, out var exact)) return (exact, 1);
        if (!(char.IsDigit(span[0]) && span.Length < 6) && FmLocale.Own(span) is string own) return (own, 1);
        if (depth > 6 || !span.Any(Letter)) return null;
        (string Text, int Cost)? best = null;
        var seen = new HashSet<Template>();
        for (int i = 0; i < span.Length; i++)
        {
            if (i > 0) Try(span[i - 1] << 16 | span[i]);
            Try(span[i]);
        }
        return best;

        void Try(int pair)
        {
            if (!Table.Value.Templates.TryGetValue(pair, out var list)) return;
            foreach (var template in list)
            {
                if (!seen.Add(template) || Fits(template, span) is not { } values) continue;
                // a text of few letters of its own around long values is more likely a chance than a text with many
                int cost = 2 + (template.Weight == 1 ? 6 : template.Weight == 2 ? 1 : 0);
                var english = new string[values.Length];
                for (int i = 0; i < values.Length && (best == null || cost < best.Value.Cost); i++)
                {
                    var (text, price) = Cover(values[i], depth + 1);
                    english[i] = text;
                    cost += price;
                }
                if (best is { } other && cost >= other.Cost) continue;
                best = (Hole.Replace(template.English, m => Array.IndexOf(template.Holes, int.Parse(m.Groups[1].Value)) is not (>= 0 and var at) ? ""
                    : m.Index > 1 && template.English[m.Index - 1] == ' ' && template.English[m.Index - 2] == '.' && values[at].Length > 0 && Foreign(values[at][0])
                        ? Raise(english[at]) : english[at]), cost);
            }
        }
    }

    const string Counted = "人件年歳秒日か倍%％番回試";

    static string[] Fits(Template template, string text)
    {
        var parts = template.Parts;
        if (text.Length < parts.Sum(part => part.Length) || !text.StartsWith(parts[0], StringComparison.Ordinal) || !text.EndsWith(parts[^1], StringComparison.Ordinal)) return null;
        var values = new string[template.Holes.Length];
        // "{0}人": only a number is counted
        if (template.Weight == 1 && parts.Length == 2 && parts[1].Length > 0 && Counted.Contains(parts[1][0])
            && !Regex.IsMatch(text[parts[0].Length..^parts[1].Length], @"^[\d,.\-/+–〜]+$")) return null;
        return Fill(0, parts[0].Length) ? values : null;

        bool Fill(int hole, int at)
        {
            int last = text.Length - parts[^1].Length;
            if (at > last) return false;
            if (hole == values.Length - 1) return Take(hole, text[at..last]);
            // values side by side: their whole stretch first, then where one ends and the other begins
            int together = hole;
            while (together < values.Length - 1 && parts[together + 1].Length == 0) together++;
            if (together > hole)
            {
                string next = parts[together + 1];
                for (int end = together == values.Length - 1 ? last : text.IndexOf(next, at, StringComparison.Ordinal); end >= at && end <= last;
                     end = together == values.Length - 1 ? -1 : end + 1 > last ? -1 : text.IndexOf(next, end + 1, StringComparison.Ordinal))
                {
                    string stretch = text[at..end];
                    if (!Balanced(stretch)) continue;
                    Share(stretch, hole, together);
                    if (together == values.Length - 1 || Fill(together + 1, end + next.Length)) return true;
                }
                return false;
            }
            string part = parts[hole + 1];
            for (int end = text.IndexOf(part, at, StringComparison.Ordinal); end >= 0 && end <= last; end = end + 1 > last ? -1 : text.IndexOf(part, end + 1, StringComparison.Ordinal))
                if (Take(hole, text[at..end]) && Fill(hole + 1, end + part.Length)) return true;
            return false;
        }

        bool Take(int hole, string value)
        {
            values[hole] = value;
            // what is counted is a number, not the sentence before it
            if (parts[hole + 1].Length > 0 && parts[hole + 1][0] is '歳' or '人' or '件' && value.Any(c => c is '、' or '。' or '：' or '（' or '／')) return false;
            return Balanced(value);
        }

        // the last of them is a number where a word that counts follows, or begins at a sign
        void Share(string stretch, int from, int to)
        {
            for (int i = from; i <= to; i++) values[i] = "";
            string follows = parts[to + 1];
            if (follows.Length > 0 && Counted.Contains(follows[0]) && Regex.Match(stretch, @"[£€]?\d[\d,.]*$") is { Success: true } number)
            {
                values[to] = number.Value;
                stretch = stretch[..number.Index];
                to--;
            }
            for (int i = to; i > from && stretch.Length > 0; i--)
            {
                int sign = LastSign(stretch);
                if (sign <= 0) break;
                values[i] = stretch[sign..];
                stretch = stretch[..sign];
            }
            values[from] = stretch;
        }
    }

    static int LastSign(string text)
    {
        int inside = 0;
        for (int i = text.Length - 1; i > 0; i--)
        {
            if (text[i] is '）' or '」') inside++;
            else if (text[i] is '（' or '「' && --inside == 0) return i;
            else if (inside == 0 && text[i] is '。' or '、' or '／') return i;
        }
        return -1;
    }

    static bool Balanced(string value)
    {
        int round = 0, quote = 0;
        foreach (char c in value)
            if ((round += c == '（' ? 1 : c == '）' ? -1 : 0) < 0 || (quote += c == '「' ? 1 : c == '」' ? -1 : 0) < 0) return false;
        return round == 0 && quote == 0;
    }

    // ---------------------------------------------------------------- the window

    static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Control, string[]> Own = new();

    // every label, button and text to read under this control, now and whenever its text is set
    internal static void Watch(Control control)
    {
        if (control is Form or ButtonBase or Label or RichTextBox && !Own.TryGetValue(control, out _))
        {
            var kept = new[] { control.Text }; // the Japanese it was given
            Own.Add(control, kept);
            bool showing = false;
            string last = control.Text;
            void Show(string given)
            {
                kept[0] = given;
                string shown = Out(given);
                if (shown != control.Text)
                {
                    showing = true;
                    try { control.Text = shown; } finally { showing = false; }
                }
                last = control.Text;
            }
            control.TextChanged += (_, _) => { if (!showing) Show(control.Text); };
            // a text box on a hidden page does not say that its text was set
            void Again() { if (!control.IsDisposed) Show(control.Text == last ? kept[0] : control.Text); }
            if (control is RichTextBox) control.VisibleChanged += (_, _) => { if (control.Visible && control.Text != last) Show(control.Text); };
            Renewed(control, Again);
            Show(control.Text);
        }
        if (control is ComboBox choices)
        {
            choices.FormattingEnabled = true;
            choices.Format += (_, e) => { if (e.Value is string text) e.Value = Out(text); };
            Renewed(choices, () => { choices.FormattingEnabled = false; choices.FormattingEnabled = true; }); // its items are written again
        }
        if (control.AccessibleName is string name)
        {
            void Name() => control.AccessibleName = Out(name);
            Name();
            Renewed(control, Name);
        }
        foreach (Control child in control.Controls) Watch(child);
    }

    // done again when the language changes, as long as the control lives
    internal static void Renewed(Control control, Action again)
    {
        Changed += again;
        control.Disposed += (_, _) => Changed -= again;
    }
}
