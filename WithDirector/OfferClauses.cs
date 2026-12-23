namespace WithDirector;

// Clauses in an offer draft, written as the offer screen writes them (recorded and checked on an unsent draft):
// 「追加」 is event 0x7A on the session with the row of the menu, a clause is taken out with 0x7B and its
// reference, a list value (回数・割合) is 0x7C on the clause with the row of its list, and an amount is a write of
// TransferOfferClauseCashValue in pounds. Nothing here sends an offer; 0x78 on the session puts the draft back.
internal static class OfferClauses
{
    internal const int Installments12 = 1231958322, ProfitShare = 1853059184, FeeShare = 1853059171, BuyBack = 1650615155;
    const int Installments6 = 1231959661, AfterLeagueAppearances = 1717660739;

    static readonly string[] Added = { "TransferOfferAdditionalFees", "TransferOfferAdditionalClauses", "TransferOfferInstallmentFees" };
    static readonly string[] Menus = { "TransferOfferAvailableAdditionalFees", "TransferOfferAvailableAdditionalClauses" };
    const int LeagueAppearances = 20;

    static async Task<Dictionary<string, object>> Read(string reference, params string[] fields)
    {
        var (result, _) = await Game.Rpc(new { op = "var", name = "sdClause", refText = reference },
            new { op = "read", timeout = 4, paths = fields.Select(field => "@sdClause." + field).ToArray() });
        var values = result.LastOrDefault() as Dictionary<string, object> ?? new();
        return values.ToDictionary(pair => pair.Key.Replace("@sdClause.", ""), pair => pair.Value);
    }

    // the clauses of a type in the draft; null when the draft cannot be read
    internal static async Task<List<string>> Present(string session, int type)
    {
        var draft = await Read(session, Added);
        if (!Added.Take(2).All(name => draft.GetValueOrDefault(name) is List<object>)) return null;
        return Added.SelectMany(name => draft.GetValueOrDefault(name) as List<object> ?? new()).OfType<string>()
            .Where(item => item.Contains($"1131180905:{type},", StringComparison.Ordinal))
            .Select(OfferPolicy.RefBody).Where(body => body != null).Distinct().ToList();
    }

    // the row of 「追加」 for this type; null when FM does not offer it for this offer
    internal static async Task<Dictionary<string, object>> MenuRow(string session, int type)
    {
        var rows = (await EnabledMenuRows(session))
            .Where(row => row.GetValueOrDefault("ptvl") is double value && value == type).ToList();
        return rows.Count == 1 ? rows[0] : null;
    }

    static async Task<List<Dictionary<string, object>>> EnabledMenuRows(string session)
    {
        var draft = await Read(session, Menus);
        return Menus.SelectMany(name => draft.GetValueOrDefault(name) as List<object> ?? new())
            .OfType<Dictionary<string, object>>()
            .Where(item => item.GetValueOrDefault("726j") is not true)
            .Select(item => item.GetValueOrDefault("RowD")).OfType<Dictionary<string, object>>().ToList();
    }

    // adds the clause and returns it; null when the draft already has one, FM does not offer it, or it did not appear
    internal static async Task<string> Add(string session, int type)
    {
        if (Game.ReadOnly || await Present(session, type) is not { Count: 0 }) return null;
        if (await MenuRow(session, type) is not { } row) return null;
        return await Add(session, type, row);
    }

    static async Task<string> Add(string session, int type, Dictionary<string, object> row)
    {
        await Game.Rpc(new { op = "var", name = "sdClause", refText = session },
            new { op = "event", id = "0000007A", target = "@sdClause", data = new { newrecord = row } },
            new { op = "wait", ms = 700 });
        return await Present(session, type) is { Count: 1 } after ? after[0] : null;
    }

    internal static async Task<bool> Remove(string session, string clause, int type)
    {
        if (Game.ReadOnly) return false;
        // the clause goes as a reference, not as its text (the text is accepted and does nothing)
        await Game.Rpc(new { op = "var", name = "sdClause", refText = session }, new { op = "var", name = "sdRemoved", refText = clause },
            new { op = "event", id = "0000007B", target = "@sdClause", data = new { @ref = "@sdRemoved" } },
            new { op = "wait", ms = 700 });
        return await Present(session, type) is { Count: 0 };
    }

    internal static async Task<double?> Cash(string clause)
        => ((await Read(clause, "TransferOfferClauseCashValue")).GetValueOrDefault("TransferOfferClauseCashValue")
            as Dictionary<string, object>)?.GetValueOrDefault("ptvl") as double?;

