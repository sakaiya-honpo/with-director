using System.Text.Json;

namespace WithDirector;

// with Director's own settings, %APPDATA%\WithDirector\settings.json.
internal sealed class Settings
{
    // Final decisions on transfers: "player" = the manager decides (自ら操作), "delegate" = the SD decides in the game.
    public string finalDecision { get; set; } = "player";
    // Recruitment focuses made and kept by the app from the game's scouting range and budget.
    public bool autoFocus { get; set; } = true;
    public bool autoDuties { get; set; } = true;
    // C: answer the clearly off-policy bids for our players (only while the manager holds the final decision)
    public bool autoReject { get; set; } = true;
    public bool? autoAffiliateLoan { get; set; }
    internal bool AutoAffiliateLoanEnabled => autoAffiliateLoan ?? autoReject;
    // the SD may put players on FM's transfer list himself (the manager's own 積極売却 order is offered to the clubs either way, without a listing)
    public bool autoListing { get; set; } = true;
    // Send offers for players the DoF recommends within the daily and position limits.
    public bool autoOffer { get; set; } = true;
    // Pounds for one euro. Keep the existing JSON key for older settings files.
    [System.Text.Json.Serialization.JsonPropertyName("gbpPerDisplay")]
    public double gbpPerEuro { get; set; } = 0.8591;
    public int secondDivisionCountries { get; set; } = 10;
    public int maxPerScout { get; set; } = 6;
    // game days before the same player is bid for again after the talks ended in 決裂 or 撤回
    public int offerRetryDays { get; set; } = 14;
    // agents' answers that came after the "you have not told us everything" question: save → player → the report's date.
    // FM keeps the answer but not that it was the full one, so a restart or a new day would forget it.
    public Dictionary<string, Dictionary<long, string>> fullAgentAnswersBySave { get; set; } = new();
    public double? acquisitionCostLimitGbp { get; set; }
    // how the focus conditions are decided: "app" (from the squad), "sd" (squad, shaped by the DoF's judgement), "manual"
    public string conditionMode { get; set; } = "sd";
    public int[] focusPositions { get; set; } = { 1, 4, 8, 16, 32, 64, 128, 256, 512, 1024, 2048, 4096, 8192, 16384 };
    public int focusMinAge { get; set; } = 17;
    public int focusMaxAge { get; set; } = 28;
    public double focusAbility { get; set; } = 2.5;
    public double focusPotential { get; set; } = 3.5;
    public int focusPriority { get; set; } = 1; // 0 最優先, 1 スタンダード, 2 継続
    public int leagueFocusesPerScout { get; set; } = 3; // the focuses one scout carries, for how many leagues the plan takes
    // scouts: give each focus the scout who knows its country best
    public bool assignByKnowledge { get; set; } = true;
    public double minKnowledge { get; set; } = 30;
    // scouts: when hiring, prefer scouts who know countries nobody on the staff knows (hiring itself: not yet)
    public bool hireForeignKnowledge { get; set; } = true;
    // clubs whose responsibilities were already set up
    public List<string> dutiesApplied { get; set; } = new();
    public Dictionary<string, List<long>> managedFocusIdsBySave { get; set; } = new(); // focuses the app made, per save
    // scouting priority: ask the scouts to watch the highest-recommended players we do not know well enough yet
    public bool autoScoutRequest { get; set; } = true;
    public int scoutRequestsPerDay { get; set; } = 2;
    public Dictionary<string, Dictionary<string, string>> scoutRequestedBySave { get; set; } = new(); // save → player id → day asked
    // the manager's sale stance per player (自チーム): save → player id → "protect" (売却不可) / "sell" (積極売却).
    // A player not in the map is オファー次第: the DoF's own sale class decides.
    public Dictionary<string, Dictionary<string, string>> saleStanceBySave { get; set; } = new();
    public Dictionary<string, int> plannerTacticBySave { get; set; } = new();

