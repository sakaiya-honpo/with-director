using System.Globalization;
using System.Text.RegularExpressions;

namespace WithDirector;

internal static partial class ContractRenewals
{
    const string SquadList = Ctx.RosterPath;
    static readonly Regex ContextId = new(@"1198877028:(\d+)(?=,|\])");

    internal sealed record Row(SquadEval.Player Player, DateTime End, bool Renew);

    // N/A is ambiguous. Only reuse a recently expired, dated contract from the
    // same player's expiry log, with permission. Never change the roster's raw FM value.
    internal static DateTime? ExpiredBaseline(string value, string name, DateTime today,
        bool permitted, bool? loanIn, DateTime? observed, string previousName, string reason)
    {
        if (value != "N/A" || !permitted || loanIn != false || observed is not DateTime on || on > today
            || string.IsNullOrWhiteSpace(name) || previousName != name) return null;
        var match = Regex.Match(reason ?? "", @"^満了(?:6か月|1年)以内（(\d{4}/\d{1,2}/\d{1,2})）");
        return DateTime.TryParseExact(match.Groups[1].Value, "yyyy/M/d", CultureInfo.InvariantCulture,
            DateTimeStyles.None, out var end) && on <= end && (today - end).TotalDays is >= 0 and <= 90 ? end : null;
    }

    internal static DateTime? RenewalEnd(SquadEval.Player p)
    {
        if (ContractRadar.End(p) is DateTime known) return known;
        if (p.ContractEnd != "N/A" || Ctx.SaveKey is not string save || Ctx.CurrentGameDay is not DateTime today
            || !Settings.Current.RenewalPermitted(p.Id)) return null;
        var prior = NegotiationLog.Find(save, $"expiry:{p.Id}");
        return ExpiredBaseline(p.ContractEnd, p.Name, today, true, p.IsLoanIn, prior?.Day, prior?.Player, prior?.Reason);
    }

    internal static bool PromptReview(SquadEval.Player p, DateTime today)
        => p.WantsNewContract || RenewalEnd(p) is DateTime end && end <= today.AddMonths(6);

    internal static int RetryDays(SquadEval.Player p)
        => p.WantsNewContract || p.ContractEnd == "N/A" ? DemandRetryDays : Math.Max(1, Settings.Current.offerRetryDays);

    internal static List<Row> Plan(IEnumerable<SquadEval.Player> squad)
    {
        var rows = new List<Row>();
        foreach (var player in squad)
        {
            if (player.Contract == null || player.Id <= 0
                || RenewalEnd(player) is not DateTime end)
                continue;

            // the manager's 許可 is an order to renew, over the SD's 「延長しない」 (監督ボタン＞プランナー＞SD;)
            bool renew = player.Contract.StartsWith("延長する", StringComparison.Ordinal)
                || player.Contract.StartsWith("短期で延長", StringComparison.Ordinal)
                || Settings.Current.RenewalPermitted(player.Id);
            rows.Add(new Row(player, end, renew));
        }
        return rows.OrderByDescending(row => row.Renew).ThenBy(row => row.End)
            .ThenByDescending(row => row.Player.Level).ToList();
    }

    sealed record Session(string Player, string Reference, string Context, long Manager)
    {
        public string RolePromiseGroup { get; init; } // the position he is signed for: its promise the SD may take on
    }
    sealed record AddOn(string Reference, string Name, string Display, double? Cash, bool Unlocked);
    sealed record ActionButton(string Label, int Index, uint Event);
    sealed record Draft(double? Wage, string WageText, string Term, string Loyalty, string AgentFee,
        double? Patience, bool? WageUnlocked, List<ActionButton> Buttons, List<AddOn> AddOns, bool HasAddOns,
        double? EndDateCode, double? LoyaltyGbp, double? AgentFeeGbp)
    {
        public bool EndUnlocked { get; init; }
        public bool LengthWarning { get; init; }
    }

    // who is in the first team right now (the squad review is only weekly); null if FM did not answer
    internal static async Task<HashSet<long>> SquadIds()
    {
        var (result, _) = await Game.Rpc(new { op = "read", timeout = 3, paths = new[] { SquadList, "human.Club.MainTeam" } });
        var values = result.FirstOrDefault() as Dictionary<string, object>;
        return Ctx.ReadRoster(values?.GetValueOrDefault(SquadList), values?.GetValueOrDefault("human.Club.MainTeam") as string)
            ?.Select(row => Planner.Id(row.Reference)).ToHashSet();
    }

