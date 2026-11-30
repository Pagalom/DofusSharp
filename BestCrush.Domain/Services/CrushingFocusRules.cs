using BestCrush.Domain.Models;

namespace BestCrush.Domain.Services;

public static class CrushingFocusRules
{
    public static bool IsFilterRune(string name) =>
        !name.StartsWith("Rune Pa ", StringComparison.OrdinalIgnoreCase) &&
        !name.StartsWith("Rune Ra ", StringComparison.OrdinalIgnoreCase);

    public static bool CanFocus(Equipment equipment, Characteristic stat) => stat != Characteristic.Hunting &&
        equipment.Characteristics.Any(line => line.Characteristic == stat && Math.Max(line.From, line.To) > 0);

    public static bool HasExo(Equipment equipment, IReadOnlyDictionary<Characteristic, double> roll) =>
        roll.Any(line => line.Value > 0 && !CanFocus(equipment, line.Key));
}
