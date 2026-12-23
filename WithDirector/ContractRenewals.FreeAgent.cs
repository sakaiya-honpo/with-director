using System.Text.RegularExpressions;

namespace WithDirector;

// A player without a club (read): FM opens the same preliminary (825307168:78) and contract (:20) sessions
// as for a signing, with our club as the buyer. His preliminary talks usually carry one promise already,
// 「希望するポジションと役割を提供」, with the position he wants in its note.
internal static partial class ContractRenewals
{
    internal const string RolePromiseName = "希望するポジションと役割を提供";

    internal sealed record DirectContract(string Reference, bool Unemployed, bool? Willing, bool? ReadOnly,
        long CurrentClub, string ContractEnd, bool TransferTalks)
    {
        internal bool CanNegotiate => Willing == true && ReadOnly == false;
        internal bool Matches(long source, DateTime? end) => source == 0 ? Unemployed
            : end.HasValue && !Unemployed && CurrentClub == source && Verdict.PreContractEnd(ContractEnd, Ctx.CurrentGameDay) == end;
    }

    // the contract session of a player for our club, in this FM session; null when it cannot be made for sure
    internal static async Task<DirectContract> ReadDirectContract(long playerId)
    {
        if (playerId <= 0) return null;
        var (identity, _) = await Game.Rpc(new { op = "read", timeout = 5, paths = new[] { "human", "human.Club" } });
        var values = identity.FirstOrDefault() as Dictionary<string, object>;
        string manager = values?.GetValueOrDefault("human") as string, club = values?.GetValueOrDefault("human.Club") as string;
        var context = ContextId.Match(manager ?? "");
        long managerId = Planner.Id(manager), clubId = Planner.Id(club);
        if (!context.Success || managerId <= 0 || clubId <= 0 || ContextId.Match(club).Value != context.Value) return null;
        string playerRef = $"825307168:28,1198877028:{context.Groups[1].Value},1685218662:{playerId}";
        var player = Ref("freePlayer", playerRef);
        var (person, _) = await Game.Rpc(player, Read(4, "@freePlayer.IsUnemployed"));
        if (Field(Map(person.LastOrDefault()), "@freePlayer.IsUnemployed") is not bool unemployed) return null;
        long currentClub = 0;
        string end = null;
        if (!unemployed)
        {
            var (employed, _) = await Game.Rpc(player, Read(4, "@freePlayer.ContractClub", "@freePlayer.FullContract.EndDateShortText"));
            var fields = Map(employed.LastOrDefault());
            currentClub = Planner.Id(Field(fields, "@freePlayer.ContractClub") as string);
            end = Field(fields, "@freePlayer.FullContract.EndDateShortText") as string;
        }
        string reference = $"825307168:20,1130527075:{clubId},1198877028:{context.Groups[1].Value},1348620377:{managerId},1348825715:{playerId}";
        var pre = await ReadPreContract(PreContractReference(new Session(null, reference, null, 0)));
        return new(reference, unemployed, Field(pre, "@renewalPre.IsWillingToEnterNegotiations") as bool?,
            Field(pre, "@renewalPre.NegotiationReadOnly") as bool?, currentClub, end,
            Field(pre, "@renewalPre.IsContractNegotiationForTransfer") is true);
    }

    internal static async Task<bool> HasDirectContractAction(string reference)
    {
        var before = await ReadStageButtons(PreContractReference(new Session(null, reference, null, 0)));
        return before.Any(button => (button.Label, button.Event) is ("約束を提案", 20)
            or ("約束の最終決定", 41) or ("契約の交渉", 140));
    }

    internal static async Task<(DateTime? Start, double? Compensation)> DirectContractTerms(string reference)
    {
        const string cost = "@direct.ContractNegotiationCompensationCost", warning = "@direct.HasCompensationWarning", start = "@direct.StartDate";
        var (reply, _) = await Game.Rpc(Ref("direct", reference), Read(3, cost, warning, start));
        var values = Map(reply.LastOrDefault());
        var startValue = Map(Field(Map(Field(values, start)), "ptvl"));
        var startDate = FmDate.Read(Field(startValue, "Cosd") as string);
        return (startDate, ParseCompensation(Field(values, cost) as string, Field(values, warning) as bool?));
    }

