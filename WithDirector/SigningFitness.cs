namespace WithDirector;

internal static class SigningFitness
{
    internal static string ReportBlock(Verdict.Candidate p)
        => p != null && p.Injured != false && p.Cons?.Any(x => x?.Contains("長期故障中") == true || x?.Contains("長期離脱中") == true) == true
            ? "長期故障中のため獲得対象外" : null;

    internal static string MedicalBlock(bool? injured, string estimate)
    {
        if (injured == false) return null;
        if (injured == null) return "ERROR 負傷の有無を確認できない。自動提示停止";
        if (InjuryCover.ParseDays(estimate) is not { } span || span.Longest <= 0 || span.Shortest > span.Longest)
            return "ERROR 負傷中、復帰時期を確認できない。自動提示停止";
        return span.Longest >= 90 ? $"長期離脱の可能性（{estimate}）。自動提示停止" : null;
    }

    internal static async Task<string> Check(long id)
    {
        var scope = Ctx.Scope;
        long context = OfferPolicy.TransferActivityId(scope.Session, "1198877028");
        const string error = "ERROR 負傷確認時に選手・セーブを照合できない。自動提示停止";
        if (id <= 0 || context <= 0 || scope.Save == null) return error;
        string reference = $"PersonReference[825307168:28,1198877028:{context},1685218662:{id}]";
        const string who = "sdFit", flag = who + ".IsInjured", current = who + ".CurrentInjury";
        var data = await Game.ReadRosterFields(new[] { (who, reference) }, new[] { who, flag }, 3);
        if (scope != Ctx.Scope || data.GetValueOrDefault(who) as string != reference) return error;
        if (data.GetValueOrDefault(flag) is not true) return MedicalBlock(data.GetValueOrDefault(flag) as bool?, null);
        var detail = await Game.ReadRosterFields(new[] { (who, reference) }, new[] { who, current }, 4);
        if (scope != Ctx.Scope || detail.GetValueOrDefault(who) as string != reference) return error;
        var injury = detail.GetValueOrDefault(current) as Dictionary<string, object>;
        return MedicalBlock(true, injury?.GetValueOrDefault("takg") as string);
    }
}
