using System.Text.RegularExpressions;

namespace WithDirector;

internal static partial class ContractRenewals
{
    const string DemandPath = "@agentPlayer.PlayerAgentDemands";
    const string AgentPath = "@agentPlayer.Agent";
    const string AgentNpcPath = "@agentActions.PrimaryNpcWithActions";
    // FM answers null for both the player's agent and his report's agent: no 「代理人と移籍可否の協議」 on his screen either
    // (checked on Ethan Mbappé against Julio Soler, Bayer test save). 46 of 137 candidates there.
    internal const string NoAgentReason = "代理人がいない（FMに照会の手段がない）";
    // Detailed: this answer came right after the "you have not told us everything" question, so the agent has laid out
    // all the demands. A playing time missing from such an answer is no demand at all, not an unknown.
    internal sealed record AgentAdvice(string Interest, List<string> Wants, string PlayingTime, bool HasPromises, bool Detailed = false,
        DateTime? AnsweredOn = null, List<string> Promises = null)
    {
        internal bool Refuses => Interest is "興味なし" or "まったく興味なし"
            || Wants.Any(want => want.Contains("契約を更新するつもりはない") || want.Contains("交渉に応じる気はない"));
    }

    static DateTime? ReplyDay(Dictionary<string, object> report)
    {
        if (Field(report, "CqMA") is not string date) return null;
        var match = Regex.Match(date, @"\bData1\s*=\s*(\d+)");
        if (!match.Success || !int.TryParse(match.Groups[1].Value, out int encoded)) return null;
        int year = encoded >> 17, dayOfYear = (encoded >> 8) & 0x1ff;
        // 1900/1/1: FM's empty report for an agent nobody has asked (an interest level, no agent, no demands). Read as
        // an old answer it put 31 of 41 players off the list and stopped the first inquiry (Tottenham)
        if (year <= 1900 || year > 9999 || dayOfYear < 1 || dayOfYear > (DateTime.IsLeapYear(year) ? 366 : 365)) return null;
        return new DateTime(year, 1, 1).AddDays(dayOfYear - 1);
    }

    static bool IsCurrentReport(Dictionary<string, object> report, DateTime? day, int maxAgeDays = 0)
        => day.HasValue && ReplyDay(report) is DateTime answer
            && (day.Value.Date - answer).TotalDays >= 0 && (day.Value.Date - answer).TotalDays <= maxAgeDays;

    // Any dated answer of the asked kind: when to ask again is decided by the transfer window (AgentInquiries).
    static AgentAdvice ParseAdvice(object value, bool renewal)
    {
        var report = Map(value);
        if (!IsCurrentReport(report, Ctx.CurrentGameDay, int.MaxValue) ||Field(report, "meqL") is not bool forRenewal || forRenewal != renewal || Field(report, "p0in") is not string interest
            || string.IsNullOrWhiteSpace(interest))
            return null;
        var rows = List(Field(report, "j AI"))?.OfType<Dictionary<string, object>>().ToList() ?? new();
        var wants = rows.Select(row => Field(row, "3mae") as string)
            .Where(text => !string.IsNullOrWhiteSpace(text)).ToList();
        string playingTime = rows.Where(row => Field(row, "fPst") is double type && type == 1)
            .Select(row => Field(row, "3mae") as string).FirstOrDefault();
        var promises = rows.Where(row => Field(row, "fPst") is double type && type is 3 or 13).ToList();
        return new(interest, wants, playingTime, promises.Count > 0, AnsweredOn: ReplyDay(report),
            Promises: promises.Select(row => Field(row, "3mae") as string ?? "").ToList());
    }

    // The acquisition list reads every candidate's answer. One request per player, plus one for the manager, took
    // about 18 s for 145 players; the same two properties for 20 players in one request came back
    // identical in about 1/20 of the time. Held only while the list is being built; a player asked meanwhile leaves it.
    const int PrefetchSize = 20;
    static readonly System.Collections.Concurrent.ConcurrentDictionary<string, Dictionary<string, object>> Prefetched = new();
    static ((string Save, string Session, DateTime? Day) Scope, string Manager) PrefetchedFor;

