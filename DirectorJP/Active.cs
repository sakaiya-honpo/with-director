using System;
using System.Collections.Generic;
using System.Linq;
using SI.Bindable;
using SI.Core;
using UnityEngine;
using DateTime = System.DateTime;
using Key = SI.Bindable.Bindings.Key;

namespace DirectorJP;

// Fetches the SD / DoF without opening any screen, through the UI's own binding system (the same API the screens use):
//   1. BindOneShot human.Club.MainTeam.StaffRecruitmentSubGroup.StaffSubGroupJobsData  -> role groups with their people
//   2. Set a temporary variable "djpdof" to the SD / DoF person (a copy of the list's own value)
//   3. BindOneShot djpdof.<Name, Age, Attributes...>
//   4. Remove "djpdof"
// Nothing is sent to the engine directly; the binding system opens and closes the channels itself.
// Runs on the main thread from MainLoop.Update. Started by F9 (test) or Fetch.Start().
internal static class Fetch
{
    const string StaffPath = "human.Club.MainTeam.StaffRecruitmentSubGroup.StaffSubGroupJobsData";
    // Variables under one temporary node "djp": djp.dof = the person, djp.JobType = their job.
    // The attribute properties need the contexts "human" (root) and "JobType", found on the way up from djp.dof.
    const string Root = "djp";
    const string Var = "djp.dof";
    const string JobVar = "djp.JobType";

    internal static readonly string[] PersonPaths =
    {
        // JobString and AttributesMental never answer for staff (checked), so they are not asked.
        "Name", "Age", "Personality", "PreferredFormationString", "Reputation",
        "AttributesCoachingKnowledge", "AttributesCoachingMental", "AttributesCoaching", "AttributesScouting",
    };

    // Club and board data, asked in parallel with the staff steps. Names from FM's UI assets.
    const string ClubPrefix = "human.Club.";
    const string ConfPrefix = "human.Club.MainTeam.TeamConfidence.";
    internal static readonly string[] ClubPaths =
    {
        "Name", "TransferBudget", "VisionObjectiveList", "VisionObjectiveThisYearObjective", "VisionObjectiveFinalYearObjective",
        "VisionObjectiveYearString", "BoardCulture", "BoardRecruitmentObjectives",
    };
    internal static readonly string[] ConfidencePaths =
    {
        "BoardVisionString", "BoardVisionGrade", "BoardFeedbackHighlights", "BoardFeedbackCriticism",
        "BoardConfidenceOverallGrade", "BoardConfidenceOverallString", "BoardMatchGrade", "BoardMatchString",
        "BoardSquadConfidenceGrade", "BoardSquadConfidenceString", "BoardTacticsFeedback", "BoardTacticsGrade", "BoardTacticsString",
        "BoardTransferConfidenceOverallGrade", "BoardTransferConfidenceOverallSummaryText",
    };

    static readonly Dictionary<string, object> s_board = new();
    static int s_boardPending;
    static float s_boardDeadline;
    static bool s_boardActive;

    static void AskBoard()
    {
        s_board.Clear();
        s_boardPending = ClubPaths.Length + ConfidencePaths.Length;
        s_boardDeadline = Time.unscaledTime + 15f;
        s_boardActive = true;
        foreach (var p in ClubPaths) AskOne(ClubPrefix + p, "club." + p);
        foreach (var p in ConfidencePaths) AskOne(ConfPrefix + p, "conf." + p);
        // The vision list needs the club vision screen's contexts. Ask for the club itself first, then
        // rebuild that screen's variables under "djpv.t<type>" with a copy of the club.
        s_boardPending++;
        try
        {
            var cspan = Span("human.Club");
            s_bs.BindOneShot(ref cspan, s_owner, Callback(OnClubForVision));
        }
        catch (Exception e) { Plugin.Log.LogWarning($"fetch: human.Club: {e.Message}"); s_boardPending--; }
    }

    // Values from the club vision panel's BindingVariables (FM UI assets):
    // viewid 0, visionisusingperformancedata true, visionobjectivesetter 1 (board), visionobjectiveyear 0 (this season),
    // visionobjectivetype -1 (all) or 1..4 (one section each).
    static readonly int[] VisionTypes = { -1, 1, 2, 3, 4 };
    const string VisionRoot = "djpv";
    static bool s_visionSet;

