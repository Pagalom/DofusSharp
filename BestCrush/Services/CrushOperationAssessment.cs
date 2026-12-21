using BestCrush.Domain.Models;
using BestCrush.Domain.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace BestCrush.Services;

internal static class CrushOperationAssessment
{
    // Number copies by equipment, never by position across unrelated items.
    // The pre-crush quote already includes one step and is independent of the actual result.
    internal static NetworkCrushResultLine[] PrepareBatch(IReadOnlyList<NetworkCrushResultLine> lines)
    {
        Dictionary<long, int> counts = [];
        return lines.Select(line =>
        {
            var id = line.EquipmentDofusDbId;
            int iteration = counts[id] = counts.GetValueOrDefault(id) + 1;
            return line with { Iteration = iteration };
        }).ToArray();
    }

    internal static CrushCoefficientEstimate? Prediction(NetworkCrushResultLine line, int? level)
    {
        if (line.Initial is { } quote)
            return new(CrushingCoefficient.ForCrush(level ?? 0, quote.CoefficientPercent, null, line.Iteration), quote.Source);
        if (line.PriorCoefficient is not { } prior || level is not (> 0 and <= 200)) return null;
        return new(CrushingCoefficient.ForCrush(level.Value, prior.CoefficientPercent, prior.Source, line.Iteration), prior.Source);
    }

    internal static CrushInitialEstimate? InitialQuote(NetworkCrushResultLine line, int? level)
    {
        var quote = line.Initial;
        if (quote is null || line.Iteration == 1 || quote.CoefficientPercent <= 0 ||
            Prediction(line, level) is not { } predicted) return quote;
        return quote with { Value = quote.Value * (predicted.Percent / quote.CoefficientPercent),
            CoefficientPercent = predicted.Percent };
    }

    internal static async Task<CrushHistorySessionWriteModel> AddToHistoryAsync(IServiceProvider services,
        CrushHistorySessionWriteModel history, IReadOnlyList<NetworkCrushResultLine> lines,
        IReadOnlyDictionary<long, Equipment?> equipment, IReadOnlyDictionary<long, Rune> runes,
        IReadOnlyDictionary<(long DofusDbId, int Quantity), MarketPriceObservation> observations)
    {
        var runeMarket = runes.Values.Where(rune => Enum.IsDefined(rune.Characteristic))
            .Select(rune => new ForgemagingRune(rune.DofusDbId, rune.Name, rune.Characteristic,
                ForgemagingDataService.RuneGain(rune.Name, rune.Characteristic), null)).ToArray();
        var resale = services.GetRequiredService<MarketPriceService>();
        var store = services.GetService<ForgemagingSessionStore>();
        var keys = lines.Select(line => line.ObservedItem is { } item
            ? ForgemagedEquipmentStock.InstanceKey(history.ServerName, line.EquipmentDofusDbId, item.ItemUid) : null).ToArray();
        Dictionary<string, ForgemagingSession> sessions = [];
        Dictionary<string, EquipmentAcquisition> acquisitions = [];
        var instances = lines.Select((line, index) => (line.EquipmentDofusDbId, Key: keys[index]))
            .Where(row => row.Key is not null).Select(row => (row.EquipmentDofusDbId, row.Key!)).ToArray();
        try
        {
            if (store is not null && instances.Length > 0)
            {
                sessions = store.GetObserved(history.ServerName, instances);
                acquisitions = store.GetAcquisitions(history.ServerName, instances);
            }
        }
        catch (InvalidDataException error)
        {
            services.GetService<ILogger<CrushSessionService>>()?.LogWarning(error, "Could not read FM sessions for the crushing history");
            sessions = [];
        }

        var recipeEquipment = equipment.Values.OfType<Equipment>().Where(item => item.Recipe.Count + item.EquipmentRecipe.Count > 0).ToArray();
        var costs = new Dictionary<long, long?>();
        if (recipeEquipment.Length > 0)
        {
            var prices = services.GetRequiredService<MarketPriceService>();
            var craft = services.GetRequiredService<CraftCostService>();
            var resourcePrices = await prices.GetLatestObservationsForServerAsync(MarketObjectType.Resource, history.ServerName, excludeUnavailableLots: true);
            var equipmentPrices = await prices.GetLatestObservationsForServerAsync(MarketObjectType.Equipment, history.ServerName, excludeUnavailableLots: true);
            foreach (var item in recipeEquipment)
                costs[item.DofusDbId] = craft.Calculate(item, resourcePrices, equipmentPrices).TotalCost;
        }

        Dictionary<ulong, ForgemagingEffectDefinition>? effects = null;
        if (lines.Any(line => line.FocusEffect is > 0 || line.ObservedItem is { EffectWire: not null } or { StatsComplete: true, Stats.Count: > 0 }) &&
            services.GetService<ActivityCatalogService>() is { } catalog)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
            try { effects = (await catalog.GetForgemagingEffectsAsync(timeout.Token)).ToDictionary(effect => effect.Code); }
            catch (Exception error) when (error is HttpRequestException or OperationCanceledException or IOException or System.Text.Json.JsonException)
            { services.GetService<ILogger<CrushSessionService>>()?.LogDebug(error, "Crush effect catalogue unavailable"); }
        }

