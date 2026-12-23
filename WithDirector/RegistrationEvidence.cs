using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace WithDirector;

// DirectorJP already reads these fields from FM's squad registration screen.
internal static class RegistrationEvidence
{
    const string SessionsPath = "human.Club.MainTeam.SquadRegistrationComps";
    static readonly Regex HeadCount = new(@"^\s*(\d+)\s*/\s*(\d+)(?:\s|$)", RegexOptions.CultureInvariant);
    static readonly Regex AgeExemptionText = new(
        @"(?m)^\s*(?<date>\d{1,2}/\d{1,2}/\d{4})\s*の時点で\s*(?<age>\d{1,2})\s*歳以下で、\s*クラブに\s*(?<years>\d{1,2})\s*年在籍している選手は登録が義務付けられていない[。.]?\s*$",
        RegexOptions.CultureInvariant);
    internal sealed record Rule(int Code, string Name, int? Current, int? Limit, string Detail);
    internal sealed record AgeExemption(DateTime Cutoff, int MaxAge, int ClubYears);

    internal static AgeExemption ReadAgeExemption(string extra)
    {
        var matches = AgeExemptionText.Matches(extra ?? "");
        if (matches.Count != 1) return null;
        var rule = matches[0];
        if (!DateTime.TryParseExact(rule.Groups["date"].Value, "d/M/yyyy", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var cutoff)
            || !int.TryParse(rule.Groups["age"].Value, out int age) || age is < 1 or > 40
            || !int.TryParse(rule.Groups["years"].Value, out int years) || years is < 1 or > 20
            || cutoff.Year <= years) return null;
        return new(cutoff, age, years);
    }

    internal static string DescribeAgeExemption(AgeExemption rule, DateTime? born, DateTime? joined)
    {
        if (born is not DateTime birth || birth > rule.Cutoff)
            return "基準日の年齢を確認できない";
        int age = rule.Cutoff.Year - birth.Year;
        if (birth.AddYears(age) > rule.Cutoff) age--;
        if (age > rule.MaxAge) return $"基準日時点で{age}歳。免除の年齢上限{rule.MaxAge}歳を超える";
        if (joined is not DateTime start || start <= birth) return $"基準日時点で{age}歳。クラブ加入日は未確認";
        if (start > rule.Cutoff.AddYears(-rule.ClubYears))
            return $"基準日時点で{age}歳。取得したクラブ加入日からは在籍{rule.ClubYears}年に届かない";
        return $"基準日時点で{age}歳。取得したクラブ加入日は在籍年数の基準内。FMの免除適用は確認待ち";
    }

    internal sealed record Competition(string Name, int? Registered, int? Maximum, string Capacity,
        IReadOnlyList<string> Rules, string Extra, IReadOnlyList<string> Warnings, string Window,
        string Deadline = null, IReadOnlyList<Rule> RuleCounts = null, DateTime? DeadlineDate = null,
        IReadOnlySet<long> RegisteredIds = null, IReadOnlySet<long> UnregisteredIds = null,
        IReadOnlyDictionary<int, IReadOnlySet<long>> RulePlayers = null, bool RulesRead = false);
    internal sealed record Snapshot(IReadOnlyList<Competition> Competitions, IReadOnlyList<string> LeagueRequirements, int Unidentified);

    internal sealed record ObservedRule(int Code, int? Limit);
    internal sealed record ObservedCompetition(string Name, ObservedRule[] Rules, string Extra);
    internal sealed record Observation(DateTime Day, ObservedCompetition[] Competitions);

    internal static Observation ObserveRules(Snapshot current, DateTime day)
    {
        if (current == null || current.Unidentified != 0 || current.Competitions.Count == 0
            || current.Competitions.Any(item => !item.RulesRead || item.RuleCounts == null)
            || current.Competitions.Select(item => item.Name).Distinct().Count() != current.Competitions.Count)
            return null;
        return new(day.Date, current.Competitions.OrderBy(item => item.Name, StringComparer.Ordinal).Select(item =>
            new ObservedCompetition(item.Name, item.RuleCounts.Select(rule => new ObservedRule(rule.Code, rule.Limit))
                .Distinct().OrderBy(rule => rule.Code).ThenBy(rule => rule.Limit).ToArray(), item.Extra)).ToArray());
    }

