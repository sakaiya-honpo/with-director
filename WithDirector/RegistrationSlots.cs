namespace WithDirector;

// Everyone FM wants on a domestic league list has to fit on it
// (Tottenham ended with 30 players for 25 places, 22 trained abroad for 17,
// and eight left out until January). Counted as of the window's deadline: FM's registered and unregistered lists, plus
// the signings under way and our players back from loans by then, less the departures the clubs have agreed and the
// contracts that run out unrenewed (Crystal Palace: FM's list read 25 of 25, with two contracts ending and three
// loans coming back on 6/30). Over it nothing more is signed that needs a place, and the SD moves the surplus out before
// the deadline.
internal static class RegistrationSlots
{
    internal sealed record Limits(string Competition, int Max, int ForeignMax, int? ExemptAge, DateTime? Cutoff);
    internal sealed record Count(int Total, int Foreign);
    internal sealed record Option(long Id, string Name, string Group, bool HomeGrown, int Priority, double Level, double WageGbp);
    sealed record Pool(Limits Limits, List<long> Registered, List<long> Unregistered, DateTime? Deadline);

    internal const string WhyExit = "大会登録の枠を超えるので放出する";
    const string SessionsPath = "human.Club.MainTeam.SquadRegistrationComps";
    // rule numbers as FM's squad selection screen lists them (England, 2027): the list's size, the places for home-grown
    const int SizeRule = 9, HomeGrownRule = 146;

    static readonly System.Text.RegularExpressions.Regex Continental = new(@"UEFA|CONMEBOL|Libertadores|Sudamericana|Champions|\b(AFC|CAF|CONCACAF|OFC)\b");
    // 「1/1/2027の時点で20歳以下の選手の登録は必要ない」; one that also asks for years at the club can never cover a signing
    static readonly System.Text.RegularExpressions.Regex ExemptLine = new(
        @"(?:(?<date>\d{1,2}/\d{1,2}/\d{4})\s*の時点で)?\s*(?<age>\d{1,2})\s*歳以下[^\n]*登録(は必要ない|が義務付けられていない)");

    static (string Save, string Session, DateTime? Day) s_scope;
    static List<Pool> s_pools = new();
    static readonly Dictionary<(string Save, long Id), bool> s_homeGrown = new();
    static (string Save, DateTime End)? s_deadline, s_horizon; // the open window's end; the open or next one's
    static string s_logged;
    static bool s_tight;
    internal static bool DomesticTight => Current && s_tight;

    // ---------------------------------------------------------------- pure rules

    internal static bool IsHomeGrown(string status)
        => status != null && (status.StartsWith("国内で育成", StringComparison.Ordinal) || SquadRights.ClubTrained(status));

    internal static Limits ReadLimits(RegistrationEvidence.Competition competition)
    {
        if (competition?.Name == null || Continental.IsMatch(competition.Name)) return null;
        var size = competition.RuleCounts?.FirstOrDefault(rule => rule.Code == SizeRule);
        if ((size?.Limit ?? competition.Maximum) is not int max || max <= 0) return null;
        var grown = competition.RuleCounts?.FirstOrDefault(rule => rule.Code == HomeGrownRule && rule.Name == "国内で育成");
        int foreign = grown?.Limit is int least && least > 0 && least < max ? max - least : max;
        int? age = null;
        DateTime? cutoff = null;
        foreach (var line in (competition.Extra ?? "").Split('\n').Where(line => !line.Contains("在籍")))
        {
            var found = ExemptLine.Match(line);
            if (!found.Success) continue;
            age = int.Parse(found.Groups["age"].Value, System.Globalization.CultureInfo.InvariantCulture);
            if (DateTime.TryParseExact(found.Groups["date"].Value, "d/M/yyyy", System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.None, out var date)) cutoff = date;
        }
        return new(competition.Name, max, foreign, age, cutoff);
    }