    static async Task<Session> Resolve(long playerId)
    {
        var (identity, _) = await Game.Rpc(new { op = "read", timeout = 5, paths = new[] { "human", "human.Club", SquadList, "human.Club.MainTeam" } });
        var values = identity.FirstOrDefault() as Dictionary<string, object>;
        var manager = values?.GetValueOrDefault("human") as string;
        var club = values?.GetValueOrDefault("human.Club") as string;
        var squad = Ctx.ReadRoster(values?.GetValueOrDefault(SquadList), values?.GetValueOrDefault("human.Club.MainTeam") as string);
        string player = squad?.Select(row => row.Reference).FirstOrDefault(reference => Planner.Id(reference) == playerId)
            ?? YouthEval.ReferenceOf(playerId); // a youth player: checked against this load below
        var context = ContextId.Match(player ?? "");
        long managerId = Planner.Id(manager), clubId = Planner.Id(club);
        if (!context.Success || managerId == 0 || clubId == 0
            || ContextId.Match(manager ?? "").Value != context.Value || ContextId.Match(club ?? "").Value != context.Value)
            return null;

        return new(ReferenceText(player),
            $"825307168:20,1130527075:{clubId},1198877028:{context.Groups[1].Value},1348620377:{managerId},1348825715:{playerId}", context.Groups[1].Value, managerId);
    }

    internal const string Offered = "正式提示済み・本人返答待ち", Signed = "延長成立";

    // FM's day moved on (or another save was loaded) while the talks were being prepared: no fault, taken up the next day
    internal const string CutShort = "中断", CutShortReason = "確認の途中でFMの日付かセーブが変わったため中断。次の日に続ける。";
    // asking the agent again keeps to its own interval (AgentInquiries), so a daily try only reads his answer
    internal const string AnswerUnread = "ERROR 代理人の回答を取得できない。未提示。";
    internal const string TermsUnread = "ERROR 現契約の週給・満了日を確認できない。未提示。";

    // the last try stopped before any terms went out: it is not left for the weekly round or the retry wait
    internal static bool StoppedEarly(NegotiationLog.Entry last) => last?.Result == CutShort
        || last?.Reason is TermsUnread or AnswerUnread or "ERROR 現契約の週給・満了日またはセーブを確認できない。未提示。"
            or "クラブか日付が変わった。提案を読み直す。" or "FMのセーブが変わった。提案を読み直す。"
            or "延長候補かSDの理由が変わった。提案を読み直す。";
    internal sealed record RenewalState(DateTime Current, DateTime? Offer, string Wage, bool CanOffer)
    {
        public string Pending => FormattableString.Invariant($"{Offered}（現満了 {Current:d/M/yyyy} → 提示 {Offer:d/M/yyyy}、週給 {Wage}）");
    }

    // FM supplies a ContractReference even when there is no offer. Its expiry and wage are then N/A.
    internal static async Task<RenewalState> ReadRenewalState(long id)
    {
        var scope = Ctx.Scope;
        var person = ReferenceText(Ctx.RosterReference(id) ?? YouthEval.ReferenceOf(id));
        if (person == null || scope.Save == null) return null;
        const string offer = "@rp.ContextTeamContractOfferContract";
        var (reply, _) = await Game.Rpc(Var("team", "human.Club.MainTeam"), Ref("rp", person),
            Read(4, "@rp", "human.Club", "@rp.Club", "@rp.ContractClub", "@rp.FullContract.EndDateShortText", offer, offer + ".EndDateShortText",
                offer + ".Wage.DisplayValue", "@rp.CanBeOfferedContract"));
        var data = Map(reply.LastOrDefault());
        if (scope != Ctx.Scope || Planner.Id(Field(data, "@rp") as string) != id
            || Field(data, offer) is not string link || !link.Contains($"1348825715:{id},")
            || !link.EndsWith($"1769566810:{Ctx.CurrentTeam}]", StringComparison.Ordinal)
            || Field(data, "@rp.CanBeOfferedContract") is not bool canOffer) return null;
        string rawEnd = Field(data, "@rp.FullContract.EndDateShortText") as string;
        if (!DateTime.TryParseExact(rawEnd, "d/M/yyyy", CultureInfo.InvariantCulture, DateTimeStyles.None, out var current))
        {
            long club = Planner.Id(Field(data, "human.Club") as string);
            if (rawEnd != "N/A" || club <= 0 || Planner.Id(Field(data, "@rp.Club") as string) != club
                || Planner.Id(Field(data, "@rp.ContractClub") as string) != club
                || SquadEval.Last.FirstOrDefault(p => p.Id == id) is not { ContractEnd: "N/A" } player
                || RenewalEnd(player) is not DateTime prior) return null;
            current = prior;
        }
        string expiry = Field(data, offer + ".EndDateShortText") as string;
        string wage = Field(data, offer + ".Wage.DisplayValue") as string;
        if (expiry == "N/A" && wage == "N/A") return new(current, null, null, canOffer);
        if (!DateTime.TryParseExact(expiry, "d/M/yyyy", CultureInfo.InvariantCulture, DateTimeStyles.None, out var end)
            || string.IsNullOrWhiteSpace(wage) || wage == "N/A") return null;
        return new(current, end, wage, canOffer);
    }

