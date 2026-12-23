using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace WithDirector;

// The club as the plugin captured it (GET /api/context): squad, recruitment focuses, planner, budget, registration.
internal static class Ctx
{
    internal static string CurrentClubName { get; private set; }
    internal static string CurrentTeam { get; private set; }
    const string GameName = "game.GameName", Created = "game.DateCreated", Saves = "game.NumberTimesSaved",
        LiveDay = "game.CurrentGameDate", Team = "human.Club.MainTeam", ClubName = "human.Club.Name";
    internal const string RosterPath = Team + ".PlayersDropdown";
    internal const string RosterField = "ptvl";
    internal static IReadOnlyDictionary<long, string> Roster { get; private set; }
    internal static string RosterReference(long id) => Roster?.GetValueOrDefault(id);
    static readonly SemaphoreSlim LoadGate = new(1, 1);
    internal sealed record SaveIdentity(string Name, string Key, string Session, DateTime Created, long TeamId);
    static SaveIdentity s_save;
    internal static string SaveKey => s_save?.Key;
    internal static string SaveName => s_save?.Name;
    internal static string SaveSession => s_save?.Session;
    internal static (string Save, string Session, DateTime? Day) Scope => (SaveKey, SaveSession, CurrentGameDay);
    static long TeamId => long.TryParse(CurrentTeam, NumberStyles.None, CultureInfo.InvariantCulture, out long team) ? team : 0;
    internal static DateTime? CurrentGameDay { get; private set; }
    internal static List<Dictionary<string, object>> SquadRaw { get; private set; }
    internal static bool SquadAbilitiesCurrent { get; private set; }
    static (string Save, string Session, DateTime? Day, List<Dictionary<string, object>> Rows) s_goodSquad;
    static ((string Save, string Session, DateTime? Day) Scope, long[] Ids, List<Dictionary<string, object>> Rows) s_directSquad;
    static readonly object SquadFetchGate = new();
    static (string Save, string Session, DateTime At) s_squadFetch;
    internal static List<Dictionary<string, object>> FocusesRaw { get; private set; }
    internal static List<Dictionary<string, object>> PlannerRaw { get; private set; }
    internal static string TransferBudgetText { get; private set; }
    internal static bool RegistrationFull { get; private set; }
    internal static bool MultiCountryAreas { get; private set; } // the running plugin takes a country for each area

    static List<Dictionary<string, object>> Rows(object o) => (o as List<object>)?.OfType<Dictionary<string, object>>().ToList();

    internal static double? AbilityMidpoint(object value) =>
        value is Dictionary<string, object> range
        && range.GetValueOrDefault("MinV") is double lower && range.GetValueOrDefault("MaxV") is double upper
        && lower > 0 && upper >= lower && double.IsFinite(upper) ? lower / 2 + upper / 2 : null;

    internal static bool CompleteSquadAbilities(IReadOnlyList<Dictionary<string, object>> rows)
        => rows is { Count: > 0 } && rows.All(row => row?.GetValueOrDefault("Name") is string name && !string.IsNullOrWhiteSpace(name)
            && AbilityMidpoint(row.GetValueOrDefault("CoachCurrentAbilityStarRange")) != null
            && AbilityMidpoint(row.GetValueOrDefault("CoachPotentialAbilityStarRange")) != null);

    internal static List<(string Reference, string Name)> ReadRoster(object value, string team)
    {
        long session = OfferPolicy.TransferActivityId(team, "1198877028");
        if (session <= 0 || value is not List<object> { Count: > 0 } list) return null;
        var roster = new List<(string Reference, string Name)>();
        var seen = new HashSet<long>();
        foreach (var item in list.OfType<Dictionary<string, object>>())
        {
            if (item.GetValueOrDefault(RosterField) is not string reference || !reference.StartsWith("PersonReference[", StringComparison.Ordinal)
                || Planner.Id(reference) is not > 0 || OfferPolicy.TransferActivityId(reference, "1198877028") != session
                || item.GetValueOrDefault("qvJ6") is not string name || string.IsNullOrWhiteSpace(name)
                || !seen.Add(Planner.Id(reference))) return null;
            roster.Add((reference, name));
        }
        return roster.Count == list.Count ? roster : null;
    }

