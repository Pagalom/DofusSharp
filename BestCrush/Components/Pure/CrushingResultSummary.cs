using BestCrush.Domain.Models;
using BestCrush.Domain.Services;
using BestCrush.Models;
using BestCrush.Services;

namespace BestCrush.Components.Pure;

public readonly record struct CrushingResultSummary(double? RuneValue, double? Gain, double? Cost,
    Characteristic? RuneFocus = null, long? FocusRuneIconId = null)
{
    public CrushingFocusChoice? Choice { get; init; }
    public CrushingResultOverview? Overview { get; init; }
    public double? RoiPercent => Cost is > 0 ? Gain / Cost * 100 : null;
}

public sealed record CrushingResultOverview(double? CraftCost, double? PurchaseCost,
    ForgemagingCrushContext Coefficient, bool IsOwned = false, double? AcquisitionCost = null,
    EquipmentAcquisitionKind? Origin = null)
{
    public static EquipmentAcquisitionKind? Route(ProfitabilityFilterMode mode, double? craft, double? purchase) =>
        mode switch
        {
            ProfitabilityFilterMode.Craft => craft.HasValue ? EquipmentAcquisitionKind.Craft : null,
            ProfitabilityFilterMode.Purchase => purchase.HasValue ? EquipmentAcquisitionKind.Purchase : null,
            _ when craft.HasValue && (!purchase.HasValue || craft < purchase) => EquipmentAcquisitionKind.Craft,
            _ when purchase.HasValue => EquipmentAcquisitionKind.Purchase,
            _ => null
        };
}