    static readonly Dictionary<long, RenewalState> observed = new();
    static (string Save, string Session, DateTime? Day) observedScope;
    static readonly SemaphoreSlim statusGate = new(1, 1);

    internal static string DisplayState(NegotiationLog.Entry last, bool permitted, bool refused,
        bool checkedFm, RenewalState live)
    {
        if (checkedFm && live == null) return "ERROR（FM読取失敗）";
        if (live?.Offer > live?.Current) return Offered;
        if (last?.Result == Offered && checkedFm)
            return Extended(last, live) ? Signed : "ERROR（提示消失・延長未確認）";
        if (last?.Result is Offered or Signed or "条件不適合") return last.Result;
        if (permitted && StoppedEarly(last) && (live == null || live.CanOffer && live.Offer == null)) return "中断・次の日に再開";
        if (last?.Result == "ERROR") return "ERROR（直近の交渉）";
        if (refused) return "本人拒否。間隔をあけて聞き直す";
        if (last?.Result == "旧記録" && !checkedFm) return "旧記録・FM未照合";
        if (live?.Offer != null) return "ERROR（提示期間を要確認）";
        if (!permitted) return "許可なし";
        if (live != null) return live.CanOffer ? "未提示・交渉可能" : "未提示・FMで交渉不可";
        return "交渉する";
    }

    static bool Extended(NegotiationLog.Entry last, RenewalState live)
    {
        var old = Regex.Match(last.Reason ?? "", @"現満了 (\d+/\d+/\d+)");
        return DateTime.TryParseExact(old.Groups[1].Value, "d/M/yyyy", CultureInfo.InvariantCulture,
            DateTimeStyles.None, out var before) && live.Current > before;
    }

    internal static string Status(long id, NegotiationLog.Entry last, bool permitted, bool refused)
    {
        RenewalState live = null;
        bool read = observedScope == Ctx.Scope && observed.TryGetValue(id, out live);
        return DisplayState(last, permitted, refused, read, live);
    }

    internal static RenewalState Observed(long id) => observedScope == Ctx.Scope ? observed.GetValueOrDefault(id) : null;

    internal static void InvalidateStatus(long id) => observed.Remove(id);

    internal static async Task RefreshRenewalOffers(bool displayOnly = false)
    {
        await statusGate.WaitAsync();
        try { await ReadRenewalOffers(displayOnly); }
        finally { statusGate.Release(); }
    }

