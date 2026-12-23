using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace WithDirector;

// The DoF's verdict on each incoming target: 獲る / 先にスカウト / 背伸び / 見送り, with one reason.
// Judged against this club (squad at the position, planner, recruitment focuses, budget, registration),
// not a generic rating. Deterministic, so C (auto-reject) and B (offers from the Plan) can act on it;
// the chat only puts it into words.
// Fog of war: only what the club's scouts know. No report, or an old one → 先にスカウト.
//
// Readings per person (unverified names from the UI bundles; each one may come back empty):
// TransferValueRange.ScoutingKnowledgeLevel.ActualValue, ScoutRecommendationGrade,
// ClubCoachReport.HasScoutedInfo / ScoutedCurrentAbilityInfo.StarRange / ScoutedPotentialAbilityInfo.StarRange /
// ScoutedGradeInfo.GradeString / ScoutedProConsList.ProsList / ConsList / ScoutedReportBasicInfo.DateCreated
internal static class Verdict
{
    internal const string Sign = "獲る", ScoutFirst = "先にスカウト", Stretch = "背伸び", Pass = "見送り";

    // ---- thresholds (one place, so they can be tuned) ----
    // From the DoF (the lines were fixed 2.0 / 1.3 / 31 days / 4): 交渉 lowers how far over the
    // market value he goes (20 → 1.7× / 1.2×), データ分析 keeps reports longer and accepts thinner scouting when the
    // data fills the gap. The budget share stays a finance line.
    const double FeeOverValuePass = 2.0;
    const double FeeOverValueStretch = 1.3;
    const double BudgetStretch = 0.7;        // fee above 70% of the remaining transfer budget → 背伸び (finance)
    static int ReportMaxDays => Math.Clamp(31 + 3 * (SdJudgement.Current.DataAnalysis - 10), 21, 60);
    static double MinKnowledge => SdJudgement.Current.ReadsData ? 3 : 4; // TransferValueRange knowledge, max 5 (なし1 乏しい2 僅か3 十分4 豊富5)

    internal sealed class Candidate
    {
        public string Name, Club, Position, Nationality, Homegrown, Grade, ValueText, Wage, ContractEnd, ReportDate, ReportBy, KnowledgeText, TransferStatus;
        public int? RecommendationGrade;
        public bool RecommendationRead;
        public double? Age, Knowledge, CaLo, CaHi, PaLo, PaHi, ValueHi, Fee;
        // his place at his club now (FullContract.AgreedPlayingTime qvJ5: 10 有望, 22 先発レギュラー …) and his club's standing
        public string ClubRole; public double? ClubRoleRank, ClubReputation;
        public bool ListedForLoan;
        public bool? Unemployed, Injured;
        public string ContractClubRef, InjuryRecurrence, InjuryMissed, Personality;
        public int? InjuryHistoryCount;
        public double WageGbp; // his weekly wage now (FullContract.Wage qvJ5, GBP)
        public bool? Scouted;
        public List<string> Pros = new(), Cons = new(), Offers = new();
        public List<string> AdaptationNotes; // null in cached reports from before the scout observations were read
        public List<string> Languages; // 「ドイツ語（流暢）」 as his profile lists them; null = not read yet
        // read only for a DoF whose tendencies ask for them (Transfers.ReadTendencyFields); null = not read
        public string ClubNation, ClubDivision;
        public double? WorldReputation;
        public string Source, PlayerRef, ClubRef;
    }

    internal sealed class Result
    {
        // Role: the place the DoF can offer him here (一番手 / ローテーション / 育成 / 控え)
        public string Verdict, Reason, Role;
        public List<string> Notes = new();
    }

    // ---------------------------------------------------------------- reading

    const string R = "PlayerReportForContextTeam.";

    static readonly string[] Fields =
    {
        "Name", "Age", "BestPositionShortString", "NationalityText", "Club.Name", "homegrownstatustext",
        "TransferValueRange", "FullContract.Wage", "FullContract.Wage.DisplayValue", "FullContract.EndDateShortText",
        "TransferValueRange.ScoutingKnowledgeLevel.ActualValue", "TransferValueRange.ScoutingKnowledgeLevel.Text",
        // the club's scout report: needs a variable "Team" (our team) beside the player, as the game's screens set it
        R + "HasScoutedInfo", R + "ScoutedCurrentAbilityInfo.StarRange", R + "ScoutedPotentialAbilityInfo.StarRange",
        R + "ScoutedGradeInfo", R + "ScoutedProConsList.ProsList", R + "ScoutedProConsList.ConsList",
        R + "ScoutedReportBasicInfo.DateCreated", R + "ScoutedReportBasicInfo.ReportProvider.Name",
        "CurrentAbilityStarRange", "PotentialAbilityStarRange",
        "TransferStatusDetails.TransferStatusDescription.Text", // 移籍リスト入り / 売却不可 … (what the asking price depends on)
        "FullContract.AgreedPlayingTime", "Club.Reputation", "LoanStatusDetails",
        "IsUnemployed", "ContractClub", "IsInjured", "InjuriesHistoryCount",
        "InjuryPronenessRecurringString", "InjuriesPercentageMissedString", "Personality", "LanguagesSpokenList",
    };

    static readonly System.Threading.SemaphoreSlim s_gate = new(1, 1);
    internal static List<object> Last = new();

    // Incoming targets from the transfer activity (players at other clubs that the club is dealing for).
    internal static async Task<List<object>> Refresh()
    {
        if (!await s_gate.WaitAsync(0)) return null;
        try
        {
            if (!await Ctx.Load() || !SquadEval.AbilitiesReady) return null;
            var scope = Ctx.Scope;
            var cands = await ReadIncoming();
            if (scope != Ctx.Scope || !SquadEval.AbilitiesReady) return null;
            var rows = new List<object>();
            foreach (var c in cands)
            {
                var r = Judge(c);
                rows.Add(Row(c, r));
            }
            Last = rows;
            Log.Add($"判定: {rows.Count}人");
            return rows;
        }
        catch (Exception e) { Log.Error($"判定: ", e); return null; }
        finally { s_gate.Release(); }
    }

    // One player, set up as the variable djpq.Player (with djpq.Team = our team beside it, for the scout report).
    internal static async Task<Candidate> ReadPlayer(List<Game.Var> vars, string source, string myClub, string P = "djpq.Player")
        => await FromRead(await Game.ProbePlayer(ReadPaths(P), vars, 8, P), vars, source, myClub, P);

    static IEnumerable<string> ReadPaths(string P) => Fields.Select(f => P + "." + f).Append(P + ".ActiveTransferOffersList");

    // the full read of many candidates in a few requests (Game.ProbePlayers); each player as ReadPlayer would read him
    internal static async Task<List<Candidate>> ReadPlayers(IReadOnlyList<(List<Game.Var> Vars, string Source, string P)> items, string myClub)
    {
        var reads = await Game.ProbePlayers(items.Select(item => (ReadPaths(item.P), item.Vars, item.P)).ToList(), 8);
        var res = new List<Candidate>(items.Count);
        for (int i = 0; i < items.Count; i++) res.Add(await FromRead(reads[i], items[i].Vars, items[i].Source, myClub, items[i].P));
        return res;
    }

