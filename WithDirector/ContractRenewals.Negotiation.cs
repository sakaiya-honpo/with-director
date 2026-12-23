namespace WithDirector;

internal static partial class ContractRenewals
{
    static readonly SemaphoreSlim NegotiationGate = new(1, 1);
    const string Propose = "条件を提案";
    const string Confirm = "契約をまとめる";
    // proposals before the talks are let go: the DoF's rounds (交渉, 意志の強さ) plus the first (was a fixed 3)
    static int MaxProposals => 1 + SdJudgement.Current.Rounds;
    // from the agent's wage down to an opening below the DoF's limit takes more than a dozen clicks; a click that changes
    // nothing ends the steps
    const int MaxWageSteps = 40;

    // how acquisition talks end when the agent will not come down to the DoF's limit
    const string LimitRefused = "代理人がSDの週給の上限では合意しない。", TalksClosed = "代理人の返答で条件提示が終了。",
        RoundsSpent = "提示回数の上限に達した。契約未成立。";

    static async Task<bool> CashStep(string reference, bool raise, bool wage)
    {
        var (result, _) = await Game.Rpc(Ref("renewalCash", reference), new
        {
            op = "event", id = raise ? "00000033" : "00000034", target = "@renewalCash",
            data = wage ? (int?)8 : null,
        }, new { op = "wait", ms = 280 });
        return result.ElementAtOrDefault(1) is true;
    }

    // An extension adds seasons to the old expiry, including when FM has just switched it to N/A.
    internal static DateTime? RenewalLimit(DateTime expiry, bool shortTerm, int? boardYears)
    {
        int? years = shortTerm ? Math.Min(1, boardYears ?? 1) : boardYears;
        return years is int n ? expiry.Date.AddYears(n) : null;
    }

    static DateTime? TermEnd(Draft draft) => Ctx.CurrentGameDay is DateTime day
        && ContractDays(draft, day) is double days ? day.Date.AddDays(days) : null;

    internal static int EncodeEnd(DateTime end, int original)
        => (end.Year << 17) | (end.DayOfYear << 8) | (original & 255);

    static bool OverLimit(Draft draft, DateTime? limit) => limit.HasValue && TermEnd(draft) > limit;

    static async Task<(Draft Draft, string Error)> Shorten(Session session, Draft draft, DateTime limit)
    {
        if (!draft.EndUnlocked) return (draft, "契約期間が固定され、上限内の対案を入力できない。未提示。");
        var scope = Ctx.Scope;
        if (scope.Day == null || limit <= scope.Day || !OverLimit(draft, limit))
            return (draft, "延長期間を再確認できない。未提示。");
        int code = EncodeEnd(limit, (int)draft.EndDateCode.Value);
        // Only edit the negotiation draft. Preserve FM's record type and date flags.
        const string path = "@renewal.EndDate";
        var (reply, _) = await Game.Rpc(Ref("renewal", session.Reference),
            new { op = "set", path, value = new { record = new { @base = new { @ref = path }, set = new { ptvl = code } } } },
            new { op = "wait", ms = 350 });
        if (scope != Ctx.Scope || reply.ElementAtOrDefault(1) is not true)
            return (draft, "延長の対案を入力できない。未提示。");
        var edited = await ReadDraft(session);
        if (scope != Ctx.Scope || TermEnd(edited) != limit || edited.LengthWarning)
            return (edited, $"FMで対案の満了日 {limit:yyyy/M/d}・契約期間の規則を確認できない。未提示。");
        return (edited, null);
    }

    static async Task<double?> ReadWage(Session session)
    {
        var (result, _) = await Game.Rpc(Ref("renewal", session.Reference), Read(4, "@renewal.Wage"));
        return Field(Map(Field(Map(result.LastOrDefault()), "@renewal.Wage")), "ptvl") as double?;
    }

    static async Task<bool> SendAction(string reference, ActionButton button)
    {
        var (result, _) = await Game.Rpc(ActionOps(reference, button));
        return result.ElementAtOrDefault(4) is true;
    }

