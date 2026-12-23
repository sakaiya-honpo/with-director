namespace WithDirector;

// 移籍計画: the window plan as the SD keeps it, with the contract, injury and signing decisions beside it.
internal sealed partial class MainForm
{
    readonly Table _windowPlanRows = new(2, ("区分", 104), ("対象", 200), ("方針", 260), ("理由", 420));
    readonly Label _windowPlanStatus = Lbl("");
    Panel _windowPlanPage;
    NavButton _windowPlanButton;
    bool _drawingPlan;
    readonly ComboBox _plannerTactic = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 192, DropDownWidth = 390 };
    sealed record TacticChoice(int Index, string Name)
    {
        public override string ToString() => Name;
    }

    Panel WindowPlanPage()
    {
        var page = Page("移籍計画", _windowPlanRows);
        var controls = Toolbar(_windowPlanStatus, 44,
            Lbl("基準戦術"), _plannerTactic, Btn("作り直す", async () =>
            {
                if (_drawingPlan) return;
                _drawingPlan = true;
                var save = Ctx.SaveKey;
                int requested = (_plannerTactic.SelectedItem as TacticChoice)?.Index ?? Planner.Preferred;
                _plannerTactic.Enabled = false;
                bool held = false;
                string note = null;
                try
                {
                    // after the day's work under way; the next day is not asked for until the plan is drawn
                    if (_busy) _windowPlanStatus.Text = "日次処理が終わりしだい作り直す…";
                    while (_busy && !IsDisposed) await Task.Delay(200);
                    if (IsDisposed) return;
                    _busy = held = true;
                    _windowPlanStatus.Text = "プランナーを読み直して計画を作成中…";
                    if (await Ctx.Load() && save == Ctx.SaveKey)
                    {
                        if (!await SquadEval.RereadPlanner(requested))
                        {
                            note = "プランナーを読み直せないため前の計画を維持";
                            Log.Add($"移籍期間の計画：{note}");
                            return;
                        }
                        await InjuryCover.Daily();
                        await WindowPlan.Refresh(act: false, redraw: true);
                    }
                }
                catch (Exception error) { Log.Error("移籍期間の計画：", error); }
                finally
                {
                    if (held) _busy = false;
                    _drawingPlan = false;
                    if (!IsDisposed)
                    {
                        _plannerTactic.Enabled = true;
                        ShowWindowPlan();
                        if (note != null) _windowPlanStatus.Text += $"。{note}";
                    }
                }
            }));
        var reason = Reading("選んだ計画の理由");
        _windowPlanRows.ChosenChanged += () => reason.Text = _windowPlanRows.Chosen is WindowPlan.Row row
            ? $"{row.Area}　{row.Item}　{row.Course}\n{row.Reason}" : "行を選ぶと、理由の全文をここに出す。";
        page.Controls.Add(Pane(reason, 130));
        page.Controls.Add(controls);
        return page;
    }

    void ShowWindowPlan()
    {
        if (!_drawingPlan)
        {
            _plannerTactic.Items.Clear();
            foreach (var (index, name) in Planner.Tactics)
            {
                var choice = new TacticChoice(index, name);
                _plannerTactic.Items.Add(choice);
                if (index == Planner.Primary) _plannerTactic.SelectedItem = choice;
            }
        }
        var plan = WindowPlan.Current;
        _windowPlanRows.Fill((plan?.Rows ?? new()).Select(row => new Table.Entry(row, new[] { row.Area, row.Item, row.Course, row.Reason })),
            tag => (((WindowPlan.Row)tag).Area, ((WindowPlan.Row)tag).Item));
        _windowPlanStatus.Text = plan == null ? "この移籍期間の計画はまだない。週次の処理で作る。"
            : $"{plan.Made:yyyy/M/d}時点の計画（移籍期間 {plan.Start:yyyy/M/d}〜{plan.End:yyyy/M/d}）";
        if (Planner.Tactics.Count > 0)
            _windowPlanStatus.Text = $"補強判定 全{Planner.Tactics.Count}戦術（{Planner.ReadAt:HH:mm:ss}）　" + _windowPlanStatus.Text;
    }
}
