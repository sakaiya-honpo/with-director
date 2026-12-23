namespace WithDirector;

// The positions the planner shows as 要補強 get their own focus: one position each
// (a focus with every position picked found nobody; several positions at once are not verified).
// Every position in need gets one: they have no slot limit.
internal static partial class Scouting
{
    // Only a missing starter takes FM's top priority. Cover uses standard priority.
    // the name tells them apart, so a focus whose season changed is made again
    internal static int NeedScoutCount(int priority) => priority == 0 ? 2 : 1;
    internal sealed record NeedTarget(int Posi, string Position, string Why, bool Later = false, bool Covered = false)
    {
        internal string Name => Trim25((Later ? "来季補強 " : Covered ? "控え補強 " : "要補強 ") + Position);
        internal int Priority => Later || Covered ? 1 : 0;
        internal string PriorityText => Later ? "スタンダード" : Covered ? "優先" : "最優先";
        internal int Key => Posi | (Later ? 1 << 30 : Covered ? 1 << 29 : 0); // a season or priority change is a new need for the check
    }

    // a group the plan names without a planner position (a starter or depth shortfall, a departure: AM, ST
    // got no focus): the positions of this season's planner slots of that group, else the group's own
    static readonly Dictionary<string, string[]> GroupPositions = new()
    {
        ["GK"] = new[] { "ゴールキーパー" }, ["CB"] = new[] { "センターバック" }, ["FB"] = new[] { "右サイドバック", "左サイドバック" },
        ["DM"] = new[] { "守備的ミッドフィルダー" }, ["CM"] = new[] { "セントラルミッドフィルダー" },
        ["AM"] = new[] { "攻撃的ミッドフィルダー" }, ["W"] = new[] { "右ウイング", "左ウイング" }, ["ST"] = new[] { "ストライカー" },
    };

    static IEnumerable<string> PositionsOf(string group)
    {
        group = Transfers.NormalizeOfferGroup(group);
        var slots = Planner.Has ? Planner.Slots.Where(slot => slot.Season == 0 && Transfers.NormalizeOfferGroup(slot.Group) == group)
            .Select(slot => Planner.BasePosition(slot.Position)).Where(PositionBits.ContainsKey).Distinct().ToList() : new List<string>();
        return slots.Count > 0 ? slots : GroupPositions.GetValueOrDefault(group ?? "") ?? Array.Empty<string>();
    }

    // The position bits of the focus editor (the plugin's table; GK 1, AM (C) 8192 and ST 16384 checked in the game).
    // The planner gives each slot its own bit: a focus is made only when it agrees with this table for the slot's name.
    static readonly Dictionary<string, int> PositionBits = new()
    {
        ["ゴールキーパー"] = 1, ["右サイドバック"] = 4, ["左サイドバック"] = 8, ["センターバック"] = 16,
        ["右ウイングバック"] = 32, ["左ウイングバック"] = 64, ["右ウィングバック"] = 32, ["左ウィングバック"] = 64, ["守備的ミッドフィルダー"] = 128,
        ["右サイドハーフ"] = 256, ["左サイドハーフ"] = 512, ["右ミッドフィルダー"] = 256, ["左ミッドフィルダー"] = 512,
        ["セントラルミッドフィルダー"] = 1024, ["右ウィング"] = 2048, ["右ウイング"] = 2048, ["左ウィング"] = 4096,
        ["左ウイング"] = 4096, ["攻撃的ミッドフィルダー"] = 8192, ["フォワード"] = 16384, ["ストライカー"] = 16384,
    };

