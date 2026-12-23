namespace WithDirector;

// The SD's own price of a player of ours.
// FM's transfer value of our own players is not the basis:
// it moves with the bids (Kudus, Tottenham)
// and the manager can change it. The SD's price is
// the market: what the players the scouts read at his position, of about his ability and age, are worth at clubs of
// about our standing (the median of their value ranges; the coach scale is the club's own, so his and theirs
// compare), widening the search step by step while too few compare, raised by what our club's name and league add:
// the median, over our own squad, of FM's value against that market — one
// player's value moved by hand barely moves it — never under 1 nor over 1.5;
// without a market, what replacing him costs (the cheapest player the SD judged signable at about his level, his fee
// plus the extra wage over the contract the SD would give); FM's value only when neither can be read;
// then his contract (a buyer can wait for a short one) and his age (growth to come, or past the age to sell).
// The price is fixed for the window at the first offer for him (SaleBaseValue), so bids and counters do not move it.
// A first-team player who is not ordered out is not sold under what replacing him costs.
// Only amounts are shown; the factors and the abilities stay inside.
internal static class SaleValuation
{
    internal sealed record Estimate(double Value, string Basis, double? Market, int MarketCount, string MarketScope,
        double? Replacement, string ReplacementName);

    static (string Save, DateTime Day, Dictionary<long, Estimate> Rows) s_cache;

    const int MinimumPeers = 5;
    const double MaxPremium = 1.5;

    static (string Save, DateTime Day, double Premium, int Count) s_premium;

    static double Level(Verdict.Candidate c) => SdJudgement.Estimate(c.CaLo, c.CaHi, SdJudgement.Current.AbilityTrust) ?? 0;

    static double? MidValue(Verdict.Candidate c)
        => Verdict.Money(c.ValueText, upper: false) is double lo && Verdict.Money(c.ValueText, upper: true) is double hi && hi > 0
            ? (lo + hi) / 2 * TransferCurrency.DisplayRate : null;

    // clubs of about our standing first: a player's value follows the club he plays for
    static (double? Median, int Count, string Scope) Market(SquadEval.Player p, string group, List<Verdict.Candidate> pool)
    {
        double? ours = Verdict.OwnReputation;
        bool Similar(Verdict.Candidate c) => ours is not double r || c.ClubReputation is double theirs && theirs >= r * 0.9;
        bool SameGroup(Verdict.Candidate c) => Transfers.NormalizeOfferGroup(Transfers.OfferGroup(c.Position)) == group;
        bool Outfield(Verdict.Candidate c) => (group == "GK") == (Transfers.NormalizeOfferGroup(Transfers.OfferGroup(c.Position)) == "GK");
        var steps = new (Func<Verdict.Candidate, bool> Who, double Levels, double Ages, string Scope)[]
        {
            (c => SameGroup(c) && Similar(c), 1, 3, "同格クラブの同じ位置・同水準"),
            (c => SameGroup(c) && Similar(c), 2, 5, "同格クラブの同じ位置・近い水準"),
            (c => Outfield(c) && Similar(c), 1, 3, "同格クラブの同水準"),
            (SameGroup, 1, 3, "同じ位置・同水準"),
        };
        foreach (var step in steps)
        {
            var values = pool.Where(c => step.Who(c)
                    && c.Age is double age && Math.Abs(age - p.Age) <= step.Ages
                    && Level(c) is double level && level > 0 && Math.Abs(level - p.Level) <= step.Levels)
                .Select(MidValue).OfType<double>().Where(value => value > 0 && double.IsFinite(value))
                .OrderBy(value => value).ToList();
            if (values.Count >= MinimumPeers) return (Statistics.Median(values), values.Count, step.Scope);
        }
        return (null, 0, null);
    }