    internal static async Task<bool> SetCash(string clause, double pounds)
    {
        if (Game.ReadOnly || !double.IsFinite(pounds) || pounds <= 0) return false;
        await Game.Rpc(new { op = "var", name = "sdClause", refText = clause },
            new { op = "set", path = "@sdClause.TransferOfferClauseCashValue", value = pounds },
            new { op = "wait", ms = 600 });
        return await Cash(clause) is double now && Math.Abs(now - pounds) < 0.5;
    }

    // picks the row of the clause's list with this number (回数 or 割合)
    internal static async Task<bool> Pick(string clause, int number)
    {
        if (Game.ReadOnly) return false;
        var rows = ((await Read(clause, "TransferOfferClauseDropdownValueSelectionList"))
            .GetValueOrDefault("TransferOfferClauseDropdownValueSelectionList") as List<object>)?.OfType<Dictionary<string, object>>()
            .Where(row => row.GetValueOrDefault("ptvl") is double value && value == number).ToList();
        if (rows is not { Count: 1 } || rows[0].GetValueOrDefault("qvJ6") is not string label) return false;
        await Game.Rpc(new { op = "var", name = "sdClause", refText = clause },
            new { op = "event", id = "0000007C", target = "@sdClause", data = new { newrecord = rows[0] } },
            new { op = "wait", ms = 600 });
        return (await Read(clause, "TransferOfferClauseDropdownValue")).GetValueOrDefault("TransferOfferClauseDropdownValue") as string == label;
    }

    // FM shows an amount rounded (£670万 as 「£675万」, £123万 as 「£120万」) while keeping the number it was given: the app
    // writes amounts in steps FM shows exactly, so the totals read from the screen add up
    internal static double Round(double pounds) => Math.Floor(pounds / Step(pounds)) * Step(pounds);

    // up to the next amount FM shows exactly (a counter asks at least its target)
    internal static double RoundUp(double pounds) => Math.Ceiling(pounds / Step(pounds)) * Step(pounds);

    static double Step(double pounds) => pounds >= 50_000_000 ? 1_000_000 : pounds >= 20_000_000 ? 500_000
        : pounds >= 5_000_000 ? 250_000 : pounds >= 1_000_000 ? 100_000 : 10_000;

    // the league-appearance bonus already in the draft (the buyer's own): 0 with none, null when it cannot be read
    internal static async Task<double?> AppearanceBonus(string session)
    {
        if (await Present(session, AfterLeagueAppearances) is not { } present) return null;
        double sum = 0;
        foreach (var clause in present)
            if (await Cash(clause) is double cash && cash > 0) sum += cash;
            else return null;
        return sum;
    }

    // Null means the draft changed and could not be verified. Empty means the clause is unavailable or already present.
    static async Task<string> AppearanceFee(string session, double pounds)
    {
        if (pounds <= 0 || !double.IsFinite(pounds)) return "";
        const int type = AfterLeagueAppearances;
        if (await Present(session, type) is not { Count: 0 }) return "";
        var row = await MenuRow(session, type);
        if (row == null) return "";
        string clause = await Add(session, type, row);
        if (clause == null) return await Present(session, type) is { Count: 0 } ? "" : null;
        if (await Pick(clause, LeagueAppearances) && await SetCash(clause, pounds))
            return $"リーグ戦{LeagueAppearances}試合出場で£{pounds:N0}";
        return await Remove(session, clause, type) ? "" : null;
    }

    static async Task<string> ResaleShare(string session, int percent, bool allowFeeShare)
    {
        if (await Present(session, ProfitShare) is not { Count: 0 } || await Present(session, FeeShare) is not { Count: 0 })
            return "";
        int type = ProfitShare;
        var row = await MenuRow(session, type);
        if (row == null && allowFeeShare) row = await MenuRow(session, type = FeeShare);
        if (row == null) return "";
        string clause = await Add(session, type, row);
        if (clause == null) return await Present(session, type) is { Count: 0 } ? "" : null;
        if (await Pick(clause, percent))
            return $"{(type == ProfitShare ? "次回売却益" : "次回移籍金")}の{percent}%";
        return await Remove(session, clause, type) ? "" : null;
    }