    // One target per position, this season first, then the next ones; in a season an empty slot comes first.
    internal static List<NeedTarget> NeedTargets(IEnumerable<SquadEval.Need> needs, Action<string> progress = null)
    {
        var targets = new List<NeedTarget>();
        foreach (var need in needs.OrderBy(n => n.SeasonIndex).ThenByDescending(n => n.TopPriority).ThenByDescending(n => n.Vacant))
        {
            bool later = need.SeasonIndex > 0;
            if (need.Position == null)
            {
                foreach (var position in PositionsOf(need.Group))
                    if (targets.All(t => t.Posi != PositionBits[position])) targets.Add(new(PositionBits[position], position, need.Text, later, !later && !need.TopPriority));
                continue;
            }
            string basePosition = Planner.BasePosition(need.Position);
            // the planner can add a flag above the position bits (センターバック came as 2097168 = 2097152 + 16, Leverkusen):
            // the slot agrees when its value holds the position's bit
            if (!PositionBits.TryGetValue(basePosition, out int bit) || (need.Posi & bit) == 0)
            {
                progress?.Invoke($"要補強フォーカス：{need.Position}はポジションの番号を照合できないため作らない（プランナー{need.Posi}）");
                continue;
            }
            // the highest priority at each position wins
            if (targets.All(t => t.Posi != bit)) targets.Add(new(bit, basePosition, need.Text, later, !later && !need.TopPriority));
        }
        return targets;
    }

    // The conditions of a need focus, raised when they change so that the open ones are made again once.
    // 2: no age range and no area (a position focus needs neither)
    // 3: separate the automatic star requirements for cover from starter and future needs.
    // 4: cover requires current ability of at least 2.5 stars.
    // 5: starter CA 3, cover CA 2.5, no PA screening for any automatic need.
    const int NeedFocusRule = 5;
    internal static bool NeedsStarUpdate(int previousRule) => previousRule < NeedFocusRule;
    internal static bool NeedRulePending(string save) => Settings.Current.conditionMode != "manual"
        && NeedsStarUpdate(Settings.Current.needFocusRuleBySave.GetValueOrDefault(save))
        && (Settings.Current.NeedFocusIds(save).Count > 0 || Settings.Current.oldNeedFocusIdsBySave.ContainsKey(save));

    // The plugin keeps whatever areas the draft still holds when none are given (a failed or dry run leaves them):
    // only an empty draft makes a focus without an area.
    static async Task<bool> DraftHasNoArea()
    {
        const string path = "human.ScoutingInfo.NewRecruitmentFocus.AreaCount";
        var (reply, _) = await Game.Rpc(new { op = "read", timeout = 5, paths = new[] { path } });
        return (reply.FirstOrDefault() as Dictionary<string, object>)?.GetValueOrDefault(path) is 0d;
    }

