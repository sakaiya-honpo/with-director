namespace WithDirector;

// B: the DoF makes offers for the targets the scouts recommend, on the game's own default terms.
// The negotiation is opened by its identity (see SessionRef), given the DoF's own terms, then sent.
// Candidates: the scouting centre's players, judged by the verdict engine; only 獲る, only for groups the planner needs.
// The final decision on a deal stays with the setting (the manager by default) — the game asks him when it is agreed.
internal static partial class Transfers
{
    internal sealed class Target
    {
        public string Ref, ClubRef, From; public Verdict.Candidate Player; public Verdict.Result Verdict; public double Score;
        public bool InquiryOnly;
        public override string ToString() => string.Join("　", new[]
        {
            $"{Player.Name}（{Player.Club}、{Player.Age}歳、{Player.Position}）{Verdict.Verdict}：{Verdict.Reason}　評価{Player.Grade ?? "?"}　知識{Player.KnowledgeText}　週給£{Player.WageGbp:N0}　総保有{WithDirector.Verdict.Tco(Player, Player.ValueHi ?? 0):N0}［{From}］",
            WithDirector.Verdict.ContractRoute(Player, Ctx.CurrentGameDay),
            WithDirector.Verdict.InjuryInformation(Player),
            WithDirector.Verdict.PersonalityInformation(Player),
            WithDirector.Verdict.AdaptationInformation(Player),
        }.Where(value => value != null));
    }

    internal const string CentreList = "human.Club.MainTeam.Manager.ScoutingCentreActions.Players";
    const string CentreFilter = "human.Club.MainTeam.Manager.ScoutingCentreActions.ScoutingCentreFilterSelection";
    const string RecommendedPool = "RecommendedPlayerPool";

    // The DoF's shortlist is made once a week:
    // in between, the daily offers and the list use the same candidates. Weekly in a transfer window too;
    // a changed need drops the list at once (ForgetShortlist).
    // Once a game month: the list is what the plan is drawn from.
    static bool ShortlistCurrent(DateTime made, DateTime day) => day >= made && WindowPlan.SameMonth(made, day);
    static readonly SemaphoreSlim s_shortlistGate = new(1, 1);
    static (string Save, string Session, DateTime Day, int Max, List<Target> Targets) s_shortlist;

    internal static IReadOnlyList<Target> CachedCandidates()
        => (s_shortlist.Save, s_shortlist.Session) == (Ctx.SaveKey, Ctx.SaveSession) && Ctx.CurrentGameDay is DateTime day
            && ShortlistCurrent(s_shortlist.Day, day) && s_shortlist.Targets != null
            ? s_shortlist.Targets.Where(target => !target.InquiryOnly).ToList() : Array.Empty<Target>();

    internal static async Task<List<Target>> Candidates(int max = 80, Func<bool> interrupted = null)
    {
        // The acquisition view and the offer round can ask for the shortlist at the same time.
        await s_shortlistGate.WaitAsync();
        try
        {
            if (interrupted?.Invoke() == true || !await Ctx.Load() || Ctx.SaveKey is not string save || Ctx.SaveSession is not string session
                || Ctx.CurrentGameDay is not DateTime day) return new();
            var scope = Ctx.Scope;
            if (!SquadEval.AbilitiesReady) return CachedCandidates().ToList();
            SquadEval.NeedsAfterSignings();
            if ((s_shortlist.Save, s_shortlist.Session) == (save, session) && s_shortlist.Max == max && ShortlistCurrent(s_shortlist.Day, day))
                return scope == Ctx.Scope ? s_shortlist.Targets : new();
            if (scope != Ctx.Scope) return new();
            var fresh = await ReadCandidates(max, save, session, day, interrupted);
            if (fresh == null || !await Ctx.Load() || scope != Ctx.Scope || !SquadEval.AbilitiesReady) return new();
            s_shortlist = (save, session, day, max, fresh);
            return fresh;
        }
        finally { s_shortlistGate.Release(); }
    }

    // One player the SD has to judge outside the shortlist (an agreement made outside the app): the shortlist's reading,
    // else the saved scouting report, else who he is from FM. References are those of the loaded game.
    internal static async Task<Target> TargetFor(long playerId)
    {
        if (playerId <= 0 || Ctx.SaveKey is not string save || Ctx.SaveSession is not string session) return null;
        long context = OfferPolicy.TransferActivityId(session, "1198877028");
        if (context <= 0) return null;
        var listed = CachedCandidates().FirstOrDefault(target => Planner.Id(target.Ref) == playerId);
        if (listed != null) return listed;
        string body = $"825307168:28,1198877028:{context},1685218662:{playerId}", reference = $"PersonReference[{body}]";
        LoadReads(save);
        if (s_read.TryGetValue((save, playerId), out var known) && known.Player?.Name != null && known.Dropped == null)
        {
            known.Player.PlayerRef = reference;
            return Judged(known.Player, "合意の引き継ぎ");
        }
        var (read, _) = await Game.Rpc(new { op = "var", name = "sdOne", refText = body },
            new { op = "read", timeout = 5, paths = new[] { "@sdOne.Name", "@sdOne.Age", "@sdOne.BestPositionShortString" } });
        var values = read.LastOrDefault() as Dictionary<string, object>;
        if (values?.GetValueOrDefault("@sdOne.Name") is not string name
            || values.GetValueOrDefault("@sdOne.BestPositionShortString") is not string position) return null;
        return InquiryTarget(new Verdict.Candidate
        {
            PlayerRef = reference, Name = name, Position = position, Age = values.GetValueOrDefault("@sdOne.Age") as double?,
        }, "合意の引き継ぎ", "スカウト報告がない");
    }