    static async Task ReadRenewalOffers(bool displayOnly)
    {
        var scope = Ctx.Scope;
        if (scope.Save == null || scope.Day == null) return;
        if (observedScope != scope) { observed.Clear(); observedScope = scope; }
        foreach (var p in SquadEval.Last.Where(p => p.Id > 0).ToArray())
        {
            string key = $"renewal:{p.Id}";
            var last = NegotiationLog.Find(scope.Save, key);
            bool pending = last?.Result == Offered && last.Day <= scope.Day;
            if (!pending && !Settings.Current.RenewalPermitted(p.Id) && last?.Result is not ("旧記録" or "ERROR")) continue;
            RenewalState live = null;
            try { live = await ReadRenewalState(p.Id); }
            catch (Exception ex) { Log.Error($"延長 {p.Name}：ERROR ", ex); }
            if (scope != Ctx.Scope) return;
            observed[p.Id] = live;
            if (live == null)
            {
                Log.Add($"延長 {p.Name}：ERROR 提示契約の読取失敗。");
                continue;
            }
            if (displayOnly || Game.ReadOnly) continue;
            string state, reason;
            if (live.Offer > live.Current)
            {
                state = Offered;
                reason = live.Pending;
            }
            else if (pending)
            {
                if (Extended(last, live))
                {
                    state = Signed;
                    reason = $"FM現契約の満了日 {live.Current:d/M/yyyy}";
                }
                else
                {
                    state = "ERROR";
                    reason = $"ERROR 提示契約が消えたが現満了 {live.Current:d/M/yyyy}。延長成立を確認できない。";
                }
            }
            else continue;
            if (last?.Result == state && last.Reason == reason) continue;
            NegotiationLog.Record(scope.Save, scope.Day, key, p.Name, "契約延長", state, reason);
            Log.Add($"延長 {p.Name}：{reason}");
        }
    }

    internal static async Task<bool> CurrentTermsReady(long playerId)
    {
        var scope = Ctx.Scope;
        var session = await Resolve(playerId);
        if (session?.Player == null) return false;
        for (int attempt = 0; attempt < 2; attempt++)
        {
            var (read, _) = await Game.Rpc(Ref("renewTerms", session.Player),
                Read(3, "@renewTerms", "@renewTerms.FullContract.Wage", "@renewTerms.FullContract.EndDateShortText"));
            var fields = Map(read.LastOrDefault());
            if (scope != Ctx.Scope) return false;
            if (Planner.Id(Field(fields, "@renewTerms") as string) == playerId
                && Field(Map(Field(fields, "@renewTerms.FullContract.Wage")), "qvJ5") is double wage && wage >= 0
                && Field(fields, "@renewTerms.FullContract.EndDateShortText") is string date && !string.IsNullOrWhiteSpace(date)) return true;
        }
        return false;
    }

    static string ReferenceText(string value)
    {
        int first = value?.IndexOf('[') ?? -1;
        return first >= 0 && value.EndsWith("]", StringComparison.Ordinal) ? value[(first + 1)..^1] : null;
    }

    static Dictionary<string, object> Map(object value) => value as Dictionary<string, object>;
    static object Field(Dictionary<string, object> values, string key) => values?.GetValueOrDefault(key);
    static string Display(object value) => Field(Map(value), "qvJ6") as string;
    static List<object> List(object value) => value as List<object>;

    static object Var(string name, string path) => new { op = "var", name, path };
    static object Ref(string name, string refText) => new { op = "var", name, refText };
    static object Read(int timeout, params string[] paths) => new { op = "read", timeout, paths };

    static List<ActionButton> ReadButtons(object value)
    {
        var npc = Map(value);
        var actions = List(Field(Map(Field(npc, "acti")), "Wqt6"));
        var buttons = new List<ActionButton>();
        for (int i = 0; actions != null && i < actions.Count; i++)
        {
            var action = Map(actions[i]);
            if (Field(action, "9hWl") is string label && Field(action, "even") is double id && id > 0 && id <= uint.MaxValue)
                buttons.Add(new(label, i, (uint)id));
        }
        return buttons;
    }

    static async Task<Draft> ReadDraft(Session session)
    {
        var scope = Ctx.Scope;
        var draft = await ReadDraftOnce(session);
        if (draft.Buttons.Any(button => button.Label == "会話を終了")
            || draft.Wage > 0 && draft.EndDateCode.HasValue && draft.HasAddOns && draft.Buttons.Count > 0) return draft;
        await Task.Delay(350);
        return scope == Ctx.Scope ? await ReadDraftOnce(session) : draft;
    }

