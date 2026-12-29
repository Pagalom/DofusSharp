using BestCrush.Domain.Models;
using BestCrush.Domain.Services;
using BestCrush.Services;
using BestCrush.Models;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;

namespace BestCrush.Components.Pure;

public partial class CrushingItemDetail : IDisposable
{
    [Inject] private IServiceScopeFactory Scopes { get; set; } = default!;
    [Inject] private MarketDataChangeNotifier PriceChanges { get; set; } = default!;
    [Parameter, EditorRequired] public Equipment Equipment { get; set; } = default!;
    [Parameter, EditorRequired] public string ServerName { get; set; } = "";
    [Parameter] public OwnedForgemagingEquipment? Owned { get; set; }
    [Parameter] public MarketPriceObservation? Purchase { get; set; }
    [Parameter] public CraftCostResult? Craft { get; set; }
    [Parameter] public ProfitabilityFilterMode Mode { get; set; }
    [Parameter] public SearchItemsModel? SearchModel { get; set; }
    [Parameter] public double? Preview { get; set; }
    [Parameter] public bool ShowOverview { get; set; } = true;
    [Parameter] public EventCallback<CrushingResultSummary> SummaryChanged { get; set; }

    private sealed record DetailData(CrushingItemMarket Market, OwnedForgemagingEquipment[] Owned, CraftCostResult? Craft);
    private enum HistoryKind { Coefficient, Price }
    private OverlayWorkspaceService? _workspace;
    private CrushYieldEstimationMode? _preset;
    private bool _simulate;

    private readonly BackgroundDataLoad<DetailData> _load = new();
    private BackgroundDataLoad<(DateTime At, double Value)[]> _coefficientChart = new();
    private BackgroundDataLoad<(DateTime At, double Value)[]> _priceChart = new();
    private LiveStockService? _stock;
    private IBestCrushSettingsProvider? _settings;
    private DetailData? _data;
    private (string Server, long Item, string? Instance) _key;
    private OwnedForgemagingEquipment? _ownedSelection;
    private List<ForgemagingLine> _simulation = [];
    private IReadOnlyList<ForgemagingLine>? _roll => (Owned ?? _ownedSelection) is { } owned ? owned.Roll : _simulation;
    private bool IsOwned => Owned is not null || _ownedSelection is not null;
    private bool _disposed, _refreshing;
    private int _pendingRefresh;
    private CrushingRollEstimate? _estimate;
    private CrushingFocusChoice? _choice;
    private bool _showCoefficient, _showPrice;
    private CrushingResultSummary? _lastSummary;
    private double? _purchase => (_data is { } data ? data.Market.Purchase : Purchase)?.Price;
    private double? _craft => Owned is not null ? _data?.Craft?.TotalCost
        : Equipment.Recipe.Count + Equipment.EquipmentRecipe.Count > 0 ? Craft?.TotalCost : null;
    private EquipmentAcquisitionKind? Route => (Owned ?? _ownedSelection) is { } owned
        ? owned.Acquisition?.Kind : CrushingResultOverview.Route(Mode, _craft, _purchase);
    private string CostLabel => Route switch
    {
        EquipmentAcquisitionKind.Craft => "Prix de craft",
        EquipmentAcquisitionKind.Purchase => "Prix d’achat",
        _ => "Prix d’obtention"
    };
    private double? AcquisitionCost => (Owned ?? _ownedSelection) is { } owned
        ? owned.AcquisitionCost : Route switch
        {
            EquipmentAcquisitionKind.Craft => _craft,
            EquipmentAcquisitionKind.Purchase => _purchase,
            _ => null
        };
    private double? ObtainmentCost => (Owned ?? _ownedSelection) is { } owned
        ? AcquisitionCost + (owned.UnpricedRunes == 0 && !owned.FmCostUnknown && !owned.UnobservedChanges ? owned.KnownRuneCost : null)
        : AcquisitionCost;
    protected override void OnInitialized()
    {
        using var scope = Scopes.CreateScope();
        _stock = scope.ServiceProvider.GetService<LiveStockService>();
        _settings = scope.ServiceProvider.GetService<IBestCrushSettingsProvider>();
        _workspace = scope.ServiceProvider.GetService<OverlayWorkspaceService>();
        if (_workspace is not null) _workspace.RollSelectionChanged += OnRollSelectionChanged;
        if (_stock is not null) _stock.Changed += StockChanged;
        PriceChanges.Changed += PricesChanged;
    }