    static async Task<Candidate> FromRead(Dictionary<string, object> r, List<Game.Var> vars, string source, string myClub, string P)
    {
        object V(string f) => r.GetValueOrDefault(P + "." + f);
        var club = V("Club.Name")?.ToString();
        if (club != null && myClub != null && club == myClub) return null; // our own player: a sale, not a target
        var grade = V(R + "ScoutedGradeInfo") as Dictionary<string, object>;
        var c = new Candidate
        {
            Source = source, PlayerRef = r.GetValueOrDefault(P) as string, ClubRef = V("Club") as string,
            Name = V("Name")?.ToString(),
            Club = club,
            Age = V("Age") as double?,
            Position = V("BestPositionShortString")?.ToString(),
            Nationality = V("NationalityText")?.ToString(),
            Homegrown = V("homegrownstatustext")?.ToString(),
            // the shown value ("€8.5万 - €85万") sits in key 1HlX of the record; the rest is explanation text
            ValueText = (V("TransferValueRange") as Dictionary<string, object>)?.GetValueOrDefault("1HlX") as string ?? Flat(V("TransferValueRange")),
            Wage = Flat(V("FullContract.Wage.DisplayValue")),
            WageGbp = (V("FullContract.Wage") as Dictionary<string, object>)?.GetValueOrDefault("qvJ5") is double wg ? wg : 0,
            ContractEnd = Flat(V("FullContract.EndDateShortText")),
            Knowledge = Num(V("TransferValueRange.ScoutingKnowledgeLevel.ActualValue")),
            KnowledgeText = Flat(V("TransferValueRange.ScoutingKnowledgeLevel.Text")),
            Grade = grade?.GetValueOrDefault("a2Lc") as string,
            RecommendationGrade = grade?.GetValueOrDefault("r5Fk") is double rank && rank >= 0
                && rank <= int.MaxValue && rank == Math.Truncate(rank) ? (int)rank : null,
            RecommendationRead = true,
            Scouted = V(R + "HasScoutedInfo") as bool?,
            ReportDate = Flat(V(R + "ScoutedReportBasicInfo.DateCreated")),
            ReportBy = Flat(V(R + "ScoutedReportBasicInfo.ReportProvider.Name")),
            TransferStatus = Flat(V("TransferStatusDetails.TransferStatusDescription.Text")),
            ClubRole = (V("FullContract.AgreedPlayingTime") as Dictionary<string, object>)?.GetValueOrDefault("qvJ6") as string,
            ClubRoleRank = (V("FullContract.AgreedPlayingTime") as Dictionary<string, object>)?.GetValueOrDefault("qvJ5") as double?,
            ClubReputation = V("Club.Reputation") as double?,
            ListedForLoan = IsListedForLoan(V("LoanStatusDetails")),
            Unemployed = V("IsUnemployed") as bool?,
            ContractClubRef = V("ContractClub") as string,
            Injured = V("IsInjured") as bool?,
            InjuryHistoryCount = V("InjuriesHistoryCount") is double injuries && injuries is >= 0 and <= int.MaxValue
                && injuries == Math.Truncate(injuries) ? (int)injuries : null,
            InjuryRecurrence = V("InjuryPronenessRecurringString") as string,
            InjuryMissed = V("InjuriesPercentageMissedString") as string,
            Personality = V("Personality") as string,
            Languages = ReadLanguages(V("LanguagesSpokenList")),
        };
        // the knowledge also sits inside the value record: '3q D' = {AcVl level, MaxV 5, text}
        if ((V("TransferValueRange") as Dictionary<string, object>)?.GetValueOrDefault("3q D") is Dictionary<string, object> kn)
        {
            c.KnowledgeText ??= kn.GetValueOrDefault("text") as string;
            c.Knowledge ??= kn.GetValueOrDefault("AcVl") as double?;
        }
        (c.CaLo, c.CaHi) = Stars(V(R + "ScoutedCurrentAbilityInfo.StarRange"));
        if (c.CaLo == null) (c.CaLo, c.CaHi) = Stars(V("CurrentAbilityStarRange"));
        (c.PaLo, c.PaHi) = Stars(V(R + "ScoutedPotentialAbilityInfo.StarRange"));
        if (c.PaLo == null) (c.PaLo, c.PaHi) = Stars(V("PotentialAbilityStarRange"));
        c.ValueHi = Money(c.ValueText, upper: true);
        c.Pros = Labels(V(R + "ScoutedProConsList.ProsList"));
        c.Cons = Labels(V(R + "ScoutedProConsList.ConsList"));
        c.AdaptationNotes = ReadAdaptation(V(R + "ScoutedProConsList.ProsList"), V(R + "ScoutedProConsList.ConsList"));
        // our offer for him: the rows of ActiveTransferOffersList (club: values), the biggest amount in them
        int no = r.GetValueOrDefault(P + ".ActiveTransferOffersList") is List<object> ol ? ol.Count : 0;
        for (int j = 0; j < Math.Min(no, 6); j++)
        {
            var v2 = new List<Game.Var>(vars) { new() { name = "djpq.vo", from = P + ".ActiveTransferOffersList", index = j } };
            var or = await Game.Probe(new[] { "djpq.vo", "djpq.vo.Club.Name" }, v2, 6);
            var row = string.Join("：", new[] { or.GetValueOrDefault("djpq.vo.Club.Name")?.ToString(), Flat(or.GetValueOrDefault("djpq.vo")) }.Where(x => !string.IsNullOrEmpty(x)));
            row = System.Text.RegularExpressions.Regex.Replace(row, @"GameDate {[^}]*}( / )?", "");
            c.Offers.Add(row);
            var fee = Money(row, upper: true);
            if (fee.HasValue && (!c.Fee.HasValue || fee > c.Fee)) c.Fee = fee;
        }
        return c;
    }

    internal static bool IsListedForLoan(object value)
        => value is Dictionary<string, object> status && status.GetValueOrDefault("O9ch") is 0d
            && status.GetValueOrDefault("zvLy") is Dictionary<string, object> label
            && label.GetValueOrDefault("hint") is string hint
            && (hint.EndsWith("期限付移籍リストに掲載されています。", StringComparison.Ordinal)
                || hint.EndsWith("期限付移籍のリストに掲載。", StringComparison.Ordinal));

    internal static string ContractRoute(Candidate candidate, DateTime? day)
    {
        if (candidate.Unemployed is true && string.IsNullOrEmpty(candidate.ContractClubRef)
            && string.IsNullOrEmpty(candidate.ClubRef))
            return "FMで無所属を確認。フリー契約の可否は要確認";
        return PreContractEnd(candidate, day) != null ? "契約満了まで6か月以内。事前契約の可否はFMで確認" : null;
    }

    internal static DateTime? PreContractEnd(Candidate candidate, DateTime? day)
        => candidate.Unemployed is false && Planner.Id(candidate.ContractClubRef) > 0
            ? PreContractEnd(candidate.ContractEnd, day) : null;

    internal static DateTime? PreContractEnd(string endText, DateTime? day)
        => day is DateTime today && today.Year < 9999
            && DateTime.TryParseExact(endText, "d/M/yyyy", CultureInfo.InvariantCulture, DateTimeStyles.None, out var end)
            && end >= today.Date && end <= today.Date.AddMonths(6) ? end : null;

    internal static string InjuryInformation(Candidate candidate)
    {
        var facts = new List<string>();
        if (candidate.Injured is true) facts.Add("現在故障中");
        if (candidate.InjuryHistoryCount is int count) facts.Add($"故障履歴{count}件");
        if (!string.IsNullOrWhiteSpace(candidate.InjuryRecurrence)) facts.Add(candidate.InjuryRecurrence);
        if (!string.IsNullOrWhiteSpace(candidate.InjuryMissed)) facts.Add(candidate.InjuryMissed);
        return facts.Count == 0 ? null : "FMの故障情報 " + string.Join("／", facts);
    }

    internal static List<string> ReadLanguages(object value)
        => value is List<object> rows && rows.OfType<string>().ToList() is { Count: > 0 } languages ? languages : null;

    internal static string PersonalityInformation(Candidate candidate)
    {
        string personality = candidate.Personality?.Trim();
        if (candidate.Scouted is not true || candidate.Knowledge is not (>= 4 and <= 5)
            || string.IsNullOrEmpty(personality) || personality is "-" or "—" or "?" or "？" or "不明" or "未確認"
            || string.Equals(personality, "Failed to get data", StringComparison.OrdinalIgnoreCase))
            return null;
        return "FMの性格 " + personality;
    }

    internal static List<string> ReadAdaptation(object pros, object cons)
    {
        static IEnumerable<string> Read(object value, string assessment)
        {
            if (value is not List<object> rows) yield break;
            foreach (var row in rows.OfType<Dictionary<string, object>>())
            {
                var label = row.GetValueOrDefault("lfFh") as string;
                var description = row.GetValueOrDefault("QSGC") as string;
                if (label is not ("言語" or "順応性" or "ホームシック") || string.IsNullOrWhiteSpace(description)) continue;
                yield return $"{assessment}・{label} {description.Trim()}";
            }
        }
        return Read(pros, "長所").Concat(Read(cons, "懸念")).Distinct().ToList();
    }

