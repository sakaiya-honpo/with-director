using System.Globalization;

namespace WithDirector;

// Transfer amounts stored by FM are pounds. An amount copied from the UI uses the currency in its own text.
internal static class TransferCurrency
{
    static bool poundDisplay;

    internal static double DisplayRate => poundDisplay ? 1 : Math.Max(0.01, Settings.Current.gbpPerEuro);

    static char? CurrencyOf(string text)
    {
        if (text == null) return null;
        var symbols = text.Where(ch => char.GetUnicodeCategory(ch) == UnicodeCategory.CurrencySymbol)
            .Distinct().Take(2).ToList();
        return symbols.Count == 1 && (symbols[0] is '£' or '€') ? symbols[0] : null;
    }

    internal static void ReadDisplayCurrency(string text)
    {
        if (CurrencyOf(text) is char currency) poundDisplay = currency == '£';
    }

    internal static double? ToPounds(string text, double? amount, double? euroRate = null)
        => CurrencyOf(text) is char currency && amount is double value
            ? ToPounds(currency, value, euroRate ?? Settings.Current.gbpPerEuro) : null;

    internal static double? ToPounds(char currency, double amount, double euroRate)
    {
        double rate = currency == '£' ? 1 : currency == '€' ? euroRate : 0;
        double result = amount * rate;
        return double.IsFinite(rate) && rate > 0 && double.IsFinite(result) && amount >= 0 ? result : null;
    }
}
