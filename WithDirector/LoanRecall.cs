using System.Text.Json;
using System.Text.RegularExpressions;

namespace WithDirector;

// Recalling a player out on loan, sent the way the player menu sends it: event 0x2C to PersonRecallPlayerFromLoan
// (recorded on a manual recall; sent by this data, Axel Tape back at the club the next day).
// FM changes nothing at once (the loan list and CanHumanTerminateLoan stay as they were), so the request is kept per
// save until a later day shows the return.
internal static class LoanRecall
{
    const string Players = "human.Club.PlayersOutOnLoan";
    const string Jobs = "human.Club.MainTeam.StaffRecruitmentSubGroup.StaffSubGroupJobsData";
    const string FileName = "loan-recalls.json";
    const long Action = 1917875764; // PersonRecallPlayerFromLoan
    const int LoanManagerJob = 86; // NPCa in the menu's record is the club's loan manager
    const int ConfirmDays = 3; // the verified return took one day
    const string LogKind = "レンタル呼び戻し";
    static readonly SemaphoreSlim Gate = new(1, 1);

    internal sealed record Request(DateTime Asked, string Name, string Club);

    static Dictionary<string, object> Map(object value) => value as Dictionary<string, object>;
    static object Read(params string[] paths) => new { op = "read", timeout = 8, paths };
    static IEnumerable<string> References(object value) => (value as List<object>)?.OfType<string>() ?? Enumerable.Empty<string>();

    static long LoanManager(object groups)
        => (groups as List<object>)?.OfType<Dictionary<string, object>>()
            .Where(row => row.GetValueOrDefault("QKws") is double job && (int)job == LoanManagerJob)
            .SelectMany(row => References(row.GetValueOrDefault("prls")))
            .Select(Planner.Id).FirstOrDefault(id => id > 0) ?? 0;

    // The requests still waiting on this save. One dated after today belongs to a game that was reloaded since.
    internal static Dictionary<long, Request> Pending(string save, DateTime day)
    {
        try
        {
            var path = SaveFiles.For(save, FileName);
            if (!File.Exists(path)) return new();
            var all = JsonSerializer.Deserialize<Dictionary<long, Request>>(File.ReadAllText(path)) ?? new();
            return all.Where(row => row.Value != null && row.Value.Asked <= day.Date).ToDictionary(row => row.Key, row => row.Value);
        }
        catch (Exception error) when (error is JsonException or IOException or UnauthorizedAccessException)
        {
            Log.Error("呼び戻しの記録：", error);
            return null;
        }
    }

    static void Keep(string save, Dictionary<long, Request> pending)
        => SaveFiles.WriteText(SaveFiles.For(save, FileName), JsonSerializer.Serialize(pending, Game.Json));