    protected override async Task OnParametersSetAsync()
    {
        var key = (ServerName, Equipment.DofusDbId, Owned?.Key);
        if (_key == key) { await RecalculateAsync(); return; }
        _key = key;
        _choice = null;
        _data = null;
        _lastSummary = null;
        _ownedSelection = null;
        _showCoefficient = _showPrice = false;
        _coefficientChart.Dispose();
        _priceChart.Dispose();
        _coefficientChart = new();
        _priceChart = new();
        LoadSimulation();
        await RecalculateAsync();
        await LoadAsync();
    }

    private void LoadSimulation()
    {
        var selected = _workspace?.SimulationFor(ServerName, Equipment.DofusDbId);
        _simulate = selected is not null;
        selected ??= new(_settings?.CrushYieldEstimationMode ?? CrushYieldEstimationMode.Average);
        _preset = selected.Preset;
        _simulation = selected.Lines(Equipment);
    }

    private void OnRollSelectionChanged(string server, long id, OwnedForgemagingEquipment? owned)
    {
        if (_disposed || Owned is not null || (id != 0 && (id != Equipment.DofusDbId ||
            !string.Equals(server, ServerName, StringComparison.OrdinalIgnoreCase)))) return;
        _ = InvokeAsync(async () =>
        {
            if (_disposed) return;
            LoadSimulation();
            if (id != 0)
            {
                if (_ownedSelection?.Key != owned?.Key) _choice = null;
                _ownedSelection = owned;
                _simulate = owned is null;
            }
            await RecalculateAsync();
            StateHasChanged();
        });
    }

    private async Task LoadAsync()
    {
        var key = _key;
        var source = Owned is null ? _stock?.SelectedForServer(key.Server) : null;
        bool needsCraft = Owned is not null;
        var loaded = await _load.RunAsync(async token =>
        {
            using var scope = Scopes.CreateScope();
            var services = scope.ServiceProvider;
            var data = services.GetRequiredService<ForgemagingDataService>();
            var market = await data.GetCrushingItemMarketAsync(key.Item, key.Server, token);
            OwnedForgemagingEquipment[] owned = [];
            if (source is not null && services.GetService<ForgemagingSessionStore>() is { } store)
            {
                owned = await ForgemagedEquipmentStock.LoadAsync(source, key.Server, store, data,
                    services.GetService<ActivityCatalogService>(), services.GetService<CoefficientService>(),
                    services.GetService<IBestCrushSettingsProvider>(), true, token, key.Item);
                owned = owned.OrderBy(row => row.Container == "bank").ThenByDescending(row => row.Roll is not null).ToArray();
            }
            var craft = needsCraft
                ? (await data.GetEquipmentCraftCostsAsync(key.Server, [key.Item], token)).GetValueOrDefault(key.Item) : null;
            return new(market, owned, craft);
        });
        if (!loaded || _disposed || _key != key || _load.Value is not { } result) return;
        _data = result;
        var selectedKey = _ownedSelection?.Key;
        if (_workspace?.Profitability is { } current && current.Item.DofusDbId == key.Item && current.Server == key.Server)
        {
            selectedKey = current.InstanceKey;
            if (current.InstanceKey is not null) _simulate = false;
            else if (!current.ActualRollUnavailable) _simulate = true;
        }
        var selection = _simulate ? null : selectedKey is null ? result.Owned.FirstOrDefault()
            : result.Owned.FirstOrDefault(row => row.Key == selectedKey);
        if (selection?.Key != _ownedSelection?.Key) _choice = null;
        _ownedSelection = selection;
        await RecalculateAsync();
    }

