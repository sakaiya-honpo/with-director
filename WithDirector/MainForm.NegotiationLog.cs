namespace WithDirector;

internal sealed partial class MainForm
{
    readonly Table _negotiationLog = new(2, ("日付", 104), ("選手名", 176), ("種類", 150), ("結果", 190), ("理由", 420));
    readonly RichTextBox _negotiationReason = Reading("選んだ記録の理由");
    Panel _negotiationLogPage;
    NavButton _negotiationLogButton;
    string _negotiationLogClub;
    // what FM is waiting on the manager for, above the log; hidden while there is nothing
    readonly Table _waiting = new(1, ("監督の対応待ち（FMが返事を待っている）", 340), ("理由", 420));
    readonly Panel _waitingPanel = new() { Dock = DockStyle.Top, Height = 158, Visible = false, Padding = new Padding(0, 0, 0, 12) };

    Panel NegotiationLogPage()
    {
        var page = Page("ログ", _negotiationLog);
        page.Controls.Add(Pane(_negotiationReason, 130));
        _waitingPanel.Controls.Add(_waiting);
        page.Controls.Add(_waitingPanel);
        var row = Row();
        row.Dock = DockStyle.Bottom;
        row.Controls.Add(Btn("エラー報告を作る", () =>
        {
            string path = ErrorLog.MakeReport();
            System.Diagnostics.Process.Start("explorer.exe", $"/select,\"{path}\"");
            _negotiationReason.Text = "エラー報告を作った。不具合を知らせる時に、開いたフォルダーの error-report.txt を添付する。自動では送らない。";
            return Task.CompletedTask;
        }));
        page.Controls.Add(row);
        _negotiationLog.BringToFront(); // the filled list takes what the docked panels leave
        _waiting.ChosenChanged += () =>
        {
            if (_waiting.Chosen is ManagerQueue.Waiting row) _negotiationReason.Text = row.Title + "\n" + row.Why;
        };
        _negotiationLog.ChosenChanged += () => _negotiationReason.Text = _negotiationLog.Chosen is NegotiationLog.Entry entry
            ? $"{entry.Player}　{entry.Kind}　{entry.Result}\n{entry.Reason}" : "行を選ぶと、理由の全文をここに出す。";
        return page;
    }

    void ReloadNegotiationLog()
    {
        _negotiationLogClub = Ctx.SaveKey;
        try
        {
            _negotiationLog.Fill(NegotiationLog.Recent(_negotiationLogClub).Select(NegotiationLogRow), tag => tag);
            if (_negotiationLog.Rows.Count == 0) _negotiationReason.Text = "交渉の記録はまだない。";
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            _negotiationReason.Text = "交渉ログを読めない。" + error.Message;
        }
    }

    static Table.Entry NegotiationLogRow(NegotiationLog.Entry entry)
    {
        var cells = new[] { entry.Day?.ToString("yyyy/M/d") ?? "", entry.Player, entry.Kind, entry.Result, entry.Reason };
        return entry.Result == "ERROR" ? new(entry, cells, (3, Ng)) : new(entry, cells);
    }

    void OnManagerQueue(List<ManagerQueue.Waiting> rows, int added)
        => BeginInvokeSafe(() =>
        {
            _waiting.Fill(rows.Select(row => new Table.Entry(row, new[] { row.Title, row.Why })), tag => tag);
            _waitingPanel.Visible = rows.Count > 0;
            _negotiationLogButton.Text = rows.Count > 0 ? $"ログ（待ち{rows.Count}）" : "ログ";
            // a notice by the tray only: nothing is brought to the front
            if (added > 0) _tray.ShowBalloonTip(5000, AppText.Out("with Director：監督の対応待ち"), AppText.Out(rows[0].Title), ToolTipIcon.Info);
        });

    void OnNegotiationLogged(NegotiationLog.Entry entry)
    {
        BeginInvokeSafe(() =>
        {
            if (_activePage != _negotiationLogPage || entry.Club != _negotiationLogClub) return;
            if (_negotiationLog.Rows.Cast<DataGridViewRow>().Any(row => ReferenceEquals(row.Tag, entry))) return;
            _negotiationLog.InsertFirst(NegotiationLogRow(entry), 500);
        });
    }
}
