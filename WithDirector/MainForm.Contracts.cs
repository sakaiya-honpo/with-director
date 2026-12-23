namespace WithDirector;

internal sealed partial class MainForm
{
    readonly ListView _renewals = NewList(("選手", 170), ("満了日", 95), ("現在の週給", 120), ("契約方針", 460));
    readonly TextBox _renewalDraft = Mono();
    (string Club, DateTime Day, string Session)? _contractsSnapshot;

    Panel ContractsPage()
    {
        var page = new Panel { Text = "契約管理", BackColor = Bg, Padding = new Padding(8) };
        var buttons = Row();
        buttons.Controls.Add(Btn("対象を読む", async () =>
        {
            if (_managerWriting) return;
            _managerWriting = true;
            try { await LoadRenewalTargets(); }
            finally { _managerWriting = false; }
        }));
        buttons.Controls.Add(Btn("下書きを確認", async () =>
        {
            if (_managerWriting) return;
            if (_contractsSnapshot is not { } snapshot || _renewals.SelectedItems.Count != 1
                || _renewals.SelectedItems[0].Tag is not ContractRenewals.Row row)
            {
                _renewalDraft.Text = "下書きを確認する選手を選ぶ。";
                return;
            }

            if (await ManagerReview.CheckSession(snapshot.Club, snapshot.Day, snapshot.Session) is string blocked)
            {
                _renewalDraft.Text = blocked;
                return;
            }
            _renewalDraft.Lines = new[] { row.Player.Name, "" }.Concat(await ContractRenewals.Inspect(row.Player.Id)).ToArray();
        }));
        buttons.Controls.Add(Btn("SD に条件交渉を任せる", async () =>
        {
            if (_managerWriting) return;
            if (_contractsSnapshot is not { } snapshot || _renewals.SelectedItems.Count != 1
                || _renewals.SelectedItems[0].Tag is not ContractRenewals.Row { Renew: true } row)
            {
                _renewalDraft.Text = "SDが延長を勧める選手を選ぶ。";
                return;
            }

            _managerWriting = true;
            try
            {
                _renewalDraft.Text = row.Player.Name + Environment.NewLine;
                var result = await ManagerReview.ExecuteCareer(snapshot.Club, snapshot.Day, snapshot.Session,
                    ManagerReview.RenewalProposal(row), line => _renewalDraft.AppendText(line + Environment.NewLine));
                Log.Add($"契約交渉 {row.Player.Name}：{result}");
                if (_renewalDraft.Lines.All(line => line != result)) _renewalDraft.AppendText(result + Environment.NewLine);
            }
            finally { _managerWriting = false; }
        }));
        buttons.Controls.Add(Btn("代理人と一括協議", () => RunRenewals(negotiate: false)));
        buttons.Controls.Add(Btn("SD に一括延長交渉を任せる", () => RunRenewals(negotiate: true)));
        _renewalDraft.Dock = DockStyle.Bottom;
        _renewalDraft.Height = 245;
        page.Controls.Add(_renewals);
        page.Controls.Add(_renewalDraft);
        page.Controls.Add(buttons);
        return page;
    }

    async Task RunRenewals(bool negotiate)
    {
        if (_managerWriting) return;
        _managerWriting = true;
        try
        {
            var rows = await LoadRenewalTargets();
            if (rows.Count == 0 || _contractsSnapshot is not { } snapshot) return;
            _renewalDraft.Clear();
            await ContractRenewals.ConsultBatch(rows, line =>
            {
                _renewalDraft.AppendText(line + Environment.NewLine);
                if (negotiate) Log.Add("契約管理：" + line);
            }, negotiate, () => ManagerReview.CheckSession(snapshot.Club, snapshot.Day, snapshot.Session));
        }
        finally { _managerWriting = false; }
    }

    async Task<List<ContractRenewals.Row>> LoadRenewalTargets()
    {
        _contractsSnapshot = null;
        _renewals.Items.Clear();
        if (!await Ctx.Load() || Ctx.SaveKey is not string club || Ctx.CurrentGameDay is not DateTime day
            || await ManagerReview.CurrentSession() is not string session)
        {
            _renewalDraft.Text = "FMのセーブを確認できない。";
            return new();
        }
        var rows = ContractRenewals.Plan(YouthEval.WithContracts(await SquadEval.Read()));
        if (await ManagerReview.CheckSession(club, day, session) is string blocked)
        {
            _renewalDraft.Text = blocked;
            return new();
        }
        _contractsSnapshot = (club, day, session);
        ShowRenewals(rows);
        return rows;
    }

    void ShowRenewals(List<ContractRenewals.Row> rows)
    {
        _renewals.BeginUpdate();
        _renewals.Items.Clear();
        _renewalDraft.Clear();
        foreach (var row in rows)
        {
            var player = row.Player;
            _renewals.Items.Add(new ListViewItem(new[]
            {
                player.Name, row.End.ToString("yyyy/MM/dd"), $"£{player.WageGbp:N0}/週", player.Contract,
            }) { Tag = row, ForeColor = row.Renew ? Ok : Muted });
        }
        if (rows.Count == 0)
            _renewals.Items.Add(new ListViewItem(new[] { "契約方針を取得できなかった", "", "", "" }) { ForeColor = Muted });
        else
            _renewalDraft.Text = $"延長候補 {rows.Count(row => row.Renew)}人";
        _renewals.EndUpdate();
    }
}
