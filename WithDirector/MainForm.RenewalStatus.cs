using System.Globalization;

namespace WithDirector;

// 「契約延長」: where each own player's renewal stands, on one page.
// Read only: the permission stays on the 自チーム screen. Shows the players the SD would extend, the
// ones the manager permitted, the ones whose agent said no, and the contracts ending within two years.
internal sealed partial class MainForm
{
    readonly Table _renewalStatus = new Table(1, ("選手名", 176), ("位置", 112), ("役割", 112), ("契約満了", 152), ("週給", 96),
        ("監督の許可", 96), ("本人の意思", 196), ("状況", 200), ("直近の交渉", 420), ("次の交渉", 130), ("SDの延長判断", 320)).AlignRight(4);
    readonly Label _renewalStatusNote = Lbl("");
    Panel _renewalStatusPage;
    NavButton _renewalStatusButton;

    Panel RenewalStatusPage()
    {
        var page = Page("契約延長", _renewalStatus);
        var details = Reading("選んだ選手の延長の状況");
        _renewalStatus.ChosenChanged += () => details.Text = _renewalStatus.ChosenRow is { } chosen
            ? string.Join("\n", new[] { (0, ""), (7, "状況　"), (8, "直近　"), (10, "SD　") }
                .Select(part => (Head: part.Item2, Text: chosen.Cells[part.Item1].Value as string))
                .Where(line => !string.IsNullOrEmpty(line.Text)).Select(line => line.Head + line.Text))
            : "選手を選ぶと、交渉の全文をここに出す。";
        page.Controls.Add(Pane(details, 130));
        page.Controls.Add(Toolbar(_renewalStatusNote, 44, Btn("読み直す", async () =>
        {
            if (_readingRenewals) return;
            _readingRenewals = true;
            _renewalStatusNote.Text = "FMの現契約・正式提示を照合中";
            try
            {
                var scope = Ctx.Scope;
                if (scope.Save == null || !await Ctx.MatchesLiveTeam() || scope != Ctx.Scope)
                { _renewalStatusNote.Text = "ERROR FMの接続先を確認できない。前回の表示を維持"; return; }
                await ContractRenewals.RefreshRenewalOffers(displayOnly: true);
                if (scope == Ctx.Scope) ShowRenewalStatus();
                else _renewalStatusNote.Text = "ERROR FMのクラブ・日付が変化。再読取が必要";
            }
            catch (Exception ex) { _renewalStatusNote.Text = "ERROR " + ex.Message; }
            finally { _readingRenewals = false; }
        })));
        return page;
    }

    bool _readingRenewals;
    void ShowRenewalStatus()
    {
        var day = Ctx.CurrentGameDay;
        var club = Ctx.SaveKey;
        var horizon = day?.AddYears(2);
        var players = SquadEval.Last.Where(player => player.Id > 0).ToList();
        int errors = 0;
        var shown = new List<(SquadEval.Player Player, DateTime? End, int Order)>();
        foreach (var player in players)
        {
            DateTime? end = ContractRenewals.RenewalEnd(player);
            bool permitted = Settings.Current.RenewalPermitted(player.Id);
            bool sdRenews = player.Contract?.StartsWith("延長する", StringComparison.Ordinal) == true
                || player.Contract?.StartsWith("短期で延長", StringComparison.Ordinal) == true;
            bool refused = Settings.Current.RenewalRefused(player.Id) != null;
            var last = club == null ? null : NegotiationLog.Find(club, $"renewal:{player.Id}");
            var state = ContractRenewals.Status(player.Id, last, permitted, refused);
            bool failed = state.StartsWith("ERROR");
            if (failed) errors++;
            bool soon = end is DateTime date && horizon is DateTime limit && date <= limit;
            if (!(permitted || sdRenews || refused || failed || state == ContractRenewals.Offered || soon)) continue;
            int order = failed ? 0 : permitted ? 1 : sdRenews ? 2 : 3;
            shown.Add((player, end, order));
        }

        var rows = new List<Table.Entry>();
        foreach (var (player, end, _) in shown.OrderBy(item => item.Order).ThenBy(item => item.End ?? DateTime.MaxValue))
        {
            bool permitted = Settings.Current.RenewalPermitted(player.Id);
            string refusedOn = Settings.Current.RenewalRefused(player.Id);
            var last = club == null ? null : NegotiationLog.Find(club, $"renewal:{player.Id}");
            string will = refusedOn != null && DateTime.TryParse(refusedOn, out var on) ? $"延長しない（{on:yyyy/M/d}）"
                : player.WantsNewContract ? "新契約を希望" : "";
            string state = ContractRenewals.Status(player.Id, last, permitted, refusedOn != null);
            bool failed = state.StartsWith("ERROR");
            bool tracked = state is ContractRenewals.Offered or ContractRenewals.Signed;
            string lastText = last == null ? "" : failed || tracked ? $"{last.Day:yyyy/M/d} {last.Reason}" : $"{last.Day:yyyy/M/d} {last.Result}：{last.Reason}";
            var observed = ContractRenewals.Observed(player.Id);
            if (observed?.Offer > observed?.Current) lastText = observed.Pending;
            else if (state == ContractRenewals.Signed && observed != null) lastText = $"FM現契約の満了日 {observed.Current:yyyy/M/d}";
            string next = Game.ReadOnly || tracked || !permitted || day is not DateTime today ? ""
                : NextRenewalDay(player, today) is DateTime nextDay ? (nextDay <= today ? ContractRenewals.PromptReview(player, today) ? "次回の確認時" : "次の週次" : $"{nextDay:yyyy/M/d}以降") : "";
            var tints = new List<(int, System.Drawing.Color)>();
            if (permitted) tints.Add((5, Ok));
            if (refusedOn != null) tints.Add((6, Ng));
            if (failed) tints.Add((7, Ng));
            else if (tracked) tints.Add((7, Ok));
            rows.Add(new(player, new[]
            {
                player.Name, player.Position ?? "", player.Role ?? "", observed == null || observed.Current == end ? RemainingContract(player, day) : observed.Current.ToString("yyyy/M/d"),
                $"£{player.WageGbp:N0}", permitted ? "許可中" : "", will, state, lastText, next, player.Contract ?? "",
            }, tints.ToArray()));
        }
        if (rows.Count == 0)
            rows.Add(new(null, new[] { players.Count == 0 ? "スカッド評価がまだない" : "対象の選手がいない" }));
        _renewalStatus.Fill(rows, tag => ((SquadEval.Player)tag).Id);
        _renewalStatusNote.Text = $"許可中 {shown.Count(item => Settings.Current.RenewalPermitted(item.Player.Id))}人"
            + $"・本人拒否 {shown.Count(item => Settings.Current.RenewalRefused(item.Player.Id) != null)}人"
            + $"・ERROR {errors}人"
            + (Game.ReadOnly ? "。読み取り専用" : "。通常は3か月ごと。本人希望・満了間近は再交渉期限ごとに確認。許可は自チームで切り替える");
    }

    // the next contract round; one nobody has talked to yet is taken up at the next weekly round
    static DateTime? NextRenewalDay(SquadEval.Player player, DateTime today)
    {
        if (Settings.Current.LastRenewalTried(player.Id) is not DateTime tried || tried > today) return today;
        return ContractRenewals.PromptReview(player, today) ? tried.AddDays(ContractRenewals.RetryDays(player))
            : Settings.Current.NextContractRound(today) ?? today;
    }
}