    private async Task RecalculateAsync()
    {
        _estimate = _data is { } data && _roll is { } roll
            ? ForgemagingCrushAssessment.EstimateRoll(Equipment.Level, roll, data.Market.Runes.Runes,
                Preview is { } percent ? data.Market.Context with
                    { CoefficientPercent = percent, Source = CoefficientSource.Manual, ObservedAtUtc = null }
                    : data.Market.Context) : null;
        if (_choice?.Stat is { } stat && _roll is { } current && !CrushingFocusRules.IsAvailable(current, stat))
            _choice = null;
        await UpdateSummaryAsync();
    }

    internal Task FocusInOverlayAsync(OverlayWorkspaceService overlays)
    {
        if ((Owned ?? _ownedSelection) is { } owned)
            return overlays.FocusOwnedAsync(owned, ServerName, choice: _choice);
        return overlays.FocusAsync(Equipment, ServerName, choice: _choice);
    }

    private Task SelectFocus(Characteristic? stat)
    {
        var choice = new CrushingFocusChoice(stat);
        if (_choice != choice && (_estimate is null || choice.ValueIn(_estimate) is null)) return Task.CompletedTask;
        _choice = _choice == choice ? null : choice;
        return UpdateSummaryAsync();
    }

    private async Task UpdateSummaryAsync()
    {
        var focus = _choice is { } selected ? selected.Stat : _estimate?.Best?.Focus;
        double? value = _choice is { } choice && _estimate is { } estimate ? choice.ValueIn(estimate) : _estimate?.Best?.Value;
        double? cost = ObtainmentCost;
        var icon = focus is { } stat ? _estimate?.Lines.FirstOrDefault(row => row.Stat == stat)?.Rune?.IconId : null;
        var summary = new CrushingResultSummary(value, value - cost, cost, focus, icon)
        {
            Choice = _choice,
            Overview = _data is { } current
                ? new(_craft, _purchase, current.Market.Context, IsOwned, IsOwned ? AcquisitionCost : null, Route)
                : null
        };
        if (_lastSummary == summary) return;
        _lastSummary = summary;
        await SummaryChanged.InvokeAsync(summary);
    }

    private async Task SelectInstance(ChangeEventArgs args)
    {
        if (string.IsNullOrEmpty(args.Value?.ToString()))
        {
            _ownedSelection = null;
            await ShareSimulationAsync();
            if (_workspace?.Profitability is { } current && current.Item.DofusDbId == Equipment.DofusDbId &&
                current.Server == ServerName && (current.InstanceKey is not null || current.ActualRollUnavailable))
                await _workspace.FocusAsync(Equipment, ServerName, show: false, choice: _choice);
            return;
        }
        var next = _data?.Owned.FirstOrDefault(row => row.Key == args.Value?.ToString());
        if (next is null || next.Key == _ownedSelection?.Key) return;
        _choice = null;
        _simulate = false;
        _ownedSelection = next;
        await RecalculateAsync();
        if (_workspace?.Profitability is { } shown && shown.Item.DofusDbId == Equipment.DofusDbId && shown.Server == ServerName)
            await _workspace.FocusOwnedAsync(next, ServerName, show: false);
    }

    private Task SetPreset(CrushYieldEstimationMode preset)
    {
        if (IsOwned) return Task.CompletedTask;
        _simulation = CrushingRoll.Create(Equipment, preset);
        _preset = preset;
        return ShareSimulationAsync();
    }

    private Task ShareSimulationAsync()
    {
        _simulate = true;
        if (_workspace is null) return RecalculateAsync();
        var selection = new CrushingSimulation(_preset, _preset.HasValue ? null : _simulation.Select(l => l.Copy()).ToArray());
        return _workspace.SelectSimulationAsync(ServerName, Equipment.DofusDbId, selection);
    }

