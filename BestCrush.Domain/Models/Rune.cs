using System.ComponentModel.DataAnnotations;

namespace BestCrush.Domain.Models;

public class Rune : IItem
{
#pragma warning disable CS8618 // Non-nullable field must contain a non-null value when exiting constructor. Consider adding the 'required' modifier or declaring as nullable.
    // EF ctor
    public Rune() { }
#pragma warning restore CS8618 // Non-nullable field must contain a non-null value when exiting constructor. Consider adding the 'required' modifier or declaring as nullable.

    public Rune(long dofusDbId)
    {
        DofusDbId = dofusDbId;
    }

    public Guid Id { get; private set; }
    public long DofusDbId { get; private set; }
    public long? DofusDbIconId { get; set; }
    public int Level { get; set; }

    private string _name = "???";
    [MaxLength(256)]
    public string Name
    {
        get => CapitalizeHunting(_name);
        set => _name = CapitalizeHunting(value);
    }
    private static string CapitalizeHunting(string name) =>
        name.Equals("Rune de chasse", StringComparison.OrdinalIgnoreCase) ? "Rune de Chasse" :
        name.Equals("Rune chasse", StringComparison.OrdinalIgnoreCase) ? "Rune Chasse" : name;

    public Characteristic Characteristic { get; set; }
}
