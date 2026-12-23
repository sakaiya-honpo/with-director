using System.Text.Json;

namespace WithDirector;

// A player the SD himself has decided to sell is put on FM's transfer list at FM's market value (roadmap 4-4).
// The list is the last resort:
// only one the club will neither field nor register, after his agent has been asked about
// the market or when the window is closing. A listing the SD made is his own act, not evidence for the next one, and he
// takes it back when its ground is gone. Once per player per window: if the manager takes him off, he stays off.
internal static class SdListing
{
    const string FileName = "sd-listings.json";
    const string OwnFile = "sd-listing-own.json";
    internal const int ClosingDays = 21; // the last three weeks of a window: no time left to wait for an agent

    internal static bool CanAct => !Game.ReadOnly && Settings.Current.autoReject && Settings.Current.finalDecision != "delegate";

    // by player: the start of the window he was listed in
    static Dictionary<long, DateTime> Load(string save)
    {
        try
        {
            var path = SaveFiles.For(save, FileName);
            return File.Exists(path) ? JsonSerializer.Deserialize<Dictionary<long, DateTime>>(File.ReadAllText(path)) ?? new() : new();
        }
        catch (Exception error) when (error is JsonException or IOException or UnauthorizedAccessException)
        {
            Log.Error("掲載の記録：", error);
            return null;
        }
    }

