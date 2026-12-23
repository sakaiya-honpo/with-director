namespace WithDirector;

internal static partial class Transfers
{
    internal sealed record ShortlistGroup(string Group, bool Need, List<Target> Players);

    internal const int ShortlistPerGroup = 5;

    internal sealed record ShadowEntry(long Id, DateTime Checked, Target Target, AgentScreen Screen);
    const string ShadowFile = "shadow-list.json";
    // an answer is not asked for again until the next window opens, up to about half a year later
    internal const int ShadowDays = 200;
    static readonly object ShadowLock = new();
    static (string Save, Dictionary<long, ShadowEntry> Entries) s_shadow;

    // Display snapshots have no authority to open negotiations. The recruitment pipeline rebinds players in FM.
    static Dictionary<long, ShadowEntry> LoadShadow(string save)
    {
        if (s_shadow.Save == save && s_shadow.Entries != null) return s_shadow.Entries;
        var entries = new Dictionary<long, ShadowEntry>();
        try
        {
            string path = SaveFiles.For(save, ShadowFile);
            if (File.Exists(path))
                foreach (var row in System.Text.Json.JsonSerializer.Deserialize<List<ShadowEntry>>(File.ReadAllText(path), StoreJson)
                    ?? new List<ShadowEntry>())
                    if (row.Id > 0 && row.Target?.Player != null && HasNegotiableReply(row.Screen))
                    {
                        // older saved verdicts carried the tendency strength / objective importance
                        if (row.Target.Verdict is { } saved)
                        {
                            saved.Reason = WithoutRatings(saved.Reason);
                            saved.Notes = saved.Notes?.Select(WithoutRatings).ToList() ?? new();
                            if (!row.Target.InquiryOnly) row.Target.Score = Verdict.Score(row.Target.Player, saved);
                        }
                        entries[row.Id] = row;
                    }
        }
        catch (Exception error) { Log.Error("シャドウリストの読み込み：", error); }
        s_shadow = (save, entries);
        return entries;
    }

    static string WithoutRatings(string text)
        => text == null ? null : System.Text.RegularExpressions.Regex.Replace(text, @"（(強度|重要度)[\d?]+）", "");

    internal static Dictionary<long, ShadowEntry> ShadowList(string save, DateTime day)
    {
        if (save == null) return new();
        lock (ShadowLock)
            return LoadShadow(save).Where(pair => (day - pair.Value.Checked).TotalDays is >= 0 and <= ShadowDays)
                .ToDictionary(pair => pair.Key, pair => pair.Value);
    }

    internal static void SaveShadow(string save, DateTime day, IEnumerable<(Target Target, AgentScreen Screen)> checks)
    {
        lock (ShadowLock)
        {
            var entries = LoadShadow(save);
            bool changed = false;
            foreach (var (target, screen) in checks)
            {
                long id = Planner.Id(target.Ref);
                if (id <= 0) continue;
                if (target.InquiryOnly || (screen?.Advice != null && !HasNegotiableReply(screen)))
                {
                    if (entries.TryGetValue(id, out var previous) && previous.Checked <= day) changed |= entries.Remove(id);
                    continue;
                }
                if (!HasNegotiableReply(screen) || OfferGroup(target.Player.Position) == "?") continue;
                // Keep the actual FM reply date, so repeatedly reading it cannot make old demands new.
                var checkedOn = screen.Advice.AnsweredOn ?? day;
                if ((day - checkedOn).TotalDays is < 0 or > ShadowDays) continue;
                entries[id] = new(id, checkedOn, target, screen);
                changed = true;
            }
            if (!changed) return;
            try
            {
                SaveFiles.WriteText(SaveFiles.For(save, ShadowFile),
                    System.Text.Json.JsonSerializer.Serialize(entries.Values.ToList(), StoreJson));
            }
            catch (Exception error) { Log.Error("シャドウリストの保存：", error); }
        }
    }

