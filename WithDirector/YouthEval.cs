using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace WithDirector;

// The club's other teams (U-21, U-18…) judged by the SD, potential first.
// Data: the relay's /api/youth (the coaches' stars, each player seen from his own team; plain relay reads do not answer
// them). Run with the squad evaluation (weekly in a window, monthly outside one). The classes feed the replies to
// offers for these players (sale class and loan decision), so nothing is left to FM's own DoF.
internal static partial class YouthEval
{
    internal const string Promote = "トップチーム昇格候補", DevLoan = "育成レンタル", Develop = "育成継続", Release = "放出", Watch = "様子見";

    internal sealed class Prospect
    {
        public string Name, Team, Position, Class, Why, Ref, TrainingStatus;
        public double WageGbp;
        public long Id;
        public int Age;
        public double Level, Potential, ValueGbp;
        public DateTime? ContractEnd;
        public bool Intake;
    }

    internal static List<Prospect> Last = new();

    // kept for a restarted app (SquadEval.Restart.cs)
    internal sealed class Kept
    {
        public List<Prospect> Last;
        public List<SquadEval.Player> AsSquad;
        public DateTime? Day;
        public int Year, Month;
    }

    internal static Kept Snapshot() => scope.Save == Ctx.SaveKey && s_read is var (_, _, year, month)
        ? new Kept { Last = Last, AsSquad = s_asSquad, Day = scope.Day, Year = year, Month = month } : null;

    internal static void Restore(Kept kept)
    {
        if (kept?.Last == null || kept.Day == null || Ctx.SaveKey is not string save || Ctx.SaveSession is not string session) return;
        Last = kept.Last;
        s_asSquad = kept.AsSquad ?? new();
        scope = (save, session, kept.Day);
        s_read = (save, session, kept.Year, kept.Month);
    }
    static (string Save, string Session, DateTime? Day) scope;
    internal static bool Fresh => scope.Save != null && (scope.Save, scope.Session) == (Ctx.SaveKey, Ctx.SaveSession) && scope.Day is DateTime read
        && Ctx.CurrentGameDay is DateTime today && (today - read).TotalDays is >= 0 and < 8;
    // the same players as SquadEval.Player, so the offer replies judge them with the first team's rules
    static List<SquadEval.Player> s_asSquad = new();
    internal static IEnumerable<SquadEval.Player> AsSquad => Fresh ? s_asSquad : Enumerable.Empty<SquadEval.Player>();

    static double Mid(JsonElement e, string key) =>
        e.TryGetProperty(key, out var r) && r.ValueKind == JsonValueKind.Object
        && r.TryGetProperty("MinV", out var a) && a.ValueKind == JsonValueKind.Number
        && r.TryGetProperty("MaxV", out var b) && b.ValueKind == JsonValueKind.Number ? (a.GetDouble() + b.GetDouble()) / 2 : 0;

    static string ReadText(JsonElement row, string key) =>
        row.TryGetProperty(key, out var field) && field.ValueKind == JsonValueKind.String ? FmLocale.In(field.GetString(), key) : null;

    static DateTime? ReadContractEnd(string text) =>
        DateTime.TryParseExact(text, "d/M/yyyy", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date) ? date : null;

    static readonly Regex LoadContext = new(@"(?:\[|,)1198877028:(\d+)(?=,|\])");

    static List<JsonElement> CurrentRows(JsonElement payload, string team, string day, string session)
    {
        if (ReadText(payload, "team") != team || ReadText(payload, "day") != day
            || !payload.TryGetProperty("youth", out var list) || list.ValueKind != JsonValueKind.Array)
            return null;

        var context = LoadContext.Match(session ?? "");
        var rows = list.EnumerateArray().ToList();
        return context.Success && rows.All(row => row.ValueKind == JsonValueKind.Object
            && LoadContext.Match(ReadText(row, "Ref") ?? "").Value == context.Value)
            ? rows.Select(row => row.Clone()).ToList() : null;
    }

    // Youth contracts and classes hardly move: FM is asked once a game month
    // (the fetch took about 6 s of every squad evaluation). In between the last reading stands for today.
    static (string Save, string Session, int Year, int Month)? s_read;

    internal static async Task RefreshIfDue()
    {
        if (Ctx.CurrentGameDay is DateTime today && Last.Count > 0 && s_read == (Ctx.SaveKey, Ctx.SaveSession, today.Year, today.Month)
            && scope.Day is DateTime kept && today >= kept)
        {
            scope.Day = today;
            return;
        }
        await Refresh();
    }