    static void Store<T>(string save, string name, T value)
    {
        try { SaveFiles.WriteText(SaveFiles.For(save, name), JsonSerializer.Serialize(value, Game.Json)); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { Log.Error("掲載の記録：", error); }
    }

    static (string Save, Dictionary<long, double> Rows) s_own;

    // the listings that are the SD's own and still stand: player → the price he asked (0: listed before prices were kept)
    static Dictionary<long, double> Own(string save)
    {
        if (s_own.Save == save && s_own.Rows != null) return s_own.Rows;
        try
        {
            var path = SaveFiles.For(save, OwnFile);
            var rows = File.Exists(path) ? JsonSerializer.Deserialize<Dictionary<long, double>>(File.ReadAllText(path)) ?? new()
                : Load(save)?.Keys.ToDictionary(id => id, _ => 0d);
            if (rows != null) s_own = (save, rows);
            return rows;
        }
        catch (Exception error) when (error is JsonException or IOException or UnauthorizedAccessException)
        {
            Log.Error("掲載の記録：", error);
            return null;
        }
    }

    // on the list because the SD put him there (the manager's own 積極売却 order is the manager's)
    internal static bool ByUs(long id)
        => Ctx.SaveKey is string save && Own(save)?.ContainsKey(id) == true && Settings.Current.SaleStance(id) != SquadEval.StanceSell;

    static void Keep(string save, long id, double? price)
    {
        if (Own(save) is not { } own) return;
        if (price is double asked) own[id] = asked;
        else own.Remove(id);
        Store(save, OwnFile, own);
    }

    // one the club will neither field nor register: over the league list, or wanted out and in none of the planner's seasons
    internal static bool OutOfUse(SquadEval.Player player)
        => player.RegistrationExit || player.SellClass == "積極売却" && Planner.Has && player.Plan.All(slot => slot == null);

    // the manager's own order to sell: he is offered to the clubs without being put on the transfer list
    internal static bool Ordered(long id) => Settings.Current.SaleStance(id) == SquadEval.StanceSell;

    internal static bool MayOffer(SquadEval.Player player) => player.Listed || Ordered(player.Id);

    static async Task<bool> JustJoined(long id, DateTime windowStart)
    {
        var joined = NewSignings.Joined(id) ?? await SaleExecution.Joined(id);
        // pre-agreed signings arrive in the weeks before the window opens
        return joined is DateTime day && day >= windowStart.AddMonths(-1);
    }

    static readonly Dictionary<(string Save, long Id, string Kind), DateTime> s_pushed = new();
    static readonly Dictionary<(string Save, long Id), (DateTime Day, string Why)> s_held = new();
    internal static string MarketingKind(int? days) => days switch
    {
        >= 0 and <= 7 => "買取オプション付きレンタル",
        >= 8 and <= 14 => "買取義務付きレンタル",
        _ => "完全移籍"
    };

    internal static async Task MarketListedLoans()
    {
        if (!CanAct || !Settings.Current.autoListing || !SquadEval.Fresh || ClubContext.DaysToClose is not (>= 0 and <= 14)) return;
        var scope = Ctx.Scope;
        foreach (var player in SquadEval.Last.Where(row => row.Listed && (OutOfUse(row) || Settings.Current.SaleStance(row.Id) == SquadEval.StanceSell)).ToList())
        {
            if (scope != Ctx.Scope) return;
            await Push(player, scope);
        }
    }

    // A listed player, or one the manager wants sold, is offered to the clubs (once a week at most); one the league list cannot hold has his asking
    // price brought down over the last three weeks.
    internal static async Task Push(SquadEval.Player player, (string Save, string Session, DateTime? Day) scope)
    {
        if (!CanAct || scope != Ctx.Scope || scope.Save is not string save || scope.Day is not DateTime day) return;
        if (!MayOffer(player) || Settings.Current.SaleStance(player.Id) == SquadEval.StanceProtect || Departures.Gone(player.Id)
            || LoanReview.StillOnLoan(player.Id) || SquadEval.SaleProtected(player)) return;
        void Note(string kind, string text)
        {
            Log.Add($"{kind}：{player.Name}：{text}");
            NegotiationLog.Record(save, day, $"sdpush:{player.Id}", player.Name, kind, kind, text);
        }
        // why nobody was told of him: each reason once a week
        void Held(string why)
        {
            if (s_held.TryGetValue((save, player.Id), out var told) && told.Why == why && day >= told.Day && (day - told.Day).TotalDays < 7) return;
            s_held[(save, player.Id)] = (day, why);
            Note("売り込みできない", why);
        }
        if (player.Listed && await SaleExecution.AskingPrice(player.Id) is <= 0)
        {
            string priced = await SaleExecution.SetMissingPrice(player.Id, SaleValuation.Value(player), scope);
            if (await SaleExecution.AskingPrice(player.Id) is not > 0) { Held("希望額がなく、入れ直せない。" + priced); return; }
            Note("希望額の設定", priced + "移籍リストに希望額がなかった。");
        }
        if (player.Listed && player.RegistrationExit && RegistrationSlots.DaysLeft is int days && days < ClosingDays
            && await SaleExecution.Reprice(player.Id, SaleValuation.Value(player) * RegistrationSlots.ExitRatio(1, days, SdJudgement.Current.Frugal), scope) is string cut)
        {
            Note("希望額の引き下げ", cut + $"登録の締切まであと{days}日。");
            if (ByUs(player.Id) && await SaleExecution.AskingPrice(player.Id) is double lowered) Keep(save, player.Id, lowered);
        }
        string kind = player.Listed && Settings.Current.autoListing && (OutOfUse(player) || Settings.Current.SaleStance(player.Id) == SquadEval.StanceSell)
            ? MarketingKind(ClubContext.DaysToClose) : "完全移籍";
        var key = (save, player.Id, kind);
        if (scope != Ctx.Scope || s_pushed.TryGetValue(key, out var last) && day >= last && (day - last).TotalDays < 7) return;
        if (kind != "完全移籍")
        {
            double? asking = await SaleExecution.AskingPrice(player.Id);
            if (asking is not > 0 || !double.IsFinite(asking.Value) || scope != Ctx.Scope)
            {
                if (scope == Ctx.Scope) Held("移籍リストの希望額を確認できない。");
                return;
            }
            string result = await SaleExecution.OfferPurchaseLoan(player.Id, kind == "買取義務付きレンタル", asking.Value, scope, automatic: true);
            // the same terms went out in this window already: nothing more to say
            bool before = result.Contains("送信記録"), handled = result.Contains("受理") || result.Contains("送信結果");
            if (handled) Note(kind, $"市場終了まで{ClubContext.DaysToClose}日。{result}");
            else if (!before) Held($"{kind}：{result}");
            if (handled || before) s_pushed[key] = day;
            return;
        }
        string offered = await SaleExecution.Execute(player.Id, offer: true, scope);
        // an offer that did not go out is tried again at the next round
        if (offered.StartsWith("TransferRoomの送信イベント", StringComparison.Ordinal) || offered.StartsWith("TransferRoomへの送信結果", StringComparison.Ordinal))
        {
            s_pushed[key] = day;
            Note("クラブへの売り込み", offered);
        }
        else if (offered != SaleExecution.OfferedLately) Held(offered);
    }

    // Work on registration exits each day near the deadline, even between weekly rounds.
    internal static async Task AdjustRegistrationExits()
    {
        if (!CanAct || !SquadEval.Fresh || RegistrationSlots.DaysLeft is not int days || days >= ClosingDays) return;
        var scope = Ctx.Scope;
        if (scope.Save is null || scope.Day is not DateTime day) return;
        var players = SquadEval.Last.Where(player => player.RegistrationExit
            && Settings.Current.SaleStance(player.Id) != SquadEval.StanceProtect
            && !Departures.Gone(player.Id) && !LoanReview.StillOnLoan(player.Id)
            && !SquadEval.SaleProtected(player)).ToList();
        if (players.Count == 0) return;
        var window = await ClubContext.WindowFor(day);
        if (scope != Ctx.Scope || window is not { } open || day < open.Start || day > open.End) return;
        foreach (var player in players)
        {
            if (scope != Ctx.Scope) return;
            if (!player.Listed)
                await Once(player, open.Start, open.End, "登録枠の調整", scope);
            if (player.Listed) await Push(player, scope);
            if (days > Deadline.FinalDays || !Settings.Current.autoListing || scope != Ctx.Scope) continue;
            var loan = await LoanRelist.MakeAvailable(player.Id, scope);
            if (loan is not { Result: "掲載" } marked || scope != Ctx.Scope) continue;
            Log.Add($"登録枠の調整：{player.Name}：{marked.Reason}（締切まであと{days}日）");
            NegotiationLog.Record(scope.Save, day, $"registration-loan:{player.Id}", player.Name,
                "登録枠の調整", marked.Result, marked.Reason);
        }
    }


    // The SD's own listings looked at again: off the list when the player is one the club uses after all
    internal static async Task Review(DateTime windowStart, (string Save, string Session, DateTime? Day) scope)
    {
        if (!CanAct || scope != Ctx.Scope || scope.Save is not string save || scope.Day is not DateTime day
            || !SquadEval.Fresh || !Planner.Has || Own(save) is not { Count: > 0 } own) return;
        foreach (var player in SquadEval.Last.Where(player => own.ContainsKey(player.Id)).ToList())
        {
            if (scope != Ctx.Scope) return;
            if (!player.Listed) { Keep(save, player.Id, null); continue; } // taken off in FM, or the listing ran out
            if (!ByUs(player.Id) || Departures.Gone(player.Id) || LoanReview.StillOnLoan(player.Id) || player.Level <= 0) continue;
            string why = player.IsLoanIn == true ? "期限付移籍で加入中の選手"
                : player.RequiredGoalkeeper ? "プランナーと負傷状況から必要なGK"
                : await JustJoined(player.Id, windowStart) ? "この移籍期間に加入した選手"
                : !OutOfUse(player) ? $"起用か登録をする選手（SDの方針は{player.SellClass}）" : null;
            if (why == null || scope != Ctx.Scope) continue;
            string result = await SaleExecution.Unlist(player.Id, own[player.Id], scope);
            Log.Add($"SDの判断で掲載を外す：{player.Name}：{result}（{why}）");
            if (result == SaleExecution.PriceChanged) { Keep(save, player.Id, null); continue; } // the manager's listing now
            if (result != SaleExecution.Unlisted) continue;
            Keep(save, player.Id, null);
            if (Load(save) is { } done && done.Remove(player.Id)) Store(save, FileName, done);
            player.Listed = player.ListedBySd = false;
            NegotiationLog.Record(save, day, $"sdlisting:{player.Id}", player.Name, "移籍リスト掲載", "掲載を外した", why);
        }
    }

    internal static async Task Once(SquadEval.Player player, DateTime windowStart, DateTime windowEnd, string why,
        (string Save, string Session, DateTime? Day) scope)
    {
        if (!CanAct || !Settings.Current.autoListing || scope != Ctx.Scope || scope.Day is not DateTime day || scope.Save == null) return;
        if (player.Listed || !OutOfUse(player)
            || Settings.Current.SaleStance(player.Id) == SquadEval.StanceProtect || Departures.Gone(player.Id)
            || LoanReview.StillOnLoan(player.Id) || SquadEval.SaleProtected(player)) return;
        // nothing to gain from one who leaves for nothing within weeks
        if (ContractRadar.End(player) is DateTime end && end <= day.AddMonths(1)) return;
        // the last resort: his agent is given time to find a club first, unless the window is closing
        bool closing = (windowEnd - day).TotalDays <= ClosingDays;
        if (!closing && !SaleAgents.Waited(player.Id, windowStart, day)) return;
        var done = Load(scope.Save);
        if (done == null || done.TryGetValue(player.Id, out var listed) && listed == windowStart) return;
        if (await JustJoined(player.Id, windowStart) || scope != Ctx.Scope) return;
        string result = await SaleExecution.Execute(player.Id, offer: false, scope, automaticListing: true);
        bool made = result.StartsWith("移籍リストに掲載", StringComparison.Ordinal);
        string ground = why + (player.Why.Count > 0 ? $"（{string.Join("、", player.Why)}）" : "")
            + (closing ? "。移籍期間の終わりが近い" : "。代理人に確認しても移籍先が決まらない");
        Log.Add($"SDの判断で掲載：{player.Name}：{result}" + (made ? ground : ""));
        if (!made && !result.StartsWith("掲載済み", StringComparison.Ordinal)) return;
        done[player.Id] = windowStart;
        Store(scope.Save, FileName, done);
        if (made) Keep(scope.Save, player.Id, await SaleExecution.AskingPrice(player.Id) ?? 0);
        player.Listed = true;
        player.ListedBySd = made;
        NegotiationLog.Record(scope.Save, day, $"sdlisting:{player.Id}", player.Name, "移籍リスト掲載", "掲載", ground + "。" + result);
    }
}
