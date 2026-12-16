using BestCrush.Domain;
using BestCrush.Domain.Models;
using BestCrush.Domain.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace BestCrush.Services;

public sealed record ItemEconomicGraphPoint(DateTime AtUtc, double? Purchase, double? Craft, double? Coefficient);
public sealed record ItemEconomicGraphProjectionPoint(int Iteration, double? Purchase, double? Craft,
    double Coefficient, double? NetRuneValue);
internal readonly record struct ProfitableCrushForecast(int Count, bool AtLeast, double? PriceCeiling);
public sealed record ItemEconomicGraphSnapshot(IReadOnlyList<ItemEconomicGraphPoint> History,
    double? PurchaseCost, double? CraftCost, double? CoefficientPercent, CoefficientSource? CoefficientSource,
    double? NetRuneValueAt100, int Level, bool CanCrush)
{
    public double[] KnownPurchaseOffers { get; init; } = [];
    public DateTime? PurchaseOffersObservedAtUtc { get; init; }
    public IReadOnlySet<(MarketObjectType Type, long ItemId)> Dependencies { get; init; } =
        new HashSet<(MarketObjectType, long)>();
    public bool HasHistoricalCraftReconstruction { get; init; }
    public bool HistoryTruncated { get; init; }
    public string? ProjectionModel { get; init; }
}

/// <summary>Lazy item-scoped historical states and explicitly conditional crushing projections.</summary>
public sealed class ItemEconomicGraphService(IServiceScopeFactory scopes)
{
    public const int MaximumHistoryPoints = 512;
    private const int MaximumHistoryEvents = 8192;
    private const int MaximumProjectionHorizon = 2000;