    // the ops of SendAction: 0 the session, 1–3 its speaker, 4 the event, 5 the wait
    static object[] ActionOps(string reference, ActionButton button) => new object[]
    {
            Ref("renewal", reference),
            Var("renewalSpeak", "@renewal.SpeakTo"),
            Var("renewalActions", "@renewalSpeak.Actions"),
            Var("renewalNpc", "@renewalActions.PrimaryNpcWithActions"),
            new
            {
                op = "event", id = button.Event.ToString("X8"), target = "@renewal.SpeakTo",
                data = new
                {
                    record = new
                    {
                        @base = new { @ref = "@renewalNpc", field = new object[] { "acti", "Wqt6", button.Index } },
                        keep = new[] { "zcpV", "sf3p", "BuQp", "BuQv", "acdt" },
                        set = new Dictionary<string, object>
                        {
                            [" J1h"] = new { @ref = "@renewalNpc", field = new object[] { " J1h" } },
                        },
                    },
                },
            }, new { op = "wait", ms = 1000 },
    };

    static async Task<List<ActionButton>> ReadStageButtons(string reference)
    {
        if (!await Game.HasSpeakTo(reference)) return new();
        var (result, _) = await Game.Rpc(Ref("renewal", reference),
            Var("renewalSpeak", "@renewal.SpeakTo"), Var("renewalActions", "@renewalSpeak.Actions"),
            Read(4, "@renewalActions.PrimaryNpcWithActions"));
        return ReadButtons(Field(Map(result.LastOrDefault()), "@renewalActions.PrimaryNpcWithActions"));
    }

    static string PreContractReference(Session session) => "825307168:78," + session.Reference["825307168:20,".Length..];

    static async Task<Dictionary<string, object>> ReadPreContract(string reference)
    {
        var scope = Ctx.Scope;
        for (int attempt = 0; attempt < 2; attempt++)
        {
            if (attempt > 0) await Task.Delay(350);
            if (scope != Ctx.Scope) return null;
            var (result, _) = await Game.Rpc(Ref("renewalPre", reference), Read(4, "@renewalPre.IsWillingToEnterNegotiations", "@renewalPre.IsContractNegotiationForTransfer",
            "@renewalPre.NegotiationReadOnly", "@renewalPre.AgreedPlayingTime", "@renewalPre.PromisesList",
            "@renewalPre.AdditionalPromisesList"));
            var fields = Map(result.LastOrDefault());
            if (attempt == 1 || Field(fields, "@renewalPre.AgreedPlayingTime") != null
                && Field(fields, "@renewalPre.NegotiationReadOnly") is bool) return fields;
        }
        return null;
    }

    static async Task<string> OpenNegotiation(Session session, Func<string, bool> acceptablePlayingTime,
        Func<Task<string>> sessionBlock)
    {
        string reference = PreContractReference(session);
        var before = await ReadPreContract(reference);
        if (Field(before, "@renewalPre.IsWillingToEnterNegotiations") is not true
            || Field(before, "@renewalPre.NegotiationReadOnly") is not false)
            return "選手が交渉に応じる状態を確認できない。";
        if (await PromiseBlock(before, session.RolePromiseGroup) is string promised)
            return "新しい約束の内容を確認できない。未提示。" + promised;
        var proposed = PlayingTimeRoles.Normalize(Display(Field(before, "@renewalPre.AgreedPlayingTime")));
        if (string.IsNullOrEmpty(proposed) || !acceptablePlayingTime(proposed))
            return "希望する出場時間が現在の起用条件と一致しない。";

        var buttons = await ReadStageButtons(reference);
        var promises = buttons.FirstOrDefault(button => button.Label == "約束の最終決定" && button.Event == 41);
        if (promises != null)
        {
            if (sessionBlock != null && await sessionBlock() is string promiseBlock) return promiseBlock;
            if (!await SendAction(reference, promises)) return "予備交渉から進めなかった。";
            buttons = await ReadStageButtons(reference);
        }
        var proceed = buttons.FirstOrDefault(button => button.Label == "契約の交渉" && button.Event == 140);
        if (sessionBlock != null && await sessionBlock() is string proceedBlock) return proceedBlock;
        return proceed != null && await SendAction(reference, proceed)
            ? null : "正式交渉へ進める状態を確認できない。";
    }

