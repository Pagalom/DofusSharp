using BestCrush.Network.Protocol;

namespace BestCrush.Services;

internal sealed record ConfirmedLot(long ItemId, int Quantity, long Price, DateTime AtUtc);

// One instance per ordered TCP flow. The anonymous reply alone cannot identify an item.
internal sealed class ResourcePurchaseTracker
{
    private readonly Dictionary<ulong, (ulong Item, ulong Count)> _inventory = [];
    private readonly Dictionary<ulong, (MarketOffer Offer, DateTime At)> _offers = [];
    private (NetworkCaptureLease Lease, DofusClientWindowKey Window)? _context;
    private DateTime _awaitingUntil, _blockedUntil;
    private ConfirmedLot? _pending;
    private bool _confirmed, _received;

    private void Reset()
    {
        _inventory.Clear();
        _offers.Clear();
        _pending = null;
        _awaitingUntil = _blockedUntil = default;
    }

    internal bool AcceptContext(DofusWireMessage message, NetworkCaptureLease lease)
    {
        if (message.CandidateWindow is not { } window ||
            (lease.Window is {} owner && owner != window))
        {
            Reset();
            _context = null;
            return false;
        }
        if (_context != (lease, window))
        {
            Reset();
            _context = (lease, window);
        }
        if (_pending is {} p && (message.ObservedAtUtc < p.AtUtc ||
            message.ObservedAtUtc - p.AtUtc > TimeSpan.FromSeconds(5))) _pending = null;
        return true;
    }

    internal void ForgetOffers() => _offers.Clear();

    internal void Offers(MarketObservation market, DateTime at)
    {
        _offers.Clear();
        if (market.Offers.Count is 0 or > 4096) return;
        foreach (var row in market.Offers)
        {
            if (row.ItemId != market.ItemId || row.OfferId == 0 || row.Ladder.Count != 4 ||
                !_offers.TryAdd(row.OfferId, (row,at)))
            {
                _offers.Clear();
                return;
            }
        }
    }

    internal void Refresh(MarketOffer row, DateTime at)
    {
        if (row.Ladder.Count != 4 || row.OfferId==0) return;
        if (_offers.Count>=4096 || _offers.Count>0 && _offers.Values.First().Offer.ItemId!=row.ItemId)
            _offers.Clear();
        _offers[row.OfferId]=(row,at);
    }

    internal void Request(PurchaseRequestObservation? request, DateTime at)
    {
        // Even a request with an unknown price can receive a success reply.
        bool ambiguous = at < _awaitingUntil || at < _blockedUntil;
        _awaitingUntil = at.AddSeconds(5);
        _pending = null;
        if (ambiguous) { _blockedUntil = _awaitingUntil; return; }
        if (request is not { Price: > 0 and <= long.MaxValue } ||
            !_offers.TryGetValue(request.OfferId, out var entry) ||
            at < entry.At || at - entry.At > TimeSpan.FromMinutes(5)) return;
        var offer = entry.Offer;
        int slot = request.Quantity switch { 1 => 0, 10 => 1, 100 => 2, 1000 => 3, _ => -1 };
        if (slot < 0 || offer.Ladder[slot] != request.Price || offer.ItemId is 0 or > long.MaxValue) return;
        _pending = new((long)offer.ItemId, (int)request.Quantity, (long)request.Price, at);
        _confirmed = _received = false;
    }

    internal ConfirmedLot? Reply(bool? success)
    {
        _awaitingUntil = default;
        if (success != true || _confirmed) _pending = null;
        _confirmed = true;
        return Complete();
    }

    internal void Snapshot(IEnumerable<LiveStockItem> items)
    {
        _pending = null;
        _inventory.Clear();
        foreach (var item in items.Take(16384)) _inventory[item.Uid] = (item.ItemId, item.Quantity);
    }

    internal ConfirmedLot? Inventory(LiveStockMutation? change)
    {
        if (change is null) { _inventory.Clear(); _pending = null; return null; }
        if (change.Operation == LiveStockOperation.Upsert)
        {
            foreach (var item in change.Items) Update(item.Uid, item.ItemId, item.Quantity);
        }
        else if (_inventory.TryGetValue(change.Uid, out var previous))
            Update(change.Uid, previous.Item, change.Operation == LiveStockOperation.Remove ? 0 : change.Quantity);
        return Complete();
    }

    private void Update(ulong uid, ulong item, ulong count)
    {
        if (_inventory.Count >= 16384 && !_inventory.ContainsKey(uid)) { Reset(); return; }
        var previous = _inventory.GetValueOrDefault(uid);
        if (count == 0) _inventory.Remove(uid);
        else _inventory[uid] = (item, count);
        if (_pending is not {} p || item != (ulong)p.ItemId || count <= previous.Count) return;
        if (_received || (previous.Item != 0 && previous.Item != item) || count - previous.Count != (ulong)p.Quantity)
            _pending = null;
        else _received = true;
    }

    private ConfirmedLot? Complete()
    {
        if (!_confirmed || !_received) return null;
        var result = _pending;
        _pending = null;
        return result;
    }
}
