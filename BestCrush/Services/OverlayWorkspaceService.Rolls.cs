using BestCrush.Domain.Models;
using BestCrush.Domain.Services;
using Microsoft.Extensions.DependencyInjection;

namespace BestCrush.Services;

// Only simulations are shared by catalogue id. An owned item always uses its own observed roll.
internal sealed record CrushingSimulation(CrushYieldEstimationMode? Preset, IReadOnlyList<ForgemagingLine>? Edited = null)
{
    internal string Label => Preset switch
    {
        CrushYieldEstimationMode.Conservative => "Jet minimum",
        CrushYieldEstimationMode.Average => "Jet moyen",
        CrushYieldEstimationMode.Maximum => "Jet maximum",
        _ => "Jet simulé"
    };

    internal List<ForgemagingLine> Lines(Equipment item) =>
        Edited?.Select(l => l.Copy()).ToList() ?? CrushingRoll.Create(item, Preset!.Value);

    internal Dictionary<Characteristic, double> Values(Equipment item) =>
        Edited?.ToDictionary(l => l.Characteristic, l => l.CrushingValue!.Value)
            ?? CrushingRoll.Values(item, Preset!.Value);

    internal static readonly (CrushYieldEstimationMode Mode, string Icon, string Label)[] Presets =
        [(CrushYieldEstimationMode.Conservative, "bi-circle", "Jet minimum"),
         (CrushYieldEstimationMode.Average, "bi-circle-half", "Jet moyen"),
         (CrushYieldEstimationMode.Maximum, "bi-circle-fill", "Jet maximum")];
}

public sealed partial class OverlayWorkspaceService
{
    private readonly Dictionary<(string Server, long Id), CrushingSimulation> _simulations = [];
    internal event Action<string, long, OwnedForgemagingEquipment?>? RollSelectionChanged;

    // Share an explicit inventory choice only while that exact instance is targeted.
    // Never store its stats as a catalogue preset for other copies.
    internal async Task SelectOwnedRollAsync(OwnedForgemagingEquipment owned, string? server)
    {
        if (server is null) return;
        await FocusOwnedAsync(owned, server);
        if (_instanceIdentity == owned.Key && _server == server && _item?.DofusDbId == owned.Equipment.DofusDbId)
            RollSelectionChanged?.Invoke(server, owned.Equipment.DofusDbId, owned);
    }

    private static (string, long) RollKey(string server, long id) => (server.ToUpperInvariant(), id);

    internal CrushingSimulation? SimulationFor(string server, long id)
    {
        lock (_simulations) return _simulations.GetValueOrDefault(RollKey(server, id));
    }

    internal CrushingSimulation DefaultSimulation =>
        new(rollSettings?.CrushYieldEstimationMode ?? CrushYieldEstimationMode.Average);

    internal async Task SelectSimulationAsync(string server, long id, CrushingSimulation simulation)
    {
        lock (_simulations) _simulations[RollKey(server, id)] = simulation;
        RollSelectionChanged?.Invoke(server, id, null);
        if (_item is Equipment item && item.DofusDbId == id && _instanceIdentity is null && _roll is null &&
            string.Equals(server, _server, StringComparison.OrdinalIgnoreCase) && Profitability?.ActualRollUnavailable == false)
            await RefreshAsync();
    }

    private readonly Dictionary<(string Server, long Id), double> _previewCoefficients = [];
    private (ProfitabilityOverlaySnapshot Original, double Percent, ProfitabilityOverlaySnapshot Display)? _displayCache;
    internal event Action<string, long>? CoefficientPreviewChanged;

    internal double? PreviewFor(string server, long id)
    {
        lock (_previewCoefficients)
            return _previewCoefficients.TryGetValue(RollKey(server, id), out double value) ? value : null;
    }

    internal void PreviewCoefficient(string server, long id, double? percent)
    {
        if (percent is { } value && (value <= 0 || !double.IsFinite(value))) return;
        var key = RollKey(server, id);
        lock (_previewCoefficients)
        {
            if (percent is { } next)
            {
                if (_previewCoefficients.GetValueOrDefault(key) == next) return;
                _previewCoefficients[key] = next;
            }
            else if (!_previewCoefficients.Remove(key)) return;
            _displayCache = null;
        }
        CoefficientPreviewChanged?.Invoke(server, id);
        if (Profitability is { } current && RollKey(current.Server, current.Item.DofusDbId) == key) Notify();
    }

    // Only the two visual consumers (overlay and focus comparison) read this.
    // QuoteBeforeCrush and all other business logic keep the original snapshot.
    internal ProfitabilityOverlaySnapshot? DisplayProfitability
    {
        get
        {
            var original = Profitability;
            if (original?.Crushing is not { } actual) return original;
            lock (_previewCoefficients)
            {
                if (!_previewCoefficients.TryGetValue(RollKey(original.Server, original.Item.DofusDbId), out double percent))
                    return original;
                if (_displayCache is { } cached && ReferenceEquals(cached.Original, original) && cached.Percent == percent)
                    return cached.Display;
                using var scope = scopes.CreateScope();
                var display = original with { Crushing = scope.ServiceProvider.GetRequiredService<EquipmentProfitabilityService>()
                    .PreviewCoefficient(actual, percent) };
                _displayCache = (original, percent, display);
                return display;
            }
        }
    }

    internal void ResetSimulations()
    {
        lock (_simulations) _simulations.Clear();
        lock (_previewCoefficients) { _previewCoefficients.Clear(); _displayCache = null; }
        CoefficientPreviewChanged?.Invoke("", 0);
        RollSelectionChanged?.Invoke("", 0, null);
    }
}