    // recruitment focuses: the game month last checked (save → "yyyy-MM"), and the focuses for the positions in need
    // (save → position bit → focus id). Those ids are also in managedFocusIdsBySave.
    public Dictionary<string, string> focusCheckedBySave { get; set; } = new();
    public Dictionary<string, DateTime> scoutReviewBySave { get; set; } = new();
    // save → the position bits in need at that check: a position newly in need is not made to wait for the next one
    public Dictionary<string, List<int>> needPosiCheckedBySave { get; set; } = new();
    // save → "yyyy-MM" of the last market (継続) focus check: every 3 months
    public Dictionary<string, string> marketFocusCheckedBySave { get; set; } = new();
    public Dictionary<string, string> focusRebuildBySave { get; set; } = new(); // save → the one-time rebuild done (Scouting.KeepOnce)
    // save → "yyyy-MM-dd" of the last full (weekly) round, so a restart does not run it again at once
    public Dictionary<string, string> fullRoundBySave { get; set; } = new();
    // the last day the scouts and the acquisition list were checked, per save (kept across restarts)
    public Dictionary<string, string> scoutDayBySave { get; set; } = new();
    // the last day ScoutPriority asked the scouts, per save (kept across restarts)
    public Dictionary<string, string> scoutPriorityDayBySave { get; set; } = new();
    // "save:offerId" → the guaranteed total the DoF asked in his sale counter: a club that comes back at it is accepted
    public Dictionary<string, double> saleCounterAsked { get; set; } = new();
    // "save:offerId" → how many counters raised the purchase fee of that loan offer (limited by the DoF's rounds)
    public Dictionary<string, int> loanFeeCounters { get; set; } = new();
    public Dictionary<string, Dictionary<int, long>> needFocusBySave { get; set; } = new();
    public Dictionary<string, int> needFocusRuleBySave { get; set; } = new(); // the conditions they were made with
    public Dictionary<string, List<long>> oldNeedFocusIdsBySave { get; set; } = new();

    internal Dictionary<int, long> NeedFocusIds(string save)
    {
        if (!needFocusBySave.TryGetValue(save, out var map)) needFocusBySave[save] = map = new();
        return map;
    }

    // 自チーム: the players whose renewal the SD may negotiate (save → player ids), and the day each was last tried
    public Dictionary<string, List<long>> renewalAllowedBySave { get; set; } = new();
    public Dictionary<string, Dictionary<string, string>> renewalTriedBySave { get; set; } = new();
    // the players whose agent last answered that he will not renew (save → player id → the day of that answer),
    // marked on the 自チーム screen
    public Dictionary<string, Dictionary<string, string>> renewalRefusedBySave { get; set; } = new();

    // the squad's contracts (who runs out, the permitted renewals) are gone through once in three months;
    // save → the day of the last round
    public Dictionary<string, string> contractRoundBySave { get; set; } = new();
    internal const int ContractRoundMonths = 3;

    // the next round; null = none held yet. Before the first one is kept, the last renewal talks stand for it
    internal DateTime? NextContractRound(DateTime today)
    {
        if (Ctx.SaveKey is not string save) return null;
        DateTime? last = DateTime.TryParse(contractRoundBySave.GetValueOrDefault(save), out var held) ? held
            : renewalTriedBySave.TryGetValue(save, out var tried)
                ? tried.Values.Select(text => DateTime.TryParse(text, out var day) ? day : (DateTime?)null).Where(day => day <= today).Max() : null;
        // an earlier save loaded back: that round has not been held in it
        return last is DateTime on && on <= today ? on.AddMonths(ContractRoundMonths) : null;
    }

    internal bool ContractRoundDue(DateTime today) => NextContractRound(today) is not DateTime next || today >= next;

    internal string RenewalRefused(long playerId)
        => Ctx.SaveKey != null && renewalRefusedBySave.TryGetValue(Ctx.SaveKey, out var ids) ? ids.GetValueOrDefault(playerId.ToString()) : null;

