using BestCrush.Domain.Models;
using BestCrush.Domain.Services;
using BestCrush.Network.Protocol;

namespace BestCrush.Services;

public enum WorkspaceOverlayKind { Profitability, Crush, Forgemaging, Breeding, Pets, Journey, Control, Popup, Runes, Foods }
public enum OverlayAcquisition { Purchase, Craft }
public enum OverlayRoute { PurchaseSale, PurchaseCrush, CraftSale, CraftCrush }
public sealed record OverlayPriceLine(string Name, double? Quantity, double? Total, double? Unit = null,
    string? Detail = null, bool Warning = false, long? ItemId = null)
{
    public bool IsStatistic { get; init; }
    public Characteristic? Stat { get; init; }
    public MarketPriceSource? PriceSource { get; init; }
    public int? ReferenceLot { get; init; }
    public DateTime? ObservedAtUtc { get; init; }
    public DataFreshness? Freshness { get; init; }
    public string? DisplayValue { get; init; }
    public CoefficientSource? CoefficientSource { get; init; }
    public bool IsDofocus => CoefficientSource == BestCrush.Domain.Models.CoefficientSource.DofocusInitial;
    public bool IsUnknownCoefficient => CoefficientSource == BestCrush.Domain.Models.CoefficientSource.Unknown;
    public string ObservationLabel => IsUnknownCoefficient ? "INCONNUE" : IsDofocus ? "Dofocus" : ObservedAtUtc?.ToLocalTime().ToString("dd/MM/yyyy HH:mm") ?? "";
    public DataFreshness? CurrentFreshness => ObservedAtUtc is { } at ? DataFreshnessEvaluator.MarketPrice(at) : Freshness ?? (Warning ? DataFreshness.Stale : null);
    public bool NeedsUpdate => CurrentFreshness != DataFreshness.Fresh;
}
public sealed record OverlayFact(string Label, string Value, string? Tone = null);
public sealed record OverlayCrushSummary(double? AcquisitionCost, double? FmCost, double? InitialEstimate, double? Gain, bool EstimatedPrice = false)
{
    public string CostLabel { get; init; } = EstimatedPrice ? "Craft estimé" : "Achat";
    public string? CostBreakdown { get; init; }
    public double? Tax { get; init; }
    public double TaxPercent { get; init; } = RuneSaleValuation.ListingTaxPercent;
    public double? Coefficient { get; init; }
    public ForgemagingReceipt Receipt { get; init; } = ForgemagingReceipt.Empty;
    public double? Price => AcquisitionCost + FmCost;
    public double? RecalculatedEstimate { get; init; }
    public double? Difference => Gain - RecalculatedEstimate;
    public double? InitialDifference => Gain - InitialEstimate;
    public CrushEquipmentComparison? Detail { get; init; }
    public bool LegacyEstimate { get; init; }
    public bool ReconstructedInitial { get; init; }
    public double? Benefit => Gain - Price;
}
public sealed record OverlayActionCard(string Title, string? Subtitle, IReadOnlyList<OverlayFact> Facts,
    IReadOnlyList<OverlayPriceLine> Lines, string? Advice = null, double? Progress = null)
{
    public IReadOnlyList<OverlayGauge> Gauges { get; init; } = [];
    public string? Key { get; init; }
    public long ItemId { get; init; }
    public long? IconId { get; init; }
    public DateTime? Deadline { get; init; }
    public OverlayForgemagingTable? Forgemaging { get; init; }
    public OverlayCrushSummary? Crush { get; init; }
    public IReadOnlyList<OverlayMountReading> Mounts { get; init; } = [];
    public bool OldReading { get; init; }
    public string? TimerLabel { get; init; }
}
public sealed record OverlayMountReading(string Name,PaddockMountReading? Reading,int? Generation,DateTime? Deadline,bool Conditional=false);
public sealed record OverlayForgemagingTable(ForgemagingSession Session,IReadOnlyList<ForgemagingRune> Runes,
    CrushingPreparationPlan? Advice = null, CrushingFocusChoice? Choice = null)
{
    public ForgemagingReceipt Receipt { get; } = Session.Receipt;
    public bool Paused { get; init; }
}
public sealed record OverlayGauge(string Name, string Icon, string Tone, int Fuel, int Capacity, bool Active);
public sealed record OverlayModuleView(string Title, IReadOnlyList<OverlayActionCard> Cards, string Empty,
    string ModuleSlug);