    public async Task<ItemEconomicGraphSnapshot> LoadAsync(ItemEconomicGraphRequest request, CancellationToken token = default)
    {
        using var scope = scopes.CreateScope();
        var services = scope.ServiceProvider;
        var db = services.GetRequiredService<BestCrushDbContext>();
        var prices = services.GetRequiredService<MarketPriceService>();
        var priority = services.GetRequiredService<IDataPriorityProvider>();
        var craftCalculator = services.GetService<CraftCostService>() ?? new CraftCostService(prices);
        var now = DateTime.UtcNow;
        Equipment? equipment = request.ObjectType == MarketObjectType.Equipment
            ? await db.Equipments.AsNoTracking().Where(e => e.DofusDbId == request.ItemId)
                .Include(e => e.Characteristics).Include(e => e.Recipe).ThenInclude(e => e.Resource)
                .Include(e => e.EquipmentRecipe).ThenInclude(e => e.IngredientEquipment)
                .AsSplitQuery().SingleOrDefaultAsync(token) : null;
        var dependencies = new HashSet<(MarketObjectType, long)> { (request.ObjectType, request.ItemId) };
        if (equipment is not null)
        {
            foreach (var ingredient in equipment.Recipe) dependencies.Add((MarketObjectType.Resource, ingredient.Resource.DofusDbId));
            foreach (var ingredient in equipment.EquipmentRecipe) dependencies.Add((MarketObjectType.Equipment, ingredient.IngredientEquipment.DofusDbId));
        }
        CraftRecipeIngredient[] productRecipe = equipment is null ? request.Recipe?.ToArray() ?? [] : [];
        foreach (var ingredient in productRecipe) dependencies.Add((ingredient.MarketType, ingredient.ItemId));
        var resourceIds = dependencies.Where(d => d.Item1 == MarketObjectType.Resource).Select(d => d.Item2).ToArray();
        var equipmentIds = dependencies.Where(d => d.Item1 == MarketObjectType.Equipment).Select(d => d.Item2).ToArray();
        var runeIds = dependencies.Where(d => d.Item1 == MarketObjectType.Rune).Select(d => d.Item2).ToArray();
        var relevant = db.MarketPriceObservations.AsNoTracking().Where(p => p.ServerName == request.ServerName && p.ObservedAtUtc <= now &&
            (p.ObjectType == MarketObjectType.Resource && resourceIds.Contains(p.DofusDbId) ||
             p.ObjectType == MarketObjectType.Equipment && equipmentIds.Contains(p.DofusDbId) ||
             p.ObjectType == MarketObjectType.Rune && runeIds.Contains(p.DofusDbId)));
        var from = now.AddDays(-60);
        var recent = await relevant.Where(p => p.ObservedAtUtc >= from).OrderByDescending(p => p.ObservedAtUtc)
            .ThenByDescending(p => p.Id).Take(MaximumHistoryEvents + 1).ToArrayAsync(token);
        bool truncated = recent.Length > MaximumHistoryEvents;
        if (truncated) from = recent[MaximumHistoryEvents - 1].ObservedAtUtc.AddTicks(1);
        recent = recent.Where(p => p.ObservedAtUtc >= from).Take(MaximumHistoryEvents).ToArray();
        var carry = await relevant.Where(p => p.ObservedAtUtc < from)
            .GroupBy(p => new { p.ObjectType, p.DofusDbId, p.Quantity, p.Source })
            .Select(g => g.OrderByDescending(p => p.ObservedAtUtc).ThenByDescending(p => p.Id).First()).ToArrayAsync(token);

        CoefficientObservation[] coefficientRows = [];
        CoefficientObservation? currentCoefficient = null;
        if (equipment is not null && request.Crushing)
        {
            var coefficientQuery = db.CoefficientObservations.AsNoTracking().Where(c => c.ServerName == request.ServerName &&
                c.DofusDbId == request.ItemId && c.Source != CoefficientSource.Unknown &&
                !(c.Source == CoefficientSource.DofocusInitial && c.IsCleared) && c.ObservedAtUtc <= now);
            var coefficientRecent = await coefficientQuery.Where(c => c.ObservedAtUtc >= from)
                .OrderByDescending(c => c.ObservedAtUtc).ThenByDescending(c => c.CaptureOrder)
                .Take(MaximumHistoryEvents + 1).ToArrayAsync(token);
            if (coefficientRecent.Length > MaximumHistoryEvents)
            {
                truncated = true;
                from = coefficientRecent[MaximumHistoryEvents - 1].ObservedAtUtc.AddTicks(1);
                recent = recent.Where(p => p.ObservedAtUtc >= from).ToArray();
                carry = await relevant.Where(p => p.ObservedAtUtc < from)
                    .GroupBy(p => new { p.ObjectType, p.DofusDbId, p.Quantity, p.Source })
                    .Select(g => g.OrderByDescending(p => p.ObservedAtUtc).ThenByDescending(p => p.Id).First()).ToArrayAsync(token);
            }
            var coefficientCarry = await coefficientQuery.Where(c => c.ObservedAtUtc < from).GroupBy(c => c.Source)
                .Select(g => g.OrderByDescending(c => c.ObservedAtUtc).ThenByDescending(c => c.CaptureOrder).First()).ToArrayAsync(token);
            coefficientRows = coefficientCarry.Concat(coefficientRecent.Where(c => c.ObservedAtUtc >= from).Take(MaximumHistoryEvents)).ToArray();
            currentCoefficient = await services.GetRequiredService<CoefficientService>()
                .GetLatestObservationAsync(request.ItemId, request.ServerName, token);
        }
        var preferences = await db.DataSourcePreferences.AsNoTracking().Where(p => p.ServerName == request.ServerName).ToArrayAsync(token);
        var preferenceMaps = preferences.GroupBy(p => (p.ObjectType, p.Kind))
            .ToDictionary(g => g.Key, g => (IReadOnlyDictionary<(long, int), MarketPriceSource>)g.ToDictionary(p => (p.ItemId, p.Quantity), p => p.Source));
        MarketPriceSource Preferred(MarketObjectType type, long id, int quantity, DataValueKind kind = DataValueKind.Price) =>
            DataSourceResolution.Resolve(priority, preferenceMaps.GetValueOrDefault((type, kind)) ??
                new Dictionary<(long, int), MarketPriceSource>(), id, quantity);
        var history = BuildHistory(equipment, request.ObjectType, request.ItemId, from, now, carry.Concat(recent).ToArray(),
            coefficientRows, (type, id, quantity) => Preferred(type, id, quantity),
            Preferred(MarketObjectType.Equipment, request.ItemId, 0, DataValueKind.CrushingCoefficient), craftCalculator,
            productRecipe, prices);

        // The graph already loaded these exact item/ingredient histories. Keep
        // the shared source/outlier rules without materializing the whole server.
        var loadedQuotes = carry.Concat(recent).ToArray();
        var noPreferences = new Dictionary<(long, int), MarketPriceSource>();
        IReadOnlyDictionary<(long DofusDbId, int Quantity), MarketPriceObservation> CurrentQuotes(MarketObjectType type) =>
            prices.ResolveLoadedObservations(type, loadedQuotes,
                preferenceMaps.GetValueOrDefault((type, DataValueKind.Price)) ?? noPreferences);
        var resourceQuotes = CurrentQuotes(MarketObjectType.Resource);
        var equipmentQuotes = CurrentQuotes(MarketObjectType.Equipment);
        var runeQuotes = CurrentQuotes(MarketObjectType.Rune);
        var currentQuotes = request.ObjectType switch
        {
            MarketObjectType.Resource => resourceQuotes,
            MarketObjectType.Equipment => equipmentQuotes,
            _ => runeQuotes
        };
        double? purchase = UnitPrice(request.ObjectType, request.ItemId, currentQuotes.Values);
        bool hasRecipe = equipment is not null && equipment.Recipe.Count + equipment.EquipmentRecipe.Count > 0 || productRecipe.Length > 0;
        double? craft = equipment is not null && hasRecipe ? craftCalculator.Calculate(equipment, resourceQuotes, equipmentQuotes).TotalCost
            : GenericCraftCost(productRecipe, resourceQuotes.Values.Concat(equipmentQuotes.Values).Concat(runeQuotes.Values), prices);
        bool eligible = request.Crushing && equipment is { Level: >= 1 and <= 200 } &&
            equipment.Type is not (EquipmentType.Pet or EquipmentType.Petsmount or EquipmentType.Mount or EquipmentType.Trophy);
        double? valueAt100 = null;
        if (eligible)
        {
            var market = await services.GetRequiredService<ForgemagingDataService>().GetRuneMarketAsync(request.ServerName, token);
            var displayedStats = request.Roll?.Select(line => line.Characteristic).ToHashSet()
                ?? equipment!.Characteristics.Select(c => c.Characteristic).ToHashSet();
            foreach (var rune in market.Runes.Where(r => displayedStats.Contains(r.Characteristic)))
                dependencies.Add((MarketObjectType.Rune, rune.Id));
            bool conservative = services.GetService<IBestCrushSettingsProvider>()?.CrushYieldEstimationMode == CrushYieldEstimationMode.Conservative;
            var roll = request.Roll ?? equipment!.Characteristics.GroupBy(c => c.Characteristic).Select(g => g.First()).Select(c =>
                new ForgemagingLine { Characteristic = c.Characteristic, Minimum = Math.Min(c.From, c.To), Maximum = Math.Max(c.From, c.To),
                    Current = conservative ? Math.Min(c.From, c.To) : (int)Math.Round((c.From + (double)c.To) / 2) }).ToArray();
            var estimate = ForgemagingCrushAssessment.EstimateRoll(equipment!.Level, roll, market.Runes,
                new(100, null) { Source = CoefficientSource.InGameAutomatic, ResalePrices = market.ResalePrices });
            if (estimate.Missing.Count == 0 && estimate.Best is { Value: > 0 } best && double.IsFinite(best.Value)) valueAt100 = best.Value;
        }
        var coefficient = eligible ? CrushingCoefficient.Resolve(currentCoefficient, request.ItemId, request.ServerName) : null;
        var offers = request.ObjectType == MarketObjectType.Equipment
            ? ValidPurchaseOffers(equipmentQuotes.GetValueOrDefault((request.ItemId, 1)),
                services.GetService<EquipmentMarketOfferBook>()?.SnapshotFor(request.ServerName, request.ItemId, now)) : null;
        return new(history, purchase, craft, coefficient?.CoefficientPercent, coefficient?.Source, valueAt100,
            equipment?.Level ?? 0, eligible)
        {
            KnownPurchaseOffers = offers?.Prices.ToArray() ?? [],
            PurchaseOffersObservedAtUtc = offers?.ObservedAtUtc,
            Dependencies = dependencies,
            HasHistoricalCraftReconstruction = hasRecipe,
            HistoryTruncated = truncated || history.Count > 0 && history[0].AtUtc > from,
            ProjectionModel = eligible ? ProjectionDescription(equipment!.Level) : null
        };
    }