    // true when the mark changed
    internal bool SetRenewalRefused(long playerId, DateTime? on)
    {
        if (Ctx.SaveKey == null || playerId <= 0) return false;
        if (!renewalRefusedBySave.TryGetValue(Ctx.SaveKey, out var ids)) renewalRefusedBySave[Ctx.SaveKey] = ids = new();
        string key = playerId.ToString(), was = ids.GetValueOrDefault(key);
        string now = on is DateTime day ? day.ToString("yyyy-MM-dd") : null;
        if (was == now) return false;
        if (now == null) ids.Remove(key);
        else ids[key] = now;
        return true;
    }
    public bool? fmEnglish { get; set; } // FM shown in English (FmLocale); null = not seen yet
    public bool? appEnglish { get; set; } // the window in English or Japanese whatever FM is in; null = as FM
    public string fmFolder { get; set; } // where FM was last seen running (ErrorLog)
    // the order the manager dragged the squad columns into (place → column; the name stays first), null = as built
    public List<int> squadColumnOrder { get; set; }

    internal bool RenewalPermitted(long playerId)
        => Ctx.SaveKey != null && renewalAllowedBySave.TryGetValue(Ctx.SaveKey, out var ids) && ids.Contains(playerId);

    internal void SetRenewalPermitted(long playerId, bool allowed)
    {
        if (Ctx.SaveKey == null || playerId <= 0) return;
        if (!renewalAllowedBySave.TryGetValue(Ctx.SaveKey, out var ids)) renewalAllowedBySave[Ctx.SaveKey] = ids = new();
        ids.Remove(playerId);
        if (allowed) ids.Add(playerId);
        // a new permission is a new order: it does not wait for the last try
        else if (renewalTriedBySave.TryGetValue(Ctx.SaveKey, out var tried)) tried.Remove(playerId.ToString());
    }

    internal bool RenewalDue(long playerId, DateTime today) => RenewalDue(playerId, today, offerRetryDays);

    internal bool RenewalDue(long playerId, DateTime today, int retryDays)
        => !(Ctx.SaveKey != null && renewalTriedBySave.TryGetValue(Ctx.SaveKey, out var tried)
            && DateTime.TryParse(tried.GetValueOrDefault(playerId.ToString()), out var last)
            && today >= last && (today - last).TotalDays < retryDays);

    internal DateTime? LastRenewalTried(long playerId)
        => Ctx.SaveKey != null && renewalTriedBySave.TryGetValue(Ctx.SaveKey, out var tried)
            && DateTime.TryParse(tried.GetValueOrDefault(playerId.ToString()), out var last) ? last : null;

    internal void MarkRenewalTried(long playerId, DateTime today)
    {
        if (Ctx.SaveKey == null) return;
        if (!renewalTriedBySave.TryGetValue(Ctx.SaveKey, out var tried)) renewalTriedBySave[Ctx.SaveKey] = tried = new();
        tried[playerId.ToString()] = today.ToString("yyyy-MM-dd");
    }

    internal string SaleStance(long playerId)
        => Ctx.SaveKey != null && saleStanceBySave.TryGetValue(Ctx.SaveKey, out var map) ? map.GetValueOrDefault(playerId.ToString()) : null;

    internal void SetSaleStance(long playerId, string stance)
    {
        if (Ctx.SaveKey == null || playerId <= 0) return;
        if (!saleStanceBySave.TryGetValue(Ctx.SaveKey, out var map)) saleStanceBySave[Ctx.SaveKey] = map = new();
        if (stance == null) map.Remove(playerId.ToString());
        else map[playerId.ToString()] = stance;
    }

    // the app's focuses in the loaded save (it removes or remakes only these)
    internal List<long> Managed
    {
        get
        {
            var k = Ctx.SaveKey ?? "?";
            if (!managedFocusIdsBySave.TryGetValue(k, out var l)) managedFocusIdsBySave[k] = l = new();
            return l;
        }
    }

    // ---- what is kept for one save, taken along when its records become those of another (SaveLines) ----

