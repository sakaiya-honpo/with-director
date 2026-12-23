namespace WithDirector;

internal sealed partial class MainForm
{
    readonly Panel _workspaceContent = new() { Dock = DockStyle.Fill, Margin = Padding.Empty };
    readonly Table _squadView = new Table(1, ("選手名", 176), ("位置", 104), ("役割", 76), ("売却の方針", 228), ("延長交渉", 152),
        ("契約満了", 152), ("週給", 92), ("SD市場価値", 118), ("SDの延長判断", 260), ("SDの売却判断", 180), ("本人の状況（FM）", 320)).AlignRight(6, 7).Painted(SquadSaleColumn, 276);

    const int SquadSaleColumn = 3, SquadRenewalColumn = 4, SquadStanceColumn = 9;
    // the permission button on every player: on = the SD negotiates his renewal when it judges the time is right
    const string RenewalAllowed = "許可中", RenewalNotAllowed = "許可する";
    // the three choices share one cell; Share = the part of its width
    static readonly (string Stance, string Label, float Share)[] Stances =
        { (SquadEval.StanceProtect, "売却不可", 0.31f), (null, "オファー次第", 0.38f), (SquadEval.StanceSell, "積極売却", 0.31f) };
    readonly Label _squadActionStatus = new()
    {
        Dock = DockStyle.Bottom, Height = 24, ForeColor = Ok, Font = Theme.Small, AutoEllipsis = true,
        TextAlign = System.Drawing.ContentAlignment.MiddleLeft,
    };
    readonly RichTextBox _squadDetails = Reading("選んだ選手の判断");
    (string Club, DateTime Day, string Session)? _squadRenewalSnapshot;
    Panel _squadPage, _activePage;
    (Panel Squad, Panel Bids, Panel Contracts, Panel SeasonPlan) _ownPages;
    NavButton _squadButton, _targetsButton;
    bool _loadingSquad;

    void BuildWorkspace()
    {
        _squadPage = Page("スカッド", _squadView);
        _ownPages = (_squadPage, BidsPage(), ContractsPage(), SeasonPlanPage());
        var targets = TargetsPage();
        _negotiationLogPage = NegotiationLogPage();
        AddSquadActions();
        var inbox = Page("返答待ち", _inbox);
        inbox.Controls.Add(_inboxBody);

        // not on the menu. The pages are still built: the daily work
        // fills their lists, and the log is also written to the file.
        foreach (var page in new[] { ManagerReviewPage(), inbox, ScoutSetupPage(),
            Page("スカウト部門", _scout), DutiesPage(), Page("判定", _verdicts), Page("ログ", _log) })
            AddWorkspacePage(page);
        _windowPlanPage = WindowPlanPage();
        _renewalStatusPage = RenewalStatusPage();
        foreach (var page in new[] { _squadPage, _renewalStatusPage, _ownPages.Bids, _ownPages.Contracts, _ownPages.SeasonPlan, targets, _windowPlanPage, _negotiationLogPage })
            AddWorkspacePage(page);

        _squadButton = Nav("自チーム", async () => { ShowWorkspacePage(_squadPage); await LoadSquadView(); });
        // right under 自チーム: where each renewal stands
        _renewalStatusButton = Nav("契約延長", async () =>
        {
            ShowWorkspacePage(_renewalStatusPage);
            if (SquadEval.Last.Count == 0 || SquadEval.LastClub != Ctx.SaveKey) await LoadSquadView(reuse: true);
            ShowRenewalStatus();
        });
        _targetsButton = Nav("獲得リスト", async () =>
        {
            ShowWorkspacePage(targets);
            if (_loadingTargets) return;
            if (_targetSnapshot is not { } snapshot || snapshot.Club != Ctx.SaveKey
                || snapshot.Day != Ctx.CurrentGameDay || snapshot.Session != await ManagerReview.CurrentSession())
                await LoadTargets();
            else ShowTargets();
        });
        _windowPlanButton = Nav("移籍計画", () =>
        {
            ShowWorkspacePage(_windowPlanPage);
            ShowWindowPlan();
            return Task.CompletedTask;
        });
        _negotiationLogButton = Nav("ログ", () =>
        {
            ShowWorkspacePage(_negotiationLogPage);
            ReloadNegotiationLog();
            return Task.CompletedTask;
        });
        // 「自チーム」 is the squad list alone: no 売却・貸出 / 契約管理 / 編成計画 tabs
        ShowWorkspacePage(_squadPage);
    }

