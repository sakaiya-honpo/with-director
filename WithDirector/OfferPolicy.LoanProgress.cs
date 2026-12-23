using System.Text.RegularExpressions;

namespace WithDirector;

internal static partial class OfferPolicy
{
    sealed record RequiredTransferTask(long NoticeId, long PlayerId, bool Grouped);

    static async Task<List<RequiredTransferTask>> RequiredTransferTasks()
    {
        var (response, _) = await Game.Rpc(new
        {
            op = "read", timeout = 3,
            paths = new[] { "game.ImmediateUserRequiredTask", "game.FutureUserRequiredTask" },
        });
        var required = new List<RequiredTransferTask>();
        if (response.FirstOrDefault() is not Dictionary<string, object> tasks) return required;
        foreach (var value in tasks.Values.OfType<Dictionary<string, object>>())
        {
            bool grouped = value.GetValueOrDefault("ktjw") is 25d && value.GetValueOrDefault("7uRG") is 23d;
            bool single = value.GetValueOrDefault("ktjw") is 19d && value.GetValueOrDefault("7uRG") is 40d;
            if (value.GetValueOrDefault("5yYr") as string != "移籍オファーを確認" || !(grouped || single)
                || value.GetValueOrDefault("SUAq") is not List<object> refs
                || value.GetValueOrDefault("110 ") is not string reference)
                continue;
            var id = Regex.Match(reference, @"^NewsItemReference\[.*\b1970170212:(\d+)\]$");
            var players = refs.OfType<Dictionary<string, object>>()
                .Where(row => row.GetValueOrDefault("kEd5") is 0d && row.GetValueOrDefault("0JJ4") is string actor
                    && actor.StartsWith("PersonReference[", StringComparison.Ordinal))
                .Select(row => Planner.Id(row.GetValueOrDefault("0JJ4") as string)).Distinct().ToList();
            if (players.Count == 1 && players[0] > 0 && long.TryParse(id.Groups[1].Value, out long noticeId))
                required.Add(new(noticeId, players[0], grouped));
        }
        return required.Distinct().ToList();
    }

    static bool ShouldDeclineBlockingLoan(Decision row, IEnumerable<Decision> rivals)
    {
        if (rivals.Any(other => other.LoanOffer != row.LoanOffer && other.Verdict == "条件承諾済み"))
            return row.Verdict is "他の貸出先と契約手続き中" or "SD保留（他クラブと契約手続き中）" or "SDが条件確認";
        return row.PurchaseLoan && row.LoanTerms is { } terms && terms.Playing >= MinimumLoanWage && terms.Unplayed >= MinimumLoanWage
            && !string.IsNullOrWhiteSpace(row.PurchaseTerms?.Clauses) && !CanAutoAcceptPurchase(row);
    }

    internal static async Task CheckBlockingLoanAtDayChange()
    {
        if (Game.ReadOnly || !Settings.Current.autoReject || Settings.Current.finalDecision == "delegate") return;
        // FM can require several answers at once (one per player): handle each on its own.
        foreach (var task in await RequiredTransferTasks())
        {
            var inbox = await Inbox.Recent();
            if (!inbox.Any(item => item.Id == task.NoticeId && item.CanRespond && !item.Responded)) continue;
            var rows = await ReadTransferActivity(onlyPlayerId: task.PlayerId);
            // An accepted rival is an FM state. Purchase floors still use the refreshed squad assessment.
            if (!rows.Any(row => row.Verdict == "条件承諾済み")) continue;
            if (await ResolveBlockingTask(rows, inbox, task))
            {
                Inbox.MarkDirty();
                foreach (var decision in rows.Where(row => row.Verdict == "SDが進行必須の貸出を見送り"))
                    Log.Add($"移籍：{decision.Player}：{decision.Verdict}（{decision.Reason}）");
            }
        }
    }

    static async Task<bool> ResolveBlockingLoan(List<Decision> rows, List<Inbox.Item> inbox)
    {
        bool any = false;
        foreach (var task in await RequiredTransferTasks())
            any |= await ResolveBlockingTask(rows, inbox, task);
        return any;
    }