    internal static async Task PrefetchAcquisitionAgents(IEnumerable<string> playerReferences)
    {
        DropPrefetch();
        var scope = Ctx.Scope;
        var (identity, _) = await Game.Rpc(Read(2, "human"));
        string manager = Field(Map(identity.FirstOrDefault()), "human") as string;
        string context = ContextId.Match(manager ?? "").Value;
        if (scope.Save == null || Planner.Id(manager) <= 0 || context.Length == 0) return;
        PrefetchedFor = (scope, manager);
        var players = playerReferences.Distinct()
            .Select(reference => (Reference: reference, Text: ReferenceText(reference)))
            .Where(row => row.Text != null && Planner.Id(row.Reference) > 0 && ContextId.Match(row.Reference).Value == context);
        foreach (var batch in players.Chunk(PrefetchSize))
        {
            string tag = "agents" + Guid.NewGuid().ToString("N")[..8] + "p";
            var ops = batch.Select((row, i) => Ref(tag + i, row.Text)).ToList();
            ops.Add(Read(6, batch.SelectMany((_, i) => new[] { $"@{tag}{i}.Agent", $"@{tag}{i}.PlayerAgentDemands" }).ToArray()));
            var (reply, _) = await Game.Rpc(ops.ToArray());
            if (scope != Ctx.Scope) { DropPrefetch(); return; }
            if (Map(reply.LastOrDefault()) is not { } read) continue;
            for (int i = 0; i < batch.Length; i++)
            {
                // a player whose answer record did not come back is read on his own later
                if (reply.ElementAtOrDefault(i) is not true || Field(read, $"@{tag}{i}.PlayerAgentDemands") is not { } demands) continue;
                Prefetched[batch[i].Text] = new() { [AgentPath] = Field(read, $"@{tag}{i}.Agent"), [DemandPath] = demands };
            }
        }
    }

    internal static void DropPrefetch()
    {
        Prefetched.Clear();
        PrefetchedFor = default;
    }

    internal static async Task<AgentAdvice> ConsultAcquisitionAgent(string playerReference, bool detailed = false, bool ask = true,
        Action<string> onIssue = null, bool anytime = false, int? again = null)
    {
        var context = ContextId.Match(playerReference ?? "");
        string player = ReferenceText(playerReference);
        if (Planner.Id(playerReference) <= 0 || !context.Success || player == null)
        {
            onIssue?.Invoke("FMの選手参照を照合できない");
            return null;
        }
        string manager = PrefetchedFor.Scope == Ctx.Scope && Prefetched.ContainsKey(player) ? PrefetchedFor.Manager : null;
        if (manager == null)
        {
            var (identity, _) = await Game.Rpc(Read(2, "human"));
            manager = Field(Map(identity.FirstOrDefault()), "human") as string;
        }
        if (Planner.Id(manager) <= 0 || ContextId.Match(manager ?? "").Value != context.Value)
        {
            onIssue?.Invoke("FMの選手と監督を同じロードで照合できない");
            return null;
        }
        return await ConsultAgent(new Session(player, null, context.Groups[1].Value, Planner.Id(manager)),
            renewal: false, detailed: detailed, ask: ask, onIssue: onIssue, anytime: anytime, reask: again);
    }