    static readonly System.Reflection.PropertyInfo[] PerSave = typeof(Settings).GetProperties()
        .Where(row => row.Name.EndsWith("BySave", StringComparison.Ordinal) && typeof(System.Collections.IDictionary).IsAssignableFrom(row.PropertyType)).ToArray();

    internal System.Text.Json.Nodes.JsonObject SaveSlice(string save)
    {
        var slice = new System.Text.Json.Nodes.JsonObject();
        foreach (var row in PerSave)
            if (row.GetValue(this) is System.Collections.IDictionary all && all.Contains(save))
                slice[row.Name] = JsonSerializer.SerializeToNode(all[save], row.PropertyType.GetGenericArguments()[1], Game.Json);
        System.Text.Json.Nodes.JsonNode Offers<T>(Dictionary<string, T> all) => JsonSerializer.SerializeToNode(
            all.Where(pair => pair.Key.StartsWith(save + ":", StringComparison.Ordinal)).ToDictionary(pair => pair.Key[(save.Length + 1)..], pair => pair.Value));
        slice[nameof(saleCounterAsked)] = Offers(saleCounterAsked);
        slice[nameof(loanFeeCounters)] = Offers(loanFeeCounters);
        slice[nameof(dutiesApplied)] = dutiesApplied.Contains(save);
        return slice;
    }

    internal void TakeSlice(string save, System.Text.Json.Nodes.JsonObject slice)
    {
        ForgetSave(save);
        foreach (var row in PerSave)
            if (slice[row.Name] is { } value && row.GetValue(this) is System.Collections.IDictionary all)
                all[save] = value.Deserialize(row.PropertyType.GetGenericArguments()[1], Game.Json);
        foreach (var (offer, asked) in slice[nameof(saleCounterAsked)].Deserialize<Dictionary<string, double>>() ?? new()) saleCounterAsked[$"{save}:{offer}"] = asked;
        foreach (var (offer, times) in slice[nameof(loanFeeCounters)].Deserialize<Dictionary<string, int>>() ?? new()) loanFeeCounters[$"{save}:{offer}"] = times;
        if (slice[nameof(dutiesApplied)]?.GetValue<bool>() == true) dutiesApplied.Add(save);
    }

    internal void ForgetSave(string save)
    {
        foreach (var row in PerSave) (row.GetValue(this) as System.Collections.IDictionary)?.Remove(save);
        foreach (string offer in saleCounterAsked.Keys.Where(key => key.StartsWith(save + ":", StringComparison.Ordinal)).ToList()) saleCounterAsked.Remove(offer);
        foreach (string offer in loanFeeCounters.Keys.Where(key => key.StartsWith(save + ":", StringComparison.Ordinal)).ToList()) loanFeeCounters.Remove(offer);
        dutiesApplied.RemoveAll(key => key == save);
    }

    static string PathOf => System.IO.Path.Combine(SaveFiles.Root, "settings.json");
    static Settings s_current;

    internal static Settings Current => s_current ??= Load();

    static Settings Load()
    {
        if (!File.Exists(PathOf)) return new();
        try { return JsonSerializer.Deserialize<Settings>(File.ReadAllText(PathOf)) ?? new(); }
        catch (Exception error)
        {
            s_current = new(); // the record below asks for the settings too
            // the unreadable file is kept: the next save would write over it
            try { File.Copy(PathOf, PathOf + ".unreadable", overwrite: true); } catch (Exception copy) when (copy is IOException or UnauthorizedAccessException) { }
            Log.Error("設定を読めないので初期値で始める：", error);
            return s_current;
        }
    }

    internal static void Save() => TrySave();

    internal static bool TrySave()
    {
        string pending = PathOf + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(PathOf));
            File.WriteAllText(pending, JsonSerializer.Serialize(Current, new JsonSerializerOptions { WriteIndented = true, Encoder = Game.Json.Encoder }));
            File.Move(pending, PathOf, overwrite: true);
            return true;
        }
        catch
        {
            try { File.Delete(pending); } catch { }
            return false;
        }
    }
}
