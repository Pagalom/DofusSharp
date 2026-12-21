using BestCrush.Domain.Models;

namespace BestCrush.Domain.Services;

public static class CrushingRoll
{
    public static double Value(int from, int to, CrushYieldEstimationMode preset) => preset switch
    {
        CrushYieldEstimationMode.Conservative => Math.Min(from, to),
        CrushYieldEstimationMode.Maximum => Math.Max(from, to),
        _ => (from + (double)to) / 2
    };

    public static void Apply(ForgemagingLine line, CrushYieldEstimationMode preset)
    {
        if (line.Minimum is not int min || line.Maximum is not int max) return;
        line.UseAverage = preset == CrushYieldEstimationMode.Average;
        // Current is the editable integer anchor. Valuation always reads CrushingValue.
        line.Current = (int)Math.Ceiling(Value(min, max, preset));
    }

    public static List<ForgemagingLine> Create(Equipment item, CrushYieldEstimationMode preset) =>
        item.Characteristics.DistinctBy(c => c.Characteristic).OrderBy(c => c.Characteristic).Select(c =>
        {
            var line = new ForgemagingLine { Characteristic = c.Characteristic,
                Minimum = Math.Min(c.From, c.To), Maximum = Math.Max(c.From, c.To) };
            Apply(line, preset);
            return line;
        }).ToList();

    public static Dictionary<Characteristic, double> Values(Equipment item, CrushYieldEstimationMode preset) =>
        item.Characteristics.DistinctBy(c => c.Characteristic)
            .ToDictionary(c => c.Characteristic, c => Value(c.From, c.To, preset));
}