    static void OnClubForVision(Key key, TypedValue club)
    {
        if (!s_boardActive) return;
        TypedValue copy = null;
        try { if (club != null && !club.IsNull) copy = TypedValue.CreateCopyFrom(club); } catch { }
        MainLoop.MainThread.Enqueue(() => SetupVision(copy));
    }

    static void SetupVision(TypedValue club)
    {
        if (!s_boardActive) return;
        try
        {
            if (club == null) { Plugin.Log.LogInfo("fetch: human.Club empty"); return; }
            foreach (var t in VisionTypes)
            {
                var node = $"{VisionRoot}.t{(t < 0 ? "all" : t.ToString())}";
                SetVar(node + ".viewid", TypedValue.Create(0));
                SetVar(node + ".visionisusingperformancedata", TypedValue.Create(true));
                SetVar(node + ".visionobjectivesetter", TypedValue.Create(1));
                SetVar(node + ".visionobjectiveyear", TypedValue.Create(0));
                SetVar(node + ".visionobjectivetype", TypedValue.Create(t));
                SetVar(node + ".club", TypedValue.CreateCopyFrom(club));
                s_visionSet = true;
                s_boardPending++;
                AskOne(node + ".club.VisionObjectiveList", $"club.VisionObjectiveList#{t}");
                if (t < 0)
                {
                    s_boardPending += 2;
                    AskOne(node + ".club.VisionObjectiveThisYearObjective", "club.VisionObjectiveThisYearObjective#ctx");
                    AskOne(node + ".club.VisionObjectiveYearString", "club.VisionObjectiveYearString#ctx");
                }
            }
        }
        catch (Exception e) { Plugin.Log.LogWarning($"fetch: vision contexts failed: {e.Message}"); }
        finally { if (--s_boardPending <= 0) FinishBoard(); }
    }

    static void SetVar(string path, TypedValue v)
    {
        var span = Span(path);
        s_bs.Set(ref span, v, Bindings.NodeFlags.Temporary, Bindings.SetFlags.Default);
    }

    static void AskOne(string path, string name)
    {
        try
        {
            var cb = Callback((k, v) => OnBoard(name, v));
            var span = Span(path);
            s_bs.BindOneShot(ref span, s_owner, cb);
        }
        catch (Exception e) { Plugin.Log.LogWarning($"fetch: {path}: {e.Message}"); s_boardPending--; }
    }

    static void OnBoard(string name, TypedValue v)
    {
        if (!s_boardActive) return;
        try { s_board[name] = Conv.ToObject(v); }
        catch (Exception e) { Plugin.Log.LogWarning($"fetch: {name}: {e.Message}"); }
        if (--s_boardPending <= 0) MainLoop.MainThread.Enqueue(FinishBoard);
    }

    static void FinishBoard()
    {
        if (!s_boardActive) return;
        s_boardActive = false;
        if (s_visionSet)
        {
            try { var vspan = Span(VisionRoot); var root = Bindings.RootKey; s_bs.Remove(ref root, ref vspan); }
            catch (Exception e) { Plugin.Log.LogWarning($"fetch: remove {VisionRoot} failed: {e.Message}"); }
            s_visionSet = false;
        }
        Board.StoreActiveBoard(new Dictionary<string, object>(s_board));
        var missing = ClubPaths.Select(p => "club." + p).Concat(ConfidencePaths.Select(p => "conf." + p)).Where(n => !s_board.ContainsKey(n)).ToList();
        var vision = s_board.Where(kv => kv.Key.Contains('#')).Select(kv => $"{kv.Key}={(kv.Value is List<object> l ? l.Count + " items" : kv.Value == null ? "null" : "1")}");
        MainLoop.MainThread.Enqueue(AskSquad);
        Plugin.Log.LogInfo($"fetch: board fields {s_board.Count}" + (missing.Count > 0 ? $", no answer: {string.Join(", ", missing)}" : "") +
                           $"; vision: {string.Join(", ", vision)}");
    }

    // ---------- squad: every first-team player, a few fields each ----------
    const string SquadPath = "human.Club.MainTeam.Players";
    const string SquadRoot = "djps";
    const int MaxPlayers = 45;
    internal static readonly string[] PlayerFields =
    {
        "Name", "Age", "BestPositionShortString", "NationalityText",
        "CoachCurrentAbilityStarRange", "CoachPotentialAbilityStarRange",
        "FullContract.AgreedPlayingTime.DisplayValue", "FullContract.EndDateShortText", "FullContract.Wage.DisplayValue",
        "TransferValueRange", "MoraleString", "Appearances", "Goals", "AverageRating",
        "homegrownstatustext", "HomeGrownNationsText", "HomeGrownClubsText",
    };
    static readonly List<Dictionary<string, object>> s_squad = new();
    // the raw player entries of the last squad fetch (same order as the stored squad), for actions on a player
    internal static readonly List<TypedValue> LastPlayers = new();
    static int s_squadPending;
    static float s_squadDeadline;
    static bool s_squadActive, s_squadSet;

