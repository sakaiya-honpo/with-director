using System.Globalization;
using System.Text.RegularExpressions;

namespace WithDirector;

// The squad as the DoF sees it (the needs, the contracts and the sale classes).
// Per player (paths verified on the test save, read as whole records):
// FullContract.Wage {qvJ6 display, qvJ5 weekly wage in GBP}, FullContract.EndDateShortText "30/6/2027",
// TransferValueRange {b5rs value in GBP, 1HlX display}, Morale 0..20, HappinessNegatives [{name: text}],
// TransferStatusDetails.TransferStatusCategory (0 transfer-listed, 2 unset), FullContract.AgreedPlayingTime {qvJ6, qvJ5}.
// The coaches' star ratings (CoachCurrent/PotentialAbilityStarRange) rank the players; true CA/PA are never used.
internal static partial class SquadEval
{
    internal sealed class Player
    {
        public string Name, Position, Group, PlayingTime, ContractEnd, Role, SellClass, Contract;
        public long Id;
        public int SquadIndex;
        public string Captaincy, TrainingStatus;
        public string Personality; // FM's word, read for the veterans (SquadEval.Veterans)
        public bool Veteran;       // kept as a veteran squad player for his character
        public int OtherClubsInterested;
        public string FormalBidder;
        public List<RenewalSeason> RenewalForm = new();
        public double RenewalWageCeiling;
        public string RenewalWageWhy; // how the ceiling was reached (DoF abilities, peers), for the log
        public bool RetentionRenewal;
        public string[] Plan = new string[3]; // per season: "右サイドバック1番手" etc., null = not in that season's plan
        public int Age, GroupRank, GroupSize, Rank, Morale = -1, StatusCategory = -1;
        public double Level, Potential, WageGbp, ValueGbp, YearsLeft = -1;
        public bool WantsOut, Listed, ListedBySd;
        public bool? IsLoanIn, IsInjured, LastKnownInjury;
        // FM's own words (SquadEval.Situation): his happiness issues and the manager's promises to him
        public List<string> Concerns = new(), Promises = new();
        public bool WantsNewContract => Concerns.Concat(Promises).Any(text => text.Contains("契約", StringComparison.Ordinal));
        public string SituationText => Concerns.Count + Promises.Count == 0 ? null
            : string.Join("／", new[]
            {
                Concerns.Count > 0 ? "不満「" + string.Join("」「", Concerns) + "」" : null,
                Promises.Count > 0 ? "監督の約束「" + string.Join("」「", Promises) + "」" : null,
            }.Where(part => part != null));
        public DateTime? InjuryConfirmed, InjuryChecked, RoleConfirmed;
        public string LastKnownRole;
        public void ObserveInjury(bool? value, DateTime day)
        {
            IsInjured = value;
            InjuryChecked = day;
            if (value.HasValue) { LastKnownInjury = value; InjuryConfirmed = day; }
        }
        // the injury and role as last read, within the week: a reading a day old is not "unknown"
        public bool? RecentInjury(DateTime? today) => today - InjuryConfirmed is { TotalDays: >= 0 and < 8 } ? LastKnownInjury : null;
        public string RecentRole(DateTime? today) => !string.IsNullOrWhiteSpace(PlayingTime) ? PlayingTime
            : today - RoleConfirmed is { TotalDays: >= 0 and < 8 } ? LastKnownRole : null;
        public string InjurySummary => IsInjured.HasValue
            ? $"{(IsInjured.Value ? "負傷" : "負傷なし")}（確認 {InjuryConfirmed:yyyy/M/d}）"
            : InjuryConfirmed.HasValue ? $"負傷状態未確認（前回 {InjuryConfirmed:yyyy/M/d} {(LastKnownInjury == true ? "負傷" : "負傷なし")}）" : "負傷状態未確認（履歴なし）";
        public bool RequiredGoalkeeper;
        public bool HighWageForRole, OutsideFuturePlan, SelectedForDepth;
        // listed by the manager or the club: a decision already taken. The SD's own listing is not evidence for itself
        public bool ClubListed => Listed && !ListedBySd;
        public bool RegistrationExit; // the league list cannot hold everyone and he is one who goes (RegistrationSlots)
        public List<string> Why = new();
        public string AutoSellClass; // the DoF's own class, before the manager's stance
    }

    internal const string StanceSell = "sell", StanceProtect = "protect";
    const string WhySell = "監督が積極売却に指定", WhyProtect = "監督が売却不可に指定";
    const string WhyLoanIn = "FMで期限付移籍で加入中（売却対象外）";
    const string WhyLoanUnknown = "FMで契約の所属を確認できないため売却保留";
    const string WhyGoalkeeper = "プランナーと負傷状況から必要なGKとして残す";
    const string WhyPlanned = "今季のチームプランナーにいるので、売るのは高額の打診だけ";
    const string WhyNoLoan = "今季のチームプランナーにいるので、監督が貸出可にしない限り貸し出さない";
    const string WhyOffers = "監督の指定がオファー次第なので、積極的には売らない（打診があれば判断）";

    // in any place of this season's team planner
    internal static bool InPlanner(long id) => id > 0 && EvaluationSlots.Any(slot => slot.Season == 0 && slot.Players.Contains(id));

    // Up for sale, listed or wanting out: he is still counted while the manager has him in this season's planner; only a
    // deal the clubs have agreed takes him out (Departures)
    internal static bool OnHisWayOut(Player p) => (p.Listed || p.WantsOut || p.SellClass == "積極売却") && !InPlanner(p.Id);

    // the planner's first or second choice somewhere this season, or a regular by his playing time who is in it: not
    // surplus, however many are above him in his own position (Gray and Bergvall)
    static bool PlannedCover(Player p) => Planner.Of(p.Id, 0) is { Count: > 0 } at
        && (at.Any(x => x.place <= 2) || PlayingTimeRoles.IsRegular(p.PlayingTime));

    // The manager's planner comes before everything: a player he has not put in a place of the group is not used there,
    // whatever his own position.
    // The own position decides only while this season's planner is not filled in.
    internal static bool PlannerFilled => EvaluationSlots.Where(slot => slot.Season == 0).SelectMany(slot => slot.Players).Distinct().Count() >= 11;
    internal static HashSet<long> PlannedIn(string group) => EvaluationSlots
        .Where(slot => slot.Season == 0 && Transfers.NormalizeOfferGroup(slot.Group) == group).SelectMany(slot => slot.Players).ToHashSet();
    internal static bool UsedIn(Player player, string group) => PlannerFilled ? PlannedIn(group).Contains(player.Id)
        : Transfers.NormalizeOfferGroup(player.Group) == group || PlannedIn(group).Contains(player.Id);

    internal static bool SaleProtected(Player p) => p.IsLoanIn != false || p.RequiredGoalkeeper;

    internal static bool? LoanInByOwnership(long ownClub, long currentClub, long contractClub)
    {
        if (ownClub <= 0 || contractClub <= 0) return null;
        if (contractClub == ownClub) return false;
        return currentClub == ownClub ? true : null;
    }

    // The manager's 売却不可 / オファー次第 / 積極売却 on the squad page, over the DoF's own sale class.
    // 売却不可 is its own class: every sale bid is refused and no sale is proposed. 積極売却 sells on the 積極売却 rules.
    internal static void ApplyStance(Player p)
    {
        p.AutoSellClass ??= p.SellClass;
        p.Why.RemoveAll(reason => reason?.StartsWith("自クラブ育成（") == true || reason?.StartsWith("国内育成（") == true);
        p.Why.RemoveAll(why => why is WhySell or WhyProtect or WhyLoanIn or WhyLoanUnknown or WhyGoalkeeper or WhyPlanned or WhyOffers or WhyNoLoan
            or "期限付移籍で加入中（売却・掲載の対象外）");
        if (SaleProtected(p))
        {
            p.SellClass = "売却不可";
            p.Why.Insert(0, p.IsLoanIn == true ? WhyLoanIn : p.RequiredGoalkeeper ? WhyGoalkeeper : WhyLoanUnknown);
            return;
        }
        switch (Settings.Current.SaleStance(p.Id))
        {
            case StanceSell: p.SellClass = "積極売却"; p.Why.Insert(0, WhySell); break;
            case StanceProtect: p.SellClass = "売却不可"; p.Why.Insert(0, WhyProtect); break;
            // オファー次第: the DoF's class, but he never sells on his own:
            // one in this season's planner goes only for a high bid, and
            // no one is put on 積極売却 by the DoF alone
            default:
                p.SellClass = p.AutoSellClass;
                if (SquadRights.Premium(p) > 0)
                {
                    p.Why.Insert(0, SquadRights.Explanation(p));
                    if (p.SellClass is "積極売却" or "売却推奨" && p.Role != "余剰" && !ContractRadar.NotRenewing(p)
                        && !p.HighWageForRole && !p.OutsideFuturePlan
                        && SquadRights.Premium(p) >= 0.08 && (p.Plan.Skip(1).Any(x => x != null) || p.Role == "主力")) p.SellClass = "高額なら売却";
                }
                if (InPlanner(p.Id) && p.SellClass is "積極売却" or "売却推奨")
                {
                    p.SellClass = "高額なら売却";
                    p.Why.Insert(0, WhyPlanned);
                }
                else if (InPlanner(p.Id) && p.SellClass == "レンタル優先")
                {
                    p.SellClass = "高額なら売却";
                    p.Why.Insert(0, WhyNoLoan);
                }
                else if (p.SellClass == "積極売却")
                {
                    p.SellClass = "売却推奨";
                    p.Why.Insert(0, WhyOffers);
                }
                break;
        }
        if (p.RegistrationExit && p.SellClass != "売却不可") p.SellClass = "積極売却";
    }

    // Position, Posi (the planner slot's position bit), SeasonIndex and Vacant are known when the planner itself was read
    // Injury: cover for a long absence, listed for the acquisition list only (no paid offer)
    internal sealed class Need { public string Group, Season, Text, Position; public int Posi, SeasonIndex, TacticIndex = -1; public bool Vacant, Depth, Injury, Starter, StatusPending;
        public bool TopPriority => SeasonIndex == 0 && !Injury && (Starter || Vacant && !Depth);
    }

    internal static List<Player> Last = new();
    internal static string LastClub;
    static string LastSession;
    internal static DateTime? LastDay;
    static (string Save, string Session) s_abilityRefresh;

    internal static bool AbilityRefreshPending => Ctx.SaveKey != null && s_abilityRefresh == (Ctx.SaveKey, Ctx.SaveSession);
    internal static void MarkAbilityRefreshPending() => s_abilityRefresh = (Ctx.SaveKey, Ctx.SaveSession);
    internal static bool AbilitiesReady => Fresh && Ctx.SquadAbilitiesCurrent && !AbilityRefreshPending;
    internal static bool HasPreviousEvaluation => LastClub != null && (LastClub, LastSession) == (Ctx.SaveKey, Ctx.SaveSession)
        && LastDay <= Ctx.CurrentGameDay && CompleteEvaluation(Last);
    internal static bool CompleteEvaluation(IReadOnlyList<Player> squad) => squad is { Count: > 0 } && squad.All(player =>
        player != null && player.Level > 0 && double.IsFinite(player.Level)
        && player.Potential > 0 && double.IsFinite(player.Potential));

