namespace WithDirector;

internal static partial class OfferPolicy
{
    internal sealed record AffiliateDestination(long Id, string Name, bool Loan, bool DirectMove);

    static readonly SemaphoreSlim AffiliateGate = new(1, 1);
    const string AffiliateLoanRecord = "affiliate-loan";
    const string AffiliateMove = "31766241";    // PersonMoveToChildTeamAffiliate

    internal static async Task<List<AffiliateDestination>> AffiliateDestinations()
    {
        var scope = Ctx.Scope;
        const string club = "human.Club.";
        var evidence = await Game.Probe(new[] { club + "MainTeam", club + "AffiliatedClubsDetailsList", club + "Name" }, timeout: 3);
        if (scope.Save == null || scope.Session == null || evidence.GetValueOrDefault(club + "MainTeam") as string != scope.Session
            || evidence.GetValueOrDefault(club + "AffiliatedClubsDetailsList") is not List<object> details
            || evidence.GetValueOrDefault(club + "Name") is not string us) return new();
        var destinations = new List<AffiliateDestination>();
        foreach (var detail in details.OfType<Dictionary<string, object>>())
        {
            if (detail.GetValueOrDefault("16  ") is not string reference || Planner.Id(reference) is not > 0) continue;
            string them = await AffiliateName(reference);
            var terms = Terms(detail);
            bool loan = terms.Any(term => PermitsOutgoingLoan(term, us, them));
            bool move = terms.Any(term => PermitsDirectMove(term, us, them));
            if (loan || move) destinations.Add(new(Planner.Id(reference), them, loan, move));
        }
        return scope == Ctx.Scope ? destinations.DistinctBy(destination => destination.Id).ToList() : new();
    }

    internal static bool PermitsDirectMove(string term, string us, string them)
        => !string.IsNullOrEmpty(us) && !string.IsNullOrEmpty(them) && term.Contains(us, StringComparison.Ordinal)
            && term.Contains(them, StringComparison.Ordinal) && term.Contains("自由に", StringComparison.Ordinal)
            && (term.Contains("移動", StringComparison.Ordinal) || term.Contains("行き来", StringComparison.Ordinal)
                || term.Contains("自由に移籍できる", StringComparison.Ordinal));

    static bool RecordAffiliate((string Save, string Session, DateTime? Day) scope, string reference, string action, object terms)
        => scope.Save != null && scope.Day.HasValue && TransferAttemptStore.Current.Record(
            new(scope.Save, reference, action, TransferAttemptStore.Fingerprint(terms), scope.Day)) == TransferAttemptStore.WriteResult.Recorded;

    internal static Task<string> MoveToAffiliate(long player, AffiliateDestination destination, bool loan,
        (string Save, string Session, DateTime? Day) scope) => SendAffiliateAction(player, destination, loan, scope);

