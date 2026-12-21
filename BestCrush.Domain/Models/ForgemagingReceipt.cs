namespace BestCrush.Domain.Models;

// Keep the outcome breakdown in crush history. Never reprice spent runes from today's market.
public sealed record ForgemagingReceiptLine(string Name, long? IconId, int Count, double KnownCost,
    int Unpriced, IReadOnlyDictionary<ForgemagingOutcome, int> Outcomes)
{
    public double? UnitPrice => Count > 0 && Unpriced == 0 ? KnownCost / Count : null;
}

public sealed class ForgemagingReceipt
{
    public static readonly ForgemagingReceipt Empty = new([]);
    public IReadOnlyList<CrushFmRuneUse> Breakdown { get; }
    public IReadOnlyList<ForgemagingReceiptLine> Lines { get; }
    public int Count { get; }
    public double KnownCost { get; }
    public int Unpriced { get; }

    private ForgemagingReceipt(CrushFmRuneUse[] breakdown)
    {
        Breakdown = breakdown;
        Lines = breakdown.GroupBy(row => (row.RuneId, Legacy: row.RuneId == 0 ? row.Name : null))
            .Select(g => new ForgemagingReceiptLine(g.First().Name, g.Select(r => r.IconId).FirstOrDefault(id => id > 0),
                g.Sum(r => r.Count), g.Sum(r => r.KnownCost), g.Sum(r => r.Unpriced),
                g.GroupBy(r => r.Outcome).ToDictionary(o => o.Key, o => o.Sum(r => r.Count))))
            .OrderBy(row => row.Name, StringComparer.CurrentCultureIgnoreCase).ToArray();
        Count = Lines.Sum(row => row.Count);
        KnownCost = Lines.Sum(row => row.KnownCost);
        Unpriced = Lines.Sum(row => row.Unpriced);
    }

    public static ForgemagingReceipt FromHistory(IEnumerable<CrushFmRuneUse> rows) => new(rows.ToArray());

    private static IEnumerable<(ForgemagingRune Rune, int RuneCount, ForgemagingOutcome Outcome)> Consumed(
        IEnumerable<ForgemagingAttempt> attempts)
    {
        foreach (var attempt in attempts)
        {
            yield return (attempt.Rune, attempt.RuneCount, attempt.Outcome);
            if (attempt.Signature is { } signature)
                yield return (signature, 1, ForgemagingOutcome.Unconfirmed);
        }
    }

    public static ForgemagingReceipt FromAttempts(IEnumerable<ForgemagingAttempt> attempts) =>
        new(Consumed(attempts).GroupBy(a => (a.Rune.Id, a.Outcome))
            .Select(g => new CrushFmRuneUse(g.First().Rune.Name, g.Key.Outcome, g.Sum(a => a.RuneCount),
                g.Sum(a => (a.Rune.UnitPrice ?? 0) * a.RuneCount),
                g.Where(a => a.Rune.UnitPrice is null).Sum(a => a.RuneCount))
                { RuneId = g.Key.Id, IconId = g.First().Rune.IconId })
            .OrderBy(row => row.Name).ThenBy(row => row.Outcome).ToArray());
}
