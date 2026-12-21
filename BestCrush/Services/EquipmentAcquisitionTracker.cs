using BestCrush.Network.Protocol;

namespace BestCrush.Services;

internal sealed record ObservedEquipmentAcquisition(long ItemId, ulong Uid, EquipmentAcquisition Acquisition);

/// <summary>Associates confirmed acquisitions within one verified game connection.</summary>
internal sealed class EquipmentAcquisitionTracker
{
    private static readonly TimeSpan PurchaseWindow = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan OfferWindow = TimeSpan.FromMinutes(5);
    private readonly Dictionary<ulong, MarketOffer> _offers = [];
    private (DateTime At, NetworkCaptureLease Lease, DofusClientWindowKey Window)? _offerContext;
    private DateTime _lastOfferAt;
    private Purchase? _pending;
    private readonly Queue<DateTime> _unansweredRequests = new();
    private NetworkCaptureLease? _requestLease;
    private DateTime _lastRequestAt;
    private bool _requestOverflow;

    private sealed class Purchase(PurchaseRequestObservation request, DateTime at, NetworkCaptureLease lease)
    {
        public PurchaseRequestObservation Request { get; } = request;
        public DateTime At { get; } = at;
        public NetworkCaptureLease Lease { get; } = lease;
        public ulong? ItemId { get; set; }
        public bool Confirmed { get; set; }
        public bool AnonymousConfirmationEligible { get; set; }
        public HashSet<(ulong ItemId, ulong Uid)> Added { get; } = [];
    }

    private bool BeginRequest(DateTime at, NetworkCaptureLease lease)
    {
        if (_requestLease != lease || at - _lastRequestAt > PurchaseWindow)
        {
            _unansweredRequests.Clear();
            _requestOverflow = false;
        }
        while (_unansweredRequests.Count > 0 && at - _unansweredRequests.Peek() > PurchaseWindow)
            _unansweredRequests.Dequeue();
        bool overlapping = _requestOverflow || _unansweredRequests.Count > 0;
        if (_unansweredRequests.Count < 64) _unansweredRequests.Enqueue(at);
        else _requestOverflow = true;
        _requestLease = lease;
        _lastRequestAt = at;
        return overlapping;
    }

    private void ConsumeRequestResult(NetworkCaptureLease lease)
    {
        if (_requestLease == lease && _unansweredRequests.Count > 0)
            _unansweredRequests.Dequeue();
    }

    internal void RememberOffers(MarketObservation market, DofusWireMessage message, NetworkCaptureLease lease)
    {
        if (message.Direction != "S→C" || message.CandidateWindow is not { } window) return;
        ForgetOffers();
        // Never reconstruct a minimum from a truncated or contradictory list.
        if (market.Offers.Count is 0 or > 4096) return;
        foreach (var offer in market.Offers)
        {
            if (offer.ItemId != market.ItemId || offer.OfferId == 0 || offer.Ladder is not [> 0 and <= long.MaxValue] ||
                (_offers.TryGetValue(offer.OfferId, out var previous) && previous.Ladder[0] != offer.Ladder[0]))
            {
                ForgetOffers();
                return;
            }
            _offers[offer.OfferId] = offer;
        }
        _lastOfferAt = message.ObservedAtUtc;
        _offerContext = (_lastOfferAt, lease, window);
    }

    internal void ForgetOffers()
    {
        _offers.Clear();
        _offerContext = null;
    }

    private bool HasCurrentOffers(DofusWireMessage message, NetworkCaptureLease lease) =>
        _offerContext is { } context && context.Lease == lease && context.Window == message.CandidateWindow &&
        message.ObservedAtUtc >= _lastOfferAt && message.ObservedAtUtc - context.At <= OfferWindow;

    internal MarketObservation? RefreshOffer(DofusWireMessage message, byte[] body, NetworkCaptureLease lease)
    {
        if (message.Direction != "S→C" || !HasCurrentOffers(message, lease) ||
            CurrentPurchaseDecoder.DecodeEquipmentOffer(body) is not { } row ||
            !_offers.TryGetValue(row.OfferId, out var previous) || previous.ItemId != row.ItemId)
            return null;

        // A jet can still be on sale at a new price. Keep equal-priced jets
        // separate, and never change the price already captured in _pending.
        _lastOfferAt = message.ObservedAtUtc;
        if (previous.Ladder[0] == row.Ladder[0]) return null;
        _offers[row.OfferId] = row;
        return new(row.ItemId, _offers.Values.ToArray());
    }