    static async Task<List<Target>> ReadCandidates(int max, string save, string session, DateTime day, Func<bool> interrupted)
    {
        var (rows, _) = await Game.Rpc(new
        {
            op = "read", timeout = 5, paths = new[] { CentreList, CentreFilter, FocusRebuild.FocusList },
        });
        if (rows.FirstOrDefault() is not Dictionary<string, object> snapshot) return null;
        var filter = (snapshot.GetValueOrDefault(CentreFilter) as Dictionary<string, object>)?.GetValueOrDefault("qvJ6") as string ?? "?";
        var centre = snapshot.GetValueOrDefault(CentreList) as List<object> ?? new();
        var focuses = snapshot.GetValueOrDefault(FocusRebuild.FocusList) as List<object> ?? new();
        var candidates = new Dictionary<long, (List<Game.Var> Vars, string Player, string Reference, List<string> Sources)>();
        string run = $"djpq.targets{Guid.NewGuid():N}";
        long context = OfferPolicy.TransferActivityId(session, "1198877028");
        if (context <= 0) return null;

        void Add(object reference, string prefix, string list, int index, string source, int? focusIndex = null)
        {
            if (reference is not string person || !person.StartsWith("PersonReference[", StringComparison.Ordinal)
                || OfferPolicy.TransferActivityId(person, "1198877028") != context) return;
            long id = Planner.Id(person);
            if (id <= 0) return;
            if (candidates.TryGetValue(id, out var existing))
            {
                if (!existing.Sources.Contains(source)) existing.Sources.Add(source);
                return;
            }

            var vars = new List<Game.Var> { new() { name = prefix + ".Team", from = "human.Club.MainTeam" } };
            if (focusIndex.HasValue)
                vars.Add(new() { name = prefix + ".Focus", from = FocusRebuild.FocusList, index = focusIndex.Value });
            string player = prefix + ".Player";
            vars.Add(new() { name = player, from = list, index = index });
            candidates.Add(id, (vars, player, person, new List<string> { source }));
        }

        for (int i = 0; i < Math.Min(centre.Count, max); i++)
            Add(centre[i], $"{run}.c{i}", CentreList, i, "センター：" + filter);

        // every focus in one request (one request a focus before)
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var timings = new List<string>();
        void Lap(string name) { timings.Add($"{name} {clock.Elapsed.TotalSeconds:0.0}秒"); clock.Restart(); }
        var focusFields = new[] { "IsFocusComplete", "AnyPosition", "Priority", "Name", "UniqueId", RecommendedPool };
        var focusVars = new List<Game.Var>();
        for (int i = 0; i < focuses.Count; i++)
        {
            focusVars.Add(new() { name = $"{run}.f{i}.Team", from = "human.Club.MainTeam" });
            focusVars.Add(new() { name = $"{run}.f{i}.Focus", from = FocusRebuild.FocusList, index = i });
        }
        var focusValues = focuses.Count == 0 ? new Dictionary<string, object>() : await Game.Probe(
            Enumerable.Range(0, focuses.Count).SelectMany(i => focusFields.Select(field => $"{run}.f{i}.Focus.{field}")), focusVars, 3);
        if (interrupted?.Invoke() == true) return null;
        for (int i = 0; i < focuses.Count; i++)
        {
            string prefix = $"{run}.f{i}";
            string focus = prefix + ".Focus";
            object Get(string field) => focusValues.GetValueOrDefault(focus + "." + field);
            // Include active focuses set by the manager as well as the app's market and squad searches.
            bool market = Get("AnyPosition") is true && Get("Priority") is double priority && priority == 2;
            bool need = Get("UniqueId") is double focusId
                && Settings.Current.needFocusBySave.GetValueOrDefault(save)?.ContainsValue((long)focusId) == true;
            if (Get("IsFocusComplete") is not false || Get(RecommendedPool) is not List<object> recommended)
                continue;

            string source = (need ? "要補強：" : market ? "市場調査 A：" : "採用フォーカス：") + (Get("Name") as string ?? "採用フォーカス");
            for (int j = 0; j < recommended.Count; j++)
            {
                string playerPrefix = $"{prefix}p{j}";
                Add(recommended[j], playerPrefix, playerPrefix + ".Focus." + RecommendedPool, j, source, i);
            }
        }

        // The funnel: what was read is
        // kept and judged again when the shortlist is refreshed; a player is read again when he is new to the lists or his
        // reading is due. A light read first (who, how old, where he plays, his place at his club): the ones a DoF
        // would never look at go out there; only the rest get the full read (scout report, contract, value).
        Lap($"フォーカス{focuses.Count}件");
        var (own, _) = await Game.Rpc(new { op = "read", timeout = 3,
            paths = new[] { "human.Club.Reputation", "human.Club.Nation.SpokenLanguages" } });
        var ownValues = own.FirstOrDefault() as Dictionary<string, object>;
        if (ownValues?.GetValueOrDefault("human.Club.Reputation") is double reputation) Verdict.OwnReputation = reputation;
        CharacterFit.ClubLanguages = ownValues?.GetValueOrDefault("human.Club.Nation.SpokenLanguages") as string;
        bool window = await MainForm.TransferWindowOpen(day) == true;
        var needs = NeedGroups();
        string needKey = string.Join(",", needs.OrderBy(g => g));
        LoadReads(save);
        int reused = 0, light = 0, full = 0, languagesRead = 0;
        var dropped = new Dictionary<string, int>();
        var result = new List<Target>();
        var unread = new List<(long Id, (List<Game.Var> Vars, string Player, string Reference, List<string> Sources) Entry, string Source)>();
        foreach (var (id, entry) in candidates)
        {
            if (interrupted?.Invoke() == true || (save, session, day) != Ctx.Scope) return null;
            string source = string.Join("／", entry.Sources);
            var key = (save, id);
            if (s_read.TryGetValue(key, out var known) && CanReuse(known, entry.Reference, day, window))
            {
                reused++;
                Relink(key, known, entry.Reference);
                if (known.Dropped != null)
                {
                    dropped[known.Dropped] = dropped.GetValueOrDefault(known.Dropped) + 1;
                    result.Add(InquiryTarget(known.Player, source, known.Dropped));
                    continue;
                }
                // reports saved before the languages were read
                if (known.Player.Languages == null)
                {
                    string path = entry.Player + ".LanguagesSpokenList";
                    var spoken = await Game.Probe(new[] { path }, entry.Vars, 3);
                    if ((save, session, day) != Ctx.Scope) return null;
                    if ((known.Player.Languages = Verdict.ReadLanguages(spoken.GetValueOrDefault(path))) != null) languagesRead++;
                }
                result.Add(Judged(known.Player, source));
                continue;
            }
            unread.Add((id, entry, source));
        }
        // 1. the light read, many players a request (Game.ProbePlayers: about a third of the time of one by one)
        // (the club's reputation comes along, so the full read below finds both)
        if (interrupted?.Invoke() == true || (save, session, day) != Ctx.Scope) return null;
        light = unread.Count;
        var firsts = await Game.ProbePlayers(unread.Select(item =>
        {
            string P = item.Entry.Player;
            return ((IEnumerable<string>)new[] { P + ".Name", P + ".Age", P + ".BestPositionShortString", P + ".Club.Name",
                P + ".Club.Reputation", P + ".FullContract.AgreedPlayingTime" }, item.Entry.Vars, P);
        }).ToList(), 4);
        if ((save, session, day) != Ctx.Scope) return null;
        Lap("軽い読み取り");
        var toRead = new List<(long Id, string Reference, string Player, List<Game.Var> Vars, string Source, Verdict.Candidate Basic)>();
        for (int u = 0; u < unread.Count; u++)
        {
            var (id, entry, source) = unread[u];
            var key = (save, id);
            string P = entry.Player;
            var first = firsts[u];
            var basic = new Verdict.Candidate
            {
                PlayerRef = entry.Reference, Name = first.GetValueOrDefault(P + ".Name") as string,
                Club = first.GetValueOrDefault(P + ".Club.Name") as string, Age = first.GetValueOrDefault(P + ".Age") as double?,
                Position = first.GetValueOrDefault(P + ".BestPositionShortString") as string,
                ClubRoleRank = (first.GetValueOrDefault(P + ".FullContract.AgreedPlayingTime") as Dictionary<string, object>)
                    ?.GetValueOrDefault("qvJ5") as double?,
            };
            if (first.GetValueOrDefault(P) as string != entry.Reference || basic.Name == null)
            {
                basic.Name ??= $"選手ID {id}";
                result.Add(InquiryTarget(basic, source, "スカウト情報を照合できない"));
                continue;
            }
            string why = LightDrop(basic.Club, basic.Age, basic.Position);
            if (why != null)
            {
                s_read[key] = new(day, basic, why, needKey, entry.Reference);
                dropped[why] = dropped.GetValueOrDefault(why) + 1;
                result.Add(InquiryTarget(basic, source, why));
                continue;
            }
            toRead.Add((id, entry.Reference, entry.Player, entry.Vars, source, basic));
        }
        // 2. the full read, many players a request as well
        if (interrupted?.Invoke() == true || (save, session, day) != Ctx.Scope) return null;
        full = toRead.Count;
        var players = await Verdict.ReadPlayers(toRead.Select(item => (item.Vars, item.Source, item.Player)).ToList(), Ctx.CurrentClubName);
        if ((save, session, day) != Ctx.Scope) return null;
        for (int u = 0; u < toRead.Count; u++)
        {
            var item = toRead[u];
            var player = players[u];
            if (player?.Name == null || player.PlayerRef != item.Reference)
            {
                result.Add(InquiryTarget(item.Basic, item.Source, "スカウト報告を照合できない"));
                continue;
            }
            s_read[(save, item.Id)] = new(day, player, null, needKey, item.Reference);
            result.Add(Judged(player, item.Source));
        }
        Lap("全項目");
        await AddPreviouslyScoutedPlayers(result, candidates.Keys.ToHashSet(), save, day, interrupted);
        Lap("既存のスカウト報告");
        if (interrupted?.Invoke() == true || (save, session, day) != Ctx.Scope) return null;
        bool tendencyFields = await ReadTendencyFields(result, save);
        if ((save, session, day) != Ctx.Scope) return null;
        if (light > 0 || languagesRead > 0 || tendencyFields) SaveReads(save);
        // 3. the DoF's verdict (ability, potential, need, playing time, resale, money) is made fresh from what was read
        var evaluated = result.Where(target => !target.InquiryOnly).ToList();
        var passes = evaluated.Where(t => t.Verdict.Verdict == Verdict.Pass).GroupBy(t => t.Verdict.Reason.Split('。')[0])
            .OrderByDescending(g => g.Count()).Take(4).Select(g => $"{g.Key} {g.Count()}");
        Log.Add($"補強候補（次の見直しは翌月）：{candidates.Count}人（前回の読み取りを使用{reused}、軽い読み取り{light}、全項目{full}）"
            + (dropped.Count > 0 ? "／入口で除外 " + string.Join("、", dropped.Select(kv => $"{kv.Key} {kv.Value}")) : "")
            + $"／判定 獲る{evaluated.Count(t => t.Verdict.Verdict == Verdict.Sign)}・背伸び{evaluated.Count(t => t.Verdict.Verdict == Verdict.Stretch)}"
            + $"・先にスカウト{evaluated.Count(t => t.Verdict.Verdict == Verdict.ScoutFirst)}・見送り{evaluated.Count(t => t.Verdict.Verdict == Verdict.Pass)}"
            + (passes.Any() ? "（" + string.Join("、", passes) + "）" : "") + "／読み取り時間 " + string.Join("、", timings));
        var languages = evaluated.Select(t => CharacterFit.Language(t.Player.Languages, CharacterFit.ClubLanguages, 1)).ToList();
        Log.Add($"言語と性格：クラブの国の言語 {CharacterFit.ClubLanguages ?? "未取得"}、知識あり{languages.Count(f => f?.Points > 0)}人・"
            + $"知識なしで減点{languages.Count(f => f?.Points < 0)}人・選手の言語が未取得{evaluated.Count(t => t.Player.Languages == null)}人"
            + $"（今回読み足し{languagesRead}人）");
        return result;

    }

    // The club's country and division and the player's reputation, only when the DoF's tendencies ask for them and only
    // for players not read yet; the scores are made again with them. True = something new was read.
    static async Task<bool> ReadTendencyFields(List<Target> targets, string save)
    {
        var sd = SdJudgement.Current;
        bool clubs = sd.Domestic != 0 || sd.LowerLeague != 0, fame = sd.BigNames != 0, any = false;
        (Verdict.OwnNation, Verdict.FameLine) = (null, null);
        if (!clubs && !fame) return false;
        var scope = Ctx.Scope;
        var judged = targets.Where(target => !target.InquiryOnly && target.Player != null).ToList();

        async Task<bool> Fill(string what, IEnumerable<Target> missing, string[] fields, Func<Verdict.Candidate, object[], bool> take)
        {
            var rows = missing.Select(target => (target.Player,
                    Body: System.Text.RegularExpressions.Regex.Match(target.Ref ?? "", @"\[(.+)\]$").Groups[1].Value))
                .Where(row => row.Body.Length > 0).ToList();
            int got = 0;
            foreach (var part in rows.Chunk(20))
            {
                var ops = part.Select((row, k) => (object)new { op = "var", name = "sdTf" + k, refText = row.Body }).ToList();
                ops.Add(new { op = "read", timeout = 3, paths = part.SelectMany((_, k) => fields.Select(field => $"@sdTf{k}.{field}")).ToList() });
                var (read, _) = await Game.Rpc(ops.ToArray());
                if (scope != Ctx.Scope) return false;
                var values = read.LastOrDefault() as Dictionary<string, object>;
                for (int k = 0; k < part.Length; k++)
                    if (take(part[k].Player, fields.Select(field => values?.GetValueOrDefault($"@sdTf{k}.{field}")).ToArray())) got++;
                if (got == 0) break; // FM does not answer this: the rest would wait out the timeout as well
            }
            if (rows.Count > 0) Log.Add(got == 0 ? $"SDの傾向の確認：{what}を読めない。加点なしで進める" : $"SDの傾向の確認：{what}を{got}人分読んだ");
            return got > 0;
        }

        if (clubs)
        {
            any |= await Fill("所属クラブの国とリーグ",
                judged.Where(target => target.Player.ClubNation == null && target.Player.Unemployed != true && target.Player.ClubRef != null),
                new[] { "Club.Nation.Name", "Club.MainTeam.Division.Name" }, (player, values) =>
                {
                    player.ClubDivision = values[1] as string;
                    return (player.ClubNation = values[0] as string) != null;
                });
            if (scope != Ctx.Scope) return any;
            const string nation = "human.Club.Nation.Name";
            Verdict.OwnNation = (await Game.Probe(new[] { nation }, timeout: 3)).GetValueOrDefault(nation) as string;
            if (sd.LowerLeague != 0) await Scouting.ReadLeagueLevels();
        }
        if (fame)
        {
            if (scope != Ctx.Scope) return any;
            any |= await Fill("知名度", judged.Where(target => target.Player.WorldReputation == null),
                new[] { "PlayerWorldReputation" }, (player, values) => (player.WorldReputation = values[0] as double?) != null);
            Verdict.FameLine = Verdict.TopQuarter(s_read.Where(entry => entry.Key.Save == save)
                .Select(entry => entry.Value.Player?.WorldReputation ?? 0));
        }
        if (scope != Ctx.Scope) return any;
        foreach (var target in judged) target.Score = Verdict.Score(target.Player, target.Verdict);
        return any;
    }

