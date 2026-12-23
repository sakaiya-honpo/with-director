using System.Drawing;

namespace WithDirector;

// The pages that run the scouting and transfer department: recruitment focuses made from the game's own scouting
// range and budget (read, never changed here), and the responsibilities with the one choice left to the player —
// who takes the final decisions.
internal sealed partial class MainForm
{
    // ---------------------------------------------------------------- scouting

    readonly Label _scoutInfo = new() { AutoSize = true, ForeColor = TextC, Padding = new Padding(0, 6, 0, 0) };
    readonly ListView _plan = NewList(("国", 120), ("大会", 220), ("理由", 120), ("担当スカウト", 160), ("状態", 300));
    readonly CheckBox _assignByKnowledge = new() { Text = "知識のある国を担当させる", ForeColor = TextC, AutoSize = true, Padding = new Padding(8, 4, 8, 0) };
    readonly CheckBox _hireForeign = new() { Text = "採用は別の国を知るスカウトを優先", ForeColor = TextC, AutoSize = true, Padding = new Padding(8, 4, 8, 0) };
    readonly Label _unknown = new() { AutoSize = true, ForeColor = Ng, Padding = new Padding(8, 6, 0, 0) };
    readonly NumericUpDown _minAge = Num(15, 40, 17), _maxAge = Num(15, 45, 28);
    readonly NumericUpDown _ability = Num(0.5m, 5, 2.5m, 0.5m), _potential = Num(0.5m, 5, 3.5m, 0.5m);
    readonly ComboBox _priority = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 110 };
    readonly CheckedListBox _positions = new() { Height = 120, Width = 200, CheckOnClick = true, BackColor = Card, ForeColor = TextC, BorderStyle = BorderStyle.None };
    bool _loadingSettings;
    static bool s_rebuilt;
    readonly RadioButton _condApp = new() { Text = "条件：アプリが決める", ForeColor = TextC, AutoSize = true };
    readonly RadioButton _condSd = new() { Text = "条件：SDの能力で決める", ForeColor = TextC, AutoSize = true };
    readonly RadioButton _condManual = new() { Text = "条件：手動", ForeColor = TextC, AutoSize = true };
    readonly Label _condWhy = new() { AutoSize = true, ForeColor = Muted, Padding = new Padding(8, 6, 0, 0) };

    static readonly (string name, int bit)[] Positions =
    {
        ("GK", 1), ("DR", 4), ("DL", 8), ("DC", 16), ("WBR", 32), ("WBL", 64), ("DM", 128),
        ("MR", 256), ("ML", 512), ("MC", 1024), ("AMR", 2048), ("AML", 4096), ("AMC", 8192), ("ST", 16384),
    };

    Panel ScoutSetupPage()
    {
        var p = new Panel { Text = "スカウト", BackColor = Bg, Padding = new Padding(8) };
        var row1 = Row();
        row1.Controls.AddRange(new Control[] { _scoutInfo, _unknown });
        var row0 = Row();
        row0.Controls.AddRange(new Control[] { _assignByKnowledge, _hireForeign });

        var st = Settings.Current;
        _loadingSettings = true;
        for (int i = 0; i < Positions.Length; i++) _positions.Items.Add(Positions[i].name, st.focusPositions.Contains(Positions[i].bit));
        _priority.Items.AddRange(new object[] { "最優先", "スタンダード", "継続" });
        _priority.SelectedIndex = Math.Clamp(st.focusPriority, 0, 2);
        _minAge.Value = st.focusMinAge; _maxAge.Value = st.focusMaxAge;
        _ability.Value = (decimal)st.focusAbility; _potential.Value = (decimal)st.focusPotential;
        _condApp.Checked = st.conditionMode == "app"; _condSd.Checked = st.conditionMode == "sd"; _condManual.Checked = st.conditionMode == "manual";
        SetManualEnabled();
        _assignByKnowledge.Checked = st.assignByKnowledge;
        _hireForeign.Checked = st.hireForeignKnowledge;
        _loadingSettings = false;
        foreach (Control c in new Control[] { _minAge, _maxAge, _ability, _potential }) ((NumericUpDown)c).ValueChanged += (_, _) => SaveTemplate();
        _priority.SelectedIndexChanged += (_, _) => SaveTemplate();
        _positions.ItemCheck += (_, _) => BeginInvoke(SaveTemplate);
        foreach (var rb in new[] { _condApp, _condSd, _condManual }) rb.CheckedChanged += async (_, _) => { if (!rb.Checked) return; SaveTemplate(); SetManualEnabled(); await ShowConditions(); };
        _assignByKnowledge.CheckedChanged += (_, _) => SaveTemplate();
        _hireForeign.CheckedChanged += (_, _) => SaveTemplate();

        var rowC = Row();
        rowC.Controls.AddRange(new Control[] { _condApp, _condSd, _condManual, _condWhy });
        var row2 = Row();
        row2.Height = 130;
        row2.Controls.AddRange(new Control[]
        {
            Lbl("ポジション"), _positions,
            Lbl("年齢"), _minAge, Lbl("〜"), _maxAge,
            Lbl("能力"), _ability, Lbl("潜在"), _potential,
            Lbl("優先度"), _priority,
        });

        var row3 = Row();
        row3.Controls.AddRange(new Control[]
        {
            Btn("読み直す", LoadScoutSetup),
            Btn("整理して作り直す", async () =>
            {
                if (MessageBox.Show(this, "進行中の採用フォーカスを全部完了させて、範囲と予算に合わせて作り直す？\n完了させたフォーカスは戻せない。", "with Director", MessageBoxButtons.YesNo) != DialogResult.Yes) return;
                await FocusRebuild.Run(Log.Add);
                await LoadScoutSetup();
            }),
            Btn("今すぐ反映", async () =>
            {
                foreach (var l in await Scouting.Keep(Log.Add)) Log.Add(l);
                await LoadScoutSetup();
            }),
            new Label { AutoSize = true, ForeColor = Muted, Padding = new Padding(0, 6, 0, 0),
                Text = "範囲と予算はゲーム内の設定を読む。自国はリーグ全部（ビッグ5は1部）とカップ、他国はリーグ、ユースは一つにまとめる" },
        });

        p.Controls.Add(_plan);
        p.Controls.Add(row3);
        p.Controls.Add(row2);
        p.Controls.Add(rowC);
        p.Controls.Add(row1);
        p.Controls.Add(row0);
        return p;
    }

    void SaveTemplate()
    {
        if (_loadingSettings) return;
        var st = Settings.Current;
        st.focusPositions = Positions.Where((x, i) => _positions.GetItemChecked(i)).Select(x => x.bit).ToArray();
        st.focusMinAge = (int)_minAge.Value; st.focusMaxAge = (int)_maxAge.Value;
        st.focusAbility = (double)_ability.Value; st.focusPotential = (double)_potential.Value;
        st.focusPriority = Math.Max(0, _priority.SelectedIndex);
        st.conditionMode = _condManual.Checked ? "manual" : _condApp.Checked ? "app" : "sd";
        st.assignByKnowledge = _assignByKnowledge.Checked;
        st.hireForeignKnowledge = _hireForeign.Checked;
        Settings.Save();
    }

    void SetManualEnabled()
    {
        foreach (Control c in new Control[] { _positions, _minAge, _maxAge, _ability, _potential, _priority }) c.Enabled = _condManual.Checked;
    }

    async Task ShowConditions()
    {
        var r = await FocusRules.Decide();
        var t = r.Template;
        var cover = FocusRules.NeedStars(t.ability, t.potential, true, r.Manual, false);
        var starter = FocusRules.NeedStars(t.ability, t.potential, false, r.Manual, false);
        _condWhy.Text = !r.Valid || r.Manual ? $"→ {t.minAge}〜{t.maxAge}歳　能力★{t.ability}　潜在★{t.potential}　（{string.Join("／", r.Why)}）"
            : $"現能力　先発★{starter.ability}・控え★{cover.ability}・来季★{t.ability}　／　潜在不問（★4以上は優先度＋1）";
        Log.Add("条件：" + _condWhy.Text);
    }

    async Task LoadScoutSetup()
    {
        await ShowConditions();
        var s = await Scouting.Read();
        _scoutInfo.Text = $"スカウト範囲：{s.Range}（{Scouting.RangeNames.GetValueOrDefault(s.Range, "?")}）　スカウト予算：€{s.Budget:N0}　{s.Nation} / {s.Division}"
                          + (s.FocusCapacityReached ? "　フォーカスは上限" : "");
        Scouting.CountUserFocuses(s, await FocusRebuild.ReadOpen());
        var rows = Scouting.Plan(s);
        _plan.BeginUpdate();
        _plan.Items.Clear();
        foreach (var r in rows)
            _plan.Items.Add(new ListViewItem(new[] { r.Country, r.Competition, r.Why, r.Scout ?? "（FMに任せる）", r.Skip ? r.SkipWhy : "これから作る" }) { ForeColor = r.Skip ? Muted : TextC });
        if (rows.Count == 0) _plan.Items.Add(new ListViewItem(new[] { "", "範囲内に大会がない", "", "" }) { ForeColor = Muted });
        _plan.EndUpdate();
        Log.Add($"スカウト：{string.Join(" / ", s.Scouts)}");
        foreach (var r in rows) Log.Add($"計画：{r.Country} {r.Competition} 担当 {r.Scout ?? "-"} {(r.Skip ? r.SkipWhy : "作る")}");
        _unknown.Text = s.Unknown.Count == 0 ? "" : $"詳しいスカウトがいない国：{string.Join("、", s.Unknown)}";
    }

    // ---------------------------------------------------------------- responsibilities

    readonly ListView _duties = NewList(("タブ", 110), ("責任", 420), ("担当", 160), ("あるべき", 110));
    readonly RadioButton _finalPlayer = new() { Text = "最終決定はプレイヤーが決める", ForeColor = TextC, AutoSize = true };
    readonly RadioButton _finalDelegate = new() { Text = "最終決定もSDに委任する", ForeColor = TextC, AutoSize = true };

    Panel DutiesPage()
    {
        var p = new Panel { Text = "責任", BackColor = Bg, Padding = new Padding(8) };
        _finalPlayer.Checked = Settings.Current.finalDecision != "delegate";
        _finalDelegate.Checked = !_finalPlayer.Checked;
        async Task Changed()
        {
            var v = _finalDelegate.Checked ? "delegate" : "player";
            if (v == Settings.Current.finalDecision) return;
            Settings.Current.finalDecision = v;
            Settings.Save();
            Log.Add(v == "delegate" ? "最終決定：SDに委任" : "最終決定：プレイヤー");
            await LoadDuties();
        }
        _finalPlayer.CheckedChanged += async (_, _) => { if (_finalPlayer.Checked) await Changed(); };
        _finalDelegate.CheckedChanged += async (_, _) => { if (_finalDelegate.Checked) await Changed(); };

        var row = Row();
        row.Controls.AddRange(new Control[]
        {
            _finalPlayer, _finalDelegate,
            Btn("設定どおりに揃える", async () =>
            {
                if (!await Ctx.Load()) return;
                var scope = Ctx.Scope;
                if (await Duties.ApplyDefault(Log.Add) && scope == Ctx.Scope) Duties.MarkApplied(scope.Save);
                await LoadDuties();
            }),
            Btn("読み直す", LoadDuties),
        });
        var note = new Label
        {
            Dock = DockStyle.Top, Height = 26, ForeColor = Muted,
            Text = "スカウト・移籍と契約の担当を変更するには「設定どおりに揃える」を押す。",
        };
        p.Controls.Add(_duties);
        p.Controls.Add(note);
        p.Controls.Add(row);
        return p;
    }

    async Task LoadDuties()
    {
        var rows = await Duties.ReadAll();
        _duties.BeginUpdate();
        _duties.Items.Clear();
        foreach (var r in rows)
        {
            bool managed = Duties.ManagedTabs.Contains(r.Tab);
            bool want = Duties.WantManager(r);
            bool ok = !managed || !r.CanChange || r.ByManager == want;
            _duties.Items.Add(new ListViewItem(new[]
            {
                Duties.TabNames.GetValueOrDefault(r.Tab, r.Tab.ToString()), r.Name, r.Holder + (r.CanChange ? "" : "（固定）"),
                !managed ? "" : want ? "監督" : "SD",
            })
            {
                Tag = r,
                ForeColor = !managed ? Muted : ok ? Ok : Ng,
            });
        }
        _duties.EndUpdate();
    }

    async Task InitializeClubDuties()
    {
        var scope = Ctx.Scope;
        if (Game.ReadOnly || !Settings.Current.autoDuties || scope.Save == null || Duties.AppliedFor(scope.Save)) return;
        // duties are not rewritten for a club still unnamed (the plugin's placeholder, a save just loading):
        // tried again on the next pass
        if (string.IsNullOrWhiteSpace(Ctx.CurrentClubName) || Ctx.CurrentClubName.StartsWith('（'))
        {
            Log.Add("クラブ名を読めないため、初回の担当設定はまだ適用しない");
            return;
        }
        Log.Add($"{Ctx.CurrentClubName}：このセーブの初回の担当設定を適用");
        if (await Duties.ApplyDefault(Log.Add) && scope == Ctx.Scope) Duties.MarkApplied(scope.Save);
    }

    // changed: false only when a restarted app finds FM as its last finished run of this day left it (OfferPolicy.Changed)
    async Task OnClubLoaded(bool weekly, bool changed)
    {
        try
        {
            // Answer the club's current offers before loading the scouting screens.
            await OnNewDay(weekly, changed);
            if (Environment.GetCommandLineArgs().Contains("--rebuild-focuses") && !s_rebuilt) { s_rebuilt = true; await FocusRebuild.Run(Log.Add); await LoadScoutSetup(); }
            if (Environment.GetCommandLineArgs().Contains("--list-targets"))
                foreach (var tg in await Transfers.Candidates()) Log.Add("[候補] " + tg);
            if (Environment.GetCommandLineArgs().Contains("--review-offers"))
                foreach (var d in await OfferPolicy.Review(act: false)) Log.Add($"[試し] {d.Player}：{d.Verdict}（{d.Reason}）—「{d.Item.Title}」 ボタン：{string.Join(" / ", d.Item.Buttons)}");
        }
        catch (Exception e) { Log.Error("クラブ読み込み: ", e); }
    }

    // A sale or a loan the clubs have agreed (accepted here or in FM): the player stops counting, the needs and the
    // verdicts are made again, the list asks the agents and the offers for those positions go out at once.
    DateTime? _departureTargetsDay; // the list was made again today for a departure: the weekly round does not repeat it

    async Task ReplaceDepartures(bool offer, bool adjustRegistration = false)
    {
        try
        {
            var scope = Ctx.Scope;
            if (!SquadEval.Fresh) return;
            var change = await Departures.Refresh();
            if (change != null) await ReleaseWatch.ReportActivations();
            if (scope != Ctx.Scope) return;
            RegistrationSlots.Apply(SquadEval.Last);
            if (RegistrationSlots.DaysLeft == 0 && (adjustRegistration || change is { } updated
                && (updated.Added.Count > 0 || updated.Dropped.Count > 0)))
                await SdListing.AdjustRegistrationExits();
            if (scope != Ctx.Scope || change is not { } changes
                || changes.Added.Count == 0 && changes.Dropped.Count == 0) return;
            foreach (var leaving in changes.Added)
                Log.Add($"放出予定：{leaving.Name} → {leaving.To}（{(leaving.Permanent ? "移籍" : "貸出")}、クラブ間合意）。数と比較相手から外す");
            foreach (var back in changes.Dropped)
                Log.Add($"放出予定の取り消し：{back.Name}（{back.To}）。数に戻す。出した獲得オファーはそのまま");
            var before = SquadEval.NeedGroups;
            SquadEval.ReadNeeds();
            // only the positions of today's departures (every earlier departure's position was done again with each new
            // one, 26 s); the shortlist is judged again only when the needs changed
            var added = changes.Added.Select(leaving => leaving.Id).ToHashSet();
            var affected = Departures.FirstTeam().Where(row => added.Contains(row.Leaving.Id))
                .Select(row => row.Player.Group == "WB" ? "FB" : row.Player.Group)
                .Where(group => SquadEval.NeedGroups.Contains(group)).ToHashSet();
            if (!before.SetEquals(SquadEval.NeedGroups)) Transfers.ForgetShortlist();
            foreach (var need in SquadEval.Needs.Where(need => need.SeasonIndex == 0 && affected.Contains(need.Group)))
                Log.Add($"放出で必要になった補強：{need.Text}{(need.Vacant ? "（主力が残らない。背伸びも対象）" : "")}");
            foreach (var (leaving, player) in Departures.FirstTeam())
                if (!affected.Contains(player.Group == "WB" ? "FB" : player.Group))
                    Log.Add(player.Group == "GK"
                        ? $"放出予定：{leaving.Name}の退団後もトップチームのGKが{SquadEval.GoalkeeperCount()}人残る"
                        : $"放出予定：{leaving.Name}は控えで、同じポジションに2人以上残る。代わりは探さない");
            if (changes.Added.Count == 0 || affected.Count == 0 || !SquadEval.AbilitiesReady) return;
            if (scope.Day is DateTime day)
            {
                var remembered = Transfers.ShadowList(scope.Save, day).Values
                    .Count(row => affected.Contains(Transfers.OfferGroup(row.Target.Player.Position)));
                if (remembered > 0) Log.Add($"保存した回答：放出で補強が必要になったポジションの候補{remembered}人を再確認");
            }
            await UpdateTargets(TargetAgentCheck.FirstContact);
            _departureTargetsDay = scope.Day;
            if (offer) await WindowPlan.Refresh(act: true, redraw: true); // the needs changed: the shares are redrawn before bidding
            if (offer && await Transfers.Daily(onlyGroups: affected) is string sent) Log.Add(sent);
        }
        catch (Exception error) { Log.Error("放出予定の確認：", error); }
    }

    // Every game day: keep the recruitment focuses to the range and budget.
    // weekly: the full round; changed: FM shows something new to answer (see RefreshAll)
    // where a day's time goes, written on its 「日次処理の終了」 line
    readonly List<string> _stages = new();
    TimeSpan _stageAt;
    System.Diagnostics.Stopwatch _stageClock;

    void Stage(string name)
    {
        if (_stageClock == null) return;
        var now = _stageClock.Elapsed;
        if ((now - _stageAt).TotalSeconds >= 0.3) _stages.Add($"{name} {(now - _stageAt).TotalSeconds:0.0}秒");
        _stageAt = now;
    }

    async Task OnNewDay(bool weekly, bool changed)
    {
        bool plannerChanged = false;
        try
        {
            if (SquadEval.Fresh && Ctx.CurrentGameDay is DateTime day && await TransferWindowOpen(day) == true)
            {
                try { plannerChanged = await SquadEval.CheckWindowPlanner(day); }
                catch (Exception error) { Log.Error("プランナー差分：", error); }
                Stage("プランナー差分");
            }
            // the replies need the squad's sale classes: a restarted app has none until it evaluates once
            if (weekly || !SquadEval.Fresh || SquadEval.AbilityRefreshPending)
            {
                ShowRefreshWork("財政とスカッドを確認中…");
                await Finance.Refresh();
                await SquadEval.RefreshIfDue();   // 1 the squad, 7 contracts, sale classes, 2 the planner's needs
                Stage("財政・スカッド");
            }
            ShowRefreshWork("大会登録を確認中…");
            await SquadEval.RefreshSaleAvailability();
            try { await RegistrationSlots.Refresh(); } // track the squad that must fit at registration
            catch (Exception error) { Log.Error("大会登録：", error); }
            Stage("大会登録");
            try
            {
                await ContractRenewals.RefreshRenewalOffers();
                if (_activePage == _renewalStatusPage) ShowRenewalStatus();
            }
            catch (Exception ex) { Log.Error($"ERROR 延長の提示確認 ", ex); }
            if (weekly && !_managerWriting && OfferPolicy.AutoAffiliateLoansEnabled)
            {
                ShowRefreshWork("週次：育成貸出先の探索を確認中…");
                try { await OfferPolicy.OfferAffiliateDevelopmentLoans(() => !_managerWriting); }
                catch (Exception error) { Log.Error("育成貸出先の探索：", error); }
                Stage("育成貸出先の探索");
            }
            if (changed && Settings.Current.autoReject)
            {
                ShowRefreshWork("受けたオファーを確認中…");
                try { await OfferPolicy.Daily(); }
                catch (Exception error) { Log.Error("移籍オファーの返答確認：", error); }
                Stage("受けたオファー");
            }
            try
            {
                // long absences: how the SD covers them
                ShowRefreshWork("負傷と打診を確認中…");
                await InjuryCover.Daily(); Stage("負傷");
            }
            catch (Exception error) { Log.Error("長期離脱の確認：", error); }
            try
            {
                if (Settings.Current.autoFocus && !Game.ReadOnly && Ctx.SaveKey is string focusSave
                    && Ctx.CurrentGameDay is DateTime focusDay && SquadEval.Fresh && Planner.Has
                    && Scouting.MonthlyReviewDue(focusSave, focusDay))
                {
                    var scope = Ctx.Scope;
                    ShowRefreshWork("採用フォーカスを更新中…");
                    var retired = await Scouting.RetireNeedFocuses(focusSave, focusDay, new List<string>(), Log.Add);
                    if (scope != Ctx.Scope) return;
                    if (retired >= 0)
                    {
                        await Scouting.Keep(Log.Add);
                        if (scope != Ctx.Scope) return;
                        Settings.Current.scoutReviewBySave[focusSave] = focusDay;
                        Settings.Save();
                    }
                    Stage("採用フォーカス");
                }
            }
            catch (Exception error) { Log.Error("採用フォーカスの更新：", error); }
            try
            {
                await LoanBids.Daily(); Stage("期限付き打診");
                await FreeSignings.Daily(); Stage("無所属・事前契約");
            }
            catch (Exception error) { Log.Error("期限付き打診・無所属の確認：", error); }
            ShowRefreshWork("放出予定と補充を確認中…");
            await ReplaceDepartures(offer: !weekly, adjustRegistration: true);
            // a changed count reaches the log the same day, not at the weekly round; after the departures are read
            // (before them a restarted app counted players already sold, Crystal Palace)
            if (SquadEval.Fresh) RegistrationSlots.Report();
            try { if (RegistrationSlots.DaysLeft != 0) await SdListing.AdjustRegistrationExits(); }
            catch (Exception error) { Log.Error("登録枠の調整：", error); }
            await SdListing.MarketListedLoans();
            Stage("退団の補充");
            if (!weekly && (plannerChanged || WindowPlan.OldWording || WindowPlan.PrioritiesChanged))
            {
                await WindowPlan.Refresh(act: false, redraw: plannerChanged);
                if (_activePage == _windowPlanPage) ShowWindowPlan();
            }
            if (!weekly)
            {
                await RenewPermitted(stoppedOnly: true);
                return;
            }
            // the weekly round, each step named on screen and timed
            ShowRefreshWork("週次：期限付移籍の状態を確認中…");
            await LoanRelist.Daily(); // an early return the SD wanted elsewhere: 期限付移籍可 again
            Stage("期限付移籍の状態");
            bool contractRound = SquadEval.Fresh && Ctx.CurrentGameDay is DateTime roundDay && Settings.Current.ContractRoundDue(roundDay);
            if (contractRound)
            {
                ShowRefreshWork("3か月ごとの契約確認：満了が近い選手を確認中…");
                await ContractRadar.Daily();   // contracts ending within a year: extend, sell, let go
                Stage("契約の期限");
            }
            ShowRefreshWork("週次：移籍計画と売り先を確認中…");
            await WindowPlan.Refresh(act: true, redraw: plannerChanged); // the window plan the offers below keep to; redrawn once a month (WindowPlan.WhyRedraw)
            if (_activePage == _windowPlanPage) ShowWindowPlan();
            Stage("移籍計画");
            if (contractRound) ShowRefreshWork("3か月ごとの契約確認：契約更新を確認中…");
            await SquadEval.RefreshSituations(); // a player's wish or complaint is still seen every week
            // 7 the renewals the manager permitted. A round cut off half-way is not counted: the next week goes on with it
            bool gone = await RenewPermitted(stoppedOnly: !contractRound, newlyPermitted: true);
            if (contractRound && gone && Ctx.SaveKey is string roundSave && Ctx.CurrentGameDay is DateTime held)
            {
                Settings.Current.contractRoundBySave[roundSave] = held.ToString("yyyy-MM-dd");
                Settings.Save();
                Log.Add($"契約確認：3か月ごとの確認を終えた。次は{held.AddMonths(Settings.ContractRoundMonths):yyyy/M/d}以降の週次");
            }
            Stage("契約更新");
            ShowRefreshWork("週次：獲得候補と代理人を確認中…");
            if (await Transfers.Daily() is string offer) Log.Add(offer);
            Stage("獲得候補");
            ShowRefreshWork("月次：個別スカウトを確認中…");
            if (await ScoutPriority.Daily() is string scout) Log.Add(scout); // 3 the scouts watch the best-recommended unknowns first
            Stage("個別スカウト");
        }
        catch (Exception e) { Log.Error("フォーカスの自動作成: ", e); }
    }

    // ---------------------------------------------------------------- small widgets

    static FlowLayoutPanel Row() => new() { Dock = DockStyle.Top, Height = 40, BackColor = Bg, Padding = new Padding(0, 4, 0, 0), WrapContents = false };
    static Label Lbl(string t) => new() { Text = t, AutoSize = true, ForeColor = TextC, Padding = new Padding(8, 6, 4, 0) };

    static NumericUpDown Num(decimal min, decimal max, decimal value, decimal step = 1) => new()
    {
        Minimum = min, Maximum = max, Value = value, Increment = step, DecimalPlaces = step < 1 ? 1 : 0, Width = 60,
        BackColor = Card, ForeColor = TextC,
    };
}