    static NavButton Nav(string text, Func<Task> onClick) => Runs(new NavButton(text), onClick);

    async Task OfferPurchaseLoan()
    {
        if (_managerWriting || _loadingSquad || _squadRenewalSnapshot is not { } snapshot
            || _squadView.Chosen is not SquadEval.Player player)
        { _squadActionStatus.Text = "自チームの選手を1人選択"; return; }
        using var form = new Form { Text = $"{player.Name}をTransferRoomへ売り込み", ClientSize = new Size(360, 150),
            StartPosition = FormStartPosition.CenterParent, FormBorderStyle = FormBorderStyle.FixedDialog, MaximizeBox = false, MinimizeBox = false };
        var kinds = new ComboBox { Left = 15, Top = 12, Width = 320, DropDownStyle = ComboBoxStyle.DropDownList };
        kinds.Items.AddRange(new[] { "買取義務付きレンタル", "買取オプション付きレンタル" });
        kinds.SelectedIndex = 0;
        var price = new NumericUpDown { Left = 125, Top = 55, Width = 210, Minimum = 1, Maximum = 2_000_000_000, ThousandsSeparator = true };
        price.Value = (decimal)Math.Clamp(Math.Round(SaleValuation.Value(player)), 1, (double)price.Maximum);
        var send = new Button { Left = 220, Top = 98, Width = 115, Text = "条件を送信", DialogResult = DialogResult.OK };
        form.Controls.AddRange(new Control[] { kinds, new Label { Left = 15, Top = 58, Text = "買取金額（£）" }, price, send });
        Theme.Skin(form);
        if (form.ShowDialog(this) != DialogResult.OK) return;
        _managerWriting = true;
        try
        {
            string result = await ManagerReview.CheckSession(snapshot.Club, snapshot.Day, snapshot.Session)
                ?? await SaleExecution.OfferPurchaseLoan(player.Id, kinds.SelectedIndex == 0, (double)price.Value, Ctx.Scope);
            _squadActionStatus.Text = result;
            Log.Add($"{player.Name}：{result}");
        }
        finally { _managerWriting = false; }
    }