    // today's age against the rule's day: past, anyone young enough today was young enough then; ahead, a year is left
    internal static bool Exempt(Limits limits, double? age, DateTime today)
        => limits.ExemptAge is int most && age is double years && years <= (limits.Cutoff > today ? most - 1 : most);

    internal static int Over(Limits limits, Count count)
        => Math.Max(0, Math.Max(count.Total - limits.Max, count.Foreign - limits.ForeignMax));

    internal static string SigningBlock(Limits limits, Count count, bool homeGrown, double? age, DateTime today)
    {
        if (Exempt(limits, age, today)) return null;
        if (count.Total + 1 > limits.Max)
            return $"{limits.Competition}の大会登録に空きがない（登録対象{count.Total}人、上限{limits.Max}人。未登録と加入予定を含む）。放出が先";
        if (count.Foreign + (homeGrown ? 0 : 1) > limits.ForeignMax)
            return $"{limits.Competition}の国外育成の登録枠に空きがない（{count.Foreign}人、上限{limits.ForeignMax}人。未登録と加入予定を含む）。放出が先";
        return null;
    }

    // who goes, in the order given, until everyone left fits; a position keeps at least its starters
    internal static List<Option> Choose(Limits limits, Count count, IEnumerable<Option> options,
        IReadOnlyDictionary<string, int> held, Func<string, int> starters)
    {
        var left = new Dictionary<string, int>(held);
        var rest = options.OrderBy(option => option.Priority).ThenBy(option => option.Level)
            .ThenByDescending(option => option.WageGbp).ToList();
        var chosen = new List<Option>();
        int total = count.Total, foreign = count.Foreign;
        while (total > limits.Max || foreign > limits.ForeignMax)
        {
            var next = rest.FirstOrDefault(option => (foreign <= limits.ForeignMax || !option.HomeGrown)
                && left.GetValueOrDefault(option.Group) - 1 >= starters(option.Group));
            if (next == null) break;
            rest.Remove(next);
            chosen.Add(next);
            left[next.Group]--;
            total--;
            if (!next.HomeGrown) foreign--;
        }
        return chosen;
    }

    // the acceptance line for a player who has to go: the usual 積極売却 line until three weeks are left, then down to
    // what the DoF's thrift still asks on the last day
    internal static double ExitRatio(double usual, int? daysLeft, double frugal)
    {
        if (daysLeft is not int days || days >= 21) return usual;
        double floor = Math.Min(usual, 0.2 + 0.2 * Math.Clamp(frugal, 0, 1));
        return floor + (usual - floor) * Math.Max(0, days) / 21.0;
    }

    // ---------------------------------------------------------------- state

    // FM's lists stay good until a player comes or goes (read again then), so no expiry by age
    static bool Current => s_scope.Save != null && (s_scope.Save, s_scope.Session) == (Ctx.SaveKey, Ctx.SaveSession)
        && s_scope.Day is DateTime read && Ctx.CurrentGameDay is DateTime today && today >= read;

    static string s_squadAtRead; // the squad's ids when FM's lists were last read
    static bool s_openAtRead;    // whether a window was open then

    static string SquadIds() => string.Join(",", SquadEval.Last.Where(player => player.Id > 0).Select(player => player.Id).OrderBy(id => id));

    internal static bool CoverKnown => Current && s_pools.Count > 0;
    internal static bool AvailableCover(long id, double? age) => Current && Ctx.CurrentGameDay is DateTime day
        && s_pools.Count > 0 && s_pools.All(pool => pool.Registered.Contains(id) || Exempt(pool.Limits, age, day) || Registrable(pool, id, day));

    // Until the lists close, one left off is put on: he plays this season unless he is one of those who go so that the
    // rest fit. FM's list as it stands in the window is not yet the season's.
    static bool Registrable(Pool pool, long id, DateTime today)
    {
        if (!WindowOpen || !(Deadline(pool) >= today)) return false;
        if (!pool.Unregistered.Contains(id) && !Changes(pool, today).Unlisted.Contains(id)) return false;
        int over = Over(pool.Limits, Tally(pool, today));
        if (over == 0) return true;
        return SquadEval.Last.Any(player => player.Id == id && !player.RegistrationExit)
            && SquadEval.Last.Count(player => player.RegistrationExit) >= over;
    }

