using System.Globalization;
using System.Text.RegularExpressions;

namespace WithDirector;

internal static class ReleaseWatch
{
    static readonly Regex Expiry = new(@"^\s*(?<date>\d{1,2}/\d{1,2}/\d{4})\s+に期限切れ[。.]?\s*$", RegexOptions.CultureInvariant);
    static readonly Regex Activated = new(
        @"(?:契約解除条項|解除金|最低移籍金条項)(?:を(?:発動した|支払った)|が発動(?:された|した))(?=[。．、.]|\s|$)",
        RegexOptions.CultureInvariant);
    static (string Save, string Session, DateTime? Day) s_noticeScope;
    static readonly HashSet<long> s_reportedNotices = new();
    internal sealed record Clause(string Name, string Amount, double? Pounds, DateTime? Expires, string Details);

    internal static bool MatchesActivation(Inbox.Item item, Departures.Leaving leaving)
        => item.Id > 0 && leaving.Permanent && leaving.Id > 0 && leaving.BuyerId > 0 && leaving.SellerId > 0
            && item.OfferPlayerRef == leaving.Id && item.OfferClubRef == leaving.BuyerId && item.OfferSellerRef == leaving.SellerId
            && (Activated.IsMatch(item.Title ?? "") || Activated.IsMatch(item.Body ?? ""));

    internal static async Task ReportActivations()
    {
        var scope = Ctx.Scope;
        if (scope.Save == null || scope.Day == null) return;
        if (!Departures.MatchesScope(s_noticeScope, scope))
            s_reportedNotices.Clear();
        s_noticeScope = scope;
        var departures = Departures.FirstTeam().Where(row => row.Leaving.Permanent && row.Player.Role == "主力").ToList();
        if (departures.Count == 0) return;
        var notices = await Inbox.Recent();
        if (scope != Ctx.Scope) return;
        foreach (var (leaving, player) in departures)
        {
            var matches = notices.Where(item => MatchesActivation(item, leaving)).Select(item => item.Id).Distinct().Take(2).ToList();
            if (matches.Count != 1 || !s_reportedNotices.Add(matches[0])) continue;
            var cover = Cover(player, SquadEval.Last).ToList();
            string options = cover.Count == 0 ? "同ポジションの控え候補なし" : "控え候補 " + string.Join("／", cover);
            Log.Add($"主力の解除条項発動：{leaving.Name} → {leaving.To}。FMの通知と移籍活動が一致。{options}");
        }
    }

    internal static IReadOnlyList<Clause> ReadClauses(object value, DateTime today, double euroRate)
    {
        var result = new List<Clause>();
        if (value is not Dictionary<string, object> contract || contract.GetValueOrDefault("vDST") is not List<object> clauses)
            return result;
        foreach (var item in clauses.OfType<Dictionary<string, object>>())
        {
            if (item.GetValueOrDefault("8WOr") is not string name || !ContractRenewals.IsReleaseClause(name)) continue;
            string amount = Game.Flat(item.GetValueOrDefault("zeL4"));
            string details = Game.Flat(item.GetValueOrDefault("dQie"));
            var match = Expiry.Match(details ?? "");
            DateTime? expires = match.Success
                && DateTime.TryParseExact(match.Groups["date"].Value, "d/M/yyyy", CultureInfo.InvariantCulture,
                    DateTimeStyles.None, out var end) ? end : null;
            if (expires < today.Date) continue;
            result.Add(new(name, amount, TransferClauses.ReadClauseAmount(amount, euroRate), expires, details));
        }
        return result;
    }

    static IEnumerable<string> Cover(SquadEval.Player player, IReadOnlyList<SquadEval.Player> squad)
    {
        string group = Transfers.NormalizeOfferGroup(player.Group);
        if (player.Level <= 0 || !double.IsFinite(player.Level) || string.IsNullOrEmpty(group) || group == "?") return Array.Empty<string>();
        return squad.Where(candidate => candidate.Id > 0 && candidate.Id != player.Id && candidate.Role == "控え"
                && !candidate.Listed && !candidate.WantsOut && !Departures.Gone(candidate.Id) && !LoanReview.StillOnLoan(candidate.Id)
                && Transfers.NormalizeOfferGroup(candidate.Group) == group && double.IsFinite(candidate.Level)
                && candidate.Level > 0 && candidate.Level >= player.Level - 1)
            .OrderByDescending(candidate => candidate.Level).Select(candidate => candidate.Name);
    }

    internal static async Task Refresh(List<SquadEval.Player> squad)
    {
        var scope = Ctx.Scope;
        if (scope.Save == null || scope.Day is not DateTime today) return;
        long context = OfferPolicy.TransferActivityId(scope.Session, "1198877028");
        if (context <= 0) return;
        var players = squad.Where(player => player.Id > 0 && player.Role == "主力" && !LoanReview.StillOnLoan(player.Id)).ToList();
        int checkedPlayers = 0;
        var rows = new List<object>();
        var summary = new List<string>();
        foreach (var batch in players.Chunk(5))
        {
            string root = $"djpq.releasewatch{Guid.NewGuid():N}";
            var aliases = batch.Select(player => (Player: player, Alias: $"{root}.p{player.SquadIndex}")).ToList();
            var values = await Game.ReadRosterFields(aliases.Select(item => (item.Alias, Ctx.RosterReference(item.Player.Id))),
                aliases.SelectMany(item => new[] { item.Alias, item.Alias + ".FullContract.ContractClauses" }), 3);
            if (scope != Ctx.Scope) return;
            foreach (var (player, alias) in aliases)
            {
                string person = values.GetValueOrDefault(alias) as string;
                var contract = values.GetValueOrDefault(alias + ".FullContract.ContractClauses");
                if (Planner.Id(person) != player.Id || OfferPolicy.TransferActivityId(person, "1198877028") != context
                    || contract is not Dictionary<string, object> record || record.GetValueOrDefault("vDST") is not List<object>) continue;
                checkedPlayers++;
                var clauses = ReadClauses(contract, today, Settings.Current.gbpPerEuro);
                if (clauses.Count == 0) continue;
                var cover = Cover(player, squad).ToList();
                rows.Add(new { 選手ID = player.Id, 選手 = player.Name, ポジション = player.Group, 条項 = clauses, 控えの代役候補 = cover });
                summary.Add($"{player.Name}（{string.Join("／", clauses.Select(clause => clause.Name + " " + (clause.Amount ?? "金額未確認")))}、"
                    + (cover.Count > 0 ? $"控え候補 {string.Join("／", cover)}）" : "同等に近い控えは未確認）"));
            }
        }
        if (scope != Ctx.Scope) return;
        Log.Add($"主力の解除条項：{checkedPlayers}/{players.Count}人確認" + (summary.Count == 0 ? "" : $"。{string.Join("、", summary)}"));
    }
}