    static bool MatchesRoster(IEnumerable<string> names, List<(string Reference, string Name)> roster)
        => names.OrderBy(name => name, StringComparer.Ordinal).SequenceEqual(roster.Select(row => row.Name).OrderBy(name => name, StringComparer.Ordinal));

    static async Task ApplySquadCapture(object payload, List<(string Reference, string Name)> roster)
    {
        var incoming = Rows(payload);
        Roster = roster?.ToDictionary(row => Planner.Id(row.Reference), row => row.Reference);
        SquadAbilitiesCurrent = s_save != null && roster != null && payload is List<object> raw && incoming?.Count == raw.Count
            && CompleteSquadAbilities(incoming) && MatchesRoster(incoming.Select(row => row["Name"] as string), roster);
        if (s_save != null && roster != null && !SquadAbilitiesCurrent)
        {
            var ids = Roster.Keys.OrderBy(id => id).ToArray();
            if (s_directSquad.Scope == Scope && s_directSquad.Ids.SequenceEqual(ids)) incoming = s_directSquad.Rows;
            else
            {
                var fields = new[] { "Name", "BestPositionShortString", "CoachCurrentAbilityStarRange", "CoachPotentialAbilityStarRange",
                    "FullContract.Wage.DisplayValue", "MoraleString", "homegrownstatustext" };
                var rows = await Game.ReadEach(RosterPath, Enumerable.Range(0, roster.Count).ToList(),
                    fields.Select(field => "@p." + field).Prepend("@p").ToArray(), "@p", 2, listField: RosterField, teamContext: true);
                incoming = rows.Count == roster.Count && rows.Select((row, i) => row?.GetValueOrDefault("@p") as string == roster[i].Reference).All(match => match)
                    ? rows.Select(row => fields.ToDictionary(field => field, field => row.GetValueOrDefault("@p." + field))).ToList() : null;
                if (CompleteSquadAbilities(incoming))
                {
                    s_directSquad = (Scope, ids, incoming);
                    Log.Add($"スカッド能力評価：FMのトップチーム一覧から{incoming.Count}人分を取得");
                }
            }
            SquadAbilitiesCurrent = CompleteSquadAbilities(incoming);
        }
        if (SquadAbilitiesCurrent)
            s_goodSquad = (SaveKey, SaveSession, CurrentGameDay, incoming);
        SquadRaw = s_save != null && (SaveKey, SaveSession) == (s_goodSquad.Save, s_goodSquad.Session)
            && CurrentGameDay >= s_goodSquad.Day ? s_goodSquad.Rows : null;
    }

    internal static async Task RereadSquad()
    {
        var (save, session, _) = Scope;
        if (save == null || session == null) return;
        lock (SquadFetchGate)
        {
            var now = DateTime.UtcNow;
            if ((save, session) == (s_squadFetch.Save, s_squadFetch.Session) && now - s_squadFetch.At < TimeSpan.FromSeconds(30)) return;
            s_squadFetch = (save, session, now);
        }
        Log.Add("スカッド能力評価：FMへ再取得を依頼。前回の正常な評価を保持");
        await Game.RequestContextRefresh();
    }