        var assessed = history.Equipments.Select((row, index) =>
        {
            var line = lines[index];
            var item = equipment.GetValueOrDefault(line.EquipmentDofusDbId);
            var session = keys[index] is { } key ? sessions.GetValueOrDefault(key) : null;
            var acquisition = keys[index] is { } acquisitionKey ? acquisitions.GetValueOrDefault(acquisitionKey) : null;
            var paid = acquisition is { Kind: EquipmentAcquisitionKind.Purchase } && acquisition.RecordedAtUtc <= history.StartedAtUtc
                ? acquisition.PricePaid : null;
            var roll = ResolveRoll(line, item, session, effects, history.StartedAtUtc);
            var comparison = Compare(line, item?.Level ?? session?.Level, roll,
                session?.Attempts.Where(attempt => attempt.FromGame && attempt.AtUtc <= history.StartedAtUtc).ToArray() ?? [],
                runeMarket, observations, resale, costs.GetValueOrDefault(line.EquipmentDofusDbId), effects);
            return row with { Comparison = comparison with
            {
                RecordedAcquisitionCost = paid,
                Crafted = acquisition is { Kind: EquipmentAcquisitionKind.Craft } && acquisition.RecordedAtUtc <= history.StartedAtUtc
            } };
        }).ToArray();
        return history with { Equipments = assessed };
    }

    internal static IReadOnlyList<ForgemagingLine>? ResolveRoll(NetworkCrushResultLine line, Equipment? equipment,
        ForgemagingSession? session, IReadOnlyDictionary<ulong, ForgemagingEffectDefinition>? effects, DateTime crushedAt)
    {
        var lastAttempt = session?.Attempts.LastOrDefault(attempt => attempt.FromGame && attempt.AtUtc <= crushedAt);
        var workshopAt = session?.LastObservedRollAtUtc is { } date && date <= crushedAt ? date : lastAttempt?.AtUtc;
        var workshopRoll = session?.LastObservedRollAtUtc == workshopAt &&
            session?.Lines is { Count: > 0 } lines && lines.All(l => l.Current.HasValue) ? lines : lastAttempt?.After;
        var observed=line.ObservedItem;
        var stats=observed is not null && effects is not null
            ? observed.EffectWire is { } raw?ForgemagedEquipmentStock.MapWireEffects(raw,effects):
                observed is {StatsComplete:true,Stats.Count:>0}?ForgemagedEquipmentStock.MapEffects(observed.Stats.Select(s=>(s.EffectId,(long?)s.Value)),effects):null
            :null;
        if (observed is not null && stats is not null && (workshopRoll is null || workshopAt is null || observed.ObservedAtUtc >= workshopAt))
        {
            var native = equipment?.Characteristics.GroupBy(l => l.Characteristic).ToDictionary(g => g.Key, g => g.First());
            return stats.Select(stat =>
            {
                var bounds = native?.GetValueOrDefault(stat.Key);
                return new ForgemagingLine { Characteristic = stat.Key, Current = stat.Value,
                    Minimum = bounds is null ? null : Math.Min(bounds.From, bounds.To),
                    Maximum = bounds is null ? null : Math.Max(bounds.From, bounds.To) };
            }).ToArray();
        }
        // A more recent unreadable observation does not certify that the workshop's jet was still in use.
        return line.ObservedItem?.ObservedAtUtc > workshopAt ? null : workshopRoll;
    }

    internal static CrushEquipmentComparison Compare(NetworkCrushResultLine line, int? level, IReadOnlyList<ForgemagingLine>? roll,
        IReadOnlyList<ForgemagingAttempt> attempts, IReadOnlyList<ForgemagingRune> market,
        IReadOnlyDictionary<(long DofusDbId, int Quantity), MarketPriceObservation> observations,
        MarketPriceService resale, long? craftCost,
        IReadOnlyDictionary<ulong, ForgemagingEffectDefinition>? effects = null)
    {
        var obtained = line.Runes.Where(r => r.Quantity > 0).GroupBy(rune => rune.DofusDbId)
            .ToDictionary(g => g.Key, g => g.Sum(rune => rune.Quantity));
        // A single rune type can also be the only surviving drop without a focus.
        // Never substitute the most lucrative scenario for an unobserved action.
        Characteristic? focus = null;
        var evidence = CrushFocusEvidence.Unknown;
        if (line.FocusEffect == 0) evidence = CrushFocusEvidence.Request;
        else if (obtained.Count > 1) evidence = CrushFocusEvidence.MultipleRuneTypes;
        else if (line.FocusEffect is > 0 and var effect &&
            effects?.GetValueOrDefault(effect) is { Stat: { } selected, Sign: 1 } &&
            (roll is null || CrushingFocusRules.IsAvailable(roll, selected)) &&
            (obtained.Count == 0 || market.Any(r => r.Characteristic == selected && obtained.ContainsKey(r.Id))))
        {
            evidence = CrushFocusEvidence.Request;
            focus = selected;
        }

        var predicted = Prediction(line, level);
        var initial = InitialQuote(line, level);
        ForgemagingCrushValue? expected = null;
        if (level is { } itemLevel && roll is not null)
        {
            if (initial is null && predicted is not null)
            {
                var before = ForgemagingCrushAssessment.EstimateRoll(itemLevel, roll, market,
                    new(predicted.Percent, null) { ResalePrices = observations });
                if (before.Best is { } best)
                    initial = new(best.Value, predicted.Percent, predicted.Source, best.Focus, Reconstructed: true);
            }
            if (evidence != CrushFocusEvidence.Unknown && line.CoefficientPercent > 0 && double.IsFinite(line.CoefficientPercent))
            {
                var actual = ForgemagingCrushAssessment.EstimateRoll(itemLevel, roll, market,
                    new(line.CoefficientPercent, null) { ResalePrices = observations }, includeRuneQuantities: true);
                expected = actual.Scenarios.FirstOrDefault(s => s.Focus == focus);
            }
        }
        var expectedQuantities = expected?.RuneQuantities ?? new Dictionary<long, double>();
        var obtainedPrices = obtained.Select(rune => resale.CalculateValue(rune.Key, rune.Value, observations)).ToArray();
        double? obtainedValue = obtainedPrices.All(price => price.HasValue)
            ? RuneSaleValuation.AfterListingTax(obtainedPrices.Sum(price => price!.Value.Value)) : null;
        var names = market.ToDictionary(rune => rune.Id, rune => rune.Name);
        var rows = obtained.Keys.Union(expectedQuantities.Keys).Select(id => new CrushRuneComparison(
            names.GetValueOrDefault(id, $"Rune #{id}"), expected is null ? null : expectedQuantities.GetValueOrDefault(id),
            obtained.GetValueOrDefault(id)) { DofusDbId = id }).OrderBy(rune => rune.Name).ToArray();
        var receipt = ForgemagingReceipt.FromAttempts(attempts);
        return new(expected?.Value, obtainedValue, focus, receipt.Count, receipt.KnownCost,
            receipt.Unpriced, craftCost, rows)
        {
            Initial = initial, PredictedCoefficient = predicted, FocusEvidence = evidence,
            FmBreakdown = receipt.Breakdown
        };
    }
}