public sealed record OverlayPopup(string Key, string Title, IReadOnlyList<OverlayPriceLine> Lines,
    ProfitabilityOverlaySnapshot? Comparison = null)
{
    public PetFoodMarketRow? FoodLots {get;init;}
    public long? MarketItemId {get;init;}
    public string? MarketGroup {get;init;}
    internal OverlayEquipmentIndicators? SummaryIndicators { get; init; }
    public string? MarketServer {get;init;}
    public OverlayRoute? CheckRoute {get;init;}
    public DofusClientWindowKey? TargetWindow {get;init;}
    public IReadOnlyList<OverlayMountReading> Mounts {get;init;}=[];
    // Layouts belong to a popup family, never to an ephemeral item/focus GUID.
    internal OverlayLayoutKind LayoutKind => Comparison is not null ? OverlayLayoutKind.PopupRunes : Key.Split(':', 2)[0] switch
    {
        "summary" => OverlayLayoutKind.PopupSummary,
        "craft" => OverlayLayoutKind.PopupCraft,
        "purchase" => OverlayLayoutKind.PopupPurchase,
        "checks" => OverlayLayoutKind.PopupPrices,
        "runes" => OverlayLayoutKind.PopupPrices,
        "coefficient" => OverlayLayoutKind.PopupCoefficient,
        _ => OverlayLayoutKind.PopupDetails
    };
}
public sealed record OverlayOwnedChoice(OwnedForgemagingEquipment Item);
public sealed record ProfitabilityOverlaySnapshot(IItem Item, string Server, string RollLabel,
    EquipmentProfitabilityResult? Crushing, double? Purchase, double? Craft, double? Sale,
    IReadOnlyList<OverlayPriceLine> Ingredients, IReadOnlyList<OverlayPriceLine> PurchaseChecks,
    IReadOnlyList<OverlayPriceLine> RuneChecks, double FmCost = 0, bool FmCostKnown = true)
{
    public Guid FocusId { get; init; }
    internal string? InstanceKey { get; init; }
    public bool WasCrushed { get; init; }
    public IReadOnlyList<OverlayPriceLine> PurchaseDetails { get; init; } = [];
    internal double? MarketPurchase { get; init; }
    internal IReadOnlyList<double> PurchaseOffers { get; init; } = [];
    public ForgemagingReceipt Receipt { get; init; } = ForgemagingReceipt.Empty;
    public bool HasExo { get; init; }
    public Characteristic? DefaultFocus => BestFocus?.FocusedCharacteristic;
    public IEnumerable<OverlayRoute> AvailableRoutes => Enum.GetValues<OverlayRoute>()
        .Where(route => route != OverlayRoute.PurchaseSale || Item is not Equipment);
    public bool ActualRollUnavailable => RollLabel == "Jet réel indisponible";
    public IReadOnlyList<OverlayPriceLine> Checks(OverlayRoute route) =>
        (route is OverlayRoute.CraftSale or OverlayRoute.CraftCrush?Ingredients:PurchaseChecks)
        .Concat(IsCrushing(route)?RuneChecks:PurchaseChecks)
        .Where(line=>line.NeedsUpdate).DistinctBy(line=>line.ItemId).ToArray();
    public EquipmentProfitabilityScenario? BestFocus => Crushing?.Scenarios
        .Where(s => FullyPriced(s))
        .OrderByDescending(s => s.AdjustedRuneValue).ThenBy(s => s.FocusedCharacteristic).FirstOrDefault();
    public EquipmentProfitabilityScenario? Scenario(Characteristic? focus) =>
        Crushing?.Scenarios.FirstOrDefault(s => s.FocusedCharacteristic == focus);
    public static bool FullyPriced(EquipmentProfitabilityScenario scenario) =>
        CrushingFocusRules.FullyPriced(scenario.Runes, scenario.RuneValues);
    public double? NetRuneValue(Characteristic? focus) => Scenario(focus) is { } scenario && FullyPriced(scenario)
        ? scenario.AdjustedRuneValue : null;

    public double? Cost(OverlayRoute route) => route is OverlayRoute.CraftSale or OverlayRoute.CraftCrush ? Craft : Purchase;
    public double? Revenue(OverlayRoute route, Characteristic? focus) => IsCrushing(route) ? NetRuneValue(focus) : Sale;
    public double? Gain(OverlayRoute route, Characteristic? focus) => Cost(route) is { } cost &&
        Revenue(route, focus) is { } revenue && FmCostKnown
            ? revenue - cost - FmCost : null;
    public double? Roi(OverlayRoute route, Characteristic? focus) =>
        Gain(route, focus) is { } gain && Cost(route) + FmCost is > 0 and var cost
            ? 100 * gain / cost : null;
    internal ProfitableCrushForecast? CrushForecast(OverlayRoute route, Characteristic? focus)
    {
        if (!IsCrushing(route) || !FmCostKnown || Scenario(focus) is not { } scenario || !FullyPriced(scenario))
            return null;

        var offers = route == OverlayRoute.PurchaseCrush ? PurchaseOffers : [];
        return ItemEconomicGraphService.ForecastProfitableCrushes(Item.Level, scenario.Coefficient,
            scenario.AdjustedRuneValue, Cost(route), FmCost, offers);
    }
    public static bool IsCrushing(OverlayRoute route) => route is OverlayRoute.PurchaseCrush or OverlayRoute.CraftCrush;
    public static string RouteName(OverlayRoute route) => route switch {
        OverlayRoute.PurchaseSale => "Achat → vente", OverlayRoute.PurchaseCrush => "Achat → concassage",
        OverlayRoute.CraftSale => "Craft → vente", _ => "Craft → concassage" };
}