    // ask = false: only the answer FM already holds is read; nothing is sent to the agent
    static async Task<AgentAdvice> ConsultAgent(Session session, bool renewal = true, bool detailed = false, bool ask = true,
        Action<string> onIssue = null, bool anytime = false, int? reask = null)
    {
        var scope = Ctx.Scope;
        Dictionary<string, object> values = null;
        if (!renewal && PrefetchedFor.Scope == scope) Prefetched.TryGetValue(session.Player, out values);
        if (values == null)
        {
            var (known, _) = await Game.Rpc(Ref("agentPlayer", session.Player), Read(4, AgentPath, DemandPath));
            if (scope != Ctx.Scope) return null;
            values = Map(known.LastOrDefault());
        }
        var advice = ParseAdvice(Field(values, DemandPath), renewal);
        long subject = Planner.Id($"PersonReference[{session.Player}]");
        if (!renewal && advice != null && ReportDate(Field(values, DemandPath)) is string seen
            && Ctx.SaveKey is string key && Settings.Current.fullAgentAnswersBySave.GetValueOrDefault(key)?.GetValueOrDefault(subject) == seen)
            advice = advice with { Detailed = true };
        if (!ask || Game.ReadOnly) return advice;
        if (!renewal && !SquadEval.AbilitiesReady)
        {
            onIssue?.Invoke("スカッド能力評価を再取得中");
            return advice;
        }

        // once per transfer window, acquisitions and renewals alike (AgentInquiries)
        if (scope.Save is not string save || scope.Day is not DateTime today
            || !AgentInquiries.TryGet(save, subject, today, out var record)) return advice;
        // a player with a club waits for the window or its run-up; a renewal or a free player cannot
        anytime |= renewal;
        var season = await AgentInquiries.SeasonFor(today);
        if (scope != Ctx.Scope) return null;
        if (!anytime && season == null)
        {
            if (advice == null) onIssue?.Invoke(await AgentInquiries.WhyNotNow(today));
            return advice;
        }
        DateTime? answered = ReplyDay(Map(Field(values, DemandPath))), sentOn = record?.Asked;
        DateTime? lastAsked = sentOn > answered || answered == null ? sentOn : answered;
        // our own player's renewal does not wait for a transfer window: his agent is asked again on the renewal's own
        // retry interval, sooner when FM shows him asking for a new contract or promised one
        // (Kudus refused and the answer was read for weeks)
        ReaskNote = null;
        bool demand = renewal && SquadEval.Find(subject)?.WantsNewContract == true;
        int retry = demand ? DemandRetryDays : Settings.Current.offerRetryDays;
        bool due = renewal ? lastAsked == null || (today.Date - lastAsked.Value.Date).TotalDays >= retry
            : anytime ? lastAsked == null || AgentInquiries.Due(lastAsked, await ClubContext.OpenWindowStart(today))
            : AgentInquiries.Due(lastAsked, season.Since);
        due |= AgentInquiries.ReaskDue(lastAsked, today, reask);
        if (scope != Ctx.Scope) return null;
        if (due && renewal && advice?.Refuses == true && lastAsked is DateTime refusedOn)
            ReaskNote = $"代理人の拒否（{refusedOn:yyyy/M/d}）から{(int)(today.Date - refusedOn.Date).TotalDays}日"
                + (demand ? "。FMでは本人が新契約を希望・約束あり" : "") + "。聞き直す";
        if (due) advice = null; // an answer from an earlier window
        // FM drops earlier answers when many agents are asked: the one read for this question stands
        else if (advice == null && !renewal && AgentAnswers.Load(save).TryGetValue(subject, out var read) && read.On.Date <= today.Date)
            advice = read.Advice;
        // the follow-up asks for what the answer just given left out, once
        bool followUp = detailed && advice != null;
        if (advice != null && (!detailed || advice.PlayingTime != null || advice.Refuses || advice.Detailed)) return advice;
        if (followUp && record?.FollowedUp is DateTime followed && followed >= advice.AnsweredOn) return advice;
        if (advice == null && !due)
        {
            onIssue?.Invoke("この移籍期間は照会済み。次の移籍期間まで再照会しない");
            return null;
        }

        var agent = Field(values, AgentPath) as string;
        long agentId = Planner.Id(agent);
        var wrappedPlayer = $"PersonReference[{session.Player}]";
        if (agentId == 0 || ContextId.Match(agent ?? "").Groups[1].Value != session.Context)
        {
            var held = Map(Field(values, DemandPath));
            onIssue?.Invoke(agentId == 0 && values?.ContainsKey(AgentPath) == true && held != null && Field(held, "Agen") == null
                ? NoAgentReason : "FMの代理人参照を照合できない");
            return advice;
        }
        long playerId = Planner.Id(wrappedPlayer);

        // The same reference and low-interest question recorded from the agent popup.
        string conversation = $"825307168:23,846619749:-8388609,879379314:1,1198877028:{session.Context},1226860613:-1,1348620377:{session.Manager},1416067175:{(renewal ? 8001 : 8000)},1767523180:{agentId},1985038696:{playerId}";
        object[] setup =
        {
            Ref("agentRenewal", conversation), Var("agentSpeak", "@agentRenewal.SpeakTo"),
            Var("agentActions", "@agentSpeak.Actions"),
        };
        var (available, _) = await Game.Rpc(setup.Append(Read(4, AgentNpcPath)).ToArray());
        var npc = Map(Field(Map(available.LastOrDefault()), AgentNpcPath));
        if (Planner.Id(Field(npc, " J1h") as string) != agentId)
        {
            onIssue?.Invoke("FMの代理人会話を開けない");
            return advice;
        }
        var actions = List(Field(Map(Field(npc, "acti")), "Wqt6"));
        var (group, question, responseCode) = FindAgentQuestion(actions, renewal, detailed, advice != null);
        // the follow-up is gone with the talk the answer came in: the first question once more opens it again
        bool again = question < 0 && MissedFollowUp(followUp, record, advice?.AnsweredOn, today, season?.Since);
        if (again) (group, question, responseCode) = FindAgentQuestion(actions, renewal, detailed: false, hasReply: false);
        if (question < 0)
        {
            onIssue?.Invoke("FMに有効な代理人の照会ボタンがない");
            return advice;
        }
        if (scope != Ctx.Scope || !await Ctx.MatchesLiveTeam() || scope != Ctx.Scope
            || !renewal && !SquadEval.AbilitiesReady) return advice;

        // kept before sending: a question that went out must not be repeated, whether or not its answer is read
        var asking = again ? new AgentInquiries.Sent(today.Date, Again: today.Date)
            : followUp ? new AgentInquiries.Sent(lastAsked ?? today.Date, today.Date, record?.Again) : new AgentInquiries.Sent(today.Date);
        if (!AgentInquiries.Set(save, subject, asking))
        {
            onIssue?.Invoke("代理人照会の記録を保存できないため送らない");
            return advice;
        }
        Prefetched.TryRemove(session.Player, out _); // his record is about to change
        var (sent, _) = await Game.Rpc(setup.Concat(new object[]
        {
            Var("agentNpc", AgentNpcPath),
            new
            {
                op = "event", id = "00000022", target = "@agentRenewal.SpeakTo",
                data = new
                {
                    record = new
                    {
                        @base = new { @ref = "@agentNpc", field = new object[] { "acti", "Wqt6", group, "5CDl", question } },
                        keep = new[] { "zcpV", "sf3p", "BuQp", "BuQv", "acdt" },
                        set = new Dictionary<string, object>
                        {
                            [" J1h"] = new { @ref = "@agentNpc", field = new object[] { " J1h" } },
                        },
                    },
                },
            },
            new { op = "wait", ms = 700 },
        }).ToArray());
        if (sent.ElementAtOrDefault(4) is not true)
        {
            AgentInquiries.Set(save, subject, record);
            onIssue?.Invoke("常駐版からFMへ代理人照会を送れなかった");
            return advice;
        }

        AgentAdvice answer = null;
        object report = null;
        for (int attempt = 0; attempt < 3 && scope == Ctx.Scope; attempt++)
        {
            if (attempt > 0) await Task.Delay(350);
            var (updated, _) = await Game.Rpc(Ref("agentPlayer", session.Player), Read(3, DemandPath));
            if (scope != Ctx.Scope) return null;
            report = Field(Map(updated.LastOrDefault()), DemandPath);
            if (IsCurrentReport(Map(report), scope.Day) && (answer = ParseAdvice(report, renewal)) != null) break;
        }
        if (answer == null)
        {
            onIssue?.Invoke("代理人への照会は送信済み。FMの返答記録を読めない");
            return advice;
        }
        // 1804 is the follow-up to a first answer ("not everything was disclosed"): the agent now gives every demand
        if (responseCode != 1804) return answer;
        if (ReportDate(report) is string date)
        {
            if (!Settings.Current.fullAgentAnswersBySave.TryGetValue(save, out var full))
                Settings.Current.fullAgentAnswersBySave[save] = full = new();
            full[subject] = date;
            Settings.Save();
        }
        return answer with { Detailed = true };
    }

