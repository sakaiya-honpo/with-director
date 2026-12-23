namespace WithDirector;

internal static class Statistics
{
    // Values must be sorted. An even sample has two middle values of equal weight.
    internal static double? Median(IReadOnlyList<double> sorted)
    {
        int middle = sorted.Count / 2;
        if (sorted.Count == 0) return null;
        return sorted.Count % 2 == 0 ? sorted[middle - 1] / 2 + sorted[middle] / 2 : sorted[middle];
    }
}
