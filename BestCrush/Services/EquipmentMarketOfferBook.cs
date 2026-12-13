using BestCrush.Network.Protocol;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;

namespace BestCrush.Services;

/// <summary>
/// Recent, explicitly observed equipment offers only. An offer is one visible
/// exemplar, not evidence of deeper stock or of a future transaction.
/// </summary>
public sealed record EquipmentMarketOfferSnapshot(DateTime ObservedAtUtc, IReadOnlyList<double> Prices);

public sealed class EquipmentMarketOfferBook(GlobalSalesRepository? repository = null,
    ILogger<EquipmentMarketOfferBook>? logger = null)
{
    private const int MaximumItems = 256;
    private const int MaximumOffers = 512;
    private const int MaximumInputOffers = 4096;
    private readonly object _sync = new();
    private readonly Dictionary<(string Server, long Item), EquipmentMarketOfferSnapshot> _snapshots = [];

    public void Observe(string server, long itemId, IReadOnlyList<MarketOffer> offers, DateTime observedUtc)
    {
        if (string.IsNullOrWhiteSpace(server) || itemId <= 0 || observedUtc.Kind != DateTimeKind.Utc ||
            offers.Count is 0 or > MaximumInputOffers)
            return;

        var distinct = new Dictionary<ulong, ulong>();
        foreach (var offer in offers)
        {
            // Equipment snapshots contain x1 only. Mixed or incomplete ladders
            // cannot be interpreted as a known succession of equipment offers.
            if (offer.ItemId != (ulong)itemId || offer.OfferId == 0 ||
                offer.Ladder is not [> 0 and <= long.MaxValue])
                return;
            ulong price = offer.Ladder[0];
            if (distinct.TryGetValue(offer.OfferId, out var previous) && previous != price)
                return;
            distinct[offer.OfferId] = price;
        }

        double[] prices = distinct.Values.Order().Take(MaximumOffers).Select(price => (double)price).ToArray();
        var key = (server.Trim().ToUpperInvariant(), itemId);
        lock (_sync)
        {
            if (_snapshots.TryGetValue(key, out var previous) && previous.ObservedAtUtc > observedUtc)
                return;
            var snapshot = new EquipmentMarketOfferSnapshot(observedUtc, prices);
            try
            {
                if (repository is not null && !repository.SaveEquipmentOfferSnapshot(key.Item1, itemId, snapshot) &&
                    repository.ReadEquipmentOfferSnapshot(key.Item1, itemId, DateTime.SpecifyKind(DateTime.MaxValue, DateTimeKind.Utc)) is { } stored)
                    snapshot = stored;
            }
            catch (Exception error) when (error is SqliteException or IOException or UnauthorizedAccessException)
            { logger?.LogWarning(error, "Could not retain the last equipment market offer snapshot."); }
            Cache(key, snapshot);
        }
    }

    public double[] PricesFor(string server, long itemId, DateTime utcNow) =>
        SnapshotFor(server, itemId, utcNow)?.Prices.ToArray() ?? [];

    public EquipmentMarketOfferSnapshot? SnapshotFor(string server, long itemId, DateTime utcNow)
    {
        if (string.IsNullOrWhiteSpace(server) || itemId <= 0 || utcNow.Kind != DateTimeKind.Utc)
            return null;
        lock (_sync)
        {
            var key = (server.Trim().ToUpperInvariant(), itemId);
            if (!_snapshots.TryGetValue(key, out var snapshot))
            {
                try { snapshot = repository?.ReadEquipmentOfferSnapshot(key.Item1, itemId, utcNow); }
                catch (Exception error) when (error is SqliteException or IOException or UnauthorizedAccessException)
                { logger?.LogWarning(error, "Could not read the last equipment market offer snapshot."); }
                if (snapshot is not null) Cache(key, snapshot);
            }
            return snapshot is not null && utcNow >= snapshot.ObservedAtUtc
                ? snapshot with { Prices = snapshot.Prices.ToArray() } : null;
        }
    }

    private void Cache((string Server, long Item) key, EquipmentMarketOfferSnapshot snapshot)
    {
        _snapshots.Remove(key);
        while (_snapshots.Count >= MaximumItems ||
               _snapshots.Values.Sum(row => row.Prices.Count) + snapshot.Prices.Count > MaximumOffers)
        {
            var oldest = _snapshots.MinBy(pair => pair.Value.ObservedAtUtc);
            _snapshots.Remove(oldest.Key);
        }
        _snapshots[key] = snapshot;
    }
}
