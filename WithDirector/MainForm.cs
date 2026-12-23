using System.Drawing;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace WithDirector;

// with Director's own window. Runs beside FM; F7 shows / hides it from anywhere.
// Every game day (seen through the relay) it judges the incoming targets, reads the scouting department and the
// messages waiting for the manager, and writes the verdicts and the department back into the DoF's document in the game.
internal sealed partial class MainForm : Form
{
    static readonly Color Bg = Theme.Back, Card = Theme.Surface, TextC = Theme.Text, Muted = Theme.Muted, Ok = Theme.Good, Ng = Theme.Bad;

    readonly Label _status = new()
    {
        Dock = DockStyle.Fill, ForeColor = TextC, Font = Theme.Heading, TextAlign = ContentAlignment.BottomLeft, AutoEllipsis = true,
    };
    readonly ListView _verdicts = NewList(("選手", 150), ("所属", 140), ("年齢", 45), ("判定", 90), ("理由", 260), ("気になる点", 320));
    readonly ListView _inbox = NewList(("件名", 260), ("差出人", 140), ("FMで選べる返答", 380));
    readonly TextBox _inboxBody = new() { Dock = DockStyle.Bottom, Height = 90, Multiline = true, ReadOnly = true, BackColor = Card, ForeColor = TextC, BorderStyle = BorderStyle.None, ScrollBars = ScrollBars.Vertical };
    readonly TextBox _scout = Mono();
    readonly TextBox _log = Mono();
    readonly Toggle _topmost = new("常に手前");
    readonly Button _advance;
    readonly Label _activity = new()
    {
        Dock = DockStyle.Fill, ForeColor = Muted, Font = Theme.Small, TextAlign = ContentAlignment.TopLeft, AutoEllipsis = true,
    };
    string _refreshWork, _targetWork, _advanceResult;
    sealed record AdvanceRequest(string Club, string Team, DateTime Day, string Session);
    AdvanceRequest _advanceWindow, _advanceRequested;
    (string Club, string Session, DateTime Day)? _advanceWindowChecked;
    bool _advanceSending, _advanceDayReady;
    string _advanceWork;
    // 3 seconds: a between-days tick is now only a few cheap reads (see OfferPolicy.TickDue), so a new 要対応 task
    // in the manager's task list is seen and answered within seconds instead of up to 15
    readonly System.Windows.Forms.Timer _timer = new() { Interval = 3000 };
    static readonly string BuildTitle = "with Director " + typeof(MainForm).Assembly.GetName().Version.ToString(3);
    readonly NotifyIcon _tray = new() { Text = BuildTitle, Icon = Theme.AppIcon, Visible = true };
    DateTime? _lastDay;
    string _lastSave, _lastSession;
    string _logSave;
    bool _busy, _respRead;
    DateTime _contractCheckAt = DateTime.MinValue;
    DateTime _queueCheckAt;
    // the scouting department and the acquisition list (scout reports, agents) are read once a month:
    // ~35 s of a ~70 s day run. On a new club, on 今すぐ更新, and on the first day of a new month.
    (string, int?, int?) _scoutMonth;
    // during a transfer window: once a week instead
    DateTime? _scoutDay;
    DateTime? _weekDay; // the game day of the last full (weekly) round
    internal const int WindowRoundDays = 3; // the full round and the shortlist in a transfer window

    internal static Task<bool?> TransferWindowOpen(DateTime today) => ClubContext.IsWindowOpen(today);

    internal MainForm()
    {
        Text = Game.ReadOnly ? BuildTitle + "（見るだけ）" : BuildTitle;
        Icon = Theme.AppIcon;
        BackColor = Bg; ForeColor = TextC;
        Font = Theme.Body;
        Size = new Size(1380, 860);
        MinimumSize = new Size(960, 620);
        StartPosition = FormStartPosition.CenterScreen;

        var refresh = Btn("今すぐ更新", async () => await RefreshAll(force: true));
        // not Btn: the switch has to stay pressable while a day is being worked on, to turn it off
        _advance = FlatButton("FM進行 オフ");
        _advance.Click += async (_, _) => { try { await ToggleAdvance(); } catch (Exception e) { Log.Error("", e); } };
        _advance.Enabled = false;
        _topmost.CheckedChanged += (_, _) => TopMost = _topmost.Checked;
        BuildWorkspace();
        Controls.Add(_workspaceContent);
        Controls.Add(TopBar(refresh));
        Controls.Add(SideBar());
        Theme.Dark(this);
        AppText.Watch(this);
        FmLocale.Window = SynchronizationContext.Current;

        _inbox.SelectedIndexChanged += (_, _) => ShowInboxBody();
        _log.Lines = Log.Recent(null);
        Log.Added += AppendLog;
        SdJudgement.Read += OnDirectorRead;
        NegotiationLog.Added += OnNegotiationLogged;
        ManagerQueue.Changed += OnManagerQueue;
        _timer.Tick += async (_, _) => await RefreshAll(force: false);
        _tray.DoubleClick += (_, _) => Toggle(true);
        // not a forced refresh: the start counts as a new club/day, and the full round runs only when it is due
        Shown += async (_, _) => { _timer.Start(); await RefreshAll(force: false); };
        FormClosed += (_, _) =>
        {
            Log.Added -= AppendLog;
            SdJudgement.Read -= OnDirectorRead;
            NegotiationLog.Added -= OnNegotiationLogged;
            ManagerQueue.Changed -= OnManagerQueue;
            _tray.Visible = false;
            UnregisterHotKey(Handle, HotkeyId);
        };
        HandleCreated += (_, _) => RegisterHotKey(Handle, HotkeyId, 0, (uint)Keys.F7);
    }

