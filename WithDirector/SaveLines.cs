using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace WithDirector;

// Which records belong to the game FM has loaded. A save's name is not enough: an older game saved over it, or loaded
// again, has the same name and an earlier day, and the records of days that have not happened in it would stay. Each
// course of a career has records of its own (a line). What they held when FM saved is kept beside them (a point), and
// loading that save takes the career on from there.
internal static class SaveLines
{
    internal sealed class Point
    {
        public string Name { get; set; }
        public int Count { get; set; }
        public DateTime Day { get; set; }
        public string File { get; set; }
        public string Ledger { get; set; } // the fingerprint of what was sent and agreed by then
    }

    internal sealed class Line
    {
        public string Key { get; set; }
        public DateTime Created { get; set; }
        public long Team { get; set; }
        public List<string> Names { get; set; } = new();
        public long Session { get; set; }  // FM's number for the loaded game, another one after every load
        public int Count { get; set; }     // how often the game was saved, 0 = not seen
        public DateTime? Day { get; set; } // the last day with records
        public DateTime Used { get; set; }
        public string From { get; set; }
        public bool Left { get; set; }     // reloaded from its last save: nothing FM can load goes on from its end
        public List<Point> Points { get; set; } = new();
    }

    const string RegistryFile = "lines.json", SliceFile = "save-settings.json", PointFolder = "points";
    const int PointsKept = 20, LeftKept = 3;

    static readonly string[] Ledgers = { "negotiations.json", "loan-bids.json", "free-signings.json", "agent-inquiries.json",
        "sale-agents.json", "loan-recalls.json", "loan-relists.json", "sd-listings.json", "sd-listing-own.json", "transfer-attempts.json" };

    static List<Line> s_lines;
    static (string Name, long Session, int Count, DateTime Day) s_seen;

    static string Folder(string key) => Path.GetDirectoryName(SaveFiles.For(key, "x"));
    static string RegistryPath => Path.Combine(SaveFiles.Root, "saves", RegistryFile);
    static long SessionOf(Ctx.SaveIdentity save) => OfferPolicy.TransferActivityId(save.Session, "1198877028");

    // FM numbers the copies it saves beside each other: 「Career」, 「Career (v02)」
    internal static string BaseName(string name) => Regex.Replace(name ?? "", @"(\s*\(v\d+\))+\s*\z", "").Normalize().ToUpperInvariant();

    static bool SameCareer(Line line, Ctx.SaveIdentity save) => line.Team == save.TeamId && line.Created == save.Created
        && line.Names.Any(name => BaseName(name) == BaseName(save.Name));

    // a copy saved under a name of its own is known by the career's first day, the club, the day and how often it was saved
    internal const int CopySaves = 10;

    static List<Line> Career(Ctx.SaveIdentity save, int count, DateTime day)
    {
        var named = Lines().Where(line => SameCareer(line, save)).ToList();
        if (named.Count > 0) return named;
        bool Near(int saves, DateTime? on) => saves > 0 && on == day && Math.Abs(saves - count) <= CopySaves;
        var copied = Lines().Where(line => line.Team == save.TeamId && line.Created == save.Created
            && (Near(line.Count, line.Day) || line.Points.Any(point => Near(point.Count, point.Day))))
            .OrderByDescending(line => line.Used).FirstOrDefault();
        return copied == null ? named : Lines().Where(line => line.Team == copied.Team && line.Created == copied.Created
            && line.Names.Any(name => copied.Names.Any(other => BaseName(name) == BaseName(other)))).ToList();
    }

    // the line the running game is on; null = another game was loaded
    static Line Running(Ctx.SaveIdentity save, int count, DateTime day)
        => Lines().FirstOrDefault(line => line.Team == save.TeamId && line.Created == save.Created && line.Session == SessionOf(save)
            && line.Session > 0 && count >= line.Count && day >= line.Day);

    internal static bool Continues(Ctx.SaveIdentity save, int count, DateTime day) => Running(save, count, day) != null;