    // The scouting list as the manager reads it: per position group, only the players the agents' answers kept,
    // best score first, at most five each. Groups with a squad need come first.
    internal static List<ShortlistGroup> Shortlist(IEnumerable<Target> targets, Func<Target, bool> kept, ISet<string> needGroups,
        int perGroup = ShortlistPerGroup, Func<Target, bool> fits = null, Func<Target, AgentScreen> screen = null)
        => targets.Where(kept)
            .GroupBy(target => WithDirector.Verdict.Group(target.Player.Position) ?? "?")
            .Select(group => new ShortlistGroup(group.Key, needGroups.Contains(group.Key),
                RankByAgentTerms(group, fits, screen).Take(perGroup).ToList()))
            .OrderByDescending(group => group.Need).ThenBy(group => GroupOrder(group.Group)).ToList();

    static int GroupOrder(string group) => Array.IndexOf(new[] { "GK", "CB", "FB", "WB", "DM", "CM", "AM", "W", "ST" }, group) is int i && i >= 0 ? i : 99;

    internal static string GroupName(string group) => group switch
    {
        "GK" => "ゴールキーパー", "CB" => "センターバック", "FB" => "サイドバック", "WB" => "ウイングバック",
        "DM" => "守備的MF", "CM" => "セントラルMF", "AM" => "攻撃的MF", "W" => "ウイング", "SM" => "サイドハーフ", "ST" => "ストライカー",
        _ => "ポジション不明",
    };

    // Whether signing him is realistic (the list shows only these): his agent has answered and
    // the terms fit, the wage fits the room, and the fee he is likely to take is within both our limit for him and the
    // transfer budget. The fee guide is the agent's where he gave one, else the low end of the scouts' value × his
    // transfer status. Null = realistic; otherwise the reason he is left off.
    internal static string Unrealistic(Target target, AgentScreen screen, Finance.State money)
    {
        if (SigningFitness.ReportBlock(target.Player) is string medical) return medical;
        if (Verdict.DepthBlock(target.Player) is string insufficient) return insufficient;
        if (screen?.Advice == null) return screen?.Reason ?? "代理人に未照会";
        string group = OfferGroup(target.Player.Position);
        if (!screen.Keep) return screen.Reason;
        if (money is not { Known: true }) return "財政を読み取れない";
        var room = AcquisitionBudget.For(money, group);
        if (!room.CanSpend) return "財政：" + string.Join("、", money.Warnings);
        if (screen.WageUpperGbp is not > 0 || screen.WageUpperGbp > room.WageForList)
            return "希望週給が週給の余地に収まらない";
        double status = Negotiation.StatusFactor(target.Player.TransferStatus);
        double? fee = AgentFeeGuide(screen?.Advice)
            ?? WithDirector.Verdict.Money(target.Player.ValueText, upper: false) * status;
        if (fee is not > 0) return "移籍金の目安を確認できない";
        double rate = TransferCurrency.DisplayRate;
        double limit = Negotiation.OfferLimit(0, (target.Player.ValueHi ?? 0) * status);
        if (SquadEval.SigningForDepth(target.Player.Position))
        {
            if (AcquisitionBudget.DepthLimitFor(group, target.Player) is not double depthCap) return "層の強化に使える移籍金上限が未確認";
            limit = Math.Min(limit, depthCap / rate);
        }
        if (fee > limit) return $"移籍金の目安{fee:N0}が上限{limit:N0}を超える";
        if (fee > money.TransferBudget / rate) return $"移籍金の目安{fee:N0}が移籍予算を超える";
        if (Settings.Current.acquisitionCostLimitGbp is double cap && WithDirector.Verdict.Tco(target.Player, fee.Value) * rate > cap)
            return "総保有コストの上限を超える";
        return null;
    }

    // the lower end of the transfer fee the agent names among his answers (display currency), if he names one
    static double? AgentFeeGuide(ContractRenewals.AgentAdvice advice)
        => advice?.Wants.Where(want => want.Contains("移籍金")).Select(want => WithDirector.Verdict.Money(want, upper: false))
            .FirstOrDefault(value => value > 0);

}