    // an answer of an earlier day that left his playing time out, not asked again in this window yet
    internal static bool MissedFollowUp(bool followUp, AgentInquiries.Sent record, DateTime? answered, DateTime today, DateTime? since)
        => followUp && answered?.Date < today.Date && (record?.Again is not DateTime again || AgentInquiries.Due(again, since));

    static (int Group, int Question, int Code) FindAgentQuestion(List<object> actions, bool renewal, bool detailed, bool hasReply)
    {
        int[] preferred = renewal ? new[] { 3002 } : detailed && hasReply ? new[] { 1804 }
            : detailed ? new[] { 1001, 1000, 1002, 1003 } : new[] { 1002, 1001, 1000, 1003 };
        foreach (int code in preferred)
            for (int group = 0; actions != null && group < actions.Count; group++)
            {
                var action = Map(actions[group]);
                if (renewal && Field(action, "9hWl") as string != "やや興味あり") continue;
                var questions = List(Field(action, "5CDl"));
                int question = questions?.FindIndex(item => Field(Map(item), "even") is 34d
                    && Field(Map(item), "sf3p") is double response && response == code) ?? -1;
                if (question >= 0) return (group, question, code);
            }
        return (-1, -1, -1);
    }

    static string ReportDate(object report) => Field(Map(report), "CqMA") as string;

