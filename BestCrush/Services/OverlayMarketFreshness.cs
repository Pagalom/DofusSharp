using BestCrush.Domain.Models;
using BestCrush.Domain.Services;

namespace BestCrush.Services;

public sealed record OverlayMarketIndicator(string Key,string Title,string Icon,IReadOnlyList<OverlayPriceLine> Lines,bool Applicable=true)
{
    public bool IsDofocus => Key=="coefficient" && Lines.Any(line=>line.IsDofocus);
    public bool IsUnknownCoefficient => Key=="coefficient" && Lines.Any(line=>line.IsUnknownCoefficient);
    public string HoverValue => Key=="runes" ? "" : Key=="coefficient" ? Lines.FirstOrDefault()?.DisplayValue??"—"
        : Lines.Count>0 && Lines.All(line=>line.Total is not null) ? $"{Lines.Sum(line=>line.Total!.Value):N0} K" : "—";
    public DataFreshness? Freshness => !Applicable ? null : Lines.Count==0 ? DataFreshness.Stale
        : Lines.Max(line=>line.CurrentFreshness??DataFreshness.Stale);
}
public sealed record OverlayEquipmentIndicators(IReadOnlyList<OverlayMarketIndicator> Groups,bool Loaded=true)
{
    internal EquipmentProfitabilityResult? Calculation { get; init; }
    internal Components.Pure.CrushingResultSummary? Ranked { get; init; }
    internal Models.ProfitabilityFilterMode Mode { get; init; }
    internal bool UsesStock { get; init; }
}

/// <summary>Projects existing calculations only; never loads prices or recalculates profitability.</summary>
public static class OverlayMarketFreshness
{
    public static DateTime? Oldest(IEnumerable<MarketPriceObservation>? observations) =>
        observations?.Select(observation=>(DateTime?)observation.ObservedAtUtc).Min();
    public static IEnumerable<string> OutdatedNames(IEnumerable<OverlayPriceLine> lines) =>
        lines.Where(line=>!line.IsStatistic && line.NeedsUpdate).Select(line=>line.Name).Distinct(StringComparer.CurrentCultureIgnoreCase);
    public static OverlayPriceLine Ingredient(CraftResourceCostLine line) => new(line.ResourceName,line.RequiredQuantity,line.Cost,
        line.PurchasedQuantity is >0 ? line.Cost/(double)line.PurchasedQuantity : null,
        line.SurplusQuantity is >0 ? $"{line.PurchasedQuantity} achetés · {line.SurplusQuantity} conservés" : null,
        !line.HasPrice || line.Purchase?.Freshness!=DataFreshness.Fresh,line.DofusDbId){ObservedAtUtc=Oldest(line.Purchase?.UsedObservations)};
    public static OverlayPriceLine Rune(Rune rune,MarketValueResult? price) =>
        new(rune.Name,1,price?.Value,price?.Value,Warning:price?.Freshness!=DataFreshness.Fresh,ItemId:rune.DofusDbId)
        {ObservedAtUtc=Oldest(price?.UsedObservations), PriceSource=price?.UnitValuation?.Reference.Source,
            ReferenceLot=price?.UnitValuation?.Reference.Quantity};
    public static OverlayEquipmentIndicators From(Equipment equipment,EquipmentProfitabilityResult? calculation)
    {
        var craft=calculation?.CraftCost.Resources.Select(Ingredient).ToArray()
            ?? equipment.Recipe.Select(r=>new OverlayPriceLine(r.Resource.Name,r.Count,null,Warning:true,ItemId:r.Resource.DofusDbId))
                .Concat(equipment.EquipmentRecipe.Select(r=>new OverlayPriceLine(r.IngredientEquipment.Name,r.Count,null,Warning:true,ItemId:r.IngredientEquipment.DofusDbId))).ToArray();
        var purchase=calculation?.EquipmentCost;
        OverlayPriceLine item=new(equipment.Name,1,purchase?.Price,purchase?.Price,Warning:purchase is null,ItemId:equipment.DofusDbId)
            {ObservedAtUtc=purchase?.ObservedAtUtc};
        var runes=calculation?.PotentialRunes.Select(rune=>Rune(rune,
            calculation.PotentialRuneUnitValues.TryGetValue(rune,out var value)?value:null)).ToArray()??[];
        var coefficient=CrushingCoefficient.Resolve(calculation?.Coefficient,equipment.DofusDbId,calculation?.Coefficient?.ServerName??"");
        OverlayPriceLine coefficientLine=new(equipment.Name,null,null,Warning:coefficient.IsUnknown,ItemId:equipment.DofusDbId)
            {ObservedAtUtc=coefficient.IsUnknown?null:coefficient.ObservedAtUtc,CoefficientSource=coefficient.Source,
                DisplayValue=coefficient.IsUnknown?"[100 %]":$"{coefficient.CoefficientPercent:N2} %"};
        return new([
            new("craft","Craft","bi-tools",craft,craft.Length>0),
            new("purchase","Achat","bi-cart",[item]),
            new("runes","Runes","bi-hexagon",runes,runes.Length>0),
            new("coefficient","Coefficient","bi-percent",[coefficientLine])],calculation is not null) { Calculation = calculation };
    }
    public static OverlayEquipmentIndicators FromMarket(Equipment equipment,IReadOnlyList<Rune> catalogue,
        EquipmentProfitabilityContext market,MarketPriceService pricing,CraftCostService craft)
    {
        var potential=equipment.Characteristics.Where(line=>((double)line.From+line.To)/2>0)
            .Select(line=>CrushService.GetBasicRune(catalogue,line.Characteristic)).OfType<Rune>()
            .DistinctBy(rune=>rune.DofusDbId).OrderBy(rune=>rune.Name).ToArray();
        var values=new Dictionary<Rune,MarketValueResult>();
        foreach(var rune in potential)
            if(pricing.CalculateValue(rune.DofusDbId,1,market.RunePrices) is {} value)values[rune]=value;
        var result=new EquipmentProfitabilityResult(equipment,market.Coefficients.GetValueOrDefault(equipment.DofusDbId),
            market.EquipmentPrices.GetValueOrDefault((equipment.DofusDbId,1)),
            craft.Calculate(equipment,market.ResourcePrices,market.EquipmentPrices),[],[])
            {PotentialRunes=potential,PotentialRuneUnitValues=values};
        return From(equipment,result);
    }
}