    internal static string AdaptationInformation(Candidate candidate)
        => candidate.Scouted is true && candidate.Knowledge is >= 4 and <= 5 && candidate.AdaptationNotes is { Count: > 0 }
            ? "スカウト所見 " + string.Join("／", candidate.AdaptationNotes) : null;

    static async Task<List<Candidate>> ReadIncoming()
    {
        const string TA = "human.Club.TransferActivity";
        var baseVars = new List<Game.Var> { new() { name = "djpq.vt", from = TA } };
        var top = await Game.Probe(new[] { "djpq.vt.TransferActivityPlayerListAll" }, baseVars, 8);
        int n = top.GetValueOrDefault("djpq.vt.TransferActivityPlayerListAll") is List<object> l ? l.Count : 0;
        var myClub = Ctx.CurrentClubName;
        var res = new List<Candidate>();
        for (int i = 0; i < Math.Min(n, 20); i++)
        {
            // In a window most of this list is bids for our own players. Their scout-report fields do not answer, so the
            // full read waits out its timeout for each: look at the club alone first and skip ours.
            var owner = await Game.Probe(new[] { "djpq.vown.Person.Club.Name" }, new List<Game.Var>(baseVars)
            {
                new() { name = "djpq.vown", from = "djpq.vt.TransferActivityPlayerListAll", index = i },
            }, 3);
            if (myClub != null && owner.GetValueOrDefault("djpq.vown.Person.Club.Name") as string == myClub) continue;
            var vars = new List<Game.Var>(baseVars)
            {
                new() { name = "djpq.ve", from = "djpq.vt.TransferActivityPlayerListAll", index = i },
                new() { name = "djpq.Team", from = "human.Club.MainTeam" },
                new() { name = "djpq.Player", from = "djpq.ve.Person" },
            };
            var c = await ReadPlayer(vars, "移籍活動", myClub);
            if (c?.Name != null) res.Add(c);
        }
        return res;
    }

    // ---------------------------------------------------------------- judging

    internal static Result Judge(Candidate c) => JudgeCore(c, false);
    internal static Result ForDevelopment(Candidate c) => JudgeCore(c, true);