    // the cheapest signable player at about his level: fee plus the wage above his over the contract we would give
    static (double? Cost, string Name) Replacement(SquadEval.Player p, string group)
    {
        if (Ctx.SaveKey is not string save || Ctx.CurrentGameDay is not DateTime day) return (null, null);
        var targets = Transfers.ShadowList(save, day).Values.Select(entry => entry.Target)
            .Concat(Transfers.CachedCandidates()).Where(target => target?.Player != null && target.Verdict != null)
            .DistinctBy(target => target.Player.Name);
        (double? Cost, string Name) best = (null, null);
        foreach (var target in targets)
        {
            var c = target.Player;
            if (target.Verdict.Verdict is not (Verdict.Sign or Verdict.Stretch)
                || Transfers.NormalizeOfferGroup(Transfers.OfferGroup(c.Position)) != group || Level(c) < p.Level - 1) continue;
            if (Verdict.Money(c.ValueText, upper: false) is not double low || low <= 0) continue;
            double fee = low * Negotiation.StatusFactor(c.TransferStatus) * TransferCurrency.DisplayRate;
            double extraWage = Math.Max(0, c.WageGbp * Verdict.WageRaise - p.WageGbp) * 52 * Verdict.ContractYears(c.Age);
            double cost = fee + extraWage;
            if (best.Cost == null || cost < best.Cost) best = (cost, c.Name);
        }
        return best;
    }

    static double ContractFactor(SquadEval.Player p) => p.YearsLeft switch
    {
        < 0 => 1.0,
        <= 1 => 0.6,
        <= 2 => 0.85,
        < 3 => 1.0,
        _ => Math.Min(1.15, 1 + 0.05 * (p.YearsLeft - 3)),
    };

    // the market compares players of about his age already, so only the replacement price is cut for age
    static double AgeFactor(SquadEval.Player p, bool ageMatched)
    {
        var sd = SdJudgement.Current;
        if (p.Age <= 23 && p.Potential > p.Level) return 1 + Math.Min(0.2, 0.05 * (p.Potential - p.Level));
        if (!ageMatched && p.Age >= sd.ResaleAge) return Math.Max(0.6, 1 - 0.07 * (p.Age - sd.ResaleAge + 1));
        return 1;
    }

    // the market price of a player before the club's premium: market times contract and growth
    static double? MarketPrice(SquadEval.Player p, string group, List<Verdict.Candidate> pool)
        => p.Level > 0 && Market(p, group, pool).Median is double m ? m * ContractFactor(p) * AgeFactor(p, ageMatched: true) : null;

    // what our club's name and league add to the market: FM's value of our own players against their market price
    static (double Premium, int Count) Premium(string save, DateTime day)
    {
        if (s_premium.Save == save && s_premium.Day == day && s_premium.Count > 0) return (s_premium.Premium, s_premium.Count);
        var pool = Transfers.StoredPool();
        var ratios = SquadEval.Last.Where(q => q.Id > 0 && q.IsLoanIn != true && q.ValueGbp > 0 && double.IsFinite(q.ValueGbp))
            .Select(q => MarketPrice(q, Transfers.NormalizeOfferGroup(q.Group), pool) is double price && price > 0 ? q.ValueGbp / price : (double?)null)
            .OfType<double>().Where(double.IsFinite).OrderBy(r => r).ToList();
        double premium = ratios.Count >= MinimumPeers && Statistics.Median(ratios) is double median ? Math.Clamp(median, 1, MaxPremium) : 1;
        if (ratios.Count > 0) s_premium = (save, day, premium, ratios.Count);
        return (premium, ratios.Count);
    }

