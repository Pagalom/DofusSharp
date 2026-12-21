using BestCrush.Domain.Models;

namespace BestCrush.Domain.Services;

public static class CrushingCoefficient
{
    public const double DefaultPercent = 100;

    public static bool IsUnknown(double? value,CoefficientSource? source=null) =>
        source==CoefficientSource.Unknown || value is not >0 || !double.IsFinite(value.Value);

    public static double Percent(double? value,CoefficientSource? source=null) =>
        IsUnknown(value,source)?DefaultPercent:value!.Value;

    public static double StepFactor(int level) => level switch
    {
        16 => 0.00001404584591678526,
        50 => 0.00003792173756729123,
        100 => 0.00007301888342961738,
        196 => 0.00013561565258998634,
        _ => 0.0000007022 * (level + 4)
    };

    // Iteration zero is the stored reference. Only a past observation consumes
    // a step before the first projected crush. Manual and fallback values are
    // first-attempt assumptions. A source-less value is already an exact input.
    public static double ForCrush(int level, double? percent, CoefficientSource? source, int iteration = 1)
    {
        double reference = Percent(percent, source);
        if (iteration <= 0 || level is < 1 or > 200) return reference;
        bool observed = !IsUnknown(percent, source) &&
            source is CoefficientSource.InGameAutomatic or CoefficientSource.DofocusInitial;
        int steps = observed ? iteration : iteration - 1;
        return steps == 0 ? reference : 1 / (1 / reference + steps * StepFactor(level));
    }

    public static double ForCrush(int level, CoefficientObservation observation) =>
        ForCrush(level, observation.CoefficientPercent, observation.Source);

    // Marginal density per point on an existing line, before focus redistribution.
    // The fixed +1 in GetCrushWeight is per positive line, not per additional point.
    public static double Multiplier(int level, double? percent, CoefficientSource? source = null) =>
        3d * level / 200 * ForCrush(level, percent, source) / 100;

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
