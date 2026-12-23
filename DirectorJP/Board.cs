using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using DateTime = System.DateTime;

namespace DirectorJP;

// Passive board collector. Nothing is ever sent to the engine.
// RequestHooks notes which channel key the UI opened for which (reference, property); when the engine answers that key,
// the value is handed to Store. A background timer writes BepInEx/DirectorJP/board/latest.json (+ club_<id>.json).
//
// Which club is ours comes from the UI's own requests:
//   GameReference.CMct       -> TeamReference of the team the human manages now
//   TeamReference.ieNi       -> ClubReference of that team
//   TeamReference.cjMU       -> TeamConfidenceReference (board confidence) of that team
//   TeamReference.StgR       -> staff roles of that team (shown on staff screens only)
// When CMct changes (the manager moved), everything collected for the old club is dropped.
// The DoF features are active only when the club has a Sporting Director or a Director of Football.
internal static class Board
{
    internal static readonly HashSet<string> ClubProps = new()
    {
        "name", "ViOl", "Z4cW", "ViOc", "Viys", "91", "6MU6", "blfB", "i9nk", "dRw8", "5Jbl", "V274", "gtkk", "JJ7f", "ux2P", "r3Iq",
    };

    internal static readonly HashSet<string> ConfidenceProps = new()
    {
        "WQXS", "iajq", "SZtr", "tRDU", "vxPz", "jU9W", "oayd", "CZQm",
        "4ssg", "4zmg", "nnrF", "YCq7", "mA5F", "0otV", "niy[", "upUd",
    };

    internal static readonly HashSet<string> TeamProps = new() { "ieNi", "cjMU", "StgR" };

    // Staff role ids from the staff screen: 10 = スポーツディレクター, 88 = テクニカルディレクター.
    // Priority SD → TD (some clubs give the same job to a technical director): the TD is taken only
    // when no SD / DoF post is filled.
    static readonly HashSet<int> DirectorRoleIds = new() { 10 };
    static readonly HashSet<int> TechnicalRoleIds = new() { 88 };
    static readonly Regex TechnicalRoleName = new("テクニカルディレクター|Technical Director", RegexOptions.IgnoreCase);
    internal static bool IsTechnicalRole(int roleId, string roleName) =>
        !IsDirectorRole(roleId, roleName) && (TechnicalRoleIds.Contains(roleId) || TechnicalRoleName.IsMatch(roleName ?? ""));
    static readonly Regex DirectorRoleName = new("スポーツディレクター|フットボールディレクター|ディレクター・オブ・フットボール|Director of Football|Sporting Director",
        RegexOptions.IgnoreCase);

    internal static bool Wants(string refType, string prop, string identity) =>
        (refType == "PersonReference" && IsDirectorPerson(Index(identity))) ||
        (refType == "ClubReference" && ClubProps.Contains(prop)) ||
        (refType == "TeamConfidenceReference" && ConfidenceProps.Contains(prop)) ||
        (refType == "TeamReference" && TeamProps.Contains(prop)) ||
        (refType == "GameReference" && (prop == "CMct" || prop == "9gnZ"));

    static string s_gameDate;
    internal static DateTime? CurrentGameDay { get; private set; }

    // GameDate.Data1 = year << 17 | dayOfYear << 8 | low byte (checked: 265719808 = 2027, day 144 = 24 May 2027).
    static string ParseGameDate(object v)
    {
        var m = Regex.Match(v?.ToString() ?? "", @"Data1 = (\d+)");
        if (!m.Success || !long.TryParse(m.Groups[1].Value, out var d1)) return null;
        int year = (int)(d1 >> 17), doy = (int)((d1 >> 8) & 0x1FF);
        if (year < 1900 || year > 2200 || doy < 1 || doy > 366) return null;
        var date = new DateTime(year, 1, 1).AddDays(doy - 1);
        CurrentGameDay = date;
        return date.ToString("yyyy年M月d日（ddd）", new System.Globalization.CultureInfo("ja-JP"));
    }

    sealed class Entry
    {
        internal object Value;
        internal DateTime At;
    }

    sealed class Staff
    {
        internal DateTime At;
        internal List<Dictionary<string, object>> Roles = new();
        internal List<string> Directors = new(); // role names of SD / DoF posts that are filled
        internal List<string> DirectorPersons = new(); // PersonReference indexes of the people in those posts
        internal List<string> Technical = new(), TechnicalPersons = new(); // the TD posts, used when no SD is filled
    }

    // People whose PersonReference answers we keep (the club's SD / DoF), and what we got for them.
    static readonly HashSet<string> s_directorPersons = new();
    static readonly Dictionary<string, Dictionary<string, Entry>> s_persons = new();

    internal static string CurrentTeam { get { lock (s_lock) return s_currentTeam; } }

    internal static bool IsDirectorRole(int roleId, string roleName) =>
        DirectorRoleIds.Contains(roleId) || DirectorRoleName.IsMatch(roleName ?? "");