    internal static IReadOnlyList<ItemEconomicGraphPoint> BuildHistory(Equipment? equipment, MarketObjectType type, long itemId,
        DateTime from, DateTime now, IReadOnlyCollection<MarketPriceObservation> prices,
        IReadOnlyCollection<CoefficientObservation> coefficients, Func<MarketObjectType, long, int, MarketPriceSource> preferred,
        MarketPriceSource coefficientPreference, CraftCostService craftCalculator,
        IReadOnlyList<CraftRecipeIngredient>? productRecipe = null, MarketPriceService? market = null)
    {
        var events = prices.Where(p => p.ObservedAtUtc <= now).OrderBy(p => p.ObservedAtUtc).ThenBy(p => p.Id).ToArray();
        var coefficientEvents = coefficients.Where(c => c.ObservedAtUtc <= now && c.Source != CoefficientSource.Unknown)
            .OrderBy(c => c.ObservedAtUtc).ThenBy(c => c.CaptureOrder).ThenBy(c => c.Id).ToArray();
        var dates = events.Select(p => p.ObservedAtUtc).Concat(coefficientEvents.Select(c => c.ObservedAtUtc))
            .Where(at => at >= from && at <= now).Append(from).Append(now).Distinct().Order().ToArray();
        if (dates.Length > MaximumHistoryPoints)
        {
            // A missing-price interval must remain a break in the chart, even
            // when otherwise redundant observations are reduced for rendering.
            var important = new HashSet<DateTime> { from, now };
            foreach (var group in events.GroupBy(p => (p.ObjectType, p.DofusDbId, p.Quantity, p.Source)))
            {
                var sequence = group.ToArray();
                for (int i = 0; i < sequence.Length; i++)
                    if (sequence[i].IsCleared)
                    {
                        if (sequence[i].ObservedAtUtc >= from) important.Add(sequence[i].ObservedAtUtc);
                        if (i + 1 < sequence.Length && sequence[i + 1].ObservedAtUtc >= from) important.Add(sequence[i + 1].ObservedAtUtc);
                    }
            }
            foreach (var group in coefficientEvents.GroupBy(c => c.Source))
            {
                var sequence = group.ToArray();
                for (int i = 0; i < sequence.Length; i++)
                    if (sequence[i].IsCleared)
                    {
                        if (sequence[i].ObservedAtUtc >= from) important.Add(sequence[i].ObservedAtUtc);
                        if (i + 1 < sequence.Length && sequence[i + 1].ObservedAtUtc >= from) important.Add(sequence[i + 1].ObservedAtUtc);
                    }
            }
            if (important.Count > MaximumHistoryPoints)
            {
                important = important.OrderDescending().Take(MaximumHistoryPoints).ToHashSet();
                from = important.Min();
            }
            var candidates = dates.Where(at => at >= from && !important.Contains(at)).ToArray();
            int budget = MaximumHistoryPoints - important.Count;
            int sampleCount = Math.Min(budget, candidates.Length);
            if (sampleCount > 0)
                for (int i = 0; i < sampleCount; i++)
                    important.Add(candidates[sampleCount == 1 ? candidates.Length / 2 :
                        (int)((long)i * (candidates.Length - 1) / (sampleCount - 1))]);
            dates = important.Order().ToArray();
        }
        var latest = new Dictionary<(MarketObjectType Type, long Id, int Lot, MarketPriceSource Source), MarketPriceObservation>();
        var latestCoefficients = new Dictionary<CoefficientSource, CoefficientObservation>();
        HashSet<(MarketObjectType, long)> ingredientIds = equipment is null
            ? (productRecipe ?? []).Select(r => (r.MarketType, r.ItemId)).ToHashSet()
            : equipment.Recipe.Select(r => (MarketObjectType.Resource, r.Resource.DofusDbId))
            .Concat(equipment.EquipmentRecipe.Select(r => (MarketObjectType.Equipment, r.IngredientEquipment.DofusDbId))).ToHashSet();
        (MarketObjectType, long, int, long)[]? previousCraftQuotes = null;
        double? craft = null;
        int nextPrice = 0, nextCoefficient = 0;
        List<ItemEconomicGraphPoint> result = [];
        foreach (var at in dates)
        {
            while (nextPrice < events.Length && events[nextPrice].ObservedAtUtc <= at)
            {
                var p = events[nextPrice++]; latest[(p.ObjectType, p.DofusDbId, p.Quantity, p.Source)] = p;
            }
            while (nextCoefficient < coefficientEvents.Length && coefficientEvents[nextCoefficient].ObservedAtUtc <= at)
            {
                var c = coefficientEvents[nextCoefficient++]; latestCoefficients[c.Source] = c;
            }
            var effective = latest.Values.GroupBy(p => (p.ObjectType, p.DofusDbId, p.Quantity))
                .Select(group => EffectivePrice(group, preferred(group.Key.ObjectType, group.Key.DofusDbId, group.Key.Quantity)))
                .OfType<MarketPriceObservation>().ToArray();
            var resourceQuotes = effective.Where(p => p.ObjectType == MarketObjectType.Resource).ToDictionary(p => (p.DofusDbId, p.Quantity));
            var equipmentQuotes = effective.Where(p => p.ObjectType == MarketObjectType.Equipment).ToDictionary(p => (p.DofusDbId, p.Quantity));
            var craftQuotes = effective.Where(p => ingredientIds.Contains((p.ObjectType, p.DofusDbId)))
                .OrderBy(p => p.ObjectType).ThenBy(p => p.DofusDbId).ThenBy(p => p.Quantity)
                .Select(p => (p.ObjectType, p.DofusDbId, p.Quantity, p.Price)).ToArray();
            if (previousCraftQuotes is null || !previousCraftQuotes.SequenceEqual(craftQuotes))
            {
                craft = equipment is not null && ingredientIds.Count > 0
                    ? craftCalculator.Calculate(equipment, resourceQuotes, equipmentQuotes).TotalCost
                    : GenericCraftCost(productRecipe, effective, market);
                previousCraftQuotes = craftQuotes;
            }
            var coefficient = EffectiveCoefficient(latestCoefficients, coefficientPreference);
            result.Add(new(at, UnitPrice(type, itemId, effective), craft, coefficient));
        }
        return result;
    }

