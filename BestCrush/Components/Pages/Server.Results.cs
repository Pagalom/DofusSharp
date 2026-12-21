using BestCrush.Components.Pure;
using BestCrush.Domain.Models;
using BestCrush.Domain.Services;
using BestCrush.Models;
using DofusSharp.Dofocus.ApiClients.Models.Items;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.Logging;
using System.Text.Json;

namespace BestCrush.Components.Pages;

public partial class Server
{
    private ItemCrushResult SelectBestScenarioForCurrentSort(
        IGrouping<Equipment, ItemCrushResult> group)
    {
        Func<ItemCrushResult, double> selector =
            _sortOrder switch
            {
                SortOrder.BestYield =>
                    GetEffectiveYield,

                SortOrder.PurchaseBenefit =>
                    result =>
                        result.PurchaseBenefit ??
                            double.MinValue,

                SortOrder.PurchaseYield =>
                    result =>
                        result.PurchaseYield ??
                            double.MinValue,

                SortOrder.CraftBenefit =>
                    result =>
                        result.CraftBenefit ??
                            double.MinValue,

                SortOrder.CraftYield =>
                    result =>
                        result.CraftRankingYield,

                SortOrder.HighestTargetMargin =>
                    GetEffectiveTargetMargin,

                SortOrder.HighestRuneValue =>
                    result =>
                        result.AdjustedRuneValue,

                _ => GetEffectiveBenefit
            };

        // An incomplete total cannot outrank a priced focus. When the selected
        // cost is unknown, the rune value still determines the best focus.
        return group.OrderByDescending(row => CrushingFocusRules.FullyPriced(row.Runes, row.RuneValues))
            .ThenByDescending(selector)
            .ThenByDescending(row => row.AdjustedRuneValue)
            .ThenBy(row => row.FocusedCharacteristic)
            .First();
    }

    private IEnumerable<ItemCrushResult> OrderResults(
        IEnumerable<ItemCrushResult> results)
    {
        return _sortOrder switch
        {
            SortOrder.BestYield =>
                results.OrderByDescending(
                    GetEffectiveYield
                ),

            SortOrder.PurchaseBenefit =>
                results.OrderByDescending(
                    result =>
                        result.PurchaseBenefit ??
                            double.MinValue
                ),

            SortOrder.PurchaseYield =>
                results.OrderByDescending(
                    result =>
                        result.PurchaseYield ??
                            double.MinValue
                ),

            SortOrder.CraftBenefit =>
                results.OrderByDescending(
                    result =>
                        result.CraftBenefit ??
                            double.MinValue
                ),

            SortOrder.CraftYield =>
                results.OrderByDescending(
                    result =>
                        result.CraftRankingYield
                ),

            SortOrder.HighestTargetMargin =>
                results.OrderByDescending(
                    GetEffectiveTargetMargin
                ),

            SortOrder.HighestRuneValue =>
                results.OrderByDescending(
                    result =>
                        result.AdjustedRuneValue
                ),

            SortOrder.NameAscending =>
                results.OrderBy(
                    result => result.Equipment.Name,
                    StringComparer.CurrentCultureIgnoreCase
                ),

            SortOrder.HighestCoefficient =>
                results
                    .OrderByDescending(
                        result =>
                            CrushingCoefficient.ForCrush(result.Equipment.Level, result.Coefficient)
                    )
                    .ThenBy(
                        result => result.Equipment.Name,
                        StringComparer.CurrentCultureIgnoreCase
                    ),

            SortOrder.LevelAscending =>
                results
                    .OrderBy(
                        result =>
                            result.Equipment.Level
                    )
                    .ThenBy(
                        result => result.Equipment.Name,
                        StringComparer.CurrentCultureIgnoreCase
                    ),

            SortOrder.LevelDescending =>
                results
                    .OrderByDescending(
                        result =>
                            result.Equipment.Level
                    )
                    .ThenBy(
                        result => result.Equipment.Name,
                        StringComparer.CurrentCultureIgnoreCase
                    ),

            _ =>
                results.OrderByDescending(
                    GetEffectiveBenefit
                )
        };
    }

    private IEnumerable<Equipment> OrderUnrankedItems(IEnumerable<Equipment> items) =>
        (_sortOrder switch
        {
            SortOrder.NameAscending => items.OrderBy(item => item.Name, StringComparer.CurrentCultureIgnoreCase),
            SortOrder.HighestCoefficient => items
                .OrderByDescending(item => _coefficients.TryGetValue(item.DofusDbId, out var coefficient)
                    ? CrushingCoefficient.ForCrush(item.Level, coefficient) : double.MinValue)
                .ThenBy(item => item.Name, StringComparer.CurrentCultureIgnoreCase),
            SortOrder.LevelAscending => items.OrderBy(item => item.Level)
                .ThenBy(item => item.Name, StringComparer.CurrentCultureIgnoreCase),
            SortOrder.LevelDescending => items.OrderByDescending(item => item.Level)
                .ThenBy(item => item.Name, StringComparer.CurrentCultureIgnoreCase),
            _ => items
        }).Where(MatchesSearchText);