    void AddSquadActions()
    {
        // under the list: the chosen player's judgements in full, and what can be done with him
        var pane = new Panel { Dock = DockStyle.Fill };
        pane.Controls.Add(_squadDetails);
        pane.Controls.Add(_squadActionStatus);
        if (!Game.ReadOnly)
        {
            var actions = new FlowLayoutPanel
            {
                Dock = DockStyle.Right, Width = 196, FlowDirection = FlowDirection.TopDown, WrapContents = false, Padding = new Padding(12, 0, 0, 0),
            };
            foreach (var button in new[]
            {
                Btn("提携先に貸出打診", () => MoveSelectedToAffiliate(loan: true)),
                Btn("提携先へ移動", () => MoveSelectedToAffiliate(loan: false)),
                Btn("買取付きで売り込み", OfferPurchaseLoan),
            })
            {
                button.AutoSize = false;
                button.Size = new System.Drawing.Size(180, 36);
                button.Margin = new Padding(0, 0, 0, 6);
                actions.Controls.Add(button);
            }
            pane.Controls.Add(actions);
        }
        _squadPage.Controls.Add(Pane(pane, 160));

        // columns can be dragged into any order beside the name, and the order is kept (place → column)
        _squadView.AllowUserToOrderColumns = true;
        if (Settings.Current.squadColumnOrder is { } order && order.Count == _squadView.Columns.Count && order[0] == 0
            && order.OrderBy(i => i).SequenceEqual(Enumerable.Range(0, order.Count)))
            for (int place = 1; place < order.Count; place++) _squadView.Columns[order[place]].DisplayIndex = place;
        _squadView.ColumnDisplayIndexChanged += (_, _) => BeginInvokeSafe(() =>
        {
            var now = _squadView.Columns.Cast<DataGridViewColumn>().OrderBy(column => column.DisplayIndex).Select(column => column.Index).ToList();
            if (Settings.Current.squadColumnOrder?.SequenceEqual(now) == true) return;
            Settings.Current.squadColumnOrder = now;
            Settings.Save();
        });

        _squadView.CellPainting += PaintSquadCell;
        _squadView.ChosenChanged += ShowSquadDetails;
        _squadView.CellMouseMove += (_, e) => _squadView.Cursor = e.RowIndex >= 0 && e.ColumnIndex is SquadSaleColumn or SquadRenewalColumn
            ? Cursors.Hand : Cursors.Default;
        _squadView.CellMouseLeave += (_, _) => _squadView.Cursor = Cursors.Default;
        _squadView.CellMouseClick += async (_, e) =>
        {
            if (e.Button != MouseButtons.Left || e.RowIndex < 0 || e.ColumnIndex < 0) return;
            var row = _squadView.Rows[e.RowIndex];
            if (row.Tag is not SquadEval.Player player || player.Id <= 0) return;
            if (e.ColumnIndex == SquadRenewalColumn) { await ToggleRenewal(row, player); return; }
            if (e.ColumnIndex != SquadSaleColumn) return;
            var cell = new System.Drawing.Rectangle(System.Drawing.Point.Empty, row.Cells[SquadSaleColumn].Size);
            int at = Array.FindIndex(StanceBoxes(cell), box => box.Contains(e.Location));
            if (at < 0) return;
            string stance = Stances[at].Stance;
            Settings.Current.SetSaleStance(player.Id, stance);
            Settings.Save();
            SquadEval.ApplyStance(player);
            row.Cells[SquadSaleColumn].Value = Stances[at].Label;
            row.Cells[SquadStanceColumn].Value = StanceText(player);
            _squadView.InvalidateRow(row.Index);
            _squadActionStatus.Text = stance == SquadEval.StanceSell
                ? $"{player.Name}：積極売却。オファーへの返答に適用"
                : $"{player.Name}：{StanceLabel(stance)}";
            ShowSquadDetails();
        };
        _squadView.Confirmed += async row =>
        {
            if (row.Tag is SquadEval.Player { Id: > 0 } player) await ToggleRenewal(row, player);
        };
    }

    static System.Drawing.Rectangle[] StanceBoxes(System.Drawing.Rectangle cell)
    {
        var all = System.Drawing.Rectangle.Inflate(cell, -6, -5);
        var boxes = new System.Drawing.Rectangle[Stances.Length];
        float x = all.Left;
        for (int i = 0; i < boxes.Length; i++)
        {
            float width = all.Width * Stances[i].Share;
            boxes[i] = new((int)x, all.Top, (int)(x + width) - (int)x, all.Height - 1);
            x += width;
        }
        return boxes;
    }

    void PaintSquadCell(object sender, DataGridViewCellPaintingEventArgs e)
    {
        if (e.RowIndex < 0 || e.ColumnIndex is not (SquadSaleColumn or SquadRenewalColumn)
            || _squadView.Rows[e.RowIndex].Tag is not SquadEval.Player { Id: > 0 } player) return;
        e.PaintBackground(e.CellBounds, (e.State & DataGridViewElementStates.Selected) != 0);
        e.Handled = true;
        if (e.ColumnIndex == SquadRenewalColumn)
        {
            bool allowed = Settings.Current.RenewalPermitted(player.Id);
            // the player said he will not renew: marked whatever the permission
            bool refused = Settings.Current.RenewalRefused(player.Id) != null;
            var box = System.Drawing.Rectangle.Inflate(e.CellBounds, -6, -5);
            box.Height--;
            Theme.Pill(e.Graphics, box, AppText.Out(RenewalText(player)), refused ? Ng : allowed ? Ok : Muted,
                refused ? Theme.BadFill : allowed ? Theme.GoodFill : System.Drawing.Color.Empty,
                refused || allowed ? System.Drawing.Color.Empty : Theme.Line);
            return;
        }
        string chosen = Settings.Current.SaleStance(player.Id);
        var boxes = StanceBoxes(e.CellBounds);
        for (int i = 0; i < boxes.Length; i++)
        {
            bool on = Stances[i].Stance == chosen;
            var (ink, fill) = !on ? (Muted, System.Drawing.Color.Empty) : Stances[i].Stance switch
            {
                SquadEval.StanceProtect => (Ng, Theme.BadFill),
                SquadEval.StanceSell => (Ok, Theme.GoodFill),
                _ => (TextC, Theme.Line),
            };
            Theme.Pill(e.Graphics, boxes[i], AppText.Out(Stances[i].Label), ink, fill, System.Drawing.Color.Empty);
        }
    }