    internal static IEnumerable<string> ChangedRules(Observation previous, Observation current)
    {
        if (previous?.Competitions == null || current == null || previous.Day > current.Day) yield break;
        foreach (var contest in current.Competitions)
        {
            var before = previous.Competitions.FirstOrDefault(item => item?.Name == contest.Name);
            if (before?.Rules == null) continue;
            // Counts and the registration window are deliberately excluded from the history.
            if (!before.Rules.SequenceEqual(contest.Rules) || before.Extra != contest.Extra)
                yield return $"大会登録：{contest.Name}のFM規定欄が前回確認から更新。最新のFM表示を使用";
        }
    }

    internal static void RecordRules(Snapshot evidence, (string Save, string Session, DateTime? Day) scope)
    {
        if (scope.Save == null || scope.Day is not DateTime today || scope != Ctx.Scope || Game.ReadOnly) return;
        var current = ObserveRules(evidence, today);
        if (current == null) return;
        string path = SaveFiles.For(scope.Save, "registration-rules-fm.json");
        try
        {
            string prior = File.Exists(path) ? File.ReadAllText(path) : null;
            var previous = prior == null ? null : JsonSerializer.Deserialize<Observation>(prior, Game.Json);
            foreach (var message in ChangedRules(previous, current)) Log.Add(message);
            string json = JsonSerializer.Serialize(current, Game.Json);
            if (prior != json && scope == Ctx.Scope) SaveFiles.WriteText(path, json);
        }
        catch (Exception error) when (error is JsonException or IOException or UnauthorizedAccessException)
        {
            Log.Error("大会登録規定の履歴：", error);
        }
    }

    internal static string CandidateNote(Snapshot snapshot, bool reportedFull,
        (string Save, string Session, DateTime? Day) observed, (string Save, string Session, DateTime? Day) current)
    {
        const string generic = "FMに登録枠が満員との表示あり。該当大会と選手の登録条件を確認";
        if (current.Save == null || current.Session == null || (observed.Save, observed.Session) != (current.Save, current.Session)
            || observed.Day is not DateTime checkedOn || current.Day is not DateTime today
            || (today.Date - checkedOn.Date).Days is < 0 or >= ClubContext.RefreshDays)
            return reportedFull ? generic : null;

        var full = snapshot?.Competitions.Where(item => item.RuleCounts?.Any(rule =>
            rule.Code == 9 && rule.Limit is > 0 && rule.Current >= rule.Limit) == true).Select(item => item.Name).Distinct().ToList();
        if (full is not { Count: > 0 }) return reportedFull ? generic : null;
        string competitions = string.Join("、", full);
        if (checkedOn.Date == today.Date) return $"{competitions}の登録上限に到達。選手の免除と空き枠を確認";
        if (reportedFull) return generic;
        return $"{checkedOn.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}の確認時点で{competitions}は登録上限。現在の空き枠と選手の免除を確認";
    }

    static (int?, int?) ParseCount(string text)
    {
        var match = HeadCount.Match(text ?? "");
        if (!match.Success
            || !int.TryParse(match.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out int used)
            || !int.TryParse(match.Groups[2].Value, NumberStyles.None, CultureInfo.InvariantCulture, out int max)
            || max <= 0) return default;
        return (used, max);
    }

    static IReadOnlyList<string> Strings(object value)
        => value is List<object> list ? list.OfType<string>().Where(line => !string.IsNullOrWhiteSpace(line)).ToList()
            : value is string line && !string.IsNullOrWhiteSpace(line) ? new[] { line } : Array.Empty<string>();