/// <summary>Manual choices survive price updates, but never leak into a newly focused instance.</summary>
public sealed class OverlayProfitabilitySelection
{
    public OverlayRoute Route { get; private set; } = OverlayRoute.CraftCrush;
    public Characteristic? Focus { get; private set; }
    public bool ManualFocus { get; private set; }
    public void Reset(ProfitabilityOverlaySnapshot value, OverlayAcquisition? origin)
    {
        ManualFocus = false; Focus = value.DefaultFocus;
        Route = origin == OverlayAcquisition.Craft ? OverlayRoute.CraftCrush : origin == OverlayAcquisition.Purchase
            ? OverlayRoute.PurchaseCrush : value.Craft is not null && (value.Purchase is null || value.Craft < value.Purchase)
                ? OverlayRoute.CraftCrush : OverlayRoute.PurchaseCrush;
        if (value.Crushing is null) Route = value.Craft is not null ? OverlayRoute.CraftSale : value.Item is Equipment ? OverlayRoute.PurchaseCrush : OverlayRoute.PurchaseSale;
    }
    public void Refresh(ProfitabilityOverlaySnapshot value)
    {
        if (!value.AvailableRoutes.Contains(Route)) Route = OverlayRoute.PurchaseCrush;
        if (!ManualFocus) Focus = value.DefaultFocus;
        else if (value.Scenario(Focus) is null) { ManualFocus = false; Focus = value.DefaultFocus; }
    }
    public void SelectRoute(OverlayRoute route) => Route = route;
    public void SelectFocus(Characteristic? focus) { Focus = focus; ManualFocus = true; }
    internal void AutoFocus(ProfitabilityOverlaySnapshot value) { Focus = value.DefaultFocus; ManualFocus = false; }
}
