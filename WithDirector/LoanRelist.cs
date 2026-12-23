using System.Text.Json;
using System.Text.RegularExpressions;

namespace WithDirector;

// A development loan that ended early with the SD wanting another club (「貸出先変更」) is not left on the bench: unless
// the current season's plan needs him, he is set 期限付移籍可 again and the loan offers are answered as usual
// (roadmap 4-2 冬の再貸出). Written through FM's 移籍ステータス設定 edit session (SetTransferStatusLoanStatus, then
// confirm 0x1D; checked on the player menu). TransferStatusDetails keeps showing 未設定 after it, so only
// the edit session is read. Once per ended loan: what the manager sets afterwards is left alone.
internal static class LoanRelist
{
    const string FileName = "loan-relists.json";
    const string LogKind = "レンタル再貸出";
    const string Loan = "SetTransferStatusLoanStatus";
    const string Transfer = "SetTransferStatusTransferStatus";
    const double Unset = 0, Available = 2, Refused = 64;
    static readonly SemaphoreSlim Gate = new(1, 1);
    internal enum Availability { Unknown, Unset, Available, Refused }

    static bool CanAct => !Game.ReadOnly && Settings.Current.autoReject && Settings.Current.finalDecision != "delegate";

    static Dictionary<string, object> Map(object value) => value as Dictionary<string, object>;
    static object Ref(string name, string refText) => new { op = "var", name, refText };
    static object Read(params string[] paths) => new { op = "read", timeout = 6, paths };
    static double? Value(object option) => Map(option)?.GetValueOrDefault("ptvl") as double?;

    internal static async Task<Dictionary<long, Availability>> ReadAvailability(IEnumerable<long> players,
        (string Save, string Session, DateTime? Day) scope)
    {
        var ids = players.Where(id => id > 0).Distinct().ToList();
        var available = new Dictionary<long, Availability>();
        if (ids.Count == 0) return available;
        var (head, _) = await Game.Rpc(Read("human", "human.Club", "human.Club.MainTeam"));
        var identity = Map(head.FirstOrDefault());
        var manager = identity?.GetValueOrDefault("human") as string;
        var club = identity?.GetValueOrDefault("human.Club") as string;
        long context = OfferPolicy.TransferActivityId(scope.Session, "1198877028");
        long managerId = Planner.Id(manager), clubId = Planner.Id(club);
        if (scope != Ctx.Scope || context <= 0 || managerId <= 0 || clubId <= 0
            || identity?.GetValueOrDefault("human.Club.MainTeam") as string != scope.Session
            || OfferPolicy.TransferActivityId(manager, "1198877028") != context) return available;

        foreach (var group in ids.Chunk(20))
        {
            var ops = new List<object>();
            var fields = new List<string>();
            foreach (long id in group)
            {
                string alias = "loanStatus" + id;
                string session = $"825307168:100,1198877028:{context},1348620377:{managerId},1483434337:{id},1668052322:{clubId}";
                ops.Add(Ref(alias, session));
                fields.AddRange(new[] { $"@{alias}.Person", $"@{alias}.CanUndo", $"@{alias}.{Loan}" });
            }
            ops.Add(Read(fields.ToArray()));
            var (result, _) = await Game.Rpc(ops.ToArray());
            if (scope != Ctx.Scope) return new();
            var rows = Map(result.LastOrDefault());
            foreach (long id in group)
            {
                string prefix = $"@loanStatus{id}.";
                if (Planner.Id(rows?.GetValueOrDefault(prefix + "Person") as string) != id
                    || rows.GetValueOrDefault(prefix + "CanUndo") is not false) continue;
                available[id] = Value(rows.GetValueOrDefault(prefix + Loan)) switch
                {
                    Available => Availability.Available,
                    Refused => Availability.Refused,
                    Unset => Availability.Unset,
                    _ => Availability.Unknown,
                };
            }
        }
        return available;
    }

    // by player: the end date of the early-ended loan already dealt with
    static Dictionary<long, DateTime> Load(string save)
    {
        try
        {
            var path = SaveFiles.For(save, FileName);
            return File.Exists(path) ? JsonSerializer.Deserialize<Dictionary<long, DateTime>>(File.ReadAllText(path)) ?? new() : new();
        }
        catch (Exception error) when (error is JsonException or IOException or UnauthorizedAccessException)
        {
            Log.Error("再貸出の記録：", error);
            return null;
        }
    }

