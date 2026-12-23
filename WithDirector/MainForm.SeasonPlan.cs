namespace WithDirector;

internal sealed partial class MainForm
{
    readonly ListView _seasonPlanRows = NewList(("ポジション", 155), ("SD方針", 150), ("選手", 170), ("理由", 540));
    readonly ComboBox _seasonPlanSeason = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 100 };
    readonly Label _seasonPlanStatus = Lbl("");
    Dictionary<string, SquadEval.SeasonPlan> _seasonPlans = new();
    bool _loadingSeasonPlan;

    Panel SeasonPlanPage()
    {
        var page = Page("編成計画", _seasonPlanRows);
        var controls = Row();
        _seasonPlanSeason.Items.AddRange(Planner.SeasonNames);
        _seasonPlanSeason.SelectedIndex = 0;
        _seasonPlanSeason.SelectedIndexChanged += (_, _) => ShowSeasonPlan();
        controls.Controls.AddRange(new Control[] { _seasonPlanSeason, Btn("FMから更新", LoadSeasonPlan), _seasonPlanStatus });

        var reason = Mono();
        reason.Dock = DockStyle.Bottom;
        reason.Height = 90;
        reason.WordWrap = true;
        _seasonPlanRows.MultiSelect = false;
        _seasonPlanRows.SelectedIndexChanged += (_, _) =>
            reason.Text = _seasonPlanRows.SelectedItems.Count == 1 && _seasonPlanRows.SelectedItems[0].Tag is SquadEval.SeasonAction action
                ? action.理由 : "";
        page.Controls.Add(reason);
        page.Controls.Add(controls);
        return page;
    }

    async Task LoadSeasonPlan()
    {
        if (_loadingSeasonPlan) return;
        _loadingSeasonPlan = true;
        _seasonPlans.Clear();
        _seasonPlanRows.Items.Clear();
        _seasonPlanStatus.Text = "FMのプランナーと貸出実績を取得中…";
        try
        {
            if (!await Ctx.Load() || Ctx.SaveKey is not string club || Ctx.CurrentGameDay is not DateTime day
                || await ManagerReview.CurrentSession() is not string session)
            {
                _seasonPlanStatus.Text = "FMのセーブを確認できない。";
                return;
            }
            var squad = await SquadEval.Read();
            if (squad.Count == 0)
            {
                _seasonPlanStatus.Text = "FMのスカッドを取得できない。";
                return;
            }
            var needs = SquadEval.ReadNeeds();
            var loans = await LoanReview.Refresh(publish: false);
            if (!await Ctx.Load() || Ctx.SaveKey != club || Ctx.CurrentGameDay != day
                || await ManagerReview.CurrentSession() != session)
            {
                _seasonPlanStatus.Text = "クラブ、日付かセーブが変わった。再読み込みが必要。";
                return;
            }
            _seasonPlans = SquadEval.BuildSeasonPlan(squad, needs, day, loans);
            ShowSeasonPlan();
        }
        catch (Exception error)
        {
            _seasonPlanStatus.Text = "編成計画の取得に失敗。詳細はログ。";
            Log.Error("編成計画：", error);
        }
        finally { _loadingSeasonPlan = false; }
    }

    void ShowSeasonPlan()
    {
        _seasonPlanRows.BeginUpdate();
        try
        {
            _seasonPlanRows.Items.Clear();
            if (_seasonPlanSeason.SelectedItem is not string season || !_seasonPlans.TryGetValue(season, out var plan))
            {
                _seasonPlanStatus.Text = "プランナーを取得できない。";
                return;
            }
            _seasonPlanStatus.Text = $"計画 {plan.プランナー掲載人数}人 ／ 補強 {plan.補強が必要な枠.Count}枠";
            foreach (var action in plan.SDの編成提案)
                _seasonPlanRows.Items.Add(new ListViewItem(new[] { action.ポジション, action.方針, action.選手 ?? "", action.理由 })
                {
                    Tag = action,
                    ForeColor = action.方針 == "昇格・復帰候補" ? Ok : TextC,
                });
        }
        finally { _seasonPlanRows.EndUpdate(); }
    }
}
