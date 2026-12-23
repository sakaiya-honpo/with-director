namespace WithDirector;

// The conditions of the recruitment focuses, decided without the player:
//   "app" — from the squad: ability = the 14th-best player's level for future needs
//           (a starter one day). Positions: all (the focuses cover competitions, not one gap). Ages 17–27.
//   "sd"  — the same, then shaped by the DoF's own judgement (選手の実力判定 / 選手の潜在能力判定, 1–20):
//           a good judge of ability looks wider (ability −0.5), a poor one only at sure things (+0.5);
//           judgement of potential affects the age range, never the potential filter.
//   "manual" — the values set by hand in the app.
// Stars: ranges are absolute (not relative to the club) and on the same scale as the focus conditions:
// stars = (value − 10) / 2 (verified on focuses: 14 = 2, 15 = 2.5, 18 = 4), rounded down to half stars.
internal static class FocusRules
{
    internal sealed class Result
    {
        public Scouting.Template Template = new();
        public bool Manual;
        public List<string> Why = new();
        public bool Valid = true; // false when the squad could not be read (then nothing is made)
    }

    static double ToStars(double v) => Math.Clamp(Math.Floor((v - 10) / 2 * 2) / 2, 0.5, 5);

    // FM's least restrictive valid setting, also used by MarketTemplate.
    internal const double OpenPotential = 0.5;
    internal static (double ability, double potential) NeedStars(double current, double potential, bool cover, bool manual, bool later)
    {
        if (manual) return (current, potential);
        return (later ? Math.Min(current, 3.0) : cover ? 2.5 : 3.0, OpenPotential);
    }

    internal static async Task<Result> Decide()
    {
        var mode = Settings.Current.conditionMode;
        var res = new Result();
        var t = res.Template;
        if (mode == "manual") { res.Manual = true; res.Why.Add("手動の条件"); return res; }

        await Ctx.Load();
        var levels = (Ctx.SquadRaw ?? new())
            .Select(p => p.GetValueOrDefault("CoachCurrentAbilityStarRange") as Dictionary<string, object>)
            .Where(r => r?.GetValueOrDefault("MinV") is double && r.GetValueOrDefault("MaxV") is double)
            .Select(r => ((double)r["MinV"] + (double)r["MaxV"]) / 2).Where(v => v > 0)
            .OrderByDescending(v => v).ToList();
        if (levels.Count < 11) { res.Valid = false; res.Why.Add($"スカッドが読めていない（{levels.Count}人）"); return res; }
        double At(int rank) => levels[Math.Min(rank, levels.Count) - 1];

        t.posi = Settings.Current.focusPositions.Length > 0 ? Settings.Current.focusPositions : new Scouting.Template().posi;
        t.ability = ToStars(At(14));
        t.potential = OpenPotential;
        t.minAge = 17; t.maxAge = 27;
        t.priority = 1;
        res.Why.Add($"能力：スカッド14番手の水準（★{t.ability}）");
        res.Why.Add("潜在は不問。★4以上で加点");

        if (mode == "sd")
        {
            var director = await SdProfile.Read();
            int? ja = director?.Attr("選手の実力判定"), jp = director?.Attr("選手の潜在能力判定");
            if (ja >= 15) { t.ability = Math.Max(0.5, t.ability - 0.5); res.Why.Add("SDの実力判定が高い：見抜けるので能力の線を下げて広く"); }
            else if (ja <= 10) { t.ability = Math.Min(5, t.ability + 0.5); res.Why.Add("SDの実力判定が高くない：確実な選手だけ"); }
            if (jp >= 15) { t.minAge = 16; res.Why.Add("SDの潜在判定が高い：若手と伸びしろに賭ける"); }
            else if (jp <= 10) { t.minAge = 21; res.Why.Add("SDの潜在判定が高くない：伸びしろは当てにしない"); }
            if (ja == null && jp == null) res.Why.Add("SDの能力値が読めないのでアプリ基準のまま");
            // the age range from the DoF too (the fixed 17–27 limit lifted): his age tendency (U-22 /
            // U-24) is the upper line; without one he looks up to 29, the end of a player's peak
            if (SdJudgement.Current.PreferredMaxAge is int sdAge) { t.maxAge = sdAge; res.Why.Add($"SDの年齢の傾向：{sdAge}歳まで"); }
            else { t.maxAge = 29; res.Why.Add("SDに年齢の傾向なし：29歳まで"); }
        }
        t.ability = Math.Min(t.ability, 3.0);
        return res;
    }
}