    static Result JudgeCore(Candidate c, bool development)
    {
        var res = new Result();
        if (SigningFitness.ReportBlock(c) is string medical) return Done(res, Pass, medical);
        var group = Group(c.Position);
        if (group == "WB") group = "FB"; // wing backs are the same layer as full backs (spec 2.3)

        // 1. fog of war: no report, little knowledge, or an old report → we do not know him yet
        bool noReport = c.Scouted == false || (c.Scouted == null && c.CaLo == null);
        // 「十分な知識」以上 (by the text; the number only when there is no text)
        bool thin = !string.IsNullOrEmpty(c.KnowledgeText) ? !(c.KnowledgeText.Contains("十分") || c.KnowledgeText.Contains("豊富"))
            : c.Knowledge.HasValue && c.Knowledge.Value < MinKnowledge;
        int? age = DaysOld(c.ReportDate);
        if (noReport || thin)
            return Done(res, ScoutFirst, noReport ? "まだうちの誰もちゃんと見てない" : "情報が薄すぎて判断できない");
        if (age.HasValue && age.Value > ReportMaxDays)
            res.Notes.Add($"レポートが{age.Value}日前で古い");

        // 2. money: the fee against his value and the budget
        double? budget = Money(Ctx.TransferBudgetText, upper: false);
        var sd = SdJudgement.Current;
        if (c.Fee.HasValue && c.ValueHi.HasValue && c.ValueHi.Value > 0)
        {
            var ratio = c.Fee.Value / c.ValueHi.Value;
            // a DoF who spends big on young players lets a 23-or-under cost more before it is a concern
            double stretchLine = FeeOverValueStretch * ((c.Age ?? 99) <= 23 ? 1 + 0.3 * sd.YoungMoney : 1);
            if (ratio >= FeeOverValuePass) return Done(res, Pass, $"市場価値の上限の{ratio:0.#}倍を払う話になってる");
            if (ratio >= stretchLine) res.Notes.Add($"市場価値より{ratio:0.#}倍高い");
        }
        if (c.Fee.HasValue && budget.HasValue)
        {
            if (c.Fee.Value > budget.Value) return Done(res, Pass, "移籍予算に収まらない");
            if (c.Fee.Value > budget.Value * BudgetStretch && !sd.OnePlayerBudget) res.Notes.Add("移籍予算の大半を使う");
        }

        // 3. policy: the recruitment focuses for this position (age range)
        var focus = FocusFor(group);
        bool policyMiss = false;
        if (focus.Count > 0 && c.Age.HasValue && !focus.Any(f => c.Age >= f.min && c.Age <= f.max))
        {
            policyMiss = true;
            res.Notes.Add($"このポジションの採用方針（{string.Join("／", focus.Select(f => $"{f.min}〜{f.max}歳"))}）から外れる年齢");
        }

        // 4. squad: is he better than who we have there, and is there a need
        // a position whose regular is leaving with nobody to follow him (with no regular keeper, age
        // policy and the like are no reason): the DoF's own lines stop excluding; the board's hard lines, the fee and
        // the ability floor stay
        bool vacant = Departures.Urgent().Contains(group == "WB" ? "FB" : group);
        var (best, second, count) = SquadAt(c.Position);
        // the same need the daily offers use (three seasons of the planner), so a group is not "enough" here and
        // wanted there; the plugin's one-season copy only while the squad has not been evaluated for this day
        bool need = (SquadEval.Fresh
            ? SquadEval.Needs.Any(required => SquadEval.NeedMatchesPosition(required, c.Position))
            : PlannerNeed(group)) || count < 2;
        // the DoF's own reading of the scouts' ranges (his judging ability / potential)
        double ca = SdJudgement.Estimate(c.CaLo, c.CaHi, sd.AbilityTrust) ?? 0, pa = SdJudgement.Estimate(c.PaLo, c.PaHi, sd.PotentialTrust) ?? ca;
        bool coverSigning = SquadEval.SigningForDepth(c.Position);
        // where regulars play in every place nobody is signed for being above the first choice
        bool held = SquadEval.RegularsHold(c.Position);
        bool upgrade = !held && IsStrictUpgrade(ca, best);
        // nobody who stays plays as a regular here: only one who would start, ☆3 or more and not below who stays. Level with
        // the best who stays is enough: he is a backup by his playing time
        // (Solanke, a backup, at ☆3 shut out every ☆3 forward)
        bool starterGap = SquadEval.StarterWanted(c.Position);
        if (starterGap)
        {
            upgrade = MeetsStarterFloor(c) && ca >= (best ?? 0); // he would be the regular there
            // one who grows into the place is let in as well, without the promise of it
            if (!upgrade && !GrowingProspect(c))
                return Done(res, Pass, MeetsStarterFloor(c) ? "先発レギュラー以上の補強で、残る選手に届かない" : "先発補強に必要な現能力の下限★3を確認できない");
        }
        bool clearUpgrade = !held && (best.HasValue ? ca >= best.Value + sd.UpgradeMargin : ca > 0);
        // A capable reserve adds depth even when the current second choice is stronger.
        // Coach ratings use two points per star.
        bool depth = coverSigning ? ca > 0 && (!best.HasValue || ca >= best.Value - 2 || second.HasValue && ca >= second.Value
                // a cheap one fills the squad when he is near our weakest first choice
                || ShortContract(c) && CanCover(c))
            : second.HasValue ? ca >= second.Value : true;
        // ☆4 potential or more counts in his favour even at ☆2 now
        bool highPotential = HighPotential(c);
        bool grows = development || highPotential || pa > (best ?? 0) && (c.Age ?? 99) <= 23;
        if (c.CaHi.HasValue && c.CaLo.HasValue && c.CaHi - c.CaLo >= 4 && !sd.ReadsData) res.Notes.Add("能力の見立てに幅がある");

        // the DoF's tendencies: the age he signs first-team players up to, and whether an older player can be sold on
        double years = c.Age ?? 0;
        bool overAge = sd.PreferredMaxAge is int maxAge && years > maxAge && !(need && Leader(c, sd));
        // resale counts as much as the DoF or the board wants it, whichever is more
        var board = BoardPolicy.Current;
        double resale = Math.Max(sd.ResaleWeight, board.ResaleWeight);
        string resaleWho = board.ResaleWeight > sd.ResaleWeight ? "役員会" : "SD";
        bool noResale = resale >= 0.5 && years >= 29;
        if (overAge && need) res.Notes.Add($"SDの方針（{sd.AgeTendency}）より年上");
        if (noResale && need) res.Notes.Add($"再販価値がない（{resaleWho}は売却益を重視）");
        // the board's vision: a hard line on age comes before anything the DoF thinks
        bool boardTooOld = board.MaxSigningAge is int boardAge && years > boardAge;
        if (boardTooOld && !board.MaxSigningAgeHard) res.Notes.Add($"役員会の目標（{board.MaxSigningAgeText}）に反する年齢");
        if (boardTooOld && board.MaxSigningAgeHard)
            return Done(res, Pass, $"役員会の方針（{board.MaxSigningAgeText}）に反する年齢");

        // 5. Registration: the player's homegrown label alone does not establish a place in a particular competition.
        if (BoardPolicy.CandidateRegistrationNote is string registration) res.Notes.Add(registration);

        // 6. playing time, as a real DoF weighs it: the place we can give him against the place he
        // has now (FullContract.AgreedPlayingTime: 24 スター 23 重要 22 先発 21 正GK 20 バックアッパー 13 当落線上
        // 11 バックアップ 10 有望). An established regular does not come to sit on our bench, and if he did, he would
        // lose his level and his value.
        res.Role = coverSigning ? (ClearFirstChoice(c) ? "一番手候補" : group == "GK" ? "控え" : "ローテーション")
            : upgrade ? "一番手" : grows && years <= 21 ? "育成" : depth ? "ローテーション" : "控え";
        bool regularThere = PlayingTimeRoles.IsRegular(c.ClubRoleRank), keyThere = PlayingTimeRoles.IsImportant(c.ClubRoleRank);
        bool biggerClub = c.ClubReputation is double theirs && OwnReputation is double ours && theirs > ours * 1.15;
        string there = c.ClubRole is string r && r != "-" ? $"今の所属で{r}" : null;
        // The separate development list checks potential and growth. Never lower the senior floor.
        if (!development && (vacant || SeniorOpening(group) || need) && DepthBlock(c) is string insufficient)
            return Done(res, Pass, insufficient);
        if (!vacant && !coverSigning && res.Role == "控え" && regularThere && years >= 24)
            return Done(res, Pass, $"{there}。うちでは控えで、来ないか出場機会を失って停滞する");
        if (!vacant && !coverSigning && res.Role == "ローテーション" && keyThere && years >= 24)
            return Done(res, Pass, $"{there}。うちではローテーションで立場が下がる");
        if (!coverSigning && res.Role != "一番手" && regularThere && biggerClub)
            res.Notes.Add($"{there}（格上のクラブ）。一番手でなければ移籍の動機が薄い");
        if (res.Role == "育成" && regularThere)
            res.Notes.Add($"{there}。育成の立場では出場機会を求められる（貸出も含めて検討）");

        // 7. resale: what he is worth when we sell him again, as much as the DoF or the board care for it.
        // A veteran of good character comes as a squad player on a short contract instead, while a place is left
        // (性格だけで、2‐3人)
        bool veteranFit = need && !upgrade && SquadEval.VeteranAge((int)years) && PersonalityInformation(c) != null
            && CharacterFit.VeteranCharacter(c.Personality) && SquadEval.VeteranPlaceOpen;
        if (veteranFit && resale >= 0.5) res.Notes.Add($"ベテランのスカッドプレイヤー（性格「{c.Personality.Trim()}」）、短期契約");
        if (!vacant && !need && resale >= 0.5 && years >= sd.ResaleAge && !upgrade && !veteranFit)
            return Done(res, Pass, $"再販価値がなく（{years:0}歳）、一番手を超える上積みでもない（{resaleWho}は売却益を重視）");
        if (ContractYearsLeft(c) is double left && left <= 1)
            res.Notes.Add($"今の契約が残り{left:0.#}年（安く獲れる見込み）");

        string verdict, reason;
        if (!upgrade && !depth && !grows) { verdict = Pass; reason = "今いる選手より下で、伸びしろも足りない"; }
        else if (!vacant && !need && policyMiss && !upgrade) { verdict = Pass; reason = "方針の年齢から外れるし、決定的な上積みでもない"; }
        else if (!need && !upgrade && !grows) { verdict = Pass; reason = "そこは足りてる、取る理由が薄い"; }
        // His tendencies and the recruitment policy order the candidates of a position in need (Score), they refuse nobody there.
        // a group without need: only a clear upgrade, inside the DoF's age line, with a resale value if he cares for it
        else if (!need && overAge) { verdict = Pass; reason = $"需要のない群で、SDの方針（{sd.AgeTendency}）より年上"; }
        else if (!need && noResale) { verdict = Pass; reason = $"需要のない群で、再販価値もない（{resaleWho}は売却益を重視）"; }
        else if (!need && !clearUpgrade && !grows) { verdict = Pass; reason = "需要のない群で、決定的な上積みではない"; }
        else
        {
            reason = coverSigning ? (ClearFirstChoice(c) ? UpgradeReason : grows ? DepthPotentialReason : DepthSigningReason)
                : starterGap && upgrade ? StarterGapReason : upgrade ? "今の一番手より上" : grows ? (pa > (best ?? 0) && (c.Age ?? 99) <= 23 ? "若くて、一番手を超えられる" : HighPotentialReason) : need ? "層が薄いところを埋められる" : "控えとして計算できる";
            verdict = res.Notes.Any(note => !note.StartsWith("今の契約が残り")) ? Stretch : Sign;
            if (policyMiss) verdict = Stretch;
        }
        if (verdict != Pass && (development || !need && !upgrade) && grows && sd.YouthPatience <= 0 && CharacterFit.StallsGrowth(c))
        {
            verdict = Pass;
            reason = $"性格（{c.Personality}）で伸びを期待しにくい";
        }
        if (development && verdict is Sign or Stretch)
        {
            res.Role = "育成";
            reason = "青田買い・将来の主力候補";
        }
        return Done(res, verdict, reason);
    }

    // Short-term cover must also be match-ready.
    static bool CanCover(Candidate c)
    {
        var group = Group(c.Position);
        if (group == "WB") group = "FB";
        if (group == null || MatchBlock(c) != null || c.Injured == true) return false;
        if (BoardPolicy.Current is { MaxSigningAgeHard: true, MaxSigningAge: int boardAge } && c.Age > boardAge) return false;
        return true;
    }

    // FM's scale starts at 10 and advances one point per half star.

    // ☆4 potential on the coaches' scale (★ = (value − 10) / 2), above what he is now: room to grow, whatever he is today
    internal const double HighPotentialLine = 18;
    internal const string HighPotentialReason = "潜在能力が☆4以上";
    internal static bool MeetsStarterFloor(Candidate c)
        => CoverAbility(c) is >= SquadEval.StarterFloor and <= 20;

    // Priority is independent of growth: an established player can already be at his ceiling.
    internal static bool PotentialPriority(Candidate c, SdJudgement.Lens sd)
        => c?.Scouted != false && c?.PaLo is >= 1 and <= 20
            && (c.PaHi == null || c.PaHi >= c.PaLo && c.PaHi <= 20)
            && SdJudgement.Estimate(c.PaLo, c.PaHi, sd.PotentialTrust) is >= HighPotentialLine and <= 20;
    internal static bool HighPotential(Candidate c)
    {
        var sd = SdJudgement.Current;
        double? ca = SdJudgement.Estimate(c?.CaLo, c?.CaHi, sd.AbilityTrust), pa = SdJudgement.Estimate(c?.PaLo, c?.PaHi, sd.PotentialTrust);
        return pa is double p && p >= HighPotentialLine && p > (ca ?? 0);
    }
    internal static double? CoverAbility(Candidate candidate) => candidate?.Scouted == true ? candidate.CaLo : null;

