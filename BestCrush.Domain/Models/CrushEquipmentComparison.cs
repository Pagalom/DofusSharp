using System.Text.Json.Serialization;

namespace BestCrush.Domain.Models;

public sealed record CrushRuneComparison(string Name, double? Estimated, int Obtained)
{
    // Older history JSON only contains the display name.
    public long DofusDbId { get; init; }
}
public sealed record CrushFmRuneUse(string Name, ForgemagingOutcome Outcome, int Count, double KnownCost, int Unpriced)
{
    public long RuneId { get; init; }
    public long? IconId { get; init; }
}

public sealed record CrushInitialEstimate(double Value, double CoefficientPercent, CoefficientSource Source,
    Characteristic? Focus, bool Reconstructed = false);

public sealed record CrushCoefficientEstimate(double Percent, CoefficientSource Source);

public enum CrushFocusEvidence { Legacy, Unknown, Request, MultipleRuneTypes }

public sealed record CrushEquipmentComparison(
    double? EstimatedValue,
    double? ObtainedValue,
    Characteristic? EstimatedFocus,
    int FmRunes,
    double KnownFmCost,
    int UnpricedFmRunes,
    long? EstimatedCraftCost,
    IReadOnlyList<CrushRuneComparison> Runes)
{
    // EstimatedValue / EstimatedFocus retain their historical JSON names. They
    // describe the calculation at the observed coefficient, never the prior quote.
    public CrushInitialEstimate? Initial { get; init; }
    // A coefficient can be projected even when the roll or rune prices are missing.
    public CrushCoefficientEstimate? PredictedCoefficient { get; init; }
    public CrushFocusEvidence FocusEvidence { get; init; }
    [JsonIgnore] public double? InitialDifference => ObtainedValue - Initial?.Value;
    public bool Crafted { get; init; }
    public bool CostsAvailable { get; init; } = true;
    public long? RecordedAcquisitionCost { get; init; }
    public IReadOnlyList<CrushFmRuneUse> FmBreakdown { get; init; } = [];
    [JsonIgnore] public double? Difference => ObtainedValue - EstimatedValue;
    [JsonIgnore] public double? Margin => UnpricedFmRunes == 0
        ? ObtainedValue - KnownFmCost - (RecordedAcquisitionCost ?? EstimatedCraftCost) : null;
}
