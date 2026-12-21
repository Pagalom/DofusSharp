using BestCrush.Domain.Models;
using Microsoft.EntityFrameworkCore;

namespace BestCrush.Domain.Services;

public class MarketPriceService(BestCrushDbContext context,
    IDataPriorityProvider dataPriorityProvider, MarketPriceReadCache? readCache = null)
{
    // A rescan of an aging rune at the same price must reset its freshness.
    // Keep outlier comparison and the other item types on their existing window.
    private static TimeSpan ConfirmationInterval(MarketObjectType type) =>
        type == MarketObjectType.Rune ? DataFreshnessEvaluator.PriceFreshFor : MarketPriceReliability.ComparisonWindow;

    public async Task<MarketPriceObservation> AddObservationAsync(
        MarketObjectType objectType,
        long dofusDbId,
        string serverName,
        long price,
        int quantity,
        MarketPriceSource source,
        CancellationToken cancellationToken = default)
    {
        if (price <= 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(price),
                "Price must be greater than zero."
            );
        }

        if (quantity <= 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(quantity),
                "Quantity must be greater than zero."
            );
        }

        DateTime observedAtUtc =
            DateTime.UtcNow;

        MarketPriceObservation? latest =
            await context.MarketPriceObservations
                .AsNoTracking()
                .Where(observation =>
                    observation.ObjectType == objectType &&
                    observation.DofusDbId == dofusDbId &&
                    observation.ServerName == serverName &&
                    observation.Quantity == quantity &&
                    observation.Source == source)
                .OrderByDescending(observation =>
                    observation.ObservedAtUtc)
                .FirstOrDefaultAsync(cancellationToken);

        if (latest is not null &&
            !latest.IsCleared &&
            latest.Price == price &&
            observedAtUtc - latest.ObservedAtUtc <
                ConfirmationInterval(objectType))
        {
            return latest;
        }

        MarketPriceObservation observation = new()
        {
            ObjectType = objectType,
            DofusDbId = dofusDbId,
            ServerName = serverName,
            Price = price,
            Quantity = quantity,
            Source = source,
            IsCleared = false,
            ObservedAtUtc = observedAtUtc
        };

        context.MarketPriceObservations.Add(observation);
        await context.SaveChangesAsync(cancellationToken);
        readCache?.Invalidate(serverName, objectType, dofusDbId);

        return observation;
    }

    public sealed record LotSnapshotUpdate(IReadOnlyList<int> Lots,bool Persisted);
    public async Task<IReadOnlyList<int>> RecordAutomaticLotSnapshotAsync(
        MarketObjectType objectType,long dofusDbId,string serverName,
        IReadOnlyDictionary<int,long?> lotPrices,CancellationToken cancellationToken) =>
        (await RecordAutomaticLotSnapshotWithStatusAsync(objectType,dofusDbId,serverName,lotPrices,cancellationToken)).Lots;

    public async Task<LotSnapshotUpdate> RecordAutomaticLotSnapshotWithStatusAsync(
        MarketObjectType objectType,
        long dofusDbId,
        string serverName,
        IReadOnlyDictionary<int, long?> lotPrices,
        CancellationToken cancellationToken)
    {
        var previous = await context.MarketPriceObservations.AsNoTracking()
            .Where(quote => quote.ObjectType == objectType && quote.DofusDbId == dofusDbId &&
                quote.ServerName == serverName)
            .GroupBy(quote => new { quote.Quantity, quote.Source })
            .Select(group => group.OrderByDescending(quote => quote.ObservedAtUtc).First())
            .ToListAsync(cancellationToken);
        var latest = previous.ToDictionary(quote => (quote.Quantity, quote.Source));
        var now = DateTime.UtcNow;
        List<int> reportedLots = [];
        foreach (var (quantity, price) in lotPrices)
        {
            var automatic = latest.GetValueOrDefault((quantity, MarketPriceSource.InGameAutomatic));
            var manual = latest.GetValueOrDefault((quantity, MarketPriceSource.Manual));
            if (price is null)
            {
                bool manualStillCurrent = manual is { IsCleared: false } &&
                    (automatic is null || manual.ObservedAtUtc > automatic.ObservedAtUtc);
                if (automatic is not { IsCleared: false } && !manualStillCurrent)
                    continue;
            }

            reportedLots.Add(quantity);
            if (price is not null && automatic is { IsCleared: false } &&
                automatic.Price == price && now - automatic.ObservedAtUtc < ConfirmationInterval(objectType))
                continue;

            context.MarketPriceObservations.Add(new MarketPriceObservation
            {
                ObjectType = objectType,
                DofusDbId = dofusDbId,
                ServerName = serverName,
                Quantity = quantity,
                Source = MarketPriceSource.InGameAutomatic,
                Price = price ?? 0,
                IsCleared = price is null,
                ObservedAtUtc = now
            });
        }

        int written=await context.SaveChangesAsync(cancellationToken);
        if(written>0)readCache?.Invalidate(serverName, objectType, dofusDbId);
        return new(reportedLots,written>0);
    }

    public async Task ClearLocalAsync(
        MarketObjectType objectType,
        long dofusDbId,
        string serverName,
        int quantity,
        CancellationToken cancellationToken = default)
    {
        DateTime observedAtUtc =
            DateTime.UtcNow;

        MarketPriceObservation manualClear = new()
        {
            ObjectType = objectType,
            DofusDbId = dofusDbId,
            ServerName = serverName,
            Price = 0,
            Quantity = quantity,
            Source = MarketPriceSource.Manual,
            IsCleared = true,
            ObservedAtUtc = observedAtUtc
        };

        MarketPriceObservation gameClear = new()
        {
            ObjectType = objectType,
            DofusDbId = dofusDbId,
            ServerName = serverName,
            Price = 0,
            Quantity = quantity,
            Source = MarketPriceSource.InGameAutomatic,
            IsCleared = true,
            ObservedAtUtc = observedAtUtc
        };

        context.MarketPriceObservations.AddRange(
            manualClear,
            gameClear
        );

        await context.SaveChangesAsync(
            cancellationToken
        );
        readCache?.Invalidate(serverName, objectType, dofusDbId);
    }

    public async Task<
        IReadOnlyDictionary<
            (
                long DofusDbId,
                int Quantity,
                MarketPriceSource Source
            ),
            MarketPriceObservation
        >>
        GetLatestLocalSourceObservationsForServerAsync(
            MarketObjectType objectType,
            string serverName,
            CancellationToken cancellationToken = default)
    {
        var rows = readCache is null ? await ReadLocalAsync(null) : await readCache.ReadAsync(
            new(serverName.ToUpperInvariant(),objectType,dataPriorityProvider.Priority,dataPriorityProvider.CustomDefault,true,false,null),
            ReadLocalAsync,cancellationToken);
        return rows.ToDictionary(observation=>(observation.DofusDbId,observation.Quantity,observation.Source));

        async Task<IReadOnlyList<MarketPriceObservation>> ReadLocalAsync(long[]? ids)
        {
            var observations = await CurrentHistory(objectType,serverName,ids)
                .Where(observation=>observation.Source==MarketPriceSource.Manual || observation.Source==MarketPriceSource.InGameAutomatic)
                .OrderByDescending(observation=>observation.ObservedAtUtc).ToListAsync(cancellationToken);
            var latest=observations.GroupBy(observation=>(observation.DofusDbId,observation.Quantity,observation.Source))
                .Select(group=>group.First()).Where(observation=>!observation.IsCleared);
            return MarketPriceReliability.FilterCurrent(latest,MarketPriceReliability.GetRejectedHistoryIds(observations)).ToArray();
        }
    }

    private IQueryable<MarketPriceObservation> CurrentHistory(MarketObjectType type,string server,long[]? ids) =>
        context.MarketPriceObservations.AsNoTracking().Where(observation=>observation.ObjectType==type &&
            observation.ServerName==server && (ids==null || ids.Contains(observation.DofusDbId)));

    private MarketPriceObservation? ResolveEffectiveObservation(
        IEnumerable<MarketPriceObservation> observations,
        bool excludeUnavailableLots,MarketPriceSource preferred)
    {
        MarketPriceObservation[] ordered =
            observations
                .OrderByDescending(p => p.ObservedAtUtc)
                .ToArray();

        MarketPriceObservation? latestManual =
            ordered.FirstOrDefault(
                p => p.Source == MarketPriceSource.Manual
            );

        MarketPriceObservation? manual =
            latestManual is not null &&
            !latestManual.IsCleared
                ? latestManual
                : null;

        MarketPriceObservation? latestGame =
            ordered.FirstOrDefault(
                p =>
                    p.Source ==
                        MarketPriceSource.InGameAutomatic
            );

        // An explicitly withdrawn lot remains unavailable to purchase planners.
        if (excludeUnavailableLots && latestGame is { IsCleared: true } &&
            (manual is null || manual.ObservedAtUtc <= latestGame.ObservedAtUtc))
            return null;

        MarketPriceObservation? game =
            latestGame is not null &&
            !latestGame.IsCleared
                ? latestGame
                : null;

        if (preferred == MarketPriceSource.InGameAutomatic)
        {
            return game
                ?? manual;
        }

        return manual
            ?? game;
    }

    public async Task<MarketPriceObservation?> GetLatestObservationAsync(
        MarketObjectType objectType,
        long dofusDbId,
        string serverName,
        int quantity,
        CancellationToken cancellationToken = default)
    {
        List<MarketPriceObservation> observations =
            await context.MarketPriceObservations
                .AsNoTracking()
                .Where(p =>
                    p.ObjectType == objectType &&
                    p.DofusDbId == dofusDbId &&
                    p.ServerName == serverName)
                .OrderByDescending(p => p.ObservedAtUtc)
                .ToListAsync(cancellationToken);

        var choices=await DataSourceResolution.ReadAsync(context,dataPriorityProvider,serverName,objectType,token:cancellationToken);
        return ResolveCurrentObservations(observations,choices)
            .FirstOrDefault(quote => quote.Quantity == quantity);
    }

    public Task<IReadOnlyDictionary<(long DofusDbId, int Quantity), MarketPriceObservation>>
        GetRunePricesAsync(string serverName, CancellationToken token = default, bool gameOnly = false) =>
        GetLatestObservationsForServerAsync(MarketObjectType.Rune, serverName, token, excludeUnavailableLots: true,
            source: gameOnly ? MarketPriceSource.InGameAutomatic : null);

    public async Task<IReadOnlyDictionary<(long DofusDbId, int Quantity), MarketPriceObservation>>
        GetLatestObservationsForServerAsync(
            MarketObjectType objectType,
            string serverName,
            CancellationToken cancellationToken = default,
            bool excludeUnavailableLots = false,
            MarketPriceSource? source = null)
    {
        var rows = readCache is null ? await ReadEffectiveAsync(null) : await readCache.ReadAsync(
            new(serverName.ToUpperInvariant(),objectType,dataPriorityProvider.Priority,dataPriorityProvider.CustomDefault,false,excludeUnavailableLots,source),
            ReadEffectiveAsync,cancellationToken);
        if (objectType == MarketObjectType.Rune) return RunePriceBook.For(rows);
        return rows.ToDictionary(quote=>(quote.DofusDbId,quote.Quantity));

        async Task<IReadOnlyList<MarketPriceObservation>> ReadEffectiveAsync(long[]? ids)
        {
            var observations=await CurrentHistory(objectType,serverName,ids).Where(p=>source==null || p.Source==source)
                .OrderByDescending(p=>p.ObservedAtUtc).ToListAsync(cancellationToken);
            var choices=await DataSourceResolution.ReadAsync(context,dataPriorityProvider,serverName,objectType,token:cancellationToken);
            return ResolveCurrentObservations(observations,choices,excludeUnavailableLots).ToArray();
        }
    }

    internal async Task<IReadOnlyDictionary<(long, int), MarketPriceObservation>> ResolveItemAsync(
        MarketObjectType type, string server, IReadOnlyList<MarketPriceObservation> rows, CancellationToken token)
    {
        var choices = await DataSourceResolution.ReadAsync(context, dataPriorityProvider, server, type, token: token);
        return ResolveLoadedObservations(type, rows, choices);
    }

    /// <summary>Resolves already loaded, single-server rows using the same source and reliability rules as normal reads.</summary>
    public IReadOnlyDictionary<(long DofusDbId, int Quantity), MarketPriceObservation> ResolveLoadedObservations(
        MarketObjectType objectType, IReadOnlyList<MarketPriceObservation> observations,
        IReadOnlyDictionary<(long Item, int Quantity), MarketPriceSource> choices, bool excludeUnavailableLots = true) =>
        ResolveCurrentObservations(observations.Where(row => row.ObjectType == objectType).ToArray(), choices, excludeUnavailableLots)
            .ToDictionary(row => (row.DofusDbId, row.Quantity));
    private IEnumerable<MarketPriceObservation> ResolveCurrentObservations(
        IReadOnlyList<MarketPriceObservation> observations,
        IReadOnlyDictionary<(long Item,int Quantity),MarketPriceSource> choices,bool excludeUnavailableLots = false)
    {
        var latest = observations.GroupBy(quote => (quote.DofusDbId, quote.Quantity))
            .Select(group => ResolveEffectiveObservation(group, excludeUnavailableLots,
                DataSourceResolution.Resolve(dataPriorityProvider,choices,group.Key.DofusDbId,group.Key.Quantity)))
            .OfType<MarketPriceObservation>();
        return MarketPriceReliability.FilterCurrent(latest, MarketPriceReliability.GetRejectedHistoryIds(observations));
    }

    public async Task<IReadOnlyList<MarketPriceObservation>>
        GetHistoryAsync(
            MarketObjectType objectType,
            long dofusDbId,
            string serverName,
            DateTime? fromUtc = null,
            DateTime? toUtc = null,
            MarketPriceSource? source = null,
            int? quantity = null,
            CancellationToken cancellationToken = default)
    {
        if (fromUtc.HasValue &&
            toUtc.HasValue &&
            fromUtc.Value > toUtc.Value)
        {
            throw new ArgumentException(
                "fromUtc must be earlier than or equal to toUtc."
            );
        }

        IQueryable<MarketPriceObservation> query =
            context.MarketPriceObservations
                .AsNoTracking()
                .Where(observation =>
                    observation.ObjectType == objectType &&
                    observation.DofusDbId == dofusDbId &&
                    observation.ServerName == serverName);

        if (objectType is MarketObjectType.Resource or MarketObjectType.Rune && source != MarketPriceSource.Manual)
        {
            var rejected = await MarketPriceReliability.GetRejectedHistoryIdsAsync(query, fromUtc, toUtc, cancellationToken);
            query = query.Where(observation => !rejected.Contains(observation.Id));
        }

        query = query.Where(observation => !observation.IsCleared && observation.Price > 0);

        if (fromUtc.HasValue)
        {
            query = query.Where(observation =>
                observation.ObservedAtUtc >=
                    fromUtc.Value);
        }

        if (toUtc.HasValue)
        {
            query = query.Where(observation =>
                observation.ObservedAtUtc <=
                    toUtc.Value);
        }

        if (source.HasValue)
        {
            query = query.Where(observation =>
                observation.Source ==
                    source.Value);
        }

        if (quantity.HasValue)
        {
            if (quantity.Value <= 0)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(quantity),
                    "Quantity must be greater than zero."
                );
            }

            query = query.Where(observation =>
                observation.Quantity ==
                    quantity.Value);
        }

        return await query
            .OrderBy(observation =>
                observation.ObservedAtUtc)
            .ThenBy(observation =>
                observation.Quantity)
            .ThenBy(observation =>
                observation.Source)
            .ToListAsync(cancellationToken);
    }

    public static long ResaleLotPrice(long observedPrice) => observedPrice > 1 ? observedPrice - 1 : 1;

    public static double ResaleLotPrice(double referencePrice) => Math.Max(1, Math.Floor(referencePrice) - 1);

    public MarketValueResult? CalculateValue(
        long dofusDbId,
        double quantity,
        IReadOnlyDictionary<(long DofusDbId, int Quantity), MarketPriceObservation> observations) =>
        MarketPriceCalculator.CalculateValue(dofusDbId, quantity, observations);

    public static MarketPriceObservation? CheapestUnitQuote(IEnumerable<MarketPriceObservation> observations) =>
        observations.Where(lot => lot.Quantity > 0 && lot.Price > 0 && !lot.IsCleared)
            .OrderBy(lot => (decimal)lot.Price / lot.Quantity)
            .ThenByDescending(lot => lot.ObservedAtUtc).FirstOrDefault();

    public MarketPurchaseResult? CalculateMinimumPurchaseCost(
        long dofusDbId,
        int requiredQuantity,
        IReadOnlyDictionary<(long DofusDbId, int Quantity), MarketPriceObservation> observations)
    {
        return MarketPriceCalculator.CalculateMinimumPurchaseCost(dofusDbId, requiredQuantity, observations);
    }
}