    internal static async Task<(List<string> Terms, double Bonus)> AcquisitionAddOns(string session, double fee, double room)
    {
        var written = new List<string>();
        double bonus = Round(Math.Min(fee * 0.1, room));
        string appearance = await AppearanceFee(session, bonus);
        if (appearance == null) return default;
        if (appearance.Length > 0) written.Add(appearance);
        string share = await ResaleShare(session, 10, allowFeeShare: false);
        if (share == null) return default;
        if (share.Length > 0) written.Add(share);
        return (written, appearance.Length > 0 ? bonus : 0);
    }

    internal sealed record Split(double Upfront, double Deferred, int Count)
    {
        internal double Total => Upfront + Deferred;
        internal double PerSeason => Deferred / Count;
        public override string ToString() => $"頭金£{Upfront:N0}と12か月ごとの分割{Count}回（合計£{Deferred:N0}）";
    }

    // How a fee over the money left now is paid: what fits is paid now, the rest over the DoF's number of years. Null
    // when no instalments are needed, when too little would be paid now, or when next season cannot carry them.
    internal static Split Plan(double total, double cashRoom, double seasonRoom, SdJudgement.Lens lens)
    {
        if (!new[] { total, cashRoom, seasonRoom }.All(double.IsFinite) || total <= 0 || cashRoom <= 0 || total <= cashRoom) return null;
        double upfront = Round(cashRoom), deferred = Round(total - upfront);
        if (upfront <= 0 || deferred <= 0 || upfront < total * lens.UpfrontShare) return null;
        var split = new Split(upfront, deferred, lens.InstallmentCount);
        return split.PerSeason <= seasonRoom ? split : null;
    }

    // Writes a buying draft as the split: the 12-monthly clause (added when there is none), then the amount paid now.
    // Null when it cannot be written and read back; the caller puts the draft back.
    internal static async Task<Split> Apply(string session, Split split)
    {
        var before = await OfferPolicy.GuaranteedFee(session, buying: true);
        if (before.Reference == null || before.Upfront == null) return null;
        // only a fee made of the cash and at most one 12-monthly clause is rearranged
        var present = await Present(session, Installments12);
        if (present == null || present.Count > 1 || await Present(session, Installments6) is not { Count: 0 }) return null;
        string clause = present.Count == 1 ? present[0] : await Add(session, Installments12);
        if (clause == null || !await SetCash(clause, split.Deferred) || !await Pick(clause, split.Count)
            || !await SetCash(before.Reference, split.Upfront)) return null;
        var after = await OfferPolicy.GuaranteedFee(session, buying: true);
        return after.Reference == before.Reference && after.Upfront is double upfront && after.Total is double total
            && Math.Abs(upfront - split.Upfront) < 0.5 && Math.Abs(total - split.Total) <= Math.Max(1, split.Total * 0.005)
            ? split : null;
    }

    // The clauses the DoF puts on a sale of a player he still expects to grow: a share of the next sale, and for a
    // young one with much to come the right to buy him back. Returns what was written, in words; clauses FM does not
    // offer for this offer, or that the draft already has, are left alone.
    // appearance: the bonus the counter's ask left for it (null: 10% of the fee, as for a listing)
    internal static async Task<List<string>> ProtectSale(string session, SquadEval.Player player, double fee, bool buyBack,
        double? appearance = null, bool returnOnly = false)
    {
        var written = new List<string>();
        var lens = SdJudgement.Current;
        string bonusTerm = returnOnly ? "" : await AppearanceFee(session, Round(appearance ?? fee * 0.1));
        if (bonusTerm == null) return null;
        if (bonusTerm.Length > 0) written.Add(bonusTerm);
        bool wantReturn = buyBack && SquadRights.WantsReturn(player, lens) && fee > 0;
        if (player == null || player.Age <= 0 || !wantReturn && !lens.IsProspect(player.Age, player.Level, player.Potential)) return written;
        string share = returnOnly ? "" : await ResaleShare(session, lens.SellOnPercent, allowFeeShare: true);
        if (share == null) return null;
        if (share.Length > 0) written.Add(share);
        if (wantReturn && await Present(session, BuyBack) is { Count: 0 } && await MenuRow(session, BuyBack) is { } menu)
        {
            var back = await Add(session, BuyBack, menu);
            if (back == null) return await Present(session, BuyBack) is { Count: 0 } ? written : null;
            double price = SquadRights.ReturnPrice(player, fee, lens);
            if (await SetCash(back, price)) written.Add($"買い戻し額£{price:N0}");
            else if (!await Remove(session, back, BuyBack)) return null;
        }
        return written;
    }
}