    // the evaluation still stands for this club: made within the week (it runs once a week; a check for
    // "today" left a sale offer unjudged on the days between and stopped FM, Bomers)
    internal static bool Fresh => HasPreviousEvaluation && LastDay is DateTime made
        && Ctx.CurrentGameDay is DateTime today && today >= made && (today - made).TotalDays < 8;
    internal static List<Need> Needs = new();
    // Reuse a complete multi-tactic read within the week, until a manual rebuild or a roster/month change.
    static (string Save, string Session, DateTime Day, string Roster, int Preferred) s_plannerDay;
    static string PlannerRoster(IEnumerable<long> ids) => string.Join(",", ids.Where(id => id > 0).Distinct().OrderBy(id => id));
    static bool PlannerCurrent(DateTime today, string roster) => Planner.Has && s_plannerDay.Preferred == Planner.Preferred
        && (s_plannerDay.Save, s_plannerDay.Session, s_plannerDay.Roster) == (Ctx.SaveKey, Ctx.SaveSession, roster)
        && s_plannerDay.Day <= today && (today - s_plannerDay.Day).Days < 7 && s_plannerDay.Day.Year == today.Year && s_plannerDay.Day.Month == today.Month;

    internal static bool PlannerCheckedToday => Planner.Has &&
        (s_plannerDay.Save, s_plannerDay.Session, s_plannerDay.Day) == Ctx.Scope;

    static (string Save, string Session, DateTime? Day) s_deltaAttempt;

    internal static async Task<bool> CheckWindowPlanner(DateTime day)
    {
        var scope = Ctx.Scope;
        if (scope.Day != day || !Fresh || !Planner.Has || PlannerCheckedToday || scope == s_deltaAttempt
            || (s_plannerDay.Save, s_plannerDay.Session) != (scope.Save, scope.Session)
            || day < s_plannerDay.Day) return false;
        s_deltaAttempt = scope;
        var squad = Last;
        var names = squad.Where(p => p.Id > 0).DistinctBy(p => p.Id).ToDictionary(p => p.Id, p => p.Name);
        var before = Planner.Slots;
        if (!await Planner.Read(names, Planner.Preferred, changesOnly: true) || scope != Ctx.Scope || squad != Last)
        {
            Log.Add("プランナー差分：読み取れないため前回の内容を維持");
            return false;
        }
        s_plannerDay = (scope.Save, scope.Session, day, PlannerRoster(names.Keys), Planner.Preferred);
        if (ReferenceEquals(before, Planner.Slots)) return false;
        foreach (var player in squad)
            for (int t = 0; t < Planner.SeasonNames.Length; t++)
                player.Plan[t] = Planner.Of(player.Id, t) is { Count: > 0 } at
                    ? string.Join("・", at.Select(x => $"{x.slot.Position}{x.place}番手")) : null;
        Reclassified();
        Transfers.ForgetShortlist();
        return true;
    }

    static async Task<bool> ReadPlanner(DateTime today, Dictionary<long, string> names, int? requested = null)
    {
        var roster = PlannerRoster(names.Keys);
        if (requested == null && PlannerCurrent(today, roster)) return true;
        var scope = Ctx.Scope;
        int preferred = requested ?? Planner.Preferred;
        if (!await Planner.Read(names, preferred) || scope != Ctx.Scope)
        {
            if (requested == null && (LastClub, LastSession) != (scope.Save, scope.Session) && scope == Ctx.Scope)
                Planner.Reset();
            return false;
        }
        if (requested != null && scope.Save != null)
        {
            Settings.Current.plannerTacticBySave[scope.Save] = Planner.Primary;
            if (!Settings.TrySave()) Log.Add("プランナー：基準戦術を保存できない");
        }
        s_plannerDay = (scope.Save, scope.Session, today, roster, Planner.Preferred);
        return true;
    }

    // The planner as the manager has it now, and the squad judged by it again. Out of reach, the planner read before stays.
    internal static async Task<bool> RereadPlanner(int requested)
    {
        var scope = Ctx.Scope;
        if (scope.Day is not DateTime today) return false;
        var names = Last.Where(player => player.Id > 0).DistinctBy(player => player.Id).ToDictionary(player => player.Id, player => player.Name);
        int previous = Planner.Primary;
        if (!await ReadPlanner(today, names, requested)) return false;
        var before = NeedGroups;
        await RegistrationSlots.Refresh(force: true); // the manager may have changed the league list too
        if (scope != Ctx.Scope) return false;
        await Refresh();
        if (scope != Ctx.Scope) return false;
        if (previous != Planner.Primary || !before.SetEquals(NeedGroups)) Transfers.ForgetShortlist();
        Reclassified(); // kept for a restart
        return true;
    }

    // how many start in each group (the rest are cover); key = inside the starters or the club's top 11
    static readonly Dictionary<string, int> Starters = new() { ["GK"] = 1, ["CB"] = 2, ["FB"] = 2, ["WB"] = 2, ["DM"] = 1, ["CM"] = 2, ["AM"] = 1, ["W"] = 2, ["ST"] = 1 };

    internal static int StartersIn(string group) => Starters.GetValueOrDefault(group == "WB" ? "FB" : group ?? "", 1);
    internal const int MinimumGoalkeepers = 3;
    internal static int GoalkeeperCount() => Last.Count(player => player.Group == "GK" && player.Id > 0
        && player.SquadIndex >= 0 && !Departures.Gone(player.Id) && !LoanReview.StillOnLoan(player.Id));

    static double? Num(object o) => o is double d ? d : null;

    // 「非常に低い」…「最高」 → 0..20 roughly
    static int MoraleLevel(string s) => s switch
    {
        null => -1,
        var x when x.Contains("非常に低") || x.Contains("最悪") => 2,
        var x when x.Contains("低") => 5,
        var x when x.Contains("普通") || x.Contains("まずまず") => 10,
        var x when x.Contains("良") => 14,
        var x when x.Contains("非常に高") || x.Contains("最高") || x.Contains("素晴") => 18,
        var x when x.Contains("高") => 16,
        _ => -1,
    };

    // the team's own list of players with happiness issues (one request)
    static async Task<HashSet<string>> Unhappy()
    {
        var res = new HashSet<string>();
        const string L = "human.Club.MainTeam.HappinessIssuesPlayers";
        var (lr, _) = await Game.Rpc(new { op = "len", path = L });
        int n = lr.FirstOrDefault() is double d ? (int)d : 0;
        var rows = await Game.ReadEach(L, Enumerable.Range(0, Math.Min(n, 30)).ToList(), new[] { "@u.Name" }, "@u.Name", timeout: 5, var: "u");
        foreach (var row in rows)
            if (row?.GetValueOrDefault("@u.Name") is string nm) res.Add(nm);
        return res;
    }

    static Dictionary<string, object> Raw(string name) => Ctx.SquadRaw?.FirstOrDefault(x => x.GetValueOrDefault("Name") as string == name);