    static Target Judged(Verdict.Candidate player, string source)
    {
        player.Source = source;
        var verdict = Verdict.Judge(player);
        return new Target { Player = player, Verdict = verdict, Ref = player.PlayerRef, ClubRef = player.ClubRef, From = source,
            Score = Verdict.Score(player, verdict) };
    }

    static Target InquiryTarget(Verdict.Candidate player, string source, string reason) => new()
    {
        Player = player, Ref = player.PlayerRef, From = source, InquiryOnly = true,
        Verdict = new Verdict.Result { Verdict = Verdict.Pass, Reason = reason },
    };

    // A recommendation dropping out of today's centre does not invalidate a recent scouting report.
    // Before using it, check the player's identity, club, position and current role in this loaded save.
    static async Task AddPreviouslyScoutedPlayers(List<Target> result, HashSet<long> included, string save, DateTime day, Func<bool> interrupted)
    {
        var scope = Ctx.Scope;
        var shadow = ShadowList(save, day);
        // everyone whose agent's answer is kept is a candidate, however long ago his report was read: the acquisition list
        // shows today's candidates and nobody else. An old report counts against him in the verdict.
        var reports = s_read.Where(entry => entry.Key.Save == save && !included.Contains(entry.Key.Id))
            .Select(entry => (entry.Key.Id, Report: entry.Value))
            .Concat(shadow.Values.Where(kept => !included.Contains(kept.Id) && !s_read.ContainsKey((save, kept.Id)))
                .Select(kept => (kept.Id, Report: new Read(kept.Checked, kept.Target.Player, null, null, kept.Target.Player.PlayerRef))))
            .Where(entry => entry.Report.Player is { Scouted: true, CaLo: > 0 } player
                && (shadow.ContainsKey(entry.Id) || (day - entry.Report.Day).TotalDays is >= 0 and <= 45)
                && (shadow.ContainsKey(entry.Id) || SquadEval.SigningForDepth(player.Position) || IsGradeBOrBetter(player)
                    || Development.InRange(player.Age) && player.PaHi >= SquadEval.StarterFloor)).ToList();
        if (reports.Count == 0) return;
        long context = OfferPolicy.TransferActivityId(scope.Session, "1198877028");
        if (context <= 0) return;
        int added = 0, shadowAdded = 0;
        var picked = new List<(long Id, Verdict.Candidate Player, bool Remembered, string PlayerRef, string Reference)>();
        foreach (var group in reports.GroupBy(entry => OfferGroup(entry.Report.Player.Position)))
        {
            foreach (var (id, report) in group.OrderByDescending(row => shadow.ContainsKey(row.Id))
                .ThenByDescending(row => Development.InRange(row.Report.Player.Age) && row.Report.Player.PaHi >= SquadEval.StarterFloor
                    ? row.Report.Player.PaHi : 0)
                .ThenByDescending(row => IsGradeBOrBetter(row.Report.Player))
                .ThenByDescending(row => row.Report.Player.CaLo).ThenByDescending(row => row.Report.Player.PaHi)
                .ThenByDescending(row => row.Report.Day)
                .Where((row, index) => index < 8 || shadow.ContainsKey(row.Id)))
            {
                if (interrupted?.Invoke() == true || scope != Ctx.Scope) return;
                var player = report.Player;
                bool remembered = shadow.ContainsKey(id);
                string playerRef = player.PlayerRef;
                if (OfferPolicy.TransferActivityId(playerRef, "1198877028") != context)
                {
                    if (!remembered || playerRef == null) continue;
                    playerRef = SaveRx.Replace(playerRef, $"1198877028:{context}");
                }
                var reference = System.Text.RegularExpressions.Regex.Match(playerRef, @"\[(.+)\]$").Groups[1].Value;
                if (reference.Length == 0) continue;
                picked.Add((id, player, remembered, playerRef, reference));
            }
        }
        // all of them in a few requests (one request per player and one more for his club's name before)
        var lives = await ReadByReference(picked.Select(row => row.Reference).ToList(), scope);
        if (lives == null || interrupted?.Invoke() == true || scope != Ctx.Scope) return;
        for (int k = 0; k < picked.Count; k++)
        {
            {
                var (id, player, remembered, playerRef, _) = picked[k];
                var live = lives[k];
                if (live == null
                    || live.GetValueOrDefault("@sdDepthCandidate") as string != playerRef
                    || live.GetValueOrDefault("@sdDepthCandidate.Name") as string != player.Name
                    || live.GetValueOrDefault("@sdDepthCandidate.Club.Name") as string != player.Club
                    || live.GetValueOrDefault("@sdDepthCandidate.BestPositionShortString") as string != player.Position
                    || live.GetValueOrDefault("@sdDepthCandidate.FullContract.AgreedPlayingTime") is not Dictionary<string, object> role
                    || role.GetValueOrDefault("qvJ5") is not double rank) continue;
                if (LightDrop(player.Club, player.Age, player.Position) != null) continue;
                player.PlayerRef = playerRef;
                player.ClubRef = live.GetValueOrDefault("@sdDepthCandidate.Club") as string;
                player.ContractClubRef = live.GetValueOrDefault("@sdDepthCandidate.ContractClub") as string;
                player.ClubRole = role.GetValueOrDefault("qvJ6") as string;
                player.ClubRoleRank = rank;
                player.Injured = live.GetValueOrDefault("@sdDepthCandidate.IsInjured") as bool?;
                player.ListedForLoan = Verdict.IsListedForLoan(live.GetValueOrDefault("@sdDepthCandidate.LoanStatusDetails"));
                player.Languages = Verdict.ReadLanguages(live.GetValueOrDefault("@sdDepthCandidate.LanguagesSpokenList")) ?? player.Languages;
                result.Add(Judged(player, remembered ? "以前の候補のスカウト報告" : "既存のスカウト報告"));
                if (remembered) shadowAdded++;
                added++;
            }
        }
        if (added > 0) Log.Add($"補強候補：推薦一覧から外れた既存のスカウト報告{added}人を再評価（保存した回答の選手 {shadowAdded}人）");
    }

    // players by their reference text, as "@sdDepthCandidate.…" rows (null where FM gave nothing); a club's name only for
    // players with a club (a free agent never answers it and held the request to its timeout, see Game.ProbePlayer)
    static async Task<List<Dictionary<string, object>>> ReadByReference(List<string> references, (string, string, DateTime?) scope)
    {
        const string V = "@sdDepthCandidate";
        string[] fields = { "", ".Name", ".Club", ".ContractClub", ".BestPositionShortString", ".FullContract.AgreedPlayingTime",
            ".LoanStatusDetails", ".LanguagesSpokenList", ".IsInjured" };
        var rows = new List<Dictionary<string, object>>();
        const int Chunk = 20;
        for (int start = 0; start < references.Count; start += Chunk)
        {
            var part = references.Skip(start).Take(Chunk).ToList();
            var ops = part.Select((reference, k) => (object)new { op = "var", name = "sdDc" + k, refText = reference }).ToList();
            ops.Add(new { op = "read", timeout = 3, paths = part.SelectMany((_, k) => fields.Select(field => "@sdDc" + k + field)).ToList() });
            var (read, _) = await Game.Rpc(ops.ToArray());
            if (scope != Ctx.Scope) return null;
            var all = read.LastOrDefault() as Dictionary<string, object>;
            var chunkRows = part.Select((_, k) =>
            {
                if (all == null) return null;
                var row = new Dictionary<string, object>();
                foreach (var field in fields)
                    if (all.TryGetValue("@sdDc" + k + field, out var value)) row[V + field] = value;
                return row;
            }).ToList();
            var clubbed = Enumerable.Range(0, part.Count).Where(k => chunkRows[k]?.GetValueOrDefault(V + ".Club") is string).ToList();
            if (clubbed.Count > 0)
            {
                var named = clubbed.Select(k => (object)new { op = "var", name = "sdDc" + k, refText = part[k] }).ToList();
                named.Add(new { op = "read", timeout = 3, paths = clubbed.Select(k => "@sdDc" + k + ".Club.Name").ToList() });
                var (names, _) = await Game.Rpc(named.ToArray());
                if (scope != Ctx.Scope) return null;
                var got = names.LastOrDefault() as Dictionary<string, object>;
                foreach (int k in clubbed) chunkRows[k][V + ".Club.Name"] = got?.GetValueOrDefault("@sdDc" + k + ".Club.Name");
            }
            rows.AddRange(chunkRows);
        }
        return rows;
    }

    // what was read of a candidate, per save and player; Dropped = why the light read already ruled him out
    sealed record Read(DateTime Day, Verdict.Candidate Player, string Dropped, string Needs, string Reference);
    static readonly Dictionary<(string Save, long Id), Read> s_read = new();

    // kept on disk per save: a restarted app read every candidate
    // again (160 players, about 2 minutes)
    sealed record StoredRead(long Id, DateTime Day, Verdict.Candidate Player, string Dropped, string Needs, string Reference = null);
    static readonly System.Text.Json.JsonSerializerOptions StoreJson = new() { IncludeFields = true };
    static readonly HashSet<string> s_loadedSaves = new();
    const string CandidateFile = "candidates.json";

    static void LoadReads(string save)
    {
        if (save == null || !s_loadedSaves.Add(save)) return;
        try
        {
            var path = SaveFiles.ReadFrom(save, CandidateFile, $"candidates_{save}.json");
            if (!File.Exists(path)) return;
            var rows = System.Text.Json.JsonSerializer.Deserialize<List<StoredRead>>(File.ReadAllText(path), StoreJson);
            foreach (var row in rows ?? new()) s_read.TryAdd((save, row.Id), new(row.Day, row.Player, row.Dropped, row.Needs,
                row.Reference ?? row.Player?.PlayerRef));
            Log.Add($"補強候補：保存した読み取り{rows?.Count ?? 0}人を読み戻した");
        }
        catch (Exception error) { Log.Error("補強候補の保存を読めない：", error); }
    }

