using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;

namespace WithDirector;

// The scouting department as with Director takes it over (ROADMAP 柱4「スカウト部門の乗っ取り」).
// This part only reads: range, budget, scouts, players being scouted one by one, focus capacity, and who holds
// the scouting responsibilities. The writes (range, budget, scouting a player, putting things back to the Plan
// every day) come once each operation is recorded.
//
// Names from the UI bundles, not yet read in a game:
// human.ScoutingInfo.ScoutingRange / ScoutingRangeEntry / ScoutingBudget / IsStaffAtFullCapacity /
// HasReachedRecruitmentFocusCapacity
// human.Club.MainTeam.Manager.ScoutingInfo.ValidScoutingRanges
// human.Club.MainTeam.ScoutPriorities.SpecificallyScoutedPlayers(Count|Data: Scout, ScoutDuration, ScoutAssignmentMatchesLeft)
// human.Club.MainTeam.ScoutAssignments.StaffScoutList
// human.ScoutingCentreActions.Players, human.Club.MainTeam.Manager.ScoutingCentreActions.ScoutingCentreCounts.RecommendedPlayerCount
internal static class ScoutDept
{
    const string SI = "human.ScoutingInfo";
    const string MSI = "human.Club.MainTeam.Manager.ScoutingInfo";
    const string SP = "human.Club.MainTeam.ScoutPriorities";
    const string SA = "human.Club.MainTeam.ScoutAssignments";

    static readonly System.Threading.SemaphoreSlim s_gate = new(1, 1);
    internal static Dictionary<string, object> Last = new();

    internal static async Task<Dictionary<string, object>> Refresh(bool withResponsibilities = false)
    {
        if (!await s_gate.WaitAsync(0)) return null;
        try
        {
            var paths = new[]
            {
                // ScoutingRangeEntry and SpecificallyScoutedPlayers never answer through the relay: each one waited out
                // the 8 s timeout every game day (measured). Left out; the scouted-player list stays empty.
                SI + ".ScoutingRange", SI + ".ScoutingBudget",
                SI + ".IsStaffAtFullCapacity", SI + ".HasReachedRecruitmentFocusCapacity",
                SI + ".RecruitmentFocuses.OngoingFocusesCount", SI + ".RecruitmentFocuses.CompletedFocusesCount",
                SI + ".RecruitmentFocuses.RecommendationsCount",
                MSI + ".ScoutingRange", MSI + ".ScoutingBudget", MSI + ".ValidScoutingRanges",
                SP + ".SpecificallyScoutedPlayersCount",
                SA + ".StaffScoutList",
                "human.Club.MainTeam.Manager.ScoutingCentreActions.ScoutingCentreCounts.RecommendedPlayerCount",
            };
            var r = await Game.Probe(paths, null, 8);
            object V(string p) => r.GetValueOrDefault(p);

            // players being scouted one by one: name, scout, how long
            var scouted = new List<object>();
            int n = V(SP + ".SpecificallyScoutedPlayers") is List<object> l ? l.Count : 0;
            for (int i = 0; i < Math.Min(n, 30); i++)
            {
                var vars = new List<Game.Var> { new() { name = "djpq.sp1", from = SP + ".SpecificallyScoutedPlayers", index = i } };
                var pr = await Game.ProbePlayer(new[]
                {
                    "djpq.sp1.Name", "djpq.sp1.Club.Name", "djpq.sp1.Age", "djpq.sp1.BestPositionShortString",
                    "djpq.sp1.ScoutAssignmentDaysLeft", "djpq.sp1.ScoutAssignmentMatchesLeft",
                }, vars, 6, "djpq.sp1");
                scouted.Add(new Dictionary<string, object>
                {
                    ["選手"] = pr.GetValueOrDefault("djpq.sp1.Name"),
                    ["所属"] = pr.GetValueOrDefault("djpq.sp1.Club.Name"),
                    ["年齢"] = pr.GetValueOrDefault("djpq.sp1.Age"),
                    ["ポジション"] = pr.GetValueOrDefault("djpq.sp1.BestPositionShortString"),
                    ["残り日数"] = pr.GetValueOrDefault("djpq.sp1.ScoutAssignmentDaysLeft"),
                    ["残り試合"] = pr.GetValueOrDefault("djpq.sp1.ScoutAssignmentMatchesLeft"),
                });
            }

            // the club's scouts by name (the list holds people)
            var scouts = new List<string>();
            int ns = V(SA + ".StaffScoutList") is List<object> sl ? sl.Count : 0;
            for (int i = 0; i < Math.Min(ns, 20); i++)
            {
                var sv = new List<Game.Var> { new() { name = "djpq.sc1", from = SA + ".StaffScoutList", index = i } };
                // Name only: JobString was never used and, when it does not answer, every scout waited out the timeout
                // (15 scouts ≈ 90 s each game day)
                var sr = await Game.Probe(new[] { "djpq.sc1.Name" }, sv, 3);
                var nm = Game.Flat(sr.GetValueOrDefault("djpq.sc1.Name"));
                if (nm != null) scouts.Add(nm);
            }

            var res = new Dictionary<string, object>
            {
                ["スカウト範囲"] = Flat(V(SI + ".ScoutingRange") ?? V(MSI + ".ScoutingRange")),
                ["選べる範囲"] = Flat(V(MSI + ".ValidScoutingRanges")),
                ["スカウト予算"] = Flat(V(SI + ".ScoutingBudget") ?? V(MSI + ".ScoutingBudget")),
                ["スカウト陣が手一杯"] = V(SI + ".IsStaffAtFullCapacity"),
                ["フォーカスが上限"] = V(SI + ".HasReachedRecruitmentFocusCapacity"),
                ["進行中のフォーカス"] = V(SI + ".RecruitmentFocuses.OngoingFocusesCount"),
                ["推薦された選手"] = V(SI + ".RecruitmentFocuses.RecommendationsCount")
                                   ?? V("human.Club.MainTeam.Manager.ScoutingCentreActions.ScoutingCentreCounts.RecommendedPlayerCount"),
                ["スカウト"] = scouts.Count > 0 ? scouts : null,
                ["個別にスカウト中"] = scouted,
            };
            if (withResponsibilities) res["スカウト関係の責任"] = await Responsibilities();
            foreach (var k in res.Where(kv => kv.Value == null).Select(kv => kv.Key).ToList()) res.Remove(k);
            Last = res;
            Log.Add($"スカウト部門: {res.Count}項目、個別スカウト{scouted.Count}人");
            return res;
        }
        catch (Exception e) { Log.Error($"スカウト部門: ", e); return null; }
        finally { s_gate.Release(); }
    }

