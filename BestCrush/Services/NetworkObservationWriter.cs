using BestCrush.Domain;
using BestCrush.Domain.Models;
using BestCrush.Domain.Services;
using BestCrush.Network.Protocol;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace BestCrush.Services;

/// <summary>
/// Persists semantic network observations and updates application state.
/// Existing scope, cache, notification and ordering semantics are preserved.
/// </summary>
internal sealed partial class NetworkObservationWriter(
    IServiceScopeFactory serviceScopeFactory,
    CurrentServerState currentServerState,
    LastNetworkEquipmentState lastNetworkEquipmentState,
    IBestCrushSettingsProvider settings,
    MarketDataChangeNotifier marketDataChangeNotifier,
    NetworkDebugWriter debugWriter,
    Func<
        IReadOnlyList<NetworkCrushResultLine>,
        DateTime,
        string,
        CancellationToken,
        Task> applyNetworkCrushAsync,
    ILogger<DofusNetworkCaptureService> logger,
    WindowScopedNetworkEquipmentState? windowEquipmentState = null)
{
    private readonly Dictionary<
        long,
        MarketObjectType?> _marketObjectTypes = [];

    internal async Task PersistMarketAsync(
        MarketObservation market,
        DateTime observedAtUtc,
        NetworkCaptureLease lease,
        CancellationToken cancellationToken,
        bool allowEquipmentPriceRefresh = true,
        bool requireEquipment = false,
        bool requireStackable = false,
        DofusClientWindowKey? verifiedWindow = null,
        long captureEpoch = -1)
    {
        string serverName = lease.ServerName;

        if (!currentServerState.IsCaptureLeaseActive(lease) ||
            market.ItemId == 0)
        {
            return;
        }

        using IServiceScope scope =
            serviceScopeFactory.CreateScope();

        BestCrushDbContext context =
            scope.ServiceProvider
                .GetRequiredService<BestCrushDbContext>();

        MarketObjectType? objectType =
            await ResolveMarketObjectTypeAsync(
                checked((long)market.ItemId),
                context,
                cancellationToken);

        long itemId = checked((long)market.ItemId);
        if (objectType is null)
            objectType = await ResolveBreedingResourceAsync(itemId, context, lease, cancellationToken) ??
                await ResolveEmptySoulStoneAsync(itemId, context, lease, cancellationToken);
        if (!currentServerState.IsCaptureLeaseActive(lease))
            return;

        // jzs object-type guards: equipment uses x1-only observations,
        // while rune/resource observations may carry four price lots.
        // The independent database classification is authoritative.
        bool mountMarket = requireEquipment && objectType == MarketObjectType.Resource &&
            await IsBreedingMountMarketAsync(itemId, cancellationToken);
        if ((requireEquipment &&
             objectType != MarketObjectType.Equipment && !mountMarket) ||
            (requireStackable &&
             objectType != MarketObjectType.Rune &&
             objectType != MarketObjectType.Resource))
        {
            return;
        }

        if (objectType ==
            MarketObjectType.Equipment)
        {
            lastNetworkEquipmentState.Set(
                checked((long)market.ItemId),
                serverName,
                observedAtUtc);
            RememberWindowEquipment(
                checked((long)market.ItemId), observedAtUtc, lease,
                captureEpoch, verifiedWindow);

            if (!allowEquipmentPriceRefresh)
            {
                return;
            }
        }

        // Even an empty jzn is useful for focus: it identifies
        // the equipment currently consulted in the market.
        // Price persistence obviously requires an actual ladder.
        if (market.Offers.Count == 0 ||
            objectType is null ||
            !IsMarketCaptureEnabled(
                objectType.Value))
        {
            return;
        }

        // Keep only verified, complete x1 equipment offer snapshots. This
        // bounded preview is independent from the persisted minimum prices.
        if (requireEquipment && objectType == MarketObjectType.Equipment &&
            verifiedWindow is not null && currentServerState.IsCaptureLeaseActive(lease))
            scope.ServiceProvider.GetService<EquipmentMarketOfferBook>()?
                .Observe(serverName, itemId, market.Offers, observedAtUtc);

        MarketPriceService marketPriceService =
            scope.ServiceProvider
                .GetRequiredService<MarketPriceService>();

        int[] quantities = [1, 10, 100, 1000];
        if (requireStackable)
        {
            // A complete ladder includes an explicit slot for each size.
            var lotPrices = new Dictionary<int, long?>();
            for (int index = 0; index < quantities.Length; index++)
            {
                ulong minimum = market.Offers
                    .Select(offer => offer.Ladder[index])
                    .Where(price => price > 0)
                    .DefaultIfEmpty(0UL)
                    .Min();
                lotPrices.Add(quantities[index], minimum == 0 ? null : checked((long)minimum));
            }

            var snapshot = await marketPriceService.RecordAutomaticLotSnapshotWithStatusAsync(
                objectType.Value, checked((long)market.ItemId), serverName, lotPrices, cancellationToken);
            if (currentServerState.IsCaptureLeaseActive(lease))
            {
                // Duplicate captures inside the existing confirmation interval changed no stored date or price.
                // A persisted confirmation (even at the same price) still refreshes all freshness indicators.
                if (snapshot.Persisted) marketDataChangeNotifier.ScannedLots(context);
                if (snapshot.Persisted && snapshot.Lots.Count>0)
                    marketDataChangeNotifier.Notify(objectType.Value, checked((long)market.ItemId), serverName,
                        snapshot.Lots.Count==1?snapshot.Lots[0]:0);
            }
            return;
        }

        int maximumLadderLength =
            market.Offers.Max(
                offer => offer.Ladder.Count);

        for (
            int index = 0;
            index < Math.Min(
                quantities.Length,
                maximumLadderLength);
            index++)
        {
            if (!currentServerState.IsCaptureLeaseActive(lease))
                return;

            ulong[] candidates =
                market.Offers
                    .Where(
                        offer =>
                            offer.Ladder.Count > index &&
                            offer.Ladder[index] > 0)
                    .Select(
                        offer =>
                            offer.Ladder[index])
                    .ToArray();

            if (candidates.Length == 0)
                continue;

            ulong rawPrice = candidates.Min();

            if (rawPrice > long.MaxValue)
                continue;

            int quantity = quantities[index];

            var price = await marketPriceService
                .AddObservationAsync(
                    objectType.Value,
                    checked((long)market.ItemId),
                    serverName,
                    checked((long)rawPrice),
                    quantity,
                    MarketPriceSource.InGameAutomatic,
                    cancellationToken);

            if (!currentServerState.IsCaptureLeaseActive(lease))
                return;

            if (context.Entry(price).State != EntityState.Detached)
                marketDataChangeNotifier.ScannedPrice(price);
            marketDataChangeNotifier.Notify(
                objectType.Value,
                checked((long)market.ItemId),
                serverName,
                quantity);
        }
    }

    internal async Task PersistCrushAsync(
        CrushObservation crush,
        IReadOnlyDictionary<
            ulong,
            ItemDetailObservation> itemDetails,
        DateTime observedAtUtc,
        NetworkCaptureLease lease,
        CancellationToken cancellationToken,
        DofusClientWindowKey? verifiedWindow = null,
        long captureEpoch = -1,
        ulong? focusEffect = null)
    {
        string serverName = lease.ServerName;

        if (!currentServerState.IsCaptureLeaseActive(lease))
            return;

        CoefficientService? coefficientService =
            null;

        IServiceScope? scope =
            null;

        if (settings.CoefficientCaptureEnabled)
        {
            scope =
                serviceScopeFactory.CreateScope();

            coefficientService =
                scope.ServiceProvider
                    .GetRequiredService<CoefficientService>();
        }

        List<NetworkCrushResultLine>
            networkResultLines = [];

        try
        {
            Dictionary<ulong, long> recoveredIds = [];
            var unknown = crush.Lines.Where(line => !itemDetails.ContainsKey(line.ItemUid))
                .Select(line => line.ItemUid).ToArray();
            if (verifiedWindow is not null && unknown.Length > 0)
            {
                using var recoveryScope = serviceScopeFactory.CreateScope();
                try
                {
                    recoveredIds = recoveryScope.ServiceProvider.GetService<ForgemagingSessionStore>()?
                        .FindObservedItemIds(serverName, unknown) ?? [];
                }
                catch (InvalidDataException error) { logger.LogWarning(error, "Could not recover a crushed equipment from FM history"); }
            }
            var candidateIds=itemDetails.Values.Where(i=>i.ItemId is > 0 and <= long.MaxValue)
                .Select(i=>(long)i.ItemId).Concat(recoveredIds.Values).Distinct().ToArray();
            scope ??= serviceScopeFactory.CreateScope();
            var knownRuneIds=(await scope.ServiceProvider.GetRequiredService<BestCrushDbContext>().Runes.AsNoTracking()
                .Where(r=>candidateIds.Contains(r.DofusDbId)).Select(r=>r.DofusDbId).ToArrayAsync(cancellationToken)).ToHashSet();
            // Freeze the whole batch before saving any coefficient or refreshing the overlay.
            var workspace = scope.ServiceProvider.GetService<OverlayWorkspaceService>();
            var prior = await (coefficientService ?? scope.ServiceProvider.GetRequiredService<CoefficientService>())
                .GetLatestObservationsForServerAsync(serverName, cancellationToken, candidateIds);
            var quotes = itemDetails.Values.Where(i => i.ItemId is > 0 and <= long.MaxValue)
                .ToDictionary(i => i.ItemUid, i => workspace?.QuoteBeforeCrush(lease, verifiedWindow, i));
            int captureOrder = 0;
            foreach (CrushLineObservation line in crush.Lines)
            {
                captureOrder++;
                if (!currentServerState.IsCaptureLeaseActive(lease))
                    return;

                itemDetails.TryGetValue(line.ItemUid, out ItemDetailObservation? item);
                if (item is null && recoveredIds.TryGetValue(line.ItemUid, out long recovered))
                    item = new(line.ItemUid, (ulong)recovered, 1, []) { StatsComplete = false };
                if (item is null || item.ItemId is 0 or > long.MaxValue)
                {
                    logger.LogDebug(
                        "Concassage UID {Uid} reçu sans ItemId connu.",
                        line.ItemUid);
                    continue;
                }

                if(knownRuneIds.Contains((long)item.ItemId))
                {
                    logger.LogDebug("Crushing association points to a yielded rune {RuneId}; no equipment coefficient recorded.",item.ItemId);
                    continue;
                }
                await RememberLastEquipmentAsync(
                    item.ItemId,
                    observedAtUtc,
                    lease,
                    cancellationToken,
                    verifiedWindow,
                    captureEpoch);

                NetworkCrushRuneResult[] runes =
                    line.Runes
                        .Where(rune =>
                            rune.RuneItemId > 0 &&
                            rune.Quantity > 0)
                        .Select(rune =>
                            new NetworkCrushRuneResult(
                                checked((long)rune.RuneItemId),
                                checked((int)rune.Quantity)))
                        .ToArray();

                networkResultLines.Add(
                    new NetworkCrushResultLine(
                        checked((long)item.ItemId),
                        line.CoefficientPercent,
                        runes)
                    {
                        ObservedItem = item, FocusEffect = focusEffect, Initial = quotes.GetValueOrDefault(line.ItemUid),
                        PriorCoefficient = CrushingCoefficient.Resolve(prior.GetValueOrDefault((long)item.ItemId), (long)item.ItemId, serverName)
                    });

                if (coefficientService is null ||
                    line.CoefficientPercent <= 0)
                {
                    continue;
                }

                if (!currentServerState.IsCaptureLeaseActive(lease))
                    return;

                var coefficient = await coefficientService
                    .AddObservationAsync(
                        checked((long)item.ItemId),
                        serverName,
                        line.CoefficientPercent,
                        CoefficientSource.InGameAutomatic,
                        cancellationToken, observedAtUtc: observedAtUtc, captureOrder: captureOrder);

                if (!currentServerState.IsCaptureLeaseActive(lease))
                    return;

                marketDataChangeNotifier.ScannedCoefficient(coefficient);
                marketDataChangeNotifier.Notify(
                    MarketObjectType.Equipment,
                    checked((long)item.ItemId),
                    serverName);
            }
        }
        finally
        {
            scope?.Dispose();
        }

        if (networkResultLines.Count > 0 &&
            currentServerState.IsCaptureLeaseActive(lease))
        {
            using var overlayScope = serviceScopeFactory.CreateScope();
            overlayScope.ServiceProvider.GetService<OverlayWorkspaceService>()?
                .ObserveCrushedEquipment(networkResultLines, lease, verifiedWindow);
            await applyNetworkCrushAsync(
                networkResultLines,
                observedAtUtc,
                serverName,
                cancellationToken);
        }
    }

    internal async Task RememberLastEquipmentAsync(
        ulong itemId,
        DateTime observedAtUtc,
        NetworkCaptureLease lease,
        CancellationToken cancellationToken,
        DofusClientWindowKey? verifiedWindow = null,
        long captureEpoch = -1)
    {
        if (itemId == 0 ||
            !currentServerState.IsCaptureLeaseActive(lease))
            return;

        string serverName = lease.ServerName;

        long dofusDbId =
            checked((long)itemId);

        MarketObjectType? objectType;

        if (_marketObjectTypes.TryGetValue(
            dofusDbId,
            out MarketObjectType? cachedType))
        {
            objectType = cachedType;
        }
        else
        {
            using IServiceScope scope =
                serviceScopeFactory.CreateScope();

            BestCrushDbContext context =
                scope.ServiceProvider
                    .GetRequiredService<BestCrushDbContext>();

            objectType =
                await ResolveMarketObjectTypeAsync(
                    dofusDbId,
                    context,
                    cancellationToken);
        }

        if (objectType !=
                MarketObjectType.Equipment ||
            !currentServerState.IsCaptureLeaseActive(lease))
        {
            return;
        }

        lastNetworkEquipmentState.Set(
            dofusDbId,
            serverName,
            observedAtUtc);
        RememberWindowEquipment(
            dofusDbId, observedAtUtc, lease,
            captureEpoch, verifiedWindow);

        await debugWriter.WriteEventDebugAsync(
            observedAtUtc,
            $"[LAST-EQUIPMENT] ItemId={dofusDbId}",
            cancellationToken);
    }


    // Shadow state only: retaining the legacy global focus is intentional
    // until wheel targeting can demand an independently verified client.
    // Never record rune/resource IDs, unverified windows or an inactive lease.
    private void RememberWindowEquipment(
        long equipmentId, DateTime observedAtUtc,
        NetworkCaptureLease lease, long captureEpoch,
        DofusClientWindowKey? verifiedWindow)
    {
        if (windowEquipmentState is null ||
            verifiedWindow is not { } window ||
            captureEpoch < 0 ||
            !currentServerState.IsCaptureLeaseActive(lease))
            return;

        windowEquipmentState.Remember(
            window, lease, captureEpoch, equipmentId, observedAtUtc);
    }

    internal async Task PersistGlobalHistoryAsync(GlobalMarketHistory history, DateTime observedAtUtc,
        NetworkCaptureLease lease, CancellationToken cancellationToken)
    {
        if (!currentServerState.IsCaptureLeaseActive(lease)) return;
        using var scope = serviceScopeFactory.CreateScope();
        var repository = scope.ServiceProvider.GetService<GlobalSalesRepository>();
        if (repository is null) return;
        var context = scope.ServiceProvider.GetRequiredService<BestCrushDbContext>();
        var objectType = await ResolveMarketObjectTypeAsync(history.ItemId, context, cancellationToken);
        if (objectType is null)
        {
            objectType = await ResolveBreedingResourceAsync(history.ItemId, context, lease, cancellationToken);
        }
        if (objectType is null)
        {
            if (await PersistBossSoulHistoryAsync(history, observedAtUtc, lease, cancellationToken)) return;
            objectType = await ResolveEmptySoulStoneAsync(history.ItemId, context, lease, cancellationToken);
        }
        if (objectType is null || !IsMarketCaptureEnabled(objectType.Value) ||
            !currentServerState.IsCaptureLeaseActive(lease)) return;
        var market = new SalesMarketKey(lease.ServerName, objectType.Value, history.ItemId);
        var captured = new DateTimeOffset(observedAtUtc);
        var snapshot = new GlobalSalesHistory(market, captured,
            history.Last24Hours.Select(x => new GlobalSalePoint(x.UnitPrice, x.UnitsSold, x.RecordedAtUtc)).ToArray(),
            history.Last30Days.Select(x => new GlobalSalePoint(x.UnitPrice, x.UnitsSold, x.RecordedAtUtc)).ToArray());
        if (repository.SaveHistory(snapshot))
        {
            marketDataChangeNotifier.Notify(objectType.Value, history.ItemId, lease.ServerName);
            await debugWriter.WriteEventDebugAsync(observedAtUtc,
                $"[GLOBAL-SALES] ItemId={history.ItemId} units24h={snapshot.Period(1).UnitsSold} units7d={snapshot.Period(7).UnitsSold} units30d={snapshot.Period(30).UnitsSold}", cancellationToken);
        }
    }

    private bool IsMarketCaptureEnabled(
        MarketObjectType objectType)
    {
        return objectType switch
        {
            MarketObjectType.Equipment =>
                settings.EquipmentCaptureEnabled,

            MarketObjectType.Rune =>
                settings.RuneCaptureEnabled,

            MarketObjectType.Resource =>
                settings.ResourceCaptureEnabled,

            _ => false
        };
    }

    private async Task<MarketObjectType?>
        ResolveMarketObjectTypeAsync(
            long dofusDbId,
            BestCrushDbContext context,
            CancellationToken cancellationToken)
    {
        if (_marketObjectTypes.TryGetValue(
            dofusDbId,
            out MarketObjectType? cached) && cached is not null)
        {
            return cached;
        }

        MarketObjectType? result;

        if (await context.Equipments
                .AsNoTracking()
                .AnyAsync(
                    item =>
                        item.DofusDbId ==
                        dofusDbId,
                    cancellationToken))
        {
            result =
                MarketObjectType.Equipment;
        }
        else if (
            await context.Runes
                .AsNoTracking()
                .AnyAsync(
                    item =>
                        item.DofusDbId ==
                        dofusDbId,
                    cancellationToken))
        {
            result =
                MarketObjectType.Rune;
        }
        else if (
            await context.Resources
                .AsNoTracking()
                .AnyAsync(
                    item =>
                        item.DofusDbId ==
                        dofusDbId,
                    cancellationToken))
        {
            result =
                MarketObjectType.Resource;
        }
        else
        {
            result = null;
        }

        _marketObjectTypes[dofusDbId] = result;
        return result;
    }


}