    static DateTime? TransferDeadline => s_deadline is { } deadline && deadline.Save == Ctx.SaveKey ? deadline.End : null;

    static DateTime? Deadline(Pool pool) => pool.Deadline ?? TransferDeadline;

    // a window is open today (its last day included); outside it FM takes no transfer or loan in
    internal static bool WindowOpen => TransferDeadline is DateTime end && Ctx.CurrentGameDay is DateTime today && today <= end;

    internal static int? DaysLeft
    {
        get
        {
            if (Ctx.CurrentGameDay is not DateTime today) return null;
            if (!Current) return TransferDeadline is DateTime end && today <= end ? (end - today).Days : null;
            var next = s_pools.Select(Deadline).Where(end => end >= today).Min();
            return next is DateTime closing ? (closing - today).Days : null;
        }
    }

    static DateTime? Horizon(Pool pool, DateTime today) => pool.Deadline >= today ? pool.Deadline
        : s_horizon is { } horizon && horizon.Save == s_scope.Save && horizon.End >= today ? horizon.End : null;

    // FM's lists are read only when they can have changed: the first time, when a player came or left,
    // when a window opens or closes, and every day of a deadline's last week
    internal static async Task Refresh(bool force = false)
    {
        var scope = Ctx.Scope;
        if (scope.Save == null || scope.Day is not DateTime today) return;
        var window = await ClubContext.WindowFor(today);
        if (scope != Ctx.Scope) return;
        bool open = window is { } w && w.Start <= today && today <= w.End;
        s_deadline = open ? (scope.Save, window.Value.End) : null;
        s_horizon = window is { } ahead && today <= ahead.End ? (scope.Save, ahead.End) : null;
        string squad = SquadIds();
        if (force || !Current || s_pools.Count == 0 || s_scope.Day != today
            && (squad != s_squadAtRead || open != s_openAtRead || DaysLeft is >= 0 and <= 7))
        {
            var pools = await ReadPools(scope);
            if (scope != Ctx.Scope) return;
            if (pools == null) Log.Add("大会登録：登録の一覧を読めないため前の内容のまま");
            else
            {
                bool known = CoverKnown && open == s_openAtRead; // at the close, those still off the list no longer count
                s_pools = pools; s_scope = scope; s_squadAtRead = squad; s_openAtRead = open;
                // the needs read before FM's lists were (a restarted app) counted nobody as registered: every position
                // came out without a starter
                if (!known) { Apply(SquadEval.Last); SquadEval.NeedsAfterRegistration(); }
            }
        }
        bool tight = Current && s_pools.Any(pool => pool.Limits.ForeignMax < pool.Limits.Max
            && Tally(pool, today).Foreign >= pool.Limits.ForeignMax - 1);
        if (tight != s_tight) { s_tight = tight; Transfers.ForgetShortlist(); }
        Apply(SquadEval.Last);
    }