    internal static Snapshot Parse(Dictionary<string, object> doc, string club)
    {
        if (string.IsNullOrWhiteSpace(club) || doc?.GetValueOrDefault("クラブ") as string != club
            || doc.GetValueOrDefault("大会登録規定") is not Dictionary<string, object> source
            || source.GetValueOrDefault("大会ごとの登録規定") is not List<object> registered) return null;
        var competitions = new List<Competition>();
        int missing = 0;
        foreach (var item in registered)
        {
            if (item is not Dictionary<string, object> row || row.GetValueOrDefault("大会") is not string name
                || string.IsNullOrWhiteSpace(name))
            {
                missing++;
                continue;
            }
            var (used, max) = ParseCount(row.GetValueOrDefault("登録人数") as string);
            object window = row.GetValueOrDefault("登録期間");
            competitions.Add(new(name, used, max, row.GetValueOrDefault("枠の内訳") as string,
                Strings(row.GetValueOrDefault("規定")), row.GetValueOrDefault("補足") as string,
                Strings(row.GetValueOrDefault("状態")), window switch
                {
                    string text => text,
                    double days when double.IsFinite(days) => $"{days:N0}日（FM表示）",
                    _ => null,
                }));
        }
        return new(competitions, Strings(source.GetValueOrDefault("リーグの登録要件（現状）")), missing);
    }

    static int? Count(object value) => value is double n && n >= 0 && n <= int.MaxValue && n == Math.Truncate(n) ? (int)n : null;

    static IReadOnlyList<Rule> ReadRules(object value)
    {
        if (value is not List<object> list) return Array.Empty<Rule>();
        var rules = new List<Rule>();
        foreach (var row in list.OfType<Dictionary<string, object>>())
        {
            if (Count(row.GetValueOrDefault("ssrt")) is not int code || row.GetValueOrDefault("S6e3") is not string label) continue;
            var (current, limit) = ParseCount(row.GetValueOrDefault("p0zv") as string);
            var exact = Count(row.GetValueOrDefault("ABIc"));
            rules.Add(new(code, label, exact ?? current, limit, row.GetValueOrDefault("Jm4n") as string));
        }
        return rules;
    }

    static IReadOnlySet<long> ReadPlayerIds(object value) => ReadIds(value, "PersonReference[");

    static IReadOnlySet<long> ReadIds(object value, string referenceType)
    {
        if (value is not List<object> list) return null;
        var ids = new HashSet<long>();
        foreach (var item in list)
        {
            if (item is not string reference || !reference.StartsWith(referenceType, StringComparison.Ordinal)) return null;
            long id = Planner.Id(reference);
            if (id <= 0 || !ids.Add(id)) return null;
        }
        return ids;
    }

    internal static Competition ReadCompetition(Dictionary<string, object> fields, Competition cached)
    {
        if (fields.GetValueOrDefault("Competition.Name") is not string name || string.IsNullOrWhiteSpace(name)) return null;
        object rawRules = fields.GetValueOrDefault("SquadSelectionRules");
        var rules = ReadRules(rawRules);
        bool rulesRead = rawRules is List<object> ruleRows && ruleRows.Count == rules.Count;
        var cap = rules.FirstOrDefault(rule => rule.Code == 9);
        int? max = cap?.Limit ?? Count(fields.GetValueOrDefault("MaxSquadSize"));
        string deadline = fields.GetValueOrDefault("RegistrationDaysLeft") as string;
        var deadlineDate = FmDate.Read(fields.GetValueOrDefault("DeadlineDate") as string);
        var registered = ReadPlayerIds(fields.GetValueOrDefault("RegisteredPlayers"));
        var unregistered = ReadPlayerIds(fields.GetValueOrDefault("UnregisteredPlayers"));
        if (registered != null && unregistered != null && registered.Overlaps(unregistered))
            registered = unregistered = null;
        int? used = cap?.Current ?? Count(fields.GetValueOrDefault("RegisteredPlayersCount"));
        string window = fields.GetValueOrDefault("IsWindowOpen") switch { true => "受付中", false => "受付外", _ => cached?.Window };
        var text = rules.Select(rule => $"{rule.Name}：{rule.Current}/{rule.Limit}（{rule.Detail}）").ToList();
        string capacity = cached?.Registered == used && cached?.Maximum == max ? cached?.Capacity : null;
        return new(name, used, max is > 0 ? max : null,
            capacity, text.Count > 0 ? text : cached?.Rules ?? Array.Empty<string>(),
            fields.GetValueOrDefault("ExtraSquadRules") as string, Strings(fields.GetValueOrDefault("RuleWarningStrings")),
            window, deadline, rules, deadlineDate, registered, unregistered, RulesRead: rulesRead);
    }