    // where the game stands at the left, what the app is doing under it, the two orders at the right
    Control TopBar(Button refresh)
    {
        var lines = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 2 };
        lines.RowStyles.Add(new RowStyle(SizeType.Percent, 55));
        lines.RowStyles.Add(new RowStyle(SizeType.Percent, 45));
        lines.Controls.Add(_status, 0, 0);
        lines.Controls.Add(_activity, 0, 1);
        var orders = new FlowLayoutPanel { Dock = DockStyle.Right, AutoSize = true, WrapContents = false, Padding = new Padding(8, 18, 0, 0) };
        orders.Controls.AddRange(new Control[] { new LanguageSwitch(), _advance, refresh });
        var bar = new Panel { Dock = DockStyle.Top, Height = BarHeight, Padding = new Padding(13, 4, 8, 4), BackColor = Bg };
        bar.Controls.Add(lines);
        bar.Controls.Add(DirectorPlate());
        bar.Controls.Add(orders);
        return bar;
    }

    const int BarHeight = 76;
    readonly Label _director = new() { AutoSize = true, ForeColor = TextC, Font = Theme.Person, UseMnemonic = false, Margin = Padding.Empty };
    readonly Label _directorPost = new() { AutoSize = true, ForeColor = Muted, Font = Theme.Small, UseMnemonic = false, Margin = new Padding(3, 0, 0, 0) };

    // who the app is working for: the sporting director, or the technical director where there is none
    Control DirectorPlate()
    {
        var plate = new FlowLayoutPanel { Dock = DockStyle.Left, AutoSize = true, WrapContents = false, FlowDirection = FlowDirection.TopDown, Padding = new Padding(0, 3, 22, 0) };
        plate.Controls.AddRange(new Control[] { _directorPost, _director });
        ShowDirector();
        return plate;
    }

    void ShowDirector()
    {
        var person = SdJudgement.Loaded ? SdProfile.Last : null;
        _directorPost.Text = person?.Role ?? "担当ディレクター";
        _director.Text = person?.Name ?? (Ctx.SaveKey != null && SdProfile.Vacant ? "不在" : "確認中");
        _director.ForeColor = person == null ? Muted : TextC;
    }

    void OnDirectorRead() => BeginInvokeSafe(ShowDirector);

    Control SideBar()
    {
        var bar = new Panel { Dock = DockStyle.Left, Width = 212, BackColor = Card, Padding = new Padding(0, 0, 0, 10) };
        var title = new Label
        {
            Text = BuildTitle, Dock = DockStyle.Top, Height = BarHeight, ForeColor = TextC, Font = Theme.Heading,
            TextAlign = ContentAlignment.MiddleLeft, Padding = new Padding(16, 0, 0, 0),
        };
        // docked from the top: the last one added stands highest
        foreach (var button in new[] { _negotiationLogButton, _windowPlanButton, _targetsButton, _renewalStatusButton, _squadButton })
            bar.Controls.Add(button);
        bar.Controls.Add(title);
        bar.Controls.Add(AutomationMenu());
        return bar;
    }

    void UpdateAdvanceButton()
    {
        _advance.Enabled = !Game.ReadOnly && (_autoAdvance || _advanceWindow != null);
        _advance.Text = _autoAdvance ? "FM進行 オン（押すと停止）" : "FM進行 オフ";
        _advance.BackColor = _autoAdvance ? Theme.GoodFill : Theme.Raised;
        _advance.FlatAppearance.BorderColor = _autoAdvance ? Theme.Good : Theme.Line;
        ShowActivity();
    }

    void ShowActivity()
    {
        string work = _targetWork ?? _refreshWork;
        _activity.Text = _advanceSending ? _advanceWork
            : _autoAdvance ? $"{work ?? _advanceResult ?? "次の進行を準備中…"}　｜　自動進行オン"
            : work ?? _advanceResult ?? "待機中";
        _activity.ForeColor = _autoAdvance || _advanceSending ? Ok : work == null ? Muted : TextC;
    }

    void ShowRefreshWork(string work)
    {
        _refreshWork = work;
        ShowActivity();
    }

    void ShowTargetWork(string work)
    {
        _targetWork = work;
        ShowActivity();
    }

    void ClearAdvance()
    {
        _advanceWindowChecked = null;
        _advanceWindow = _advanceRequested = null;
        UpdateAdvanceButton();
    }

    async Task ReadAdvanceWindow()
    {
        if (Game.ReadOnly || Ctx.SaveKey is not string club
            || Ctx.CurrentTeam is not string team || Ctx.CurrentGameDay is not DateTime day)
        {
            ClearAdvance();
            return;
        }
        var scope = (club, Ctx.SaveSession, day);
        if (_advanceWindowChecked == scope) return;
        _advanceResult = null;
        ClearAdvance();
        if (await ManagerReview.CurrentSession() is not string session) return;
        if ((Ctx.SaveKey, Ctx.SaveSession, Ctx.CurrentGameDay) != scope || Ctx.CurrentTeam != team) return;
        _advanceWindow = new(club, team, day, session);
        _advanceWindowChecked = scope;
        UpdateAdvanceButton();
    }

    async Task SendQueuedAdvance()
    {
        if (Game.ReadOnly || !_advanceDayReady || _loadingTargets || _targetCheckPending != TargetAgentCheck.Read
            || _advanceRequested is not { } request) return;
        if (!await Ctx.Load() || (request.Club, request.Team, request.Day) != (Ctx.SaveKey, Ctx.CurrentTeam, Ctx.CurrentGameDay)
            || await ManagerReview.CurrentSession() != request.Session)
        {
            ClearAdvance();
            _advanceResult = "FMのセーブ・担当チーム・日付が変わり、進行予約を解除";
            Log.Add(_advanceResult);
            return;
        }
        if (IsDisposed || _loadingTargets || !ReferenceEquals(_advanceRequested, request)) return;
        if (PauseForUnfilledStarters(request)) return;

        _advanceRequested = null;
        _advanceSending = true;
        _advanceWork = "進行前にFMの日付と担当チームを確認中…";
        UpdateAdvanceButton();
        try
        {
            bool auto = _autoAdvance;
            var (moved, line) = await Inbox.Continue(stop: () => auto && !_autoAdvance, status: work =>
            {
                _advanceWork = work;
                ShowActivity();
            });
            _advanceResult = line;
            Log.Add(_advanceResult);
            await AfterAdvance(request.Day, moved);
        }
        finally
        {
            _advanceSending = false;
            UpdateAdvanceButton();
        }
    }

    // ---------------------------------------------------------------- refresh

    void AppendLog(string save, string line)
        => BeginInvokeSafe(() => { if (_logSave == save) _log.AppendText(line + Environment.NewLine); });

    void SwitchLog(string save)
    {
        if (_logSave == save) return;
        _logSave = save;
        _log.Lines = Log.Recent(save);
    }

    DateTime _nextAbilityRecovery;

    async Task RefreshAll(bool force)
    {
        if (_busy) return;
        _busy = true;
        if (force) ShowRefreshWork("クラブと編成を更新中…");
        bool completed = false, dayPass = false;
        try
        {
            if (!await Game.Connected()) { ClearAdvance(); SwitchLog(null); _status.Text = "FM中継に接続できない。FMを起動してセーブを開く。"; return; }
            if (!await Ctx.Load() || Ctx.SaveKey == null) { ClearAdvance(); SwitchLog(null); _status.Text = "FMのセーブ名・日付を確認中"; return; }
            if (!await Ctx.MatchesLiveTeam()) { ClearAdvance(); _status.Text = "FMの担当チームを確認中"; return; }
            SwitchLog(Ctx.SaveKey);
            await ReadAdvanceWindow();
            if (_activePage == _negotiationLogPage && _negotiationLogClub != Ctx.SaveKey) ReloadNegotiationLog();
            _status.Text = $"{Ctx.CurrentClubName}　{Ctx.CurrentGameDay:yyyy/M/d}　{Ctx.SaveName}";
            ShowDirector();
            var scope = Ctx.Scope;
            bool newClub = (scope.Save, scope.Session) != (_lastSave, _lastSession);
            bool newDay = scope.Day != _lastDay || newClub;
            bool recoverAbilities = Ctx.SquadAbilitiesCurrent && SquadEval.AbilityRefreshPending
                && DateTime.UtcNow >= _nextAbilityRecovery;
            if (recoverAbilities) _nextAbilityRecovery = DateTime.UtcNow.AddSeconds(30);
            dayPass = newDay || force || recoverAbilities;
            if (dayPass)
            {
                _advanceDayReady = false;
                ShowRefreshWork("クラブと編成を更新中…");
                await InitializeClubDuties();
            }
            if (!dayPass)
            {
                // when the messages or the transfer activity change (or after 10 quiet minutes): the replies to our
                // bids, then the offers we received
                bool due = !Game.ReadOnly && Settings.Current.finalDecision != "delegate"
                    && (Settings.Current.autoReject || Settings.Current.autoOffer) && await OfferPolicy.TickDue();
                // contracts hardly move on their own: looked at when
                // FM shows a change, every 15 seconds only while an agreed signing waits for the app, else once a minute
                double pace = !BoardPolicy.Loaded || Negotiation.ContractStepPending ? 15 : 60;
                if (due || (DateTime.UtcNow - _contractCheckAt).TotalSeconds >= pace)
                {
                    _contractCheckAt = DateTime.UtcNow;
                    // acquisitions wait for the board's lines (Transfers.AcquisitionEnabled): retry until they are read
                    if (!BoardPolicy.Loaded)
                    {
                        try { await ClubContext.Refresh(force: false); }
                        catch (Exception error) { Log.Error("SD・役員会の方針の読み取り：", error); }
                    }
                    ShowRefreshWork("選手の契約を確認中…");
                    await Negotiation.CheckPlayerContracts();
                }
                if (due)
                {
                    ShowRefreshWork("移籍オファーと放出予定を確認中…");
                    bool handled = false;
                    try
                    {
                        await Negotiation.CheckReplies();
                        await LoanBids.Daily(); // a club's answer to a loan inquiry stops FM until it is answered
                        if (Settings.Current.autoReject) await OfferPolicy.Daily();
                        await ReplaceDepartures(offer: true);
                        handled = true;
                    }
                    finally { if (!handled) OfferPolicy.Recheck(); }
                }
                // looked at on its own pace: a message left open is listed even on days with nothing else to do
                if ((DateTime.UtcNow - _queueCheckAt).TotalSeconds >= 30)
                {
                    _queueCheckAt = DateTime.UtcNow;
                    await ManagerQueue.Refresh();
                }
                await ObserveFm(force: false);
                completed = true;
                return;
            }
            var dayClock = System.Diagnostics.Stopwatch.StartNew();
            _stages.Clear();
            _stageAt = TimeSpan.Zero;
            _stageClock = dayClock;
            Inbox.MarkDirty(); // a new day (or a forced refresh): read the messages again, once, then share that listing
            await OfferPolicy.TickSeen();
            ShowRefreshWork("移籍期間と役員会の方針を確認中…");
            try { await ClubContext.Refresh(force); }
            catch (Exception error) { Log.Error("クラブ文脈の読み取り：", error); }
            Deadline.Report();
            Stage("クラブ状況");
            (_lastSave, _lastSession, _lastDay) = scope;
            // Not every day: the full round runs once a game week
            // (and on a new club, 今すぐ更新); on the other days only a change in FM (a message, an offer, the transfer
            // activity, a required task) makes the app answer, and nothing else is read.
            // in a transfer window every 3 days
            // the day of the last full round is kept per save: a restarted app (a new build) no longer runs it again
            // at once (2 minutes each time)
            if (newClub)
                _weekDay = Ctx.SaveKey is string loaded && Settings.Current.fullRoundBySave.GetValueOrDefault(loaded) is string kept
                    && DateTime.TryParse(kept, out var keptDay) ? keptDay : null;
            bool weekly = force || recoverAbilities || _weekDay is not DateTime lastWeek || _lastDay is not DateTime thisDay
                || thisDay < lastWeek || (thisDay - lastWeek).TotalDays >= 7
                || (thisDay - lastWeek).TotalDays >= WindowRoundDays && await TransferWindowOpen(thisDay) == true;
            if (!weekly) ShowRefreshWork("FMの変化を確認中…");
            bool changed = weekly || await OfferPolicy.Changed();
            Stage("変化の確認");
            var month = (Ctx.SaveKey, Ctx.CurrentGameDay?.Year, Ctx.CurrentGameDay?.Month);
            // Handle replies that can block FM before reading the scouting and squad reports.
            if (newDay && changed)
            {
                ShowRefreshWork("貸出の要対応を確認中…");
                try
                {
                    await SquadEval.RefreshSaleAvailability();
                    if (scope == Ctx.Scope) await OfferPolicy.CheckBlockingLoanAtDayChange();
                }
                catch (Exception error) { Log.Error("貸出の要対応確認：", error); }
                Stage("貸出の要対応");
            }
            if ((newDay && changed) || force)
            {
                ShowRefreshWork("獲得の返答を確認中…");
                try
                {
                    await RegistrationSlots.Refresh();
                    if (scope == Ctx.Scope) await Negotiation.Daily();
                }
                catch (Exception error) { Log.Error("獲得オファーの返答確認：", error); }
                Stage("獲得の返答");
            }
            if (newClub) await OnClubLoaded(weekly, changed);
            if (!await Ctx.Load() || scope != Ctx.Scope) return;
            Log.Add(force ? "更新" : $"日付が変わった：{_lastDay:yyyy/M/d}");
            if (!force && !newClub) await OnNewDay(weekly, changed);
            if (!weekly && Transfers.AcquisitionEnabled && Ctx.Scope == scope && scope.Day is DateTime retryDay)
            {
                var retryGroups = Negotiation.RecentlyClosedGroups(retryDay);
                var starterGaps = Deadline.StarterGaps();
                // the next full round can be after the close: in the last days every open position is tried again each day
                if (Deadline.DaysLeft is <= WindowRoundDays) starterGaps.UnionWith(Deadline.OpenGroups());
                bool roundLeft = Transfers.RoundLeft(retryDay);
                if ((roundLeft || retryGroups.Count > 0 || starterGaps.Count > 0)
                    && await ClubContext.IsWindowOpen(retryDay) == true && Ctx.Scope == scope)
                {
                    if (Deadline.PlanningDays is <= Deadline.FinalDays) retryGroups.UnionWith(starterGaps);
                    if (roundLeft || retryGroups.Count > 0)
                    {
                        ShowRefreshWork("未充足の補強候補を確認中…");
                        try
                        {
                            if (await Transfers.Daily(onlyGroups: roundLeft ? null : retryGroups) is string replacement) Log.Add(replacement);
                        }
                        catch (Exception error) { Log.Error("未充足の補強候補：", error); }
                        Stage("未充足の補強候補");
                    }
                }
            }
            // reads FM only while a recall is waiting
            try { await LoanRecall.Confirm(); }
            catch (Exception error) { Log.Error("呼び戻しの確認：", error); }
            if (!weekly)
            {
                ShowRefreshWork("受信と監督の対応待ちを確認中…");
                if (changed) ShowInbox(await Inbox.Recent());
                Stage("受信");
                // a restarted app on a day without the weekly round left the own-team table empty until its tab was pressed
                if (newClub && _activePage == _squadPage) await LoadSquadView(reuse: true);
                await ManagerQueue.Refresh();
                Stage("監督の対応待ち");
                Log.Add($"日次処理の終了：{dayClock.Elapsed.TotalSeconds:0.0}秒（{(changed ? "FMに変化あり、返答のみ" : "変化なし")}。次の週次の処理は{_weekDay?.AddDays(7):yyyy/M/d}）内訳 {string.Join("、", _stages)}");
                OfferPolicy.KeepDayPrint(taken: !force);
                completed = _advanceDayReady = true;
                return;
            }
            _weekDay = _lastDay;
            if (Ctx.SaveKey is string roundSave && _lastDay is DateTime roundDay)
            {
                Settings.Current.fullRoundBySave[roundSave] = roundDay.ToString("yyyy-MM-dd");
                Settings.Save();
            }
            ShowRefreshWork("スカウト・獲得候補を更新中…");
            ShowVerdicts(await Verdict.Refresh() ?? Verdict.Last);
            // a restarted app or another save loaded checked again at once (the list's 72 players): the day of the last check is kept per save
            if (_scoutMonth.Item1 != Ctx.SaveKey && Ctx.SaveKey is string scoutSave && _lastDay is DateTime scoutToday
                && Settings.Current.scoutDayBySave.GetValueOrDefault(scoutSave) is string keptScout
                && DateTime.TryParse(keptScout, out var keptScoutDay) && keptScoutDay <= scoutToday)
            {
                _scoutDay = keptScoutDay;
                _scoutMonth = (scoutSave, keptScoutDay.Year, keptScoutDay.Month);
            }
            bool scoutDue = force || month != _scoutMonth || _scoutDay is null || _scoutDay > _lastDay;
            ShowScout(scoutDue ? await ScoutDept.Refresh(withResponsibilities: !_respRead) ?? ScoutDept.Last : ScoutDept.Last);
            _respRead = true;
            ShowInbox(await Inbox.Recent());
            // OnNewDay has just read the squad for this club and day: show that instead of reading it a second time
            if (_activePage == _squadPage) await LoadSquadView(reuse: !force);
            // The automatic list reads FM's answers and asks when they are missing or due to be refreshed.
            if (scoutDue && SquadEval.AbilitiesReady)
            {
                // a departure found earlier in this round made the list again minutes ago (two runs of 45 s each):
                // the same day's reads would only be judged again
                if (_departureTargetsDay != _lastDay || force) await UpdateTargets(TargetAgentCheck.FirstContact);
                else Log.Add("獲得リスト：今日の放出の確認で作り直したばかりなので、そのまま使う");
                if (SquadEval.AbilitiesReady && scope == Ctx.Scope && Ctx.SaveKey is string checkedSave && _lastDay is DateTime checkedDay)
                {
                    _scoutMonth = month; _scoutDay = _lastDay;
                    Settings.Current.scoutDayBySave[checkedSave] = checkedDay.ToString("yyyy-MM-dd");
                    Settings.Save();
                }
            }
            else if (scoutDue) Log.Add("獲得リスト：FMのスカッド能力評価を再取得中。代理人照会を保留");
            else Log.Add($"獲得リスト：スカウトの確認は月1回（前回 {_scoutDay:yyyy/M/d}）。表示は前回のまま");
            // what the next monthly focus check will ask for (read only; the focuses change on a new day)
            if (force && SquadEval.Needs.Count > 0)
                Log.Add("要補強フォーカスの対象：" + string.Join("、", Scouting.NeedTargets(SquadEval.Needs, Log.Add)
                    .Select(t => $"{t.Position}（番号{t.Posi}）")));
            await ObserveFm(force: force || newDay);
            await ManagerQueue.Refresh();
            Stage("獲得・スカウト・照合");
            Log.Add($"日次処理の終了：{dayClock.Elapsed.TotalSeconds:0.0}秒（週次の処理）内訳 {string.Join("、", _stages)}");
            OfferPolicy.KeepDayPrint(taken: false);
            completed = _advanceDayReady = true;
        }
        catch (Exception e)
        {
            Log.Error("更新: ", e);
            if (_advanceRequested != null || _autoAdvance)
            {
                _advanceDayReady = false;
                StopAdvance("FMを進行できなかった。更新処理でエラー。自動進行を停止");
                _status.Text = _advanceResult;
            }
        }
        finally
        {
            try
            {
                // switched on: a day's work is followed by one look between days (an agreed signing's contract offer
                // goes out in it) before the next day is asked for
                if (completed && dayPass && _autoAdvance && Negotiation.ContractStepPending) _contractCheckAt = DateTime.MinValue;
                if (completed && !dayPass) await QueueNextAdvance();
                if (completed) await SendQueuedAdvance();
            }
            catch (Exception error)
            {
                ClearAdvance();
                StopAdvance("FMへの進行送信でエラー。自動進行を停止");
                Log.Error("FMへの進行送信：", error);
            }
            finally { _busy = false; ShowRefreshWork(null); }
        }
    }

    void ShowVerdicts(List<object> rows)
    {
        _verdicts.BeginUpdate();
        _verdicts.Items.Clear();
        foreach (var r in rows.OfType<Dictionary<string, object>>())
        {
            string S(string k) => Game.Flat(r.GetValueOrDefault(k)) ?? "";
            var v = S("判定");
            var it = new ListViewItem(new[] { S("選手"), S("所属"), S("年齢"), v, S("理由"), string.Join("／", new[] { S("気になる点"), S("前回移籍後の成績") }.Where(value => value.Length > 0)) })
            {
                ForeColor = v == Verdict.Sign ? Ok : v == Verdict.Pass ? Ng : TextC,
            };
            _verdicts.Items.Add(it);
        }
        if (_verdicts.Items.Count == 0) _verdicts.Items.Add(new ListViewItem(new[] { "交渉中の相手クラブの選手はいない", "", "", "", "", "" }) { ForeColor = Muted });
        _verdicts.EndUpdate();
    }

    void ShowScout(Dictionary<string, object> s)
    {
        var lines = new List<string>();
        foreach (var kv in s)
        {
            if (kv.Value is List<object> l)
            {
                lines.Add($"{kv.Key}：");
                foreach (var x in l) lines.Add("　" + (x is Dictionary<string, object> d ? string.Join("　", d.Select(p => $"{p.Key} {Game.Flat(p.Value)}")) : Game.Flat(x)));
                if (l.Count == 0) lines.Add("　なし");
            }
            else lines.Add($"{kv.Key}：{Game.Flat(kv.Value)}");
        }
        _scout.Text = string.Join(Environment.NewLine, lines);
    }

    void ShowInbox(List<Inbox.Item> items)
    {
        _inbox.BeginUpdate();
        _inbox.Items.Clear();
        foreach (var it in items)
            _inbox.Items.Add(new ListViewItem(new[] { it.Title ?? "?", it.From ?? "", string.Join(" / ", it.Buttons) }) { Tag = it, ForeColor = it.Responded ? Muted : TextC });
        if (items.Count == 0) _inbox.Items.Add(new ListViewItem(new[] { "返答待ちはない", "", "" }) { ForeColor = Muted });
        _inbox.EndUpdate();
        ShowInboxBody();
    }

    void ShowInboxBody()
    {
        var it = _inbox.SelectedItems.Count > 0 ? _inbox.SelectedItems[0].Tag as Inbox.Item : null;
        _inboxBody.Text = it?.Body ?? "";
    }

    // ---------------------------------------------------------------- F7

    const int HotkeyId = 0x7C07, WM_HOTKEY = 0x0312;
    [DllImport("user32.dll")] static extern bool RegisterHotKey(IntPtr hWnd, int id, uint mods, uint vk);
    [DllImport("user32.dll")] static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    internal static readonly uint ShowResident = RegisterWindowMessage("WithDirector.ShowResident.v1");
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern uint RegisterWindowMessage(string name);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern IntPtr FindWindow(string className, string title);
    [DllImport("user32.dll")] static extern bool PostMessage(IntPtr window, uint message, IntPtr w, IntPtr l);
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr window, out uint pid);
    [DllImport("user32.dll")] static extern bool AllowSetForegroundWindow(uint pid);

    internal static void ShowExisting()
    {
        if (ShowResident == 0) return;
        var window = FindWindow(null, BuildTitle);
        if (window == IntPtr.Zero) window = FindWindow(null, "with Director");
        if (window == IntPtr.Zero || GetWindowThreadProcessId(window, out uint pid) == 0) return;
        AllowSetForegroundWindow(pid);
        PostMessage(window, ShowResident, IntPtr.Zero, IntPtr.Zero);
    }

    protected override void WndProc(ref Message m)
    {
        if (ShowResident != 0 && m.Msg == ShowResident) { Toggle(true); return; }
        if (m.Msg == WM_HOTKEY && (int)m.WParam == HotkeyId) Toggle(!Visible || WindowState == FormWindowState.Minimized);
        base.WndProc(ref m);
    }

    void Toggle(bool show)
    {
        if (show)
        {
            Show();
            if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
            TopMost = true; Activate(); TopMost = _topmost.Checked;
        }
        else Hide();
    }

    // ---------------------------------------------------------------- widgets

    void BeginInvokeSafe(Action a) { if (IsHandleCreated && !IsDisposed) BeginInvoke(a); }

    static ListView NewList(params (string name, int width)[] cols)
    {
        var lv = new ListView { Dock = DockStyle.Fill, View = View.Details, FullRowSelect = true, BackColor = Card, ForeColor = TextC, BorderStyle = BorderStyle.None, MultiSelect = false, HideSelection = false };
        foreach (var (n, w) in cols) lv.Columns.Add(n, w);
        return lv;
    }

    static TextBox Mono() => new()
    {
        Dock = DockStyle.Fill, Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical,
        BackColor = Card, ForeColor = TextC, BorderStyle = BorderStyle.None, Font = Theme.Body,
    };

    // a text to read: its scroll bar is there only when the text is longer than the pane
    static RichTextBox Reading(string name) => new()
    {
        Dock = DockStyle.Fill, ReadOnly = true, ScrollBars = RichTextBoxScrollBars.Vertical, DetectUrls = false, TabStop = false,
        BackColor = Card, ForeColor = TextC, BorderStyle = BorderStyle.None, Font = Theme.Body, AccessibleName = name,
        LanguageOption = RichTextBoxLanguageOptions.UIFonts,
    };

    // the pane under a list: what the chosen line says in full
    static Panel Pane(Control content, int height)
    {
        var inner = new Panel { Dock = DockStyle.Fill, BackColor = Card, Padding = new Padding(14, 10, 10, 10) };
        inner.Controls.Add(content);
        var outer = new Panel { Dock = DockStyle.Bottom, Height = height, Padding = new Padding(0, 10, 0, 0) };
        outer.Controls.Add(inner);
        return outer;
    }

    // buttons at the left, what they did beside them
    static Panel Toolbar(Label status, int height, params Control[] buttons)
    {
        var row = new FlowLayoutPanel { Dock = DockStyle.Left, AutoSize = true, WrapContents = false, Margin = Padding.Empty };
        row.Controls.AddRange(buttons);
        status.AutoSize = false;
        status.Dock = DockStyle.Fill;
        status.Padding = new Padding(4, 0, 0, 8);
        status.ForeColor = Muted;
        status.TextAlign = ContentAlignment.MiddleLeft;
        status.AutoEllipsis = true;
        var bar = new Panel { Dock = DockStyle.Top, Height = height };
        bar.Controls.Add(status);
        bar.Controls.Add(row);
        return bar;
    }

    static readonly Padding PagePadding = new(16, 4, 16, 16);

    static Panel Page(string name, Control c)
    {
        var p = new Panel { Text = name, BackColor = Bg, Padding = PagePadding };
        p.Controls.Add(c);
        return p;
    }

    static Button FlatButton(string text)
    {
        var b = new FlatDarkButton
        {
            Text = text, AutoSize = true, MinimumSize = new Size(0, 34), Padding = new Padding(8, 0, 8, 0), FlatStyle = FlatStyle.Flat,
            BackColor = Theme.Raised, ForeColor = TextC, Margin = new Padding(0, 0, 8, 0), Cursor = Cursors.Hand,
        };
        b.FlatAppearance.BorderColor = Theme.Line;
        b.FlatAppearance.MouseOverBackColor = Theme.Line;
        return b;
    }

    static Button Btn(string text, Func<Task> onClick) => Runs(FlatButton(text), onClick);

    static T Runs<T>(T b, Func<Task> onClick) where T : Button
    {
        b.Click += async (_, _) => { b.Enabled = false; try { await onClick(); } catch (Exception e) { Log.Error("", e); } finally { b.Enabled = true; } };
        return b;
    }
}