    internal static async Task Refresh()
    {
        var reading = Ctx.Scope;
        if (reading.Save == null || reading.Day is not DateTime today) return;
        string team = Ctx.CurrentTeam;
        string day = today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        const string relay = "http://127.0.0.1:47827/api/";
        // looked at every 0.5 s, as long in all as before (11 × 1.5 s): the data is usually there in 2–4 s and the
        // coarser wait added most of a second to every restart
        const int maxReads = 31;
        List<JsonElement> rows = null;
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(4) };
            for (int attempt = 0; attempt < maxReads && reading == Ctx.Scope; attempt++)
            {
                using var doc = JsonDocument.Parse(await http.GetStringAsync(relay + "youth"));
                rows = CurrentRows(doc.RootElement, team, day, reading.Session);
                if (rows != null) break;
                if (attempt == 0 && reading == Ctx.Scope && await Ctx.MatchesLiveTeam())
                {
                    using var body = new StringContent("{}", Encoding.UTF8, "application/json");
                    using var requested = await http.PostAsync(relay + "fetch", body);
                    requested.EnsureSuccessStatusCode();
                }
                if (attempt + 1 < maxReads) await Task.Delay(500);
            }
        }
        catch (Exception e) { Log.Error("ユース評価：", e); return; }
        if (reading != Ctx.Scope) return;
        if (rows == null || !await Ctx.MatchesLiveTeam())
        {
            Log.Add("ユース評価：現在のFMロードに一致するデータを確認中");
            return;
        }

        var res = rows.Select(ReadProspect).OfType<Prospect>().ToList();
        var intake = await ReadIntake();
        if (reading != Ctx.Scope) return;
        if (intake is { Count: > 0 })
        {
            foreach (var prospect in res) prospect.Intake = intake.Contains(prospect.Id);
            Log.Add($"FMユースインテーク：{intake.Count}人／" + string.Join("、", intake.OrderBy(id => id).Select(id =>
                res.FirstOrDefault(player => player.Id == id)?.Name ?? $"選手ID {id}")));
        }
        // the first team's line: the 18th-best level is the squad's edge, the 11th-best a regular
        var first = SquadEval.Last.Where(p => p.Level > 0).OrderByDescending(p => p.Level).ToList();
        if (first.Count < 11)
        {
            Log.Add("ユース評価：トップチームの評価待ち");
            ReportContracts(res, today);
            return;
        }
        double edge = first[Math.Min(first.Count - 1, 17)].Level, regular = first[Math.Min(first.Count - 1, 10)].Level;

        bool scarce = SquadRights.Current.Planning && SquadRights.Others() < SquadRights.Current.Target;
        foreach (var p in res)
        {
            if (p.Potential <= 0) { p.Class = Watch; p.Why = "コーチの潜在評価なし"; continue; }
            // potential first: the ceiling decides whether he has a future here, the current level only when he goes up.
            // From the DoF: 選手の潜在能力判定 sets how far he believes the coaches' potential over the
            // current level (PotentialTrust 0.5 = as read), 若手指導 how many years longer he keeps developing them.
            double belief = SdJudgement.Current.PotentialTrust / 0.5;
            double potential = p.Level + Math.Max(0, p.Potential - p.Level) * belief;
            int patience = SdJudgement.Current.YouthPatience;
            string sd = $"（SDの見方：育成は{21 + patience}歳まで）";
            if (p.Level >= edge && p.Age >= 17)
            { p.Class = Promote; p.Why = $"今の実力がトップチームの18番手（{(edge - 10) / 2:0.#}★）以上"; }
            else if (scarce && SquadRights.ClubTrained(p.TrainingStatus) && p.Level >= edge - 1 && potential >= edge
                && p.Age >= 17 && p.ContractEnd >= today && !Departures.Gone(p.Id) && !LoanReview.StillOnLoan(p.Id)
                && SquadEval.InPlanner(p.Id) && Settings.Current.SaleStance(p.Id) != SquadEval.StanceSell)
            { p.Class = Promote; p.Why = "自クラブ育成が不足。今季のプランナー掲載、トップチーム18番手と半星以内で控え候補"; }
            else if (potential >= regular && p.Age >= 18 && p.Age <= 21 + patience)
            { p.Class = DevLoan; p.Why = $"SDの見る潜在{(potential - 10) / 2:0.#}★がトップチームの主力水準（{(regular - 10) / 2:0.#}★）、試合経験のため貸出{sd}"; }
            else if (potential >= edge && p.Age <= 21 + patience)
            { p.Class = Develop; p.Why = $"SDの見る潜在{(potential - 10) / 2:0.#}★がトップチームの18番手水準（{(edge - 10) / 2:0.#}★）以上、クラブで育てる{sd}"; }
            else if (p.Age >= 19 + patience || potential < edge - 2)
            { p.Class = Release; p.Why = $"SDの見る潜在{(potential - 10) / 2:0.#}★がトップチームに届かない{sd}"; }
            else { p.Class = Watch; p.Why = "若く、潜在がまだ読み切れない"; }
        }
        if (reading != Ctx.Scope) return;
        var asSquad = res.Where(p => p.Id > 0).Select(p => new SquadEval.Player
        {
            Name = p.Name, Id = p.Id, Age = p.Age, Position = p.Position, Level = p.Level, Potential = p.Potential, TrainingStatus = p.TrainingStatus,
            ValueGbp = p.ValueGbp, Group = Verdict.Group(p.Position) ?? "?", Role = "ユース（" + p.Class + "）",
            // sale classes for the offer replies: a prospect is protected, a release is sold
            SellClass = p.Class switch { Release => "積極売却", Promote => "高額なら売却", DevLoan or Develop => "非売却", _ => "売却推奨" },
            AutoSellClass = p.Class,
        }).ToList();
        await JudgeContracts(res, asSquad, today);
        if (reading != Ctx.Scope) return;
        scope = reading;
        Last = res;
        s_asSquad = asSquad;
        s_read = (reading.Save, reading.Session, today.Year, today.Month);
        Log.Add($"ユース評価：{res.Count}人（{string.Join("、", res.GroupBy(p => p.Class).Select(g => $"{g.Key}{g.Count()}"))}）"
            + string.Concat(res.Where(p => p.Class is Promote or DevLoan or Release).OrderBy(p => p.Class)
                .Select(p => $"／{p.Class}：{p.Name}（{p.Team}、{p.Age}歳、潜在{(p.Potential - 10) / 2:0.#}★）")));
        ReportContracts(res, today);
    }

    static Prospect ReadProspect(JsonElement row)
    {
        string name = ReadText(row, "Name");
        if (string.IsNullOrWhiteSpace(name)) return null;
        return new()
        {
            Name = name,
            TrainingStatus = ReadText(row, "homegrownstatustext"),
            Team = ReadText(row, "Team") ?? "",
            Position = ReadText(row, "BestPositionShortString") ?? "",
            Age = row.TryGetProperty("Age", out var age) && age.ValueKind == JsonValueKind.Number
                && age.TryGetInt32(out int years) ? years : 0,
            Id = Planner.Id(ReadText(row, "Ref")),
            Ref = ReadText(row, "Ref"),
            WageGbp = ReadText(row, "FullContract.Wage.DisplayValue") is string wage
                && TransferCurrency.ToPounds(wage, Verdict.Money(wage, upper: false)) is double pounds ? pounds : 0,
            Level = Mid(row, "CoachCurrentAbilityStarRange"),
            Potential = Mid(row, "CoachPotentialAbilityStarRange"),
            ContractEnd = ReadContractEnd(ReadText(row, "FullContract.EndDateShortText")),
            ValueGbp = row.TryGetProperty("TransferValueRange", out var value) && value.ValueKind == JsonValueKind.Object
                && value.TryGetProperty("b5rs", out var cash) && cash.ValueKind == JsonValueKind.Number ? cash.GetDouble() : 0,
        };
    }

    static void ReportContracts(IEnumerable<Prospect> prospects, DateTime today)
    {
        var known = prospects.Where(p => p.Id > 0 && p.ContractEnd.HasValue).ToList();
        var expiring = known.Where(p => p.ContractEnd >= today && p.ContractEnd <= today.AddMonths(6))
            .OrderBy(p => p.ContractEnd).ToList();
        Log.Add($"ユース契約：FM満了日を確認 {known.Count}人、6か月以内 {expiring.Count}人");
        foreach (var prospect in expiring)
        {
            string review = prospect.Class switch
            {
                Promote or DevLoan or Develop => "残留に向けた契約確認",
                Release => "満了で放出を検討",
                _ => "満了前に再評価",
            };
            Log.Add($"ユース契約：{prospect.Name}（{prospect.Team}、{prospect.Age}歳）"
                + $"、FM満了日 {prospect.ContractEnd:yyyy-MM-dd}、{review}");
        }
    }

    // a youth loan: a development loan for 育成レンタル, any sensible loan for 放出; kept at the club otherwise
    internal static bool LoanAllowed(long playerId, out string why)
    {
        var p = Fresh ? Last.FirstOrDefault(x => x.Id == playerId) : null;
        why = p == null ? null : $"{p.Class}（{p.Team}、{p.Age}歳、潜在{(p.Potential - 10) / 2:0.#}★）";
        return p == null || p.Class is DevLoan or Release or Watch;
    }
}