    static async Task<Draft> ReadDraftOnce(Session session)
    {
        var (result, _) = await Game.Rpc(
            Ref("renewal", session.Reference),
            Read(5, "@renewal.Wage", "@renewal.EndDate", "@renewal.SpeakTo"),
            Var("renewalSpeak", "@renewal.SpeakTo"),
            Var("renewalActions", "@renewalSpeak.Actions"),
            Read(4, "@renewalActions.PrimaryNpcWithActions"));
        var (details, _) = await Game.Rpc(Ref("renewal", session.Reference),
            Read(4, "@renewal.AddOnList", "@renewal.LoyaltyBonus", "@renewal.AgentFee",
                "@renewal.NegotiationPatience", "@renewal.WeeklyWageLockStatus",
                "@renewal.EndDateLockStatus", "@renewal.HasContractLengthRulesWarning"));
        var terms = Map(result.ElementAtOrDefault(1));
        var extra = Map(details.LastOrDefault());
        var buttons = ReadButtons(Field(Map(result.ElementAtOrDefault(4)), "@renewalActions.PrimaryNpcWithActions"));

        var addOns = new List<AddOn>();
        var refs = List(Field(extra, "@renewal.AddOnList"));
        if (refs != null)
        {
            foreach (var item in refs.OfType<string>().Distinct())
            {
                string reference = ReferenceText(item);
                if (reference == null) continue;
                var (read, _) = await Game.Rpc(Ref("renewalAddOn", reference),
                    Read(3, "@renewalAddOn.Name", "@renewalAddOn.AddOnCashValue", "@renewalAddOn.AddOnNumericValue",
                        "@renewalAddOn.AddOnLockStatus"));
                var values = Map(read.LastOrDefault());
                if (Field(values, "@renewalAddOn.Name") is not string name) continue;
                object cash = Field(values, "@renewalAddOn.AddOnCashValue");
                var numeric = Field(values, "@renewalAddOn.AddOnNumericValue");
                addOns.Add(new(reference, name, Display(cash) ?? Display(numeric), Field(Map(cash), "ptvl") as double?,
                    Field(values, "@renewalAddOn.AddOnLockStatus") is double status && status == 0));
            }
        }
        object wage = Field(terms, "@renewal.Wage");
        return new(Field(Map(wage), "ptvl") as double?, Display(wage), Display(Field(terms, "@renewal.EndDate")),
            Display(Field(extra, "@renewal.LoyaltyBonus")), Display(Field(extra, "@renewal.AgentFee")),
            Field(Map(Field(extra, "@renewal.NegotiationPatience")), "h23t") as double?,
            Field(extra, "@renewal.WeeklyWageLockStatus") is double locked ? locked == 0 : null,
            buttons, addOns, refs != null && addOns.Count == refs.Count,
            Field(Map(Field(terms, "@renewal.EndDate")), "ptvl") as double?,
            Field(Map(Field(extra, "@renewal.LoyaltyBonus")), "ptvl") as double?,
            Field(Map(Field(extra, "@renewal.AgentFee")), "ptvl") as double?)
        {
            EndUnlocked = Field(extra, "@renewal.EndDateLockStatus") is double endLock && endLock == 0,
            LengthWarning = Field(extra, "@renewal.HasContractLengthRulesWarning") is true
        };
    }

    internal sealed record Cost(double WageGbp, double FixedGbp, double AppearanceGbp, bool HasAddOns, bool OtherAddOns, double AppearanceCount);
    static double? ContractDays(Draft draft, DateTime? start)
    {
        if (start is not DateTime today || draft.EndDateCode is not double raw || raw is < 0 or > int.MaxValue)
            return null;
        int encoded = (int)raw;
        int year = encoded >> 17, day = (encoded >> 8) & 0x1ff;
        if (year is < 1 or > 9999 || day < 1 || day > (DateTime.IsLeapYear(year) ? 366 : 365)) return null;
        double days = (new DateTime(year, 1, 1).AddDays(day - 1) - today.Date).TotalDays;
        return days > 0 ? days : null;
    }

    static Cost EstimateCost(Draft draft, DateTime? start)
    {
        if (ContractDays(draft, start) is not double days || draft.Wage is not >= 0
            || draft.LoyaltyGbp is not >= 0 || draft.AgentFeeGbp is not >= 0)
            return null;
        double fixedCost = draft.Wage.Value * days / 7 + draft.LoyaltyGbp.Value + draft.AgentFeeGbp.Value;
        var appearance = draft.AddOns.FirstOrDefault(item => item.Name == "出場ボーナス");
        double appearances = appearance?.Cash is > 0 ? Math.Round(days / 365.25 * 30, MidpointRounding.AwayFromZero) : 0;
        return new(draft.Wage.Value, fixedCost, (appearance?.Cash ?? 0) * appearances, draft.HasAddOns,
            draft.AddOns.Any(item => item.Name != "出場ボーナス"), appearances);
    }