    static void AskSquad()
    {
        s_squad.Clear();
        s_squadActive = true;
        s_squadPending = 1;
        s_squadDeadline = Time.unscaledTime + 30f;
        try
        {
            var span = Span("human.Club.MainTeam");
            s_bs.BindOneShot(ref span, s_owner, Callback((k, v) =>
            {
                TypedValue copy = null;
                try { if (v != null && !v.IsNull) copy = TypedValue.CreateCopyFrom(v); } catch { }
                MainLoop.MainThread.Enqueue(() => SetupTeam(copy));
            }));
        }
        catch (Exception e) { Plugin.Log.LogWarning($"fetch: squad: {e.Message}"); FinishSquad(); }
    }

    // Player fields (ability stars, morale, stats) need the "team" context: the team the player is seen from.
    static void SetupTeam(TypedValue team)
    {
        if (!s_squadActive) return;
        try
        {
            if (team == null) { Plugin.Log.LogInfo("fetch: no main team"); FinishSquad(); return; }
            SetVar(SquadRoot + ".team", team);
            s_squadSet = true;
            var span = Span(SquadRoot + ".team.Players");
            s_bs.BindOneShot(ref span, s_owner, Callback((k, v) =>
            {
                TypedValue copy = null;
                try { if (v != null && !v.IsNull) copy = TypedValue.CreateCopyFrom(v); } catch { }
                MainLoop.MainThread.Enqueue(() => SetupSquad(copy));
            }));
        }
        catch (Exception e) { Plugin.Log.LogWarning($"fetch: squad team: {e.Message}"); FinishSquad(); }
    }

    static void SetupSquad(TypedValue players)
    {
        if (!s_squadActive) return;
        try
        {
            var list = players?.Get()?.TryCast<Il2CppSystem.Collections.Generic.List<TypedValue>>();
            if (list == null) { Plugin.Log.LogInfo("fetch: squad list empty"); FinishSquad(); return; }
            int n = Math.Min(list.Count, MaxPlayers);
            LastPlayers.Clear();
            for (int j = 0; j < list.Count; j++) LastPlayers.Add(TypedValue.CreateCopyFrom(list[j]));
            for (int i = 0; i < n; i++)
            {
                s_squad.Add(new Dictionary<string, object>());
                var node = $"{SquadRoot}.team.p{i}";
                SetVar(node, TypedValue.CreateCopyFrom(list[i]));
                s_squadSet = true;
                foreach (var fld in PlayerFields)
                {
                    int idx = i; var name = fld;
                    s_squadPending++;
                    try
                    {
                        var span = Span(node + "." + fld);
                        s_bs.BindOneShot(ref span, s_owner, Callback((k, v) => OnPlayerField(idx, name, v)));
                    }
                    catch { s_squadPending--; }
                }
            }
            Plugin.Log.LogInfo($"fetch: squad {n} players, {s_squadPending - 1} fields asked");
        }
        catch (Exception e) { Plugin.Log.LogWarning($"fetch: squad setup failed: {e.Message}"); }
        finally { if (--s_squadPending <= 0) FinishSquad(); }
    }

    static void OnPlayerField(int i, string name, TypedValue v)
    {
        if (!s_squadActive) return;
        try { if (i < s_squad.Count) s_squad[i][name] = Conv.ToObject(v); } catch { }
        if (--s_squadPending <= 0) MainLoop.MainThread.Enqueue(FinishSquad);
    }

    static void FinishSquad()
    {
        if (!s_squadActive) return;
        s_squadActive = false;
        if (s_squadSet)
        {
            try { var sp = Span(SquadRoot); var root = Bindings.RootKey; s_bs.Remove(ref root, ref sp); } catch { }
            s_squadSet = false;
        }
        var got = s_squad.Where(p => p.Count > 0).ToList();
        var missing = PlayerFields.Where(fld => got.Count > 0 && got.All(p => !p.ContainsKey(fld))).ToList();
        Board.StoreSquad(got);
        Recruit.Start(); // planner + recruitment focuses, after the squad
        Plugin.Log.LogInfo($"fetch: squad stored {got.Count} players" + (missing.Count > 0 ? $", no answer: {string.Join(", ", missing)}" : ""));
        AskYouth();
    }