    void ShowSquadDetails()
    {
        if (_squadView.Chosen is not SquadEval.Player player)
        {
            _squadDetails.Text = "選手を選ぶと、SDの判断の全文をここに出す。";
            return;
        }
        _squadDetails.Text = string.Join("\n", new[]
        {
            $"{player.Name}　{player.Position}　{player.Role}",
            $"延長　{player.Contract ?? "延長評価を確認中"}",
            $"売却　{StanceText(player)}　{SaleValuation.Describe(player)}",
            player.SituationText is string situation ? $"本人　{situation}" : null,
        }.Where(line => line != null));
        _squadDetails.Select(0, player.Name.Length);
        _squadDetails.SelectionFont = Theme.Heading;
        _squadDetails.Select(0, 0);
    }

    // the renewal button's words: the permission, and 「本人拒否」 when his agent said he will not renew
    static string RenewalText(SquadEval.Player player)
        => (Settings.Current.RenewalPermitted(player.Id) ? RenewalAllowed : RenewalNotAllowed)
            + (Settings.Current.RenewalRefused(player.Id) is string refused
                && DateTime.TryParse(refused, out var on) ? $"・本人拒否 {on:M/d}" : "");

    // Turns the permission on or off. Turned on, the talks start at once, whatever the SD judged
    // (the 許可 is the manager's order).
    async Task ToggleRenewal(DataGridViewRow row, SquadEval.Player player)
    {
        if (player.Id <= 0 || Ctx.SaveKey == null) return;
        bool allow = !Settings.Current.RenewalPermitted(player.Id);
        Settings.Current.SetRenewalPermitted(player.Id, allow);
        Settings.Save();
        row.Cells[SquadRenewalColumn].Value = RenewalText(player);
        _squadView.InvalidateRow(row.Index);
        if (!allow) { _squadActionStatus.Text = $"{player.Name}：延長交渉の許可を取り消した"; return; }
        bool wanted = ContractRenewals.Plan(new[] { player }).Any(plan => plan.Renew);
        _squadActionStatus.Text = wanted ? $"{player.Name}：延長交渉を許可"
            : $"{player.Name}：延長交渉を許可。今のSDの判断は「{player.Contract ?? "延長評価を確認中"}」。延長候補になれば交渉する";
        if (wanted) await ExecuteSquadRenewal(player);
    }

    // The permitted players the SD wants to renew, once in three months (Settings.ContractRoundDue).
    (string, DateTime)? _renewalCheckDay;

    // stoppedOnly: between the rounds, only the talks that were cut short before any terms went out, and
    // (newlyPermitted, weekly) those the manager has permitted since and nobody has talked to
    // false: not gone through to the end
    async Task<bool> RenewPermitted(bool stoppedOnly, bool newlyPermitted = false)
    {
        if (Game.ReadOnly || Ctx.SaveKey is not string club || Ctx.CurrentGameDay is not DateTime day) return false;
        // Retry unread terms next game day. RenewalDue keeps the existing cooldown for attempted talks.
        if (_renewalCheckDay == (club, day)) return false;
        bool Stopped(long id) => ContractRenewals.StoppedEarly(NegotiationLog.Find(club, $"renewal:{id}"));
        bool Open(SquadEval.Player p) => Stopped(p.Id) || newlyPermitted && Settings.Current.LastRenewalTried(p.Id) == null
            || ContractRenewals.PromptReview(p, day) && Settings.Current.RenewalDue(p.Id, day, ContractRenewals.RetryDays(p));
        if (stoppedOnly && !ContractRenewals.Plan(SquadEval.Last).Any(row => row.Renew
            && Settings.Current.RenewalPermitted(row.Player.Id) && Open(row.Player))) return true;
        _renewalCheckDay = (club, day);
        await SquadEval.RefreshSituations();
        if (Ctx.SaveKey != club || Ctx.CurrentGameDay != day) return false;
        // a player FM shows asking for a new contract (or promised one) is not left for the full retry wait
        var due = ContractRenewals.Plan(SquadEval.Last).Where(row => row.Renew && Settings.Current.RenewalPermitted(row.Player.Id)
            && NegotiationLog.Find(club, $"renewal:{row.Player.Id}")?.Result != ContractRenewals.Offered
            && !(NegotiationLog.Find(club, $"renewal:{row.Player.Id}")?.Result == ContractRenewals.Signed && row.End > day.AddYears(2))
            && (!stoppedOnly || Open(row.Player))
            && (Stopped(row.Player.Id) || Settings.Current.RenewalDue(row.Player.Id, day, ContractRenewals.RetryDays(row.Player)))).ToList();
        if (due.Count == 0) return true;
        if (await ManagerReview.CurrentSession() is not string session) return false;
        foreach (var row in due)
        {
            if (_managerWriting) return false;
            _managerWriting = true;
            try { await RunRenewal(club, day, session, row.Player); }
            finally { _managerWriting = false; }
        }
        return true;
    }

