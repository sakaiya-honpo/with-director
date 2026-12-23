namespace WithDirector;

// Language and personality in the DoF's judgement. Only what FM shows the manager: the languages on the profile,
// the personality word and the scouts' adaptation remarks. They move the score, so the order of offers; the points
// themselves are never written out.
internal static class CharacterFit
{
    internal sealed record Factor(double Points, string Text);

    // the languages of our club's country as FM lists them (human.Club.Nation.SpokenLanguages, 「ドイツ語」);
    // null = not read, languages are then not judged
    internal static string ClubLanguages;

    const string English = "英語";

    // FM27's personality words, as its Japanese language file has them (English in the comments). A word listed whole
    // counts as listed; another 「やや」 word counts half of its plain one. Those that mark an exceptional professional
    // count the most. Reworked from the language file and the fan analyses of how FM forms a
    // personality from 意志の強さ and the hidden attributes: 頑固 and 立ち直りが早い were
    // missing, 熱心 and 意欲的 (意志の強さ 18+) were too light, three words did not exist in FM27.
    static readonly Dictionary<string, double> Personalities = new()
    {
        ["模範的"] = 1.0, ["模範的プロフェッショナル"] = 1.0,                          // Model Citizen, Model Professional
        ["完璧主義者"] = 0.9, ["プロフェッショナル"] = 0.9, ["高いプロ意識"] = 0.9,      // Perfectionist, Professional
        ["徹底したプロ意識"] = 0.9, ["非常に高いプロ意識"] = 0.9, ["生粋のリーダー"] = 0.9, // Ultra/Highly Professional, Born Leader
        ["カリスマ的リーダー"] = 0.8, ["リーダー"] = 0.8,                              // Charismatic Leader, Leader
        // the rest are common: a light plus only
        ["頑固"] = 0.3, ["熱心"] = 0.3, ["意欲的"] = 0.3,                              // Resolute, Driven, Determined
        ["ややプロ意識が高い"] = 0.2, ["やや高いプロ意識"] = 0.2,                      // Fairly Professional
        ["意志が固い"] = 0.2, ["立ち直りが早い"] = 0.2,                                // Iron Willed, Resilient
        ["活発"] = 0.15, ["やや意欲的"] = 0.15,                                        // Spirited (Robertson), Fairly Determined
        ["気まぐれ"] = -0.7, ["怠慢"] = -0.7, ["無頓着"] = -0.7,                       // Temperamental, Slack, Casual
        ["意気地がない"] = -0.6, ["打たれ弱い"] = -0.6, ["自信に欠ける"] = -0.6,        // Spineless, Easily Discouraged, Low Self-Belief
        ["野心がない"] = -0.5, ["移り気"] = -0.5,                                      // Unambitious, Fickle
    };

    internal static List<Factor> For(Verdict.Candidate player)
    {
        var factors = new List<Factor>();
        var sd = SdJudgement.Current;
        if (Language(player.Languages, ClubLanguages, sd.AdaptationConcern) is { } language) factors.Add(language);
        if (Personality(player, sd.PersonalityConcern) is { } personality) factors.Add(personality);
        if (Verdict.AdaptationInformation(player) != null)
            foreach (var note in player.AdaptationNotes)
            {
                // the language remarks are left out: the profile's languages say it directly
                if (note.Contains("・言語")) continue;
                bool concern = note.StartsWith("懸念", StringComparison.Ordinal);
                factors.Add(new(concern ? -0.3 * sd.AdaptationConcern : 0.2, note[(note.IndexOf('・') + 1)..]));
            }
        return factors;
    }

    internal static double Points(Verdict.Candidate player) => For(player).Sum(factor => factor.Points);

    // knowing the league's language counts for him; outside an English-speaking league, not knowing it counts against
    internal static Factor Language(List<string> spoken, string clubLanguages, double concern)
    {
        var league = (clubLanguages ?? "").Split(new[] { '、', ',', '／' }, StringSplitOptions.RemoveEmptyEntries)
            .Select(name => name.Split('（')[0].Trim()).Where(name => name.Length > 0).ToList();
        if (league.Count == 0 || spoken == null || spoken.Count == 0) return null;
        var known = spoken.Select(entry => (Text: entry.Trim(), Name: entry.Split('（')[0].Trim()))
            .Where(entry => league.Contains(entry.Name))
            .Select(entry => (entry.Text, Points: entry.Text.Contains("流暢") ? 0.4 : entry.Text.Contains("基礎") ? 0.15 : 0.3))
            .OrderByDescending(entry => entry.Points).FirstOrDefault();
        if (known.Text != null) return new(known.Points, known.Text);
        return league.Contains(English) ? null : new(-0.5 * concern, $"{string.Join("・", league)}の知識がない");
    }

    static string Word(Verdict.Candidate player)
        => Verdict.PersonalityInformation(player) == null ? null : player.Personality.Trim();

    static Factor Personality(Verdict.Candidate player, double concern)
    {
        if (Word(player) is not string word) return null;
        double points = WordPoints(word);
        if (points == 0) return null;
        return new(points < 0 ? points * concern : points, "性格 " + word);
    }

    // how a personality word reads on its own; 0 = nothing is made of it
    internal static double WordPoints(string word)
    {
        word = word?.Trim() ?? "";
        if (Personalities.TryGetValue(word, out double whole)) return whole;
        bool slightly = word.StartsWith("やや", StringComparison.Ordinal);
        if (!slightly || !Personalities.TryGetValue(word[2..], out double points)) return 0;
        return points / 2;
    }

    // a veteran kept or signed as a squad player for his character (性格だけで判断): the words above
    // from 活発・やや意欲的 up (any good word; the rare ones come first when the places are picked)
    internal const double VeteranLine = 0.15;
    internal static bool VeteranCharacter(string word) => !string.IsNullOrWhiteSpace(word) && WordPoints(word) >= VeteranLine;

    // a signing made for what he may become: these personalities are not expected to get there
    internal static bool StallsGrowth(Verdict.Candidate player)
        => Word(player) is "野心がない" or "打たれ弱い" or "自信に欠ける" or "意気地がない" or "怠慢" or "無頓着";
}