    // the key of the records for the game as FM has it now. Null: not settled yet (the next look decides)
    internal static async Task<(string Key, string Notice)> Resolve(Ctx.SaveIdentity save, int count, DateTime day)
    {
        if (Running(save, count, day) is { } running)
        {
            if (Game.ReadOnly) return (running.Key, null);
            bool saved = count > running.Count, named = !running.Names.Contains(save.Name);
            if (saved || named || day > running.Day)
            {
                if (named) running.Names.Add(save.Name);
                (running.Count, running.Day, running.Used) = (count, day, DateTime.UtcNow);
                if (saved) await Mark(running, save.Name, count, day);
                Store();
            }
            return (running.Key, null);
        }

        var career = Career(save, count, day);
        if (Game.ReadOnly)
            return (career.Where(line => line.Day <= day).OrderByDescending(line => line.Used).FirstOrDefault()?.Key
                ?? career.OrderByDescending(line => line.Used).FirstOrDefault()?.Key ?? save.Key, null);

        // a game still loading can show the old name beside the new day: two looks must agree
        var seen = (save.Name, SessionOf(save), count, day);
        if (s_seen != seen) { s_seen = seen; return (null, null); }

        try
        {
            string notice = null;
            if (career.Count == 0)
            {
                var first = new Line { Key = save.Key, Created = save.Created, Team = save.TeamId };
                Lines().Add(first);
                await Attach(first, save, count, day, mark: true);
                return (first.Key, null);
            }

            if (career.All(row => row.Day == null)) // folders without records: nothing to keep apart
            {
                var blank = career.OrderByDescending(row => row.Key == save.Key).First();
                await Attach(blank, save, count, day, mark: true);
                return (blank.Key, null);
            }

            var (line, point) = Match(career, save.Name, count, day);
            if (line != null && (point == null || point == line.Points.LastOrDefault() && point.Day == line.Day && point.Day == day
                && point.Ledger == await Task.Run(() => Fingerprint(line.Key))))
            {
                await Attach(line, save, count, day, mark: point == null);
                return (line.Key, null);
            }

            if (line == null) (line, point) = Later(career, day);
            bool left = point != null && point == line.Points.LastOrDefault() && (point.Count, point.Day) == (count, day);
            var next = await Branch(line, point, save, day, keepOrders: left);
            if (left) line.Left = true;
            await Attach(next, save, count, day, mark: true);
            notice = $"セーブの記録：{day:yyyy/M/d}のセーブを読み込んだので、記録をその時点に切り替えた。{line.Day:yyyy/M/d}までの記録は別に保管";
            Prune(next);
            return (next.Key, notice);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
        {
            // better no records than those of another game: tried again at the next look
            Log.Error("セーブの記録の切り替え：", error);
            return (null, null);
        }
    }

    // the save FM loaded: the point kept when it was saved, or (no point) a line played on without the app
    internal static (Line Line, Point Point) Match(List<Line> career, string name, int count, DateTime day)
    {
        var kept = career.SelectMany(line => line.Points.Select(point => (Line: line, Point: point)))
            .Where(row => row.Point.Count == count && (row.Point.Day == day || row.Point.Name == name && row.Point.Day > day))
            .OrderBy(row => row.Point.Day).ThenByDescending(row => row.Point.Name == name)
            .ThenByDescending(row => row.Point == row.Line.Points[^1]).ThenByDescending(row => row.Line.Used).FirstOrDefault();
        if (kept.Line != null) return kept;
        return (career.Where(line => line.Day <= day && line.Count <= count)
            .OrderByDescending(line => line.Day).ThenBy(line => line.Left).ThenByDescending(line => line.Used).FirstOrDefault(), null);
    }

    // no save like it was seen: the records that end soonest after its day, less what came later
    internal static (Line Line, Point Point) Later(List<Line> career, DateTime day)
    {
        var all = career.Where(line => line.Day != null).Select(line => (Line: line, Point: (Point)null, Day: line.Day.Value))
            .Concat(career.SelectMany(line => line.Points.Select(point => (Line: line, Point: point, point.Day)))).ToList();
        var after = all.Where(row => row.Day >= day).OrderBy(row => row.Day).ThenByDescending(row => row.Line.Used).ToList();
        var taken = after.Count > 0 ? after[0] : all.OrderByDescending(row => row.Day).FirstOrDefault();
        return taken.Line != null ? (taken.Line, taken.Point) : (career.OrderByDescending(line => line.Used).First(), null);
    }

    static async Task Attach(Line line, Ctx.SaveIdentity save, int count, DateTime day, bool mark)
    {
        if (!line.Names.Contains(save.Name)) line.Names.Add(save.Name);
        (line.Session, line.Count, line.Day, line.Used, line.Left) = (SessionOf(save), count, day, DateTime.UtcNow, false);
        if (mark) await Mark(line, save.Name, count, day);
        Store();
    }

    // ---- points ----

    static async Task Mark(Line line, string name, int count, DateTime day)
    {
        try
        {
            string slice = Settings.Current.SaveSlice(line.Key).ToJsonString(Game.Json);
            string file = FormattableString.Invariant($"{count}-{day:yyyyMMdd}-{Guid.NewGuid().ToString("N")[..6]}.zip");
            string ledger = await Task.Run(() =>
            {
                Materialize(line.Key);
                string folder = Folder(line.Key), target = Path.Combine(folder, PointFolder, file);
                Directory.CreateDirectory(Path.GetDirectoryName(target));
                using (var zip = ZipFile.Open(target + ".tmp", ZipArchiveMode.Create))
                {
                    foreach (string path in RecordFiles(folder))
                    {
                        using var source = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                        using var entry = zip.CreateEntry(Path.GetFileName(path), CompressionLevel.Fastest).Open();
                        source.CopyTo(entry);
                    }
                    using var settings = new StreamWriter(zip.CreateEntry(SliceFile).Open(), new UTF8Encoding(false));
                    settings.Write(slice);
                }
                File.Move(target + ".tmp", target, overwrite: true);
                return Fingerprint(line.Key);
            });
            line.Points.Add(new Point { Name = name, Count = count, Day = day, File = file, Ledger = ledger });
            foreach (var old in line.Points.Take(Math.Max(0, line.Points.Count - PointsKept)).ToList())
            {
                line.Points.Remove(old);
                File.Delete(Path.Combine(Folder(line.Key), PointFolder, old.File));
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Log.Error("セーブの記録の控え：", error);
        }
    }

    static IEnumerable<string> RecordFiles(string folder) => !Directory.Exists(folder) ? Enumerable.Empty<string>()
        : Directory.GetFiles(folder).Where(path => Path.GetFileName(path) is var name && name != "save.json" && name != SliceFile
            && !name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase));

    // the records once shared by every save become files of this one
    static void Materialize(string key)
    {
        NegotiationLog.Materialize(key);
        TransferAttemptStore.Current.Materialize(key);
    }

    // FM's references change with every load and say nothing about what was done
    static string Fingerprint(string key)
    {
        var text = new StringBuilder();
        foreach (string name in Ledgers)
        {
            string path = SaveFiles.For(key, name);
            text.Append(name).Append('\n').Append(File.Exists(path) ? Regex.Replace(File.ReadAllText(path), @"1198877028:\d+", "") : "").Append('\n');
        }
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString())));
    }

    // ---- a new line from the records of another ----

    static async Task<Line> Branch(Line source, Point point, Ctx.SaveIdentity save, DateTime day, bool keepOrders)
    {
        string stem = Regex.Replace(source.Key, @"-\d+\z", "");
        int number = 2;
        while (Directory.Exists(Folder($"{stem}-{number}")) || Lines().Any(line => line.Key == $"{stem}-{number}")) number++;
        string key = $"{stem}-{number}";
        var now = Settings.Current.SaveSlice(source.Key);
        string slice = now.ToJsonString(Game.Json), building = Folder(key) + ".building";
        slice = await Task.Run(() =>
        {
            if (Directory.Exists(building)) Directory.Delete(building, recursive: true);
            Directory.CreateDirectory(building);
            string zip = point == null ? null : Path.Combine(Folder(source.Key), PointFolder, point.File);
            if (zip != null && File.Exists(zip))
            {
                ZipFile.ExtractToDirectory(zip, building);
                string kept = Path.Combine(building, SliceFile);
                if (File.Exists(kept)) { slice = File.ReadAllText(kept); File.Delete(kept); }
            }
            else
            {
                Materialize(source.Key);
                foreach (string path in RecordFiles(Folder(source.Key))) File.Copy(path, Path.Combine(building, Path.GetFileName(path)));
            }
            SaveTrim.Trim(building, day);
            Directory.Move(building, Folder(key));
            return slice;
        });
        var settings = JsonNode.Parse(slice) as JsonObject ?? new();
        SaveTrim.DropLater(settings, day);
        // the manager's orders given since that save are still his
        if (keepOrders)
            foreach (string order in new[] { nameof(Settings.saleStanceBySave), nameof(Settings.renewalAllowedBySave) })
                if (now[order] is { } given) settings[order] = JsonNode.Parse(given.ToJsonString()); else settings.Remove(order);
        Settings.Current.TakeSlice(key, settings);
        Settings.Save();
        var line = new Line { Key = key, Created = source.Created, Team = source.Team, Names = new(), From = source.Key };
        Lines().Add(line);
        return line;
    }

    // of the lines nothing can go on from, the last few stay to be looked up
    static void Prune(Line current)
    {
        foreach (var old in Lines().Where(line => line.Left && line != current && line.Team == current.Team && line.Created == current.Created
            && BaseName(line.Names.FirstOrDefault()) == BaseName(current.Names.FirstOrDefault())).OrderByDescending(line => line.Used).Skip(LeftKept).ToList())
        {
            try
            {
                if (Directory.Exists(Folder(old.Key))) Directory.Delete(Folder(old.Key), recursive: true);
                Settings.Current.ForgetSave(old.Key);
                Settings.Save();
                Lines().Remove(old);
                Store();
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { Log.Error("セーブの記録の整理：", error); }
        }
    }

    // ---- the list of lines ----

    static List<Line> Lines() => s_lines ??= Load();

    static List<Line> Load()
    {
        if (File.Exists(RegistryPath))
            try { return JsonSerializer.Deserialize<List<Line>>(File.ReadAllText(RegistryPath), Game.Json) ?? new(); }
            catch (JsonException error)
            {
                Log.Error("セーブの記録の一覧：", error);
                if (!Game.ReadOnly) File.Copy(RegistryPath, RegistryPath + ".unreadable", overwrite: true);
            }
        // the records from before there were lines: one for each folder
        var lines = new List<Line>();
        string saves = Path.GetDirectoryName(RegistryPath);
        foreach (string folder in Directory.Exists(saves) ? Directory.GetDirectories(saves) : Array.Empty<string>())
        {
            try
            {
                string manifest = Path.Combine(folder, "save.json");
                if (!File.Exists(manifest) || JsonNode.Parse(File.ReadAllText(manifest)) is not JsonObject save
                    || (string)save["key"] is not string key || key != Path.GetFileName(folder)
                    || !DateTime.TryParseExact((string)save["careerCreated"], "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var created)) continue;
                lines.Add(new Line
                {
                    Key = key, Created = created, Team = (long)save["teamId"], Names = { (string)save["name"] },
                    Day = SaveTrim.LastDay(folder), Used = Directory.GetLastWriteTimeUtc(folder),
                });
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException or FormatException)
            {
                Log.Error("セーブの記録の一覧：", error);
            }
        }
        return lines;
    }

    static void Store() => SaveFiles.WriteText(RegistryPath, JsonSerializer.Serialize(Lines(), new JsonSerializerOptions(Game.Json) { WriteIndented = true }));
}