    internal ObservedEquipmentAcquisition? Observe(ProtocolMap map, DofusWireMessage message, byte[] body, NetworkCaptureLease lease)
    {
        if (message.CandidateWindow is null) return null;
        var at = message.ObservedAtUtc;
        if (message.Direction == "C→S" && (message.Key == map.PurchaseRequest || message.Key == map.CurrentPurchaseRequest))
        {
            // A result without a proven UID cannot distinguish two overlapping
            // requests. Only an unambiguous single outstanding request qualifies.
            // Include stack and malformed requests too. Their later boolean
            // response cannot be distinguished from a tracked single purchase.
            bool overlapping = BeginRequest(at, lease);
            _pending = null;
            var decoded = message.Key == map.CurrentPurchaseRequest
                ? CurrentPurchaseDecoder.DecodeRequest(body) : SemanticDecoders.TryDecodePurchaseRequest(body);
            if (decoded is { Quantity: 1, Price: > 0 and <= long.MaxValue } request)
            {
                _pending = new(request, at, lease);
                if (HasCurrentOffers(message, lease) &&
                    _offers.TryGetValue(request.OfferId, out var known) && known.Ladder[0] == request.Price)
                {
                    _pending.ItemId = known.ItemId;
                    _pending.AnonymousConfirmationEligible = !overlapping;
                }
            }
            return null;
        }

        if (message.Direction != "S→C") return null;
        if (message.Key == CurrentCraftDecoder.CanonicalKey && CurrentCraftDecoder.Decode(body) is { } crafted)
            return new(crafted.ItemId, crafted.ItemUid, new(EquipmentAcquisitionKind.Craft, null, at));
        if (message.Key == map.CraftOutput &&
            SemanticDecoders.TryDecodeCraftOutput(body) is { Quantity: 1, ItemId: > 0 and <= long.MaxValue, ItemUid: > 0 } output)
            return new((long)output.ItemId, output.ItemUid, new(EquipmentAcquisitionKind.Craft, null, at));

        bool? anonymousResult = null;
        if (message.Key == CurrentPurchaseDecoder.ConfirmationKey)
        {
            anonymousResult = CurrentPurchaseDecoder.DecodeConfirmation(body);
            // A valid success/failure closes one outstanding request even when
            // it was a stack purchase that does not create acquisition state.
            if (anonymousResult.HasValue) ConsumeRequestResult(lease);
        }

        if (_pending is not { } purchase) return null;
        if (lease != purchase.Lease || at < purchase.At || at - purchase.At > PurchaseWindow)
        {
            _pending = null;
            return null;
        }

        var decodedOffer = message.Key switch
        {
            var key when key == map.CurrentPurchaseOffer => CurrentPurchaseDecoder.DecodeOffer(body),
            var key when key == map.PurchaseOffer => SemanticDecoders.TryDecodePurchaseOffer(body),
            _ => null
        };
        var decodedReceipt = message.Key switch
        {
            var key when key == map.CurrentPurchaseReceipt => CurrentPurchaseDecoder.DecodeReceipt(body),
            var key when key == map.PurchaseReceipt => SemanticDecoders.TryDecodePurchaseReceipt(body),
            _ => null
        };

        if (message.Key == CurrentPurchaseDecoder.ConfirmationKey)
        {
            if (anonymousResult != true ||
                !purchase.AnonymousConfirmationEligible)
            {
                _pending = null;
                return null;
            }
            purchase.Confirmed = true;
        }
        else if (decodedOffer is { } offer && offer.OfferId == purchase.Request.OfferId)
        {
            if (purchase.ItemId is { } expected && expected != offer.ItemId)
            {
                _pending = null;
                return null;
            }
            purchase.ItemId = offer.ItemId;
        }
        else if (decodedReceipt is { Quantity: 1 } receipt && receipt.OfferId == purchase.Request.OfferId)
        {
            if (!purchase.Confirmed) ConsumeRequestResult(lease);
            purchase.Confirmed = true;
        }
        else if (message.Key == "iqx" && LiveStockProtocol.Decode("iqx", message.Body) is { } stock)
        {
            foreach (var item in stock.Items.Where(item => item.Quantity == 1))
                purchase.Added.Add((item.ItemId, item.Uid));
        }
        else if (message.Key == map.InventoryAdd && SemanticDecoders.TryDecodeInventoryAdd(body) is { Quantity: 1 } item)
            purchase.Added.Add((item.ItemId, item.ItemUid));

        if (purchase.Added.Count > 64)
        {
            _pending = null;
            return null;
        }
        if (!purchase.Confirmed || purchase.ItemId is not (> 0 and <= long.MaxValue)) return null;
        var candidates = purchase.Added.Where(item => item.ItemId == purchase.ItemId && item.Uid > 0).Take(2).ToArray();
        if (candidates.Length == 0) return null;
        _pending = null;
        return candidates.Length == 1 ? new((long)candidates[0].ItemId, candidates[0].Uid,
            new(EquipmentAcquisitionKind.Purchase, (long)purchase.Request.Price, at)) : null;
    }
}
