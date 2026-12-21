using BestCrush.Domain.Models;
using BestCrush.Domain.Services;

namespace BestCrush.Services;

public sealed record ItemEconomicGraphRequest(string ServerName, MarketObjectType ObjectType,
    long ItemId, string Name, bool Crushing = false)
{
    public CrushingFocusChoice? Choice { get; init; }
    public IReadOnlyList<ForgemagingLine>? Roll { get; init; }
    public IReadOnlyList<CraftRecipeIngredient>? Recipe { get; init; }
}

public sealed class ItemEconomicGraphState
{
    public ItemEconomicGraphRequest? Current { get; private set; }
    public event Action? Changed;

    public void Open(ItemEconomicGraphRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.ServerName) || request.ItemId <= 0) return;
        Current = request with
        {
            Roll = request.Roll?.Select(line => line.Copy()).ToArray(),
            Recipe = request.Recipe?.ToArray()
        };
        Changed?.Invoke();
    }

    public void Close()
    {
        if (Current is null) return;
        Current = null;
        Changed?.Invoke();
    }
}