    internal static async Task<List<Player>> Read()
    {
        if (!await Ctx.Load()) return new();
        if (!Ctx.SquadAbilitiesCurrent || Ctx.Roster is not { Count: > 0 } roster) return new();
        var scope = Ctx.Scope;
        var abilityRows = Ctx.SquadRaw;
        var (lr, _) = await Game.Rpc(new { op = "read", paths = new[] { "human.Club" }, timeout = 2 });
        long ownClub = Planner.Id((lr.LastOrDefault() as Dictionary<string, object>)?.GetValueOrDefault("human.Club") as string);
        var res = new List<Player>();
        var today = Ctx.CurrentGameDay ?? DateTime.Today;
        var unhappy = await Unhappy();
        // the whole squad in one or two requests (30 one-player requests spent about 2 s on waiting alone)
        var squadRows = await Game.ReadEach(Ctx.RosterPath, Enumerable.Range(0, roster.Count).ToList(),
            new[]
            {
                // the coaches' stars do not answer here (they need the squad screen's context): they come from the plugin's squad data
                "@p", "@p.Name", "@p.Age", "@p.BestPositionShortString",
                "@p.FullContract.Wage", "@p.FullContract.EndDateShortText", "@p.TransferValueRange",
                "@p.TransferStatusDetails.TransferStatusCategory", "@p.FullContract.AgreedPlayingTime",
                "@p.Club", "@p.ContractClub", "@p.IsInjured",
                // (Morale / HappinessNegatives often do not answer and cost the 10 s timeout each: morale comes
                //  from the squad data, unhappiness from the team's list below)
            }, "@p.Name", timeout: 4, listField: Ctx.RosterField);
        if (scope != Ctx.Scope) return new();
        const string wage = ".FullContract.Wage", endDate = ".FullContract.EndDateShortText", role = ".FullContract.AgreedPlayingTime";
        bool Present(string field, object value) => field switch
        {
            ".IsInjured" => value is bool,
            endDate => value is string date && !string.IsNullOrWhiteSpace(date),
            wage => value is Dictionary<string, object> pay && pay.GetValueOrDefault("qvJ5") is double n && n >= 0,
            _ => value is Dictionary<string, object> time && time.GetValueOrDefault("qvJ6") is string label && !string.IsNullOrWhiteSpace(label)
        };
        string[] contractFields = { wage, endDate, role, ".IsInjured" };
        var incomplete = squadRows.Where(row => row != null && contractFields.Any(field => !Present(field, row.GetValueOrDefault("@p" + field))))
            .Select(row => (Row: row, Id: Planner.Id(row.GetValueOrDefault("@p") as string))).Where(item => roster.ContainsKey(item.Id));
        foreach (var batch in incomplete.Chunk(6))
        {
            string Alias(long id) => $"djpq.contract{id}";
            var data = await Game.ReadRosterFields(batch.Select(item => (Alias(item.Id), Ctx.RosterReference(item.Id))),
                batch.SelectMany(item => contractFields.Select(field => Alias(item.Id) + field).Prepend(Alias(item.Id))), 3);
            if (scope != Ctx.Scope) return new();
            foreach (var item in batch)
            {
                if (Planner.Id(data.GetValueOrDefault(Alias(item.Id)) as string) != item.Id) continue;
                foreach (string field in contractFields)
                    if (!Present(field, item.Row.GetValueOrDefault("@p" + field)) && data.TryGetValue(Alias(item.Id) + field, out var value) && Present(field, value))
                        item.Row["@p" + field] = value;
            }
        }
        for (int i = 0; i < squadRows.Count; i++)
        {
            var v = squadRows[i];
            if (v?.GetValueOrDefault("@p.Name") is not string name) continue;
            object V(string k) => v.GetValueOrDefault("@p." + k);
            var abilities = abilityRows.FirstOrDefault(row => row.GetValueOrDefault("Name") as string == name);
            var p = new Player
            {
                SquadIndex = i, Name = name, Id = Planner.Id(v.GetValueOrDefault("@p") as string), Age = Num(V("Age")) is double a ? (int)a : 0,
                Position = V("BestPositionShortString") as string,
                TrainingStatus = abilities?.GetValueOrDefault("homegrownstatustext") as string,
                Level = Ctx.AbilityMidpoint(abilities?.GetValueOrDefault("CoachCurrentAbilityStarRange")) ?? 0,
                Potential = Ctx.AbilityMidpoint(abilities?.GetValueOrDefault("CoachPotentialAbilityStarRange")) ?? 0,
                WageGbp = (V("FullContract.Wage") as Dictionary<string, object>)?.GetValueOrDefault("qvJ5") is double w ? w : 0,
                ValueGbp = (V("TransferValueRange") as Dictionary<string, object>)?.GetValueOrDefault("b5rs") is double val ? val : 0,
                ContractEnd = V("FullContract.EndDateShortText") as string,
                Morale = MoraleLevel(Raw(name)?.GetValueOrDefault("MoraleString") as string),
                StatusCategory = Num(V("TransferStatusDetails.TransferStatusCategory")) is double sc ? (int)sc : -1,
                PlayingTime = (V("FullContract.AgreedPlayingTime") as Dictionary<string, object>)?.GetValueOrDefault("qvJ6") as string,
                IsLoanIn = LoanInByOwnership(ownClub, Planner.Id(V("Club") as string), Planner.Id(V("ContractClub") as string)),
                IsInjured = V("IsInjured") as bool?,
            };
            if ((LastClub, LastSession) == (scope.Save, scope.Session) && LastDay <= today
                && Last.FirstOrDefault(row => row.Id == p.Id) is Player previous && previous.InjuryConfirmed <= today)
                (p.LastKnownInjury, p.InjuryConfirmed) = (previous.LastKnownInjury, previous.InjuryConfirmed);
            if (!string.IsNullOrWhiteSpace(p.PlayingTime)) (p.LastKnownRole, p.RoleConfirmed) = (p.PlayingTime, today);
            else if ((LastClub, LastSession) == (scope.Save, scope.Session) && LastDay <= today
                && Last.FirstOrDefault(row => row.Id == p.Id) is Player priorRole && priorRole.RoleConfirmed <= today)
                (p.LastKnownRole, p.RoleConfirmed) = (priorRole.LastKnownRole, priorRole.RoleConfirmed);
            p.ObserveInjury(p.IsInjured, today);
            p.Group = Verdict.Group(p.Position) ?? "?";
            if (p.Group == "WB") p.Group = "FB"; // one flank: a wing-back covers a full-back and the other way round
            p.Listed = p.StatusCategory == 0;
            p.ListedBySd = p.Listed && SdListing.ByUs(p.Id);
            p.WantsOut = unhappy.Contains(name) && p.Morale >= 0 && p.Morale <= 5;
            if (DateTime.TryParseExact(p.ContractEnd, "d/M/yyyy", CultureInfo.InvariantCulture, DateTimeStyles.None, out var end))
                p.YearsLeft = Math.Round((end - today).TotalDays / 365.25, 1);
            res.Add(p);
        }
        if (!roster.Keys.ToHashSet().SetEquals(res.Select(player => player.Id)) || res.Count != roster.Count || !CompleteEvaluation(res))
        {
            MarkAbilityRefreshPending();
            await Ctx.RereadSquad();
            return new();
        }
        // 2 the planner: which slot each player has in each season (read after the squad, by person id)
        var squadNames = res.Where(player => player.Id > 0).DistinctBy(player => player.Id)
            .ToDictionary(player => player.Id, player => player.Name);
        if (await ReadPlanner(today, squadNames))
            foreach (var p in res)
                for (int t = 0; t < 3; t++)
                    p.Plan[t] = Planner.Of(p.Id, t) is { Count: > 0 } at ? string.Join("・", at.Select(x => $"{x.slot.Position}{x.place}番手")) : null;
        await ReadRenewalEvidence(KeepRenewalEvidence(res, today), today, includeForm: true);
        if (!await Ctx.Load() || scope != Ctx.Scope || !Ctx.SquadAbilitiesCurrent || Ctx.Roster == null
            || !roster.Keys.ToHashSet().SetEquals(Ctx.Roster.Keys)) return new();
        s_renewalChecked = (Ctx.SaveKey, today.Year, today.Month);
        await NewSignings.Refresh(res); // when each came: the registration and the sale classes ask
        if (scope != Ctx.Scope) return new();
        Judge(res, today);
        Last = res;
        RegistrationSlots.Apply(res);
        LastClub = Ctx.SaveKey;
        LastSession = Ctx.SaveSession;
        LastDay = Ctx.CurrentGameDay;
        await RefreshSituations(force: true);
        if (AbilityRefreshPending)
        {
            Transfers.ForgetShortlist();
            Log.Add($"スカッド能力評価：FMから{res.Count}人分を再取得");
        }
        s_abilityRefresh = default;
        return res;
    }

    // roles, contracts and sale classes
    static void Judge(List<Player> squad, DateTime today)
    {
        var byLevel = squad.OrderByDescending(p => p.Level).ToList();
        for (int i = 0; i < byLevel.Count; i++) byLevel[i].Rank = i + 1;
        // Use the same depth order for veteran selection, contracts and sales.
        int clubCount = SquadRights.Others(squad: squad);
        var groups = squad.GroupBy(p => p.Group).Select(g =>
        {
            var order = g.OrderByDescending(p => p.Level).ToList();
            int places = TacticPlaces().Count(place => place.Group == g.Key);
            int n = places > 0 ? places : Starters.GetValueOrDefault(g.Key, 1);
            SquadRights.SelectReserves(order, n, SquadRights.Current, clubCount, RegistrationSlots.DomesticTight);
            return (order, n);
        }).ToList();
        foreach (var (list, starters) in groups)
            for (int i = 0; i < list.Count; i++)
                list[i].Role = list[i].Rank <= 11 || i + 1 <= starters ? "主力" : i + 1 <= starters * 2 || PlannedCover(list[i]) ? "控え" : "余剰";
        MarkVeterans(squad);
        foreach (var (list, starters) in groups)
        {
            for (int i = 0; i < list.Count; i++)
            {
                var p = list[i];
                p.GroupRank = i + 1; p.GroupSize = list.Count;
            }
            // the group's wage line: twice the median is "high"
            var wages = list.Select(x => x.WageGbp).Where(x => x > 0).OrderBy(x => x).ToList();
            double median = Statistics.Median(wages) ?? 0;
            foreach (var p in list)
            {
                bool developing = Development.TopProspect(p);
                if (developing) p.Why.Add("育成候補（トップチーム）。出場機会がなければ育成レンタルを検討");
                bool young = developing || SdJudgement.Current.IsProspect(p.Age, p.Level, p.Potential); // SD: 潜在能力判定・若手指導
                bool highWage = median > 0 && p.WageGbp > median * SdJudgement.Current.HighWageFactor && p.Role != "主力";
                bool successor = list.Count > starters + 1; // someone can step in
                // the planner (the manager's word): the last season they are planned for, and whether the contract reaches it
                bool plan = Planner.Has;
                int until = plan ? Enumerable.Range(0, 3).LastOrDefault(t => p.Plan[t] != null, -1) : -1;
                DateTime? end = DateTime.TryParseExact(p.ContractEnd, "d/M/yyyy", CultureInfo.InvariantCulture, DateTimeStyles.None, out var e) ? e : null;
                bool covers = until < 0 || end == null || end.Value >= Planner.SeasonStart(today, until + 1).AddDays(-1);
                // neither next season nor the one after; not for a contract ending this season, which keeps him off them anyway
                bool outOfPlan = plan && p.Plan[1] == null && p.Plan[2] == null && !(end < Planner.SeasonStart(today, 1));
                // a first choice next season has a successor only if the planner has someone behind them in that slot
                if (plan && Planner.Of(p.Id, 1).Where(x => x.place == 1).ToList() is { Count: > 0 } firsts) successor = firsts.All(x => x.slot.Players.Count >= 2);
                p.HighWageForRole = highWage;
                p.OutsideFuturePlan = plan && outOfPlan;
                JudgeRenewal(p, list, today, highWage, young, squad);
                // 6 sale classes
                // on the transfer list = the club has already decided to sell (the SD's own listing is judged afresh)
                if (p.ClubListed) p.SellClass = p.Role == "余剰" ? "積極売却" : "売却推奨";
                else if (p.RetentionRenewal && p.Role == "余剰") p.SellClass = "レンタル優先";
                // a prospect behind everyone else goes out to play, not up for sale; an unhappy one only
                // under a DoF who loans out his prospects
                else if (young && !p.SelectedForDepth && p.Role != "主力" && (!plan || p.Plan[0] == null
                    || p.Role == "余剰" && (!p.WantsOut || SdJudgement.Current.LoansProspects))) p.SellClass = "レンタル優先";
                else if (developing && !p.WantsOut) p.SellClass = "非売却";
                else if (plan && outOfPlan && !young && !p.Veteran) p.SellClass = p.Role == "主力" ? "売却推奨" : "積極売却";
                else if (p.Role == "主力" && !successor) p.SellClass = "非売却";
                else if (p.Role == "主力") p.SellClass = "高額なら売却";
                else if (p.Veteran) p.SellClass = "高額なら売却"; // kept for his character, not sold off as surplus
                else if (p.Role == "余剰" || p.WantsOut) p.SellClass = "積極売却";
                else if (highWage || p.YearsLeft is >= 0 and <= 2 && ContractRadar.NotRenewing(p)) p.SellClass = "売却推奨"; // 許可 = renewing
                else p.SellClass = "高額なら売却";
                // nobody has rated him yet: where he stands is unknown, so he is not put up for sale on it
                if (p.Level <= 0 && !p.ClubListed && !p.WantsOut)
                {
                    p.SellClass = "高額なら売却";
                    p.Why.Add("コーチの評価がまだない（加入直後）ので売却対象にしない");
                }
                // resale (the board's 売却利益 objective or the DoF's tendency): a 29-or-older who is not a regular is sold
                // before his value drops, instead of waiting for a high bid
                if (p.Veteran) p.Why.Add(VeteranWhy(p));
                if (p.SellClass == "高額なら売却" && p.Role != "主力" && !p.Veteran && p.Age >= SdJudgement.Current.ResaleAge
                    && Math.Max(SdJudgement.Current.ResaleWeight, BoardPolicy.Current.ResaleWeight) >= 0.5)
                {
                    p.SellClass = "売却推奨";
                    p.Why.Add("売却益重視：29歳以上の控えは価値が下がる前に売る");
                }
                ContractRadar.ApplySaleClass(p, today); // twelve and six months before an unrenewed contract ends
                NewSignings.GiveTime(p);                // one just signed is not put up for sale
                if (highWage) p.Why.Add("給与が役割に見合わない");
                if (p.WantsOut) p.Why.Add("不満を抱えて士気が低い（退団希望の可能性）");
                if (p.ClubListed) p.Why.Add("移籍リスト入り");
                if (p.SellClass == "積極売却" && p.Role == "余剰") p.Why.Add("同じ位置の序列で控えの枠の外");
                if (p.Morale >= 0 && p.Morale <= 5) p.Why.Add("士気が低い");
                if (!successor && p.Role == "主力") p.Why.Add("代わりがいない");
                if (plan && outOfPlan) p.Why.Add("来季以降のプランナーに入っていない");
                else if (plan && !covers) p.Why.Add("プランナーに入っているが契約が先に切れる");
            }
        }
    }