    // a player his club has no real use for:
    // listed for loan or transfer (a veteran too), or under a backup in the playing time agreed with him
    internal static bool Surplus(Candidate c) => c.ListedForLoan || TransferListed(c) || c.ClubRoleRank is > 0 and < 20;

    // the status FM shows for a transfer-listed player: 「可」 or 「リ掲（希）」 (at his own request), checked
    internal static bool TransferListed(Candidate c)
        => c.TransferStatus is string status && (status == "可" || status.StartsWith("リ掲") || status.Contains("移籍リスト"));

    // without a club, or with a year at most left on his contract: he costs little or nothing
    internal static bool ShortContract(Candidate c) => c.Unemployed == true || ContractYearsLeft(c) is <= 1;

    // A player's existing role does not tell us what playing time he will accept.
    internal static double StarterLine(string position)
    {
        var (group, slots, _, levels) = SquadAtPosition(position);
        int places = slots > 0 ? slots : (group is "W" or "FB") && SquadEval.PositionSides(position).Length == 1
            ? 1 : SquadEval.StartersIn(group);
        return levels.Count == 0 ? SquadEval.StarterFloor : levels[Math.Min(places, levels.Count) - 1];
    }

    // Matchday squad benchmark, independent of potential or transfer budget.
    internal static double MatchFloor(double starter, double squadLine)
        => Math.Max(squadLine, starter - 1);

    static double MatchdayLine()
    {
        if (!SquadEval.Fresh) return SquadEval.StarterFloor;
        var levels = SquadEval.Last.Where(p => p.Id > 0 && p.Level is > 0 and <= 20 && !p.RegistrationExit
            && !SquadRights.Away(p)).DistinctBy(p => p.Id)
            .Select(p => p.Level).OrderByDescending(x => x).Take(14).ToList();
        // Keep departing players in the benchmark while they are still here.
        double minimum = SquadRights.Current.Large ? SquadEval.StarterFloor : 15;
        return levels.Count == 14 ? Math.Max(minimum, levels[^1]) : SquadEval.StarterFloor;
    }

    internal const string UpgradeReason = "今の一番手より上（現在能力の下限で比較）";
    internal static bool ClearFirstChoice(Candidate c) => CoverAbility(c) is double level && level <= 20
        && level >= SquadEval.StarterFloor && SquadAt(c.Position).best is double best && level > best
        && !SquadEval.RegularsHold(c.Position);

    internal static int RecruitmentRank(Candidate c)
    {
        if (!SquadEval.Fresh || c?.Position == null || DepthBlock(c) != null) return 0;
        if (ClearFirstChoice(c)) return 2;
        if (!PreferReady(c) && !(WindowPlan.Ample && SquadEval.SigningForDepth(c.Position) && GrowingProspect(c))
            && !(SquadEval.StarterWanted(c.Position) && (StarterQuality(c) || GrowingProspect(c)))) return 0;
        return ReadyRank(c, SdJudgement.Current);
    }

    // Only starter-quality alternatives may share the top tier. Existing score and agent terms break ties.
    internal static int ReadyRank(Candidate c, SdJudgement.Lens sd)
        => PriorityPoints(c, sd) > 0 ? 2 : 1;

    internal static double PriorityPoints(Candidate c, SdJudgement.Lens sd)
        => SigningPreference(c, sd) + AgePreference(c, sd) + (PotentialPriority(c, sd) ? 1 : 0);

    // The age he signs players up to, as points of its own: growth looks at the room left, this at the age alone.
    // Both lines held: the stronger one only. FM's "under 24" leaves the 24-year-old out. A tendency held strongly also
    // takes points off a player who fits neither line. The age he avoids stays with SigningPreference.
    internal static double AgePreference(Candidate c, SdJudgement.Lens sd)
    {
        if (c.Age is not > 0) return 0;
        double fits = Math.Max(c.Age < 24 ? sd.Under24Priority : 0, c.Age < 22 ? sd.Under22Priority : 0);
        return fits > 0 ? fits : Leader(c, sd) ? 0 : sd.OverAgePenalty;
    }

    // Keep at most one preference in each direction so overlapping tendencies
    // neither stack repeatedly nor erase a penalty just because another trait is unset.
    internal static double SigningPreference(Candidate c, SdJudgement.Lens sd)
    {
        bool growing = c.Age is > 0 and <= 23 && c.PaLo > c.CaLo && c.PaLo <= 20;
        bool bargain = TransferListed(c) || ShortContract(c);
        double value = bargain ? sd.BargainPriority : 0;
        // what is not known about a player is not held against him
        bool grown = c.Age is > 23 || c.Age is > 0 && c.PaLo.HasValue && c.CaLo.HasValue && !growing;
        double missed = Math.Min(grown ? SdJudgement.Miss(sd.GrowthPriority) : 0,
            !bargain && ContractYearsLeft(c).HasValue ? SdJudgement.Miss(sd.BargainPriority) : 0);
        double age = Math.Min(c.Age is > 0 and <= 22 ? sd.Under22Penalty : 0,
            c.Age is > 0 and <= 24 ? sd.Under24Penalty : 0);
        double bonus = Math.Max(growing ? sd.GrowthPriority : 0, value);
        double penalty = Math.Min(Math.Min(age, value), Math.Min(growing ? sd.GrowthPenalty : 0, missed));
        return Math.Round(bonus + penalty, 2);
    }

    // A veteran of good character for a DoF who wants experienced leaders, while one of the veterans' places is open.
    internal static bool Leader(Candidate c, SdJudgement.Lens sd)
        => sd.Leaders > 0 && VeteranLeader(c);

    static bool VeteranLeader(Candidate c)
        => SquadEval.VeteranAge((int)(c.Age ?? 0)) && PersonalityInformation(c) != null
            && CharacterFit.VeteranCharacter(c.Personality) && SquadEval.VeteranPlaceOpen;

    // how many positions FM's position text names: 「DF (RL)」 2, 「DM, MF (C)」 2; DF/WB on one side is the same place
    internal static int PositionCount(string position)
        => (position ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries).Sum(part =>
        {
            var sides = Regex.Match(part, @"\(([RLC]+)\)").Groups[1].Length;
            int roles = part.Split('(')[0].Split('/').Select(role => role.Trim() is "WB" ? "DF" : role.Trim()).Distinct().Count();
            return roles * Math.Max(1, sides);
        });

    // What the DoF's signing tendencies speak for in a candidate. One star at most in all, so ability stays first.
    internal static List<(double Points, string Text)> TendencyFactors(Candidate c, SdJudgement.Lens sd)
    {
        var factors = new List<(double, string)>();
        // fits null: not known, nothing either way
        void Add(double points, bool? fits, string text, string other)
        {
            double value = fits == true ? points : fits == false ? SdJudgement.Miss(points) : 0;
            if (value != 0) factors.Add((value, fits == true ? text : other));
        }
        Add(sd.Domestic, c.ClubNation == null || OwnNation == null ? null : c.ClubNation == OwnNation, "国内クラブの選手", "国外クラブの選手");
        Add(sd.LowerLeague, Scouting.LeagueKnown(c.ClubNation, c.ClubDivision) ? Scouting.LowerLeague(c.ClubNation, c.ClubDivision) : null,
            "下位リーグの選手", "1部リーグの選手");
        Add(sd.BigNames, c.WorldReputation is double fame && FameLine is double line ? fame >= line : null, "知名度の高い選手", "知名度の高くない選手");
        Add(sd.Versatile, PositionCount(c.Position) is > 0 and int places ? places >= 2 : null, "複数の位置をこなす選手", "位置が1つの選手");
        // nearly everyone is no such leader: nothing is taken off for it
        Add(sd.Leaders, VeteranLeader(c) ? true : null, "経験豊富なリーダー", null);
        return factors;
    }

