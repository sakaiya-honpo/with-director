namespace WithDirector;

// Pillar 2: the money the DoF may spend, read every day (paths verified, no screen needed).
// Raw numbers are in the save's base currency (GBP); display strings are in the user's currency.
// human.Club.TransferBudget (left), RemainingWageBudget (weekly budget − current wages), CurrentWageSpending,
// CommittedWageSpending (with agreed deals), OverallBalance, ProjectionBalance["AM m"].ptvl (end of this season),
// FfpData.IsPassingFfp, FinancialStatus.DisplayValue, TransferActivity.TransfersInGuaranteedValue / TransfersInWagesValue.
// The guard: no new bid or hire when the transfer budget is gone, the weekly wage room after agreed deals is gone,
// or the club fails FFP. The season-end forecast is shown and logged only: signings are judged by the transfer
// budget.
internal static class Finance
{
    internal sealed class State
    {
        public double TransferBudget, WageRoomNow, WageRoomAfterDeals, Balance, SeasonEndBalance;
        public double? NextTransferBudget; // FM's budget for next season: what instalments have to come out of
        // the weekly wage bill now and after the agreed deals, and the weekly wage budget (for the wage structure log)
        public double WageBill, WageBillAfterDeals, WageBudget;
        public List<(string Season, double Balance)> Projections = new();
        public bool PassingFfp, FfpKnown;
        public string Status;
        public List<string> Warnings = new();
        // every figure the guard uses was read. An unanswered read is not a bad balance sheet: nothing is
        // refused or withdrawn on it, and nothing is spent.
        public bool Known;
        public bool CanSpend => Known && Warnings.Count == 0;
    }

    static double N(Dictionary<string, object> v, string k) => v.GetValueOrDefault(k) is double d ? d : 0;

    internal static async Task<State> Read()
    {
        const string C = "human.Club.";
        var scope = Ctx.Scope;
        if (scope.Save == null) return new() { Warnings = new() { "財政を読むセーブを確認できない" } };
        var (r, _) = await Game.Rpc(new
        {
            op = "read",
            paths = new[]
            {
                C + "MainTeam", C + "TransferBudget", C + "TransferBudgetNextSeason", C + "RemainingWageBudget", C + "CurrentWageSpending", C + "CommittedWageSpending",
                C + "OverallBalance", C + "ProjectionBalance", C + "FfpData.IsPassingFfp", C + "FinancialStatus.DisplayValue",
            },
        });
        var v = r.FirstOrDefault() as Dictionary<string, object> ?? new();
        if (scope != Ctx.Scope || v.GetValueOrDefault(C + "MainTeam") as string != scope.Session)
            return new() { Warnings = new() { "財政のセーブ・チームを照合できない" } };
        var s = new State
        {
            TransferBudget = N(v, C + "TransferBudget"),
            NextTransferBudget = v.GetValueOrDefault(C + "TransferBudgetNextSeason") is double next && double.IsFinite(next) ? next : null,
            WageRoomNow = N(v, C + "RemainingWageBudget"),
            Balance = N(v, C + "OverallBalance"),
            FfpKnown = v.GetValueOrDefault(C + "FfpData.IsPassingFfp") is bool,
            PassingFfp = v.GetValueOrDefault(C + "FfpData.IsPassingFfp") is true,
            Status = v.GetValueOrDefault(C + "FinancialStatus.DisplayValue") as string,
        };
        s.WageRoomAfterDeals = s.WageRoomNow - (N(v, C + "CommittedWageSpending") - N(v, C + "CurrentWageSpending"));
        s.WageBill = N(v, C + "CurrentWageSpending");
        s.WageBillAfterDeals = N(v, C + "CommittedWageSpending");
        s.WageBudget = s.WageRoomNow + s.WageBill;
        if ((v.GetValueOrDefault(C + "ProjectionBalance") as Dictionary<string, object>)?.GetValueOrDefault("AM m") is Dictionary<string, object> pe && pe.GetValueOrDefault("ptvl") is double pb)
            s.SeasonEndBalance = pb;
        if (v.GetValueOrDefault(C + "ProjectionBalance") is Dictionary<string, object> projection)
        {
            foreach (var key in new[] { "AM m", "YJRd", "7VhS" })
            {
                if (projection.GetValueOrDefault(key) is Dictionary<string, object> season
                    && season.GetValueOrDefault("vw s") is string label && !string.IsNullOrWhiteSpace(label)
                    && season.GetValueOrDefault("ptvl") is double balance)
                    s.Projections.Add((label, balance));
            }
        }
        s.Known = new[] { "TransferBudget", "RemainingWageBudget", "CurrentWageSpending", "CommittedWageSpending" }
                .All(key => v.GetValueOrDefault(C + key) is double value && double.IsFinite(value)) && s.FfpKnown;
        if (!s.Known) { s.Warnings.Add("財政を読み取れない"); return s; }
        if (s.TransferBudget <= 0) s.Warnings.Add("移籍予算が残っていない");
        if (s.WageRoomAfterDeals <= 0) s.Warnings.Add("合意済みの分を入れると週給予算に余地がない");
        if (!s.PassingFfp) s.Warnings.Add("FFPを満たしていない");
        return s;
    }

    // a penalty is expected (FM: the club fails FFP): sales and loans then put the finances first as well.
    // Set by the daily refresh.
    static (string Save, string Session, bool Expected) s_penalty;
    internal static bool PenaltyExpected => (s_penalty.Save, s_penalty.Session) == (Ctx.SaveKey, Ctx.SaveSession) && s_penalty.Expected;
    // how far the sale lines come down then
    internal const double PenaltySaleRelief = 0.8;

    internal static async Task<State> Refresh()
    {
        var scope = Ctx.Scope;
        var s = await Read();
        if (scope != Ctx.Scope || scope.Save == null) return s;
        s_penalty = (scope.Save, scope.Session, s.Known && !s.PassingFfp);
        if (!s.Known)
        {
            Log.Add("財政：" + string.Join("、", s.Warnings));
            return s;
        }
        if (PenaltyExpected) Log.Add($"財政：FFPを満たしていない（罰則の見込み）→ 売却の承諾線を{PenaltySaleRelief:0.0}倍に下げ、控え選手の貸出も給与負担が基準以上なら受ける");
        Log.Add($"財政：移籍予算£{s.TransferBudget:N0}、週給 総額£{s.WageBill:N0}（合意分込み£{s.WageBillAfterDeals:N0}）／予算£{s.WageBudget:N0}、余地£{s.WageRoomAfterDeals:N0}/週、今季末£{s.SeasonEndBalance:N0}" + (s.CanSpend ? "" : "　→ 補強は止める：" + string.Join("、", s.Warnings)));
        if (s.Projections.Count > 0)
            Log.Add("FMの期末残高見通し：" + string.Join("、", s.Projections.Select(p => $"{p.Season} £{p.Balance:N0}")));
        return s;
    }
}