    // our reading of one player, as last stored; null = never read
    internal static Verdict.Candidate Stored(long id)
    {
        if (Ctx.SaveKey is not string save) return null;
        LoadReads(save);
        return s_read.TryGetValue((save, id), out var known) ? known.Player : null;
    }

    // every player read for this save, kept or dropped: the market the SD prices his own players against (SaleValuation)
    internal static List<Verdict.Candidate> StoredPool()
    {
        if (Ctx.SaveKey is not string save) return new();
        LoadReads(save);
        return s_read.Where(pair => pair.Key.Save == save && pair.Value.Player?.Name != null).Select(pair => pair.Value.Player).ToList();
    }

    static void SaveReads(string save)
    {
        if (save == null) return;
        try
        {
            var rows = s_read.Where(kv => kv.Key.Save == save)
                .Select(kv => new StoredRead(kv.Key.Id, kv.Value.Day, kv.Value.Player, kv.Value.Dropped, kv.Value.Needs, kv.Value.Reference)).ToList();
            SaveFiles.WriteText(SaveFiles.For(save, CandidateFile), System.Text.Json.JsonSerializer.Serialize(rows, StoreJson));
        }
        catch (Exception error) { Log.Error("補強候補を保存できない：", error); }
    }

    // a reading is due again: the scouts may know more of a player we did not know enough of (a week), the market moves
    // faster in a window (a week) than outside it (a month); a light drop is looked at again when the needs change
    // The game's references carry the loaded game's transfer activity (1198877028:…), which FM renews when the save is
    // loaded again: a restarted FM read every candidate again (133 players, about 25 s). The player is the
    // same; his reading is reused under today's references.
    static string Unloaded(string reference) => reference == null ? null : SaveRx.Replace(reference, "1198877028:*");

    static string Relinked(string stored, string current)
    {
        if (stored == null || SaveRx.Match(current ?? "") is not { Success: true } now) return stored;
        return SaveRx.Replace(stored, now.Value);
    }

    static void Relink((string, long) key, Read known, string reference)
    {
        if (known.Reference == reference) return;
        s_read[key] = known with { Reference = reference };
        if (known.Player == null) return;
        known.Player.PlayerRef = Relinked(known.Player.PlayerRef, reference);
        known.Player.ClubRef = Relinked(known.Player.ClubRef, reference);
        known.Player.ContractClubRef = Relinked(known.Player.ContractClubRef, reference);
    }

    static bool CanReuse(Read known, string reference, DateTime today, bool window)
    {
        if (reference == null || Unloaded(known.Reference) != Unloaded(reference)) return false;
        double age = (today - known.Day).TotalDays;
        if (age < 0) return false;
        // a veteran dropped by the older age rule is read in full now
        // LightDrop does not look at the needs: a changed need does not read the dropped again (about 80 players after
        // a departure)
        if (known.Dropped != null) return known.Player != null && !known.Dropped.StartsWith("31歳以上")
            && (window ? WindowPlan.SameMonth(known.Day, today) : age < 30);
        if (known.Player is not { RecommendationRead: true } player || Unloaded(player.PlayerRef) != Unloaded(reference)) return false;
        if (age >= 1 && SigningFitness.ReportBlock(player) != null) return false;
        if (player.Scouted is true && player.Knowledge is >= 4 and <= 5 && player.AdaptationNotes == null) return false;
        bool unknown = player.Scouted != true || player.CaLo == null;
        // in a window as long as the shortlist made from it (one game month)
        return window ? WindowPlan.SameMonth(known.Day, today) && (!unknown || age < 7) : age < (unknown ? 7 : 30);
    }

    static HashSet<string> NeedGroups()
    {
        var needs = SquadEval.Fresh ? new HashSet<string>(SquadEval.NeedGroups) : new HashSet<string>();
        if (needs.Remove("WB")) needs.Add("FB");
        return needs;
    }

    // the light read's rules: nothing a DoF would weigh, only what rules a player out at a glance
    // Only what makes him no candidate at all goes out before the full read:
    // ability and potential are known only after it and are judged there. His age and
    // his place at his club decide nothing here: a veteran his club hardly uses may come on loan
    static string LightDrop(string club, double? age, string position)
    {
        if (club != null && club == Ctx.CurrentClubName) return "自クラブの選手";
        var group = Verdict.Group(position);
        if (group == "WB") group = "FB";
        if (group == null) return "ポジションが分からない";
        var board = BoardPolicy.Current;
        if (board.MaxSigningAgeHard && board.MaxSigningAge is int boardAge && age > boardAge) return "役員会の年齢の線を超える";
        return null;
    }

    static readonly System.Text.RegularExpressions.Regex IdRx = new(@"1685218662:(-?\d+)");
    static readonly System.Text.RegularExpressions.Regex SaveRx = new(@"1198877028:(-?\d+)");
    static string Id(object refText) => refText is string t && IdRx.Match(t) is { Success: true } m ? m.Groups[1].Value : null;

    // The negotiation of an offer for one player, addressed straight by its identity (no screen needed; found):
    // TransferOfferEditSessionReference[825307168:137, 1097102964:-1, 1130527075:<buying club>, 1131637859:<selling club>,
    // 1194550122:-8388609, 1198877028:<save>, 1348620377:<human>, 1348825715:<player>]
    // Its SpeakTo carries the DoF's advice (90jx: ceiling, up-front / instalments, clauses) and the buttons
    // 「<DoF>の提案」 (sf3p 1849970502, takes the DoF's terms), 「条件を提案」 (sf3p 'ngts', sends), 「オファー」.
    // ('amos' — what the old version sent — is only the UI's audit event; it never opened anything.)
    internal static async Task<string> SessionRef(string playerRef, string sellingClubRef)
    {
        var (r, _) = await Game.Rpc(new { op = "read", paths = new[] { "human", "human.Club" } });
        var v = r.FirstOrDefault() as Dictionary<string, object> ?? new();
        string manager = v.GetValueOrDefault("human") as string;
        string human = Id(manager), club = Id(v.GetValueOrDefault("human.Club"));
        string player = Id(playerRef), seller = Id(sellingClubRef);
        var save = SaveRx.Match(playerRef ?? "") is { Success: true } sm ? sm.Groups[1].Value : null;
        if (new[] { human, club, player, seller, save }.Any(x => x == null) || club == seller
            || SaveRx.Match(manager).Groups[1].Value != save) return null;
        return $"825307168:137,1097102964:-1,1130527075:{club},1131637859:{seller},1194550122:-8388609,1198877028:{save},1348620377:{human},1348825715:{player}";
    }

    // The buttons of the session (label → index) and the DoF's advice lines.
    internal static async Task<(List<string> buttons, List<string> advice)> SessionButtons(string session)
    {
        // a bid waiting for the club's answer has no talk open (no SpeakTo): asked the long way, each such bid cost
        // 22 s of time-outs on every check (Comuzzo and Guiu, Hamburg). A short look first.
        if (!await Game.HasSpeakTo(session)) return (new(), new());
        var (r, _) = await Game.Rpc(
            new { op = "var", name = "o", refText = session },
            new { op = "var", name = "s", path = "@o.SpeakTo" },
            new { op = "var", name = "a", path = "@s.Actions" },
            new { op = "read", paths = new[] { "@a.PrimaryNpcWithActions" } });
        var npc = (r.LastOrDefault() as Dictionary<string, object>)?.GetValueOrDefault("@a.PrimaryNpcWithActions") as Dictionary<string, object>;
        var buttons = ((npc?.GetValueOrDefault("acti") as Dictionary<string, object>)?.GetValueOrDefault("Wqt6") as List<object>)?
            .OfType<Dictionary<string, object>>().Select(b => b.GetValueOrDefault("9hWl") as string ?? "").ToList() ?? new();
        var advice = (npc?.GetValueOrDefault("90jx") as List<object>)?.OfType<Dictionary<string, object>>()
            .Select(x => x.GetValueOrDefault("Strn") as string).Where(x => x != null).ToList() ?? new();
        return (buttons, advice);
    }

    // Presses button k of the session (event 0x20 to its SpeakTo, as the screen does).
    internal static async Task<bool> Press(string session, int k)
    {
        var (r, log) = await Game.Rpc(
            new { op = "var", name = "o", refText = session },
            new { op = "var", name = "s", path = "@o.SpeakTo" },
            new { op = "var", name = "a", path = "@s.Actions" },
            new { op = "var", name = "n", path = "@a.PrimaryNpcWithActions" },
            new
            {
                op = "event", id = "00000020", target = "@o.SpeakTo",
                data = new
                {
                    record = new
                    {
                        @base = new { @ref = "@n", field = new object[] { "acti", "Wqt6", k } },
                        keep = new[] { "zcpV", "sf3p", "BuQp", "BuQv", "acdt" },
                        set = new Dictionary<string, object> { [" J1h"] = new { @ref = "@n", field = new object[] { " J1h" } } },
                    },
                },
            },
            new { op = "wait", ms = 1000 });
        return r.ElementAtOrDefault(4) is true;
    }

    static readonly SemaphoreSlim OfferGate = new(1, 1);

    // no acquisition message goes out before the board's lines (age, contract length) are read for this save
    internal static bool AcquisitionEnabled => !Game.ReadOnly && Settings.Current.autoOffer
        && Settings.Current.finalDecision != "delegate" && BoardPolicy.Loaded && !Negotiation.LedgerAhead;

    const string OfferSent = "オファーを出した：";

    internal const string LaterHold = "来季以降の補強は今季の補強が済み、予算に余裕がある時だけ";

    // Once the SD has confirmed a repeat, don't open the FM draft every day for the
    // same scouting report. A new read replaces the Candidate, even for the same ID.
    sealed record RepeatCheck(string Save, DateTime Start, DateTime Checked, bool Depth,
        double? FeeCap, double? Wage, string Role, double? Value, string Status);
    static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Verdict.Candidate, RepeatCheck> Repeated = new();

    static bool SameReport(RepeatCheck old, RepeatCheck current)
        => old != null && current != null && current.Checked >= old.Checked && old with { Checked = current.Checked } == current;

