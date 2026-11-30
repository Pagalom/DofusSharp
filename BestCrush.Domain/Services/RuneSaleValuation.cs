namespace BestCrush.Domain.Services;

/// <summary>The listing tax is applied once to gross crushing proceeds, never to market quotes.</summary>
public static class RuneSaleValuation
{
    public const double ListingTaxPercent = 2;
    public const double NetMultiplier = 1 - ListingTaxPercent / 100;

    public static double? AfterListingTax(double? grossValue) => grossValue * NetMultiplier;
}