    // Keep at least three senior keepers in planner order, including an injured regular.
    // Also keep two fit senior keepers so a starter and a bench option are available during an injury.
    internal static void ProtectGoalkeepers(
        IReadOnlyList<Player> squad, IReadOnlyList<long> plan, Func<long, bool> unavailable)
    {
        var keepers = squad.Where(p => p.Group == "GK" && p.Id > 0).ToList();
        foreach (var keeper in keepers) keeper.RequiredGoalkeeper = false;
        var present = keepers.Where(p => p.SquadIndex >= 0 && !unavailable(p.Id)).ToList();
        var ordered = plan.Select(id => present.FirstOrDefault(p => p.Id == id)).OfType<Player>()
            .Concat(present.OrderByDescending(p => p.Level)).Distinct().ToList();
        foreach (var keeper in ordered.Take(MinimumGoalkeepers).Concat(ordered.Where(p => p.IsInjured == false).Take(2)))
            keeper.RequiredGoalkeeper = true;
        // Keep the remaining options when two fit keepers cannot be confirmed.
        if (ordered.Count(p => p.IsInjured == false) < 2)
            foreach (var keeper in ordered) keeper.RequiredGoalkeeper = true;
    }

    static ((string Save, string Session, DateTime? Day) Scope, List<Player> Squad) s_saleAvailability;

    internal static async Task RefreshSaleAvailability(bool force = false)
    {
        var scope = Ctx.Scope;
        var squad = Last;
        if (!Fresh || (!force && (scope, squad) == s_saleAvailability) || scope.Day == null) return;
        // A missing response cannot cause every registration and loan check to repeat the whole roster in one game day.
        s_saleAvailability = (scope, squad);
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var top = await Game.Probe(new[] { "human.Club", Ctx.RosterPath }, timeout: 2, cancellation: limit.Token);
        if (scope != Ctx.Scope || squad != Last) return;
        long ownClub = Planner.Id(top.GetValueOrDefault("human.Club") as string);
        var current = Ctx.ReadRoster(top.GetValueOrDefault(Ctx.RosterPath), scope.Session);
        if (current != null) ApplyRosterIndexes(current.Select(row => Planner.Id(row.Reference)));
        var references = current?.ToDictionary(row => Planner.Id(row.Reference), row => row.Reference);

        string root = $"djpq.sale{Guid.NewGuid():N}";
        var rows = squad.Where(p => p.Id > 0 && p.SquadIndex >= 0)
            .Select(p => (Player: p, Alias: $"{root}.p{p.SquadIndex}")).ToList();
        Dictionary<string, object> data = new();
        if (ownClub > 0 && references != null && rows.Count > 0 && !limit.IsCancellationRequested)
        {
            var fields = rows.SelectMany(row => row.Player.Group == "GK"
                ? new[] { row.Alias, row.Alias + ".Club", row.Alias + ".ContractClub", row.Alias + ".IsInjured" }
                : new[] { row.Alias, row.Alias + ".Club", row.Alias + ".ContractClub" });
            data = await Game.ReadRosterFields(rows.Select(row => (row.Alias, references.GetValueOrDefault(row.Player.Id))), fields, 2, limit.Token);
        }
        if (scope != Ctx.Scope || squad != Last) return;
        foreach (var (player, alias) in rows)
        {
            bool same = Planner.Id(data.GetValueOrDefault(alias) as string) == player.Id;
            bool? loan = same ? LoanInByOwnership(ownClub, Planner.Id(data.GetValueOrDefault(alias + ".Club") as string),
                Planner.Id(data.GetValueOrDefault(alias + ".ContractClub") as string)) : null;
            player.IsLoanIn = loan ?? (player.IsLoanIn == true ? true : null);
            if (player.Group == "GK")
            {
                var injured = same ? data.GetValueOrDefault(alias + ".IsInjured") as bool? : null;
                if (scope.Day is DateTime checkedDay) player.ObserveInjury(injured, checkedDay);
            }
        }
        if (!limit.IsCancellationRequested) await Planner.RefreshGoalkeeperOrder(limit.Token);
        if (scope == Ctx.Scope && squad == Last) RegistrationSlots.Apply(squad);
    }

    // this season's places in the planner, when it is read as a full eleven
    static List<(int Posi, string Group)> TacticPlaces()
    {
        var places = EvaluationSlots.Where(slot => slot.Season == 0)
            .Select(slot => (slot.Posi, Group: Transfers.NormalizeOfferGroup(slot.Group))).Distinct().ToList();
        return places.Count == 11 ? places : new();
    }

    // first-team places in a group (a tactic with two forwards has two for ST); the fixed table without the planner
    internal static int Places(string group)
    {
        var places = TacticPlaces();
        return places.Count > 0 ? places.Count(place => place.Group == group) : StartersIn(group);
    }

    // who can be fielded in a group this season, whatever his role: those the planner has in its places and the players
    // of the group itself. A first-team player of another position in the tactic is not spare for this one.
    internal static List<Player> Hands(string group)
    {
        var planned = PlannedIn(group);
        bool filled = PlannerFilled;
        var elsewhere = StartersElsewhere(group);
        return Last.Where(player =>
        {
            return player.Id > 0 && !elsewhere.Contains(player.Id)
                // everyone the manager has put in a place of the group, a regular of another position included
                // (Tonali and Gray, DMs, at CM; Marmoush at AM)
                // whatever his ability: the planner decides. Without it, his own group and whether he is ready
                && (planned.Contains(player.Id) || !filled && Transfers.NormalizeOfferGroup(player.Group) == group
                    && (!Development.InRange(player.Age) || player.Role == "主力" || Verdict.MatchReady(player.Position, player.Level)
                        || Verdict.GrowingProspect(player)))
                // one up for sale still plays until a sale is agreed (Departures then finds his replacement); one the
                // registration rules push out cannot be fielded
                // (Adarabioyo, sold only on an offer, was left out and CB read)
                // nor does wanting to leave take him off the pitch (Senesi)
                && !player.RegistrationExit
                && !Departures.Gone(player.Id) && !SquadRights.Away(player);
        }).ToList();
    }

    // signings agreed for the group who are not here yet: cover as much as those here (Faye, a CB agreed)
    internal static int Incoming(string group) => IncomingPositions(group).Count;

    // where each of them plays; null when it is not known
    static List<string> IncomingPositions(string group)
        => IncomingIds(group).Select(id => id > 0 ? Transfers.Stored(id)?.Position : null).ToList();

    static List<long> IncomingIds(string group)
    {
        var here = Last.Select(player => player.Name).ToHashSet();
        return Negotiation.Deals.Where(deal => deal.Status == "合意" && Transfers.NormalizeOfferGroup(deal.Group) == group
                && !ContractRenewals.IsDevelopment(deal.ApprovedPlayingTime) && !here.Contains(deal.Player))
            .Select(deal => long.TryParse(Negotiation.PlayerId(deal.Session), out long id) ? id : 0)
            .Concat(LoanBids.JoiningIn(group, Last.Select(player => player.Id).ToHashSet()))
            .Where(id => id == 0 || id != s_leftOut).ToList();
    }

    // the agreed signing left out of the count while the needs are read without him (NeedsWithout)
    static long s_leftOut;

    // what the club would still need if this agreed signing did not come
    static List<Need> NeedsWithout(long id)
    {
        long before = s_leftOut;
        s_leftOut = id;
        try { return ComputeNeeds(); }
        finally { s_leftOut = before; }
    }

    // everyone the club has or has agreed to sign, him apart: kept with an offer, to tell later who came after it
    internal static List<long> KnownPlayers(long without)
        => Last.Select(player => player.Id).Concat(YouthEval.Last.Select(player => player.Id))
            .Concat(Last.Select(player => Transfers.NormalizeOfferGroup(player.Group)).Where(group => group != null).Distinct()
                .ToList().SelectMany(IncomingIds))
            .Where(id => id > 0 && id != without).Distinct().OrderBy(id => id).ToList();

    // The other player whose arrival since the offer fills the position this agreed signing was for; null when nobody
    // came, or the position is short without him all the same. A need that only moved or went with a called-off sale
    // is no arrival: an agreed signing goes on.
    internal static string FilledByAnother(string group, long id, string position, ICollection<long> squadThen)
    {
        group = Transfers.NormalizeOfferGroup(group);
        if (group == null || squadThen == null) return null;
        long other = Hands(group).Select(player => player.Id).Concat(IncomingIds(group))
            .FirstOrDefault(one => one > 0 && one != id && !squadThen.Contains(one));
        if (other == 0) return null;
        var needs = NeedsWithout(id);
        bool later = !needs.Any(need => need.SeasonIndex == 0) && WindowPlan.Ample;
        if (needs.Any(need => (need.SeasonIndex == 0 || later)
            && (Transfers.NormalizeOfferGroup(need.Group) == group || position != null && NeedMatchesPosition(need, position)))) return null;
        return Last.FirstOrDefault(player => player.Id == other)?.Name ?? Transfers.Stored(other)?.Name ?? "別の選手";
    }

    // those the manager starts this season in a place of another group and not in any place of this one: not hands
    // here (Tel, a forward by position, is the planner's
    // left winger, and was counted as the forwards' starter)
    internal static HashSet<long> StartersElsewhere(string group)
    {
        var slots = EvaluationSlots.Where(slot => slot.Season == 0 && slot.Players.Count > 0).ToList();
        var here = slots.Where(slot => Transfers.NormalizeOfferGroup(slot.Group) == group).SelectMany(slot => slot.Players).ToHashSet();
        return slots.Where(slot => Transfers.NormalizeOfferGroup(slot.Group) != group).Select(slot => slot.Players[0])
            .Where(id => !here.Contains(id)).ToHashSet();
    }