    private Task EditJet(ForgemagingLine line, ChangeEventArgs args) => int.TryParse(args.Value?.ToString(), out int value)
        ? SetJet(line, value) : Task.CompletedTask;

    private Task SetJet(ForgemagingLine line, int value)
    {
        if (IsOwned) return Task.CompletedTask;
        var stat = line.Characteristic;
        double remaining = Math.Max(0, 101 - ForgemagingPlanner.ExcessWeight(_simulation.Where(other => other != line)));
        int maximum = Math.Min(ForgemagingPlanner.LineCap(line), (line.Maximum ?? 0) + (int)Math.Floor(remaining / stat.GetWeight() + 1e-9));
        line.UseAverage = false;
        line.Current = Math.Clamp(value, Math.Min(line.Minimum ?? 0, 0), maximum);
        _preset = null;
        return ShareSimulationAsync();
    }

    private Task AddExo(Characteristic stat)
    {
        if (IsOwned || _simulation.Any(line => line.Characteristic == stat)) return Task.CompletedTask;
        var line = new ForgemagingLine { Characteristic = stat, Current = 0 };
        _simulation.Add(line);
        return SetJet(line, 1);
    }

    private async Task ToggleChartAsync(HistoryKind kind)
    {
        bool coefficient = kind == HistoryKind.Coefficient;
        var loader = coefficient ? _coefficientChart : _priceChart;
        bool show = coefficient ? _showCoefficient = !_showCoefficient : _showPrice = !_showPrice;
        if (!show) { loader.Cancel(); return; }

        var key = _key;
        await loader.RunAsync(async token =>
        {
            using var scope = Scopes.CreateScope();
            return await scope.ServiceProvider.GetRequiredService<ForgemagingDataService>()
                .GetCrushingHistoryAsync(key.Item, key.Server, coefficient, DateTime.UtcNow.AddDays(-60), token);
        });
    }

    private void StockChanged()
    {
        if (Owned is null) QueueRefresh();
    }

    private void PricesChanged(object? sender, MarketDataChangedEventArgs change)
    {
        if (string.Equals(change.ServerName, ServerName, StringComparison.OrdinalIgnoreCase) &&
            (change.DofusDbId==0 || change.ObjectType == MarketObjectType.Rune || change.ObjectType == MarketObjectType.Equipment && change.DofusDbId == Equipment.DofusDbId ||
                change.ObjectType == MarketObjectType.Resource && Owned is not null))
            QueueRefresh();
    }

    private void QueueRefresh()
    {
        if (_disposed) return;
        Interlocked.Exchange(ref _pendingRefresh, 1);
        _ = InvokeAsync(async () =>
        {
            if (_disposed || _refreshing) return;
            _refreshing = true;
            try
            {
                while (!_disposed && Volatile.Read(ref _pendingRefresh) != 0)
                {
                    await Task.Delay(250);
                    Interlocked.Exchange(ref _pendingRefresh, 0);
                    if (_disposed) return;
                    await LoadAsync();
                    if (!_disposed) StateHasChanged();
                }
            }
            finally { _refreshing = false; }
        });
    }

    private static string RuneImage(ForgemagingRune rune) => rune.IconId is > 0
        ? $"img/runes/{rune.IconId}.png" : "img/runes/unknown.svg";
    private static string? JetClass(ForgemagingLine line) => !line.IsNative ? "exo" : line.Current > line.Maximum ? "over" : null;
    private static string Money(double? value) => value is { } amount ? $"{amount:N0} K" : "—";
    private static string Percent(double? value) => value is { } amount ? $"{amount:N1} %" : "—";
    private static string Quantity(double? value) => value is { } amount ? amount.ToString("0.##") : "—";

    public void Dispose()
    {
        _disposed = true;
        if (_workspace is not null) _workspace.RollSelectionChanged -= OnRollSelectionChanged;
        _load.Dispose();
        _coefficientChart.Dispose();
        _priceChart.Dispose();
        PriceChanges.Changed -= PricesChanged;
        if (_stock is not null) _stock.Changed -= StockChanged;
    }
}
