namespace WithDirector;

// One club scope drives the staff, board and transfer-window refreshes.
internal static class ClubContext
{
    internal const int RefreshDays = 7;

    sealed record Identity(string Save, string Session, long Context, long Manager, DateTime CheckedDay);
    sealed record Window(DateTime Start, DateTime End);
    static readonly SemaphoreSlim Gate = new(1, 1);
    static Identity identity;
    static Window window;
    static DateTime? windowChecked, profileChecked;

    static (string Save, string Session, DateTime Day, DateTime? Match)? fixture;
    internal static int? DaysToMatch => fixture is { } read && read.Save == Ctx.SaveKey && read.Session == Ctx.SaveSession
        && read.Day == Ctx.CurrentGameDay ? (read.Match - read.Day)?.Days : null;

    internal static int? DaysToClose
    {
        get
        {
            if (identity == null || (identity.Save, identity.Session) != (Ctx.SaveKey, Ctx.SaveSession)
                || window == null || Ctx.CurrentGameDay is not DateTime today
                || today.Date != identity.CheckedDay || today.Date < window.Start || today.Date > window.End) return null;
            return (window.End - today.Date).Days;
        }
    }

    internal static async Task Refresh(bool force)
    {
        await Gate.WaitAsync();
        try
        {
            var current = await ReadIdentity(force);
            if (current == null) return;
            var scope = Ctx.Scope;
            await RefreshWindow(current, force);
            if (scope != Ctx.Scope) return;
            if (DaysToClose.HasValue && (fixture?.Day != current.CheckedDay || fixture?.Session != scope.Session || fixture?.Save != scope.Save))
            {
                const string team = "human.Club.MainTeam";
                var dates = await Game.Probe(new[] { team, team + ".NextMatchDate", team + ".NextFixture.Date" }, timeout: 2);
                if (scope != Ctx.Scope) return;
                if (dates.GetValueOrDefault(team) as string == scope.Session)
                {
                    var next = dates.Where(row => row.Key != team).Select(row => FmDate.Read(row.Value as string))
                        .Where(date => date >= current.CheckedDay).Min();
                    fixture = (scope.Save, scope.Session, current.CheckedDay, next);
                }
            }
            bool due = force || profileChecked == null || (current.CheckedDay - profileChecked.Value).Days >= RefreshDays;
            if (due) await SdJudgement.Refresh();
            if (scope != Ctx.Scope) return;
            if (due || !BoardPolicy.Loaded)
            {
                await BoardPolicy.Refresh();
                if (scope != Ctx.Scope) return;
                if (BoardPolicy.Loaded) profileChecked = current.CheckedDay;
                else Log.Add("役員会の方針を読めない。読めるまで獲得の送信を止める。");
            }
        }
        finally { Gate.Release(); }
    }

    internal static async Task<bool?> IsWindowOpen(DateTime day)
    {
        await Gate.WaitAsync();
        try
        {
            var current = await ReadIdentity(force: false);
            if (current == null || day.Date != current.CheckedDay) return null;
            var scope = Ctx.Scope;
            await RefreshWindow(current, force: false);
            return scope != Ctx.Scope || window == null ? null : day.Date >= window.Start && day.Date <= window.End;
        }
        finally { Gate.Release(); }
    }

    // the transfer window open on this day, else the next one (FM gives either); null when it cannot be read
    internal static async Task<(DateTime Start, DateTime End)?> WindowFor(DateTime day)
        => await IsWindowOpen(day) != null && window is { } period ? (period.Start, period.End) : null;

    // The first day of the transfer window open on this day; null between windows or when it cannot be read.
    internal static async Task<DateTime?> OpenWindowStart(DateTime day)
        => await IsWindowOpen(day) == true ? window?.Start : null;

    static async Task<Identity> ReadIdentity(bool force)
    {
        var scope = Ctx.Scope;
        if (scope.Save is not string save || scope.Session is not string session || scope.Day is not DateTime date) return null;
        var day = date.Date;
        if (!force && identity is { } known && (known.Save, known.Session, known.CheckedDay) == (save, session, day)) return known;
        var (response, _) = await Game.Rpc(new { op = "read", timeout = 3, paths = new[] { "human" } });
        var human = (response.FirstOrDefault() as Dictionary<string, object>)?.GetValueOrDefault("human") as string;
        long context = OfferPolicy.TransferActivityId(human, "1198877028"), manager = Planner.Id(human);
        if (context <= 0 || context != OfferPolicy.TransferActivityId(session, "1198877028") || manager <= 0 || Ctx.Scope != scope) return null;
        if (identity == null || (identity.Save, identity.Session, identity.Context, identity.Manager) != (save, session, context, manager)
            || day < identity.CheckedDay)
        {
            window = null;
            windowChecked = profileChecked = null;
            SdJudgement.Reset();
            BoardPolicy.Reset();
        }
        identity = new(save, session, context, manager, day);
        return identity;
    }

    static async Task RefreshWindow(Identity current, bool force)
    {
        var day = current.CheckedDay;
        var scope = Ctx.Scope;
        if (!force && windowChecked is DateTime check)
        {
            bool switchedWindow = window != null && check <= window.End && day > window.End;
            int age = (day - check).Days;
            if (age == 0 || window != null && age < RefreshDays && !switchedWindow) return;
        }

        // FM returns the open period or the next one, through the same reference for this manager.
        var (read, _) = await Game.Rpc(new { op = "var", name = "window", refText =
                $"825307168:142,1198877028:{current.Context},1348620377:{current.Manager}" },
            new { op = "read", timeout = 3, paths = new[] { "@window.StartDate", "@window.EndDate" } });
        var fields = read.LastOrDefault() as Dictionary<string, object>;
        if (scope != Ctx.Scope) return;
        windowChecked = day;
        window = FmDate.Read(fields?.GetValueOrDefault("@window.StartDate") as string) is DateTime start
            && FmDate.Read(fields?.GetValueOrDefault("@window.EndDate") as string) is DateTime end
            && start.Date <= end.Date ? new(start.Date, end.Date) : null;
    }
}