    // From Fetch (binding system, no screen needed): staff groups of the managed team and the SD / DoF's own fields.
    static Dictionary<string, Entry> s_activePerson;
    static Dictionary<string, Entry> s_activeBoard; // "club.<Name>" / "conf.<Name>" from Fetch

    internal static void StoreActiveBoard(Dictionary<string, object> fields)
    {
        lock (s_lock)
        {
            var now = DateTime.Now;
            s_activeBoard = fields.ToDictionary(kv => kv.Key, kv => new Entry { Value = kv.Value, At = now });
            var club = s_currentTeam != null && s_teamClub.TryGetValue(s_currentTeam, out var c) ? c : null;
            if (club != null)
                foreach (var kv in fields)
                    if (kv.Value != null && (kv.Key.StartsWith("club.VisionObjective") || kv.Key.StartsWith("club.Board")))
                        AddObjectives(club, kv.Value);
            s_dirty = true;
        }
    }

    static List<Dictionary<string, object>> s_squad;
    static DateTime s_squadAt;

    internal static void StoreSquad(List<Dictionary<string, object>> players)
    {
        lock (s_lock) { s_squad = players; s_squadAt = DateTime.Now; s_dirty = true; }
    }

    static List<Dictionary<string, object>> s_planner, s_focuses;
    static object s_registration, s_transfers, s_focusChoices;

    internal static void StoreFocusChoices(object c)
    {
        lock (s_lock) { s_focusChoices = c; s_dirty = true; }
    }

    internal static void StoreTransfers(object t)
    {
        lock (s_lock) { s_transfers = t; s_dirty = true; }
    }

    // ---- sections written by with Director's exe (verdicts, scouting department...), put into the DoF's document as-is ----
    static readonly Dictionary<string, object> s_extra = new();
    internal static void StoreExtra(string key, object value)
    {
        lock (s_lock) { if (value == null) s_extra.Remove(key); else s_extra[key] = value; s_dirty = true; }
    }
    internal static List<Dictionary<string, object>> SquadRaw { get { lock (s_lock) return s_squad?.ToList(); } }