    const string Proceed = "延長交渉へ（編成方針と週給の範囲が合う）";

    static (double? Min, double? Max) RenewalAgentWage(AgentAdvice advice)
    {
        var pay = advice?.Wants.FirstOrDefault(want => want.Contains("週給") && want.Contains("給与"));
        return (TransferCurrency.ToPounds(pay, Verdict.Money(pay, upper: false)),
            TransferCurrency.ToPounds(pay, Verdict.Money(pay, upper: true)));
    }

    static double RenewalWageLimit(Row row, Finance.State finance, AgentAdvice advice)
    {
        double? agentLimit = RenewalAgentWage(advice).Max;
        if (!finance.Known || !finance.PassingFfp || !double.IsFinite(finance.WageRoomAfterDeals)
            || agentLimit is not > 0 || !double.IsFinite(row.Player.RenewalWageCeiling)) return 0;
        double room = Math.Max(0, row.Player.WageGbp + finance.WageRoomAfterDeals);
        return Math.Min(Math.Min(PermittedCeiling(row.Player), room), agentLimit.Value);
    }

    // the manager's 許可 is an order to renew (監督ボタン＞プランナー＞SD): the SD's comparison with
    // the peers no longer holds him back, only the top of his role's wage band and the budget do
    internal static double PermittedCeiling(SquadEval.Player player)
        => Settings.Current.RenewalPermitted(player.Id) && WageStructure.Cap(player.Role) is double cap && cap > player.RenewalWageCeiling
            ? cap : player.RenewalWageCeiling;

    static string PermittedNote(SquadEval.Player player)
        => PermittedCeiling(player) > player.RenewalWageCeiling ? "。監督の延長許可があるので、上限は役割の週給の帯の上限まで" : "";

    // how a playing-time demand was answered by the last Decide (for the progress log)
    static string PromiseNote;

    // set by ConsultAgent when a permitted renewal's old refusal is asked again (for the progress log)
    static string ReaskNote;

    // the retry wait for a permitted renewal of a player FM shows asking for a new contract or promised one
    internal const int DemandRetryDays = 7;

