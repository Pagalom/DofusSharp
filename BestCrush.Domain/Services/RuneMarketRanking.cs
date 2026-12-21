using BestCrush.Domain.Models;

namespace BestCrush.Domain.Services;

public static class RuneMarketRanking
{
    public static double? Ratio(double? weight, long? price1, long? price10, long? price100, long? price1000) =>
        weight is > 0 && double.IsFinite(weight.Value) && Reference(price1, price10, price100, price1000) is { } quote
            ? quote.Price / (double)quote.Lot / weight.Value : null;

    public static double? Weight(Rune rune)
    {
        if (!Enum.IsDefined(rune.Characteristic)) return null;
        double baseWeight = rune.Characteristic.GetBasicRuneWeight();
        double statWeight = rune.Characteristic.GetWeight();
        if (!double.IsFinite(baseWeight) || !double.IsFinite(statWeight) || baseWeight <= 0 || statWeight <= 0)
            return null;
        return ForgemagingDataService.RuneGain(rune.Name, rune.Characteristic) * statWeight;
    }

    public static (int Lot, long Price)? Reference(long? price1, long? price10, long? price100, long? price1000)
    {
        (int Lot, long? Price)[] quotes = [(1, price1), (10, price10), (100, price100), (1000, price1000)];
        return quotes.Where(quote => quote.Price is > 0).OrderBy(quote => (decimal)quote.Price!.Value / quote.Lot)
            .Select(quote => ((int Lot, long Price)?)(quote.Lot, quote.Price!.Value)).FirstOrDefault();
    }

    public static RuneQuote? Quote(long id, IReadOnlyDictionary<(long, int), MarketPriceObservation> prices)
    {
        if (prices is RunePriceBook book) return book.Quote(id);
        // Reconstructed histories and filtered markets can also supply plain dictionaries.
        return Reference(prices.Values.Where(p => p.DofusDbId == id)) is { } reference ? new(reference) : null;
    }

    public static MarketPriceObservation? Reference(IEnumerable<MarketPriceObservation> observations) =>
        observations.Where(quote => quote.Quantity is 1 or 10 or 100 or 1000 && quote.Price > 0 && !quote.IsCleared)
            .OrderBy(quote => (decimal)quote.Price / quote.Quantity).ThenBy(quote => quote.Quantity).FirstOrDefault();
}
