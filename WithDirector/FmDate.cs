using System.Text.RegularExpressions;

namespace WithDirector;

// FM's own date text ("GameDate { Data1 = 265822208, … }")
internal static class FmDate
{
    internal static DateTime? Read(string value)
    {
        var match = Regex.Match(value ?? "", @"\bData1\s*=\s*(\d+)");
        if (!int.TryParse(match.Groups[1].Value, out var encoded)) return null;
        int year = encoded >> 17, day = (encoded >> 8) & 0x1ff;
        return year is >= 1 and <= 9999 && day >= 1 && day <= (DateTime.IsLeapYear(year) ? 366 : 365)
            ? new DateTime(year, 1, 1).AddDays(day - 1) : null;
    }
}
