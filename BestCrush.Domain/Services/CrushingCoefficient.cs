using BestCrush.Domain.Models;

namespace BestCrush.Domain.Services;

public static class CrushingCoefficient
{
    public const double DefaultPercent = 100;

    public static bool IsUnknown(double? value,CoefficientSource? source=null) =>
        source==CoefficientSource.Unknown || value is not >0 || !double.IsFinite(value.Value);

    public static double Percent(double? value,CoefficientSource? source=null) =>
        IsUnknown(value,source)?DefaultPercent:value!.Value;

    // Marginal density per point on an existing line, before focus redistribution.
    // The fixed +1 in GetCrushWeight is per positive line, not per additional point.
    public static double Multiplier(int level, double? percent, CoefficientSource? source = null) =>
        3d * level / 200 * Percent(percent, source) / 100;

    public static double FocusShare(Characteristic stat, Characteristic? focus) =>
        focus is null || focus == stat ? 1 : .5;

    // This fallback belongs to the calculation only. It is never a market observation.
    public static CoefficientObservation Resolve(CoefficientObservation? observed,long itemId,string server) =>
        observed is {IsCleared:false} && !IsUnknown(observed.CoefficientPercent,observed.Source) ? observed : new()
        {
            DofusDbId=itemId,ServerName=server,CoefficientPercent=DefaultPercent,
            Source=CoefficientSource.Unknown,ObservedAtUtc=DateTime.MinValue
        };
}
