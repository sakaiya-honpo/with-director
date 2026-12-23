using System.Globalization;
using System.Text.Json;

namespace WithDirector;

internal static class LoanReview
{
    const string Players = "human.Club.PlayersOutOnLoan";
    static ((string Save, string Session, DateTime? Day) Scope, string References)? s_lastRoster;
    static ((string Save, string Session, DateTime? Day) Scope, Dictionary<long, Evidence> Active, HashSet<long> Returned) s_availability;
    internal sealed record ObservedLoan(DateTime Observed, DateTime End, bool ChangeClub = false);

    internal sealed record Evidence(string Club, double? Minutes, double? Rating, string Growth, string Decision, string Reason,
        DateTime? ContractEnd = null, bool? Injured = null, bool? CanTerminate = null, string Name = null);

    static Evidence ConfirmedActive(long id)
    {
        var (scope, active, _) = s_availability;
        var current = Ctx.Scope;
        return (scope.Save, scope.Session) == (current.Save, current.Session)
            && scope.Day is DateTime observed && current.Day is DateTime today && observed <= today
            ? active?.GetValueOrDefault(id) : null;
    }

    static ((string Save, string Session, DateTime? Day) Scope, Dictionary<long, DateTime> Ends) s_reLoan;

    // the early returns the SD had wanted another club for, with the ended loan's end date
    internal static IReadOnlyDictionary<long, DateTime> ReLoanCandidates()
        => s_reLoan.Scope == Ctx.Scope && s_reLoan.Ends != null ? s_reLoan.Ends : new Dictionary<long, DateTime>();

    // without a loan once judged 「貸出先変更」 there is nothing to look for in FM
    internal static bool HasChangeClubHistory(string save)
    {
        try
        {
            string path = SaveFiles.For(save, "loan-history.json");
            return File.Exists(path)
                && JsonSerializer.Deserialize<Dictionary<long, ObservedLoan>>(File.ReadAllText(path))?.Values.Any(loan => loan?.ChangeClub == true) == true;
        }
        catch (Exception error) when (error is JsonException or IOException or UnauthorizedAccessException)
        {
            Log.Error("貸出履歴：", error);
            return false;
        }
    }

    internal static bool StillOnLoan(long id) => ConfirmedActive(id) != null;

    // the day a player lent out comes back; null when he is not out or FM gives no end
    internal static DateTime? LoanEnd(long id) => ConfirmedActive(id)?.ContractEnd;

    internal static bool Recallable(long id) => ConfirmedActive(id) is { CanTerminate: true, Injured: not true };

    internal static bool LoanOverlapsSeason(long id, int season, DateTime start)
        => ConfirmedActive(id) is { } loan && (season == 0 || loan.ContractEnd is not DateTime end || end > start);

    internal static bool Returned(long id) => s_availability.Scope == Ctx.Scope && s_availability.Returned?.Contains(id) == true;

    internal static HashSet<long> ConfirmReturns(IReadOnlyDictionary<long, ObservedLoan> observed, IReadOnlySet<long> active,
        DateTime day, DateTime beginningOfSeason, IReadOnlySet<long> confirmedEarly = null)
        => observed.Where(item => item.Value != null && item.Value.Observed <= day && item.Value.Observed <= item.Value.End
            && item.Value.End >= beginningOfSeason.AddDays(-1) && !active.Contains(item.Key)
            && (item.Value.End <= day || confirmedEarly?.Contains(item.Key) == true))
            .Select(item => item.Key).ToHashSet();

