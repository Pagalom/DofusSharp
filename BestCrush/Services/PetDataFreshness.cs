using BestCrush.Domain.Models;

namespace BestCrush.Services;

// These are review statuses, never expiration dates for stored values.
public static class PetDataFreshness
{
    public static readonly TimeSpan PriceFreshFor = DataFreshnessEvaluator.PriceFreshFor;
    public static readonly TimeSpan PriceReviewAfter = DataFreshnessEvaluator.PriceReviewAfter;
    public static DataFreshness Price(DateTime observedAtUtc, DateTime? nowUtc = null) =>
        DataFreshnessEvaluator.MarketPrice(observedAtUtc, nowUtc);
    public static string PriceTooltip(DateTime observedAtUtc,DateTime? nowUtc=null)=>
        $"Prix {Price(observedAtUtc,nowUtc) switch {DataFreshness.Fresh=>"à jour",DataFreshness.Aging=>"passable",_=>"obsolète : à actualiser à l’HDV"}} · {observedAtUtc.ToLocalTime():dd/MM HH:mm}";
}