    static async Task<List<Pool>> ReadPools((string Save, string Session, DateTime? Day) scope)
    {
        var top = await Game.Probe(new[] { SessionsPath }, timeout: 4);
        if (top.GetValueOrDefault(SessionsPath) is not List<object> sessions) return null;
        var pools = new List<Pool>();
        for (int i = 0; i < sessions.Count; i++)
        {
            if (sessions[i] is string listed && await RegistrationEvidence.WithoutCompetition(i, listed)) continue; // no limits to keep
            string entry = $"djpq.slots{Guid.NewGuid():N}";
            string[] fields = { "Competition.Name", "SquadSelectionRules", "ExtraSquadRules", "MaxSquadSize",
                "RegisteredPlayersCount", "RegisteredPlayers", "UnregisteredPlayers", "DeadlineDate" };
            var row = await Game.Probe(fields.Select(field => $"{entry}.{field}").Prepend(entry),
                new() { new() { name = entry, from = SessionsPath, index = i } }, 4);
            if (scope != Ctx.Scope || sessions[i] is not string reference || row.GetValueOrDefault(entry) as string != reference) return null;
            var competition = RegistrationEvidence.ReadCompetition(
                fields.ToDictionary(field => field, field => row.GetValueOrDefault($"{entry}.{field}")), null);
            if (ReadLimits(competition) is not { } limits) continue;
            if (competition.RegisteredIds == null || competition.UnregisteredIds == null) return null;
            var pool = new Pool(limits, competition.RegisteredIds.ToList(), competition.UnregisteredIds.ToList(), competition.DeadlineDate);
            long rule = OfferPolicy.TransferActivityId(reference, "2052146000");
            if (!await ReadHomeGrown(scope, i, rule, "RegisteredPlayers", row.GetValueOrDefault($"{entry}.RegisteredPlayers"))
                || !await ReadHomeGrown(scope, i, rule, "UnregisteredPlayers", row.GetValueOrDefault($"{entry}.UnregisteredPlayers")))
                return null;
            pools.Add(pool);
        }
        return pools;
    }

    // where each player on a list was trained: from the squad data or the candidate reading, else asked once per player
    static async Task<bool> ReadHomeGrown((string Save, string Session, DateTime? Day) scope, int session, long rule,
        string field, object value)
    {
        if (value is not List<object> list) return false;
        for (int i = 0; i < list.Count; i++)
        {
            long id = Planner.Id(list[i] as string);
            if (id <= 0 || s_homeGrown.ContainsKey((scope.Save, id))) continue;
            string status = KnownTraining(id);
            if (status == null)
            {
                if (rule is not (> 0 and <= int.MaxValue)) return false;
                string root = $"djpq.slotsperson{Guid.NewGuid():N}", entry = root + ".Registration", person = root + ".Person";
                var read = await Game.Probe(new[] { person, person + ".HomeGrownStatusText" }, new()
                {
                    new() { name = root + ".Team", from = "human.Club.MainTeam" },
                    new() { name = root + ".PlayerSquadSelectionValue", value = (int)rule },
                    new() { name = entry, from = SessionsPath, index = session },
                    new() { name = person, from = entry + "." + field, index = i },
                }, 4);
                if (scope != Ctx.Scope || read.GetValueOrDefault(person) as string != list[i] as string) return false;
                status = read.GetValueOrDefault(person + ".HomeGrownStatusText") as string;
                if (status == null) continue; // counted as trained abroad until FM answers
            }
            s_homeGrown[(scope.Save, id)] = IsHomeGrown(status);
        }
        return true;
    }

    // from the squad data or the candidate reading
    static string KnownTraining(long id)
    {
        var player = SquadEval.Last.FirstOrDefault(row => row.Id == id);
        string status = player == null ? null
            : Ctx.SquadRaw?.FirstOrDefault(row => row.GetValueOrDefault("Name") as string == player.Name)?.GetValueOrDefault("homegrownstatustext") as string;
        return status ?? Transfers.Stored(id)?.Homegrown;
    }

    static bool HomeGrown(long id)
        => s_homeGrown.TryGetValue((s_scope.Save, id), out var grown) ? grown : IsHomeGrown(KnownTraining(id));

    static IEnumerable<long> Incoming(DateTime deadline) => Negotiation.PursuedIds().Concat(LoanBids.PursuedIds())
        .Concat(FreeSignings.PursuedIds(deadline)).Distinct();

    // FM keeps last season's list, with last season's age line, into the new window (Crystal Palace: 「1/1/2026の
    // 時点で20歳以下」 for a window closing): a player young enough then and not now is on no list yet
    internal static bool LastSeasons(Limits limits, DateTime deadline) => limits.Cutoff is DateTime cutoff && cutoff < deadline.AddMonths(-18);