    // Makes the missing need focuses (the ids are remembered per save). False when one could not be made.
    static async Task<bool> CreateNeedFocuses(State s, string save, DateTime day, List<NeedTarget> wanted, Dictionary<int, long> made,
        List<string> done, Action<string> progress)
    {
        // a need focus made for the other season (its name differs) is completed and made again at the right priority
        var openNow = await FocusRebuild.ReadOpen(requireComplete: true);
        if (openNow == null || Ctx.SaveKey != save || Ctx.CurrentGameDay != day) return false;
        var previous = Settings.Current.oldNeedFocusIdsBySave.GetValueOrDefault(save);
        int previousRule = Settings.Current.needFocusRuleBySave.GetValueOrDefault(save);
        bool Old(long id) => Settings.Current.conditionMode != "manual"
            && NeedsStarUpdate(previousRule)
            && previous?.Contains(id) == true && Settings.Current.Managed.Contains(id);
        if (wanted.All(t => made.TryGetValue(t.Posi, out var id) && !Old(id)
            && openNow.Any(o => o.Id == id && FocusNames.Same(o.Name, t.Name)))) return true;
        var rules = await FocusRules.Decide();
        if (!rules.Valid || Ctx.SaveKey != save || Ctx.CurrentGameDay != day)
        {
            progress("要補強フォーカス：条件を再確認するまで既存の設定を維持。" + string.Join("／", rules.Why));
            return false;
        }
        bool ok = true;
        var load = new Dictionary<string, int>(s.OpenScoutLoad);
        foreach (var target in wanted)
        {
            bool exists = made.TryGetValue(target.Posi, out long id);
            var focus = exists ? openNow.FirstOrDefault(o => o.Id == id) : null;
            if (exists && focus == null) return false;
            bool revise = exists && Old(id);
            if (exists && !revise && FocusNames.Same(focus.Name, target.Name)) continue;
            // the least loaded scout, the one who knows the home country best among them
            int required = NeedScoutCount(target.Priority);
            var chosen = s.Scouts.OrderBy(x => load.GetValueOrDefault(x.Name)).ThenByDescending(x => x.Of(s.Nation))
                .Select(x => x.Name).Where(n => !string.IsNullOrWhiteSpace(n)).Distinct().Take(required).ToArray();
            if (chosen.Length < required)
            {
                progress($"{target.Name}：{target.PriorityText}に必要なスカウト{required}人を確保できないため保留");
                ok = false;
                continue;
            }
            if (exists)
            {
                if (Game.ReadOnly || !Settings.Current.autoFocus || !Settings.Current.Managed.Contains(id)
                    || !await DraftHasNoArea() || !await Ctx.Load() || Ctx.SaveKey != save || Ctx.CurrentGameDay != day) return false;
                await Game.Rpc(new { op = "event", id = "00000035", target = "human.ScoutingInfo", data = (int)id }, new { op = "wait", ms = 600 });
                var after = await FocusRebuild.ReadOpen(requireComplete: true);
                if (after == null || Ctx.SaveKey != save || Ctx.CurrentGameDay != day || after.Any(o => o.Id == id))
                {
                    progress($"{target.Name}：旧フォーカスの完了を確認できないため重複作成を保留");
                    return false;
                }
                made.Remove(target.Posi);
                Settings.Current.Managed.Remove(id);
                Settings.Save();
                progress($"{focus.Name}：{(revise ? "能力の検索条件が変わった" : "補強の優先度が変わった")}ため{target.PriorityText}で作り直す");
                openNow = after;
            }
            var before = openNow.Select(o => o.Id).ToHashSet();
            var t = FocusRules.NeedStars(rules.Template.ability, rules.Template.potential, target.Covered, rules.Manual, target.Later);
            string pa = rules.Manual ? $"★{t.potential}" : "不問";
            progress($"{target.Name}（{target.PriorityText}）現能力★{t.ability}・潜在{pa}で作成中…");
            if (!await DraftHasNoArea())
            {
                progress($"{target.Name}：作成の下書きに地域が残っているか確認できないので作らない");
                return false;
            }
            if (Game.ReadOnly || !Settings.Current.autoFocus || Ctx.SaveKey != save || Ctx.CurrentGameDay != day) return false;
            var result = await Game.CreateFocus(new
            {
                posi = new[] { target.Posi }, anyPosition = false, minAge = 15, maxAge = 50, // the full range: no age limit
                t.ability, t.potential, priority = target.Priority, // 先発不足のみ最優先
                includeScouted = true, name = target.Name, // no areas
                scouts = chosen,
            });
            // the plugin's log ends with the draft's own filter text: it names the position FM took
            done.Add($"{target.Name}（{target.Why}）：{result}"); progress(done[^1]);
            if (result?.Contains("create ok", StringComparison.Ordinal) != true) return false;
            foreach (var name in chosen) load[name] = load.GetValueOrDefault(name) + 1;
            // FM lists a new focus a few seconds late (seen): wait for it, else it is taken in by its name
            // at the next check
            for (int attempt = 0; attempt < 5 && !made.ContainsKey(target.Posi); attempt++)
            {
                if (attempt > 0) await Task.Delay(1000);
                openNow = await FocusRebuild.ReadOpen(requireComplete: true);
                if (openNow == null || Ctx.SaveKey != save || Ctx.CurrentGameDay != day) return false;
                var added = openNow.Where(o => !before.Contains(o.Id)).ToList();
                if ((added.FirstOrDefault(o => FocusNames.Same(o.Name, target.Name)) ?? (added.Count == 1 ? added[0] : null)) is { } mine)
                    Take(made, target.Posi, mine.Id);
            }
            if (!made.ContainsKey(target.Posi)) return false;
        }
        return ok;
    }