    static async Task<HashSet<long>> ConfirmEarlyReturns(IReadOnlySet<long> possible, (string Save, string Session, DateTime? Day) scope)
    {
        var confirmed = new HashSet<long>();
        if (possible.Count == 0 || !SquadEval.Fresh) return confirmed;
        const string ourClub = "human.Club", team = "human.Club.MainTeam";
        long context = OfferPolicy.TransferActivityId(scope.Session, "1198877028");
        if (context <= 0) return confirmed;
        await SquadEval.Reindex();
        foreach (var batch in SquadEval.Last.Where(player => possible.Contains(player.Id) && player.SquadIndex >= 0).Chunk(5))
        {
            string root = $"djpq.loanreturn{Guid.NewGuid():N}";
            var players = batch.Select((player, index) => (Player: player, Alias: $"{root}.p{index}")).ToArray();
            var values = await Game.ReadRosterFields(players.Select(row => (row.Alias, Ctx.RosterReference(row.Player.Id))),
                players.SelectMany(row => new[] { row.Alias, row.Alias + ".Club", row.Alias + ".ContractClub" })
                    .Concat(new[] { ourClub, team }), 4);
            if (scope != Ctx.Scope) return new();
            if (values.GetValueOrDefault(team) as string != scope.Session || values.GetValueOrDefault(ourClub) is not string club
                || Planner.Id(club) <= 0 || OfferPolicy.TransferActivityId(club, "1198877028") != context) continue;
            foreach (var (player, alias) in players)
            {
                string person = values.GetValueOrDefault(alias) as string;
                if (Planner.Id(person) == player.Id && OfferPolicy.TransferActivityId(person, "1198877028") == context
                    && values.GetValueOrDefault(alias + ".Club") as string == club
                    && values.GetValueOrDefault(alias + ".ContractClub") as string == club) confirmed.Add(player.Id);
            }
        }
        return confirmed;
    }

    static async Task<(HashSet<long> Returned, long[] ReLoan)> RefreshReturnHistory(string save, DateTime day,
        Dictionary<long, Evidence> active, (string Save, string Session, DateTime? Day) scope)
    {
        string path = SaveFiles.For(save, "loan-history.json");
        try
        {
            var observed = File.Exists(path) ? JsonSerializer.Deserialize<Dictionary<long, ObservedLoan>>(File.ReadAllText(path))
                ?? throw new JsonException("貸出履歴の形式を確認できない。") : new();
            var start = Planner.SeasonStart(day, 0);
            var early = await ConfirmEarlyReturns(observed.Where(row => row.Value != null && row.Value.Observed <= day
                && row.Value.End > day && !active.ContainsKey(row.Key)).Select(row => row.Key).ToHashSet(), scope);
            if (scope != Ctx.Scope) return (new(), Array.Empty<long>());
            var returned = ConfirmReturns(observed, active.Keys.ToHashSet(), day, start, early);
            var reLoan = early.Where(id => observed[id].ChangeClub).OrderBy(id => id).ToArray();
            s_reLoan = (scope, reLoan.ToDictionary(id => id, id => observed[id].End));
            if (Game.ReadOnly) return (returned, reLoan);
            bool changed = false;
            foreach (var (id, loan) in active)
            {
                if (loan.ContractEnd is not DateTime end) continue;
                var previous = observed.GetValueOrDefault(id);
                bool changeClub = loan.Decision is "貸出先変更" or "移籍先確保まで貸出継続";
                if (previous != null && previous.End == end && previous.Observed <= day && previous.ChangeClub == changeClub) continue;
                observed[id] = new(day, end, changeClub);
                changed = true;
            }
            if (changed) SaveFiles.WriteText(path, JsonSerializer.Serialize(observed, Game.Json));
            return (returned, reLoan);
        }
        catch (Exception error) when (error is JsonException or IOException or UnauthorizedAccessException)
        {
            Log.Error("貸出履歴：", error);
            return (new(), Array.Empty<long>());
        }
    }

    internal static DateTime? ReadContractEnd(object hasEnd, object date, DateTime? gameDay)
        => hasEnd is true && date is string text && gameDay is DateTime today
            && DateTime.TryParseExact(text, "d/M/yyyy", CultureInfo.InvariantCulture, DateTimeStyles.None, out var end)
            && end >= today.Date ? end : null;
    static async Task<List<object>> ReadRoster()
    {
        var (result, _) = await Game.Rpc(new { op = "read", timeout = 2, paths = new[] { Players } });
        return (result.FirstOrDefault() as Dictionary<string, object>)?.GetValueOrDefault(Players) as List<object>;
    }