    // the first wage offered: below what is asked by the DoF's habit. An acquisition whose agent asks far over the limit
    // opens below the limit too, so that there is something left to add
    internal static double OpeningWage(double asked, double limit, double opening, bool acquisition)
        => asked * opening < limit ? asked * opening : acquisition ? limit * opening : limit;

    static bool Settled(Draft draft) => draft.Buttons.Any(button => button.Label == Confirm && button.Event == 41)
        && !draft.Buttons.Any(button => button.Label == Propose);

    static bool Editable(Draft draft) => draft.Wage is > 0 && draft.HasAddOns && draft.WageUnlocked is true
        && draft.Patience is > 0 && draft.Buttons.Any(button => button.Label is Propose or Confirm);

    internal static bool IsReleaseClause(string name) => name != null
        && (name.Contains("契約解除") || name.Contains("最低移籍金") || name.Contains("解除金"));

    static string RenewalTermsKey(Draft draft, string role)
        => TransferAttemptStore.Fingerprint(new
        {
            draft.Wage, draft.EndDateCode, term = draft.EndDateCode == null ? draft.Term : null,
            draft.LoyaltyGbp, loyalty = draft.LoyaltyGbp == null ? draft.Loyalty : null,
            draft.AgentFeeGbp, agentFee = draft.AgentFeeGbp == null ? draft.AgentFee : null,
            role,
            addOns = draft.AddOns.Select(item => new { item.Name, item.Cash, text = item.Cash == null ? item.Display : null })
                .OrderBy(item => item.Name, StringComparer.Ordinal).ThenBy(item => item.Cash).ThenBy(item => item.text, StringComparer.Ordinal),
        });

    static bool ContractReplyVisible(Draft offer, Draft reply)
        => reply.Wage is > 0 && reply.HasAddOns && reply.EndDateCode.HasValue
            && (Settled(reply) || Editable(reply) && (reply.Patience < offer.Patience
                || RenewalTermsKey(reply, "") != RenewalTermsKey(offer, "")));