internal static class Program
{
    [STAThread]
    static void Main()
    {
        var check = Environment.GetCommandLineArgs().FirstOrDefault(arg => arg.StartsWith("--check-build=", StringComparison.Ordinal));
        if (check != null)
        {
            // Offline deployment check. No resident instance, FM requests or settings changes.
            Environment.ExitCode = check == "--check-build=" + typeof(Program).Assembly.GetName().Version.ToString(3) ? 0 : 2;
            return;
        }
        Game.ReadOnly = Environment.GetCommandLineArgs().Any(x => x == "--readonly");
        var record = Environment.GetCommandLineArgs().FirstOrDefault(x => x is "--record-fm-start" or "--record-fm-stop");
        if (Game.ReadOnly && record != null)
        {
            var result = Task.Run(() => Game.RecordUi(record == "--record-fm-start")).GetAwaiter().GetResult();
            var directory = SaveFiles.Root;
            Directory.CreateDirectory(directory);
            File.WriteAllText(Path.Combine(directory, "fm-record.json"), JsonSerializer.Serialize(result, Game.Json));
            return;
        }
        if (Game.ReadOnly && Environment.GetCommandLineArgs().Contains("--dump-contract-schema"))
        {
            var directory = SaveFiles.Root;
            Directory.CreateDirectory(directory);
            var path = Path.Combine(directory, "contract-schema.txt");
            try { File.WriteAllText(path, Task.Run(Game.ContractSchema).GetAwaiter().GetResult()); }
            catch (Exception error) { File.WriteAllText(path, Log.Hide(error.ToString())); }
            return;
        }
        if (Environment.GetCommandLineArgs().Contains("--dump-transfer-check"))
        {
            Game.ReadOnly = true;
            var directory = SaveFiles.Root;
            Directory.CreateDirectory(directory);
            var path = Path.Combine(directory, "transfer-check.txt");
            try
            {
                var lines = Task.Run(async () =>
                {
                    if (!await Ctx.Load()) return new List<string> { "FMのセーブ名・クラブ・日付を確認できなかった" };
                    var result = new List<string> { $"{Ctx.CurrentClubName} {Ctx.CurrentGameDay:yyyy-MM-dd}",
                        $"FMセーブ {Ctx.SaveName}", $"アプリの保存キー {Ctx.SaveKey}",
                        $"アプリのセーブ情報 {SaveFiles.For(Ctx.SaveKey, "save.json")}" };
                    result.AddRange(await RegistrationEvidence.ReadDetails());
                    const string registrationPlayer = "--registration-player=";
                    string playerArg = Environment.GetCommandLineArgs().FirstOrDefault(arg => arg.StartsWith(registrationPlayer, StringComparison.Ordinal));
                    if (playerArg != null && long.TryParse(playerArg[registrationPlayer.Length..], out long playerId) && playerId > 0)
                        result.AddRange(await RegistrationEvidence.DescribePlayer(playerId));
                    result.Add(await Deadline.ReadBoardRequestSummary());
                    result.AddRange(await OfferPolicy.DescribeAffiliates());
                    var intake = await YouthEval.ReadIntake();
                    result.Add(intake == null ? "FMユースインテーク：候補一覧を確認できない"
                        : $"FMユースインテーク：{intake.Count}人（選手ID {string.Join("、", intake.OrderBy(id => id))}）");
                    result.AddRange(await Negotiation.CompareTrackedOffers());
                    var elapsed = System.Diagnostics.Stopwatch.StartNew();
                    var inbox = await Inbox.List();
                    result.Add($"受信一覧 {inbox.Count}件、{elapsed.Elapsed.TotalSeconds:F1}秒");
                    result.Add($"件名 {inbox.Count(item => !string.IsNullOrWhiteSpace(item.Title))}件、返答可能 {inbox.Count(item => item.CanRespond && !item.Responded)}件、ボタン取得 {inbox.Count(item => item.Buttons.Count > 0)}件");
                    foreach (var item in inbox.Where(item => item.CanRespond && !item.Responded))
                        result.Add($"  要対応 #{item.Id} {item.Title}（カード {item.Card}／種別 {item.Kind}、選手ID {item.OfferPlayerRef}、ボタン {string.Join("／", item.Buttons)}）");
                    result.AddRange(await OfferPolicy.DescribeTransferActivity());
                    var activeLoans = await LoanReview.Refresh(publish: false);
                    result.Add($"FMで貸出中 {activeLoans.Count}人（貸出先を確認済み）");
                    result.AddRange(activeLoans.Select(loan => $"  選手ID {loan.Key} → {loan.Value.Club}、貸出契約終了 " +
                        (loan.Value.ContractEnd?.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture) ?? "未確認") +
                        $"、FMの現在の呼び戻し可否 {loan.Value.CanTerminate switch { true => "可", false => "不可", _ => "未確認" }}、" +
                        $"{loan.Value.Decision}（{loan.Value.Reason}）"));
                    return result;
                }).GetAwaiter().GetResult();
                File.WriteAllLines(path, lines);
            }
            catch (Exception e) { File.WriteAllText(path, Log.Hide(e.ToString())); }
            return;
        }
        // research: the offers in memory that involve our club, to a file, then exit (no window, no daily work)
        if (Environment.GetCommandLineArgs().Contains("--dump-squad"))
        {
            var outp = Path.Combine(SaveFiles.Root, "squad.txt");
            try
            {
                var sq = Task.Run(() => SquadEval.Read()).GetAwaiter().GetResult();
                var nd = SquadEval.ReadNeeds();
                File.WriteAllLines(outp, SquadEval.Report(sq, nd).Concat(Planner.Report(sq.Where(p => p.Id != 0).GroupBy(p => p.Id).ToDictionary(g => g.Key, g => g.First().Name))));
            }
            catch (Exception e) { File.WriteAllText(outp, Log.Hide(e.ToString())); }
            return;
        }
        // research: the scouting centre's candidates as judged, to a file (read only)
        if (Environment.GetCommandLineArgs().Contains("--dump-targets"))
        {
            var outp = Path.Combine(SaveFiles.Root, "targets.txt");
            try { File.WriteAllLines(outp, Task.Run(() => Transfers.Candidates()).GetAwaiter().GetResult().Select(t => t.ToString())); }
            catch (Exception e) { File.WriteAllText(outp, Log.Hide(e.ToString())); }
            return;
        }
        // research: the scouting priority list (grade, knowledge, being scouted), to a file (read only)
        if (Environment.GetCommandLineArgs().Contains("--dump-scout"))
        {
            var outp = Path.Combine(SaveFiles.Root, "scout.txt");
            try { File.WriteAllLines(outp, Task.Run(() => ScoutPriority.Read(Transfers.CentreList, 40)).GetAwaiter().GetResult().Select(e => $"{e.Rank}\t{e}\t{e.Ref}")); }
            catch (Exception e) { File.WriteAllText(outp, Log.Hide(e.ToString())); }
            return;
        }
        // research: the focus plan (which competitions the scouts can carry, which app focuses would be removed), read only
        if (Environment.GetCommandLineArgs().Contains("--dump-focusplan"))
        {
            var outp = Path.Combine(SaveFiles.Root, "focusplan.txt");
            try
            {
                var lines = Task.Run(async () =>
                {
                    await Ctx.Load();
                    var s = await Scouting.Read();
                    var open = await FocusRebuild.ReadOpen(includeStatus: true);
                    // a preview of the monthly check with the same rules (nothing is saved or sent)
                    var managed = Settings.Current.Managed;
                    var needIds = Settings.Current.NeedFocusIds(Ctx.SaveKey ?? "?").Values.ToHashSet();
                    Scouting.CountUserFocuses(s, open);
                    var plan = Scouting.MarketPlan(s, open, needIds);
                    var res = new List<string> { $"スカウト{s.Scouts.Count}人、進行中{open.Count}件（手動{s.UserFocuses}件、要補強{needIds.Count}件）" };
                    res.Add($"IsStaffAtFullCapacity = {s.StaffAtFullCapacity?.ToString() ?? "取得できず"}");
                    foreach (var focus in open)
                        res.Add($"#{focus.Id} {focus.Name ?? focus.Areas}（{(managed.Contains(focus.Id) ? "アプリ" : "手動")}、{focus.Status ?? "状態不明"}）");
                    res.AddRange(plan.Select(r => $"{(r.InPlan ? "○" : "×")} {r.Country} {r.Competition}（{r.Why}）担当{r.Scout ?? "-"}：{(r.Skip ? r.SkipWhy : "これから作る")}"));
                    res.AddRange(Scouting.PastPlan(open, plan, needIds).Select(o => "外す：" + o.Areas));
                    return res;
                }).GetAwaiter().GetResult();
                File.WriteAllLines(outp, lines);
            }
            catch (Exception e) { File.WriteAllText(outp, Log.Hide(e.ToString())); }
            return;
        }
        if (Environment.GetCommandLineArgs().Contains("--dump-offers"))
        {
            var path = Path.Combine(SaveFiles.Root, "offers.txt");
            File.WriteAllLines(path, Offers.ReadOurs().Select(o => o.ToString()));
            return;
        }
        bool firstInstance = true;
        using var resident = Game.ReadOnly ? null : new Mutex(true, @"Local\WithDirector.Resident", out firstInstance);
        if (!firstInstance) { MainForm.ShowExisting(); return; }
        try
        {
            ApplicationConfiguration.Initialize();
            ErrorLog.WatchUnhandled();
            Theme.UseDarkSystemParts();
            Application.Run(new MainForm());
        }
        finally { resident?.ReleaseMutex(); }
    }
}