    static async Task<string> SendAffiliateAction(long player, AffiliateDestination requested, bool loan,
        (string Save, string Session, DateTime? Day) scope, Func<bool> automated = null)
    {
        string operation = loan ? "育成貸出の打診" : "選手移動";
        if (Game.ReadOnly || player <= 0 || (requested == null && automated == null)
            || !await AffiliateGate.WaitAsync(0)) return $"提携先への{operation}を開始できない";
        try
        {
            bool Current() => scope == Ctx.Scope && (automated == null ||
                AutoAffiliateLoansEnabled && automated() && IsYoungAffiliateCandidate(player));
            if (!Current() || !await Ctx.MatchesLiveTeam())
                return "現在のFMセーブ・提携条件を確認できない";
            var destinations = (await AffiliateDestinations()).Where(row => loan ? row.Loan : row.DirectMove)
                .Where(row => requested == null || requested == row).ToList();
            if (destinations.Count == 0 || !Current()) return "現在のFMセーブ・提携条件を確認できない";
            long context = TransferActivityId(scope.Session, "1198877028");
            string person = $"825307168:28,1198877028:{context},1685218662:{player}";
            var club = await ReadOffer(person, "Club", "ContractClub", "IsInjured");
            if (automated != null && club.GetValueOrDefault("@sdSale.IsInjured") is true) return "負傷中のため育成貸出を保留";
            long ours = Planner.Id((await Game.Probe(new[] { "human.Club" }, timeout: 3)).GetValueOrDefault("human.Club") as string);
            if (ours <= 0 || Planner.Id(club.GetValueOrDefault("@sdSale.Club") as string) != ours
                || Planner.Id(club.GetValueOrDefault("@sdSale.ContractClub") as string) != ours)
                return "当クラブ所属で貸出中でない選手を確認できない";
            AffiliateLoanChoice choice = null;
            AffiliateDestination destination;
            if (loan)
            {
                choice = await ReadAffiliateLoanChoice(context, player, destinations);
                if (choice == null) return "FMの育成貸出打診と行き先を照合できない";
                if (!PlayingTimeRoles.IsRegular(choice.Role))
                    return $"{choice.Destination.Name}の起用条件「{choice.Role ?? "未確認"}」のため保留。先発レギュラー以上が必要";
                destination = choice.Destination;
            }
            else
            {
                var action = await Game.ReadMenuAction(person, AffiliateMove);
                destination = SelectAffiliateDestination(action?.GetValueOrDefault("djpa.act.itms"), context, ours, destinations);
            }
            if (destination == null)
                return "FMの操作と選んだ提携先を照合できない";
            var activity = loan ? await ReadActivityIndex() : null;
            if (loan && (activity?.ContextId != context || !await CanStartAffiliateLoan(activity, player, ours, destination.Id)))
                return "進行中の放出があるか、FMの移籍活動を確認できない";
            if (!await Ctx.Load() || !Current())
                return "FMセーブ・育成貸出の設定や候補が変わった";
            if (automated != null)
            {
                var availability = await LoanRelist.ReadAvailability(new[] { player }, scope);
                if (!MeetsAffiliateLoanCriteria(OutsidePlanner(player), availability.GetValueOrDefault(player)))
                    return "プランナー外か期限付移籍可の条件を再確認できない";
                if (!Current() || !AffiliateLoanDue(scope.Save, scope.Day.Value, player, destinations))
                    return "設定が変わったか、前回の育成貸出打診の照合期間中";
            }
            if (loan && (await ReadAffiliateLoanChoice(context, player, destinations) != choice || !Current()))
                return "打診先か起用条件が変わった";
            string reference = loan ? player.ToString(System.Globalization.CultureInfo.InvariantCulture) : $"{player}:{destination.Id}";
            if (!RecordAffiliate(scope, reference, loan ? AffiliateLoanRecord : "affiliate-move",
                    new { Player = player, Destination = loan ? 0 : destination.Id, scope.Day }))
                return "同じ日の操作を記録済み、またはセーブを確認できない";
            string reply = null;
            bool accepted = false;
            if (loan) accepted = await SendAffiliateLoanChoice(context, player, choice);
            else reply = await Game.ActionOne(person, AffiliateMove, run: true);
            var after = await ReadOffer(person, "Club", "LoanClub");
            if (scope == Ctx.Scope && new[] { "@sdSale.Club", "@sdSale.LoanClub" }
                .Any(field => Planner.Id(after.GetValueOrDefault(field) as string) == destination.Id))
                return $"{destination.Name}への移動をFMで確認";
            if (accepted)
                return $"{destination.Name}への{operation}をFMが受理（{choice.Role}）。結果は照合待ち";
            if (reply == null) return $"{destination.Name}への{operation}の送信結果を確認できない";
            try
            {
                using var result = System.Text.Json.JsonDocument.Parse(reply);
                if (Game.Plain(result.RootElement) is Dictionary<string, object> response
                    && response.GetValueOrDefault("run") is Dictionary<string, object> run
                    && run.GetValueOrDefault("sent") is true)
                    return $"{destination.Name}への{operation}をFMが受理。結果は照合待ち";
            }
            catch (System.Text.Json.JsonException) { }
            return $"{destination.Name}への{operation}の送信結果を確認できない";
        }
        finally { AffiliateGate.Release(); }
    }

    internal static AffiliateDestination SelectAffiliateDestination(object payload, long context, long ownClub,
        IEnumerable<AffiliateDestination> destinations)
    {
        var clubs = AffiliateActionClubs(payload, context);
        clubs.Remove(ownClub);
        return clubs.Count == 1 ? destinations.FirstOrDefault(row => clubs.Contains(row.Id)) : null;
    }

    internal static HashSet<long> AffiliateActionClubs(object value, long context)
    {
        var clubs = new HashSet<long>();
        void Visit(object node)
        {
            if (node is string reference && reference.StartsWith("ClubReference[", StringComparison.Ordinal)
                && TransferActivityId(reference, "1198877028") == context && Planner.Id(reference) is > 0)
                clubs.Add(Planner.Id(reference));
            else if (node is List<object> list) foreach (var item in list) Visit(item);
            else if (node is Dictionary<string, object> record)
            {
                // FM also represents a selected affiliation as its parent and affiliate database IDs.
                if (record.GetValueOrDefault("Tast") is string start && start.StartsWith("GameDate ", StringComparison.Ordinal)
                    && AffiliateClubId(record.GetValueOrDefault("Tama")) is long parent
                    && AffiliateClubId(record.GetValueOrDefault("AcFc")) is long affiliate)
                {
                    clubs.Add(parent);
                    clubs.Add(affiliate);
                }
                foreach (var item in record.Values) Visit(item);
            }
        }
        Visit(value);
        return clubs;
    }

    static long? AffiliateClubId(object value)
        => value is Dictionary<string, object> reference && reference.GetValueOrDefault("dref") is double id
            && id is > 0 and <= uint.MaxValue && id == Math.Truncate(id) ? (long)id : null;
}