    const double TendencyMost = 2;
    internal static double TendencyPoints(Candidate c, SdJudgement.Lens sd)
        => Math.Round(Math.Clamp(TendencyFactors(c, sd).Sum(factor => factor.Points), -TendencyMost, TendencyMost), 2);

    // our country as FM names it, and the reputation from which a candidate counts as a big name: the top quarter of the
    // players read. Null = not read, or the readings do not tell the players apart.
    internal static string OwnNation;
    internal static double? FameLine;
    internal static double? TopQuarter(IEnumerable<double> values)
    {
        var sorted = values.Where(value => value > 0 && double.IsFinite(value)).OrderBy(value => value).ToList();
        return sorted.Count >= 12 && sorted[sorted.Count * 3 / 4] is double line && line > sorted[0] ? line : null;
    }

    internal static bool SeniorOpening(string group)
    {
        group = Transfers.NormalizeOfferGroup(group);
        return group != null && (SquadEval.ActiveNeeds.Any(n => Transfers.NormalizeOfferGroup(n.Group) == group)
            || Departures.FirstTeam().Any(row => Transfers.NormalizeOfferGroup(row.Player.Group) == group));
    }

    internal static double RequiredLevel(string position)
    {
        double floor = MatchFloor(StarterLine(position), MatchdayLine());
        return SquadEval.StarterWanted(position) ? Math.Max(SquadEval.StarterFloor, floor) : floor;
    }

    internal static bool MatchReady(string position, double level)
        => level is > 0 and <= 20 && level >= RequiredLevel(position);

    internal static string DepthReason(Candidate c, string demand)
        => ClearFirstChoice(c) && PlayingTimeRoles.AgentDemand(demand).Starter
            && SquadContinuity.PromiseHold(Transfers.OfferGroup(c.Position), "先発レギュラー") == null
            ? UpgradeReason : DepthSigningReason;

    // A player of ☆4 potential may be signed from ☆2.5 on, at every position: he grows into the place. A loan, a free
    // stopgap and the replacement of one who is sold must be ready now (MatchBlock).
    internal const double ProspectFloor = 15;
    internal static bool GrowingProspect(Candidate c)
        => c?.Scouted == true && CoverAbility(c) is >= ProspectFloor and <= 20
            && PotentialPriority(c, SdJudgement.Current);

    // the same line for a player of the club, as its coaches rate him
    internal static bool GrowingProspect(SquadEval.Player player)
        => player.Level is >= ProspectFloor and <= 20 && player.Potential is >= HighPotentialLine and <= 20;

    internal static string DepthBlock(Candidate c)
        => MatchBlock(c) is string insufficient && !GrowingProspect(c) ? insufficient : null;

    internal static string MatchBlock(Candidate c)
    {
        double floor = RequiredLevel(c.Position);
        if (CoverAbility(c) is not double level || !double.IsFinite(level) || level > 20)
            return "現在能力の下限を確認できない";
        return level < floor ? $"今季の試合で必要な現在能力★{(floor-10)/2:0.##}に届かない（下限★{(level-10)/2:0.##}）" : null;
    }

    internal static bool StarterQuality(Candidate c) => CoverAbility(c) is double level && level <= 20
        && level >= Math.Max(SquadEval.StarterFloor, StarterLine(c.Position));
    internal static bool PreferReady(Candidate c) => WindowPlan.Ample && SquadEval.SigningForDepth(c.Position) && StarterQuality(c);

    internal static bool LoanCover(Candidate c) => c.Unemployed != true && Surplus(c) && CanCover(c);

    internal static bool FreeCover(Candidate c) => c.Unemployed == true && CanCover(c);

    // the order among loan candidates: ability as the DoF reads it, language and character, a club that has listed him
    internal static double LoanRank(Candidate c)
        => (SdJudgement.Estimate(c.CaLo, c.CaHi, SdJudgement.Current.AbilityTrust) ?? 0) + CharacterFit.Points(c)
            + (c.ListedForLoan ? 1 : 0) + PriorityPoints(c, SdJudgement.Current) + TendencyPoints(c, SdJudgement.Current);

    internal const string DepthSigningReason = "先発と競える選手も含めて層を厚くする";
    internal const string DepthPotentialReason = "今季も起用でき、将来の一番手を狙える";

    static Result Done(Result r, string v, string why) { r.Verdict = v; r.Reason = why; return r; }

    // our club's reputation (human.Club.Reputation), read with the candidates
    internal static double? OwnReputation;

    // years left on his contract at his club ("30/6/2031"), from today
    internal static double? ContractYearsLeft(Candidate c)
    {
        if (Ctx.CurrentGameDay is not DateTime today || c.ContractEnd is not string end
            || !DateTime.TryParseExact(end, "d/M/yyyy", CultureInfo.InvariantCulture, DateTimeStyles.None, out var until)) return null;
        return Math.Max(0, (until - today).TotalDays / 365.25);
    }

    // How well a candidate suits us, to rank the scouted players of one position group (the game's own
    // recommendation grade is not used). Star scale as the game gives it (10..20, 2 = one star):
    // the scouts' current level, plus growth (potential above it) for the young, minus age past 29,
    // minus a little for every concern (old report, price over value, budget, age policy, registration).
    // 8 the total cost of owning him (総保有コスト), in the display currency:
    // fee (the fair price limit) + the weekly wage we expect to pay (his wage now × WageRaise) × 52 × the contract years
    // we would give (under 28: 4, under 31: 3, older: 2). The wage he asks is only known in the contract talks.
    // the rise on his previous contract, from the DoF's negotiating (was a fixed 1.3)
    internal static double WageRaise => WageStructure.MoveRaise;
    // the board's contract objectives decide (BoardPolicy); without them: under 28 four years, under 31 three, older two
    internal static int ContractYears(double? age) => BoardPolicy.ContractYears(age);
    internal static double ExpectedWageGbp(Candidate c) => c.WageGbp * WageRaise;
    internal static double Tco(Candidate c, double fee)
        => fee + ExpectedWageGbp(c) / TransferCurrency.DisplayRate * 52 * ContractYears(c.Age);

    // The DoF's call on a player the focuses (or our knowledge) turned up but we do not know well enough yet:
    // is he worth more scouting? (focus / knowledge → the DoF decides → scout). Judged on the
    // optimistic end of the scouts' ranges, since the fog is still there; the game's grade only breaks ties.
    internal static (bool go, string why) ScoutWorth(Candidate c, double grade)
    {
        var group = Group(c.Position);
        if (group == "WB") group = "FB";
        if (group == null) return (false, "ポジションが分からない");
        var (best, second, count) = SquadAt(c.Position);
        bool need = SquadEval.Needs.Any(need => SquadEval.NeedMatchesPosition(need, c.Position)) || count < 2;
        double? caTop = c.CaHi ?? c.CaLo, paTop = c.PaHi ?? c.PaLo ?? caTop;
        if (caTop == null)
            return grade >= 7 ? (true, "能力はまだ不明だが推薦が高い") : (false, "能力が不明で推薦も高くない");
        bool upgrade = IsStrictUpgrade(caTop.Value, best);
        if (SquadEval.StarterWanted(c.Position) && (caTop < SquadEval.StarterFloor || caTop < (best ?? 0)))
            return (false, "先発レギュラー以上の補強で、見込みでも先発の水準・残る選手に届かない");
        bool depth = caTop >= (second ?? 0);
        bool grows = (c.Age ?? 99) <= 23 && paTop > (best ?? 0) || paTop >= HighPotentialLine && paTop > caTop;
        if (!depth && !grows) return (false, "見込みでも今の2番手に届かない");
        if (!need && !upgrade && !grows) return (false, "需要のない群で、一番手を超える見込みもない");
        var sd = SdJudgement.Current;
        if (!need && sd.PreferredMaxAge is int maxAge && (c.Age ?? 0) > maxAge)
            return (false, $"需要のない群で、SDの方針（{sd.AgeTendency}）より年上");
        if (BoardPolicy.Current is { MaxSigningAgeHard: true, MaxSigningAge: int boardAge } board && (c.Age ?? 0) > boardAge)
            return (false, $"役員会の方針（{board.MaxSigningAgeText}）に反する年齢");
        var focus = FocusFor(group);
        if (focus.Count > 0 && c.Age.HasValue && !focus.Any(f => c.Age >= f.min && c.Age <= f.max) && !upgrade)
            return (false, "採用方針の年齢から外れ、決定的な上積みでもない");
        double? low = Money(c.ValueText, upper: false), budget = Money(Ctx.TransferBudgetText, upper: false);
        if (low.HasValue && budget.HasValue && low.Value > budget.Value) return (false, "評価額の下限でも移籍予算を超える");
        return (true, upgrade ? "一番手を超える見込み" : grows ? "伸びしろで一番手を超える見込み" : "需要のある群を埋められる見込み");
    }

