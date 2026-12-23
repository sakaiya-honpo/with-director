namespace WithDirector;

// After the clubs agree, the selling club may ask to keep the player on loan until the season ends (card 421), and FM
// stops until it is answered. Only a signing for development goes back; everyone else was signed to play here.
internal static partial class Negotiation
{
    internal const string RefuseLoanBack = "ローンバックを拒否", AcceptLoanBack = "ローンバックを承諾";
    static readonly HashSet<(string Save, long Id)> UnclearLoanBacks = new();

    internal static bool IsLoanBack(Inbox.Item item) => item.Card == 421 && item.Id > 0 && item.CanRespond && !item.Responded
        && item.Buttons.Count(label => label == RefuseLoanBack) == 1 && item.Buttons.Count(label => label == AcceptLoanBack) == 1;

    internal static bool OwnedLoanBack(Inbox.Item item) => IsLoanBack(item) && !Game.ReadOnly && Transfers.AcquisitionEnabled && !LedgerAhead;

    // The button, and the signing it is about. No button: a signing for development is under way and the message does not
    // say whether it means him.
    internal static (string Button, Deal Deal) LoanBackAnswer(string body, IEnumerable<Deal> deals)
    {
        var agreed = deals.Where(deal => deal.Status == "合意" && !string.IsNullOrWhiteSpace(deal.Player)).ToList();
        var named = agreed.Where(deal => body?.Contains(deal.Player, StringComparison.Ordinal) == true).ToList();
        var deal = named.Count == 1 ? named[0] : null;
        bool development = (named.Count > 0 ? named : agreed).Any(row => ContractRenewals.IsDevelopment(row.ApprovedPlayingTime));
        return (!development ? RefuseLoanBack : deal != null ? AcceptLoanBack : null, deal);
    }

    static async Task<bool> AnswerLoanBacks(List<Inbox.Item> inbox)
    {
        bool answered = false;
        foreach (var item in inbox.Where(OwnedLoanBack).DistinctBy(row => row.Id).ToList())
        {
            var scope = Ctx.Scope;
            var (button, deal) = LoanBackAnswer(item.Body, Deals);
            if (button == null)
            {
                if (UnclearLoanBacks.Add((scope.Save, item.Id))) Log.Add($"ローンバックの要求：「{item.Title}」の選手を特定できない。FMで確認");
                continue;
            }
            string done = await Inbox.Respond(item, button, OwnedLoanBack);
            string why = button == AcceptLoanBack ? "青田買いの選手のため承諾" : "青田買いではないため拒否";
            Log.Add($"ローンバックの要求：「{item.Title}」→ {why}（{done}）");
            if (deal != null && scope == Ctx.Scope) LogDeal(deal, "ローンバック", button == AcceptLoanBack ? "承諾" : "拒否", why);
            answered = true;
        }
        return answered;
    }
}