    async Task<string> RunRenewal(string club, DateTime day, string session, SquadEval.Player player)
    {
        string result;
        bool Moved() => Ctx.SaveKey != club || Ctx.CurrentGameDay != day;
        bool cut = false;
        try
        {
            var status = await ManagerReview.CheckSession(club, day, session) != null ? null : await ContractRenewals.ReadRenewalState(player.Id);
            if (status == null && (cut = await ManagerReview.CheckSession(club, day, session) != null)) result = ContractRenewals.CutShortReason;
            else if (status == null) result = "ERROR 現契約と提示中の契約を照合できない。未送信。";
            else if (status.Offer > status.Current) result = status.Pending;
            else if (!status.CanOffer || status.Offer.HasValue) result = "ERROR FMで新規提示できない状態。未送信。";
            else if (!await ContractRenewals.CurrentTermsReady(player.Id) || Moved())
                result = (cut = Moved() || await ManagerReview.CheckSession(club, day, session) != null)
                    ? ContractRenewals.CutShortReason : ContractRenewals.TermsUnread;
            else
            {
                Settings.Current.MarkRenewalTried(player.Id, day);
                Settings.Save();
                var proposal = new ManagerReview.Proposal("延長", player.Id, player.Name, player.Contract);
                string answer = await ManagerReview.ExecuteCareer(club, day, session, proposal, Log.Add);
                result = NegotiationLog.RenewalResult(player.Name, answer);
                // an answer missing because the day moved on under the question is no fault either
                cut = answer is ManagerReview.DayMoved or ManagerReview.SaveMoved
                    || result == ContractRenewals.AnswerUnread && await ManagerReview.CheckSession(club, day, session) != null;
                if (cut) result = ContractRenewals.CutShortReason;
            }
        }
        catch (Exception error)
        {
            result = $"ERROR {error.GetType().Name} {error.Message}";
        }
        ContractRenewals.InvalidateStatus(player.Id);
        Log.Add($"延長 {player.Name}：{result}");
        NegotiationLog.Record(club, day, $"renewal:{player.Id}", player.Name, "契約延長",
            cut ? ContractRenewals.CutShort : result.StartsWith("ERROR ") ? "ERROR" : result.StartsWith("SD方針") ? "条件不適合" : result.Contains(ContractRenewals.Offered) ? ContractRenewals.Offered : result.Contains("延長契約を確定") ? ContractRenewals.Signed : "交渉結果", result);
        if (_activePage == _renewalStatusPage && Ctx.SaveKey == club) ShowRenewalStatus();
        return result;
    }

    async Task ExecuteSquadRenewal(SquadEval.Player player)
    {
        if (Game.ReadOnly || _managerWriting || _loadingSquad
            || _squadRenewalSnapshot is not { } snapshot || _squadView.Chosen != player) return;

        _managerWriting = true;
        _squadView.Invalidate();
        _squadActionStatus.Text = $"{player.Name}：延長の条件を確認中…";
        try
        {
            string result = await RunRenewal(snapshot.Club, snapshot.Day, snapshot.Session, player);
            _squadActionStatus.Text = $"{player.Name}：{result}";
        }
        catch (Exception error)
        {
            _squadActionStatus.Text = $"{player.Name}：ERROR {error.Message}";
            Log.Error($"延長 {player.Name}：", error);
        }
        finally
        {
            _managerWriting = false;
            _squadView.Invalidate();
        }
    }

