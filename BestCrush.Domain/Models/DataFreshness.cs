namespace BestCrush.Domain.Models;

public enum DataFreshness
{
    Fresh,
    Aging,
    Stale
}

public static class DataFreshnessEvaluator
{
    public static DataFreshness Evaluate(
        DateTime observedAtUtc,
        DateTime? nowUtc = null)
    {
        DateTime now =
            nowUtc ?? DateTime.UtcNow;

        TimeSpan age =
            now - observedAtUtc;

        if (age < TimeSpan.FromMinutes(30))
        {
            return DataFreshness.Fresh;
        }

        if (age < TimeSpan.FromHours(12))
        {
            return DataFreshness.Aging;
        }

        return DataFreshness.Stale;
    }

    public static readonly TimeSpan PriceFreshFor = TimeSpan.FromMinutes(30);
    public static readonly TimeSpan PriceReviewAfter = TimeSpan.FromHours(72);
    public static DataFreshness MarketPrice(DateTime observedAtUtc, DateTime? nowUtc = null)
    {
        var age = (nowUtc ?? DateTime.UtcNow) - observedAtUtc;
        return age < PriceFreshFor ? DataFreshness.Fresh : age < PriceReviewAfter ? DataFreshness.Aging : DataFreshness.Stale;
    }

    public static DataFreshness Worst(
        IEnumerable<MarketPriceObservation> observations,
        DateTime? nowUtc = null)
    {
        return observations
            .Select(observation =>
                observation.ObjectType == MarketObjectType.Rune
                    ? MarketPrice(observation.ObservedAtUtc, nowUtc)
                    : Evaluate(observation.ObservedAtUtc, nowUtc))
            .Max();
    }
}