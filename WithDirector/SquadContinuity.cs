namespace WithDirector;

internal static class SquadContinuity
{
    internal static bool ReadyAfterSale(SquadEval.Player player)
    {
        string group = Transfers.NormalizeOfferGroup(player.Group);
        var hands = SquadEval.Hands(group).Where(row => row.Id != player.Id && row.IsInjured == false
            && row.Level >= player.Level - 1 && RegistrationSlots.AvailableCover(row.Id, row.Age))
            .Select(row => row.Id).ToHashSet();
        if (YouthEval.Fresh)
            hands.UnionWith(YouthEval.Last.Where(row => row.Class == YouthEval.Promote && row.Level >= player.Level - 1
                && Transfers.OfferGroup(row.Position) == group && !Departures.Gone(row.Id) && !LoanReview.StillOnLoan(row.Id)
                && SquadEval.Find(row.Id)?.IsInjured == false && RegistrationSlots.AvailableCover(row.Id, row.Age)).Select(row => row.Id));
        return hands.Count >= SquadEval.Places(group);
    }

    internal static string Retain(SquadEval.Player player, DateTime day, double? bid = null)
    {
        if (!SquadEval.Fresh || player.IsInjured == true || player.RegistrationExit
            || Settings.Current.SaleStance(player.Id) == SquadEval.StanceSell
            || !(PlayingTimeRoles.IsRegular(player.PlayingTime) || Planner.Of(player.Id, 0).Any(slot => slot.place == 1))
            || ReadyAfterSale(player)) return null;
        if (!RegistrationSlots.CoverKnown) return "代役の大会登録が未確認。登録情報の再取得後に判断";
        if (Deadline.DaysLeft.HasValue) return "締切が近く、登録・起用できる同水準の代役が揃わない。現選手を確保し、代役加入後に再評価";
        if (ContractRadar.End(player) is not DateTime end || end <= day || end > day.AddMonths(6)
            || !ContractRadar.NotRenewing(player)) return "登録・起用可能な先発の代役が不足。代役加入後の売却、加入延期または貸し戻しを検討";
        // A temporary replacement needs wages for the remaining weeks and a fee for that period.
        if (player.WageGbp <= 0) return "現契約の週給を再取得後に残留費用を比較";
        var quotes = LoanBids.ReplacementCost(Transfers.NormalizeOfferGroup(player.Group), day, end);
        double proceeds = bid ?? SaleValuation.Value(player) * OfferPolicy.SaleLine(player.SellClass);
        double saved = player.WageGbp * (end - day).TotalDays / 7;
        if (quotes == null) return "満了まで先発が必要。期限付代役の費用が未確認のため残留";
        return quotes > proceeds + saved ? $"満了まで残留。代役費用£{quotes:N0}が移籍収入と残り給与の合計£{proceeds + saved:N0}を超える" : null;
    }

    internal static string PromiseHold(string group, string role, DateTime? joining = null)
    {
        if (!PlayingTimeRoles.IsRegular(role) || group == null || !SquadEval.Fresh) return null;
        group = Transfers.NormalizeOfferGroup(group);
        var today = Ctx.CurrentGameDay;
        int season = today is DateTime day && joining >= Planner.SeasonStart(day, 1) ? 1 : 0;
        var promises = SquadEval.Last.Where(row => PlayingTimeRoles.IsRegular(row.PlayingTime)
            && !Departures.Gone(row.Id) && !LoanReview.StillOnLoan(row.Id)
            && !(joining.HasValue && ContractRadar.End(row) < joining))
            .Where(row => {
                var places = Planner.Of(row.Id, season).Where(entry => entry.place == 1)
                    .Select(entry => Transfers.NormalizeOfferGroup(entry.slot.Group)).Distinct().ToList();
                return places.Count == 1 ? places[0] == group : Transfers.NormalizeOfferGroup(row.Group) == group;
            }).DistinctBy(row => row.Id).ToList();
        int slots = SquadEval.Places(group);
        return promises.Count >= 2 * slots ? $"{group}の先発{slots}枠に既に{promises.Count}人の主力待遇（{string.Join("、", promises.Select(row => row.Name))}）。追加の先発約束を保留" : null;
    }
}