    static async Task<IReadOnlyDictionary<int, IReadOnlySet<long>>> ReadRulePlayers(Competition competition, int index, string reference)
    {
        var lists = new Dictionary<int, IReadOnlySet<long>>();
        var scope = Ctx.Scope;
        foreach (int code in competition.RuleCounts.Select(rule => rule.Code).Distinct().Where(code => code is 38 or 39 or 212))
        {
            string alias = $"djpq.regfilter{Guid.NewGuid():N}";
            string entry = alias + ".Registration";
            // FM resolves one squad-selection rule at a time for the same registration session.
            var reading = await Game.Probe(new[] { entry, entry + ".Players" }, new()
            {
                new() { name = alias + ".SquadSelectionRule", value = code },
                new() { name = entry + ".SquadSelectionRule", value = code },
                new() { name = entry, from = SessionsPath, index = index },
            }, 4);
            if (scope != Ctx.Scope) return null;
            if (reading.GetValueOrDefault(entry) as string == reference
                && ReadPlayerIds(reading.GetValueOrDefault(entry + ".Players")) is { } ids)
                lists[code] = ids;
        }
        return lists;
    }

    // An entry with no competition (the 40-man list in a Premier League save) never answers Competition.Name and held
    // every reading to its timeout (4 s a day): the competition itself is asked first and answers null
    internal static async Task<bool> WithoutCompetition(int index, string reference)
    {
        string entry = $"djpq.regentry{Guid.NewGuid():N}", competition = entry + ".Competition";
        var row = await Game.Probe(new[] { entry, competition }, new() { new() { name = entry, from = SessionsPath, index = index } }, 4);
        return row.GetValueOrDefault(entry) as string == reference && row.TryGetValue(competition, out var value) && value == null;
    }

    internal static async Task<Snapshot> ReadFromFm(Dictionary<string, object> doc, bool readRulePlayers = false)
    {
        var scope = Ctx.Scope;
        var cached = Parse(doc, Ctx.CurrentClubName);
        var list = await Game.Probe(new[] { SessionsPath }, timeout: 4);
        if (list.GetValueOrDefault(SessionsPath) is not List<object> entries) return cached;
        var competitions = new List<Competition>();
        int unidentified = 0;
        string[] fields = { "Competition.Name", "SquadSelectionRules", "ExtraSquadRules", "MaxSquadSize",
            "RegisteredPlayersCount", "RuleWarningStrings", "IsWindowOpen", "RegistrationDaysLeft", "DeadlineDate",
            "RegisteredPlayers", "UnregisteredPlayers" };
        for (int i = 0; i < entries.Count; i++)
        {
            if (entries[i] is string listed && await WithoutCompetition(i, listed))
            {
                unidentified++;
                continue;
            }
            string entry = $"djpq.reg{Guid.NewGuid():N}";
            var row = await Game.Probe(fields.Select(field => $"{entry}.{field}").Prepend(entry),
                new() { new() { name = entry, from = SessionsPath, index = i } }, 4);
            if (scope != Ctx.Scope) return null;
            if (entries[i] is not string reference || row.GetValueOrDefault(entry) as string != reference)
            {
                unidentified++;
                continue;
            }
            string name = row.GetValueOrDefault($"{entry}.Competition.Name") as string;
            var entryFields = fields.ToDictionary(field => field, field => row.GetValueOrDefault($"{entry}.{field}"));
            var competition = ReadCompetition(entryFields, cached?.Competitions.FirstOrDefault(item => item.Name == name));
            if (competition == null) unidentified++;
            else
            {
                if (readRulePlayers)
                    competition = competition with { RulePlayers = await ReadRulePlayers(competition, i, reference) };
                competitions.Add(competition);
            }
        }
        return scope == Ctx.Scope
            ? new(competitions, cached?.LeagueRequirements ?? Array.Empty<string>(), unidentified) : null;
    }

