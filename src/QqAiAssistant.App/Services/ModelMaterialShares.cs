namespace QqAiAssistant.App.Services;

internal static class ModelMaterialShares
{
    public static int[] FromBytes(IReadOnlyList<long> bytes)
    {
        var total = bytes.Sum(value => (decimal)Math.Max(0L, value));
        var shares = new int[bytes.Count];
        if (total == 0) return shares;

        // Give leftover percentage points to the largest fractional parts so that
        // all the labels describe one composition and add up to exactly 100.
        var remainder = new decimal[bytes.Count];
        for (var index = 0; index < bytes.Count; index++)
        {
            var exact = Math.Max(0L, bytes[index]) * 100m / total;
            shares[index] = (int)exact;
            remainder[index] = exact - shares[index];
        }
        foreach (var index in Enumerable.Range(0, bytes.Count).OrderByDescending(index => remainder[index])
            .Take(100 - shares.Sum()))
            shares[index]++;
        return shares;
    }
}