    static async Task<List<string>> Negotiate(Row row, double wageLimit, Action<string> progress, Func<Task<string>> sessionBlock)
    {
        var log = new List<string>();
        void Say(string line) { log.Add(line); progress(line); }
        List<string> Stop(string line) { Say(line); return log; }
        if (Game.ReadOnly) return Stop("見るだけモードでは交渉しない。");
        if (wageLimit <= 0 || !double.IsFinite(wageLimit)) return Stop("週給の上限が必要。");
        string currentRole = PlayingTimeRoles.Normalize(row.Player.PlayingTime);
        if (string.IsNullOrWhiteSpace(currentRole)) return Stop("現契約の起用条件を確認できない。");
        if (!await NegotiationGate.WaitAsync(0)) return Stop("ほかの契約交渉を実行中。");
        try
        {
            if (sessionBlock != null && await sessionBlock() is string blocked) return Stop(blocked);
            var scope = Ctx.Scope;
            if (scope.Save == null || scope.Day == null) return Stop("FMのセーブと日付を確認できない。");
            var session = await Resolve(row.Player.Id);
            if (session == null) return Stop("現在の選手・クラブを確認できない。");
            string RecordProposal(Draft draft)
            {
                if (scope != Ctx.Scope) return "FMのセーブか日付が変わったため未提示。";
                string reference = FormattableString.Invariant($"renewal:{row.Player.Id}:{row.End:yyyy-MM-dd}");
                var entry = new TransferAttemptStore.Attempt(scope.Save, reference, "renewal-proposal",
                    RenewalTermsKey(draft, currentRole), scope.Day);
                return TransferAttemptStore.Current.Record(entry) switch
                {
                    TransferAttemptStore.WriteResult.Recorded => null,
                    TransferAttemptStore.WriteResult.Duplicate => "同じ延長条件は提示の記録あり。FMの返答を確認するまで再送しない。",
                    _ => "延長の送信記録を保存できない。未提示。",
                };
            }
            var limit = RenewalLimit(row.End, row.Player.ContractEnd == "N/A" || row.Player.Contract.StartsWith("短期で延長", StringComparison.Ordinal),
                BoardPolicy.Current.MaxYears(row.Player.Age));
            async Task<string> CheckOffer(Draft draft)
            {
                if (!draft.HasAddOns) return "ERROR 条項一覧を照合できない。未提示。";
                foreach (var clause in draft.AddOns)
                    if (SquadRights.ReleaseBlock(SquadRights.Current, clause.Name) is string blockedClause) return blockedClause;
                if (TermEnd(draft) is not DateTime end || end <= row.End)
                    return "ERROR 現契約より長い契約期間を確認できない。未提示。";
                if (end > limit || draft.LengthWarning)
                    return "ERROR 延長期間が上限を超過、またはFMの期間規則に抵触。未提示。";
                if (row.Player.RetentionRenewal && draft.AddOns.Where(addOn => IsReleaseClause(addOn.Name)).ToList() is { Count: > 0 } proposed)
                {
                    var (values, _) = await Game.Rpc(Ref("retentionPlayer", session.Player), Read(3, "@retentionPlayer.FullContract.ContractClauses"));
                    var clauses = List(Field(Map(Field(Map(values.LastOrDefault()), "@retentionPlayer.FullContract.ContractClauses")), "vDST"));
                    if (clauses == null || row.Player.ValueGbp <= 0) return "引き留めに必要な解除条項の比較ができない。";
                    double floor = row.Player.ValueGbp;
                    foreach (var clause in clauses.OfType<Dictionary<string, object>>().Where(clause => IsReleaseClause(Field(clause, "8WOr") as string)))
                    {
                        string text = Game.Flat(Field(clause, "zeL4"));
                        double? pounds = TransferCurrency.ToPounds(text, Verdict.Money(text, upper: false));
                        if (pounds is not > 0) return "現契約の解除金額を確認できない。";
                        floor = Math.Max(floor, pounds.Value);
                    }
                    if (proposed.Any(addOn => addOn.Cash is not double amount || amount < floor))
                        return "引き留め方針に対して下書きの解除金が低い、または金額を確認できない。";
                }
                return null;
            }
            // the manager's 許可 is his approval: an agreement inside the SD's limits is signed here, as FM has no
            // card or button of its own for it.
            // Without permission the app sends nothing.
            async Task<string> Sign(Draft agreed)
            {
                if (!Settings.Current.RenewalPermitted(row.Player.Id)) return "延長許可なし。未送信。";
                if (sessionBlock != null && await sessionBlock() is string signBlock) return signBlock;
                var live = await ReadDraft(session);
                if (!live.HasAddOns || RenewalTermsKey(agreed, currentRole) != RenewalTermsKey(live, currentRole))
                    return "ERROR 再確認時に契約条件が変化。未送信。";
                var confirm = live.Buttons.Where(button => button.Label == Confirm && button.Event == 41).ToList();
                if (!Settled(live) || confirm.Count != 1) return "ERROR 契約をまとめる操作を特定できない。未送信。";
                if (live.Wage is not double wage || wage > wageLimit)
                    return $"ERROR 週給 {live.WageText ?? "不明"} を承認できない（上限 £{wageLimit:N0}）。未送信。";
                if (await CheckOffer(live) is string signCheck) return signCheck.StartsWith("SD方針") || signCheck.StartsWith("ERROR ") ? signCheck : "ERROR " + signCheck + " 未送信。";
                if (scope != Ctx.Scope) return "ERROR セーブまたは日付が変化。未送信。";
                var previousEnd = row.End;
                string before = previousEnd.ToString("d/M/yyyy", System.Globalization.CultureInfo.InvariantCulture);
                if (row.Player.ContractEnd == "N/A")
                {
                    var recheck = await ReadRenewalState(row.Player.Id);
                    if (scope != Ctx.Scope || recheck is not { CanOffer: true, Offer: null } || recheck.Current != previousEnd)
                        return "満了後の所属・提示状況が変わったため再確認。未送信。";
                }
                if (!await SendAction(session.Reference, confirm[0])) return "ERROR 契約延長の送信結果を確認できない。";
                for (int attempt = 0; attempt < 6; attempt++)
                {
                    await Task.Delay(500);
                    var state = await ReadRenewalState(row.Player.Id);
                    if (state?.Offer > previousEnd && state.Current == previousEnd) return state.Pending;
                    if (scope != Ctx.Scope) return "ERROR 送信後にセーブまたは日付が変化。更新未確認。";
                    if (state?.Current is DateTime end && end > previousEnd)
                        return $"延長契約を確定（監督の延長許可による）。週給 {live.WageText}、満了 {end:d/M/yyyy}。";
                }
                return $"ERROR 送信済み。FMで満了日の延長を確認できない（送信前 {before}）。";
            }
            return await NegotiateTerms(session, wageLimit, role => role == currentRole,
                sessionBlock, Say, Stop, offerCheck: CheckOffer, recordProposal: RecordProposal, renewalSign: Sign, renewalLimit: limit,
                // a proposal already sent for this contract: a draft showing only 「契約をまとめる」 is the agent's agreement
                sentBefore: TransferAttemptStore.Current.ForOffer(scope.Save,
                    FormattableString.Invariant($"renewal:{row.Player.Id}:{row.End:yyyy-MM-dd}"), "renewal-proposal").Count > 0);
        }
        finally { NegotiationGate.Release(); }
    }