    internal static List<string> Describe(Snapshot state, bool details)
    {
        if (state == null || state.Competitions.Count == 0)
            return new() { "大会登録規定：大会別の情報を確認できない" };
        var lines = new List<string> { $"大会登録規定：中継で確認した大会{state.Competitions.Count}件"
            + (state.Unidentified > 0 ? $"（大会名未確認{state.Unidentified}件）" : "") };
        foreach (var competition in state.Competitions)
        {
            string used = competition.Maximum is int max ? $"{competition.Registered}/{max}人" : "登録人数未確認";
            string deadline = competition.DeadlineDate is DateTime date
                ? $"、締切 {date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}" : "";
            if (!string.IsNullOrWhiteSpace(competition.Deadline)) deadline += $"、締切表示 {competition.Deadline}";
            lines.Add($"  {competition.Name}：{used}、登録期間 {competition.Window ?? "未確認"}{deadline}");
            lines.AddRange(RegistrationRuleCatalog.Describe(competition, Ctx.CurrentGameDay, details));
            if (!details) continue;
            if (competition.RegisteredIds != null || competition.UnregisteredIds != null)
                lines.Add($"    FM登録済一覧 {competition.RegisteredIds?.Count.ToString() ?? "未確認"}人、未登録一覧 {competition.UnregisteredIds?.Count.ToString() ?? "未確認"}人");
            if (!string.IsNullOrWhiteSpace(competition.Capacity)) lines.Add("    " + competition.Capacity);
            lines.AddRange(competition.Rules.Select(rule => "    " + rule));
            if (competition.RulePlayers is { Count: > 0 })
                foreach (var rule in competition.RuleCounts.Where(rule => competition.RulePlayers.ContainsKey(rule.Code)))
                {
                    var players = competition.RulePlayers[rule.Code];
                    string roster = competition.RegisteredIds == null ? "" : $"（登録済一覧と一致 {players.Count(competition.RegisteredIds.Contains)}人）";
                    lines.Add($"    FM規定別の選手一覧　{rule.Name} {players.Count}人{roster}");
                }
            if (!string.IsNullOrWhiteSpace(competition.Extra)) lines.Add("    " + competition.Extra);
            lines.AddRange(competition.Warnings.Select(warning => "    " + warning));
        }
        if (details) lines.AddRange(state.LeagueRequirements.Select(rule => "  リーグの現状：" + rule));
        return lines;
    }

    internal static async Task<List<string>> ReadDetails()
    {
        var lines = Describe(await ReadFromFm(await Game.Doc(), readRulePlayers: true), details: true);
        if (RegistrationRuleCatalog.DescribeCoverage() is string coverage) lines.Insert(0, coverage);
        return lines;
    }