    // by the deadline: on FM's list but gone (contract over, the SD not renewing); not on it but ours to register: back
    // from a loan by then, or (on last season's list) in the squad and over the age now
    static (HashSet<long> Leaving, HashSet<long> Returning, HashSet<long> Unlisted) Changes(Pool pool, DateTime today)
    {
        var leaving = new HashSet<long>();
        var returning = new HashSet<long>();
        var unlisted = new HashSet<long>();
        if (Horizon(pool, today) is not DateTime endDate) return (leaving, returning, unlisted);
        bool old = LastSeasons(pool.Limits, endDate);
        foreach (var player in SquadEval.Last.Where(player => player.Id > 0 && !Departures.Gone(player.Id)))
        {
            bool expires = ContractRadar.End(player) is DateTime end && end <= endDate;
            if (pool.Registered.Contains(player.Id) || pool.Unregistered.Contains(player.Id))
            {
                if (expires && ContractRadar.NotRenewing(player)) leaving.Add(player.Id);
                continue;
            }
            if (expires && !ContractRadar.Renewing(player) || Exempt(pool.Limits, player.Age, today)) continue;
            if (LoanReview.StillOnLoan(player.Id))
            {
                if (LoanReview.LoanEnd(player.Id) is DateTime back && back <= endDate) returning.Add(player.Id);
            }
            else if (old) unlisted.Add(player.Id);
        }
        return (leaving, returning, unlisted);
    }

    // Reserve and youth players put on the list to fill it up give their places to anyone of the first team: they push
    // nobody out and keep nobody from signing.
    static HashSet<long> Fillers(Pool pool)
    {
        if (!SquadEval.Fresh) return new();
        var known = SquadEval.Last.Select(player => player.Id).Concat(Negotiation.PursuedIds()).Concat(LoanBids.PursuedIds()).ToHashSet();
        return pool.Registered.Concat(pool.Unregistered).Where(id => !known.Contains(id)).ToHashSet();
    }

    static Count Tally(Pool pool, DateTime today, long excludingIncoming = 0)
    {
        var (leaving, returning, unlisted) = Changes(pool, today);
        var fillers = Fillers(pool);
        var members = pool.Registered.Concat(pool.Unregistered).Where(id => !fillers.Contains(id)).Concat(returning).Concat(unlisted)
            .Where(id => !Departures.Gone(id) && !leaving.Contains(id)).ToHashSet();
        int total = members.Count, foreign = members.Count(id => !HomeGrown(id));
        foreach (long id in Incoming(Horizon(pool, today) ?? today).Where(id => id > 0 && id != excludingIncoming && !members.Contains(id)
            && !pool.Registered.Contains(id) && !pool.Unregistered.Contains(id)))
        {
            var player = Transfers.Stored(id);
            if (Exempt(pool.Limits, player?.Age, today)) continue;
            total++;
            if (!IsHomeGrown(player?.Homegrown)) foreign++;
        }
        return new(total, foreign);
    }

    internal static string DeadlineSigningBlock(long id, Verdict.Candidate candidate = null, DateTime? joining = null)
    {
        if (DaysLeft != 0 || Ctx.CurrentGameDay is not DateTime today || joining > today) return null;
        if (!Current) return "登録締切日：FMの登録枠を確認できないため獲得を保留";
        candidate ??= Transfers.Stored(id);
        foreach (var pool in s_pools.Where(pool => Deadline(pool) == today))
        {
            if (pool.Registered.Contains(id) || pool.Unregistered.Contains(id)) continue;
            if (SigningBlock(pool.Limits, Tally(pool, today, id), HomeGrown(id) || IsHomeGrown(candidate?.Homegrown),
                    candidate?.Age, today) is string reason) return $"登録締切日：{reason}";
        }
        return null;
    }