    // youth to promote, and those of the reserve or youth teams the manager has put in this season's planner for the
    // group (Dortmund II's emergency goalkeepers), whatever their ability or own position: the planner decides. Only a
    // goalkeeper and an outfield player are not counted for each other.
    internal static int Promotable(string group, List<Player> hands) => PromotableIds(group, hands).Count;

    internal static HashSet<long> PromotableIds(string group, List<Player> hands)
    {
        if (!YouthEval.Fresh) return new();
        var planned = EvaluationSlots.Where(slot => slot.Season == 0 && Transfers.NormalizeOfferGroup(slot.Group) == group)
            .SelectMany(slot => slot.Players).ToHashSet();
        return YouthEval.Last.Where(player => player.Id > 0 && !Departures.Gone(player.Id)
            && (planned.Contains(player.Id) ? Transfers.OfferGroup(player.Position) == "GK" == (group == "GK")
                : !PlannerFilled && player.Class == YouthEval.Promote && Transfers.OfferGroup(player.Position) == group
                    && Verdict.MatchReady(player.Position, player.Level))
            && !LoanReview.StillOnLoan(player.Id) && !hands.Any(row => row.Id == player.Id)).Select(player => player.Id).ToHashSet();
    }

    // The thinnest of this season's places of a group, one side at a time: who the planner has in that place and can be
    // fielded, with those who join on that side, less the one who starts (a full-back on the left does
    // not cover the right). Null when the planner has no place of the group.
    internal static (int Cover, string Position, int Posi)? ThinnestPlace(string group, ICollection<long> usable)
    {
        var tactic = TacticPlaces();
        var slots = EvaluationSlots.Where(slot => slot.Season == 0 && Transfers.NormalizeOfferGroup(slot.Group) == group
            && tactic.Contains((slot.Posi, group))).ToList();
        if (slots.Count == 0) return null;
        var incoming = IncomingPositions(group);
        int Men(Planner.Slot slot) => slot.Players.Count(usable.Contains)
            + incoming.Count(position => position == null || MatchesSide(slot.Position, position));
        var thinnest = slots.OrderBy(Men).First();
        return (Men(thinnest) - 1, Planner.BasePosition(thinnest.Position), thinnest.Posi);
    }

    // the group has a left and a right place this season: each is short or covered on its own
    internal static bool TwoSided(string group)
        => EvaluationSlots.Where(slot => slot.Season == 0 && slot.Position != null && Transfers.NormalizeOfferGroup(slot.Group) == group)
            .Select(slot => slot.Position[0]).Where(side => side is '左' or '右').Distinct().Count() == 2;

    // two for every place: nobody is bought only to be cover there,
    // and every place of the group has someone behind its starter. A vacancy, a first choice or
    // his successor, and a long absence still count.
    static bool Enough(string group)
    {
        if (group == "GK" && GoalkeeperCount() < MinimumGoalkeepers) return false;
        int places = TacticPlaces().Count(place => place.Group == group);
        if (places == 0) return false;
        var hands = Hands(group);
        var promotable = PromotableIds(group, hands);
        var usable = hands.Select(player => player.Id).Concat(promotable).ToHashSet();
        int incoming = Incoming(group);
        return hands.Count + promotable.Count + incoming >= places * 2 && ThinnestPlace(group, usable) is not { Cover: < 1 };
    }

    // the group is short when one agreed signing is left out of the count: that signing is still wanted
    internal static bool ShortWithoutOne(string group)
    {
        group = Transfers.NormalizeOfferGroup(group);
        if (group == null) return false;
        var hands = Hands(group);
        return hands.Count + PromotableIds(group, hands).Count + Math.Max(0, Incoming(group) - 1) < Places(group) * 2;
    }

    static void DropCovered(List<Need> needs)
        => needs.RemoveAll(need => !need.Vacant && !need.Injury && Enough(Transfers.NormalizeOfferGroup(need.Group))
            && IsDepthNeed(need));

    // planner (3 seasons): a position whose status is not 「問題なし」 or whose depth is below zero is a need
    internal static List<Need> ReadNeeds()
    {
        s_signingsCounted = SigningsKey();
        return Needs = ComputeNeeds();
    }

    // Each synchronous evaluation sees one eleven. Never concatenate formations or replace the shared planner.
    [ThreadStatic] static List<Planner.Slot> s_evaluating;
    static List<Planner.Slot> EvaluationSlots => s_evaluating ?? Planner.Slots;

    internal readonly ref struct TacticScope
    {
        readonly List<Planner.Slot> previous;
        internal TacticScope(int index)
        {
            previous = s_evaluating;
            s_evaluating = Planner.ForTactic(index);
        }
        public void Dispose() => s_evaluating = previous;
    }

    static List<Need> ComputeNeeds()
    {
        if (Planner.OtherTactics.Count == 0) return ComputeTacticNeeds(Planner.Primary);
        var results = new List<Need>();
        foreach (int index in Planner.OtherTactics.Keys.Prepend(Planner.Primary))
        {
            using var tactic = new TacticScope(index);
            results.AddRange(ComputeTacticNeeds(index));
        }
        // Keep independent sides and seasons. A stronger need for the same place wins.
        return results.OrderBy(n => n.StatusPending).ThenByDescending(n => n.TopPriority).ThenByDescending(n => n.Vacant)
            .ThenByDescending(n => n.Position?.EndsWith("改善", StringComparison.Ordinal) == true)
            .ThenBy(n => n.Injury).ThenBy(IsDepthNeed)
            .DistinctBy(n => (n.SeasonIndex, Group: Transfers.NormalizeOfferGroup(n.Group), Side: SideOf(n)))
            .ToList();
    }

    static List<Need> ComputeTacticNeeds(int tactic)
    {
        var res = new List<Need>();
        if (Planner.Has)
        {
            // the slots as the manager planned them, per season: the game's own warning, a thin slot, or a slot
            // whose planned players will be gone by then (contract over, listed, wanting out)
            var today = Ctx.CurrentGameDay ?? DateTime.Today;
            var byId = Last.Where(p => p.Id != 0).GroupBy(p => p.Id).ToDictionary(g => g.Key, g => g.First());
            foreach (var s in EvaluationSlots)
            {
                var name = Planner.SeasonNames[s.Season];
                var seasonEnd = Planner.SeasonStart(today, s.Season + 1).AddDays(-1);
                var seasonStart = Planner.SeasonStart(today, s.Season);
                int stay = s.Players.Count(id => !Departures.Gone(id, s.Season) && !LoanReview.LoanOverlapsSeason(id, s.Season, seasonStart)
                    && (!byId.TryGetValue(id, out var p)
                    || !(OnHisWayOut(p) || DateTime.TryParseExact(p.ContractEnd, "d/M/yyyy", CultureInfo.InvariantCulture, DateTimeStyles.None, out var e) && e < seasonEnd)));
                bool thin = Regex.IsMatch(s.Depth ?? "", @"^-\d") || s.Depth == "0";
                bool warned = s.Status != null && !s.Status.Contains("問題なし");
                if (!warned && !thin && stay > 0) continue;
                var why = stay == 0 ? (s.Players.Count == 0 ? "計画に選手なし" : "貸出・契約状況を含めて使える選手がいない") : $"{s.Status}（層{s.Depth}）";
                res.Add(new Need
                {
                    Group = s.Group, Season = name, Text = $"{s.Position}：{why}",
                    Position = s.Position, Posi = s.Posi, SeasonIndex = s.Season, Vacant = stay == 0,
                });
            }
        }
        else if (Planner.Preferred == 0) for (int index = 0; index < Math.Min(Planner.SeasonNames.Length, Ctx.PlannerRaw?.Count ?? 0); index++)
        {
            var season = Ctx.PlannerRaw[index];
            var name = Planner.SeasonNames[index];
            foreach (var row in (season.GetValueOrDefault("ポジション別") as List<object>)?.OfType<Dictionary<string, object>>() ?? Enumerable.Empty<Dictionary<string, object>>())
            {
                var pos = row.GetValueOrDefault("ポジション") as string ?? "";
                var status = row.GetValueOrDefault("状況") as string ?? "";
                var depth = row.GetValueOrDefault("層の厚さ") as string ?? "";
                bool thin = Regex.IsMatch(depth, @"^-\d") || depth == "0";
                if (status.Contains("問題なし") && !thin) continue;
                var g = Planner.PositionGroup(pos);
                res.Add(new Need { Group = g, Season = name, SeasonIndex = index, Position = pos, Text = $"{pos}：{status}（層{depth}）" });
            }
        }
        // A departure needs a replacement if it leaves a gap in the starting side or takes the group below its minimum.
        foreach (var (leaving, player) in Departures.FirstTeam())
        {
            var group = player.Group == "WB" ? "FB" : player.Group;
            int minimum = group == "GK" ? MinimumGoalkeepers : 2;
            int remaining = group == "GK" ? GoalkeeperCount() : Hands(group).Count;
            if (!Departures.Regular(player, group) && remaining >= minimum) continue;
            if (res.Any(need => need.Group == group && need.SeasonIndex == 0)) continue;
            var slot = Planner.Has ? EvaluationSlots.FirstOrDefault(s => s.Season == 0 && s.Players.Contains(leaving.Id)) : null;
            res.Add(new Need
            {
                Group = group, Season = Planner.Has ? Planner.SeasonNames[0] : "今季",
                Text = $"{slot?.Position ?? group}：{leaving.Name}が{leaving.To}へ{(leaving.Permanent ? "移籍" : "貸出")}予定（残り{remaining}人"
                    + (group == "GK" ? $"、最低{minimum}人" : "") + "）",
                Position = slot?.Position, Posi = slot?.Posi ?? 0, SeasonIndex = 0,
                Vacant = Departures.Urgent().Contains(group),
            });
        }
        int keepers = GoalkeeperCount();
        if (Fresh && keepers < MinimumGoalkeepers
            && !res.Any(need => need.Group == "GK" && need.SeasonIndex == 0))
            res.Add(new Need { Group = "GK", Season = Planner.SeasonNames[0], SeasonIndex = 0, Depth = keepers > 0,
                Vacant = keepers == 0, Text = $"GK：トップチームに{keepers}人（最低{MinimumGoalkeepers}人）" });
        if (Fresh && Planner.Has) MarkStarterGaps(res);
        if (Fresh && Planner.Has)
            foreach (var group in EvaluationSlots.Where(slot => slot.Season == 0).Select(slot => Transfers.NormalizeOfferGroup(slot.Group)).Distinct())
            {
                if (!Starters.TryGetValue(group ?? "", out int starters)
                    || res.Any(need => Transfers.NormalizeOfferGroup(need.Group) == group && need.SeasonIndex == 0)) continue;
                var elsewhere = StartersElsewhere(group);
                var remaining = Last.Where(player => UsedIn(player, group) && !elsewhere.Contains(player.Id)
                    && !OnHisWayOut(player) && !Departures.Gone(player.Id) && !LoanReview.StillOnLoan(player.Id)).ToList();
                int places = Places(group);
                var hands = Hands(group);
                var promotable = PromotableIds(group, hands);
                int cover = Math.Max(0, hands.Count + promotable.Count + Incoming(group) - places);
                bool regulars = remaining.Count(player => player.Role == "主力") >= starters;
                if (regulars && TwoSided(group)
                    && ThinnestPlace(group, hands.Select(player => player.Id).Concat(promotable).ToHashSet()) is { Cover: < 1 } side)
                {
                    res.Add(new Need { Group = group, Season = Planner.SeasonNames[0], SeasonIndex = 0, Depth = true,
                        Position = side.Position, Posi = side.Posi, Text = $"{side.Position}：控え0人（目安1人、昇格候補込み）" });
                    continue;
                }
                if (!NeedsDepth(places, regulars, cover)) continue;
                res.Add(new Need { Group = group, Season = Planner.SeasonNames[0], SeasonIndex = 0, Depth = true,
                    Text = $"{group}：控え{cover}人（目安{places}人、昇格候補込み）" });
            }
        foreach (var need in res) need.TacticIndex = tactic;
        if (Fresh) DropCovered(res);
        if (Fresh)
            foreach (var (group, text) in InjuryCover.CoverNeeds())
                if (!res.Any(need => Transfers.NormalizeOfferGroup(need.Group) == group && need.SeasonIndex == 0))
                    res.Add(new Need { Group = group, Season = Planner.Has ? Planner.SeasonNames[0] : "今季", SeasonIndex = 0,
                        Depth = true, Injury = true, Text = text });
        return res;
    }