    internal static double Score(Candidate c, Result r)
    {
        var sd = SdJudgement.Current;
        double ca = SdJudgement.Estimate(c.CaLo, c.CaHi, sd.AbilityTrust) ?? 0, pa = SdJudgement.Estimate(c.PaLo, c.PaHi, sd.PotentialTrust) ?? ca;
        double age = c.Age ?? 27;
        // growth counts more for a DoF who signs young players to sell them on; age counts from his own age line
        var board = BoardPolicy.Current;
        double resale = Math.Max(sd.ResaleWeight, board.ResaleWeight);
        double growth = Math.Max(0, pa - ca) * (age <= 21 ? 0.6 : age <= 23 ? 0.4 : age <= 25 ? 0.2 : 0) * (sd.PotentialTrust / 0.5) * (1 + 0.5 * resale);
        double old = sd.PreferredMaxAge is int maxAge
            ? (Leader(c, sd) ? 0 : Math.Min(TendencyMost, Math.Max(0, age - maxAge) * (0.2 + 0.3 * sd.AgeStrictness))) + Math.Max(0, age - 29) * 0.4 * resale
            : Math.Max(0, age - 29) * 0.4;
        // the board's wish for young signings (重要度 / 10) and its soft age line
        if (board.PreferredSigningAge is int young && age <= young) growth += 0.5 * board.PreferredSigningWeight;
        double cost = c.Fee.HasValue && c.ValueHi > 0 ? Math.Max(0, c.Fee.Value / c.ValueHi.Value - 1) : 0;
        // resale: a young player with years left to grow is worth more when sold on; a short contract makes him cheap now
        double resaleValue = age <= 23 && pa > ca ? 0.3 * resale * Math.Min(2, pa - ca) : 0;
        double cheap = ContractYearsLeft(c) is double left && left <= 1 ? 0.3 : 0;
        // the notes about a contract end are an advantage, not a concern
        int concerns = r.Notes.Count(note => !note.StartsWith("今の契約が残り"));
        return Math.Round(ca + growth + resaleValue + cheap - old - cost - 0.5 * concerns + CharacterFit.Points(c)
            + SquadRights.ReturnBonus(c.Homegrown) + PriorityPoints(c, sd) + TendencyPoints(c, sd), 2);
    }

    // What a cover candidate asks against the middle of what the others ask for the same place (1 = the middle one).
    // Nothing is added for a cheap one: his ability has not changed.
    static readonly (double Ratio, double Points)[] WageSteps = { (1, 0), (1.2, -0.5), (1.5, -1), (1.8, -1.5), (2, -2) };

    internal static double WagePoints(double ratio)
    {
        if (!double.IsFinite(ratio) || ratio <= 1) return 0;
        double points = WageSteps[^1].Points;
        for (int i = 1; i < WageSteps.Length; i++)
        {
            var (from, to) = (WageSteps[i - 1], WageSteps[i]);
            if (ratio > to.Ratio) continue;
            points = from.Points + (to.Points - from.Points) * (ratio - from.Ratio) / (to.Ratio - from.Ratio);
            break;
        }
        return Math.Round(points, 2, MidpointRounding.AwayFromZero);
    }

    static object Row(Candidate c, Result r) => new Dictionary<string, object>
    {
        ["選手"] = c.Name,
        ["所属"] = c.Club,
        ["年齢"] = c.Age,
        ["ポジション"] = c.Position,
        ["判定"] = r.Verdict,
        ["理由"] = r.Reason,
        ["気になる点"] = r.Notes.Count > 0 ? r.Notes : null,
        ["スカウト評価"] = c.Grade,
        ["レポート"] = c.ReportDate == null ? null : $"{c.ReportDate} {c.ReportBy}",
        ["知識"] = c.KnowledgeText,
        ["長所"] = c.Pros.Count > 0 ? c.Pros.Take(3).ToList() : null,
        ["短所"] = c.Cons.Count > 0 ? c.Cons.Take(3).ToList() : null,
        ["オファー"] = c.Offers.Count > 0 ? c.Offers : null,
        ["市場価値"] = c.ValueText,
        ["期限付移籍リスト"] = c.ListedForLoan ? "スカウト情報取得時に掲載を確認" : null,
        ["契約の確認"] = ContractRoute(c, Ctx.CurrentGameDay),
        ["故障情報"] = InjuryInformation(c),
        ["性格"] = PersonalityInformation(c),
        ["順応・言語"] = AdaptationInformation(c),
        ["出どころ"] = c.Source,
    };

    // ---------------------------------------------------------------- club context

    static List<(double min, double max)> FocusFor(string group)
    {
        var res = new List<(double, double)>();
        if (group == null) return res;
        foreach (var f in Ctx.FocusesRaw ?? new())
        {
            if (f.GetValueOrDefault("IsFocusComplete") is bool done && done) continue;
            var filters = f.GetValueOrDefault("RecruitmentFocusFiltersList") is List<object> l ? string.Join(" ", l) : f.GetValueOrDefault("RecruitmentFocusFiltersList")?.ToString() ?? "";
            if (!JpNames(group).Any(filters.Contains)) continue;
            if (f.GetValueOrDefault("MinAge") is double mn && f.GetValueOrDefault("MaxAge") is double mx && mx > 0) res.Add((mn, mx));
        }
        return res;
    }

    internal static bool IsStrictUpgrade(double candidate, double? best) => candidate > (best ?? 0);

    // signed to start: above the first choice, or the starter of a position where nobody who stays is a regular
    internal const string StarterGapReason = "先発レギュラーがいない位置の先発候補";
    internal static bool AsStarter(string reason)
        => reason?.StartsWith("今の一番手より上", StringComparison.Ordinal) == true || reason == StarterGapReason;

    internal static bool ImprovesCurrentStarter(Candidate candidate)
        => IsStrictUpgrade(SdJudgement.Estimate(candidate.CaLo, candidate.CaHi, SdJudgement.Current.AbilityTrust) ?? 0,
            SquadAt(candidate.Position).best) && !SquadEval.RegularsHold(candidate.Position);

    static (double? best, double? second, int count) SquadAt(string position)
    {
        var vals = SquadAtPosition(position).Levels;
        return (vals.Count > 0 ? vals[0] : null, vals.Count > 1 ? vals[1] : null, vals.Count);
    }

    internal static bool PositionSurplus(string position)
    {
        var (group, slots, count, _) = SquadAtPosition(position);
        int places = slots > 0 ? slots : (group is "W" or "FB") && SquadEval.PositionSides(position).Length == 1
            ? 1 : SquadEval.StartersIn(group);
        return count > (group == "GK" ? SquadEval.MinimumGoalkeepers : places * 2);
    }