    // ---- the club's other teams (U-21, U-18…): the same fields, each player seen from his own team (the coaches' stars
    // need that context; the relay's plain reads do not answer them). For with Director's youth evaluation. ----
    const string YouthRoot = "djpy";
    static readonly List<Dictionary<string, object>> s_youth = new();
    static int s_youthPending;
    static float s_youthDeadline;
    static bool s_youthActive, s_youthSet;
    static readonly string[] YouthFields =
    {
        "Name", "Age", "BestPositionShortString", "CoachCurrentAbilityStarRange", "CoachPotentialAbilityStarRange",
        "TransferValueRange", "FullContract.EndDateShortText", "FullContract.Wage.DisplayValue", "homegrownstatustext",
    };

    static void AskYouth()
    {
        if (s_youthActive) return;
        s_youth.Clear();
        s_youthActive = true;
        s_youthPending = 1;
        s_youthDeadline = Time.unscaledTime + 40f;
        try
        {
            var span = Span("human.Club.Teams");
            s_bs.BindOneShot(ref span, s_owner, Callback((k, v) =>
            {
                TypedValue copy = null;
                try { if (v != null && !v.IsNull) copy = TypedValue.CreateCopyFrom(v); } catch { }
                MainLoop.MainThread.Enqueue(() => SetupYouthTeams(copy));
            }));
        }
        catch (Exception e) { Plugin.Log.LogWarning($"fetch: youth: {e.Message}"); FinishYouth(); }
    }

    static void SetupYouthTeams(TypedValue teams)
    {
        if (!s_youthActive) return;
        try
        {
            var list = teams?.Get()?.TryCast<Il2CppSystem.Collections.Generic.List<TypedValue>>();
            // index 0 is the first team (fetched above). The youth players are seen from it: under their own team the
            // coaches' stars stayed empty, the first team's coaches are the ones who rate them in FM's screens
            if (list != null && list.Count > 0) { SetVar(YouthRoot + ".team", TypedValue.CreateCopyFrom(list[0])); s_youthSet = true; }
            for (int t = 1; list != null && t < list.Count && t < 6; t++)
            {
                var node = $"{YouthRoot}.t{t}";
                SetVar(node + ".team", TypedValue.CreateCopyFrom(list[t]));
                s_youthSet = true;
                s_youthPending += 2;
                int team = t;
                var nameSpan = Span(node + ".team.Name");
                s_bs.BindOneShot(ref nameSpan, s_owner, Callback((k, v) =>
                {
                    string teamName = null;
                    try { teamName = Conv.ToObject(v) as string; } catch { }
                    MainLoop.MainThread.Enqueue(() => { s_youthTeamNames[team] = teamName; if (--s_youthPending <= 0) FinishYouth(); });
                }));
                var span = Span(node + ".team.Players");
                s_bs.BindOneShot(ref span, s_owner, Callback((k, v) =>
                {
                    TypedValue copy = null;
                    try { if (v != null && !v.IsNull) copy = TypedValue.CreateCopyFrom(v); } catch { }
                    MainLoop.MainThread.Enqueue(() => SetupYouthPlayers(team, copy));
                }));
            }
        }
        catch (Exception e) { Plugin.Log.LogWarning($"fetch: youth teams: {e.Message}"); }
        finally { if (--s_youthPending <= 0) FinishYouth(); }
    }

    static readonly Dictionary<int, string> s_youthTeamNames = new();