    internal static async Task Daily()
    {
        if (!CanAct || !await Gate.WaitAsync(0)) return;
        try
        {
            var scope = Ctx.Scope;
            if (scope.Save is not string save || scope.Day is not DateTime day || !LoanReview.HasChangeClubHistory(save)) return;
            await LoanReview.Refresh(); // the early returns as of today
            if (scope != Ctx.Scope) return;
            var candidates = LoanReview.ReLoanCandidates();
            if (candidates.Count == 0) return;
            var done = Load(save);
            if (done == null) return;
            foreach (var (id, end) in candidates)
            {
                if (done.TryGetValue(id, out var handled) && handled == end) continue;
                var player = SquadEval.Last.FirstOrDefault(row => row.Id == id);
                if (player == null || Departures.Gone(id)) continue;
                if (!Planner.Has) { Log.Add($"再貸出：{player.Name}：今季の編成計画を読めないため保留"); continue; }
                // the plan's first and second choices are kept for the season
                var place = Planner.Of(id, 0).OrderBy(entry => entry.place).FirstOrDefault();
                string result, reason;
                if (place.slot != null && place.place <= 2)
                    (result, reason) = ("残留", $"今季の編成で{place.slot.Position} {place.place}番手のため再貸出しない");
                else
                {
                    var sent = await MakeAvailable(id, scope);
                    if (sent == null) { Log.Add($"再貸出：{player.Name}：FMの移籍ステータスを確認できないため保留"); continue; }
                    (result, reason) = (sent.Value.Result, "早期復帰。貸出先変更と判断し、今季の編成の2番手以内にいない。" + sent.Value.Reason);
                }
                if (scope != Ctx.Scope) return;
                done[id] = end;
                SaveFiles.WriteText(SaveFiles.For(save, FileName), JsonSerializer.Serialize(done, Game.Json));
                NegotiationLog.Record(save, day, $"loanrelist:{id}", player.Name, LogKind, result, reason);
                Log.Add($"再貸出：{player.Name}：{reason}");
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Log.Error("再貸出：", error);
        }
        finally { Gate.Release(); }
    }

    // null = FM could not be read or did not take it (tried again on a later round)
    internal static async Task<(string Result, string Reason)?> MakeAvailable(long id, (string Save, string Session, DateTime? Day) scope, Func<bool> allowed = null)
    {
        var (head, _) = await Game.Rpc(Read("human", "human.Club"));
        var data = Map(head.FirstOrDefault());
        string manager = data?.GetValueOrDefault("human") as string, club = data?.GetValueOrDefault("human.Club") as string;
        var context = Regex.Match(manager ?? "", @"1198877028:(\d+),");
        long managerId = Planner.Id(manager), clubId = Planner.Id(club);
        if (!context.Success || id <= 0 || managerId <= 0 || clubId <= 0) return null;
        string number = context.Groups[1].Value;
        var (owner, _) = await Game.Rpc(Ref("relisted", $"825307168:28,1198877028:{number},1685218662:{id}"), Read("@relisted.Club"));
        if (Map(owner.LastOrDefault())?.GetValueOrDefault("@relisted.Club") as string != club) return null;

        string session = $"825307168:100,1198877028:{number},1348620377:{managerId},1483434337:{id},1668052322:{clubId}";
        async Task<Dictionary<string, object>> State(string alias)
        {
            var (read, _) = await Game.Rpc(Ref(alias, session), Read($"@{alias}.Person", $"@{alias}.CanUndo",
                $"@{alias}.{Loan}", $"@{alias}.{Transfer}", $"@{alias}.{Loan}OptionsList"));
            return Map(read.LastOrDefault())?.ToDictionary(row => row.Key[(row.Key.IndexOf('.') + 1)..], row => row.Value);
        }
        var before = await State("relist");
        if (before == null || Planner.Id(before.GetValueOrDefault("Person") as string) != id) return null;
        double? current = Value(before.GetValueOrDefault(Loan));
        if (current == Available) return ("掲載済み", "FMで期限付移籍可。貸出先からの打診を待つ");
        if (current == Refused) return ("見送り", "FMで期限付移籍不可の指定あり");
        if (current != Unset || before.GetValueOrDefault("CanUndo") is not false) return null; // a draft in edit is the manager's
        int index = (before.GetValueOrDefault(Loan + "OptionsList") as List<object>)?.FindIndex(option => Value(option) == Available) ?? -1;
        if (index < 0 || scope != Ctx.Scope || !await Ctx.MatchesLiveTeam() || allowed?.Invoke() == false) return null;

        await Game.Rpc(Ref("relist", session), new { op = "hold", path = "@relist." + Loan, timeout = 4 },
            new { op = "set", path = "@relist." + Loan, value = new { @ref = "@relist." + Loan + "OptionsList", index } },
            new { op = "wait", ms = 800 });
        var draft = await State("relistDraft");
        if (draft?.GetValueOrDefault("CanUndo") is not true || Value(draft.GetValueOrDefault(Loan)) != Available
            || Value(draft.GetValueOrDefault(Transfer)) != Value(before.GetValueOrDefault(Transfer))
            || scope != Ctx.Scope || !await Ctx.MatchesLiveTeam() || allowed?.Invoke() == false) return null;
        await Game.Rpc(Ref("relist", session), new { op = "event", id = "0000001D", target = "@relist" },
            new { op = "wait", ms = 800 });
        var after = await State("relistAfter");
        return after?.GetValueOrDefault("CanUndo") is false && Value(after.GetValueOrDefault(Loan)) == Available
            ? ("掲載", "FMで期限付移籍可に変更。貸出先からの打診を待つ")
            : null;
    }
}