    internal static bool DeadlineOver => DaysLeft == 0 && Current && Ctx.CurrentGameDay is DateTime today
        && s_pools.Any(pool => Deadline(pool) == today && Over(pool.Limits, Tally(pool, today)) > 0);

    // ---------------------------------------------------------------- the surplus

    static int Priority(SquadEval.Player player)
    {
        string stance = Settings.Current.SaleStance(player.Id);
        if (stance == SquadEval.StanceProtect) return -1;
        if (stance == SquadEval.StanceSell) return 0;
        if (player.ClubListed) return 1;
        // just arrived, or not rated by the coaches yet: not the one to go
        if (player.Level <= 0 || Ctx.CurrentGameDay is DateTime today && NewSignings.Joined(player.Id) is DateTime joined
                && (today - joined).TotalDays < 180) return -1;
        int order = player.SellClass switch
        {
            "積極売却" => 2, "売却推奨" => 3, "レンタル優先" => 4,
            "高額なら売却" => player.Role == "余剰" ? 4 : player.Role == "控え" ? 5 : 7,
            _ => -1,
        };
        // the team planner first: one in this season's planner goes only when nobody outside it can
        return order < 0 ? order : order + (SquadEval.InPlanner(player.Id) ? 10 : 0)
            + (SquadRights.Premium(player) > 0 ? (SquadRights.Trained(player) ? 8 : 3) : 0);
    }

    // the players who have to go are put on 積極売却; recomputed whenever the lists or the departures change
    internal static void Apply(List<SquadEval.Player> squad)
    {
        SquadEval.ProtectGoalkeepers(squad, Planner.GoalkeeperOrder, id => Departures.Gone(id) || LoanReview.StillOnLoan(id));
        foreach (var player in squad)
        {
            player.RegistrationExit = false;
            player.Why.Remove(WhyExit);
            SquadEval.ApplyStance(player);
        }
        foreach (var (_, chosen) in Exits(squad))
            foreach (var option in chosen)
            {
                if (squad.FirstOrDefault(player => player.Id == option.Id) is not { RegistrationExit: false } player) continue;
                player.RegistrationExit = true;
                player.Why.Add(WhyExit);
                SquadEval.ApplyStance(player);
            }
    }

    static List<(Pool Pool, List<Option> Chosen)> Exits(List<SquadEval.Player> squad)
    {
        var result = new List<(Pool, List<Option>)>();
        if (!Current || Ctx.CurrentGameDay is not DateTime today) return result;
        foreach (var pool in s_pools)
        {
            var count = Tally(pool, today);
            if (Over(pool.Limits, count) == 0) continue;
            var (leaving, returning, unlisted) = Changes(pool, today);
            var staying = squad.Where(player => player.Id > 0 && !Departures.Gone(player.Id) && !leaving.Contains(player.Id)
                && (returning.Contains(player.Id) || !LoanReview.StillOnLoan(player.Id))).ToList();
            var held = staying.GroupBy(player => player.Group).ToDictionary(group => group.Key, group => group.Count());
            var options = staying.Where(player => (pool.Registered.Contains(player.Id) || pool.Unregistered.Contains(player.Id)
                    || returning.Contains(player.Id) || unlisted.Contains(player.Id)) && !SquadEval.SaleProtected(player))
                .Select(player => new Option(player.Id, player.Name, player.Group, HomeGrown(player.Id), Priority(player), player.Level, player.WageGbp))
                .Where(option => option.Priority >= 0);
            result.Add((pool, Choose(pool.Limits, count, options, held,
                group => group == "GK" ? SquadEval.MinimumGoalkeepers : SquadEval.StartersIn(group))));
        }
        return result;
    }

