using System.Globalization;

namespace WithDirector;

// 契約満了の先回り (roadmap 4-4): everyone whose contract ends within a year is given a course twelve and six
// months out (extend, sell, let it run out, or watch), so that nobody leaves for nothing without a decision.
internal static class ContractRadar
{
    internal const string Extend = "延長", ExtendWaiting = "延長（許可待ち）", Sell = "売却", RunOut = "満了で放出", Watch = "様子見";
    internal const string Year = "満了1年以内", HalfYear = "満了6か月以内";
    const string LogKind = "契約の期限";

    internal sealed record Item(long Id, string Name, string Stage, string Course, string Reason, DateTime End);

    static (string Save, string Session, List<Item> Items) s_last;

    internal static IReadOnlyList<Item> Last
        // between the rounds a renewed contract or a player gone drops out by itself
        => HasRead ? s_last.Items.Where(item => !Departures.Gone(item.Id)
            && (SquadEval.Find(item.Id) is not { } player || End(player) is not DateTime end || end == item.End)).ToList() : Array.Empty<Item>();

    internal static bool HasRead => (s_last.Save, s_last.Session) == (Ctx.SaveKey, Ctx.SaveSession) && s_last.Items != null;

    internal static DateTime? End(SquadEval.Player player)
        => DateTime.TryParseExact(player.ContractEnd, "d/M/yyyy", CultureInfo.InvariantCulture, DateTimeStyles.None, out var end) ? end : null;

    internal static string Stage(DateTime? end, DateTime today)
        => end is not DateTime day || day < today.Date ? null
            : day <= today.Date.AddMonths(6) ? HalfYear : day <= today.Date.AddYears(1) ? Year : null;

    // the manager's 許可 renews him whatever the SD judged (監督ボタン＞プランナー＞SD)
    internal static bool Renewing(SquadEval.Player player) => player.Contract != null
        && (player.Contract.StartsWith("延長する", StringComparison.Ordinal) || player.Contract.StartsWith("短期で延長", StringComparison.Ordinal)
            || Settings.Current.RenewalPermitted(player.Id));

    internal static bool NotRenewing(SquadEval.Player player) => player.Contract?.StartsWith("延長しない", StringComparison.Ordinal) == true
        && !Settings.Current.RenewalPermitted(player.Id);

    // the sale class once the contract runs short and the SD does not renew: what he fetches now is all the club gets
    internal static void ApplySaleClass(SquadEval.Player player, DateTime today)
    {
        if (Stage(End(player), today) is not string stage || !NotRenewing(player)) return;
        string current = player.AutoSellClass ?? player.SellClass;
        string wanted = stage == HalfYear ? "積極売却" : current is "高額なら売却" or "非売却" ? "売却推奨" : current;
        if (wanted == current) return;
        if (player.AutoSellClass != null) player.AutoSellClass = wanted;
        else player.SellClass = wanted;
        string why = $"{stage}で延長しない：移籍金を得られるうちに売る";
        if (!player.Why.Contains(why)) player.Why.Add(why);
    }

    static (string Course, string Reason) Decide(SquadEval.Player player, string stage, DateTime end, DateTime today,
        (DateTime Start, DateTime End)? window)
    {
        string judgement = $"SDの判断：{player.Contract ?? "延長評価を確認中"}";
        if (Renewing(player))
        {
            if (!Settings.Current.RenewalPermitted(player.Id))
                return (ExtendWaiting, $"{judgement}。自チーム画面の「許可する」で交渉を始める");
            // the manager's order over the SD's 「延長しない」: said as such, not as the SD's judgement
            if (player.Contract.StartsWith("延長しない", StringComparison.Ordinal))
            {
                string sdWhy = player.Contract.IndexOf('（') is int open and >= 0 && player.Contract.EndsWith('）')
                    ? player.Contract[(open + 1)..^1] : null;
                judgement = "監督の延長許可で延長する" + (sdWhy != null ? $"。SDの見立て：{sdWhy}" : "");
            }
            bool tried = Settings.Current.renewalTriedBySave.TryGetValue(Ctx.SaveKey, out var days) && days.ContainsKey(player.Id.ToString());
            return (Extend, ContractRenewals.PromptReview(player, today)
                ? $"{judgement}。許可済み、{(tried ? $"前回の交渉から{ContractRenewals.RetryDays(player)}日後に再確認" : "次の確認時に交渉")}"
                : $"{judgement}。許可済み、3か月に1回交渉する");
        }
        if (NotRenewing(player))
        {
            if (SquadContinuity.Retain(player, today) is string retain) return (RunOut, retain);
            if (player.RequiredGoalkeeper)
                return (RunOut, $"{judgement}。プランナーと負傷状況から必要なGKとして残す");
            if (Settings.Current.SaleStance(player.Id) == SquadEval.StanceProtect)
                return (RunOut, $"{judgement}。監督が売却不可に指定しているため満了まで残す");
            if (window is { } period && period.Start <= today && today <= period.End)
                return (Sell, stage == HalfYear ? $"{judgement}。移籍金を得る最後の機会、安くても売る" : $"{judgement}。今の移籍期間で売る");
            if (window is { } next && next.Start > today && next.Start < end)
                return (Sell, $"{judgement}。次の移籍期間（{next.Start:yyyy/M/d}から）で売る");
            return window == null ? (Sell, $"{judgement}。移籍期間を確認して売る")
                : (RunOut, $"{judgement}。満了までに移籍期間がない");
        }
        return (Watch, stage == Year ? $"{judgement}。満了6か月前に延長か放出を決める" : judgement);
    }

    // courses only: whom to put on the transfer list is the window plan's business (the last resort, SdListing)
    internal static async Task Daily()
    {
        var scope = Ctx.Scope;
        if (scope.Save is not string save || scope.Day is not DateTime today || !SquadEval.Fresh) return;
        var window = await ClubContext.WindowFor(today);
        if (scope != Ctx.Scope) return;
        // a player here on loan has a contract with his own club
        var players = SquadEval.Last.Where(player => player.Id > 0 && !Departures.Gone(player.Id) && !LoanReview.StillOnLoan(player.Id)
            && player.IsLoanIn == false).ToList();
        var items = new List<Item>();
        foreach (var player in players)
        {
            if (End(player) is not DateTime end || Stage(end, today) is not string stage) continue;
            var (course, reason) = Decide(player, stage, end, today, window);
            items.Add(new(player.Id, player.Name, stage, course, reason, end));
        }
        items = items.OrderBy(item => item.End).ThenBy(item => item.Name).ToList();
        s_last = (save, scope.Session, items);
        foreach (var item in items)
            NegotiationLog.Record(save, today, $"expiry:{item.Id}", item.Name, LogKind, item.Course,
                $"{item.Stage}（{item.End:yyyy/M/d}）。{item.Reason}");
        Log.Add(items.Count == 0 ? "契約の期限：満了1年以内の選手はいない"
            : $"契約の期限：満了1年以内{items.Count}人（{string.Join("、", items.Select(item => $"{item.Name} {item.Course}"))}）");
    }
}
