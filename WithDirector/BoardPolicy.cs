using System.Text.RegularExpressions;

namespace WithDirector;

// The board's club vision (objectives) and culture, as the lines the DoF works within.
// The board decides what must be kept; the DoF (SdJudgement) decides how to choose inside it.
// The board's own importance number (重要度の値, 0..10: 必須 10, 強く希望 7-8, 優先 4-5, 希望 1-3) is used as it is:
// weight = value / 10; a value of HardFrom (4) or more is a line the app keeps (no signing, no contract past it).
// Read from the plugin's DoF document (/api/doc 「ビジョン目標」: 目標, 重要度, 区分). Only objectives about signings,
// contracts and resale are used; league, cup, youth and finances are left to their own parts of the app.
// ClubContext refreshes this with the club staff and transfer window.
internal static class BoardPolicy
{
    internal sealed record Cap(int FromAge, int MaxYears, bool Hard, string Text);

    internal sealed class Policy
    {
        public string Source = "役員会の方針なし";
        // 「N歳以上の選手を獲得しない」: the oldest age a signing may have, and whether it is a line (必須/優先)
        public int? MaxSigningAge;
        public bool MaxSigningAgeHard;
        public string MaxSigningAgeText;
        // 「トップチーム要員としてN歳以下の選手を獲得する」: a bonus for signings at or under this age
        public int? PreferredSigningAge;
        public double PreferredSigningWeight;
        // 「売却利益を目的として、選手と契約する」: 0..1 by importance
        public double ResaleWeight;
        public string ResaleText;
        // 「トップチーム選手にはN年以上の契約を提示する」 and 「N歳以上の選手にはM年を超える契約を提示しない」
        public int? MinContractYears;
        public List<Cap> Caps = new();
        public List<string> Basis = new();

        // the most years the board allows for a player of this age (null = no cap)
        public int? MaxYears(double? age) => age is double a
            ? Caps.Where(c => a >= c.FromAge).Select(c => (int?)c.MaxYears).Min() : null;
    }

    static (string Save, string Session, Policy Policy) s_current;
    static ((string Save, string Session, DateTime? Day) Scope, RegistrationEvidence.Snapshot Evidence) s_registration;
    static (string Club, string Report) s_weeklyReport;

    internal static Policy Current => Loaded ? s_current.Policy : new Policy();

    internal static bool Loaded => (s_current.Save, s_current.Session) == (Ctx.SaveKey, Ctx.SaveSession) && s_current.Policy != null;

    internal static string CandidateRegistrationNote
        => RegistrationEvidence.CandidateNote(s_registration.Evidence, Ctx.RegistrationFull, s_registration.Scope, Ctx.Scope);

    internal static void Reset()
    {
        s_current = default;
        s_registration = default;
        RegistrationSlots.Reset();
        s_weeklyReport = default;
    }

    internal static async Task<Policy> Refresh()
    {
        var scope = Ctx.Scope;
        var doc = await Game.Doc();
        if (scope != Ctx.Scope) return Current;
        var evidence = await RegistrationEvidence.ReadFromFm(doc);
        var boardRequests = await Deadline.ReadBoardRequestSummary();
        if (scope != Ctx.Scope) return Current;
        RegistrationEvidence.RecordRules(evidence, scope);
        s_registration = (scope, evidence);
        await SquadRights.Refresh(evidence);
        if (scope != Ctx.Scope) return Current;
        var lines = RegistrationEvidence.Describe(evidence, details: false);
        lines.Add(boardRequests);
        var report = (Ctx.SaveKey, string.Join("\n", lines));
        if (s_weeklyReport != report)
        {
            s_weeklyReport = report;
            foreach (string line in lines) Log.Add(line);
        }
        var rows = (doc?.GetValueOrDefault("ビジョン目標") as List<object>)?.OfType<Dictionary<string, object>>().ToList();
        if (rows == null || Ctx.SaveKey == null) return Current;
        var policy = Parse(rows.Select(r => (r.GetValueOrDefault("目標") as string, r.GetValueOrDefault("重要度の値") is double v ? (int)v : 0)));
        policy.Source = Ctx.CurrentClubName ?? "?";
        bool changed = !Loaded
            || string.Join("／", s_current.Policy.Basis) != string.Join("／", policy.Basis);
        s_current = (scope.Save, scope.Session, policy);
        if (changed) Log.Add("役員会の方針：" + (policy.Basis.Count > 0 ? string.Join("／", policy.Basis) : "移籍・契約に関わる目標なし"));
        return policy;
    }