    // The market plan beside the need focuses: their leagues do not count as covered.
    internal static List<PlanRow> MarketPlan(State s, List<FocusRebuild.Open> open, ICollection<long> needIds)
    {
        s.OpenFocusAreas = open.Where(o => !needIds.Contains(o.Id) && !string.IsNullOrWhiteSpace(o.Areas))
            .SelectMany(o => IsNamedFocus(o) ? new[] { o.Name }
                : o.Areas.Split(new[] { '、', ',', '/' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            .ToList();
        return Plan(s);
    }

    static async Task<bool> StaffAtFullCapacity()
    {
        const string path = "human.ScoutingInfo.IsStaffAtFullCapacity";
        var (reply, _) = await Game.Rpc(new { op = "read", timeout = 10, paths = new[] { path } });
        return (reply.FirstOrDefault() as Dictionary<string, object>)?.GetValueOrDefault(path) is true;
    }

    // the app's market focuses the plan no longer carries
    // (not the condition and need focuses, which have no area, nor the single cups and youth ones: Consolidate's)
    internal static List<FocusRebuild.Open> PastPlan(IEnumerable<FocusRebuild.Open> open, List<PlanRow> plan, ICollection<long> needIds)
        => open.Where(o => Settings.Current.Managed.Contains(o.Id) && !needIds.Contains(o.Id) && !string.IsNullOrWhiteSpace(o.Areas)
            && !(o.Name ?? "").StartsWith("市場 ") && !IsNeedFocusName(o.Name)
            && !IsSingleCup(o) && !IsSingleYouth(o)
            && (!IsNamedFocus(o) || Ctx.MultiCountryAreas)
            && !plan.Any(r => r.InPlan && Covers(IsNamedFocus(o) ? o.Name : o.Areas, r))).ToList();

    static void Take(Dictionary<int, long> made, int posi, long id)
    {
        made[posi] = id;
        if (!Settings.Current.Managed.Contains(id)) Settings.Current.Managed.Add(id);
        Settings.Save();
    }

    // an open focus named 「要補強 〜」 is one the app made (its id was not seen at the time): record it
    internal static bool IsNeedFocusName(string name)
        => name != null && (name.StartsWith("要補強 ", StringComparison.Ordinal) || name.StartsWith("来季補強 ", StringComparison.Ordinal)
            || name.StartsWith("控え補強 ", StringComparison.Ordinal));

    // the position a need focus was made for, by its name (0 = none)
    internal static int NeedFocusPosi(string name)
    {
        foreach (var (position, bit) in PositionBits)
            if (name == new NeedTarget(bit, position, null).Name || name == new NeedTarget(bit, position, null, true).Name
                || name == new NeedTarget(bit, position, null, Covered: true).Name) return bit;
        return 0;
    }

    static void AdoptNeedFocuses(IEnumerable<FocusRebuild.Open> open, Dictionary<int, long> made, Action<string> progress)
    {
        var list = open.ToList();
        foreach (var (position, bit) in PositionBits)
        {
            if (made.TryGetValue(bit, out long known) && list.Any(o => o.Id == known)) continue;
            string now = new NeedTarget(bit, position, null).Name, later = new NeedTarget(bit, position, null, true).Name,
                covered = new NeedTarget(bit, position, null, Covered: true).Name;
            if (list.FirstOrDefault(o => o.Name == now || o.Name == later || o.Name == covered) is not { } found) continue;
            string name = found.Name;
            Take(made, bit, found.Id);
            progress($"要補強フォーカスを確認：{name}（#{found.Id}）");
        }
    }
}