    // Compare the current planner's options and natural occupants of the position once per player.
    static (string Group, int Slots, int Count, List<double> Levels) SquadAtPosition(string position)
    {
        var group = Transfers.OfferGroup(position);
        var sides = SquadEval.PositionSides(position);
        var slots = SquadEval.Fresh ? Planner.Slots.Where(slot => slot.Season == 0
            && Transfers.NormalizeOfferGroup(slot.Group) == group && SquadEval.MatchesSide(slot.Position, position)).ToList()
            : new List<Planner.Slot>();
        var planned = slots.SelectMany(slot => slot.Players).ToHashSet();
        var squad = SquadEval.Fresh ? SquadEval.Last : new List<SquadEval.Player>();
        var byName = squad.Where(player => player.Name != null).ToLookup(player => player.Name);
        var planNames = planned.Where(id => !Departures.Gone(id) && !LoanReview.StillOnLoan(id))
            .Select(id => Planner.Names.GetValueOrDefault(id)).OfType<string>().ToHashSet();
        var players = new Dictionary<string, double?>(StringComparer.Ordinal);
        // started at another place this season: not one of this position's (Tel, the left winger, was the forwards' bar)
        var elsewhere = SquadEval.Fresh && group != null ? SquadEval.StartersElsewhere(group) : new HashSet<long>();
        // a starter wanted: the bar is who stays, not who is listed or sold on
        bool starterWanted = SquadEval.StarterWanted(position);
        foreach (var row in Ctx.SquadRaw ?? new())
        {
            if (row.GetValueOrDefault("Name") is not string name || Departures.GoneByName(name)
                || byName[name].Any(player => LoanReview.StillOnLoan(player.Id) || elsewhere.Contains(player.Id)
                    || starterWanted && SquadEval.OnHisWayOut(player))) continue;
            string own = row.GetValueOrDefault("BestPositionShortString") as string;
            bool natural = !(SquadEval.Fresh && SquadEval.PlannerFilled) && Transfers.OfferGroup(own) == group && (!(group is "W" or "FB")
                || sides.Length == 0 || SquadEval.PositionSides(own).Any(sides.Contains));
            if (!natural && !planNames.Contains(name) && !byName[name].Any(player => planned.Contains(player.Id))) continue;
            players.TryAdd(name, Ctx.AbilityMidpoint(row.GetValueOrDefault("CoachCurrentAbilityStarRange")));
        }
        if (YouthEval.Fresh)
            foreach (var youth in YouthEval.Last.Where(row => row.Name != null && planned.Contains(row.Id)
                         && !Departures.Gone(row.Id) && !LoanReview.StillOnLoan(row.Id)))
                players.TryAdd(youth.Name, youth.Level > 0 ? youth.Level : null);
        return (group, slots.Count, players.Count, players.Values.OfType<double>().Where(level => level > 0)
            .OrderByDescending(level => level).ToList());
    }

    static bool PlannerNeed(string group)
    {
        if (group == null) return false;
        foreach (var season in Ctx.PlannerRaw ?? new())
        {
            if (season.GetValueOrDefault("ポジション別") is not List<object> rows) continue;
            foreach (var row in rows.OfType<Dictionary<string, object>>())
            {
                var pos = row.GetValueOrDefault("ポジション")?.ToString() ?? "";
                if (!JpNames(group).Any(pos.Contains)) continue;
                var text = string.Join(" ", new[] { row.GetValueOrDefault("状況"), row.GetValueOrDefault("層の厚さ"), row.GetValueOrDefault("採用フォーカスの必要性") }.Select(x => x?.ToString()));
                if (Regex.IsMatch(text, "不足|薄|補強|必要|足り")) return true;
            }
            break; // the current season only
        }
        return false;
    }


    // ---------------------------------------------------------------- parsing helpers

    // "DF (C)" / "D (C)" / "MF (RL)" / "AM (R)" / "ST (C)" / "WB (L)" / "GK" → a position group
    internal static string Group(string pos)
    {
        if (string.IsNullOrEmpty(pos)) return null;
        var p = pos.ToUpperInvariant();
        var side = Regex.Match(p, @"\(([RLC]+)\)").Groups[1].Value;
        if (p.StartsWith("GK")) return "GK";
        if (p.StartsWith("WB")) return "WB";
        if (p.StartsWith("DM")) return "DM";
        if (p.StartsWith("ST") || p.StartsWith("FW") || p.StartsWith("CF")) return "ST";
        if (p.StartsWith("AM")) return side.Contains('C') ? "AM" : "W";
        if (p.StartsWith("MF") || p.StartsWith("M ") || p.StartsWith("M(")) return side.Contains('C') ? "CM" : "W";
        if (p.StartsWith("DF") || p.StartsWith("D ") || p.StartsWith("D(")) return side.Contains('C') ? "CB" : "FB";
        return null;
    }

    static string[] JpNames(string group) => group switch
    {
        "GK" => new[] { "ゴールキーパー", "GK" },
        "CB" => new[] { "センターバック", "CB", "DC" },
        "FB" => new[] { "サイドバック", "DR", "DL" },
        "WB" => new[] { "ウイングバック", "WB" },
        "DM" => new[] { "守備的", "DM" },
        "CM" => new[] { "セントラル", "センターハーフ", "MC" },
        "AM" => new[] { "攻撃的", "トップ下", "AMC" },
        "W" => new[] { "ウイング", "サイドハーフ", "AMR", "AML", "MR", "ML" },
        "ST" => new[] { "ストライカー", "フォワード", "センターフォワード", "ST" },
        _ => Array.Empty<string>(),
    };

    // star ranges arrive as "16 / 17" on a 20-step scale
    static (double?, double?) Stars(object o)
    {
        if (o is Dictionary<string, object> d && d.GetValueOrDefault("MinV") is double mn && d.GetValueOrDefault("MaxV") is double mx)
            return mn < 0 || mx < 0 ? (null, null) : (Math.Min(mn, mx), Math.Max(mn, mx));
        return o is string t ? StarsText(t) : (null, null);
    }

    static (double?, double?) StarsText(string t)
    {
        if (string.IsNullOrEmpty(t)) return (null, null);
        var m = Regex.Matches(t, @"\d+(\.\d+)?");
        if (m.Count == 0) return (null, null);
        double a = double.Parse(m[0].Value, CultureInfo.InvariantCulture);
        double b = m.Count > 1 ? double.Parse(m[1].Value, CultureInfo.InvariantCulture) : a;
        return (Math.Min(a, b), Math.Max(a, b));
    }

    // "€65万" / "€1.5千 - €1.6万" / "€2.3M" / "€23,000,000" → euros. upper: the biggest amount in the text, else the first.
    internal static double? Money(string t, bool upper)
    {
        if (string.IsNullOrEmpty(t)) return null;
        var found = new List<double>();
        foreach (Match m in Regex.Matches(t, @"[€£$¥]\s*([\d.,]+)\s*(億|万|千|[MKmk]|bn)?"))
        {
            if (!double.TryParse(m.Groups[1].Value.Replace(",", ""), NumberStyles.Float, CultureInfo.InvariantCulture, out var v)) continue;
            v *= m.Groups[2].Value switch { "億" => 1e8, "万" => 1e4, "千" => 1e3, "M" or "m" => 1e6, "K" or "k" => 1e3, "bn" => 1e9, _ => 1 };
            found.Add(v);
        }
        // a bare number (the transfer budget comes as 216078)
        if (found.Count == 0 && double.TryParse(t.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var plain)) return plain;
        if (found.Count == 0) return null;
        return upper ? found.Max() : found[0];
    }

    // "2026/7/14" / "14/7/2026" / GameDate text → days before the current game day
    static int? DaysOld(string t)
    {
        var today = Ctx.CurrentGameDay;
        if (string.IsNullOrEmpty(t) || today == null) return null;
        var m = Regex.Match(t, @"(\d{4})[/\-年](\d{1,2})[/\-月](\d{1,2})");
        DateTime d;
        if (m.Success) d = new DateTime(int.Parse(m.Groups[1].Value), int.Parse(m.Groups[2].Value), int.Parse(m.Groups[3].Value));
        else
        {
            m = Regex.Match(t, @"(\d{1,2})/(\d{1,2})/(\d{4})");
            if (!m.Success) return null;
            d = new DateTime(int.Parse(m.Groups[3].Value), int.Parse(m.Groups[2].Value), int.Parse(m.Groups[1].Value));
        }
        return (int)(today.Value - d).TotalDays;
    }

    // pros / cons rows: {lfFh label, QSGC sentence}
    static List<string> Labels(object o) => (o as List<object>)?.OfType<Dictionary<string, object>>()
        .Select(d => d.GetValueOrDefault("lfFh") as string).Where(x => !string.IsNullOrEmpty(x)).ToList() ?? new();

    static double? Num(object o) => o switch { double d => d, string s when double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) => v, _ => null };

    static string Flat(object v) => Game.Flat(v);
}