    internal const int HardFrom = 4;
    static bool Hard(int importance) => importance >= HardFrom;
    static double Weight(int importance) => Math.Clamp(importance / 10.0, 0, 1);

    internal static Policy Parse(IEnumerable<(string Text, int Importance)> objectives)
    {
        var policy = new Policy();
        foreach (var (text, importance) in objectives)
        {
            if (string.IsNullOrWhiteSpace(text) || importance <= 0) continue;
            string label = text;
            if (Regex.Match(text, @"(\d+)歳以上の選手を獲得しない") is { Success: true } noOld)
            {
                int age = int.Parse(noOld.Groups[1].Value) - 1;
                if (policy.MaxSigningAge == null || age < policy.MaxSigningAge)
                {
                    policy.MaxSigningAge = age;
                    policy.MaxSigningAgeHard = Hard(importance);
                    policy.MaxSigningAgeText = label;
                }
                policy.Basis.Add($"{label} → 獲得は{age}歳まで" + (Hard(importance) ? "（守る線）" : "（減点）"));
            }
            else if (Regex.Match(text, @"(\d+)歳以下の選手を獲得する") is { Success: true } young)
            {
                policy.PreferredSigningAge = int.Parse(young.Groups[1].Value);
                policy.PreferredSigningWeight = Weight(importance);
                policy.Basis.Add($"{label} → {policy.PreferredSigningAge}歳以下を加点");
            }
            else if (text.Contains("売却利益") && text.Contains("契約"))
            {
                policy.ResaleWeight = Math.Max(policy.ResaleWeight, Weight(importance));
                policy.ResaleText = label;
                policy.Basis.Add($"{label} → 再販価値を重く見る");
            }
            else if (Regex.Match(text, @"(\d+)歳以上の選手には(\d+)年を超える契約を提示しない") is { Success: true } cap)
            {
                policy.Caps.Add(new(int.Parse(cap.Groups[1].Value), int.Parse(cap.Groups[2].Value), Hard(importance), label));
                policy.Basis.Add($"{label} → 契約は{cap.Groups[2].Value}年まで");
            }
            else if (Regex.Match(text, @"(\d+)年以上の契約を提示する") is { Success: true } longer)
            {
                policy.MinContractYears = int.Parse(longer.Groups[1].Value);
                policy.Basis.Add($"{label} → 若い選手には{policy.MinContractYears}年");
            }
        }
        return policy;
    }

    // The contract length the app plans with (total cost of owning, acquisition contract checks): the board's long
    // contracts for the young, cut to the board's cap for the age. Without board objectives: the app's old rule.
    internal static int ContractYears(double? age)
    {
        var policy = Current;
        int years = (age ?? 27) < 28 ? Math.Max(4, policy.MinContractYears ?? 4) : (age ?? 27) < 31 ? 3 : 2;
        if (policy.MaxYears(age) is int cap) years = Math.Min(years, cap);
        return Math.Max(1, years);
    }

    // A contract that runs past the board's cap for this age: the reason, or null when it fits.
    internal static string ContractBlock(double? age, double contractDays)
    {
        // only the lines the board keeps (重要度 4+) stop a contract: a stricter wish below that must not
        var rule = Current.Caps.Where(c => c.Hard && age >= c.FromAge).OrderBy(c => c.MaxYears).FirstOrDefault();
        // a season-end date can sit a few days past whole years: allow 45 days
        if (rule == null || contractDays <= rule.MaxYears * 365.25 + 45) return null;
        return $"契約期間が役員会の上限（{rule.Text}）を超える";
    }
}