    // the state of each list for the window plan, and the log when it changes
    internal static List<WindowPlan.Row> Report()
    {
        var rows = new List<WindowPlan.Row>();
        if (!Current || Ctx.CurrentGameDay is not DateTime today) return rows;
        var exits = Exits(SquadEval.Last);
        if (SquadRights.Current.Planning)
        {
            int domestic = SquadEval.Last.Count(p => p.IsLoanIn == false && !Departures.Gone(p.Id) && !SquadRights.Away(p)
                && IsHomeGrown(SquadRights.Training(p)) && !SquadRights.Trained(p));
            var trained = SquadRights.TrainedPlayers();
            var present = trained.Where(p => !SquadRights.Away(p)).ToList();
            var away = trained.Where(SquadRights.Away).ToList();
            rows.Add(new("登録", SquadRights.Current.Cup ?? "欧州大会への備え",
                $"国内育成のみ{domestic}人、自クラブ育成{present.Count}人（別途貸出{away.Count}人）",
                $"編成目安{SquadRights.Current.Target}人。登録資格・免除は別途判定。在籍 {string.Join("、", present.Select(p => p.Name))}"
                + (away.Count > 0 ? $"。貸出中 {string.Join("、", away.Select(p => p.Name))}" : "")));
        }
        foreach (var pool in s_pools)
        {
            var count = Tally(pool, today);
            int over = Over(pool.Limits, count);
            var names = exits.Where(row => row.Pool == pool).SelectMany(row => row.Chosen).Select(option => option.Name).ToList();
            string course = over == 0 ? "全員登録できる" : $"あと{over}人の放出が必要";
            var (leaving, returning, unlisted) = Changes(pool, today);
            string Who(HashSet<long> ids) => string.Join("、", SquadEval.Last.Where(player => ids.Contains(player.Id)).Select(player => player.Name));
            string reason = (Horizon(pool, today) is DateTime end ? $"締切{end:yyyy/M/d}の時点で" : "")
                + $"登録対象{count.Total}人（上限{pool.Limits.Max}人）、うち国外育成{count.Foreign}人（上限{pool.Limits.ForeignMax}人）。"
                + "未登録と加入予定を含み、合意済みの放出を除く"
                + (Fillers(pool).Count is > 0 and var fillers ? $"。一覧にいるトップチーム外の{fillers}人は入れ替えられるので数えない" : "")
                + (returning.Count > 0 ? $"。貸出から戻る{returning.Count}人（{Who(returning)}）を含む" : "")
                + (unlisted.Count > 0 ? $"。FMの一覧は昨季のままなので、今季から登録の要る{unlisted.Count}人（{Who(unlisted)}）を足す" : "")
                + (leaving.Count > 0 ? $"。満了で退団する{leaving.Count}人（{Who(leaving)}）を除く" : "")
                + (pool.Unregistered.Count > 0 ? $"。FMで未登録{pool.Unregistered.Count}人" : "")
                + (over == 0 ? "" : $"。放出する選手：{(names.Count > 0 ? string.Join("、", names) : "選べる選手がいない")}"
                    + (names.Count < over ? "。足りない分は監督の判断が必要" : "")
                    + "。締切に向けて放出・貸出で調整する");
            rows.Add(new("登録", pool.Limits.Competition, course, reason));
            string line = $"大会登録：{pool.Limits.Competition}：{course}。{reason}"
                + (over > 0 && Deadline(pool) is DateTime deadline && (deadline - today).Days is >= 0 and <= 7
                    ? $"。締切まであと{(deadline - today).Days}日" : "");
            // the log and the ledger only while a window is open (closed-window rows)
            if (!WindowOpen || line == s_logged) continue;
            s_logged = line;
            Log.Add(line);
            if (!Game.ReadOnly && Ctx.SaveKey is string save)
                NegotiationLog.Record(save, today, "registration:" + pool.Limits.Competition, "大会登録", "大会登録", course, reason);
        }
        return rows;
    }

    internal static void Reset()
    {
        s_scope = default;
        s_pools = new();
        s_tight = false;
        s_deadline = null;
        s_horizon = null;
        s_logged = null;
        s_squadAtRead = null;
    }
}