    static async Task<string> MakeOffer(Target t, AgentScreen screen, Func<Task<bool>> stillCurrent,
        (double Fee, double Wage)? youthLimits = null, string side = null)
    {
        const string changed = "自動獲得の設定、クラブ、日付かセーブが変わった。";
        if (!await stillCurrent()) return changed;
        if (RegistrationSlots.DeadlineSigningBlock(Planner.Id(t.Ref), t.Player) is string blocked)
            return $"{t.Player.Name}の獲得を保留。{blocked}";
        string group = OfferGroup(t.Player.Position);
        string PositionHold()
        {
            if (youthLimits != null)
            {
                if (Development.Hold() is string paused) return paused;
                if (FreeSignings.Open(group) || LoanBids.Open(group) || Negotiation.HasOpenIn(group, false))
                    return "同じ位置で補強が進行中";
                return null;
            }
            if (WindowPlan.AcquisitionPriorityHold(group, t.Player.Position) is string hold) return hold;
            if (SquadEval.ActiveNeeds.Any(need => !need.Injury && SquadEval.NeedMatchesPosition(need, t.Player.Position))) return null;
            if (Verdict.PositionSurplus(t.Player.Position)) return "選手層が足りているため計画外の獲得を保留";
            if (WindowPlan.UpgradeTarget(t)) return null;
            return SquadEval.Needs.Any(need => !need.Injury && SquadEval.NeedMatchesPosition(need, t.Player.Position)) ? LaterHold : "現在の補強計画の対象外";
        }
        if (PositionHold() is string priorityHold) return $"{t.Player.Name}の獲得を保留。{priorityHold}";
        bool depthSigning = youthLimits != null || SquadEval.SigningForDepth(t.Player.Position);
        string reason = youthLimits != null ? Verdict.DepthSigningReason : depthSigning ? Verdict.DepthReason(t.Player, screen.Advice?.PlayingTime) : t.Verdict.Reason;
        if (depthSigning && !YouthEval.Fresh)
            return $"出さない（控え）：{t.Player.Name}。昇格候補の評価待ち";
        if (SigningFitness.ReportBlock(t.Player) is string medical) return $"出さない：{t.Player.Name}。{medical}";
        if (youthLimits == null && Verdict.DepthBlock(t.Player) is string insufficient)
            return $"出さない：{t.Player.Name}。{insufficient}";
        if (depthSigning && youthLimits == null)
        {
            var currentFinance = await Finance.Read();
            screen = EvaluateAgent(reason, screen.Advice, AcquisitionBudget.For(currentFinance, group).WageForList, Settings.Current.gbpPerEuro, group,
                wageCap: WageStructure.SigningCap(reason));
            if (!screen.Keep) return $"出さない（起用・条件）：{t.Player.Name}。{screen.Reason}";
        }
        double? agentWage = youthLimits is { } youth ? Math.Min(youth.Wage, screen.WageUpperGbp ?? youth.Wage) : screen.WageUpperGbp;
        string role = screen.Advice.PlayingTime;
        bool wantsStar = PlayingTimeRoles.AgentDemand(role).Star;
        double? starLevel = wantsStar && t.Player.Scouted == true ? t.Player.CaLo : null;
        if (wantsStar && (depthSigning || !FitsStarPromise(starLevel)))
            return $"出さない（起用・条件）：{t.Player.Name}。チーム全体で最上位になる根拠を確認できない";
        string agentPlayingTime = youthLimits != null ? Development.Approval(role) : RoleTerms(role, reason, group, depthSigning);
        long playerId = Planner.Id(t.Ref);
        double? capGbp = youthLimits?.Fee ?? (depthSigning ? AcquisitionBudget.DepthLimitFor(group, t.Player) : null);
        var check = WindowPlan.Current is { } window && Ctx.CurrentGameDay is DateTime today
            ? new RepeatCheck(Ctx.SaveKey, window.Start, today, depthSigning, capGbp, agentWage, agentPlayingTime,
                t.Player.ValueHi, t.Player.TransferStatus) : null;
        string RepeatBlock()
        {
            if (check != null) Repeated.AddOrUpdate(t.Player, check);
            return $"出さない：{t.Player.Name}。{RepeatReason}";
        }
        if (Repeated.TryGetValue(t.Player, out var previous) && SameReport(previous, check) && Negotiation.BrokeDown(playerId))
            return $"出さない：{t.Player.Name}。{RepeatReason}";
        if (!await UseContractClub(t, youthLimits != null)) return $"出さない：{t.Player.Name}。移籍元のクラブ・年齢を確認できない";
        var session = await SessionRef(t.Ref, t.ClubRef);
        if (session == null) return $"オファーの交渉を作れなかった：{t.Player.Name}";
        var (buttons, advice) = await SessionButtons(session);
        if (buttons.Count == 0) return $"交渉が開かない：{t.Player.Name}";
        // what the app writes into the draft is taken back when no bid goes out
        bool clean = await LoanBids.Clean(session), sent = false;
        if (youthLimits != null && !clean) return $"出さない（ユース）：{t.Player.Name}。FMで編集中";
        try
        {
            if (!await LoanBids.EnsurePermanent(session)) return $"移籍の下書きを確認できない：{t.Player.Name}";
            (buttons, advice) = await SessionButtons(session);
            foreach (var a in advice) Log.Add($"SDの助言（{t.Player.Name}）：{a}");
            // all offers out may be agreed at once: their limits together must fit in the transfer budget
            var money = await Finance.Read();
            var room = AcquisitionBudget.For(money, group);
            if (!room.CanSpend) return "オファーは出さない（財政）：" + string.Join("、", money.Warnings);
            double budget = money.TransferBudget / TransferCurrency.DisplayRate;
            if (Negotiation.Ceiling(advice) is not double sdCeiling)
                return $"出さない（上限）：{t.Player.Name}。FMのSDの助言から移籍金上限を確認できない";
            Log.Add($"SDの上限（{t.Player.Name}）：{sdCeiling:N0}");
            // the same limit the bid will be answered with (Negotiation.OfferLimit), so the budget check and the answer agree
            double fair = Negotiation.FairPrice(advice, (t.Player.ValueHi ?? 0) * Negotiation.StatusFactor(t.Player.TransferStatus));
            Log.Add($"SDの妥当額（{t.Player.Name}）：{(Negotiation.SdFair(advice) is double sf ? sf.ToString("N0") : "助言から読めない。スカウト評価で " + fair.ToString("N0"))}");
            double add = Negotiation.OfferLimit(sdCeiling, fair);
            double? depthCeiling = capGbp / TransferCurrency.DisplayRate;
            if (depthSigning && depthCeiling is not > 0) return $"出さない（控え）：{t.Player.Name}。層の強化に使える移籍金上限が未確認";
            if (depthCeiling is > 0) add = Math.Min(add, depthCeiling.Value);
            if (!(add > 0) || !double.IsFinite(add)) return $"出さない（上限）：{t.Player.Name}。SDの助言も評価額も読めず、上限を決められない";
            // over the money left, the DoF may still bid: part now, the rest in instalments next seasons can carry
            double exposure = room.FeeReservations, rate = TransferCurrency.DisplayRate;
            if (Negotiation.RepeatsBreakdown(playerId, add * rate, null, agentWage, agentPlayingTime))
                return RepeatBlock();
            double cashRoom = (budget - exposure) * rate, seasonRoom = AcquisitionBudget.SeasonRoom(money);
            if (youthLimits != null && add * rate > Development.FeeLimit(money.TransferBudget, room.FeeReservations * rate))
                return $"出さない（青田買い）：{t.Player.Name}。育成予算が変わった";
            bool overCash = exposure + add > budget;
            if (overCash && OfferClauses.Plan(add * rate, cashRoom, seasonRoom, SdJudgement.Current) == null)
                return $"出さない（予算）：{t.Player.Name}。交渉中の上限の合計{exposure:N0}＋今回{add:N0}が移籍予算{budget:N0}を超え、分割でも収まらない";
            var contractCost = await ContractRenewals.AcquisitionCost(t.Ref);
            double wage = Math.Max(agentWage ?? 0, contractCost?.WageGbp ?? Verdict.ExpectedWageGbp(t.Player));
            double wageRoom = Math.Min(room.WageForOffer, youthLimits?.Wage ?? double.PositiveInfinity);
            if (wage > 0 && wage > wageRoom)
                return $"出さない（週給）：{t.Player.Name}。想定週給£{wage:N0}が枠を超える（{room.WageBasis}）";
            double tco = contractCost == null ? Verdict.Tco(t.Player, add)
                : add + (contractCost.FixedGbp + contractCost.AppearanceGbp) / TransferCurrency.DisplayRate;
            string basis = contractCost == null ? "移籍金上限と想定週給の概算。ボーナス・代理人報酬は未取得"
                : "移籍金上限と契約下書きの見積もり。その他の条件付き費用は別";
            double? estimateGbp = contractCost?.HasAddOns == true && add > 0
                ? add * TransferCurrency.DisplayRate + contractCost.FixedGbp + contractCost.AppearanceGbp : null;
            string block = AcquisitionBudget.AcquisitionCostBlock(Settings.Current.acquisitionCostLimitGbp, estimateGbp,
                AcquisitionBudget.CostCommitments());
            if (block != null) return $"出さない：{t.Player.Name}。{block}";
            if (!await stillCurrent()) return changed;
            int dof = buttons.FindIndex(b => b.EndsWith("の提案"));
            if (dof >= 0 && !await Press(session, dof)) return $"SDの提案条件を入れられなかった：{t.Player.Name}";
            var existing = await Negotiation.ActiveOutgoingPlayers(new[] { playerId });
            if (existing == null || existing.Contains(playerId)) return $"FMの既存オファーを確認中：{t.Player.Name}";
            (buttons, _) = await SessionButtons(session);
            double? openingFee = await DraftTotalGbp(session);
            string feeBlock = InitialDraftFeeBlock(openingFee, add * rate);
            if (feeBlock != null) return $"出さない（移籍金）：{t.Player.Name}。{feeBlock}";
            OfferClauses.Split split = null;
            if (overCash)
            {
                var draft = await OfferPolicy.GuaranteedFee(session, buying: true);
                if (draft.Upfront is not double upfront || draft.Total is not double total || total > add * rate * 1.005)
                    return $"出さない（予算）：{t.Player.Name}。分割に組み替える下書きの移籍金を確認できないか、上限を超える";
                if (upfront > cashRoom)
                {
                    var plan = OfferClauses.Plan(total, cashRoom, seasonRoom, SdJudgement.Current);
                    if (plan == null) return $"出さない（予算）：{t.Player.Name}。下書きの総額 £{total:N0} は分割でも今の予算と来季以降に収まらない";
                    if (!await stillCurrent()) return changed;
                    split = await OfferClauses.Apply(session, plan);
                    if (split == null) return $"出さない（分割）：{t.Player.Name}。分割払いの下書きを書いて読み戻せない";
                    openingFee = await DraftTotalGbp(session);
                    feeBlock = InitialDraftFeeBlock(openingFee, add * rate);
                    if (feeBlock != null) return $"出さない（分割後の移籍金）：{t.Player.Name}。{feeBlock}";
                    Log.Add($"分割払い：{t.Player.Name}。移籍予算の残りに合わせて{split}");
                }
                (buttons, _) = await SessionButtons(session);
            }
            if (Negotiation.RepeatsBreakdown(playerId, add * rate, openingFee, agentWage, agentPlayingTime))
                return RepeatBlock();
            // 「オファー」 (sf3p 1852273525): the club answers in a few days, so several can run at once (「条件を提案」 negotiates live, one at a time)
            int k = buttons.IndexOf("オファー");
            if (k < 0 || buttons.LastIndexOf("オファー") != k) return "「オファー」を特定できない（" + string.Join(" / ", buttons) + "）";
            if (!await stillCurrent()) return changed;
            if (RegistrationSlots.DeadlineSigningBlock(Planner.Id(t.Ref), t.Player) is string full)
                return $"{t.Player.Name}の獲得を保留。{full}";
            if (PositionHold() is string hold) return $"{t.Player.Name}の獲得を保留。{hold}";
            if (Negotiation.PlaceTaken(group, depthSigning, side)) return $"出さない（枠）：{SquadEval.PlaceName(group, side)}は正式オファーが進行中";
            if (await SigningFitness.Check(playerId) is string injury) return $"出さない：{t.Player.Name}。{injury}";
            if (!await stillCurrent()) return changed;
            var deal = Negotiation.PrepareInitialOffer(session, t, sdCeiling, fair, tco, wage, estimateGbp, agentWage, agentPlayingTime, starLevel, depthSigning, depthCeiling,
                overCash ? Math.Max(0, cashRoom / rate) : null, split?.PerSeason ?? 0, side, openingFee);
            if (deal == null) return $"獲得オファーの送信記録を保存できない：{t.Player.Name}";
            sent = true;
            try { await Press(session, k); }
            catch (Exception error) { Log.Error($"獲得オファーの送信結果が不明：{t.Player.Name}。", error); }
            if (!await Negotiation.ConfirmInitialOffer(deal)) return $"獲得オファーの初回送信を照合待ち：{t.Player.Name}";
            string signingRole = youthLimits != null ? "青田買い・育成目的で"
                : depthSigning ? (Verdict.AsStarter(reason) ? "先発の強化として" : group == "GK" ? "控えGKとして" : $"層の強化、{AgentPlayingTimeLabel(screen)}") : "SDの条件で";
            return $"{OfferSent}{t.Player.Name}（{t.Player.Club}）、{signingRole}（総保有コスト{tco:N0}、{basis}{(split == null ? "" : $"、{split}")}）";
        }
        finally { if (clean && !sent) await LoanBids.Revert(session); }
    }