    static string CostSummary(Draft draft, DateTime? start)
    {
        var cost = EstimateCost(draft, start);
        if (cost == null) return null;
        string summary = $"固定費の目安 £{cost.FixedGbp:N0}（満了までの週給・忠誠ボーナス・代理人報酬）";
        if (!cost.HasAddOns) return summary + "。条件付きボーナスは取得できず。";
        if (cost.AppearanceCount > 0)
            summary += $"。年30試合想定で £{cost.FixedGbp + cost.AppearanceGbp:N0}（出場ボーナス {cost.AppearanceCount:N0}試合分込み）";
        if (cost.OtherAddOns) summary += "。その他の条項・ボーナスは別掲。";
        return summary;
    }

    internal static async Task<Cost> AcquisitionCost(string playerReference)
    {
        long playerId = Planner.Id(playerReference);
        var context = ContextId.Match(playerReference ?? "");
        if (playerId <= 0 || !context.Success || Ctx.CurrentGameDay is not DateTime day) return null;
        var (identity, _) = await Game.Rpc(Read(2, "human", "human.Club"));
        var fields = Map(identity.FirstOrDefault());
        string manager = Field(fields, "human") as string, club = Field(fields, "human.Club") as string;
        long managerId = Planner.Id(manager), clubId = Planner.Id(club);
        if (managerId <= 0 || clubId <= 0 || ContextId.Match(manager ?? "").Value != context.Value
            || ContextId.Match(club ?? "").Value != context.Value) return null;
        string key = context.Groups[1].Value;
        var session = new Session(ReferenceText(playerReference),
            $"825307168:20,1130527075:{clubId},1198877028:{key},1348620377:{managerId},1348825715:{playerId}", key, managerId);
        return EstimateCost(await ReadDraft(session), day);
    }

    static string CurrentItems(object value)
    {
        var rows = List(Field(Map(value), "vDST"));
        return rows == null ? "取得できず" : rows.Count == 0 ? "なし"
            : string.Join("、", rows.OfType<Dictionary<string, object>>().Select(row => $"{Field(row, "8WOr")} {Field(row, "zeL4")}"));
    }

    internal static async Task<List<string>> Inspect(long playerId)
    {
        await Ctx.Load();
        var session = await Resolve(playerId);
        if (session == null) return new() { "現在のクラブ・選手の参照を確認できない。候補を読み直す。" };

        Dictionary<string, object> current = new();
        foreach (var suffix in new[] { "ContractClauses", "ContractBonuses" })
        {
            string path = "@renewalPlayer.FullContract." + suffix;
            for (int attempt = 0; attempt < 2; attempt++)
            {
                var (result, _) = await Game.Rpc(Ref("renewalPlayer", session.Player), Read(3, path));
                current[path] = Field(Map(result.LastOrDefault()), path);
                if (List(Field(Map(current[path]), "vDST")) != null) break;
            }
        }
        var draft = await ReadDraft(session);
        var lines = new List<string>
        {
            $"現契約の条項  {CurrentItems(Field(current, "@renewalPlayer.FullContract.ContractClauses"))}",
            $"現契約のボーナス  {CurrentItems(Field(current, "@renewalPlayer.FullContract.ContractBonuses"))}",
            $"下書き週給  {draft.WageText ?? "取得できず"}",
            $"契約期間  {draft.Term ?? "取得できず"}",
            $"忠誠ボーナス  {draft.Loyalty ?? "取得できず"}　代理人報酬  {draft.AgentFee ?? "取得できず"}",
            $"交渉の選択肢  {(draft.Buttons.Count > 0 ? string.Join("、", draft.Buttons.Select(button => button.Label)) : "取得できず")}",
        };
        if (CostSummary(draft, Ctx.CurrentGameDay) is string cost) lines.Add(cost);
        if (draft.HasAddOns && draft.AddOns.Count == 0) lines.Add("下書きの条項・ボーナス  なし");
        foreach (var addOn in draft.AddOns)
            lines.Add($"下書き  {addOn.Name}  {addOn.Display ?? "値を取得できず"}");
        if (!draft.HasAddOns) lines.Add("下書きの条項・ボーナスは交渉画面で取得できる。");
        return lines;
    }
}