    static void SetupYouthPlayers(int team, TypedValue players)
    {
        if (!s_youthActive) return;
        try
        {
            var list = players?.Get()?.TryCast<Il2CppSystem.Collections.Generic.List<TypedValue>>();
            for (int i = 0; list != null && i < list.Count && i < 60; i++)
            {
                var row = new Dictionary<string, object> { ["TeamIndex"] = team, ["Ref"] = Conv.ToObject(list[i])?.ToString() };
                s_youth.Add(row);
                // under the team node, as the first-team fetch does: the player is seen from his team
                var node = $"{YouthRoot}.team.y{team}x{i}";
                SetVar(node, TypedValue.CreateCopyFrom(list[i]));
                foreach (var fld in YouthFields)
                {
                    var name = fld;
                    s_youthPending++;
                    try
                    {
                        var span = Span(node + "." + fld);
                        s_bs.BindOneShot(ref span, s_owner, Callback((k, v) =>
                        {
                            try { row[name] = Conv.ToObject(v); } catch { }
                            if (--s_youthPending <= 0) MainLoop.MainThread.Enqueue(FinishYouth);
                        }));
                    }
                    catch { s_youthPending--; }
                }
            }
        }
        catch (Exception e) { Plugin.Log.LogWarning($"fetch: youth players: {e.Message}"); }
        finally { if (--s_youthPending <= 0) FinishYouth(); }
    }

    static void FinishYouth()
    {
        if (!s_youthActive) return;
        s_youthActive = false;
        if (s_youthSet)
        {
            try { var sp = Span(YouthRoot); var root = Bindings.RootKey; s_bs.Remove(ref root, ref sp); } catch { }
            s_youthSet = false;
        }
        foreach (var row in s_youth)
            if (row.GetValueOrDefault("TeamIndex") is int t) row["Team"] = s_youthTeamNames.GetValueOrDefault(t);
        var got = s_youth.Where(p => p.ContainsKey("Name")).ToList();
        Board.StoreYouth(got);
        Plugin.Log.LogInfo($"fetch: youth stored {got.Count} players, with potential {got.Count(p => p.GetValueOrDefault("CoachPotentialAbilityStarRange") != null)}");
    }

    // ---- names of the main team's players, nothing else (daily squad in/out log). Main thread only. ----
    const string QuickRoot = "djpq2";

    internal static void QuickSquad(Action<List<string>> done)
    {
        try
        {
            s_bs ??= GameSubsystems.Get<BindingSubsystem>();
            s_owner ??= new Il2CppSystem.Object();
            QuickClean();
            var span = Span("human.Club.MainTeam");
            s_bs.BindOneShot(ref span, s_owner, Callback((k, v) =>
            {
                TypedValue team = null;
                try { if (v != null && !v.IsNull) team = TypedValue.CreateCopyFrom(v); } catch { }
                MainLoop.MainThread.Enqueue(() => QuickTeam(team, done));
            }));
        }
        catch { done(null); }
    }

    static void QuickClean()
    {
        try { var sp = Span(QuickRoot); var root = Bindings.RootKey; s_bs.Remove(ref root, ref sp); } catch { }
    }

    static void QuickTeam(TypedValue team, Action<List<string>> done)
    {
        if (team == null) { done(null); return; }
        try
        {
            SetVar(QuickRoot + ".team", team);
            var span = Span(QuickRoot + ".team.Players");
            s_bs.BindOneShot(ref span, s_owner, Callback((k, v) =>
            {
                TypedValue copy = null;
                try { if (v != null && !v.IsNull) copy = TypedValue.CreateCopyFrom(v); } catch { }
                MainLoop.MainThread.Enqueue(() => QuickPlayers(copy, done));
            }));
        }
        catch { QuickClean(); done(null); }
    }

    static void QuickPlayers(TypedValue players, Action<List<string>> done)
    {
        try
        {
            var list = players?.Get()?.TryCast<Il2CppSystem.Collections.Generic.List<TypedValue>>();
            if (list == null || list.Count == 0) { QuickClean(); done(null); return; }
            int n = Math.Min(list.Count, MaxPlayers);
            var names = new string[n];
            int pending = n;
            void One()
            {
                if (--pending > 0) return;
                MainLoop.MainThread.Enqueue(() => { QuickClean(); done(names.Where(x => x != null).ToList()); });
            }
            for (int i = 0; i < n; i++)
            {
                int idx = i;
                var node = $"{QuickRoot}.team.p{i}";
                SetVar(node, TypedValue.CreateCopyFrom(list[i]));
                var span = Span(node + ".Name");
                s_bs.BindOneShot(ref span, s_owner, Callback((k, v) =>
                {
                    try { names[idx] = Conv.ToObject(v)?.ToString(); } catch { }
                    One();
                }));
            }
        }
        catch { QuickClean(); done(null); }
    }

    enum Step { Idle, WaitStaff, WaitJob, WaitPerson, Done }

