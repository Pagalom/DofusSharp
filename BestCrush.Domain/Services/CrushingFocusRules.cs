using BestCrush.Domain.Models;

namespace BestCrush.Domain.Services;

public static class CrushingFocusRules
{
    public static bool IsFilterRune(string name) =>
        !name.StartsWith("Rune Pa ", StringComparison.OrdinalIgnoreCase) &&
        !name.StartsWith("Rune Ra ", StringComparison.OrdinalIgnoreCase);

    public static bool CanFocus(ForgemagingLine line) => line.IsNative &&
        line.Characteristic != Characteristic.Hunting && Math.Max(line.Minimum!.Value, line.Maximum!.Value) > 0;

    public static bool CanFocus(Equipment equipment, Characteristic stat) => stat != Characteristic.Hunting &&
        equipment.Characteristics.Any(line => line.Characteristic == stat && Math.Max(line.From, line.To) > 0);

    public static bool IsAvailable(IReadOnlyList<ForgemagingLine> roll, Characteristic stat) =>
        roll.Any(line => line.Characteristic == stat && line.Current > 0 && CanFocus(line));

    public static bool FullyPriced(IReadOnlyDictionary<Rune, double> quantities,
        IReadOnlyDictionary<Rune, MarketValueResult> values) =>
        quantities.All(line => line.Value <= 0 || values.ContainsKey(line.Key) ||
            values.Keys.Any(r => r.DofusDbId == line.Key.DofusDbId));

    public static bool HasExo(Equipment equipment, IReadOnlyDictionary<Characteristic, double> roll) =>
        roll.Any(line => line.Value > 0 && !CanFocus(equipment, line.Key));
}