    private static MarketPriceObservation? EffectivePrice(IEnumerable<MarketPriceObservation> observations, MarketPriceSource preferred)
    {
        var manual = observations.FirstOrDefault(p => p.Source == MarketPriceSource.Manual);
        var game = observations.FirstOrDefault(p => p.Source == MarketPriceSource.InGameAutomatic);
        // Match the existing purchase planner: withdrawal wins over an older manual quotation.
        if (game is { IsCleared: true } && (manual is not { IsCleared: false } || manual.ObservedAtUtc <= game.ObservedAtUtc)) return null;
        if (manual is not { IsCleared: false, Price: > 0 }) manual = null;
        if (game is not { IsCleared: false, Price: > 0 }) game = null;
        return preferred == MarketPriceSource.InGameAutomatic ? game ?? manual : manual ?? game;
    }

    internal static EquipmentMarketOfferSnapshot? ValidPurchaseOffers(MarketPriceObservation? effective, EquipmentMarketOfferSnapshot? snapshot) =>
        effective is { Source: MarketPriceSource.InGameAutomatic, IsCleared: false, Price: > 0 } &&
        snapshot is { Prices.Count: > 0 } && snapshot.Prices.All(price => price > 0 && double.IsFinite(price)) &&
        snapshot.Prices.Min() == effective.Price ? snapshot : null;