    internal static async Task<string> Send(long id, (string Save, string Session, DateTime? Day) scope)
    {
        if (Game.ReadOnly) return "見るだけモードのため送らない";
        if (!await Gate.WaitAsync(0)) return "呼び戻しを処理中";
        try
        {
            if (!await Ctx.Load() || scope != Ctx.Scope || scope.Save is not string save || scope.Day is not DateTime day)
                return "FMのセーブか日付が変わった。再読み込みが必要";
            var pending = Pending(save, day);
            if (pending == null) return "呼び戻しの記録を読めないため送らない";
            if (pending.ContainsKey(id)) return "呼び戻しは依頼済み。日付が進むと復帰を確認する";

            var (first, _) = await Game.Rpc(Read("human", Players, Jobs));
            var club = Map(first.FirstOrDefault());
            string human = club?.GetValueOrDefault("human") as string;
            string entry = References(club?.GetValueOrDefault(Players)).FirstOrDefault(text => Planner.Id(text) == id);
            if (entry == null) return "FMの貸出一覧にいないため送らない";
            var context = Regex.Match(human ?? "", @"1198877028:(\d+)");
            long humanId = Planner.Id(human), manager = LoanManager(club.GetValueOrDefault(Jobs));
            int bracket = entry.IndexOf('[');
            if (!context.Success || humanId <= 0 || bracket < 0) return "FMの参照を読めないため送らない";

            var (second, _) = await Game.Rpc(new { op = "var", name = "recall", refText = entry[(bracket + 1)..^1] },
                Read("@recall.Name", "@recall.CanHumanTerminateLoan", "@recall.LoanClub.Name"));
            var player = Map(second.LastOrDefault());
            var name = player?.GetValueOrDefault("@recall.Name") as string;
            var loanClub = player?.GetValueOrDefault("@recall.LoanClub.Name") as string;
            if (name == null || loanClub == null) return "FMの貸出情報を読めないため送らない";
            var allowed = player.GetValueOrDefault("@recall.CanHumanTerminateLoan") as bool?;
            if (allowed != true) return allowed == false ? "FMが呼び戻しを不可としている" : "呼び戻しの可否を読めないため送らない";
            // what the menu sends without a loan manager has not been recorded
            if (manager <= 0) return "ローンマネージャーがいないクラブでの呼び戻しは未確認のため送らない";
            if (!await Ctx.Load() || scope != Ctx.Scope) return "FMのセーブか日付が変わった。再読み込みが必要";

            object Ref(long value) => new { newrecord = new Dictionary<string, object> { ["dref"] = value } };
            var data = new { newrecord = new Dictionary<string, object>
            {
                ["dreL"] = new { list = new { @base = new { @ref = "human.Club.MainTeam.StaffScoutList" }, items = new[] { Ref(id) } } },
                ["NPCa"] = Ref(manager), ["recl"] = true, ["Hhum"] = Ref(humanId), ["dref"] = Ref(id), ["wrCo"] = true,
            } };
            // kept before sending: a request that went out must never be sent a second time
            pending[id] = new(day.Date, name, loanClub);
            Keep(save, pending);
            var (sent, _) = await Game.Rpc(
                new { op = "var", name = "action", refText = $"825307168:1,1198877028:{context.Groups[1].Value},1633904996:{Action}" },
                new { op = "event", id = "0000002C", target = "@action", data },
                new { op = "wait", ms = 1000 });
            if (sent.ElementAtOrDefault(1) is not true)
            {
                pending.Remove(id);
                Keep(save, pending);
                return "FMへ呼び戻しを送れなかった";
            }
            var result = "呼び戻しを依頼した。復帰は日付が進んでから確認する";
            NegotiationLog.Record(save, day, $"loanrecall:{id}", name, LogKind, "依頼", $"{loanClub}への貸出を監督の指示で呼び戻し");
            Log.Add($"レンタル：{name}（{loanClub}）：{result}");
            return result;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Log.Error("呼び戻し：", error);
            return "呼び戻しの記録を保存できない";
        }
        finally { Gate.Release(); }
    }

    // On a later day: a requested player gone from the loan list and at the club again has returned.
    // True when a waiting request was settled (the loan list shown is then out of date).
    internal static async Task<bool> Confirm()
    {
        var scope = Ctx.Scope;
        if (Game.ReadOnly || scope.Save is not string save || scope.Day is not DateTime day) return false;
        if (!await Gate.WaitAsync(0)) return false;
        try
        {
            var pending = Pending(save, day);
            var due = pending?.Where(row => row.Value.Asked < day.Date).ToList();
            if (due == null || due.Count == 0) return false;
            var (first, _) = await Game.Rpc(Read("human.Club", Players));
            var values = Map(first.FirstOrDefault());
            string ourClub = values?.GetValueOrDefault("human.Club") as string;
            if (values?.GetValueOrDefault(Players) is not List<object> loans || Planner.Id(ourClub) <= 0) return false;
            var onLoan = References(loans).Select(Planner.Id).ToHashSet();
            var context = Regex.Match(ourClub, @"1198877028:(\d+)").Groups[1].Value;
            bool changed = false;
            foreach (var (id, request) in due)
            {
                string result;
                if (onLoan.Contains(id))
                {
                    if ((day.Date - request.Asked).TotalDays < ConfirmDays) continue;
                    result = "復帰を確認できない（FMではまだ貸出中）";
                }
                else
                {
                    var (read, _) = await Game.Rpc(
                        new { op = "var", name = "back", refText = $"825307168:28,1198877028:{context},1685218662:{id}" },
                        Read("@back.Club"));
                    if (Map(read.LastOrDefault())?.GetValueOrDefault("@back.Club") is not string now) continue;
                    result = Planner.Id(now) == Planner.Id(ourClub) ? "復帰を確認" : "貸出一覧から外れたが、自クラブの所属を確認できない";
                }
                if (scope != Ctx.Scope) return false;
                pending.Remove(id);
                changed = true;
                NegotiationLog.Record(save, day, $"loanrecall:{id}", request.Name, LogKind, result == "復帰を確認" ? "復帰" : "未確認",
                    $"{request.Asked:yyyy/M/d}に依頼した{request.Club}からの呼び戻し：{result}");
                Log.Add($"レンタル：{request.Name}：呼び戻し後の{result}");
            }
            if (changed) Keep(save, pending);
            return changed;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Log.Error("呼び戻しの確認：", error);
            return false;
        }
        finally { Gate.Release(); }
    }
}