    internal static double? ParseCompensation(string text, bool? warning)
    {
        var match = Regex.Match(text?.Trim() ?? "", @"\A([£€])([0-9][0-9,]*(?:\.[0-9]+)?)\s*(千|万|億)?\z");
        if (!match.Success) return warning == false && string.IsNullOrWhiteSpace(text) ? 0 : null;
        double? displayed = Verdict.Money(match.Value, upper: false);
        if (displayed == 0) return warning == false ? 0 : null;
        // Abbreviated amounts are rounded in the FM display. Reserve through the next displayed increment.
        string unit = match.Groups[3].Value, digits = match.Groups[2].Value;
        double step = unit switch { "千" => 1_000, "万" => 10_000, "億" => 100_000_000, _ => 0 };
        int dot = digits.IndexOf('.');
        if (dot >= 0) step /= Math.Pow(10, digits.Length - dot - 1);
        return TransferCurrency.ToPounds(match.Value, displayed + step);
    }

    // the wage and total cost of the contract FM has drafted for him, with the wage the DoF allows instead of FM's
    internal static async Task<(double Wage, double Upfront, double Total)?> DraftEstimate(string reference, string group, double? wageAllowed)
    {
        var draft = await ReadDraft(new Session(null, reference, null, 0));
        if (EstimateCost(draft, Ctx.CurrentGameDay) is not { HasAddOns: true } cost
            || ContractDays(draft, Ctx.CurrentGameDay) is not double days) return null;
        double wage = wageAllowed ?? cost.WageGbp;
        var addOns = AcquisitionAddOnCost(draft.AddOns, days, 0, wage, group);
        if (addOns.Hold != null) return null;
        double upfront = draft.LoyaltyGbp.Value + draft.AgentFeeGbp.Value;
        return (cost.WageGbp, upfront, wage * days / 7 + upfront + addOns.Cost);
    }

    // the position a role promise's note asks for (「攻撃的ミッドフィルダー (C)として…」), as the app's group
    internal static string PromisedGroup(string note)
    {
        int end = note?.IndexOf("として", StringComparison.Ordinal) ?? -1;
        if (end <= 0) return null;
        string position = note[..end];
        string side = Regex.Match(position, @"[（(]([RLC/／ ]+)[）)]").Groups[1].Value;
        bool centre = side.Contains('C'), wide = side.Contains('R') || side.Contains('L');
        if (centre && wide) return null; // more than one position asked for
        if (position.Contains("ゴールキーパー")) return "GK";
        if (position.Contains("ウイングバック")) return "FB";
        if (position.Contains("守備的ミッドフィルダー")) return "DM";
        if (position.Contains("ストライカー")) return "ST";
        if (!centre && !wide) return null;
        if (position.Contains("攻撃的ミッドフィルダー")) return centre ? "AM" : "W";
        if (position.Contains("ミッドフィルダー")) return centre ? "CM" : "W";
        if (position.Contains("ディフェンダー")) return centre ? "CB" : "FB";
        return null;
    }

    // null when the preliminary talks carry no promise, or only the position he is being signed for
    static async Task<string> PromiseBlock(Dictionary<string, object> pre, string roleGroup)
    {
        var promises = List(Field(pre, "@renewalPre.PromisesList"));
        var additional = List(Field(pre, "@renewalPre.AdditionalPromisesList"));
        if (promises == null || additional == null)
            return $"予備交渉の約束一覧を取得できない（約束 {promises?.Count.ToString() ?? "未取得"}、追加 {additional?.Count.ToString() ?? "未取得"}）。";
        if (promises.Count == 0 && additional.Count == 0) return null;
        if (roleGroup == null) return $"予備交渉に約束 {promises.Count}件、追加の約束 {additional.Count}件。";
        var all = promises.Concat(additional).OfType<string>().Distinct().ToList();
        if (all.Count == 0) return "予備交渉の約束を読めない。";
        foreach (var item in all)
        {
            if (ReferenceText(item) is not string body) return "予備交渉の約束を読めない。";
            var (read, _) = await Game.Rpc(Ref("rolePromise", body),
                Read(4, "@rolePromise.Name", "@rolePromise.PromiseAdditionalNotes", "@rolePromise.PromiseRequiresLinkedValue"));
            var values = Map(read.LastOrDefault());
            string name = Field(values, "@rolePromise.Name") as string, note = Field(values, "@rolePromise.PromiseAdditionalNotes") as string;
            if (name != RolePromiseName || Field(values, "@rolePromise.PromiseRequiresLinkedValue") is not false
                || PromisedGroup(note) != Transfers.NormalizeOfferGroup(roleGroup))
                return $"予備交渉の約束「{name ?? "名称未確認"}」は獲る位置と合わないか、SDの権限外。{note}";
        }
        return null;
    }
}