    private static double? GenericCraftCost(IReadOnlyList<CraftRecipeIngredient>? recipe,
        IEnumerable<MarketPriceObservation> quotes, MarketPriceService? market)
    {
        if (recipe is not { Count: > 0 } || market is null || recipe.Any(i => i.ItemId <= 0 || i.Count <= 0)) return null;
        var byType = quotes.GroupBy(p => p.ObjectType).ToDictionary(g => g.Key,
            g => (IReadOnlyDictionary<(long DofusDbId, int Quantity), MarketPriceObservation>)g.ToDictionary(p => (p.DofusDbId, p.Quantity)));
        long total = 0;
        foreach (var group in recipe.GroupBy(i => (i.MarketType, i.ItemId)))
        {
            long required = group.Sum(i => (long)i.Count);
            if (required > int.MaxValue || !byType.TryGetValue(group.Key.MarketType, out var itemQuotes)) return null;
            var purchase = market.CalculateMinimumPurchaseCost(group.Key.ItemId, (int)required, itemQuotes);
            if (purchase is null || purchase.TotalCost > long.MaxValue - total) return null;
            total += purchase.TotalCost;
        }
        return total;
    }

    private static double? EffectiveCoefficient(IReadOnlyDictionary<CoefficientSource, CoefficientObservation> observations, MarketPriceSource preferred)
    {
        CoefficientObservation? Valid(CoefficientSource source) => observations.GetValueOrDefault(source) is { IsCleared: false, CoefficientPercent: > 0 } c &&
            double.IsFinite(c.CoefficientPercent) ? c : null;
        var value = preferred == MarketPriceSource.InGameAutomatic
            ? Valid(CoefficientSource.InGameAutomatic) ?? Valid(CoefficientSource.Manual)
            : Valid(CoefficientSource.Manual) ?? Valid(CoefficientSource.InGameAutomatic);
        return (value ?? Valid(CoefficientSource.DofocusInitial))?.CoefficientPercent;
    }