    static Step s_step = Step.Idle;
    static float s_deadline;
    static BindingSubsystem s_bs;
    static Il2CppSystem.Object s_owner;
    static readonly Dictionary<string, object> s_person = new();
    static int s_pending;
    static bool s_varSet;
    static bool s_manual;
    static int s_roleId = -1; // job id of the SD / DoF post (10 = スポーツディレクター), used as the JobType context
    static readonly List<Bindings.ValueChangedCallback> s_keep = new(); // delegates must outlive the binding

    internal static volatile bool Requested;
    internal static bool Enabled; // config ActiveFetch (off while the crashes are investigated)
    internal static bool Running => s_step == Step.WaitStaff || s_step == Step.WaitJob || s_step == Step.WaitPerson;

    static Il2CppSystem.ReadOnlySpan<char> Span(string s) =>
        new Il2CppSystem.ReadOnlySpan<char>(new Il2CppInterop.Runtime.InteropTypes.Arrays.Il2CppStructArray<char>(s.ToCharArray()));

    static string s_fetchedTeam;  // team we last fetched for
    static float s_teamSeenAt = -1, s_nextRefresh;

    internal static void Tick()
    {
        if (Requested && !Running) { Requested = false; Start(manual: true); }
        if (s_boardActive && Time.unscaledTime > s_boardDeadline) FinishBoard();
        if (s_squadActive && Time.unscaledTime > s_squadDeadline) FinishSquad();
        if (s_youthActive && Time.unscaledTime > s_youthDeadline) FinishYouth();
        // Automatic: a few seconds after a game is loaded (or the manager moves), then every 30 minutes.
        var team = Board.CurrentTeam;
        if (!Running && team != null)
        {
            if (team != s_fetchedTeam)
            {
                if (s_teamSeenAt < 0) s_teamSeenAt = Time.unscaledTime;
                if (Time.unscaledTime - s_teamSeenAt > 6f) { s_fetchedTeam = team; s_teamSeenAt = -1; Start(manual: false); }
            }
            else if (Time.unscaledTime > s_nextRefresh) Start(manual: false);
        }
        if (!Running) return;
        if (Time.unscaledTime > s_deadline && s_step == Step.WaitJob)
        {
            Plugin.Log.LogWarning("fetch: JobType did not answer, asking without it");
            AskPerson();
            return;
        }
        if (Time.unscaledTime > s_deadline)
        {
            Plugin.Log.LogWarning($"fetch: timed out at {s_step} ({s_pending} answers missing)");
            Finish(ok: s_person.Count > 0);
        }
    }

    internal static void Start(bool manual)
    {
        if (Running || s_boardActive || s_squadActive) return;
        s_manual = manual;
        s_nextRefresh = Time.unscaledTime + 1800f;
        s_person.Clear();
        s_keep.Clear();
        try
        {
            s_bs = GameSubsystems.Get<BindingSubsystem>();
            if (s_bs == null) { Plugin.Log.LogWarning("fetch: no BindingSubsystem"); return; }
            s_owner ??= new Il2CppSystem.Object();
            Plugin.Log.LogInfo("fetch: step 1 staff groups");
            s_step = Step.WaitStaff;
            s_deadline = Time.unscaledTime + 15f;
            var cb = Callback(OnStaff);
            var span = Span(StaffPath);
            s_bs.BindOneShot(ref span, s_owner, cb);
            AskBoard();
        }
        catch (Exception e)
        {
            Plugin.Log.LogError($"fetch: start failed: {e}");
            s_step = Step.Idle;
        }
    }

    static Bindings.ValueChangedCallback Callback(Action<Key, TypedValue> a)
    {
        Bindings.ValueChangedCallback cb = a;
        s_keep.Add(cb);
        return cb;
    }

    static void OnStaff(Key key, TypedValue value)
    {
        if (s_step != Step.WaitStaff) return;
        TypedValue copy = null;
        try { if (value != null && !value.IsNull) copy = TypedValue.CreateCopyFrom(value); } catch { }
        MainLoop.MainThread.Enqueue(() => AfterStaff(copy));
    }