    internal static SaveIdentity IdentifySave(string title, string created, object count, string liveTeam, long expectedTeam)
    {
        if (expectedTeam <= 0 || Planner.Id(liveTeam) != expectedTeam || count is not double saves || !double.IsFinite(saves)
            || saves < 1 || saves != Math.Truncate(saves)
            || !DateTime.TryParseExact(created, "d/M/yyyy", CultureInfo.InvariantCulture, DateTimeStyles.None, out var createdOn))
            return null;
        var titleMatch = Regex.Match(title?.Trim() ?? "", @"\A「(?<name>.+)」\s*（セーブ[0-9,]+回）\z", RegexOptions.CultureInvariant);
        if (!titleMatch.Success) return null;
        string name = titleMatch.Groups["name"].Value;
        long session = OfferPolicy.TransferActivityId(liveTeam, "1198877028");
        if (session <= 0 || string.IsNullOrWhiteSpace(name)) return null;
        string stable = FormattableString.Invariant($"{createdOn:yyyy-MM-dd}\n{name.Normalize().ToUpperInvariant()}");
        string digest = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(stable)));
        return new(name, FormattableString.Invariant($"fm-{digest}_{expectedTeam}"), liveTeam, createdOn, expectedTeam);
    }

    internal static async Task<bool> MatchesLiveTeam()
    {
        var saved = s_save;
        if (saved == null) return false;
        var (rows, _) = await Game.Rpc(new { op = "read", timeout = 2, paths = new[] { Team } });
        return rows.FirstOrDefault() is Dictionary<string, object> snapshot
            && snapshot.GetValueOrDefault(Team) as string == saved.Session && s_save == saved;
    }

    internal static async Task<bool> Load()
    {
        await LoadGate.WaitAsync();
        try { return await ReadContext(); }
        finally { LoadGate.Release(); }
    }

    static async Task<bool> ReadContext()
    {
        var cached = Game.Context();
        var probe = Game.Probe(new[] { GameName, Created, Saves, LiveDay, Team, ClubName, RosterPath }, timeout: 2);
        await Task.WhenAll(cached, probe);
        var c = cached.Result;
        var live = probe.Result;
        if (c == null)
        {
            s_save = null;
            Roster = null;
            SquadRaw = null;
            SquadAbilitiesCurrent = false;
            return false;
        }
        // the plugin's own club name can still be the last save's just after another one was loaded: FM's comes first
        CurrentClubName = live.GetValueOrDefault(ClubName) is string named && !string.IsNullOrWhiteSpace(named)
            ? named : c.GetValueOrDefault("club") as string;
        CurrentTeam = c.GetValueOrDefault("team") as string;
        CurrentGameDay = DateTime.TryParseExact(c.GetValueOrDefault("day") as string, "yyyy-MM-dd", CultureInfo.InvariantCulture,
            DateTimeStyles.None, out var d) ? d : null;
        string priorSave = SaveKey;
        var loaded = !string.IsNullOrWhiteSpace(CurrentClubName) && CurrentGameDay is DateTime day
            && FmDate.Read(live.GetValueOrDefault(LiveDay) as string) == day
            ? IdentifySave(live.GetValueOrDefault(GameName) as string, live.GetValueOrDefault(Created) as string,
                live.GetValueOrDefault(Saves), live.GetValueOrDefault(Team) as string, TeamId) : null;
        string notice = null;
        if (loaded == null) s_save = null;
        else
        {
            int count = (int)(double)live[Saves];
            var today = CurrentGameDay.Value;
            if (!SaveLines.Continues(loaded, count, today)) s_save = null; // no records until it is known whose they are
            (string key, notice) = await SaveLines.Resolve(loaded, count, today);
            s_save = key == null ? null : loaded with { Key = key };
        }
        if (notice != null) Log.Add(notice);
        if (s_save != null && SaveKey != priorSave) SaveFiles.EnsureManifest(s_save, CurrentClubName);
        await ApplySquadCapture(c.GetValueOrDefault("squad"), ReadRoster(live.GetValueOrDefault(RosterPath), s_save?.Session));
        // the currency FM shows money in, read off the squad's wages (「£10万/週」); kept when none can be read
        var wages = SquadRaw?.Select(row => row.GetValueOrDefault("FullContract.Wage.DisplayValue") as string)
            .FirstOrDefault(text => text != null && (text.Contains('£') || text.Contains('€')));
        TransferCurrency.ReadDisplayCurrency(wages);
        FocusesRaw = Rows(c.GetValueOrDefault("focuses"));
        PlannerRaw = Rows(c.GetValueOrDefault("planner"));
        TransferBudgetText = Game.Flat(c.GetValueOrDefault("transferBudget"));
        RegistrationFull = c.GetValueOrDefault("registrationFull") is bool b && b;
        MultiCountryAreas = c.GetValueOrDefault("multiCountryAreas") is true;
        if (s_save != null && !SquadAbilitiesCurrent)
        {
            SquadEval.MarkAbilityRefreshPending();
            await RereadSquad();
        }
        else if (SquadAbilitiesCurrent && SquadEval.HasPreviousEvaluation)
        {
            var names = SquadRaw.Select(row => row.GetValueOrDefault("Name") as string).ToHashSet(StringComparer.Ordinal);
            if (SquadEval.Last.Any(player => !names.Contains(player.Name)))
                SquadEval.MarkAbilityRefreshPending();
        }
        return s_save != null;
    }
}