    static async Task<bool> ResolveBlockingTask(List<Decision> rows, List<Inbox.Item> inbox, RequiredTransferTask task)
    {
        var notices = inbox.Where(item => item.Id == task.NoticeId && item.CanRespond && !item.Responded).ToList();
        if (notices.Count != 1) return false;
        var notice = notices[0];
        if (task.Grouped) return await ResolveBlockingLoanGroup(rows, task, notice);
        if (!notice.Buttons.Contains("拒否") || notice.OfferClubRef <= 0
            || !IsIncomingLoanNotice(notice, task.PlayerId, notice.OfferClubRef)) return false;
        var rivals = rows.Where(row => row.LoanPlayerId == notice.OfferPlayerRef).ToList();
        var matches = rivals.Where(row => Planner.Id(row.LoanClub) == notice.OfferClubRef && row.LoanSession != null).ToList();
        if (matches.Count != 1 || !ShouldDeclineBlockingLoan(matches[0], rivals)) return false;
        var selected = matches[0];

        await LoanActionGate.WaitAsync();
        try
        {
            if (Game.ReadOnly || !Settings.Current.autoReject || Settings.Current.finalDecision == "delegate") return false;
            var fresh = await ReadTransferActivity(onlyPlayerId: notice.OfferPlayerRef);
            var live = FindPendingLoan(fresh, selected);
            if (live == null || live.LoanSession == null || live.LoanTerms != selected.LoanTerms || live.PurchaseTerms != selected.PurchaseTerms
                || live.PurchaseFloor != selected.PurchaseFloor) return false;
            if (!ShouldDeclineBlockingLoan(live, fresh) || await ReadLoanPhase(live) != LoanPhase.Pending
                || !(await RequiredTransferTasks()).Contains(task)) return false;
            bool Eligible(Inbox.Item item) => IsIncomingLoanNotice(item, notice.OfferPlayerRef, notice.OfferClubRef)
                && item.Buttons.Count(label => label == "拒否") == 1;
            bool sent = await Inbox.Respond(notice.Id, "拒否", Eligible) == "対応済";
            if (!await ConfirmLoanReply(live, LoanPhase.Declined, declineSent: sent))
            {
                selected.Reason += "。FM移籍活動で見送りの結果を照合待ち";
                return false;
            }
            selected.Verdict = "SDが進行必須の貸出を見送り";
            selected.Reason += fresh.Any(row => row.Verdict == "条件承諾済み")
                ? "。すでに他クラブが契約手続き中のため、FMの要対応オファーを拒否"
                : "。保証買取額がSDの売却条件を満たす根拠がなく、FMの要対応オファーを拒否";
            return true;
        }
        finally { LoanActionGate.Release(); }
    }

    static async Task<bool> ResolveBlockingLoanGroup(List<Decision> rows, RequiredTransferTask task, Inbox.Item notice)
    {
        if (notice.Card != 25 || notice.Kind != 23 || !notice.Buttons.Contains("残りすべての移籍オファーを拒否"))
            return false;
        var group = rows.Where(row => row.LoanPlayerId == task.PlayerId).ToList();
        if (!group.Any(row => row.Verdict == "条件承諾済み")) return false;

        await LoanActionGate.WaitAsync();
        try
        {
            if (Game.ReadOnly || !Settings.Current.autoReject || Settings.Current.finalDecision == "delegate") return false;
            var fresh = await ReadTransferActivity(onlyPlayerId: task.PlayerId);
            if (!fresh.Any(row => row.Verdict == "条件承諾済み") || !(await RequiredTransferTasks()).Contains(task)) return false;
            foreach (var row in fresh.Where(row => row.LoanSession != null && row.LoanTerms != null && !string.IsNullOrEmpty(row.LoanClubName)
                && notice.Body?.Contains(row.LoanClubName, StringComparison.Ordinal) == true))
            {
                var target = FindPendingLoan(group, row);
                if (target == null || FindPendingLoan(fresh, row) == null || !ShouldDeclineBlockingLoan(row, fresh)
                    || target.LoanTerms != row.LoanTerms || target.PurchaseTerms != row.PurchaseTerms) continue;
                var (buttons, _) = await Transfers.SessionButtons(row.LoanSession);
                int decline = buttons.IndexOf("拒否");
                if (decline < 0 || decline != buttons.LastIndexOf("拒否") || !buttons.Contains("承諾")
                    || buttons.Contains(OfferCounter) || buttons.Contains("移籍を延期") || buttons.Contains("キャンセル"))
                    continue;
                if (await ReadLoanPhase(row) != LoanPhase.Pending || !(await RequiredTransferTasks()).Contains(task))
                    continue;
                bool sent = await Transfers.Press(row.LoanSession, decline);
                if (!await ConfirmLoanReply(row, LoanPhase.Declined, declineSent: sent))
                {
                    target.Reason += "。FM移籍活動で見送りの結果を照合待ち";
                    return false;
                }
                target.Verdict = "SDが進行必須の貸出を見送り";
                target.Reason += "。他クラブが契約手続き中。FMの要対応通知から個別のオファーを拒否";
                return true;
            }
            return false;
        }
        finally { LoanActionGate.Release(); }
    }
}