    static void AfterStaff(TypedValue value)
    {
        if (s_step != Step.WaitStaff) return;
        try
        {
            if (value == null || value.IsNull) { Plugin.Log.LogInfo("fetch: staff groups empty (no game loaded?)"); Finish(false); return; }
            var managed = Conv.ToObject(value);
            Board.StoreActiveStaff(managed);
            var person = FindDirector(value);
            if (person == null)
            {
                Plugin.Log.LogInfo("fetch: no SD / DoF in the staff groups");
                Finish(true);
                return;
            }
            Plugin.Log.LogInfo("fetch: step 2 set variable");
            var copy = TypedValue.CreateCopyFrom(person);
            var vspan = Span(Var);
            s_bs.Set(ref vspan, copy, Bindings.NodeFlags.Temporary, Bindings.SetFlags.Default);
            s_varSet = true;

            // JobType context = the post's job id, as the profile screen's "preferred job" selection would give.
            if (s_roleId >= 0)
            {
                var jv = Span(JobVar);
                s_bs.Set(ref jv, TypedValue.Create(s_roleId), Bindings.NodeFlags.Temporary, Bindings.SetFlags.Default);
                Plugin.Log.LogInfo($"fetch: step 3 JobType context = {s_roleId}");
            }
            AskPerson();
        }
        catch (Exception e)
        {
            Plugin.Log.LogError($"fetch: staff step failed: {e}");
            Finish(false);
        }
    }

    static void OnJob(Key key, TypedValue job)
    {
        if (s_step != Step.WaitJob) return;
        try
        {
            if (job != null && !job.IsNull)
            {
                var jv = Span(JobVar);
                s_bs.Set(ref jv, TypedValue.CreateCopyFrom(job), Bindings.NodeFlags.Temporary, Bindings.SetFlags.Default);
                Plugin.Log.LogInfo($"fetch: JobType = {Conv.ToObject(job)}");
            }
            else Plugin.Log.LogInfo("fetch: no JobType, asking without it");
            AskPerson();
        }
        catch (Exception e)
        {
            Plugin.Log.LogError($"fetch: job step failed: {e}");
            Finish(false);
        }
    }

    static void AskPerson()
    {
        Plugin.Log.LogInfo("fetch: step 4 person fields");
        s_step = Step.WaitPerson;
        s_deadline = Time.unscaledTime + 15f;
        s_pending = PersonPaths.Length;
        foreach (var p in PersonPaths)
        {
            var name = p;
            var cb = Callback((k, v) => OnPerson(name, v));
            var span = Span(Var + "." + p);
            s_bs.BindOneShot(ref span, s_owner, cb);
        }
    }

    // The role group list: records {QKws = role id, "17 !" = role name, prls = [people]}. Return the first SD / DoF,
    // else the first technical director (priority SD → TD).
    static TypedValue FindDirector(TypedValue groups) => FindDirector(groups, technical: false) ?? FindDirector(groups, technical: true);

    static TypedValue FindDirector(TypedValue groups, bool technical)
    {
        var list = groups.Get()?.TryCast<Il2CppSystem.Collections.Generic.List<TypedValue>>();
        if (list == null)
        {
            // StgR-style record holding the list somewhere inside
            var rec = groups.Get()?.TryCast<Record>();
            if (rec != null) foreach (var kv in rec) { var r = FindDirector(kv.Value, technical); if (r != null) return r; }
            return null;
        }
        for (int i = 0; i < list.Count; i++)
        {
            var rec = list[i]?.Get()?.TryCast<Record>();
            if (rec == null) continue;
            TypedValue idV = null, nameV = null, peopleV = null;
            rec.TryGetValue(Conv.FourCC("QKws"), out idV);
            rec.TryGetValue(Conv.FourCC("17 !"), out nameV);
            rec.TryGetValue(Conv.FourCC("prls"), out peopleV);
            var roleId = Conv.ToObject(idV) is double d ? (int)d : -1;
            var roleName = Conv.ToObject(nameV) as string ?? "";
            if (technical ? !Board.IsTechnicalRole(roleId, roleName) : !Board.IsDirectorRole(roleId, roleName)) continue;
            var people = peopleV?.Get()?.TryCast<Il2CppSystem.Collections.Generic.List<TypedValue>>();
            if (people == null) continue;
            // an empty post still lists one null person (Hamburg, after the SD left): it must not win over the TD
            for (int p = 0; p < people.Count; p++)
                if (people[p] != null && Conv.ToObject(people[p]) is RefBox) { s_roleId = roleId; return people[p]; }
        }
        return null;
    }

    static void OnPerson(string name, TypedValue v)
    {
        if (s_step != Step.WaitPerson) return;
        try { s_person[name] = Conv.ToObject(v); }
        catch (Exception e) { Plugin.Log.LogWarning($"fetch: {name}: {e.Message}"); }
        if (--s_pending <= 0) MainLoop.MainThread.Enqueue(() => Finish(true));
    }