    internal static async Task<List<string>> DescribePlayer(long playerId)
    {
        var scope = Ctx.Scope;
        var lines = new List<string> { $"選手の大会登録資料　ID {playerId}" };
        var top = await Game.Probe(new[] { SessionsPath }, timeout: 4);
        if (top.GetValueOrDefault(SessionsPath) is not List<object> sessions) return lines;
        for (int i = 0; i < sessions.Count; i++)
        {
            if (scope != Ctx.Scope) return new() { "セーブが変わったため選手の登録資料は保留" };
            if (sessions[i] is not string reference) continue;
            long rule = OfferPolicy.TransferActivityId(reference, "2052146000");
            if (rule is not (> 0 and <= int.MaxValue)) continue;
            string root = $"djpq.regperson{Guid.NewGuid():N}";
            string entry = root + ".Registration", person = root + ".Person";
            var vars = new List<Game.Var> { new() { name = entry, from = SessionsPath, index = i } };
            const string registered = "RegisteredPlayers", unregistered = "UnregisteredPlayers";
            var roster = await Game.Probe(new[] { entry, entry + ".Competition.Name", entry + ".ExtraSquadRules",
                entry + "." + registered, entry + "." + unregistered }, vars, 4);
            if (roster.GetValueOrDefault(entry) as string != reference
                || roster.GetValueOrDefault(entry + ".Competition.Name") is not string name || string.IsNullOrWhiteSpace(name)) continue;
            var matches = new[] { registered, unregistered }.SelectMany(field =>
                (roster.GetValueOrDefault(entry + "." + field) as List<object> ?? new())
                    .Select((item, index) => (Field: field, Reference: item as string, Index: index)))
                .Where(row => Planner.Id(row.Reference) == playerId).Take(2).ToList();
            if (matches.Count != 1) continue;
            var chosen = matches[0];
            vars.Insert(0, new() { name = root + ".Team", from = "human.Club.MainTeam" });
            vars.Insert(1, new() { name = root + ".PlayerSquadSelectionValue", value = (int)rule });
            vars.Add(new() { name = person, from = entry + "." + chosen.Field, index = chosen.Index });
            string[] fields = { "Name", "DateOfBirth", "ClubJoinDate", "Nationalities", "HomeGrownStatusText",
                "HomeGrownClubsText", "HomeGrownNationsText", "RequiresPlayingWorkPermit", "PlayerStatusFlagsForSquadRegistration" };
            var data = await Game.Probe(fields.Select(field => person + "." + field).Prepend(person), vars, 4);
            if (scope != Ctx.Scope) return new() { "セーブが変わったため選手の登録資料は保留" };
            if (data.GetValueOrDefault(person) as string != chosen.Reference) continue;
            object Value(string field) => data.GetValueOrDefault(person + "." + field);
            string Text(string field) => Value(field) as string ?? "未確認";
            var born = FmDate.Read(Value("DateOfBirth") as string);
            var joined = FmDate.Read(Value("ClubJoinDate") as string);
            static string Date(DateTime? date) => date?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? "未確認";
            string membership = chosen.Field == registered ? "登録済一覧" : "未登録一覧";
            var nations = ReadIds(Value("Nationalities"), "NationReference[");
            string permit = Value("RequiresPlayingWorkPermit") switch { true => "必要", false => "不要", _ => "未確認" };
            lines.Add($"  {name}　{Text("Name")}　{membership}。生年月日 {Date(born)}、クラブ加入日 {Date(joined)}、国籍 {nations?.Count.ToString() ?? "未確認"}、労働許可 {permit}");
            if (ReadAgeExemption(roster.GetValueOrDefault(entry + ".ExtraSquadRules") as string) is { } exemption)
                lines.Add("    年齢・在籍による登録免除　" + DescribeAgeExemption(exemption, born, joined));
            lines.Add($"    育成区分 {Text("HomeGrownStatusText")}／育成クラブ {Text("HomeGrownClubsText")}／育成国 {Text("HomeGrownNationsText")}");
            if (Value("PlayerStatusFlagsForSquadRegistration") is List<object> flags)
            {
                var labels = flags.OfType<Dictionary<string, object>>().Select(flag => flag.GetValueOrDefault("nJZ8") as string)
                    .Where(label => !string.IsNullOrWhiteSpace(label)).ToList();
                if (labels.Count > 0) lines.Add("    FM登録画面の状態 " + string.Join("／", labels));
            }
        }
        if (lines.Count == 1) lines.Add("  大会別の登録済・未登録一覧で選手を確認できない");
        return lines;
    }
}
