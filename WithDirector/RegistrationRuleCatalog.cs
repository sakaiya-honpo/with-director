using System.Text.Json;

namespace WithDirector;

internal static class RegistrationRuleCatalog
{
    const string FileName = "registration-rules.json";
    sealed record Source(string Article, string Url);
    internal sealed record Check(int? FmCode, string Label, int Standard, int? LowerException);
    sealed record Profile(string[] Aliases, int SeasonStartYear, string Edition, Source[] Sources, Check[] Checks, string[] Notes,
        string FmObservedIn);
    sealed record Coverage(string CheckedIn, string[] RequiredLeagues);
    sealed record Catalog(int SchemaVersion, Profile[] Competitions, Coverage RequiredCoverage);

    static readonly Lazy<Catalog> Database = new(() =>
    {
        try
        {
            string path = Path.Combine(AppContext.BaseDirectory, FileName);
            var options = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };
            var catalog = JsonSerializer.Deserialize<Catalog>(File.ReadAllText(path), options);
            if (catalog is not { SchemaVersion: 1, Competitions.Length: > 0 }
                || catalog.Competitions.Any(profile => !Valid(profile))
                || catalog.Competitions.SelectMany(profile => profile.Aliases.Select(alias => (profile.SeasonStartYear, alias.Trim().ToUpperInvariant())))
                    .GroupBy(key => key).Any(group => group.Count() > 1)) return null;
            return catalog;
        }
        catch (Exception error) when (error is JsonException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    });

    static bool Valid(Profile profile)
        => profile is { SeasonStartYear: >= 1900 and < 9999, Aliases.Length: > 0, Checks.Length: > 0, Sources.Length: > 0 }
            && !string.IsNullOrWhiteSpace(profile.Edition) && profile.Aliases.All(alias => !string.IsNullOrWhiteSpace(alias))
            && profile.Checks.All(check => check is { Standard: > 0 } && (check.FmCode == null || check.FmCode > 0) && !string.IsNullOrWhiteSpace(check.Label)
                && (check.LowerException == null || check.LowerException > 0 && check.LowerException < check.Standard))
            && profile.Checks.Where(check => check.FmCode.HasValue).GroupBy(check => check.FmCode).All(group => group.Count() == 1)
            && profile.Sources.All(source => source != null && !string.IsNullOrWhiteSpace(source.Article)
                && (source.Url == null && !string.IsNullOrWhiteSpace(profile.FmObservedIn)
                    || Uri.TryCreate(source.Url, UriKind.Absolute, out var url) && url.Scheme == Uri.UriSchemeHttps));

    static bool Matches(Profile profile, string competition)
        => profile.Aliases.Any(alias => string.Equals(alias.Trim(), competition?.Trim(), StringComparison.OrdinalIgnoreCase));

    internal static string DescribeCoverage()
    {
        var db = Database.Value;
        if (db?.RequiredCoverage is not { RequiredLeagues.Length: > 0 } coverage) return null;
        var missing = coverage.RequiredLeagues.Where(name => !db.Competitions.Any(profile => Matches(profile, name))).ToList();
        return $"規則データベース：必須リーグ {coverage.RequiredLeagues.Length - missing.Count}/{coverage.RequiredLeagues.Length}件（{coverage.CheckedIn}）"
            + (missing.Count == 0 ? "" : $"。未収録 {string.Join("、", missing)}");
    }

    internal static string Compare(Check check, IReadOnlyList<RegistrationEvidence.Rule> rules)
    {
        if (check.FmCode == null) return $"{check.Label} 資料 {check.Standard}（FMの対応項目未確認）";
        var matches = rules?.Where(rule => rule.Code == check.FmCode).Take(2).ToList();
        int? limit = matches is { Count: 1 } ? matches[0].Limit : null;
        string status = limit == check.Standard ? "一致"
            : limit == null ? "未確認"
            : limit >= check.LowerException && limit < check.Standard ? "例外・減枠の範囲（適用条件は未確認）"
            : "差あり・FM優先";
        return $"{check.Label} FM {limit?.ToString() ?? "未確認"}／資料 {check.Standard}（{status}）";
    }

    internal static IEnumerable<string> Describe(RegistrationEvidence.Competition competition, DateTime? day, bool details)
    {
        var profiles = Database.Value?.Competitions;
        if (profiles == null)
        {
            if (details) yield return $"    実規則照合：{FileName}を読めない";
            yield break;
        }
        var matches = profiles.Where(profile => Matches(profile, competition.Name))
            .OrderByDescending(profile => profile.SeasonStartYear).ToArray();
        int? season = day is DateTime date ? date.Year - (date.Month < 7 ? 1 : 0) : null;
        var chosen = matches.FirstOrDefault(profile => profile.SeasonStartYear <= season) ?? matches.LastOrDefault();
        if (chosen == null)
        {
            yield return competition.RulesRead ? "    規則データベース未収録。現行FMの規定を使用"
                : "    規則データベース未収録。現行FMの規定は未確認";
            yield break;
        }
        string scope = season == chosen.SeasonStartYear ? "" : "、別シーズンまたは日付未確認のため参考照合";
        string source = chosen.FmObservedIn == null ? "公式資料" : $"FM観測記録 {chosen.FmObservedIn}";
        string priority = competition.RulesRead ? "現行FM優先" : "現行FM規定未確認";
        yield return $"    規定照合（{chosen.Edition}、{source}{scope}、{priority}）　{string.Join("／", chosen.Checks.Select(check => Compare(check, competition.RuleCounts)))}";
        if (!details) yield break;
        foreach (var note in chosen.Notes ?? Array.Empty<string>()) yield return "    実規則の補足：" + note;
        foreach (var reference in chosen.Sources)
            yield return "    出典：" + reference.Article + (reference.Url == null ? "" : " " + reference.Url);
    }
}
