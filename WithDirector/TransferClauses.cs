using System.Globalization;
using System.Text.RegularExpressions;

namespace WithDirector;

internal static class TransferClauses
{
    const string Money = @"[€£]\s*[\d,.]+\s*(?:億|万|千|[MKmk]|bn)?";
    static readonly Regex DatedPayment = new(@"^(分割払い[^：:]*?)[：:]\s*(\d+)/(\d+)\s*-", RegexOptions.CultureInvariant);
    static readonly Regex InlinePayment = new($@"^分割払い費用（\d+か月ごと）\s+({Money})の(\d+)回払い$", RegexOptions.CultureInvariant);

    internal readonly record struct Amount(char Currency, double Value)
    {
        internal double? InPounds(double euroRate) => TransferCurrency.ToPounds(Currency, Value, euroRate);
    }

    internal sealed record GuaranteedBreakdown(Amount Cash, Amount DisplayedTotal, double Installments, bool HasInstallments)
    {
        internal double? InPounds(double euroRate, double? nativeCash = null)
        {
            double? cash = nativeCash ?? Cash.InPounds(euroRate);
            if (cash is not >= 0 || !double.IsFinite(cash.Value)) return null;
            // Keep FM's native pound amount for the upfront clause. Its display value can be rounded.
            if (!HasInstallments)
                return nativeCash != null && Cash.Value > 0 ? cash * (DisplayedTotal.Value / Cash.Value) : DisplayedTotal.InPounds(euroRate);
            return new Amount(Cash.Currency, Installments).InPounds(euroRate) is double scheduled
                && double.IsFinite(cash.Value + scheduled) ? cash + scheduled : null;
        }
    }

    static Amount? OneAmount(string text, bool entireField = false)
    {
        if (string.IsNullOrWhiteSpace(text) || text.IndexOfAny(new[] { '$', '¥', '%', '％' }) >= 0) return null;
        var matches = Regex.Matches(text, entireField ? $@"^\s*({Money})\s*$" : Money);
        if (matches.Count != 1 || Verdict.Money(matches[0].Value, upper: false) is not double amount
            || !double.IsFinite(amount) || amount < 0) return null;
        return new(matches[0].Value.TrimStart()[0], amount);
    }

    internal static GuaranteedBreakdown ReadGuaranteedBreakdown(List<object> source)
    {
        if (source == null) return null;
        var rows = source.OfType<Dictionary<string, object>>().Select(row => (
            Label: row.GetValueOrDefault("ptvl") as string, Text: row.GetValueOrDefault("qvJ6") as string)).ToList();
        if (rows.Count != source.Count || rows.Count(row => row.Label == "移籍金") != 1
            || rows.Count(row => row.Label == "合計") != 1) return null;
        if (OneAmount(rows.Single(row => row.Label == "移籍金").Text, entireField: true) is not { } cash
            || OneAmount(rows.Single(row => row.Label == "合計").Text, entireField: true) is not { } total
            || total.Currency != cash.Currency || total.Value < cash.Value) return null;

        var scheduled = rows.Where(row => row.Label is not ("移籍金" or "合計")).Select(row =>
            (Label: DatedPayment.Match(row.Label ?? ""), Amount: OneAmount(row.Text, entireField: true))).ToList();
        if (scheduled.Any(row => !row.Label.Success || row.Amount?.Currency != cash.Currency)) return null;
        double installments = 0;
        foreach (var group in scheduled.GroupBy(row => row.Label.Groups[1].Value))
        {
            var payments = group.ToList();
            var first = payments[0].Amount.Value;
            var numbers = new HashSet<int>();
            foreach (var payment in payments)
            {
                if (payment.Amount != first
                    || !int.TryParse(payment.Label.Groups[2].Value, NumberStyles.None, CultureInfo.InvariantCulture, out int index)
                    || !int.TryParse(payment.Label.Groups[3].Value, NumberStyles.None, CultureInfo.InvariantCulture, out int count)
                    || count != payments.Count || index < 1 || index > count || !numbers.Add(index)) return null;
            }
            if (first.Value <= 0) return null;
            // The amount shown on each dated row is the full schedule, not the amount of that payment.
            installments += first.Value;
        }
        return new(cash, total, installments, scheduled.Count > 0);
    }

    internal static bool MatchesCash(GuaranteedBreakdown breakdown, string description)
        => breakdown != null && OneAmount(description, entireField: true) == breakdown.Cash;

    internal static double? ReadClauseAmount(string text, double euroRate)
        => OneAmount(text, entireField: true)?.InPounds(euroRate);

    internal enum LoanKind { Unknown, Obligation, ConditionalPurchase, PaymentSchedule, SellerCost, SellerRight }
    internal sealed record LoanClause(LoanKind Kind, Amount? Amount, int Payments = 1)
    {
        internal double? InPounds(double euroRate) => Amount is { } amount
            ? (amount with { Value = amount.Value * Payments }).InPounds(euroRate) : null;
    }

    internal static LoanClause ReadLoanClause(string line)
    {
        if (line.StartsWith("買取義務金 ", StringComparison.Ordinal))
            return new(LoanKind.Obligation, OneAmount(line["買取義務金 ".Length..], entireField: true));
        if (line.StartsWith("分割払い費用", StringComparison.Ordinal))
        {
            var match = InlinePayment.Match(line);
            if (match.Success && int.TryParse(match.Groups[2].Value, NumberStyles.None, CultureInfo.InvariantCulture, out int count)
                && count > 1)
                return new(LoanKind.PaymentSchedule, OneAmount(match.Groups[1].Value, entireField: true), count);
            return new(LoanKind.PaymentSchedule, null);
        }
        if (line.StartsWith("売却クラブの", StringComparison.Ordinal)) return new(LoanKind.SellerCost, OneAmount(line));
        if (line.StartsWith("次回売却益の配分", StringComparison.Ordinal)
            || line.StartsWith("次回移籍金の配分", StringComparison.Ordinal)
            || line.StartsWith("買い戻し", StringComparison.Ordinal)
            || line.StartsWith("親善試合", StringComparison.Ordinal))
            return new(LoanKind.SellerRight, null);
        if (line.Contains("買取金額", StringComparison.Ordinal) || line.StartsWith("買取オプション", StringComparison.Ordinal))
            return new(LoanKind.ConditionalPurchase, OneAmount(line));
        return new(LoanKind.Unknown, null);
    }

    internal static bool IsPaymentFor(LoanClause schedule, LoanClause obligation)
        => schedule.Kind == LoanKind.PaymentSchedule && obligation.Kind == LoanKind.Obligation
            && schedule.Amount is { Value: > 0 } payment && obligation.Amount is { Value: > 0 } total
            && payment.Currency == total.Currency && payment.Value * schedule.Payments == total.Value;
}