    // a group of this season's tactic where nobody who stays plays as 先発レギュラー or above (their own playing time):
    // a starter is wanted, one who can play as a regular, not cover.
    // Those started elsewhere, listed, wanting out or sold on do not count.
    // the positions whose regulars can stand in for this one
    static string[] Neighbours(string group) => group switch
    {
        "CM" => new[] { "DM", "AM" }, "DM" => new[] { "CM" }, "AM" => new[] { "CM", "W" }, "W" => new[] { "AM" },
        _ => Array.Empty<string>(),
    };

    // Each player fills at most one place. Resolve equal planner rankings by natural
    // position before using a first choice in another position. Move an entire chain
    // of versatile players when doing so fills an otherwise empty place.
    static void MarkStarterGaps(List<Need> res)
    {
        var current = EvaluationSlots.Where(s => s.Season == 0 && s.Group != null)
            .OrderBy(s => s.Posi).ToList();
        bool full = TacticPlaces().Count == 11, filled = PlannerFilled;
        var places = full ? current.DistinctBy(s => (s.Posi, Transfers.NormalizeOfferGroup(s.Group))).ToList()
            : current.Where(s => s.Players.Count > 0).GroupBy(s => Transfers.NormalizeOfferGroup(s.Group))
                .SelectMany(g => Enumerable.Range(0, Math.Max(1, Places(g.Key))).Select(i => new Planner.Slot
                {
                    Group = g.Key, Players = g.SelectMany(s => s.Players.Take(1)).Concat(g.SelectMany(s => s.Players)).Distinct().ToList()
                })).ToList();
        var now = Ctx.CurrentGameDay;
        var pool = Last.Where(p => p.Id > 0 && !OnHisWayOut(p) && !Departures.Gone(p.Id)
            && !SquadRights.Away(p)).DistinctBy(p => p.Id).ToList();
        string Group(Planner.Slot s) => Transfers.NormalizeOfferGroup(s.Group);
        bool Natural(Player p, Planner.Slot s) => Transfers.NormalizeOfferGroup(p.Group) == Group(s)
            && MatchesSide(s.Position, p.Position);
        bool Eligible(Player p, Planner.Slot s) => s.Players.Contains(p.Id) || !filled &&
            (Natural(p, s) || Neighbours(Group(s)).Contains(Transfers.NormalizeOfferGroup(p.Group)));
        bool Healthy(Player p) => p.RecentInjury(now) == false || p.RecentInjury(now) == true && InjuryCover.ShortInjury(p.Id);
        bool Regular(Player p) => PlayingTimeRoles.IsRegular(p.RecentRole(now));
        bool Fit(Player p) => Regular(p) && Healthy(p) && RegistrationSlots.AvailableCover(p.Id, p.Age);
        int Rank(Player p, Planner.Slot s) => s.Players.FirstOrDefault() == p.Id ? Natural(p, s) ? 0 : 1
            : Natural(p, s) ? 2 : s.Players.Contains(p.Id) ? 3 : 4;
        var usable = pool.Where(Fit).ToList();
        var choices = places.ToDictionary(s => s, s => usable.Where(p => Eligible(p, s))
            .OrderBy(p => Rank(p, s)).ThenBy(p => s.Players.Contains(p.Id) ? s.Players.IndexOf(p.Id) : int.MaxValue)
            .ThenByDescending(p => p.Level).ThenBy(p => p.Id).ToList());
        var at = new Dictionary<long, Planner.Slot>();
        bool Fill(Planner.Slot s, HashSet<long> tried)
        {
            foreach (var p in choices[s].OrderBy(p => at.ContainsKey(p.Id)))
            {
                if (!tried.Add(p.Id)) continue;
                if (at.TryGetValue(p.Id, out var other) && !Fill(other, tried)) continue;
                at[p.Id] = s;
                return true;
            }
            return false;
        }
        foreach (var s in places.OrderBy(s => choices[s].Count == 0 ? 99 : Rank(choices[s][0], s))
            .ThenBy(s => choices[s].Count).ThenBy(s => Group(s), StringComparer.Ordinal))
            Fill(s, new());

        // each side on its own: those of the right say nothing about a gap on the left
        foreach (var slots in places.GroupBy(s => (Group: Group(s), Place: s.Position == null ? null : Planner.BasePosition(s.Position))))
        {
            var empty = slots.Where(s => !at.ContainsValue(s)).ToList();
            if (empty.Count == 0) continue;
            var regulars = pool.Where(p => Regular(p) && slots.Any(s => Eligible(p, s))).ToList();
            string Status(Player p) => at.TryGetValue(p.Id, out var used)
                ? slots.Contains(used) ? p.Name : $"{p.Name}は{used.Position ?? Group(used)}に配置"
                : p.RecentInjury(now) == null ? $"{p.Name}は負傷状態未確認"
                : !Healthy(p) ? $"{p.Name}は負傷中" : !RegistrationSlots.CoverKnown ? $"{p.Name}は登録未確認"
                : !RegistrationSlots.AvailableCover(p.Id, p.Age) ? $"{p.Name}は登録対象外・未登録" : $"{p.Name}は別枠の候補";
            var backups = pool.Where(p => !Regular(p) && p.RecentRole(now) != null && slots.Any(s => Eligible(p, s))).Select(p => p.Name).ToList();
            string gap = $"先発待遇{regulars.Count}人、先発{slots.Count()}枠に同時起用可能{slots.Count() - empty.Count}人"
                + (regulars.Count == 0 ? "" : $"（{string.Join("、", regulars.Select(Status))}）")
                + (backups.Count == 0 ? "" : $"。控え{backups.Count}人（{string.Join("、", backups)}）");
            foreach (var missing in empty.DistinctBy(s => s.Position == null ? null : Planner.BasePosition(s.Position)))
            {
                var unknown = pool.Where(p => !at.ContainsKey(p.Id) && Eligible(p, missing)
                    && (Regular(p) || p.RecentRole(now) == null) && (p.RecentInjury(now) == null || Healthy(p))
                    && (!RegistrationSlots.CoverKnown || RegistrationSlots.AvailableCover(p.Id, p.Age))
                    && (p.RecentInjury(now) == null || !RegistrationSlots.CoverKnown || p.RecentRole(now) == null)).ToList();
                bool pending = unknown.Count >= empty.Count(s => s.Position == missing.Position);
                string text = gap + (unknown.Count == 0 ? "" : $"。状態未確認 {string.Join("、", unknown.Select(p => p.Name))}");
                var existing = res.Where(n => Transfers.NormalizeOfferGroup(n.Group) == slots.Key.Group && n.SeasonIndex == 0 && !n.Injury
                    && (missing.Position == null || n.Position != null && Planner.BasePosition(n.Position) == Planner.BasePosition(missing.Position))).ToList();
                foreach (var n in existing) { n.Starter = true; n.StatusPending = pending; n.Depth = false; n.Text += "。" + text; }
                if (existing.Count == 0) res.Add(new Need { Group = slots.Key.Group, Season = Planner.SeasonNames[0], SeasonIndex = 0,
                    Position = missing.Position, Posi = missing.Posi, Starter = true, StatusPending = pending,
                    Text = $"{missing.Position ?? slots.Key.Group}：{text}" });
            }
        }
    }

    // a starter wanted at this position: the bar is a regular, ☆3 or more as the coaches rate for this squad (★ = (value − 10) / 2,
    // so ☆3 is 16; the scale is the club's own and is never shown)
    internal const double StarterFloor = 16;
    internal static bool StarterWanted(string position)
        => Fresh && Needs.Any(need => need.TopPriority && NeedMatchesPosition(need, position));

    static bool NeedsDepth(int places, bool regulars, int cover) => places > 0 && regulars && cover < places;

    // Not every day: the squad evaluation (with the loan review inside) runs when the squad changes
    // (a player in or out), on a new club or save, once a week during a transfer window and once a month outside it.
    // The sale and contract decisions use Last meanwhile.
    static (string Save, string Session, string Roster, DateTime Day)? s_evaluated;

    // a first-team player, else one of the club's youth teams (YouthEval), for the offer replies
    internal static Player Find(long id) => Last.FirstOrDefault(p => p.Id == id) ?? YouthEval.AsSquad.FirstOrDefault(p => p.Id == id);

    static (string Save, int Year, int Month)? s_renewalChecked;

    // The contract evidence (captaincy, interested clubs, bidders, form) is read once a game month:
    // a full evaluation within the month carries it over and reads only newcomers.
    // Returns the players still to be read.
    static List<Player> KeepRenewalEvidence(List<Player> squad, DateTime today)
    {
        if (s_renewalChecked != (Ctx.SaveKey, today.Year, today.Month) || (LastClub, LastSession) != (Ctx.SaveKey, Ctx.SaveSession))
            return squad;
        var known = Last.Where(player => player.Id > 0).GroupBy(player => player.Id).ToDictionary(group => group.Key, group => group.First());
        var unread = new List<Player>();
        foreach (var player in squad)
        {
            if (!known.TryGetValue(player.Id, out var old)) { unread.Add(player); continue; }
            player.Captaincy = old.Captaincy;
            player.Personality = old.Personality;
            player.OtherClubsInterested = old.OtherClubsInterested;
            player.FormalBidder = old.FormalBidder;
            player.RenewalForm.Clear();
            player.RenewalForm.AddRange(old.RenewalForm);
        }
        return unread;
    }