    internal static Estimate For(SquadEval.Player p)
    {
        if (p == null || p.Id <= 0) return null;
        if (Ctx.SaveKey is not string save || Ctx.CurrentGameDay is not DateTime day) return null;
        if (s_cache.Save != save || s_cache.Day != day || s_cache.Rows == null) s_cache = (save, day, new());
        if (s_cache.Rows.TryGetValue(p.Id, out var known)) return known;
        string group = Transfers.NormalizeOfferGroup(p.Group);
        var (market, count, scope) = p.Level > 0 ? Market(p, group, Transfers.StoredPool()) : (null, 0, null);
        var (replacement, name) = Replacement(p, group);
        (double basis, string source) = market is double m ? (m, "相場")
            : replacement is double r && r > 0 ? (r, "代役")
            : (Math.Max(0, p.ValueGbp), "FM");
        double premium = 1;
        if (source == "相場")
        {
            // the squad not read yet: no price today rather than one without the club's premium
            if (Premium(save, day) is not { Count: > 0 } club) return null;
            premium = club.Premium;
        }
        double value = source == "FM" ? basis : basis * premium * ContractFactor(p) * AgeFactor(p, ageMatched: source == "相場");
        var estimate = new Estimate(value, source, market, count, scope, replacement, name);
        s_cache.Rows[p.Id] = estimate;
        return estimate;
    }

    // the SD's price: the one fixed for this window, else today's
    internal static double Value(SquadEval.Player p)
        => SaleBaseValue.Of(p) is double fixedValue ? fixedValue : For(p) is { Value: > 0 } e ? e.Value : Math.Max(0, p?.ValueGbp ?? 0);

    static bool Ordered(SquadEval.Player p)
        => p.SellClass == "積極売却" || p.RegistrationExit || Settings.Current.SaleStance(p.Id) == SquadEval.StanceSell;

    // what replacing him costs, for a first-team player the club is not ordering out and who has no stand-in at hand
    internal static double? ReplacementFloor(SquadEval.Player p, bool covered)
        => !covered && p?.Role == "主力" && !Ordered(p) && For(p)?.Replacement is double cost && cost > 0 ? cost : null;

    // the least a sale takes: the SD's price times the line, and never under what replacing him costs
    internal static double Floor(SquadEval.Player p, double line, bool covered)
        => Math.Max(Value(p) * line, ReplacementFloor(p, covered) ?? 0);

    // in words and amounts only
    internal static string Describe(SquadEval.Player p)
    {
        if (For(p) is not { Value: > 0 } e) return $"SD評価額£{Value(p):N0}（相場・代役を読めない）";
        string fixedNote = SaleBaseValue.Of(p) is double kept ? $"移籍期間中は£{kept:N0}で固定。" : "";
        string basis = e.Basis switch
        {
            "相場" => $"{e.MarketScope}{e.MarketCount}人の相場£{e.Market:N0}に自クラブの上乗せ（自チームの相場との差から）",
            "代役" => $"相場は比較できる選手が少なく、代役の費用£{e.Replacement:N0}（{e.ReplacementName}）から",
            _ => "相場も代役も読めず、FMの価値で仮置き",
        };
        return $"SD評価額£{Value(p):N0}（{fixedNote}{basis}"
            + (e.Basis == "FM" ? "）" : $"、{ContractWords(p)}、{AgeWords(p, e.Basis == "相場")}）")
            + (e.Basis != "代役" && e.Replacement is double r ? $"。代役の費用£{r:N0}（{e.ReplacementName}）" : e.Replacement == null ? "。獲れる代役は未確認" : "");
    }

    static string ContractWords(SquadEval.Player p) => p.YearsLeft switch
    {
        < 0 => "契約残りは不明",
        <= 1 => $"契約残り約{p.YearsLeft:0.#}年で大きく減額",
        <= 2 => $"契約残り約{p.YearsLeft:0.#}年でやや減額",
        < 3 => $"契約残り約{p.YearsLeft:0.#}年",
        _ => $"契約残り約{p.YearsLeft:0.#}年で上積み",
    };

    static string AgeWords(SquadEval.Player p, bool ageMatched)
    {
        var sd = SdJudgement.Current;
        if (p.Age <= 23 && p.Potential > p.Level) return $"{p.Age}歳で伸びしろを上積み";
        if (!ageMatched && p.Age >= sd.ResaleAge) return $"{p.Age}歳で売り時を過ぎて減額";
        if (ageMatched) return $"{p.Age}歳（相場は同年代で比較）";
        return $"{p.Age}歳で年齢の補正なし";
    }
}