    private static double? UnitPrice(MarketObjectType type, long id, IEnumerable<MarketPriceObservation> quotes)
    {
        var item = quotes.Where(p => p.ObjectType == type && p.DofusDbId == id && p.Price > 0 && !p.IsCleared);
        if (type == MarketObjectType.Equipment) return item.FirstOrDefault(p => p.Quantity == 1)?.Price;
        return MarketPriceService.CheapestUnitQuote(item) is { Quantity: > 0 } quote ? (double)quote.Price / quote.Quantity : null;
    }

    public static double CoefficientStepFactor(int level) => level switch
    {
        16 => 0.00001404584591678526,
        50 => 0.00003792173756729123,
        100 => 0.00007301888342961738,
        196 => 0.00013561565258998634,
        _ => 0.0000007022 * (level + 4)
    };

    private static string ProjectionDescription(int level) => level is 16 or 50 or 100 or 196
        ? "Projection approximative fondée sur les essais au même niveau."
        : "Projection approximative : modèle dépendant du niveau, non validé pour tous les objets.";

    public static IReadOnlyList<ItemEconomicGraphProjectionPoint> Project(ItemEconomicGraphSnapshot snapshot, int horizon)
    {
        if (!snapshot.CanCrush || snapshot.Level is < 1 or > 200 || snapshot.CoefficientPercent is not > 0 ||
            !double.IsFinite(snapshot.CoefficientPercent.Value)) return [];
        horizon = Math.Clamp(horizon, 0, MaximumProjectionHorizon);
        double reciprocal = 1 / snapshot.CoefficientPercent.Value, k = CoefficientStepFactor(snapshot.Level);
        var offers = snapshot.KnownPurchaseOffers.Where(p => p > 0 && double.IsFinite(p)).Order().ToArray();
        return Enumerable.Range(0, horizon + 1).Select(n =>
        {
            double coefficient = ProjectedCoefficient(reciprocal, k, n);
            double? purchase = ProjectedPurchaseCost(snapshot.PurchaseCost, offers, n);
            return new ItemEconomicGraphProjectionPoint(n, purchase, snapshot.CraftCost, coefficient,
                snapshot.NetRuneValueAt100 is > 0 && double.IsFinite(snapshot.NetRuneValueAt100.Value)
                    ? ProjectedRuneValue(coefficient, snapshot.NetRuneValueAt100.Value) : null);
        }).ToArray();
    }