    // the renewals are looked at once a game month
    internal static bool RenewalCheckDue(DateTime today)
    {
        var month = (Ctx.SaveKey, today.Year, today.Month);
        if (s_renewalChecked == month) return false;
        s_renewalChecked = month;
        return true;
    }

    // FM reorders and shortens the team's list between evaluations (a sale, a loan), and every later read of a player
    // goes by his place in it: the places are taken again before a kept evaluation is used. -1 = not in the first team.
    // (28 of 30 went unread in the injury check, and places past the end waited out their timeouts, Palace)
    internal static async Task Reindex()
    {
        var scope = Ctx.Scope;
        var read = await Game.Probe(new[] { Ctx.RosterPath }, timeout: 2);
        if (scope == Ctx.Scope && Ctx.ReadRoster(read.GetValueOrDefault(Ctx.RosterPath), scope.Session) is { } roster)
            ApplyRosterIndexes(roster.Select(row => Planner.Id(row.Reference)));
    }

    static void ApplyRosterIndexes(IEnumerable<long> ids)
    {
        var places = ids.Select((id, index) => (id, index)).ToDictionary(row => row.id, row => row.index);
        foreach (var player in Last) player.SquadIndex = places.TryGetValue(player.Id, out int at) ? at : -1;
    }

    internal static async Task RefreshIfDue()
    {
        var scope = Ctx.Scope;
        if (!Ctx.SquadAbilitiesCurrent)
        {
            MarkAbilityRefreshPending();
            await Ctx.RereadSquad();
            return;
        }
        string roster = string.Join("|", (Ctx.SquadRaw ?? new()).Select(r => r.GetValueOrDefault("Name") as string).OrderBy(n => n));
        bool restored = Restore(roster);
        if (restored)
        {
            // who is out on loan, as the evaluation would have read it: published, or StillOnLoan stays unknown and a player
            // out on loan counts as cover (Couto, Dortmund)
            await LoanReview.Refresh(publish: true);
            if (scope != Ctx.Scope) return;
            await NewSignings.Protect();
            // the needs were read again inside Restore, before the loans were known: a player out on loan was counted as
            // cover and the position's need dropped (Dortmund: Couto and Ramaj, FB and GK gone from the plan)
            if (scope == Ctx.Scope) Reclassified();
        }
        if (Ctx.CurrentGameDay is DateTime today && s_evaluated is var (save, session, last, day)
            && (save, session) == (Ctx.SaveKey, Ctx.SaveSession) && last == roster && today >= day
            && !AbilityRefreshPending && CompleteEvaluation(Last))
        {
            bool sameMonth = today.Year == day.Year && today.Month == day.Month;
            // a week has passed: again in a window (or when the window can't be read); outside one, wait for the month
            bool weekInWindow = (today - day).TotalDays >= 7 && await MainForm.TransferWindowOpen(today) != false;
            if (sameMonth && !weekInWindow)
            {
                Log.Add($"スカッド評価：前回（{day:yyyy/M/d}）のまま。顔ぶれの変化なし（移籍期間は週1回、期間外は月1回）");
                // the kept evaluation stands for today: the sale replies, needs and verdicts check LastDay == today
                // (without this no received sale offer was judged on a day without an evaluation, Stoke→Irow)
                // the renewal evidence (bids, agents) once a month
                await Reindex();
                if (scope != Ctx.Scope) return;
                // the planner is read with the evaluation, and once more after a
                // restart: the kept one may be older than the manager's changes (Tonali,
                // Bergvall, Gray and Gallagher in the plan, the app still on its earlier two)
                if (!PlannerCurrent(today, PlannerRoster(Last.Select(p => p.Id))))
                {
                    var names = Last.Where(player => player.Id > 0).DistinctBy(player => player.Id)
                        .ToDictionary(player => player.Id, player => player.Name);
                    if (await ReadPlanner(today, names))
                    {

                        foreach (var p in Last)
                            for (int t = 0; t < 3; t++)
                                p.Plan[t] = Planner.Of(p.Id, t) is { Count: > 0 } at ? string.Join("・", at.Select(x => $"{x.slot.Position}{x.place}番手")) : null;
                        RereadNeeds();
                    }
                    if (scope != Ctx.Scope) return;
                }
                if (RenewalCheckDue(today))
                {
                    await ReadRenewalEvidence(Last, today, includeForm: false);
                    RefreshRenewalDecisions(today);
                }
                if (!Ctx.SquadAbilitiesCurrent || AbilityRefreshPending) return;
                var squad = Last;
                foreach (var batch in squad.Where(row => row.Id > 0 && row.SquadIndex >= 0
                    && (row.InjuryChecked != today || row.IsInjured == null || string.IsNullOrWhiteSpace(row.PlayingTime))).Chunk(8))
                {
                    string Alias(long id) => $"djpq.health{id}";
                    var values = await Game.ReadRosterFields(batch.Select(row => (Alias(row.Id), Ctx.RosterReference(row.Id))),
                        batch.SelectMany(row => new[] { Alias(row.Id), Alias(row.Id) + ".IsInjured", Alias(row.Id) + ".FullContract.AgreedPlayingTime" }), 2);
                    if (scope != Ctx.Scope || squad != Last) return;
                    foreach (var row in batch)
                    {
                        var alias = Alias(row.Id);
                        bool match = Planner.Id(values.GetValueOrDefault(alias) as string) == row.Id;
                        row.ObserveInjury(match ? values.GetValueOrDefault(alias + ".IsInjured") as bool? : null, today);
                        row.PlayingTime = match && values.GetValueOrDefault(alias + ".FullContract.AgreedPlayingTime") is Dictionary<string, object> role
                            ? role.GetValueOrDefault("qvJ6") as string : null;
                        if (!string.IsNullOrWhiteSpace(row.PlayingTime)) (row.LastKnownRole, row.RoleConfirmed) = (row.PlayingTime, today);
                    }
                }
                LastDay = today;
                RereadNeeds();
                Keep(roster);
                return;
            }
        }
        await Refresh();
        if (scope == Ctx.Scope && AbilitiesReady && scope.Day is DateTime now)
        {
            s_evaluated = (scope.Save, scope.Session, roster, now);
            Keep(roster);
        }
    }

    // read, judge, and write the section 「スカッド評価」 into the DoF's document; a short summary to the log.
    internal static async Task Refresh()
    {
        var scope = Ctx.Scope;
        var squad = await Read();
        if (squad.Count == 0 || scope != Ctx.Scope || !AbilitiesReady) return;
        await YouthEval.RefreshIfDue();
        if (scope != Ctx.Scope) return;
        var loans = await LoanReview.Refresh();
        if (scope != Ctx.Scope) return;
        await NewSignings.Protect(); // before the needs: a new signing counts as one of the position
        if (scope != Ctx.Scope) return;
        var needs = ReadNeeds();
        var lines = Report(squad, needs).ToList();
        Log.Add(lines[0]); Log.Add(lines[1]);
        Log.Add("給与体系：" + string.Join(" / ", new[] { "主力", "控え", "余剰" }.Select(WageStructure.Describe)));
        await ReleaseWatch.Refresh(squad);
        if (scope != Ctx.Scope) return;
        foreach (var p in squad.Where(p => p.Contract != null && p.Contract.Contains("急ぐ") || p.Contract?.StartsWith("延長しない（満了前") == true))
            Log.Add($"契約：{p.Name} → {p.Contract}");
    }

    internal sealed record SeasonAction(string ポジション, string 方針, string 選手, string 理由);
    internal sealed record SeasonPlan(int プランナー掲載人数, List<SeasonAction> SDの編成提案,
        List<string> 補強が必要な枠, List<string> 期末までに契約満了の計画選手, List<string> プランナー掲載のトップチーム外選手);

    internal static Dictionary<string, SeasonPlan> BuildSeasonPlan(List<Player> squad, List<Need> needs, DateTime today, IReadOnlyDictionary<long, LoanReview.Evidence> loans)
    {
        var players = squad.Where(p => p.Id > 0).GroupBy(p => p.Id)
            .ToDictionary(group => group.Key, group => group.First());
        var report = new Dictionary<string, SeasonPlan>();
        for (int season = 0; season < Planner.SeasonNames.Length; season++)
        {
            string name = Planner.SeasonNames[season];
            var slots = Planner.Slots.Where(slot => slot.Season == season).ToList();
            if (slots.Count == 0) continue;

            var end = Planner.SeasonStart(today, season + 1).AddDays(-1);
            var planned = slots.SelectMany(slot => slot.Players).Distinct().ToList();
            var expiring = planned.Where(players.ContainsKey).Select(id => players[id])
                .Where(player => DateTime.TryParseExact(player.ContractEnd, "d/M/yyyy", CultureInfo.InvariantCulture,
                    DateTimeStyles.None, out var expires) && expires <= end)
                .Select(player => $"{player.Name}（{player.ContractEnd}）").ToList();
            var outside = slots.SelectMany(slot => slot.Players.Where(id => !players.ContainsKey(id)
                    && Planner.Names.ContainsKey(id)).Select(id => (Id: id, slot.Position)))
                .GroupBy(entry => entry.Id)
                .Select(group => $"{Planner.Names[group.Key]}（{string.Join("、", group.Select(entry => entry.Position).Distinct())}）")
                .ToList();
            var seasonNeeds = needs.Where(need => need.Season == name).OrderByDescending(n => n.TopPriority).ToList();
            var gaps = seasonNeeds.Select(need => need.Text).ToList();

            var actions = new List<SeasonAction>();
            SquadRights.PlanTraining(actions, players.Values, loans, season, today, SquadRights.Current);
            var start = Planner.SeasonStart(today, season);
            foreach (var slot in slots)
            {
                var prior = Planner.Slots.FirstOrDefault(candidate => candidate.Season == season - 1 && candidate.Posi == slot.Posi);
                var first = slot.Players.FirstOrDefault();
                var former = prior?.Players.FirstOrDefault() ?? 0;
                var gap = gaps.FirstOrDefault(text => text.StartsWith(slot.Position + "：", StringComparison.Ordinal));
                string PlayerName(long id) => players.TryGetValue(id, out var player) ? player.Name
                    : Planner.Names.GetValueOrDefault(id) ?? $"選手ID {id}";

                void Add(string policy, long player, string reason)
                    => actions.Add(new(slot.Position, policy, player > 0 ? PlayerName(player) : null, reason));

                if (gap != null || first == 0)
                    Add(season == 0 ? (seasonNeeds.Any(n => n.TopPriority && (n.Text == gap ||
                        n.Position == null && Transfers.NormalizeOfferGroup(n.Group) == Transfers.NormalizeOfferGroup(slot.Group)))
                        ? "最優先" : "優先") : season == 2 ? "再編" : "補強", first, gap ?? "プランナーに候補選手がいない");

                if (first == 0) continue;
                if (season > 0 && !players.ContainsKey(first))
                {
                    var evidence = loans.GetValueOrDefault(first);
                    if (evidence == null)
                        Add("昇格・復帰を確認待ち", first, $"{name}のプランナーで1番手。所属と出場・成長の情報を確認する");
                    else
                    {
                        string loanEnd = evidence.ContractEnd is DateTime date ? $"貸出契約終了 {date:yyyy-MM-dd}。" : "貸出契約終了日未確認。";
                        Add(evidence.Decision == "昇格" ? "昇格・復帰候補" : evidence.Decision, first,
                            $"{name}のプランナーで1番手。{loanEnd}{evidence.Club}での出場 {evidence.Minutes?.ToString("N0") ?? "未確認"}分、平均評価 {evidence.Rating?.ToString("0.00") ?? "未確認"}。{evidence.Growth}。{evidence.Reason}");
                    }
                }
                if (former > 0 && former != first)
                {
                    string reason = players.TryGetValue(former, out var previous)
                        && DateTime.TryParseExact(previous.ContractEnd, "d/M/yyyy", CultureInfo.InvariantCulture, DateTimeStyles.None, out var expires)
                        && expires < start ? $"{PlayerName(former)}の契約がシーズン開始前に満了"
                        : $"プランナーの1番手が{PlayerName(former)}から交代";
                    Add(season == 2 ? "再編" : "世代交代を検討", first, reason);
                }
                else if (gap == null && players.TryGetValue(first, out var current) && !current.Listed && !current.WantsOut
                    && DateTime.TryParseExact(current.ContractEnd, "d/M/yyyy", CultureInfo.InvariantCulture, DateTimeStyles.None, out var until)
                    && until >= end)
                    Add("維持", first, "プランナー1番手。補強警告がなく期末まで契約あり");
            }

            if (season == 0)
            {
                foreach (var n in seasonNeeds.Where(n => n.Position == null))
                    actions.Add(new(n.Group, n.TopPriority ? "最優先" : "優先", null, n.Text));
                foreach (var p in players.Values.Where(Development.TopProspect).Where(p => !p.ClubListed && !Departures.Gone(p.Id)))
                    actions.Add(new(p.Position, "育成候補", p.Name,
                        $"トップチーム・{p.Age}歳、現在★{(p.Level-10)/2:0.##}、潜在★{(p.Potential-10)/2:0.##}。"
                        + (p.SellClass == "レンタル優先" ? "育成レンタルを検討" : "トップでの出場機会を確認")));
                actions = actions.OrderBy(a => a.方針 == "最優先" ? 0 : a.方針 == "優先" ? 1 : 2).ToList();
            }
            report[name] = new(planned.Count, actions, gaps, expiring, outside);
        }
        return report;
    }

