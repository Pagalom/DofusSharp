using BestCrush.Domain.Models;
using BestCrush.Domain.Services;

namespace BestCrush.Models;

[Flags]
public enum CoefficientOrigins
{
    Unfiltered = 0,
    Dofocus = 1,
    Unknown = 2,
    Known = 4
}

public static class CoefficientOriginFilter
{
    public static IReadOnlyList<CoefficientOrigins> Options { get; } =
        [CoefficientOrigins.Dofocus, CoefficientOrigins.Unknown, CoefficientOrigins.Known];

    public static string Label(this CoefficientOrigins origin) => origin switch
    {
        CoefficientOrigins.Dofocus => "Dofocus",
        CoefficientOrigins.Unknown => "Inconnu [100 %]",
        CoefficientOrigins.Known => "Connu",
        _ => throw new ArgumentOutOfRangeException(nameof(origin))
    };

    public static int SelectedCount(this CoefficientOrigins origins) =>
        System.Numerics.BitOperations.PopCount((uint)origins);

    public static CoefficientOrigins Classify(double? percent, CoefficientSource? source) =>
        CrushingCoefficient.IsUnknown(percent, source) ? CoefficientOrigins.Unknown :
        source == CoefficientSource.DofocusInitial ? CoefficientOrigins.Dofocus : CoefficientOrigins.Known;

    public static bool Includes(this CoefficientOrigins selected, CoefficientOrigins origin) =>
        selected == CoefficientOrigins.Unfiltered || (selected & origin) != 0;

    public static bool Matches(this CoefficientOrigins selected, CoefficientObservation? observation) =>
        selected.Includes(observation is { IsCleared: false }
            ? Classify(observation.CoefficientPercent, observation.Source) : CoefficientOrigins.Unknown);
}
