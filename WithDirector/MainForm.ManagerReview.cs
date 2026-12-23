namespace WithDirector;

internal sealed partial class MainForm
{
    readonly ListView _managerProposals = NewList(("種別", 70), ("選手", 185), ("SDの理由", 780));
    readonly Label _managerMessage = Lbl("");
    (string Club, DateTime Day, string Session)? _managerSnapshot;
    List<ManagerReview.Proposal> _managerRows = new();
    bool _managerComplete;
    bool _managerWriting;
    bool _managerLoading;

    Panel ManagerReviewPage()
    {
        var page = Page("SDの提案", _managerProposals);
        _managerProposals.MultiSelect = false;
        var tools = Row();
        tools.Controls.Add(Btn("提案を読む", LoadManagerProposals));
        tools.Controls.Add(Btn("希望額つきで掲載", () => ExecuteSale(offer: false)));
        tools.Controls.Add(Btn("TransferRoomへ売り込み", () => ExecuteSale(offer: true)));
        tools.Controls.Add(Btn("延長を実行", ExecuteCareer));
        tools.Controls.Add(_managerMessage);
        page.Controls.Add(tools);
        return page;
    }

    async Task<bool> LoadManagerProposals()
    {
        if (_managerLoading) return false;
        _managerLoading = true;
        try
        {
            if (!await Ctx.Load() || Ctx.SaveKey == null || Ctx.CurrentGameDay is not DateTime day)
            {
                _managerMessage.Text = "FMのクラブ情報を取得できない。";
                return false;
            }
            var club = Ctx.SaveKey;
            var session = await ManagerReview.CurrentSession();
            if (session == null) { _managerMessage.Text = "FMのセーブを確認できない。"; return false; }
            if (_managerSnapshot == (club, day, session) && _managerComplete)
            {
                ShowManagerRows();
                return true;
            }

            _managerSnapshot = null;
            _managerComplete = false;
            _managerProposals.Items.Clear();
            _managerMessage.Text = "売却・延長の提案を取得中…";
            var squad = SquadEval.Last;
            if (squad.Count == 0 || SquadEval.LastClub != club || SquadEval.LastDay != day)
                squad = await SquadEval.Read();
            if (Ctx.SaveKey != club || Ctx.CurrentGameDay != day || await ManagerReview.CurrentSession() != session)
            {
                _managerMessage.Text = "クラブか日付が変わった。提案を読み直す。";
                return false;
            }
            _managerRows = ManagerReview.SquadProposals(squad);
            _managerSnapshot = (club, day, session);
            _managerComplete = true;
            ShowManagerRows();
            return true;
        }
        catch (Exception error)
        {
            _managerMessage.Text = "提案の取得に失敗。詳細はログ。";
            Log.Error("SDの提案：", error);
            return false;
        }
        finally { _managerLoading = false; }
    }

    void ShowManagerRows()
    {
        _managerProposals.BeginUpdate();
        try
        {
            _managerProposals.Items.Clear();
            foreach (var proposal in _managerRows.DistinctBy(p => (p.Kind, p.PlayerId)).OrderBy(p => p.Kind).ThenBy(p => p.Name))
                _managerProposals.Items.Add(new ListViewItem(new[]
                {
                    proposal.Kind, proposal.Name, proposal.Reason,
                }) { Tag = proposal });
            _managerMessage.Text = $"提案 {_managerProposals.Items.Count}件";
        }
        finally { _managerProposals.EndUpdate(); }
    }

    async Task ExecuteSale(bool offer)
    {
        if (_managerSnapshot is not { } snapshot || _managerProposals.SelectedItems.Count != 1
            || _managerProposals.SelectedItems[0].Tag is not ManagerReview.Proposal { Kind: "売却" } proposal)
        {
            _managerMessage.Text = "売却提案を選ぶ。";
            return;
        }
        if (_managerWriting) return;
        _managerWriting = true;
        try
        {
            _managerMessage.Text = $"{proposal.Name}の売却操作を確認中…";
            var result = await ManagerReview.ExecuteSale(snapshot.Club, snapshot.Day, snapshot.Session, proposal, offer);
            _managerMessage.Text = result;
            Log.Add($"売却 {proposal.Name}：{result}");
        }
        finally { _managerWriting = false; }
    }

    async Task ExecuteCareer()
    {
        if (_managerSnapshot is not { } snapshot || _managerProposals.SelectedItems.Count != 1
            || _managerProposals.SelectedItems[0].Tag is not ManagerReview.Proposal { Kind: "延長" } proposal)
        {
            _managerMessage.Text = "延長提案を選ぶ。";
            return;
        }
        if (_managerWriting) return;
        _managerWriting = true;
        try
        {
            _managerMessage.Text = $"{proposal.Name}の{proposal.Kind}を確認中…";
            _managerMessage.Text = await ManagerReview.ExecuteCareer(snapshot.Club, snapshot.Day, snapshot.Session,
                proposal, line => Log.Add(line));
            _managerComplete = false;
            Log.Add($"SDの提案 {proposal.Name}：{_managerMessage.Text}");
        }
        catch (Exception error)
        {
            _managerMessage.Text = "実行結果を確認できない。詳細はログ。";
            Log.Error($"SDの提案 {proposal.Name}：", error);
        }
        finally { _managerWriting = false; }
    }

}
