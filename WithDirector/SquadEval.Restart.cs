using System.Text.Json;

namespace WithDirector;

// The squad evaluation kept on disk for a restarted app (4.6 s each
// restart): the players, the needs, the planner and the youth evaluation, tied to the save, the FM session (a reloaded
// game is a new session) and the day. Used only while the evaluation would still stand (Fresh: within the week) and the
// first team's names are the same; the usual monthly / weekly check then decides as it would without a restart.
internal static partial class SquadEval
{
    const string SnapshotFile = "squad-eval.json";
    static readonly JsonSerializerOptions SnapshotJson = new() { IncludeFields = true };

    sealed class Snapshot
    {
        public string Save, Session, Roster;
        public DateTime Day, Evaluated;
        public int RenewalYear, RenewalMonth;
        public List<Player> Last;
        public List<Need> Needs;
        public List<Planner.Slot> Slots;
        public DateTime PlannerAt;
        public int Primary;
        public Dictionary<int, string> Tactics;
        public Dictionary<int, List<Planner.Slot>> OtherTactics;
        public Dictionary<long, string> Names;
        public YouthEval.Kept Youth;
    }

    static void Keep(string roster)
    {
        try
        {
            if (Ctx.SaveKey is not string save || Ctx.SaveSession is not string session || LastDay is not DateTime day
                || s_evaluated is not var (_, _, _, evaluated) || !AbilitiesReady) return;
            var snapshot = new Snapshot
            {
                Save = save, Session = session, Roster = roster, Day = day, Evaluated = evaluated,
                RenewalYear = s_renewalChecked?.Year ?? 0, RenewalMonth = s_renewalChecked?.Month ?? 0,
                Last = Last, Needs = Needs, Slots = Planner.Slots, PlannerAt = Planner.ReadAt, Names = Planner.Names,
                Primary = Planner.Primary, Tactics = Planner.Tactics, OtherTactics = Planner.OtherTactics,
                Youth = YouthEval.Snapshot(),
            };
            SaveFiles.WriteText(SaveFiles.For(save, SnapshotFile), JsonSerializer.Serialize(snapshot, SnapshotJson));
        }
        catch (Exception error) when (error is JsonException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            Log.Error("スカッド評価の保存：", error);
        }
    }

    // the needs read again from the evaluation as it stands; the long absences stay until the injuries are read again
    static void RereadNeeds()
    {
        if (!Planner.Has) return;
        var absences = Needs.Where(need => need.Injury).ToList();
        var read = ReadNeeds();
        read.AddRange(absences.Where(need => !read.Any(other => other.Group == need.Group && other.SeasonIndex == 0)));
    }

    // FM's registration lists read for the first time since the app started: the starters are counted again
    internal static void NeedsAfterRegistration()
    {
        if (!Fresh) return;
        RereadNeeds();
        if (s_evaluated is var (_, _, roster, _)) Keep(roster);
    }

    // The agreed signings the needs were read with. One who has joined stays in the key: the new squad is evaluated for him.
    static string s_signingsCounted;
    static string SigningsKey() => string.Join(",", Negotiation.SigningIds().Concat(LoanBids.SigningIds()).Distinct().OrderBy(id => id));

    // an agreement made or called off since the needs were read: the place is filled, or open again, at once
    internal static void NeedsAfterSignings()
    {
        if (!Fresh || s_signingsCounted == SigningsKey()) return;
        string Wanted() => string.Join("、", Needs.OrderBy(need => need.SeasonIndex)
            .Select(need => $"{need.Season} {need.Group}{(IsDepthNeed(need) ? "（控え）" : "")}").Distinct().DefaultIfEmpty("なし"));
        string before = Wanted();
        RereadNeeds();
        if (s_evaluated is var (_, _, roster, _)) Keep(roster);
        string now = Wanted();
        if (now == before) return;
        Transfers.ForgetShortlist();
        Log.Add($"獲得の合意が変わったため要補強を読み直した：{now}");
    }

    // a sale class changed after the evaluation was kept
    internal static void Reclassified()
    {
        RereadNeeds();
        if (s_evaluated is var (_, _, roster, _)) Keep(roster);
    }

    // true = the kept evaluation was taken back
    static bool Restore(string roster)
    {
        if (Last.Count > 0 || Ctx.SaveKey is not string save || Ctx.SaveSession is not string session
            || Ctx.CurrentGameDay is not DateTime today) return false;
        try
        {
            var path = SaveFiles.For(save, SnapshotFile);
            if (!File.Exists(path)) return false;
            var kept = JsonSerializer.Deserialize<Snapshot>(File.ReadAllText(path), SnapshotJson);
            if (kept == null || kept.Save != save || kept.Session != session || kept.Roster != roster || !CompleteEvaluation(kept.Last)
                || today < kept.Day || (today - kept.Day).TotalDays >= 8) return false;
            if (kept.Tactics == null || kept.OtherTactics == null || !kept.Tactics.ContainsKey(kept.Primary)
                || kept.Primary != Planner.Preferred || kept.Slots == null) return false;
            Planner.Primary = kept.Primary;
            Planner.Tactics = kept.Tactics;
            Planner.OtherTactics = kept.OtherTactics;
            Last = kept.Last;
            Needs = kept.Needs ?? new();
            LastClub = save; LastSession = session; LastDay = kept.Day;
            s_evaluated = (save, session, roster, kept.Evaluated);
            if (kept.RenewalYear > 0) s_renewalChecked = (save, kept.RenewalYear, kept.RenewalMonth);
            if (kept.Slots != null) { Planner.Slots = kept.Slots; Planner.ReadAt = kept.PlannerAt; }
            if (kept.Names != null) Planner.Names = kept.Names;
            YouthEval.Restore(kept.Youth);
            foreach (var player in Last) ApplyStance(player);
            RereadNeeds(); // needs kept from before the restart follow today's rules
            // the SD's contract judgements too: a kept 「延長しない」 from older rules would stand until next month
            RefreshRenewalDecisions(today);
            Log.Add($"スカッド評価：再起動前の評価（{kept.Day:yyyy/M/d}）を読み戻した");
            return true;
        }
        catch (Exception error) when (error is JsonException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            Log.Error("スカッド評価の読み戻し：", error);
            return false;
        }
    }
}