    // Research: property metadata of any reference type with the usual static Internal methods (via reflection).
    internal static void DumpProps(Type t)
    {
        try
        {
            var ids = new Il2CppSystem.Collections.Generic.List<SI.Bindable.Reference.Core.PropertyID>();
            t.GetMethod("GetPropertiesInternal").Invoke(null, new object[] { ids });
            var getCtx = t.GetMethod("GetContextsInternal");
            var sb = new System.Text.StringBuilder();
            for (int i = 0; i < ids.Count; i++)
            {
                uint id = ids[i].ID;
                var cs = new Il2CppSystem.Collections.Generic.List<SI.Bindable.Reference.Core.ContextID>();
                try { getCtx.Invoke(null, new object[] { id, cs }); } catch { }
                var parts = new List<string>();
                for (int j = 0; j < cs.Count; j++) parts.Add(cs[j].ToString());
                sb.AppendLine($"{Conv.FourCCName(id)}	{string.Join(",", parts)}");
            }
            var file = System.IO.Path.Combine(BepInEx.Paths.BepInExRootPath, "DirectorJP", $"props_{t.Name}.txt");
            System.IO.File.WriteAllText(file, sb.ToString(), new System.Text.UTF8Encoding(false));
            Plugin.Log.LogInfo($"fetch: {ids.Count} {t.Name} properties written");
        }
        catch (Exception e) { Plugin.Log.LogWarning($"fetch: dump {t.Name} failed: {e.Message}"); }
    }

    // Research: every property PersonReference declares (id, FourCC, description, kind, contexts). Metadata only.
    static bool s_dumped;

    internal static void DumpPersonProps()
    {
        if (s_dumped) return;
        s_dumped = true;
        try
        {
            var ids = new Il2CppSystem.Collections.Generic.List<SI.Bindable.Reference.Core.PropertyID>();
            FM.UI.PersonReference.GetPropertiesInternal(ids);
            var sb = new System.Text.StringBuilder();
            for (int i = 0; i < ids.Count; i++)
            {
                uint id = ids[i].ID;
                string desc = "", kind = "", ctx = "";
                try { desc = FM.UI.PersonReference.GetPropertyDescriptionInternal(id); } catch { }
                try { var k = FM.UI.PersonReference.GetPropertyTypeInternal(id); kind = $"{k.Kind} {k.Type?.Name} list={k.IsList}"; } catch { }
                try
                {
                    var cs = new Il2CppSystem.Collections.Generic.List<SI.Bindable.Reference.Core.ContextID>();
                    FM.UI.PersonReference.GetContextsInternal(id, cs);
                    var parts = new List<string>();
                    for (int j = 0; j < cs.Count; j++) parts.Add(cs[j].ToString());
                    ctx = string.Join(",", parts);
                }
                catch { }
                sb.AppendLine($"{id:X8}\t{Conv.FourCCName(id)}\t{desc}\t{kind}\t{ctx}");
            }
            var file = System.IO.Path.Combine(BepInEx.Paths.BepInExRootPath, "DirectorJP", "person_props.txt");
            System.IO.File.WriteAllText(file, sb.ToString(), new System.Text.UTF8Encoding(false));
            Plugin.Log.LogInfo($"fetch: {ids.Count} PersonReference properties written to {file}");
        }
        catch (Exception e) { Plugin.Log.LogWarning($"fetch: property dump failed: {e.Message}"); }
    }

    static void Finish(bool ok)
    {
        if (s_step == Step.Idle) return; // already finished (timeout and last answer can both arrive)
        s_step = Step.Done;
        if (s_varSet)
        {
            try { var vspan = Span(Root); var root = Bindings.RootKey; s_bs.Remove(ref root, ref vspan); }
            catch (Exception e) { Plugin.Log.LogWarning($"fetch: remove variable failed: {e.Message}"); }
            s_varSet = false;
        }
        if (s_person.Count > 0)
        {
            Board.StoreActivePerson(new Dictionary<string, object>(s_person));
            Plugin.Log.LogInfo($"fetch: person fields: {string.Join(", ", s_person.Select(kv => kv.Key + (kv.Value == null ? "=null" : "")))}");
        }
        Plugin.Log.LogInfo($"fetch: finished ({(ok ? "ok" : "failed")})");
        if (s_manual) Hotkeys.Beep(error: !ok);
        s_step = Step.Idle;
    }
}