    static string StanceLabel(string stance) => stance switch
    {
        SquadEval.StanceProtect => "売却不可（監督指定）",
        SquadEval.StanceSell => "積極売却（監督指定）",
        _ => "オファー次第（SDの判断）",
    };

    static string StanceText(SquadEval.Player player)
        => Settings.Current.SaleStance(player.Id) == null ? player.SellClass : $"{player.SellClass}（監督指定）";

    static DateTime? ContractEnd(SquadEval.Player player)
        => DateTime.TryParseExact(player.ContractEnd, "d/M/yyyy", System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.None, out var date) ? date : null;

    static string RemainingContract(SquadEval.Player player, DateTime? today)
    {
        if (ContractEnd(player) is not DateTime end) return "満了日不明";
        if (today is not DateTime day) return $"{end:yyyy/M/d}";
        int days = (end.Date - day.Date).Days;
        string remaining = days < 0 ? "満了" : days == 0 ? "本日満了" : days < 30 ? $"残{days}日"
            : $"残{days / 365.25:0.0}年";
        return $"{end:yyyy/M/d} · {remaining}";
    }

    void AddWorkspacePage(Panel page)
    {
        page.Dock = DockStyle.Fill;
        page.Visible = false;
        _workspaceContent.Controls.Add(page);
    }

    void ShowWorkspacePage(Panel page)
    {
        if (_activePage != null) _activePage.Visible = false;
        _activePage = page;
        page.Visible = true;
        bool own = page == _squadPage || page == _ownPages.Bids || page == _ownPages.Contracts || page == _ownPages.SeasonPlan;
        bool targets = page.Text == "獲得リスト";
        _squadButton.Active = own;
        _targetsButton.Active = targets;
        _renewalStatusButton.Active = page == _renewalStatusPage;
        _windowPlanButton.Active = page == _windowPlanPage;
        _negotiationLogButton.Active = page == _negotiationLogPage;
    }

    async Task LoadSquadView(bool reuse = false)
    {
        if (_loadingSquad) return;
        _loadingSquad = true;
        _squadRenewalSnapshot = null;
        try
        {
            var players = new List<SquadEval.Player>();
            if (await Game.Connected() && await Ctx.Load() && Ctx.SaveKey is string club && Ctx.CurrentGameDay is DateTime day)
            {
                var session = await ManagerReview.CurrentSession();
                players = reuse && SquadEval.Last.Count > 0 && SquadEval.LastClub == club && SquadEval.LastDay == day
                    ? SquadEval.Last : await SquadEval.Read();
                const string held = "FMの能力評価を再取得中。前回の正常な評価を表示";
                if (!SquadEval.AbilitiesReady && SquadEval.HasPreviousEvaluation)
                {
                    players = SquadEval.Last;
                    _squadActionStatus.Text = held;
                }
                else if (_squadActionStatus.Text == AppText.Out(held)) _squadActionStatus.Text = "";
                if (session != null && await Ctx.Load() && SquadEval.AbilitiesReady && Ctx.SaveKey == club && Ctx.CurrentGameDay == day
                    && await ManagerReview.CurrentSession() == session)
                    _squadRenewalSnapshot = (club, day, session);
            }
            _squadView.Fill(players.Count == 0 ? new[] { new Table.Entry(null, new[] { "FMのスカッドを取得できない" }) }
                : players.OrderBy(player => player.Rank).Select(player => new Table.Entry(player, new[]
                {
                    player.Name, player.Position, player.Role, Stances.First(row => row.Stance == Settings.Current.SaleStance(player.Id)).Label,
                    player.Id <= 0 ? "" : RenewalText(player), RemainingContract(player, _squadRenewalSnapshot?.Day), $"£{player.WageGbp:N0}",
                    SaleValuation.Value(player) is double value && value > 0 ? $"£{value:N0}" : "未確認",
                    player.Contract ?? "延長評価を確認中", StanceText(player), player.SituationText ?? "",
                })), tag => ((SquadEval.Player)tag).Id);
        }
        finally
        {
            _loadingSquad = false;
            _squadView.Invalidate();
        }
    }
}