    static string Signature(IEnumerable<string> roster) => string.Join("\n", roster.OrderBy(reference => reference, StringComparer.Ordinal));

    internal static async Task<Dictionary<long, Evidence>> Refresh(bool publish = true, bool changesOnly = false)
    {
        var startingContext = Ctx.Scope;
        var loans = await ReadRoster();
        if (loans == null)
        {
            Log.Add("レンタル：貸出一覧を取得できない");
            return new();
        }
        var roster = loans.OfType<string>().ToList();
        var signature = (startingContext, References: Signature(roster));
        if (changesOnly && s_lastRoster == signature) return new();

        var rows = new List<object>();
        var evidence = new Dictionary<long, Evidence>();
        var seen = new HashSet<long>();
        foreach (string item in roster)
        {
            long id = Planner.Id(item);
            int bracket = item.IndexOf('[');
            if (id <= 0 || bracket < 0 || !item.EndsWith("]") || !seen.Add(id)) continue;
            string key = "loanee" + id;
            string prefix = "@" + key + ".";
            var fields = new[] { "Name", "LoanClub.Name", "LoanAppearances", "Minutes", "LoanAverageRating", "LoanReportComments",
                "LoanContract.HasEndDate", "LoanContract.EndDateShortText", "IsInjured", "CanHumanTerminateLoan" };
            var (read, _) = await Game.Rpc(new { op = "var", name = key, refText = item[(bracket + 1)..^1] },
                new { op = "read", timeout = 2, paths = fields.Select(field => prefix + field).ToArray() });
            var values = read.LastOrDefault() as Dictionary<string, object>;
            object Value(string field) => values?.GetValueOrDefault(prefix + field);
            var name = Value("Name") as string;
            var club = Value("LoanClub.Name") as string;
            var contractEnd = ReadContractEnd(Value("LoanContract.HasEndDate"), Value("LoanContract.EndDateShortText"), startingContext.Day);
            double? appearances = Value("LoanAppearances") as double?;
            var time = Value("Minutes") as Dictionary<string, object>;
            double? minutes = club != null && appearances.HasValue && time?.GetValueOrDefault("cwnt") is double count
                && count == appearances.Value && time.GetValueOrDefault("ptvl") is double total && total >= 0 ? total : null;
            double? rating = Value("LoanAverageRating") is double average && average > 0 ? average : null;
            bool? injured = Value("IsInjured") as bool?;
            bool? canTerminate = Value("CanHumanTerminateLoan") as bool?;
            var comments = (Value("LoanReportComments") as List<object>)?.OfType<Dictionary<string, object>>()
                .Select(row => row.GetValueOrDefault("qvJ6") as string).Where(line => !string.IsNullOrWhiteSpace(line)).ToList() ?? new();
            var plan = Planner.Of(id, 1).OrderBy(entry => entry.place).FirstOrDefault();
            bool positive = comments.Any(line => line.Contains("良い経験") || line.Contains("成長している") || line.Contains("成長を遂げ"));
            bool negative = comments.Any(line => line.Contains("出場機会が不足") || line.Contains("出場機会が少な") || line.Contains("十分な出場時間を得られていない") || line.Contains("出場回数が大幅に少ない")
                || line.Contains("出場機会の少なさ"));
            bool stalled = comments.Any(line => line.Contains("成長を妨げ") || line.Contains("成長が停滞"));
            string growth = stalled ? "FMレポートに成長停滞の指摘あり" : positive ? "FMレポートに成長・経験の前向きな所見あり" : "成長の所見を確認できない";
            var (decision, reason) = Decide(appearances, minutes, rating, positive, negative, stalled, plan.slot != null && plan.place <= 2, injured);
            bool wrongPosition = comments.Any(line => line.Contains("合意したポジションで起用されていない")
                || line.Contains("本来のポジションで起用されていない"));
            if (injured != true && (decision == "貸出先変更" || wrongPosition))
            {
                bool homePlace = Planner.Of(id, 0).Any(entry => entry.place <= 2);
                decision = homePlace && canTerminate == true ? "呼び戻しを検討" : "移籍先確保まで貸出継続";
                reason = (wrongPosition ? "貸出レポートに起用位置の不一致。" : reason + "。")
                    + (homePlace ? "今季の自クラブ計画で2番手以内。復帰後の出場機会と登録を確認" : "今季の自クラブに上位の起用枠なし。次の貸出先での起用を確認してから動く");
            }
            if (!string.IsNullOrWhiteSpace(club))
                evidence[id] = new(club, minutes, rating, growth, decision, reason, contractEnd, injured, canTerminate,
                    name ?? Planner.Names.GetValueOrDefault(id));
            rows.Add(new
            {
                選手ID = id, 選手 = name ?? Planner.Names.GetValueOrDefault(id), 貸出先 = club,
                貸出契約終了日 = !string.IsNullOrWhiteSpace(club) ? contractEnd?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) : null,
                出場数 = appearances, 確認できた出場分数 = minutes, 平均評価 = rating,
                現在故障中 = injured, 成長 = growth, FMレポート = comments,
                FMの現在の呼び戻し可否 = !string.IsNullOrWhiteSpace(club) ? canTerminate : null,
                来季の最上位枠 = plan.slot == null ? null : $"{plan.slot.Position} {plan.place}番手",
                SD判断 = decision, 理由 = reason,
            });
        }
        if (publish && await Ctx.Load() && startingContext == Ctx.Scope)
        {
            var refreshed = await ReadRoster();
            if (startingContext != Ctx.Scope) return new();
            bool complete = refreshed != null && refreshed.Count == loans.Count && roster.Count == loans.Count
                && evidence.Count == roster.Count && Signature(refreshed.OfType<string>()) == signature.References;
            long[] reLoan = Array.Empty<long>();
            if (complete && startingContext.Save is string save && startingContext.Day is DateTime day)
            {
                var (returned, candidates) = await RefreshReturnHistory(save, day, evidence, startingContext);
                if (startingContext != Ctx.Scope) return new();
                reLoan = candidates;
                s_availability = (startingContext, evidence, returned);
                s_lastRoster = signature;
            }
            else
            {
                s_lastRoster = null;
                if (s_availability.Scope == startingContext)
                    s_availability = (startingContext, s_availability.Active, new());
                if (changesOnly) return evidence;
            }
        }
        Log.Add($"レンタル：{rows.Count}/{loans.Count}人を評価");
        return startingContext == Ctx.Scope ? evidence : new();
    }

    static (string, string) Decide(double? appearances, double? minutes, double? rating,
        bool positive, bool negative, bool stalled, bool topTwo, bool? injured)
    {
        if (injured is true)
            return ("回復後に再評価", "FMで故障中。出場機会と成長は復帰後に確認");
        if (negative || appearances is >= 10 && minutes is double low && low / appearances.Value < 30)
            return ("貸出先変更", "出場機会が少ない。継続して出場できるクラブを探す");
        if (stalled) return ("貸出先変更", "FMレポートに成長停滞の指摘。より成長できる環境を探す");
        if (topTwo && appearances is >= 15 && minutes is >= 900 && rating is >= 7 && positive)
            return ("昇格", "来季の編成で2番手以内。出場時間・評価・成長所見が揃った");
        if (minutes is null || appearances is < 10)
            return ("レンタル継続", "出場時間の根拠が不足。試合と成長所見を追加確認");
        return ("レンタル継続", positive ? "貸出先で経験を積んでいる。来季の枠とパフォーマンスを再確認" : "現状を維持し、次の成長レポートを確認");
    }
}