    // 「追加移籍金を含めた今後発生し得る費用総額」 of a permanent draft (TotalTransferCostValue, pounds). Right after the
    // DoF's proposal is put in, the figure is not there yet (Buonanotte read £14,750,000 later): read again
    internal static async Task<double?> DraftTotalGbp(string session)
    {
        for (int attempt = 0; attempt < 4; attempt++)
        {
            if (attempt > 0) await Task.Delay(1000);
            var (read, _) = await Game.Rpc(new { op = "var", name = "sdTotal", refText = session },
                new { op = "read", timeout = 4, paths = new[] { "@sdTotal.TransferOfferType", "@sdTotal.TotalTransferCostValue" } });
            var values = read.LastOrDefault() as Dictionary<string, object>;
            if (values?.GetValueOrDefault("@sdTotal.TransferOfferType") is 1d
                && values.GetValueOrDefault("@sdTotal.TotalTransferCostValue") is double total && total > 0) return total;
        }
        return null;
    }

    internal static string InitialDraftFeeBlock(double? draftGbp, double ceilingGbp)
    {
        if (!(ceilingGbp > 0) || !double.IsFinite(ceilingGbp)) return "移籍金上限を確認できない";
        if (draftGbp is not double fee || fee <= 0 || !double.IsFinite(fee))
            return "下書きの想定総額を確認できない";
        return fee > ceilingGbp ? $"下書きの想定総額 £{fee:N0} が上限 £{ceilingGbp:N0} を超える" : null;
    }

    // A bid always goes to the club that holds his contract. The
    // candidate's club is where he played when he was read: the borrowing club of a loan, kept for days (Pierce
    // Charles bid as QPR while FM sent it to Man City, so the reply never matched). Read at the moment of sending.
    internal static async Task<bool> UseContractClub(Target target, bool requireYouth = false)
    {
        var body = System.Text.RegularExpressions.Regex.Match(target.Ref ?? "", @"\[(.+)\]$").Groups[1].Value;
        if (body.Length == 0) return false;
        var fields = new[] { "@sdSeller.ContractClub", "@sdSeller.ContractClub.Name" };
        var (read, _) = await Game.Rpc(new { op = "var", name = "sdSeller", refText = body },
            new { op = "read", timeout = 4, paths = requireYouth ? fields.Append("@sdSeller.Age").ToArray() : fields });
        var values = read.LastOrDefault() as Dictionary<string, object>;
        if (values?.GetValueOrDefault("@sdSeller.ContractClub") is not string club || Planner.Id(club) <= 0
            || values.GetValueOrDefault("@sdSeller.ContractClub.Name") is not string name) return false;
        if (requireYouth && !Development.InRange(values.GetValueOrDefault("@sdSeller.Age") as double?)) return false;
        target.ClubRef = target.Player.ClubRef = club;
        target.Player.Club = name;
        return true;
    }

    internal static bool IsDepthCandidate(Target target) => target.Verdict.Reason is Verdict.DepthSigningReason or Verdict.DepthPotentialReason or Verdict.UpgradeReason
        && SquadEval.SigningForDepth(target.Player.Position);

    internal static string NormalizeOfferGroup(string group) => group == "WB" ? "FB" : group;

    internal static string OfferGroup(string position) => NormalizeOfferGroup(Verdict.Group(position)) ?? "?";

    internal static bool CanAffordBeforeInquiry(Target target, Finance.State money)
    {
        var room = AcquisitionBudget.For(money, OfferGroup(target.Player.Position));
        if (!room.CanSpend || Planner.Id(target.ClubRef) <= 0 || room.WageForOffer <= 0
            || target.Player.WageGbp > room.WageForOffer) return false;
        double rate = TransferCurrency.DisplayRate;
        double transferRoom = money.TransferBudget - room.FeeReservations * rate;
        double? fee = Verdict.Money(target.Player.ValueText, upper: false) * Negotiation.StatusFactor(target.Player.TransferStatus);
        if (transferRoom <= 0 || fee * rate > transferRoom) return false;
        return AcquisitionBudget.AcquisitionCostBlock(Settings.Current.acquisitionCostLimitGbp,
            fee > 0 ? Verdict.Tco(target.Player, fee.Value) * rate : null,
            AcquisitionBudget.CostCommitments()) == null;
    }

    static bool AvailableForInquiry(long id, DateTime day, HashSet<long> outgoing)
        => id > 0 && !outgoing.Contains(id) && !Negotiation.Pursuing(id) && !Negotiation.EndedRecently(id, day);

    // the verdicts are made again at the next read (the squad they are compared with has changed)
    internal static void ForgetShortlist() => s_shortlist = default;

    // an offer round that could not be done or finished is made again on the next day FM is moved to, not at the next
    // weekly round
    static (string Save, DateTime Day) s_roundLeft;
    internal static void LeaveRound() { if (Ctx.CurrentGameDay is DateTime day) s_roundLeft = (Ctx.SaveKey, day.Date); }
    internal static bool RoundLeft(DateTime today) => s_roundLeft.Save != null && s_roundLeft.Save == Ctx.SaveKey && today.Date > s_roundLeft.Day;

    internal static async Task<string> Daily(long? onlyPlayerId = null, ISet<string> onlyGroups = null)
    {
        if (!AcquisitionEnabled || !await OfferGate.WaitAsync(0)) return null;
        try
        {
            if (!await Ctx.Load() || !SquadEval.AbilitiesReady) return null;
            var scope = Ctx.Scope;
            if (onlyPlayerId == null && onlyGroups == null) s_roundLeft = default;
            var priorities = WindowPlan.AcquisitionPriorities();
            var requestedGroups = onlyGroups;
            bool topAtStart = Development.Blocked(SquadEval.Needs);
            if (priorities.Count > 0)
            {
                onlyGroups = onlyGroups == null ? priorities : priorities.Where(onlyGroups.Contains).ToHashSet();
                if (onlyGroups.Count == 0) return null;
            }
            async Task<bool> Same() => AcquisitionEnabled && await Ctx.Load() && Ctx.Scope == scope && SquadEval.AbilitiesReady
                && priorities.SetEquals(WindowPlan.AcquisitionPriorities()) && topAtStart == Development.Blocked(SquadEval.Needs);
            // A direct contract can fill the position before a fee offer or a loan.
            var signed = await FreeSignings.Send(onlyPlayerId, requestedGroups, Same);
            if (!await Same()) return signed;
            var switching = Deadline.StarterGaps().Where(group => Deadline.SwitchDue(group)
                && (onlyGroups == null || onlyGroups.Contains(group))).ToHashSet();
            bool avoidLoans = SdJudgement.Current.AvoidLoans;
            if (SdJudgement.Current.LoanMarket)
                switching.UnionWith(WindowPlan.LoanGroups().Where(group => CoverOnly(group) && (onlyGroups == null || onlyGroups.Contains(group))));
            var fallback = onlyPlayerId == null && !avoidLoans && switching.Count > 0 ? await LoanBids.Send(switching, Same) : null;
            if (!await Same()) return fallback ?? signed;
            var bought = await SubmitNewOffers(onlyPlayerId, onlyGroups);
            bool same = await Same();
            var remaining = (onlyGroups ?? WindowPlan.LoanGroups().ToHashSet()).ToHashSet();
            if (avoidLoans) remaining.UnionWith(switching);
            else remaining.ExceptWith(switching);
            var loaned = same && onlyPlayerId == null && remaining.Count > 0 ? await LoanBids.Send(remaining, Same) : null;
            var youth = same ? await SubmitYouthOffer(onlyPlayerId, requestedGroups, Same) : null;
            var said = string.Join(" / ", new[] { bought, signed, fallback, loaned, youth }.Where(text => text != null));
            return said.Length > 0 ? said : null;
        }
        finally { OfferGate.Release(); }
    }