    // the club's other teams (U-21, U-18…), for with Director's youth evaluation
    static List<Dictionary<string, object>> s_youth;
    internal static void StoreYouth(List<Dictionary<string, object>> players) { lock (s_lock) s_youth = players; }
    internal static List<Dictionary<string, object>> YouthRaw { get { lock (s_lock) return s_youth?.ToList(); } }
    internal static List<Dictionary<string, object>> FocusesRaw { get { lock (s_lock) return s_focuses?.ToList(); } }
    internal static List<Dictionary<string, object>> PlannerRaw { get { lock (s_lock) return s_planner?.ToList(); } }
    internal static string TransferBudgetText => ActiveBoardCopy().TryGetValue("club.TransferBudget", out var e) ? e.Value?.ToString() : null;
    // the registration summary says no place is left (Recruit.Slots: "空きなし")
    internal static bool RegistrationFull
    {
        get
        {
            object reg; lock (s_lock) reg = s_registration;
            return reg != null && System.Text.Json.JsonSerializer.Serialize(Conv.Jsonable(reg), new System.Text.Json.JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }).Contains("空きなし");
        }
    }

    // "GameDate { Data1 = … }" → "2027年7月1日（木）"
    internal static string DateText(object v)
    {
        var day = CurrentGameDay;
        var s = ParseGameDate(v);
        CurrentGameDay = day; // ParseGameDate records today's date; this is another date
        return s;
    }

    internal static void StoreRegistration(object reg)
    {
        lock (s_lock) { s_registration = reg; s_dirty = true; }
    }
    static DateTime s_recruitAt;

    internal static void StoreRecruit(List<Dictionary<string, object>> planner, List<Dictionary<string, object>> focuses)
    {
        lock (s_lock) { s_planner = planner; s_focuses = focuses; s_recruitAt = DateTime.Now; s_dirty = true; }
    }

    // Recruitment focuses as the DoF reads them.
    static List<object> FocusRows()
    {
        List<Dictionary<string, object>> fs;
        lock (s_lock) fs = s_focuses;
        if (fs == null) return null;
        string T(Dictionary<string, object> f, string k) => f.TryGetValue(k, out var v) && v != null ? v.ToString() : null;
        bool B(Dictionary<string, object> f, string k) => f.TryGetValue(k, out var v) && v is bool b && b;
        return fs.Select(f => (object)new Dictionary<string, object>
        {
            ["条件"] = f.TryGetValue("RecruitmentFocusFiltersList", out var fl) ? Conv.FilterText(fl) : null,
            ["地域"] = T(f, "RecruitmentFocusAreasListString"),
            ["担当スカウト"] = T(f, "RecruitmentFocusScoutsListString"),
            ["作成"] = string.Join(" ", new[] { T(f, "RecruitmentFocusCreatedByString"), T(f, "RecruitmentFocusCreationDateShortString") }.Where(x => x != null)),
            ["状態"] = B(f, "IsFocusComplete") ? "完了" : B(f, "IsFocusStruggling") ? "難航" : "進行中",
            ["推薦された候補数"] = T(f, "RecommendedPlayerPoolCount"),
            ["スタッフ推奨のフォーカス"] = B(f, "IsRecommendedFocus") ? "はい" : null,
            ["id"] = T(f, "UniqueId"),
        }.Where(kv => kv.Value is string sv && sv.Length > 0).ToDictionary(kv => kv.Key, kv => kv.Value)).ToList();
    }

    // One readable row per player for the DoF.
    static List<object> SquadRows()
    {
        List<Dictionary<string, object>> squad;
        lock (s_lock) squad = s_squad;
        if (squad == null) return null;
        // nested records (value ranges...) become their readable values joined; references are dropped
        static string Flat(object v) => v switch
        {
            null => null,
            RefBox => null,
            Dictionary<string, object> d => string.Join(" / ", d.Values.Select(Flat).Where(x => !string.IsNullOrEmpty(x) && x != "False" && x != "0")),
            List<object> l => string.Join(" / ", l.Select(Flat).Where(x => !string.IsNullOrEmpty(x))),
            _ => v.ToString(),
        };
        string S(Dictionary<string, object> p, string k) => p.TryGetValue(k, out var v) ? Flat(v) is string t && t.Length > 0 ? t : null : null;
        // star ranges arrive as "16 / 17" on a 20-step scale
        string Stars(Dictionary<string, object> p, string k)
        {
            var t = S(p, k);
            if (t == null) return null;
            var parts = t.Split(" / ");
            if (parts.Length == 2 && parts[0] == parts[1]) return parts[0] + "/20";
            return parts.Length == 2 ? $"{parts[0]}〜{parts[1]}/20" : t;
        }
        // transfer value: the "€… - €…" text inside the record
        string Value(Dictionary<string, object> p)
        {
            var t = S(p, "TransferValueRange");
            return t?.Split(" / ").LastOrDefault(x => x.Contains('€')) ?? t;
        }
        var rows = new List<object>();
        foreach (var p in squad)
        {
            var row = new Dictionary<string, object>
            {
                ["名前"] = S(p, "Name"),
                ["年齢"] = S(p, "Age"),
                ["ポジション"] = S(p, "BestPositionShortString"),
                ["国籍"] = S(p, "NationalityText"),
                ["現在の能力"] = Stars(p, "CoachCurrentAbilityStarRange"),
                ["潜在能力"] = Stars(p, "CoachPotentialAbilityStarRange"),
                ["役割"] = S(p, "FullContract.AgreedPlayingTime.DisplayValue"),
                ["契約満了"] = S(p, "FullContract.EndDateShortText"),
                ["週給"] = S(p, "FullContract.Wage.DisplayValue"),
                ["市場価値"] = Value(p),
                ["士気"] = S(p, "MoraleString"),
                ["出場"] = S(p, "Appearances"),
                ["得点"] = S(p, "Goals"),
                ["平均評価"] = S(p, "AverageRating"),
                ["HG（このリーグ）"] = S(p, "homegrownstatustext") is string hg && hg != "-" ? hg : "なし",
                ["育成"] = string.Join("／", new[] { S(p, "HomeGrownNationsText"), S(p, "HomeGrownClubsText") }.Where(x => !string.IsNullOrEmpty(x))),
            };
            foreach (var k in row.Where(kv => kv.Value == null).Select(kv => kv.Key).ToList()) row.Remove(k);
            rows.Add(row);
        }
        return rows;
    }

    static Dictionary<string, Entry> ActiveBoardCopy()
    {
        lock (s_lock) return s_activeBoard == null ? new() : new(s_activeBoard);
    }

    internal static void StoreActiveStaff(object groups)
    {
        lock (s_lock)
        {
            if (s_currentTeam == null) return;
            s_teamStaff[s_currentTeam] = ParseStaff(groups);
            SetDirectors(s_teamStaff[s_currentTeam]);
            s_dirty = true;
        }
    }

    internal static void StoreActivePerson(Dictionary<string, object> fields)
    {
        lock (s_lock)
        {
            var now = DateTime.Now;
            s_activePerson = fields.ToDictionary(kv => kv.Key, kv => new Entry { Value = kv.Value, At = now });
            s_dirty = true;
        }
    }

    internal static bool IsDirectorPerson(string index)
    {
        lock (s_lock) return index.Length > 0 && s_directorPersons.Contains(index);
    }

    static string s_directorPid;

    static void SetDirectors(Staff staff)
    {
        // another person in the post: the fields fetched for the old one must not be shown as his
        var pid = staff?.DirectorPersons.FirstOrDefault();
        if (s_directorPid != null && pid != s_directorPid) s_activePerson = null;
        s_directorPid = pid;
        s_directorPersons.Clear();
        if (staff != null) foreach (var p in staff.DirectorPersons) s_directorPersons.Add(p);
    }

    // keyed by the database index of the reference (last part of its identity), stable within a save
    static readonly Dictionary<string, Dictionary<string, Entry>> s_clubs = new();
    static readonly Dictionary<string, Dictionary<string, Entry>> s_confidence = new();
    static readonly Dictionary<string, Dictionary<string, Dictionary<string, object>>> s_objectives = new();
    static readonly Dictionary<string, string> s_teamClub = new();
    static readonly Dictionary<string, string> s_teamConfidence = new();
    static readonly Dictionary<string, Staff> s_teamStaff = new();
    static string s_currentTeam;   // from GameReference.CMct
    static bool s_cmctSeen;
    static string s_activeClub;    // club whose data is being written
    static readonly object s_lock = new();
    static bool s_dirty;
    static Timer s_timer;
    static string s_lastJson;

    static string Dir => Path.Combine(BepInEx.Paths.BepInExRootPath, "DirectorJP", "board");

    internal static void Start()
    {
        s_timer = new Timer(_ => Flush(), null, 5000, 5000);
    }

    // "825307168:28,1198877028:1326975,1685218662:50332189" -> "50332189" (the middle part changes every load)
    internal static string Index(string identity)
    {
        if (string.IsNullOrEmpty(identity)) return "";
        var last = identity.Split(',').Last();
        int c = last.LastIndexOf(':');
        return c >= 0 ? last.Substring(c + 1) : last;
    }

    // Main thread, inside the SendDataResponse postfix. value is already converted (Conv.ToObject).
    internal static void Store(string refType, string identity, string prop, object value)
    {
        var id = Index(identity);
        lock (s_lock)
        {
            switch (refType)
            {
                case "GameReference" when prop == "9gnZ":
                    s_gameDate = ParseGameDate(value) ?? s_gameDate;
                    break;
                case "GameReference":
                    s_cmctSeen = true;
                    var team = value is RefBox t ? Index(t.Identity) : null;
                    if (team != s_currentTeam)
                    {
                        Plugin.Log.LogInfo($"board: managed team is now {team ?? "none"} (was {s_currentTeam ?? "unknown"})");
                        s_currentTeam = team;
                    }
                    break;
                case "TeamReference":
                    if (prop == "ieNi" && value is RefBox c) s_teamClub[id] = Index(c.Identity);
                    else if (prop == "cjMU" && value is RefBox f) s_teamConfidence[id] = Index(f.Identity);
                    else if (prop == "StgR")
                    {
                        s_teamStaff[id] = ParseStaff(value);
                        if (id == s_currentTeam) SetDirectors(s_teamStaff[id]);
                    }
                    break;
                case "ClubReference":
                    Put(s_clubs, id, prop, value);
                    if (prop == "ViOl" || prop == "Z4cW") AddObjectives(id, value);
                    break;
                case "TeamConfidenceReference":
                    Put(s_confidence, id, prop, value);
                    break;
                case "PersonReference":
                    if (s_directorPersons.Contains(id)) Put(s_persons, id, prop, value);
                    break;
            }
            s_dirty = true;
        }
    }

    static void Put(Dictionary<string, Dictionary<string, Entry>> map, string id, string prop, object value)
    {
        if (!map.TryGetValue(id, out var props)) map[id] = props = new();
        props[prop] = new Entry { Value = value, At = DateTime.Now };
    }

    // Each screen asks for a different subset (home: season targets, vision screen: all). Keep every one by objective id.
    static void AddObjectives(string club, object value)
    {
        if (!s_objectives.TryGetValue(club, out var byId)) s_objectives[club] = byId = new();
        var items = value is List<object> l ? l : value is Dictionary<string, object> one ? new List<object> { one } : new List<object>();
        foreach (var o in items)
            if (o is Dictionary<string, object> d && d.GetValueOrDefault("cvoi") is object oid)
                byId[oid.ToString()] = d;
    }

    // StgR: a record holding a list of role groups {cwnt = filled, "17 !" = role name, QKws = role id, MaxV, prls = people}.
    static Staff ParseStaff(object value)
    {
        var staff = new Staff { At = DateTime.Now };
        void Walk(object o, int depth)
        {
            if (depth > 4 || o == null) return;
            if (o is Dictionary<string, object> d)
            {
                if (d.ContainsKey("QKws") && d.ContainsKey("17 !"))
                {
                    var name = d["17 !"]?.ToString() ?? "";
                    int roleId = Num(d.GetValueOrDefault("QKws"));
                    int filled = Num(d.GetValueOrDefault("cwnt"));
                    staff.Roles.Add(new Dictionary<string, object> { ["役職"] = name, ["役職ID"] = roleId, ["人数"] = filled });
                    if (filled > 0 && (DirectorRoleIds.Contains(roleId) || DirectorRoleName.IsMatch(name)))
                    {
                        staff.Directors.Add(name);
                        if (d.GetValueOrDefault("prls") is List<object> people)
                            foreach (var p in people.OfType<RefBox>()) staff.DirectorPersons.Add(Index(p.Identity));
                    }
                    else if (filled > 0 && IsTechnicalRole(roleId, name))
                    {
                        staff.Technical.Add(name);
                        if (d.GetValueOrDefault("prls") is List<object> people)
                            foreach (var p in people.OfType<RefBox>()) staff.TechnicalPersons.Add(Index(p.Identity));
                    }
                    return;
                }
                foreach (var v in d.Values) Walk(v, depth + 1);
            }
            else if (o is List<object> l) foreach (var v in l) Walk(v, depth + 1);
        }
        Walk(value, 0);
        if (staff.Directors.Count == 0 && staff.Technical.Count > 0)
        {
            staff.Directors.AddRange(staff.Technical);
            staff.DirectorPersons.AddRange(staff.TechnicalPersons);
        }
        return staff;
    }

    static void Flush()
    {
        try
        {
            string club;
            Dictionary<string, Entry> clubData, conf;
            List<Dictionary<string, object>> objectives;
            Staff staff;
            lock (s_lock)
            {
                if (!s_dirty) return;
                s_dirty = false;
                club = CurrentClub();
                if (club == null)
                {
                    // The manager moved (or is out of work) and the new club is not known yet: never show the old one.
                    if (s_cmctSeen && s_activeClub != null)
                    {
                        Plugin.Log.LogInfo($"board: left club {s_activeClub}, dropping its data");
                        DropAllExcept(null);
                        s_activeClub = null;
                        s_lastJson = null;
                        WriteStatus(s_currentTeam == null ? "無効" : "保留",
                            s_currentTeam == null ? "監督が無所属" : "新しいクラブの情報待ち。ホーム画面を表示すると入る");
                    }
                    return;
                }
                if (club != s_activeClub)
                {
                    if (s_activeClub != null)
                        Plugin.Log.LogInfo($"board: club changed {s_activeClub} -> {club}, dropping the old club's data");
                    DropAllExcept(club);
                    s_activeClub = club;
                    s_lastJson = null;
                }
                clubData = s_clubs.TryGetValue(club, out var cd) ? new(cd) : new();
                objectives = s_objectives.TryGetValue(club, out var byId) ? byId.Values.ToList() : new();
                var confId = s_currentTeam != null && s_teamConfidence.TryGetValue(s_currentTeam, out var ci) ? ci : null;
                conf = confId != null && s_confidence.TryGetValue(confId, out var cf) ? new(cf) : new();
                staff = s_currentTeam != null && s_teamStaff.TryGetValue(s_currentTeam, out var st) ? st : null;
            }
            if (staff != null) SaveStaff(club, staff);
            else staff = LoadStaff(club);
            Dictionary<string, Entry> person = null;
            lock (s_lock)
            {
                if (s_directorPersons.Count == 0 && staff != null) SetDirectors(staff);
                var pid = staff?.DirectorPersons.FirstOrDefault();
                if (pid != null && s_persons.TryGetValue(pid, out var pd)) person = new(pd);
                // merge: passive answers (FourCC keys) and fetched fields (readable names); fetched wins on clashes
                if (s_activePerson != null)
                {
                    person ??= new();
                    foreach (var kv in s_activePerson) person[kv.Key] = kv.Value;
                }
            }
            var pidNow = staff?.DirectorPersons.FirstOrDefault();
            if (person != null && person.Count > 0) SavePerson(club, pidNow, person);
            else if (pidNow != null) person = LoadPerson(club, pidNow);
            Write(club, clubData, conf, objectives, staff, person ?? new());
        }
        catch (Exception e) { Plugin.Log.LogError($"board flush: {e}"); }
    }

    // Only the club of the team named by CMct. Nothing is written until the UI has asked for both.
    static string CurrentClub()
    {
        if (s_currentTeam == null) return null;
        return s_teamClub.TryGetValue(s_currentTeam, out var c) ? c : null;
    }

    static void WriteStatus(string status, string reason)
    {
        var doc = new Dictionary<string, object>
        {
            ["更新日時"] = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
            ["状態"] = status,
            ["理由"] = reason,
        };
        Directory.CreateDirectory(Dir);
        var json = JsonSerializer.Serialize(doc, s_json);
        CurrentJson = json;
        CurrentStatus = status;
        CurrentReason = reason;
        CurrentClub_ = null;
        CurrentClubName = null;
        File.WriteAllText(Path.Combine(Dir, "latest.json"), json, new UTF8Encoding(false));
        Plugin.Log.LogInfo($"board: {status} ({reason})");
    }

    static void DropAllExcept(string club)
    {
        foreach (var k in s_clubs.Keys.Where(k => k != club).ToList()) s_clubs.Remove(k);
        foreach (var k in s_objectives.Keys.Where(k => k != club).ToList()) s_objectives.Remove(k);
        var keepConf = s_currentTeam != null && s_teamConfidence.TryGetValue(s_currentTeam, out var ci) ? ci : null;
        foreach (var k in s_confidence.Keys.Where(k => k != keepConf).ToList()) s_confidence.Remove(k);
        foreach (var k in s_teamStaff.Keys.Where(k => k != s_currentTeam).ToList()) s_teamStaff.Remove(k);
        s_persons.Clear();
        s_activePerson = null;
        s_activeBoard = null;
        s_squad = null;
        s_planner = null;
        s_focuses = null;
        s_registration = null;
        s_transfers = null;
        s_extra.Clear();
        s_focusChoices = null;
        SetDirectors(s_currentTeam != null && s_teamStaff.TryGetValue(s_currentTeam, out var st) ? st : null);
    }

    // Staff are only sent while a staff screen is open, so remember the last answer per club (never across clubs).
    static void SaveStaff(string club, Staff staff)
    {
        var doc = new Dictionary<string, object>
        {
            ["取得日時"] = staff.At.ToString("yyyy-MM-dd HH:mm:ss"),
            ["SDまたはDoF"] = staff.Directors,
            ["SDまたはDoFの人物"] = staff.DirectorPersons,
            ["役職"] = staff.Roles,
        };
        Directory.CreateDirectory(Dir);
        File.WriteAllText(Path.Combine(Dir, $"staff_club_{club}.json"), JsonSerializer.Serialize(doc, s_json), new UTF8Encoding(false));
    }

    // The DoF's own data (name, attributes) only arrives while their profile is open: keep it per club and person.
    static void SavePerson(string club, string pid, Dictionary<string, Entry> person)
    {
        var doc = new Dictionary<string, object>
        {
            ["人物"] = pid,
            ["取得日時"] = person.Values.Max(e => e.At).ToString("yyyy-MM-dd HH:mm:ss"),
            ["データ"] = person.ToDictionary(kv => kv.Key, kv => Conv.Jsonable(kv.Value.Value)),
        };
        Directory.CreateDirectory(Dir);
        File.WriteAllText(Path.Combine(Dir, $"dof_club_{club}.json"), JsonSerializer.Serialize(doc, s_json), new UTF8Encoding(false));
    }

    static Dictionary<string, Entry> LoadPerson(string club, string pid)
    {
        var file = Path.Combine(Dir, $"dof_club_{club}.json");
        if (!File.Exists(file)) return null;
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(file));
            if (doc.RootElement.GetProperty("人物").GetString() != pid) return null; // a different person holds the post now
            DateTime.TryParse(doc.RootElement.GetProperty("取得日時").GetString(), out var at);
            var res = new Dictionary<string, Entry>();
            foreach (var p in doc.RootElement.GetProperty("データ").EnumerateObject())
                res[p.Name] = new Entry { Value = FromJson(p.Value), At = at };
            return res;
        }
        catch { return null; }
    }

    static object FromJson(JsonElement e) => e.ValueKind switch
    {
        JsonValueKind.String => e.GetString(),
        JsonValueKind.Number => e.GetDouble(),
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        JsonValueKind.Array => e.EnumerateArray().Select(FromJson).ToList(),
        JsonValueKind.Object => e.EnumerateObject().ToDictionary(p => p.Name, p => FromJson(p.Value)),
        _ => null,
    };

    static Staff LoadStaff(string club)
    {
        var file = Path.Combine(Dir, $"staff_club_{club}.json");
        if (!File.Exists(file)) return null;
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(file));
            var s = new Staff();
            if (DateTime.TryParse(doc.RootElement.GetProperty("取得日時").GetString(), out var at)) s.At = at;
            foreach (var d in doc.RootElement.GetProperty("SDまたはDoF").EnumerateArray()) s.Directors.Add(d.GetString());
            if (doc.RootElement.TryGetProperty("SDまたはDoFの人物", out var ps))
                foreach (var p in ps.EnumerateArray()) s.DirectorPersons.Add(p.GetString());
            return s;
        }
        catch { return null; }
    }

    static object V(Dictionary<string, Entry> d, string k) => d != null && d.TryGetValue(k, out var e) ? e.Value : null;

    // {評価, 説明} with the empty parts left out; null when both are missing.
    static object Pair(object grade, object text)
    {
        if (grade == null && text == null) return null;
        var d = new Dictionary<string, object>();
        if (grade != null) d["評価"] = grade;
        if (text != null) d["説明"] = text;
        return d;
    }

    static string At(Dictionary<string, Entry> d, params string[] keys)
    {
        var t = keys.Where(d.ContainsKey).Select(k => d[k].At).DefaultIfEmpty().Max();
        return t == default ? null : t.ToString("yyyy-MM-dd HH:mm:ss");
    }

    static readonly JsonSerializerOptions s_json = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    // What the chat reads: the current club's document (same as latest.json) and its state.
    internal static volatile string CurrentJson;
    internal static volatile string CurrentStatus = "保留";
    internal static volatile string CurrentReason = "ゲームが読み込まれていない";
    internal static volatile string CurrentClub_ = null;
    internal static volatile string CurrentClubName = null;

    internal static volatile string CurrentDirectorName;

    static void Write(string club, Dictionary<string, Entry> clubData, Dictionary<string, Entry> conf,
        List<Dictionary<string, object>> raw, Staff staff, Dictionary<string, Entry> person)
    {
        var dofName = (V(person, "Name") ?? V(person, "name")) as string;
        CurrentDirectorName = string.IsNullOrWhiteSpace(dofName) ? null : dofName;
        var ab = ActiveBoardCopy();
        var name = (V(ab, "club.Name") ?? V(clubData, "name")) as string;
        if (string.IsNullOrWhiteSpace(name)) name = "（取得中）";

        string status, reason;
        if (staff == null) { status = "保留"; reason = "スタッフ情報を取得中"; }
        else if (staff.Directors.Count == 0) { status = "無効"; reason = "クラブにスポーツディレクター / DoF がいない"; }
        else if (string.IsNullOrWhiteSpace(dofName))
        { status = "保留"; reason = string.Join("、", staff.Directors) + " のデータを取得中"; }
        else { status = "有効"; reason = $"{string.Join("、", staff.Directors)}：{dofName}"; }

        var doc = new Dictionary<string, object>
        {
            ["更新日時"] = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
            ["状態"] = status,
            ["理由"] = reason,
            ["クラブ"] = name,
            ["ゲーム内の日付"] = s_gameDate ?? "（未取得）",
            ["クラブID"] = club,
            ["スタッフの取得日時"] = staff?.At.ToString("yyyy-MM-dd HH:mm:ss"),
        };
        if (status == "有効")
        {
            var objectives = Objectives(raw);
            doc["ビジョン目標の取得日時"] = At(ab, "club.VisionObjectiveList#-1", "club.VisionObjectiveList#1") ?? At(clubData, "ViOl", "Z4cW");
            doc["ビジョンの期間"] = V(ab, "club.VisionObjectiveYearString#ctx") ?? V(ab, "club.VisionObjectiveYearString");
            doc["ビジョン目標"] = objectives;
            doc["役員会の信頼度の取得日時"] = At(ab, "conf.BoardVisionString") ?? At(conf, "WQXS", "iajq", "SZtr");
            doc["役員会の信頼度"] = new Dictionary<string, object>
            {
                ["総評"] = V(ab, "conf.BoardVisionString") ?? V(conf, "WQXS"),
                ["好評価"] = V(ab, "conf.BoardFeedbackHighlights") ?? V(conf, "iajq"),
                ["不満"] = V(ab, "conf.BoardFeedbackCriticism") ?? V(conf, "SZtr"),
                ["評価"] = new Dictionary<string, object>
                {
                    ["総合"] = Pair(V(ab, "conf.BoardConfidenceOverallGrade"), V(ab, "conf.BoardConfidenceOverallString")),
                    ["クラブビジョン"] = Pair(V(ab, "conf.BoardVisionGrade"), null),
                    ["試合"] = Pair(V(ab, "conf.BoardMatchGrade"), V(ab, "conf.BoardMatchString")),
                    ["スカッド"] = Pair(V(ab, "conf.BoardSquadConfidenceGrade"), V(ab, "conf.BoardSquadConfidenceString")),
                    ["戦術"] = Pair(V(ab, "conf.BoardTacticsGrade"), V(ab, "conf.BoardTacticsString") ?? V(ab, "conf.BoardTacticsFeedback")),
                    ["移籍"] = Pair(V(ab, "conf.BoardTransferConfidenceOverallGrade"), V(ab, "conf.BoardTransferConfidenceOverallSummaryText")),
                },
                ["分野別の評価文"] = new Dictionary<string, object>
                {
                    ["チーム運営"] = V(conf, "tRDU"),
                    ["試合結果"] = V(conf, "vxPz"),
                    ["移籍市場"] = V(conf, "jU9W"),
                    ["戦術"] = V(conf, "oayd"),
                    ["選手からの支持"] = V(conf, "CZQm"),
                },
            };
            var attrs = Attributes(person);
            doc["DoF本人"] = new Dictionary<string, object>
            {
                ["名前"] = CurrentDirectorName,
                ["役職"] = staff?.Directors.FirstOrDefault(),
                ["年齢"] = V(person, "Age") ?? V(person, "15"),
                ["性格"] = V(person, "Personality") ?? V(person, "Psnt"),
                ["好みのフォーメーション"] = V(person, "PreferredFormationString") ?? V(person, "b3sX"),
                ["能力値"] = attrs.Count > 0 ? attrs : null,
                ["能力値の取得日時"] = attrs.Count > 0 ? At(person, person.Keys.ToArray()) : null,
                ["データ"] = person.ToDictionary(kv => kv.Key, kv => Conv.Jsonable(kv.Value.Value)),
            };
            var squad = SquadRows();
            doc["スカッドの取得日時"] = squad == null ? null : s_squadAt.ToString("yyyy-MM-dd HH:mm:ss");
            doc["スカッド"] = squad;
            List<Dictionary<string, object>> planner;
            lock (s_lock) planner = s_planner;
            doc["チームプランナー"] = planner;
            doc["採用フォーカス"] = FocusRows();
            lock (s_lock) doc["大会登録規定"] = s_registration;
            lock (s_lock) doc["移籍活動"] = s_transfers;
            lock (s_lock) foreach (var kv in s_extra) doc[kv.Key] = kv.Value;
            lock (s_lock) doc["採用フォーカスで指定できるもの"] = s_focusChoices;
            doc["採用情報の取得日時"] = planner == null ? null : s_recruitAt.ToString("yyyy-MM-dd HH:mm:ss");
            doc["財務の取得日時"] = At(clubData, "91", "6MU6", "blfB");
            doc["財務"] = new Dictionary<string, object>
            {
                ["移籍予算"] = V(ab, "club.TransferBudget") ?? V(clubData, "91"),
                ["給与"] = V(clubData, "6MU6"),
                ["給与支払額"] = V(clubData, "blfB"),
            };
            doc["生データ"] = new Dictionary<string, object>
            {
                ["club"] = clubData.ToDictionary(kv => kv.Key, kv => Conv.Jsonable(kv.Value.Value)),
                ["confidence"] = conf.ToDictionary(kv => kv.Key, kv => Conv.Jsonable(kv.Value.Value)),
                ["fetched"] = ab.ToDictionary(kv => kv.Key, kv => Conv.Jsonable(kv.Value.Value)),
            };
        }

        var json = JsonSerializer.Serialize(Conv.Jsonable(doc), s_json);
        CurrentJson = json;
        CurrentStatus = status;
        CurrentReason = reason;
        CurrentClub_ = club;
        CurrentClubName = name;
        // Skip rewriting when only timestamps would change.
        var body = Regex.Replace(json, "\"[^\"]*日時\": (null|\"[^\"]*\")", "");
        if (body == s_lastJson) return;
        s_lastJson = body;

        Directory.CreateDirectory(Dir);
        // latest.json always describes the current club only; club_<id>.json keeps each club's last state.
        File.WriteAllText(Path.Combine(Dir, "latest.json"), json, new UTF8Encoding(false));
        if (status == "有効") File.WriteAllText(Path.Combine(Dir, $"club_{club}.json"), json, new UTF8Encoding(false));
        Plugin.Log.LogInfo($"board: {status} for club {club} ({reason})");
    }

    // Attribute lists look like [{name="人材管理", ptvl=16, Strn="非常に高い", ...}]. Collect them from any field.
    static List<object> Attributes(Dictionary<string, Entry> person)
    {
        var res = new List<object>();
        var seen = new HashSet<string>();
        foreach (var e in person.Values)
        {
            if (e.Value is not List<object> list) continue;
            foreach (var o in list.OfType<Dictionary<string, object>>())
            {
                if (o.GetValueOrDefault("name") is not string n || o.GetValueOrDefault("Strn") is not string r) continue;
                if (!seen.Add(n)) continue;
                var v = o.GetValueOrDefault("ptvl");
                res.Add(new Dictionary<string, object> { ["項目"] = n, ["評価"] = r, ["値"] = v is double d ? (int)d : v });
            }
        }
        return res;
    }

    static List<object> Objectives(List<Dictionary<string, object>> raw)
    {
        raw = raw.OrderBy(o => Num(o.GetValueOrDefault("cvoc"))).ThenByDescending(o => Num(o.GetValueOrDefault("coip"))).ToList();
        var seen = new HashSet<string>();
        var res = new List<object>();
        foreach (var o in raw)
        {
            var id = o.GetValueOrDefault("cvoi")?.ToString() ?? "";
            if (!seen.Add(id)) continue;
            int imp = Num(o.GetValueOrDefault("coip"));
            int verdict = Num(o.GetValueOrDefault("cvop"));
            res.Add(new Dictionary<string, object>
            {
                ["目標"] = o.GetValueOrDefault("cvon"),
                ["重要度"] = ImportanceLabel(imp),
                ["重要度の値"] = imp,
                ["役員会の判断"] = VerdictLabel(verdict),
                ["判断の値"] = verdict,
                ["役員会のコメント"] = o.GetValueOrDefault("aZDo"),
                ["説明"] = o.GetValueOrDefault("hint"),
                ["期間"] = o.GetValueOrDefault("Viys"),
                ["区分"] = Num(o.GetValueOrDefault("cvoc")),
                ["id"] = id,
            });
        }
        return res;
    }

    static int Num(object o) => o is double d ? (int)d : int.TryParse(o?.ToString(), out var i) ? i : 0;

    // Mapping confirmed against the in-game screen (band edges between samples are estimates).
    static string ImportanceLabel(int v) => v switch
    {
        >= 10 => "必須",
        >= 6 => "強く希望",
        >= 4 => "優先",
        >= 1 => "希望",
        _ => "なし",
    };

    static string VerdictLabel(int v) => v switch
    {
        4 => "順調",
        6 => "意見なし",
        7 => "判断を保留",
        11 => "満足",
        _ => $"不明({v})",
    };
}