    internal static string Decide(Row row, AgentAdvice advice, Finance.State finance)
    {
        PromiseNote = null;
        if (advice?.Refuses == true)
            return row.Player.WantsNewContract
                ? $"見送り（代理人は延長の意思なしと回答{(advice.AnsweredOn is DateTime on ? $"（{on:yyyy/M/d}）" : "")}。FMでは本人が新契約を希望・約束あり。{DemandRetryDays}日後に聞き直す）"
                : "見送り（本人に延長の意思がない）";
        if (row.Player.Listed || row.Player.WantsOut) return "見送り（移籍リスト入り、または本人が退団希望）";
        if (!row.Renew) return $"見送り（{row.Player.Contract}）";
        if (advice == null) return AnswerUnread;

        var (minimum, maximum) = RenewalAgentWage(advice);
        if (minimum is not > 0 || maximum is not > 0 || row.Player.WageGbp <= 0)
            return "ERROR 希望週給と現契約の週給を比較できない。未提示。";
        if (!finance.Known || !finance.PassingFfp)
            return "ERROR 給与予算またはFFPの制約。未提示。";
        double wageLimit = RenewalWageLimit(row, finance, advice);
        if (minimum > wageLimit)
            return $"見送り（希望週給の下限 £{minimum:N0} がSDの週給上限 £{wageLimit:N0} を超える。"
                + $"{row.Player.RenewalWageWhy ?? $"現週給£{row.Player.WageGbp:N0}"}、給与予算の余地£{Math.Max(0, finance.WageRoomAfterDeals):N0}{PermittedNote(row.Player)}）";

        // The agent can ask for more years. Apply the limit to our counteroffer in NegotiateTerms.
        // a playing-time or promise demand is judged against the plan, not held:
        // next season's No.1 in the planner, or a regular → the promise is given;
        // in the plan as cover → talks go on with his current role only (NegotiateTerms proposes no other role);
        // out of the plan → no renewal.
        if (advice.HasPromises || advice.Wants.Any(want => want.Contains("先発") || want.Contains("出場時間") || want.Contains("約束")))
        {
            bool firstNext = Planner.Of(row.Player.Id, 1).Any(slot => slot.place == 1) || Planner.Of(row.Player.Id, 2).Any(slot => slot.place == 1);
            // a contract ending this season keeps him off the future planner anyway: not a sign he is unwanted
            bool inPlan = row.Player.Plan[1] != null || row.Player.Plan[2] != null || !Planner.Slots.Any(slot => slot.Season > 0)
                || Ctx.CurrentGameDay is DateTime now && row.End < Planner.SeasonStart(now, 1);
            bool permitted = Settings.Current.RenewalPermitted(row.Player.Id);
            if (!firstNext && row.Player.Role != "主力" && !inPlan && !permitted)
                return "見送り（出場時間の約束を求めるが、来季以降の編成計画にない）";
            // out of the plan but the manager ordered the renewal: talks go on with his current role only
            PromiseNote = firstNext || row.Player.Role == "主力" ? "出場時間の約束：来季1番手・主力として応じる"
                : inPlan ? "出場時間の約束：計画内の控え。今の役割までで交渉"
                : "出場時間の約束：編成計画の外だが監督の延長許可あり。今の役割までで交渉";
        }

        return Proceed;
    }

    internal static async Task ConsultBatch(IEnumerable<Row> rows, Action<string> progress, bool negotiate = false, Func<Task<string>> sessionBlock = null)
    {
        var ready = new List<(Row Row, AgentAdvice Advice)>();
        if (!await NegotiationGate.WaitAsync(0)) { progress("代理人への一括確認は実行中。"); return; }
        try
        {
            if (!await Ctx.Load()) { progress("FMのセーブを確認できない。"); return; }
            var finance = await Finance.Read();
            foreach (var row in rows)
            {
                if (sessionBlock != null && await sessionBlock() is string blocked)
                {
                    progress(blocked);
                    return;
                }
                AgentAdvice advice = null;
                if (!row.Player.Listed && !row.Player.WantsOut && await Resolve(row.Player.Id) is Session session)
                {
                    if (sessionBlock != null && await sessionBlock() is string changed)
                    {
                        progress(changed);
                        return;
                    }
                    advice = await ConsultAgent(session);
                    if (ReaskNote != null) progress($"{row.Player.Name}  {ReaskNote}");
                    // the 自チーム screen marks a player who said he will not renew; a later answer clears it
                    if (advice != null && Ctx.CurrentGameDay is DateTime day
                        && Settings.Current.SetRenewalRefused(row.Player.Id, advice.Refuses ? advice.AnsweredOn ?? day : null))
                        Settings.Save();
                }
                if (row.Player.SituationText is string situation) progress($"{row.Player.Name}  本人の状況（FM）：{situation}");

                string decision = Decide(row, advice, finance);
                progress($"{row.Player.Name}  {decision}" + (decision == Proceed && PromiseNote != null ? $"（{PromiseNote}）" : ""));
                if (decision == Proceed) ready.Add((row, advice));
                if (advice == null) continue;
                progress($"  代理人：{advice.Interest}");
                foreach (var want in advice.Wants) progress($"  ・{want}");
            }
        }
        finally { NegotiationGate.Release(); }

        if (!negotiate || Game.ReadOnly) return;
        foreach (var (row, advice) in ready)
        {
            var finance = await Finance.Read();
            double limit = RenewalWageLimit(row, finance, advice);
            if (limit <= 0 || RenewalAgentWage(advice).Min > limit)
            {
                progress($"{row.Player.Name}  ERROR 交渉前の給与予算またはFFPの制約。未提示。");
                continue;
            }
            await Negotiate(row, limit, line => progress($"{row.Player.Name}  {line}"), sessionBlock);
        }
    }
}