    // this season the position only wants cover: nobody to start
    static bool CoverOnly(string group)
        => SquadEval.SeasonNeeds.Where(need => NormalizeOfferGroup(need.Group) == group).ToList() is { Count: > 0 } needs
            && needs.All(need => !need.Starter && !need.Vacant && SquadEval.IsDepthNeed(need));

    static async Task<string> SubmitNewOffers(long? onlyPlayerId, ISet<string> onlyGroups)
    {
        if (!await Ctx.Load() || Ctx.CurrentGameDay is not DateTime day || Ctx.SaveKey is not string club) return null;
        var session = await ManagerReview.CurrentSession();
        if (session == null) return null;
        if (await AgentInquiries.OfferBlock(day) is string early) return onlyPlayerId == null ? null : "オファーは出さない：" + early;

        async Task<bool> StillCurrent() => AcquisitionEnabled && await Ctx.Load() && Ctx.SaveKey == club
            && Ctx.CurrentGameDay == day && await ManagerReview.CurrentSession() == session && AcquisitionEnabled && SquadEval.AbilitiesReady;

        // no count limits: the budget's exposure check
        // (MakeOffer) is the limit; the day's offer round stops after OfferRoundSeconds so the daily run stays quick
        var clock = System.Diagnostics.Stopwatch.StartNew();
        const int OfferRoundSeconds = 90;
        await Negotiation.ReconcileBeforeNewOffers();
        if (!await StillCurrent()) return null;
        SquadEval.NeedsAfterSignings();
        var needs = SquadEval.Fresh ? SquadEval.ActiveNeedGroups : new();
        if (needs.Remove("WB")) needs.Add("FB");
        if (onlyGroups != null) needs.IntersectWith(onlyGroups);
        if (needs.Count == 0 && onlyGroups != null) return null;

        var money = await Finance.Read();
        if (!AcquisitionBudget.CanSpend(money))
            return "オファーは出さない（財政）：" + string.Join("、", money.Warnings);
        var listed = await Candidates();
        var all = listed.Where(target => !target.InquiryOnly && (needs.Contains(OfferGroup(target.Player.Position))
            && SquadEval.ActiveNeeds.Any(need => !need.Injury && SquadEval.NeedMatchesPosition(need, target.Player.Position))
            || onlyGroups == null && WindowPlan.UpgradeTarget(target))).ToList();
        var urgent = Departures.Urgent();
        var candidates = all.Where(target => (onlyPlayerId == null || Planner.Id(target.Ref) == onlyPlayerId)
            && RegistrationSlots.DeadlineSigningBlock(Planner.Id(target.Ref), target.Player) == null
            && (!SquadEval.SigningForDepth(target.Player.Position)
                || YouthEval.Fresh)
            && Verdict.DepthBlock(target.Player) == null
            && SigningFitness.ReportBlock(target.Player) == null
            && IsFormalCandidate(target.Verdict.Verdict, SquadEval.SigningNeeded(target.Player.Position))
            && CanAffordBeforeInquiry(target, money)).ToList();
        // why a position in need gets no bid today, once a day (the offers were few and the log
        // did not say what held them)
        ReportHeldPositions(needs, all, candidates, money, day);
        if (candidates.Count == 0 || !await StillCurrent()) return null;

        var outgoing = await Negotiation.PlayersWithOffers(all.Select(target => Planner.Id(target.Ref)));
        if (outgoing == null)
        {
            if (onlyPlayerId == null) LeaveRound();
            return "FMの移籍活動を確認できない。獲得オファーは" + (onlyPlayerId == null ? "次の日付でやり直す。" : "保留。");
        }
        // an offer in FM the app does not track (the manager's own) holds the position; the app's own loan bids do not:
        // a stopgap loan waiting for its reply does not stop the signing
        // (Osula's loan bid, sent before the starter rule, held ST from 8/8)
        var live = all.Where(target => outgoing.Contains(Planner.Id(target.Ref)) && !Negotiation.Pursuing(Planner.Id(target.Ref))
            && !LoanBids.Pursuing(Planner.Id(target.Ref))).ToList();
        var results = new List<string>();
        var alternatives = new List<(string Group, string Side, bool Depth, List<Target> Candidates)>();
        // a left and a right place each have a round of their own; one who plays on both sides stands for both
        foreach (var group in candidates.SelectMany(target => SquadEval.SidesFor(target.Player.Position).Select(side => (Target: target, Side: side)))
            .GroupBy(row => (Position: OfferGroup(row.Target.Player.Position), row.Side, Depth: SquadEval.SigningForDepth(row.Target.Player.Position)), row => row.Target)
            .OrderByDescending(positions => positions.Any(target => SquadEval.StarterWanted(target.Player.Position)))
            .ThenByDescending(positions => positions.Any(target => UrgentSigning(target.Player.Position, urgent)))
            .ThenBy(positions => WindowPlan.Order(positions.Key.Position))
            .ThenBy(positions => positions.Key.Depth))
        {
            var (position, side, depth) = group.Key;
            string place = SquadEval.PlaceName(position, side);
            if (!depth && LoanBids.OpenStarter(position, side)) continue;
            // a DoF who uses the loan market waits for the club's answer before he pays for cover
            if (depth && SdJudgement.Current.LoanMarket && LoanBids.Open(position, side)) continue;
            if (Negotiation.PlaceTaken(position, depth, side) || FreeSignings.Open(position, side))
            {
                if (onlyPlayerId == null)
                    alternatives.Add((position, side, depth, group.ToList()));
                continue;
            }
            var liveHere = live.Where(target => OfferGroup(target.Player.Position) == position
                && (side == null || SquadEval.MatchesSide(side, target.Player.Position))).ToList();
            if (liveHere.Count > 0)
            {
                if (s_heldReported.Save == Ctx.SaveKey && s_heldReported.Day == day && s_heldReported.Groups.Add(place + ":live"))
                    Log.Add($"獲得オファー：{place}は今日は出さない。FMで当アプリの管理外のオファーが進行中（"
                        + string.Join("、", liveHere.Select(target => target.Player.Name)) + "）");
                continue;
            }
            var brokeDown = group.Where(BrokeDown).Select(target => target.Player.Name).ToList();
            if (brokeDown.Count > 0 && s_brokeDownReported != (Ctx.SaveKey, day, place))
            {
                s_brokeDownReported = (Ctx.SaveKey, day, place);
                Log.Add($"獲得オファー：{place}：{string.Join("、", brokeDown)}はこの移籍期間に交渉決裂。ほかの候補を優先");
            }
            // a bid that cannot go out (his fee, wage or terms) leaves the position to the next candidate of the same round
            var refused = new HashSet<string>();
            while (true)
            {
                (Target Target, AgentScreen Screen) best = default;
                int bestTier = 0;
                var skipped = new Dictionary<string, int>();
                var named = new Dictionary<string, List<string>>();
                void Skip(string why, string who = null)
                {
                    skipped[why] = skipped.GetValueOrDefault(why) + 1;
                    if (who == null) return;
                    if (!named.TryGetValue(why, out var list)) named[why] = list = new();
                    list.Add(who);
                }
                var wages = CoverWagePoints(all);
                double bestScore = double.NegativeInfinity;
                // the same order the acquisition list shows: those whose terms already look reachable first
                foreach (var (target, tier, expected) in group.Where(target => !refused.Contains(target.Ref)).Select(target => (Target: target,
                        Tier: (BrokeDown(target) ? 8 : 0) + (RefusedLately(target, day) ? 4 : 0) + (LateInRound(target, money) ? 3 : 2 - Verdict.RecruitmentRank(target.Player)),
                        Score: target.Score + wages(target, null).Points))
                    .OrderBy(row => row.Tier).ThenByDescending(row => row.Score).Select(row => (row.Target, row.Tier, row.Score)))
                {
                    // what he asks can only take points off, so nobody further down can pass the best one
                    if (best.Target != null && (tier > bestTier || expected < bestScore)) break;
                    if (clock.Elapsed.TotalSeconds > OfferRoundSeconds)
                    {
                        results.Add($"今日のオファー処理は{OfferRoundSeconds}秒で区切り、残りは翌日");
                        if (onlyPlayerId == null) LeaveRound();
                        return Report();
                    }
                    if (!AvailableForInquiry(Planner.Id(target.Ref), day, outgoing)) { Skip("交渉中・再オファー待ち"); continue; }
                    if (!CanAffordBeforeInquiry(target, money)) { Skip("予算に収まらない"); continue; }
                    if (!await StillCurrent()) return Report();
                    var recorded = await ScreenAgent(target, money, ask: false);
                    // who and why (Maatsen, Kayode and Hickey stood 「条件適合」 in the list while the FB round
                    // only said 「代理人の条件で見送り 4人」)
                    if (recorded?.Status == "見送り")
                    {
                        Skip("代理人の条件で見送り", $"{target.Player.Name}（{recorded.Reason}）");
                        continue;
                    }
                    var screen = await ScreenAgent(target, money);
                    if (!screen.Keep) Skip(screen.Reason ?? "代理人の条件が合わない", target.Player.Name);
                    if (screen.Keep && Verdict.ClearFirstChoice(target.Player)
                        && Unrealistic(target, screen, money) is string terms)
                    {
                        Skip(terms, target.Player.Name);
                        continue;
                    }
                    double score = target.Score + wages(target, screen).Points;
                    if (screen.Keep && (best.Target == null || score > bestScore
                        || score == bestScore && screen.WageUpperGbp < best.Screen.WageUpperGbp))
                        (best, bestTier, bestScore) = ((target, screen), tier, score);
                }
                if (best.Target == null)
                {
                    if (skipped.Count > 0)
                        Log.Add($"獲得オファー：{place}{(depth ? "（控え）" : "")}は今日は出さない。候補{group.Count()}人："
                            + string.Join("／", skipped.OrderByDescending(pair => pair.Value).Select(pair => $"{pair.Key} {pair.Value}人"
                                + (named.TryGetValue(pair.Key, out var who) ? "：" + string.Join("、", who) : ""))));
                    break;
                }
                if (!await StillCurrent()) return Report();
                string result = await MakeOffer(best.Target, best.Screen, StillCurrent, side: side);
                results.Add(result);
                if (OnlyThisOneFails(result))
                {
                    refused.Add(best.Target.Ref);
                    s_refused[(club, Planner.Id(best.Target.Ref))] = day;
                    continue;
                }
                if (onlyPlayerId == null && result?.StartsWith(OfferSent, StringComparison.Ordinal) == true)
                    alternatives.Add((position, side, depth, group.Where(target => target.Ref != best.Target.Ref).ToList()));
                break;
            }
        }

        foreach (var slot in alternatives)
        {
            string place = SquadEval.PlaceName(slot.Group, slot.Side), key = $"{place}:{slot.Depth}:代替候補";
            if (s_heldReported.Groups.Contains(key)) continue;
            if (clock.Elapsed.TotalSeconds > OfferRoundSeconds || !await StillCurrent()) return Report();
            var availableMoney = await Finance.Read();
            if (!await StillCurrent()) return Report();
            string next = null;
            var score = OfferScore(all);
            foreach (var target in slot.Candidates.OrderBy(BrokeDown).ThenBy(target => LateInRound(target, availableMoney)).ThenByDescending(target => Verdict.RecruitmentRank(target.Player)).ThenByDescending(score))
            {
                if (clock.Elapsed.TotalSeconds > OfferRoundSeconds || !await StillCurrent()) return Report();
                long id = Planner.Id(target.Ref);
                if (!AvailableForInquiry(id, day, outgoing) || LoanBids.Pursuing(id) || FreeSignings.Pursuing(id)
                    || !CanAffordBeforeInquiry(target, availableMoney)) continue;
                var screen = await ScreenAgent(target, availableMoney, ask: false);
                if (screen == null && await StillCurrent()) screen = await ScreenAgent(target, availableMoney);
                if (Unrealistic(target, screen, availableMoney) != null) continue;
                next = target.Player.Name;
                break;
            }
            if (!await StillCurrent()) return Report();
            s_heldReported.Groups.Add(key);
            var internalCover = SquadEval.Hands(slot.Group).Where(player => player.IsInjured == false
                && (slot.Side == null || SquadEval.MatchesSide(slot.Side, player.Position))
                && !InjuryCover.Last.Any(injury => injury.Id == player.Id))
                .OrderByDescending(player => PlayingTimeRoles.IsRegular(player.PlayingTime))
                .ThenByDescending(player => player.Level).FirstOrDefault();
            Log.Add($"補強計画：{place}（{(slot.Depth ? "控え" : "主力・ローテーション")}）は交渉中。"
                + (next == null ? "予算と代理人条件を確認できた完全移籍の代替候補なし" : $"次の完全移籍候補 {next}。現在の予算と代理人条件で検討可能")
                + (internalCover == null ? "。内部起用可能な選手は未確認" : $"。現有戦力の起用候補 {internalCover.Name}（{internalCover.PlayingTime}）"));
        }
        return Report();
        string Report() => results.Count == 0 ? null : string.Join(" / ", results);
    }
    static (string Save, DateTime Day, HashSet<string> Groups) s_heldReported;