    // Every responsibility, on every tab, whose name is about scouting or recruitment, with who holds it.
    // Which tab holds them is not known yet, so all tabs are read (0..7, stops at the first missing one).
    // kept per save for 30 days (8 tabs, one took 10.6 s at a restart); a change made here drops it
    internal const string ResponsibilitiesState = "scout-responsibilities";

    internal static async Task<List<object>> Responsibilities()
    {
        if (RestartState.Get<List<Dictionary<string, System.Text.Json.JsonElement>>>(ResponsibilitiesState, maxDays: 30) is { } kept)
            return kept.Cast<object>().ToList();
        var res = new List<object>();
        for (int tab = 0; tab < 8; tab++)
        {
            var rows = await Game.Responsibilities(tab);
            if (rows == null) break; // no such tab / no session
            foreach (var row in rows.OfType<Dictionary<string, object>>())
            {
                var name = row.GetValueOrDefault("name")?.ToString() ?? "";
                if (!(name.Contains("スカウト") || name.Contains("採用") || name.Contains("偵察") || name.Contains("視察"))) continue;
                res.Add(new Dictionary<string, object>
                {
                    ["tab"] = tab,
                    ["group"] = row.GetValueOrDefault("group"),
                    ["index"] = row.GetValueOrDefault("index"),
                    ["名前"] = name,
                    ["担当"] = row.GetValueOrDefault("holder")?.ToString(),
                    ["変更可"] = row.GetValueOrDefault("canChange"),
                });
            }
        }
        if (res.Count > 0) RestartState.Put(ResponsibilitiesState, res);
        return res;
    }

    static string Flat(object v) => Game.Flat(v);
}
