using BestCrush.Domain.Models;

namespace BestCrush.Domain.Services;

public static class CrushingCoefficient
{
    public const double DefaultPercent = 100;

    public static bool IsUnknown(double? value,CoefficientSource? source=null) =>
        source==CoefficientSource.Unknown || value is not >0 || !double.IsFinite(value.Value);

    public static double Percent(double? value,CoefficientSource? source=null) =>
        IsUnknown(value,source)?DefaultPercent:value!.Value;

    // This fallback belongs to the calculation only. It is never a market observation.
    public static CoefficientObservation Resolve(CoefficientObservation? observed,long itemId,string server) =>
        observed is {IsCleared:false} && !IsUnknown(observed.CoefficientPercent,observed.Source) ? observed : new()
        {
            DofusDbId=itemId,ServerName=server,CoefficientPercent=DefaultPercent,
            Source=CoefficientSource.Unknown,ObservedAtUtc=DateTime.MinValue
        };
}