    internal static ProfitableCrushForecast? ForecastProfitableCrushes(int level, double coefficient,
        double currentNetRuneValue, double? cost, double fmCost, IReadOnlyList<double> sortedOffers)
    {
        double? firstCost = ProjectedPurchaseCost(cost, sortedOffers, 1);
        if (level is < 1 or > 200 || coefficient <= 0 || !double.IsFinite(coefficient) ||
            currentNetRuneValue <= 0 || !double.IsFinite(currentNetRuneValue) ||
            firstCost is not { } knownCost || knownCost < 0 || !double.IsFinite(knownCost) ||
            fmCost < 0 || !double.IsFinite(fmCost))
            return null;

        double reciprocal = 1 / coefficient, k = CoefficientStepFactor(level);
        double valueAt100 = currentNetRuneValue / (coefficient / 100);
        if (!double.IsFinite(valueAt100)) return null;

        // Yield declines while the cost stays flat or increases through the observed offers.
        double AffordableCost(int iteration) =>
            ProjectedRuneValue(ProjectedCoefficient(reciprocal, k, iteration), valueAt100) - fmCost;

        int profitable = 0, limit = MaximumProjectionHorizon + 1;
        while (limit - profitable > 1)
        {
            int iteration = profitable + (limit - profitable) / 2;
            if (AffordableCost(iteration) > ProjectedPurchaseCost(cost, sortedOffers, iteration))
                profitable = iteration;
            else
                limit = iteration;
        }

        // Use the last profitable iteration, or the next one if none are profitable at the current cost.
        double affordableCost = AffordableCost(Math.Max(1, profitable));
        double? priceCeiling = affordableCost > 0 ? Math.Ceiling(affordableCost) - 1 : null;
        return new(profitable, profitable == MaximumProjectionHorizon, priceCeiling);
    }

    private static double ProjectedCoefficient(double reciprocal, double k, int iteration) => 1 / (reciprocal + iteration * k);

    private static double ProjectedRuneValue(double coefficient, double valueAt100) => coefficient / 100 * valueAt100;

    private static double? ProjectedPurchaseCost(double? currentCost, IReadOnlyList<double> sortedOffers, int iteration) =>
        iteration == 0 || sortedOffers.Count == 0 ? currentCost : sortedOffers[Math.Min(iteration - 1, sortedOffers.Count - 1)];
}