    static async Task<List<string>> NegotiateTerms(Session session, double wageLimit, Func<string, bool> acceptablePlayingTime,
        Func<Task<string>> sessionBlock, Action<string> Say, Func<string, List<string>> Stop,
        Func<Draft, Task<string>> acquisitionSubmit = null, Func<Draft, Task<string>> offerCheck = null,
        Func<Draft, string> recordProposal = null, bool sentBefore = false, Func<Draft, Task<string>> renewalSign = null,
        DateTime? renewalLimit = null)
    {
        var draft = await ReadDraft(session);
        if (acquisitionSubmit != null && draft.Buttons.Any(button => button.Label == "会話を終了"))
            return Stop("選手契約の返答待ち。");
        // A renewal whose preliminary talk (the promises) is still open shows a contract draft with only 「契約をまとめる」
        // and no patience: it looked agreed while nothing had been negotiated (Archie Gray, Williams-Barnett,).
        // The promise stage is read first whenever the draft cannot be edited.
        if ((!Editable(draft) || acquisitionSubmit != null) && acceptablePlayingTime != null)
        {
            if (sessionBlock != null && await sessionBlock() is string openBlock) return Stop(openBlock);
            var preButtons = await ReadStageButtons(PreContractReference(session));
            bool preOpen = preButtons.Any(button => button.Label is "約束の最終決定" or "契約の交渉");
            if (preOpen && acquisitionSubmit != null && Editable(draft))
            {
                // FM can still expose the previous stage while a counteroffer is already editable.
                // Verify the live proposal button before deciding whether to reopen preliminary talks.
                var current = await ReadDraft(session);
                if (Editable(current) && current.Buttons.Any(b => b.Label == Propose && b.Event == 20))
                {
                    draft = current;
                    preOpen = false;
                }
            }
            if (preOpen || acquisitionSubmit == null && !Settled(draft))
            {
                var reason = await OpenNegotiation(session, acceptablePlayingTime, sessionBlock);
                if (reason != null) return Stop(reason);
                draft = await ReadDraft(session);
            }
        }
        // FM's opening draft can already meet the agent's demands (only 「契約をまとめる」 shows): nothing has been sent
        // yet, so the SD still opens lower instead of stopping as if agreed (Kudus: for weeks
        // while nothing was in the game)
        if (Settled(draft) && !OverLimit(draft, renewalLimit) && (!Editable(draft) || sentBefore)) return Stop(acquisitionSubmit != null ? await acquisitionSubmit(draft) : renewalSign != null ? await renewalSign(draft) : "ERROR 契約の送信処理を呼び出せない。");
        if (!Editable(draft) && !OverLimit(draft, renewalLimit)) return Stop("編集可能な契約条件を確認できない。未提示。");
        double? openingWage = draft.Wage;
        double lastOffer = 0;
        // the board's cap on contract length for his age: a proposal past it is not sent (importance 4+ only)
        double? age = renewalSign == null ? await PlayerAge(session.Reference) : null;

        for (int round = 1; round <= MaxProposals; round++)
        {
            if (!draft.Buttons.Any(button => button.Label is Propose or Confirm))
                return Stop(TalksClosed);
            bool shortened = OverLimit(draft, renewalLimit);
            if (shortened)
            {
                if (sessionBlock != null && await sessionBlock() is string termBlock) return Stop(termBlock);
                var result = await Shorten(session, draft, renewalLimit.Value);
                if (result.Error != null) return Stop(result.Error);
                draft = result.Draft;
                Say($"契約期間を上限内に変更。対案の満了日 {renewalLimit:yyyy/M/d}");
            }
            // The wage may be locked independently of the length. A term-only counter is still possible.
            bool termOnly = shortened && draft.WageUnlocked == false && draft.Wage <= wageLimit;
            if (draft.Wage is not > 0 || (!termOnly && draft.WageUnlocked is not true) || draft.Patience is not > 0
                || !draft.HasAddOns)
                return Stop(round > 1 && acquisitionSubmit != null && draft.Wage > wageLimit ? LimitRefused
                    : "返答後の編集条件を確認できない。");

            // An acquisition's draft can open with the agent's own terms and only 「契約をまとめる」. Terms the DoF cannot
            // sign are answered with his own, not handed in to be stopped (Aghehowa: four talks, no offer made)
            bool tooDear = acquisitionSubmit != null && Settled(draft)
                && (draft.Wage > wageLimit || offerCheck != null && await offerCheck(draft) != null);
            if (!shortened && Settled(draft) && !tooDear && (round > 1 || sentBefore || acquisitionSubmit != null))
                return Stop(acquisitionSubmit != null ? await acquisitionSubmit(draft) : renewalSign != null ? await renewalSign(draft) : "ERROR 契約の送信処理を呼び出せない。");
            if (sessionBlock != null && await sessionBlock() is string editBlock) return Stop(editBlock);
            double lower = round == 1 ? 0 : lastOffer;
            double target = termOnly ? draft.Wage.Value : round == 1 ? OpeningWage(openingWage ?? draft.Wage.Value, wageLimit,
                    SdJudgement.Current.RenewalOpening, acquisitionSubmit != null)
                : Math.Min(wageLimit, Math.Max(lastOffer * 1.05, (lastOffer + draft.Wage.Value) / 2));
            double expected = draft.Wage.Value;
            for (int step = 0; step < MaxWageSteps && Math.Abs(expected - target) > 1; step++)
            {
                bool raise = expected < target;
                if (!await CashStep(session.Reference, raise, wage: true)
                    || await ReadWage(session) is not double wage
                    || (raise ? wage <= expected : wage >= expected))
                    return Stop("週給の変更を確認できない。未提示。");
                if (raise && wage > wageLimit || !raise && wage <= lower)
                {
                    double? back = await CashStep(session.Reference, !raise, wage: true) ? await ReadWage(session) : null;
                    if (back is not double restored || restored <= lower || restored > wageLimit)
                        return Stop(round > 1 && acquisitionSubmit != null && back > wageLimit ? LimitRefused
                            : "週給を提示可能な範囲に戻せなかった。未提示。");
                    expected = restored;
                    break;
                }
                expected = wage;
                if (raise ? expected >= target : expected <= target) break;
            }

            var appearance = termOnly ? null : draft.AddOns.FirstOrDefault(addOn => addOn.Name == "出場ボーナス" && addOn.Unlocked && addOn.Cash > 0);
            if (round == 1 && appearance != null)
            {
                if (!await CashStep(appearance.Reference, raise: false, wage: false))
                    return Stop("出場ボーナスを変更できなかった。未提示。");
            }
            var offer = await ReadDraft(session);
            var action = offer.Buttons.FirstOrDefault(button => button.Label == Propose);
            if (shortened && TermEnd(offer) != renewalLimit) return Stop("対案の満了日が再変更された。未提示。");
            if (offer.Wage != expected || offer.Wage > wageLimit || (offer.Wage <= lower && !shortened) || !offer.HasAddOns || action == null)
                return Stop("変更後の週給・条項・提示ボタンを確認できない。未提示。");
            if (round == 1 && appearance != null
                && !(offer.AddOns.FirstOrDefault(addOn => addOn.Name == appearance.Name)?.Cash < appearance.Cash))
                return Stop("出場ボーナスの減額を確認できない。未提示。");

            if (sessionBlock != null && await sessionBlock() is string sendBlock) return Stop(sendBlock);
            if (offerCheck != null && await offerCheck(offer) is string contractBlock) return Stop(contractBlock);
            if (renewalSign == null && ContractDays(offer, Ctx.CurrentGameDay) is double days && BoardPolicy.ContractBlock(age, days) is string capped
                && BoardPolicy.Current.Caps.Any(cap => age >= cap.FromAge && cap.Hard))
                return Stop("ERROR " + capped + "。未提示。");
            if (action.Event != 20) return Stop("提示ボタンの操作を確認できない。");
            if (recordProposal != null && recordProposal(offer) is string recordBlocked) return Stop(recordBlocked);
            string bonus = offer.AddOns.FirstOrDefault(addOn => addOn.Name == "出場ボーナス")?.Display;
            Say($"第{round}回提示　満了日 {TermEnd(offer):yyyy/M/d}　週給 {offer.WageText}　出場ボーナス {bonus ?? "なし"}");
            var scope = Ctx.Scope;
            try
            {
                if (!await SendAction(session.Reference, action) && recordProposal == null)
                    return Stop("提示イベントが通らず中断。");
            }
            catch (Exception error) { Log.Error("契約提示の送信結果が不明：", error); }
            if (!await OfferPolicy.PollReply(async () =>
                {
                    if (scope != Ctx.Scope) return false;
                    var reply = await ReadDraft(session);
                    if (scope != Ctx.Scope) return false;
                    if (!ContractReplyVisible(offer, reply)) return null;
                    draft = reply;
                    return true;
                })) return Stop(recordProposal == null ? "選手契約の提示後、代理人の返答を照合待ち。"
                    : "延長提示の結果を照合待ち。同条件は再送しない。");
            lastOffer = expected;
            if (draft.Buttons.Any(button => button.Label == Confirm && button.Event == 41)
                && draft.Wage == expected && !OverLimit(draft, renewalLimit))
                return Stop(acquisitionSubmit != null ? await acquisitionSubmit(draft) : "代理人が条件を受け入れた。" + (renewalSign != null ? await renewalSign(draft) : "ERROR 契約の送信処理を呼び出せない。"));
            Say($"代理人の返答　週給 {draft.WageText ?? "取得できず"}");
        }
        return Stop(RoundsSpent);
    }
}
