using BestCrush.Domain.Models;
using BestCrush.Domain.Services;

namespace BestCrush.Components.Pure;

public readonly record struct CrushingResultSummary(double? RuneValue, double? Gain, double? Cost,
    Characteristic? RuneFocus = null, long? FocusRuneIconId = null)
{
    public CrushingResultOverview? Overview { get; init; }
    public double? RoiPercent => Cost is > 0 ? Gain / Cost * 100 : null;
}

public sealed record CrushingResultOverview(double? CraftCost, double? PurchaseCost, double? SuggestedSale,
    ForgemagingCrushContext Coefficient, double? AcquisitionCost = null, string? AcquisitionLabel = null);