    IEnumerable<Equipment> FilterItemsCore(IReadOnlyCollection<Equipment> items, bool useCatalogueRunes = true)
    {
        IEnumerable<Equipment> result = items;
        if (Model?.CraftJobIds.Count > 0)
            result = result.Where(item => _crushingJobCatalog?.MatchesAny(item, Model.CraftJobIds) == true);
        if (StockItemId is { } id) result = result.Where(x => x.DofusDbId == id);

        if (!string.IsNullOrWhiteSpace(
            Model?.SearchText))
        {
            string search =
                Model.SearchText.Trim();

            result = result.Where(
                item =>
                    item.Name.Contains(
                        search,
                        StringComparison.CurrentCultureIgnoreCase
                    )
            );
        }

        if (Model?.LevelMin is int levelMin)
        {
            result = result.Where(
                item => item.Level >= levelMin
            );
        }

        if (Model?.LevelMax is int levelMax)
        {
            result = result.Where(
                item => item.Level <= levelMax
            );
        }

        HashSet<EquipmentType> equipmentTypes =
            ComputeEquipmentTypes();

        if (equipmentTypes.Count > 0)
        {
            result = result.Where(
                item =>
                    equipmentTypes.Contains(
                        item.Type
                    )
            );
        }

        IReadOnlyList<RuneFilterCriterion> criteria =
            Model?.RuneFilters.Where(r=>BestCrush.Domain.Services.CrushingFocusRules.IsFilterRune(r.RuneName)).ToArray() ?? [];

        if (useCatalogueRunes && criteria.Count > 0)
        {
            var stats=criteria.Select(c=>c.Characteristic).Distinct().ToArray();
            result=result.Where(equipment=>BestCrush.Services.CrushingSearchFilters.MatchesRunes(equipment,stats,Model!.RuneMatchMode));
        }

        return result;
    }

    HashSet<EquipmentType> ComputeEquipmentTypes() => Model?.EquipmentType.GetSelectedTypes().ToHashSet() ?? [];

    private static ItemCrushResult ToItemCrushResult(
        EquipmentProfitabilityScenario scenario)
    {
        return new ItemCrushResult(
            scenario.Equipment,
            scenario.Coefficient,
            scenario.Cost,
            scenario.CraftCost,
            scenario.PurchaseBenefit,
            scenario.PurchaseYield,
            scenario.CraftBenefit,
            scenario.CraftYield,
            scenario.FocusedCharacteristic,
            scenario.Runes,
            scenario.RuneValues,
            scenario.AdjustedRuneValue,
            scenario.TargetRoiPercent,
            scenario.MaximumCostAtTargetRoi,
            scenario.PurchaseTargetMargin,
            scenario.CraftTargetMargin,
            scenario.PurchaseMinimumCoefficientPercent,
            scenario.CraftMinimumCoefficientPercent,
            scenario.PurchaseState,
            scenario.CraftState
        );
    }

    readonly record struct ItemCrushResult(
        Equipment Equipment,
        CoefficientObservation Coefficient,
        MarketPriceObservation? Cost,
        CraftCostResult CraftCost,
        double? PurchaseBenefit,
        double? PurchaseYield,
        double? CraftBenefit,
        double? CraftYield,
        Characteristic? FocusedCharacteristic,
        IReadOnlyDictionary<Rune, double> Runes,
        IReadOnlyDictionary<Rune, MarketValueResult> RuneValues,
        double AdjustedRuneValue,
        double TargetRoiPercent,
        double? MaximumCostAtTargetRoi,
        double? PurchaseTargetMargin,
        double? CraftTargetMargin,
        double? PurchaseMinimumCoefficientPercent,
        double? CraftMinimumCoefficientPercent,
        ProfitabilityState PurchaseState,
        ProfitabilityState CraftState)
    {
        public StockCraftPlan? StockPlan { get; init; }
        public double CraftRankingYield => StockPlan is not null && CraftCost.TotalCost == 0 && CraftBenefit > 0
            ? double.PositiveInfinity : CraftYield ?? double.MinValue;

        public double Benefits =>
            PurchaseBenefit is null
                ? CraftBenefit ?? double.MinValue
                : CraftBenefit is null
                    ? PurchaseBenefit.Value
                    : Math.Max(
                        PurchaseBenefit.Value,
                        CraftBenefit.Value
                    );

        public double Yield => Math.Max(PurchaseYield ?? double.MinValue, CraftRankingYield);
    }

}
