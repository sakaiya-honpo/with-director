namespace WithDirector;

// FM's 「進行」 as a switch: while it is on,
// the next day is sent once the app has done this day's work and looked at FM once more. When FM will not move on (a
// required task, a match), the switch stays on and nothing more is sent until FM's task changes or the date moves.
internal sealed partial class MainForm
{
    const int AdvanceTries = 3, AdvanceRetrySeconds = 60;

    bool _autoAdvance;
    (string Club, string Team, string Session) _autoAdvanceFor;
    // the day FM did not move on from, what it was showing then, and when
    (DateTime Day, string Task, DateTime At)? _advanceBlocked;
    int _advanceFailures;
    AdvanceRequest _starterDeadlinePause;

    bool PauseForUnfilledStarters(AdvanceRequest request)
    {
        if (Deadline.PlanningDays is not (>= 0 and <= 1) || _starterDeadlinePause == request) return false;
        var gaps = Deadline.StarterGapPlaces();
        if (gaps.Count == 0) return false;
        _starterDeadlinePause = request;
        var details = gaps.OrderBy(gap => WindowPlan.Order(gap.Group)).Select(gap =>
        {
            var (group, side) = gap;
            var cover = SquadEval.Hands(group).Where(row => row.IsInjured == false && (side == null || SquadEval.MatchesSide(side, row.Position)) && RegistrationSlots.AvailableCover(row.Id, row.Age))
                .OrderByDescending(row => row.Level).FirstOrDefault();
            var deals = Negotiation.Deals.Where(row => row.Group == group && SquadEval.SamePlace(row.Side, side) && (row.Active || row.Status == "合意"))
                .Select(row => $"{row.Player} {row.LastHoldReport ?? row.ContractOfferState ?? row.Status}");
            return $"{SquadEval.PlaceName(group, side)}：{string.Join("、", deals.DefaultIfEmpty("完全移籍の進行案件なし"))}、先発ローン{(LoanBids.OpenStarter(group, side) ? "進行中" : "未確保")}、登録できる内部候補 {cover?.Name ?? "未確認"}";
        });
        StopAdvance($"補強期限まで{Deadline.PlanningDays}日。先発未確保。{string.Join(" ／ ", details)}。現有戦力で進む場合は進行ボタンで再開");
        return true;
    }

    async Task ToggleAdvance()
    {
        if (_autoAdvance) { StopAdvance("自動進行：オフ"); return; }
        if (_advanceWindow is not { } window || Game.ReadOnly) return;
        _autoAdvance = true;
        _autoAdvanceFor = (window.Club, window.Team, window.Session);
        _advanceBlocked = null;
        _advanceFailures = 0;
        _advanceRequested = window;
        _advanceResult = null;
        Log.Add("自動進行：オン");
        UpdateAdvanceButton();
        if (!_busy && !_loadingTargets) await RefreshAll(force: !_advanceDayReady);
    }

    void StopAdvance(string why)
    {
        _autoAdvance = false;
        _advanceRequested = null;
        _advanceBlocked = null;
        _advanceResult = why;
        Log.Add(why);
        UpdateAdvanceButton();
    }

    // After a pass between days (the replies FM gave since the day's work are dealt with): ask for the next day.
    async Task QueueNextAdvance()
    {
        if (!_autoAdvance || _advanceRequested != null || _advanceSending || _loadingTargets
            || _advanceWindow is not { } window) return;
        if ((window.Club, window.Team, window.Session) != _autoAdvanceFor)
        {
            StopAdvance("セーブか担当チームが変わったため、自動進行を停止");
            return;
        }
        if (!_advanceDayReady) { _lastDay = null; return; } // the day's work was cut short: it is done again first
        if (_advanceBlocked is { } blocked && blocked.Day == window.Day)
        {
            if (blocked.Task is { } task)
            {
                var (read, now) = await Inbox.RequiredTask();
                if (!read || now == task) return;
            }
            else if ((DateTime.UtcNow - blocked.At).TotalSeconds < AdvanceRetrySeconds) return;
        }
        if (!_autoAdvance) return;
        _advanceBlocked = null;
        _advanceRequested = window;
        UpdateAdvanceButton();
    }

    async Task AfterAdvance(DateTime day, bool moved)
    {
        if (moved)
        {
            _advanceDayReady = false; // the new day's work comes before another 進行
            _advanceFailures = 0;
            return;
        }
        if (!_autoAdvance) return;
        var (read, task) = await Inbox.RequiredTask();
        if (!_autoAdvance) return;
        if (read && task != null)
        {
            _advanceBlocked = (day, task, DateTime.UtcNow);
            if ((await Inbox.Recent()).Any(item => (Negotiation.OwnedReply(item) || Negotiation.OwnedLoanBack(item)) && _advanceResult?.Contains(item.ToString()) == true))
            {
                OfferPolicy.Recheck();
                _advanceResult += "。SDが自動返答を確認中（処理後に進行再開）";
            }
            else _advanceResult += "。自動進行はオンのまま待機（FMで対応されたら続ける）";
        }
        else if (++_advanceFailures < AdvanceTries)
        {
            _advanceBlocked = (day, null, DateTime.UtcNow);
            _advanceResult += $"。{AdvanceRetrySeconds}秒後にもう一度進める";
        }
        else
        {
            StopAdvance($"{_advanceResult}。{AdvanceTries}回進まないため、自動進行を停止");
            return;
        }
        Log.Add(_advanceResult);
    }
}
