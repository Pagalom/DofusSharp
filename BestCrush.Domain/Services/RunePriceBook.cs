using System.Collections.ObjectModel;
using System.Runtime.CompilerServices;
using BestCrush.Domain.Models;

namespace BestCrush.Domain.Services;

public sealed record RuneQuote(MarketPriceObservation Reference)
{
    public double UnitPrice => (double)Reference.Price / Reference.Quantity;
    public DataFreshness Freshness => DataFreshnessEvaluator.MarketPrice(Reference.ObservedAtUtc);

    internal MarketValueResult Value(double quantity) => new(quantity * UnitPrice,
        quantity % Reference.Quantity != 0, [Reference]) { UnitValuation = new(quantity, Reference) };
}

// The read cache replaces its immutable array on invalidation. Retain the index
// only while that revision is in use, including when several views share it.
internal sealed class RunePriceBook : ReadOnlyDictionary<(long, int), MarketPriceObservation>
{
    private static readonly ConditionalWeakTable<IReadOnlyList<MarketPriceObservation>, RunePriceBook> Books = new();
    private readonly Dictionary<long, RuneQuote> _quotes = [];

    private RunePriceBook(IReadOnlyList<MarketPriceObservation> rows)
        : base(rows.ToDictionary(x => (x.DofusDbId, x.Quantity)))
    {
        foreach (var group in rows.GroupBy(x => x.DofusDbId))
            if (RuneMarketRanking.Reference(group) is { } reference)
                _quotes[group.Key] = new(reference);
    }

    internal static RunePriceBook For(IReadOnlyList<MarketPriceObservation> rows) =>
        Books.GetValue(rows, static revision => new(revision));

    internal RuneQuote? Quote(long id) => _quotes.GetValueOrDefault(id);
}
