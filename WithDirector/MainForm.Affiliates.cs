namespace WithDirector;

internal sealed partial class MainForm
{
    async Task MoveSelectedToAffiliate(bool loan)
    {
        if (Game.ReadOnly || _managerWriting || _loadingSquad) return;
        string operation = loan ? "貸出打診" : "移動";
        if (_squadView.Chosen is not SquadEval.Player player)
        {
            _squadActionStatus.Text = $"{operation}する選手をスカッドから選ぶ";
            return;
        }
        _managerWriting = true;
        try
        {
            if (!await Ctx.Load() || _squadRenewalSnapshot is not { } roster
                || roster.Club != Ctx.SaveKey || roster.Day != Ctx.CurrentGameDay || roster.Session != await ManagerReview.CurrentSession())
            {
                _squadActionStatus.Text = "スカッドのセーブ・日付が変わった。自チームを開き直す";
                return;
            }
            var scope = Ctx.Scope;
            var clubs = (await OfferPolicy.AffiliateDestinations()).Where(club => loan ? club.Loan : club.DirectMove).ToList();
            if (clubs.Count == 0) { _squadActionStatus.Text = $"FMで{operation}が可能な提携先を確認できない"; return; }
            using var dialog = new Form
            {
                Text = $"{player.Name}の提携先", StartPosition = FormStartPosition.CenterParent,
                FormBorderStyle = FormBorderStyle.FixedDialog, MaximizeBox = false, MinimizeBox = false,
                ClientSize = new Size(350, 105),
            };
            using var choices = new ComboBox
            {
                Dock = DockStyle.Top, DropDownStyle = ComboBoxStyle.DropDownList, DataSource = clubs, DisplayMember = "Name",
            };
            using var send = new Button { Dock = DockStyle.Bottom, Text = $"{operation}を送る", DialogResult = DialogResult.OK };
            dialog.Controls.Add(choices);
            dialog.Controls.Add(send);
            Theme.Skin(dialog);
            if (dialog.ShowDialog(this) != DialogResult.OK || choices.SelectedItem is not OfferPolicy.AffiliateDestination club) return;
            _squadActionStatus.Text = $"{player.Name}：{await OfferPolicy.MoveToAffiliate(player.Id, club, loan, scope)}";
            Log.Add(_squadActionStatus.Text);
        }
        catch (Exception error) { _squadActionStatus.Text = $"提携先への{operation}を確認できない"; Log.Error($"提携先への{operation}：", error); }
        finally { _managerWriting = false; }
    }
}