    internal static string PositionSides(string value) => Regex.Match(value ?? "", @"^[^,]*?\(([RLC]+)\)", RegexOptions.IgnoreCase).Groups[1].Value.ToUpperInvariant();

    internal static bool MatchesSide(string slotName, string position)
    {
        char side = slotName?.StartsWith("左", StringComparison.Ordinal) == true ? 'L'
            : slotName?.StartsWith("右", StringComparison.Ordinal) == true ? 'R' : 'C';
        return side == 'C' || PositionSides(position).Contains(side);
    }

    internal static bool NeedMatchesPosition(Need need, string position)
    {
        if (Transfers.NormalizeOfferGroup(need.Group) != Transfers.OfferGroup(position)) return false;
        string slotName = need.Position ?? need.Text?.Split('：', 2)[0] ?? "";
        return MatchesSide(slotName, position);
    }

    internal static bool IsDepthNeed(Need need)
    {
        if (!Fresh || need.Vacant || need.Starter) return false;
        if (need.Depth) return true;
        // 「〜改善」: someone better than the first choice, unless he plays as a regular: then it is cover behind him
        bool improve = need.Position is string named && Planner.BasePosition(named) != named;
        string group = Transfers.NormalizeOfferGroup(need.Group);
        var slot = Planner.ForTactic(need.TacticIndex).FirstOrDefault(row => row.Season == need.SeasonIndex && row.Posi == need.Posi
            && Transfers.NormalizeOfferGroup(row.Group) == group);
        long id = slot?.Players.FirstOrDefault() ?? 0;
        if (Ctx.CurrentGameDay is not DateTime day) return false;
        var endOfSeason = Planner.SeasonStart(day, need.SeasonIndex + 1).AddDays(-1);
        bool Stays(Player player) => !OnHisWayOut(player) && !Departures.Gone(player.Id, need.SeasonIndex)
            && DateTime.TryParseExact(player.ContractEnd, "d/M/yyyy", CultureInfo.InvariantCulture, DateTimeStyles.None, out var end)
            && end >= endOfSeason;
        static bool Established(Player player) => PlayingTimeRoles.IsRegular(player.PlayingTime);
        if (slot == null)
        {
            string name = need.Position ?? "";
            char side = name.StartsWith("左", StringComparison.Ordinal) ? 'L' : name.StartsWith("右", StringComparison.Ordinal) ? 'R' : 'C';
            return Last.Any(player => Established(player) && Transfers.OfferGroup(player.Position) == group
                && (side == 'C' || PositionSides(player.Position).Contains(side)) && Stays(player));
        }
        return Last.Any(player => player.Id == id && Stays(player) && (group != "GK" && !improve || Established(player)));
    }

    // every place of this position has a regular by his own playing time: a signing there is cover,
    // however good he is
    internal static bool RegularsHold(string position)
    {
        if (!Fresh || position == null || Needs.Any(need => need.SeasonIndex == 0 && (need.Vacant || need.Starter)
            && NeedMatchesPosition(need, position))) return false;
        string group = Transfers.OfferGroup(position);
        var here = EvaluationSlots.Where(slot => slot.Season == 0 && Transfers.NormalizeOfferGroup(slot.Group) == group
            && MatchesSide(slot.Position, position)).ToList();
        var placed = here.SelectMany(slot => slot.Players).ToHashSet();
        int places = here.Count > 0 ? here.Count : group is "W" or "FB" && PositionSides(position).Length == 1 ? 1 : StartersIn(group);
        bool filled = PlannerFilled;
        return Hands(group).Count(player => PlayingTimeRoles.IsRegular(player.RecentRole(Ctx.CurrentGameDay))
            && (placed.Contains(player.Id) || !filled && PositionSides(position) is var sides
                && (sides.Length == 0 || PositionSides(player.Position).Any(sides.Contains)))) >= places;
    }

    // ---- a left and a right place are signed for apart ----

    // the side a need names (「左」/「右」); null = the whole group
    internal static string SideOf(Need need)
        => (need.Position ?? need.Text?.Split('：', 2)[0]) is { Length: > 0 } name && name[0] is '左' or '右' ? name[..1] : null;

    // two signings are for the same place: one whose side is not known stands for both
    internal static bool SamePlace(string side, string other) => side == null || other == null || side == other;

    // the sides the needs of a group name, in their order; one entry without a side when none does
    internal static List<string> Sides(IEnumerable<Need> needs)
        => needs.Select(SideOf).Where(side => side != null).Distinct().DefaultIfEmpty(null).ToList();

    // the sides a player of this position would be signed for, as first choice or as cover
    internal static List<string> SidesFor(string position)
    {
        var wanted = ActiveNeeds.Where(need => !need.Injury && NeedMatchesPosition(need, position)).ToList();
        bool depth = SigningForDepth(position);
        var same = wanted.Where(need => IsDepthNeed(need) == depth).ToList();
        return Sides(same.Count > 0 ? same : wanted);
    }

    // the one side he can only be meant for, for a signing that was not begun for a place
    internal static string SideFor(string position) => SidesFor(position) is { Count: 1 } sides ? sides[0] : null;

    internal static string PlaceName(string group, string side) => side + group;

    internal static bool SigningForDepth(string position)
    {
        if (!Fresh) return false;
        var relevant = Needs.Where(need => NeedMatchesPosition(need, position)).ToList();
        return relevant.Count > 0 && relevant.All(IsDepthNeed);
    }

    // the groups the DoF reads and lists candidates for: the planner's needs (any season)
    internal static HashSet<string> NeedGroups => Needs.Select(n => n.Group).ToHashSet();

    // The needs the club signs for
    // (Jaroš came on loan for this season and a GK need of the seasons after sent a second
    // loan bid, Sánchez). This season's needs always; a need only of a later season while no need of this season is
    // left and the budget is ample (WindowPlan.Ample), as for a youth signing. A loan never fills a later season.
    internal static bool LaterOpen => Fresh && !Needs.Any(need => need.SeasonIndex == 0) && WindowPlan.Ample;
    internal static List<Need> ActiveNeeds => Needs.Where(need => need.SeasonIndex == 0 || LaterOpen).ToList();
    internal static List<Need> SeasonNeeds => Needs.Where(need => need.SeasonIndex == 0).ToList();
    // the planner asks for a signing here (an injury alone is covered by a loan)
    internal static bool SigningNeeded(string position)
        => Fresh && ActiveNeeds.Any(need => !need.Injury && NeedMatchesPosition(need, position));
    // the positions the acquisition view marks 最優先 or 優先
    internal static bool Prioritized(string position)
        => Fresh && Needs.Any(need => (need.TopPriority || need.SeasonIndex == 0) && NeedMatchesPosition(need, position));
    internal static HashSet<string> ActiveNeedGroups => ActiveNeeds.Select(n => n.Group).ToHashSet();

    internal static IEnumerable<string> Report(List<Player> squad, List<Need> needs)
    {
        yield return $"スカッド評価：{squad.Count}人（主力{squad.Count(p => p.Role == "主力")}、控え{squad.Count(p => p.Role == "控え")}、余剰{squad.Count(p => p.Role == "余剰")}）";
        yield return needs.Count == 0 ? "プランナー：補強が必要なポジションなし" : "プランナー：" + string.Join(" / ", needs.Select(x => $"{x.Season} {Planner.Describe(x)}"));
        foreach (var p in squad.OrderBy(p => p.Group).ThenBy(p => p.GroupRank))
            yield return $"{p.Group} {p.GroupRank}/{p.GroupSize} {p.Name}（{p.Age}歳、★{(p.Level - 10) / 2:0.#}/{(p.Potential - 10) / 2:0.#}）{p.Role}　週給£{p.WageGbp:N0}　価値£{p.ValueGbp:N0}　契約{p.ContractEnd}（残{p.YearsLeft}年）"
                + $"　計画：{string.Join("/", p.Plan.Select(x => x ?? "－"))}" + $"　売却：{p.SellClass}" + (p.Contract != null ? $"　契約：{p.Contract}" : "") + (p.Why.Count > 0 ? "　" + string.Join("、", p.Why) : "");
    }
}