    static void ReportHeldPositions(ISet<string> needs, List<Target> all, List<Target> candidates, Finance.State money, DateTime day)
    {
        if (s_heldReported.Save != Ctx.SaveKey || s_heldReported.Day != day) s_heldReported = (Ctx.SaveKey, day, new());
        foreach (var (group, side) in needs.SelectMany(group => SquadEval.Sides(SquadEval.ActiveNeeds.Where(need => !need.Injury
            && NormalizeOfferGroup(need.Group) == group)).Select(side => (group, side))))
        {
            bool Here(Target target) => OfferGroup(target.Player.Position) == group && (side == null || SquadEval.MatchesSide(side, target.Player.Position));
            string place = SquadEval.PlaceName(group, side);
            if (candidates.Any(Here) || !s_heldReported.Groups.Add(place)) continue;
            var here = all.Where(Here).ToList();
            string why = here.Count == 0
                ? "比較できる候補がいない"
                : string.Join("／", here.Select(target => OfferBlock(target, money) ?? "代理人の条件の確認待ち")
                    .GroupBy(reason => reason).OrderByDescending(reasons => reasons.Count())
                    .Select(reasons => $"{reasons.Key} {reasons.Count()}人"));
            Log.Add($"獲得オファー：{place}は今日は出さない。{why}");
        }
    }

    // A concern (age line, resale, price) puts him lower in the order. It never leaves a position in need empty.
    static bool IsFormalCandidate(string verdict, bool needed)
        => verdict == Verdict.Sign || needed && verdict == Verdict.Stretch;

    static bool UrgentSigning(string position, ISet<string> departures)
        => departures.Contains(OfferGroup(position))
            || Deadline.DaysLeft.HasValue && SquadEval.StarterWanted(position);

    // Nothing was sent, and the reason is his alone. A bid whose sending is in doubt, the finances or a position already
    // under way stop the position instead.
    internal static bool OnlyThisOneFails(string result)
        => result?.StartsWith("出さない", StringComparison.Ordinal) == true && !result.StartsWith("出さない（枠）", StringComparison.Ordinal)
            // no place left for a player trained abroad: one trained here may still have one
            || result?.Contains("の獲得を保留。登録締切日：", StringComparison.Ordinal) == true;

    // who could not be bid for in the last rounds comes after the others, so the next round does not begin with him again
    static readonly Dictionary<(string Save, long Id), DateTime> s_refused = new();
    static bool RefusedLately(Target target, DateTime day)
        => s_refused.TryGetValue((Ctx.SaveKey, Planner.Id(target.Ref)), out var at) && day >= at
            && (day - at).TotalDays < Settings.Current.offerRetryDays;

    static (string Save, DateTime Day, string Group) s_brokeDownReported;

    // A failed deal stays behind fresh candidates even when the ordinary retry wait expires.
    internal static bool BrokeDown(Target target)
        => Planner.Id(target.Ref) is long id && (Negotiation.BrokeDown(id) || FreeSignings.BrokeDown(id) || LoanBids.BrokeDown(id));

    internal const string RepeatReason = "この移籍期間に決裂した条件のため再提示しない";

    static bool LateInRound(Target target, Finance.State money)
        => RecentAgentScreen(target.Ref) is { Keep: true } screen && Unrealistic(target, screen, money) != null;

    // why the offer round would not bid for him even with his agent's terms fitting (null: it would) — the same
    // conditions as SubmitNewOffers, for the acquisition list
    internal static string OfferBlock(Target target, Finance.State money)
    {
        string group = OfferGroup(target.Player.Position);
        if (SigningFitness.ReportBlock(target.Player) is string medical) return medical;
        if (WindowPlan.AcquisitionPriorityHold(group, target.Player.Position) is string hold) return hold;
        var sides = SquadEval.SidesFor(target.Player.Position);
        var needs = SquadEval.Fresh ? SquadEval.ActiveNeedGroups : new();
        if (needs.Remove("WB")) needs.Add("FB");
        bool upgradeOnly = WindowPlan.UpgradeTarget(target)
            && !(needs.Contains(group) && SquadEval.ActiveNeeds.Any(need => SquadEval.NeedMatchesPosition(need, target.Player.Position)));
        if (target.InquiryOnly || !upgradeOnly && (!needs.Contains(group)
            || !SquadEval.ActiveNeeds.Any(need => SquadEval.NeedMatchesPosition(need, target.Player.Position))))
            return Verdict.PositionSurplus(target.Player.Position) ? "選手層が足りているため計画外の獲得を保留"
                : SquadEval.Needs.Any(need => SquadEval.NeedMatchesPosition(need, target.Player.Position)) ? LaterHold : "要補強のポジションではない";
        if (!upgradeOnly && SquadEval.ActiveNeeds.Where(need => SquadEval.NeedMatchesPosition(need, target.Player.Position)).All(need => need.Injury))
            return "負傷の穴埋めは貸出で";
        if (RegistrationSlots.DeadlineSigningBlock(Planner.Id(target.Ref), target.Player) is string blocked) return blocked;
        if (target.Player.Unemployed == true)
        {
            if (!FreeSignings.Candidates(new[] { target }, group, Departures.Urgent().Contains(group)).Any()) return "SD見送り";
            if (money is not { Known: true } || !AcquisitionBudget.CanSpend(money)) return "財政で停止中";
            bool cover = SquadEval.SigningForDepth(target.Player.Position);
            return sides.All(side => FreeSignings.Open(group, side) || LoanBids.Open(group, side) || Negotiation.PlaceTaken(group, cover, side)) ? "同じポジションで交渉中" : null;
        }
        bool depth = SquadEval.SigningForDepth(target.Player.Position);
        if (depth && !YouthEval.Fresh) return "昇格候補の評価待ち";
        if (Verdict.DepthBlock(target.Player) is string insufficient) return insufficient;
        if (!IsFormalCandidate(target.Verdict.Verdict, SquadEval.SigningNeeded(target.Player.Position)))
            return target.Verdict.Verdict == Verdict.Stretch ? "背伸びは要補強のポジションだけ"
                : target.Verdict.Verdict == Verdict.ScoutFirst ? "先にスカウト" : "SD見送り";
        if (money is not { Known: true } || !AcquisitionBudget.CanSpend(money)) return "財政で停止中";
        if (!CanAffordBeforeInquiry(target, money)) return "今の予算に収まらない";
        if (sides.All(side => Negotiation.PlaceTaken(group, depth, side) || LoanBids.Open(group, side) || FreeSignings.Open(group, side))) return "同じポジションで交渉中";
        return null;
    }

}
