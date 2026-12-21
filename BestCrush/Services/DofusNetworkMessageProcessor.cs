using BestCrush.Network.Protocol;

namespace BestCrush.Services;

/// <summary>
/// Ordered semantic routing for decoded Dofus network messages.
/// Capture/framing remain in DofusNetworkCaptureService.
/// </summary>
internal sealed class DofusNetworkMessageProcessor(
    NetworkObservationWriter observationWriter,
    NetworkDebugWriter debugWriter,
    CurrentServerState currentServerState)
{
    // Single ordered worker; state is scoped to one opaque, bidirectional
    // TCP connection ID. Never use a selected window or character name as
    // evidence that two messages belong to the same connection.
    private const int MaximumCorrelationFlows = 64;
    // Association lifetime is the capture lease, not the business-cache LRU.
    private const int MaximumVerifiedWindowTokens = 8192;
    private static readonly TimeSpan CorrelationIdleTimeout = TimeSpan.FromHours(1);

    private sealed class FlowCorrelation
    {
        internal readonly RecentItemDetailsCache ItemDetails = new();
        internal readonly EquipmentAcquisitionTracker Acquisitions = new();
        internal readonly ResourcePurchaseTracker Resources = new();
        internal PurchaseRequestObservation? PendingPurchaseRequest;
        internal DateTime PendingPurchaseRequestAtUtc;
        internal MarketListingRequestObservation? PendingListing;
        internal ProductionListingEvidence? PendingListingEvidence;
        internal DateTime PendingListingAtUtc;
        internal NetworkCaptureLease? PendingListingLease;
        internal string? PendingListingCreatedKey;
        internal (NetworkCaptureLease Lease, DateTime At, ulong Effect)? PendingCrush;
        internal DateTime LastSeenUtc;
        internal long? PendingGlobalHistoryItem;
        internal DateTime PendingGlobalHistoryAtUtc;
        internal NetworkCaptureLease? PendingGlobalHistoryLease;
    }

    private readonly Dictionary<long, FlowCorrelation> _correlations = [];
    // Null means permanently quarantined within this lease/epoch.
    // Keep the first verified Windows context independently of short-lived
    // UID/purchase caches, including after business-cache eviction.
    private readonly Dictionary<long, DofusClientWindowKey?>
        _verifiedWindowByConnection = [];
    private bool _windowBindingOverflow;
    private NetworkCaptureLease? _lastLease;
    private long? _lastCaptureEpoch;

    private FlowCorrelation CorrelationFor(long connectionId, DateTime seenAtUtc)
    {
        if (_correlations.TryGetValue(connectionId, out FlowCorrelation? existing))
        {
            existing.LastSeenUtc = seenAtUtc;
            return existing;
        }

        foreach (long stale in _correlations
            .Where(pair => seenAtUtc - pair.Value.LastSeenUtc >= CorrelationIdleTimeout)
            .Select(pair => pair.Key).ToArray())
            _correlations.Remove(stale);

        if (_correlations.Count >= MaximumCorrelationFlows)
            _correlations.Remove(_correlations.MinBy(pair => pair.Value.LastSeenUtc).Key);

        FlowCorrelation created = new() { LastSeenUtc = seenAtUtc };
        _correlations.Add(connectionId, created);
        return created;
    }

    internal async Task ProcessMessageAsync(
        ProtocolMap? map,
        DofusWireMessage message,
        CancellationToken cancellationToken)
    {
        if (_lastCaptureEpoch != message.CaptureEpoch ||
            (!currentServerState.AutomaticRoutingEnabled &&
             _lastLease != message.CaptureLease))
        {
            // Capture restart always clears correlations. In auto mode,
            // different game windows have independent server leases;
            // switching between their packets MUST NOT clear other
            // connection-local item UID and purchase correlations.
            _correlations.Clear();
            _verifiedWindowByConnection.Clear();
            _windowBindingOverflow = false;
            _lastLease = message.CaptureLease;
            _lastCaptureEpoch = message.CaptureEpoch;
        }

        // All live packets must have an explicit per-connection token.
        // Replay tests default to their own synthetic token (1).
        if (message.ConnectionId <= 0 ||
            message.CaptureLease is not { } lease ||
            !currentServerState.IsCaptureLeaseActive(lease))
            return;

        if (_windowBindingOverflow)
            return;

        // A verified OS window is NOT a game identity. It is nevertheless a
        // stable expectation for one opaque logical TCP token. A conflicting
        // assignment must not allow caches to cross clients, even if the
        // business-cache entry was evicted long ago.
        if (_verifiedWindowByConnection.TryGetValue(
                message.ConnectionId, out DofusClientWindowKey? firstWindow))
        {
            if (firstWindow is null) // already quarantined
                return;

            if (message.CandidateWindow is { } changedWindow &&
                firstWindow.Value != changedWindow)
            {
                _verifiedWindowByConnection[message.ConnectionId] = null;
                _correlations.Remove(message.ConnectionId);
                return;
            }
        }
        else if (message.CandidateWindow is { } firstVerifiedWindow)
        {
            if (_verifiedWindowByConnection.Count >=
                MaximumVerifiedWindowTokens)
            {
                // Do not silently drop an earlier association and then
                // accept a recycled logical token for a different window.
                _windowBindingOverflow = true;
                _correlations.Clear();
                return;
            }

            _verifiedWindowByConnection.Add(
                message.ConnectionId, firstVerifiedWindow);
        }

        // Absence of window metadata is not proof of a different owner:
        // the existing manually chosen server remains authoritative.
        FlowCorrelation correlation =
            CorrelationFor(message.ConnectionId, message.ObservedAtUtc);
        RecentItemDetailsCache itemDetails = correlation.ItemDetails;

        if (!message.RawDebugWritten)
            await debugWriter.WriteWireDebugAsync(
                message,
                cancellationToken);

        if (map is null ||
            !currentServerState.IsCaptureLeaseActive(lease))
            return;

        var resources = correlation.Resources;
        bool track = resources.AcceptContext(message, lease);
        if (message.Direction == "S→C" && message.CandidateWindow is not null)
        {
            var change = message.Key is "iqm" or "irx" or "iqx" or "iqy"
                ? LiveStockProtocol.Decode(message.Key, message.Body) : null;
            if (message.Key is "iqm" or "irx" && change is {} removal &&
                (removal.Operation==LiveStockOperation.Remove || removal.Quantity==0))
                itemDetails.RememberRemoval(removal.Uid,message.ObservedAtUtc);
            IEnumerable<LiveStockItem> stockItems = message.Key switch
            {
                "irl" when InventoryBankSnapshotDecoder.Decode("irl", message.Body) is
                    { Status: StockSnapshotCandidateStatus.CompleteCandidate } stock => stock.Rows.Select(LiveStockProtocol.FromCandidate).ToArray(),
                "iqx" or "iqy" when change is not null => change.Items,
                _ => []
            };
            if (track && message.Key == "irl") resources.Snapshot(stockItems);
            if (track && message.Key is "iqm" or "irx" or "iqx" or "iqy" &&
                resources.Inventory(change) is {} purchase)
                await observationWriter.SaveResourcePurchaseAsync(purchase, lease, cancellationToken);
            foreach (var item in stockItems)
                itemDetails.Remember(new(item.Uid, item.ItemId, item.Quantity,
                    item.Effects?.Select(effect => new ItemStatObservation(effect.EffectCode, effect.Value)).ToArray() ?? [])
                { ObservedAtUtc = message.ObservedAtUtc, StatsComplete = item.EffectIssue is null && item.Effects is { Count: > 0 },EffectWire=item.EffectWire });
        }

        // Translate active wire fields to the canonical decoder schema.
        // Wire debug above intentionally retains original captured bytes.
        byte[] body = map.NormalizeBody(message.Key, message.Body);
        if (track && message.Direction == "C→S" && message.Key == map.CurrentPurchaseRequest)
            resources.Request(CurrentPurchaseDecoder.DecodeRequest(body), message.ObservedAtUtc);
        if (track && message.Direction == "S→C" && message.Key == CurrentPurchaseDecoder.ConfirmationKey &&
            resources.Reply(CurrentPurchaseDecoder.DecodeConfirmation(body)) is {} paidLot)
            await observationWriter.SaveResourcePurchaseAsync(paidLot, lease, cancellationToken);

        // The request selects one effect for this operation. Zero explicitly means no
        // focus. Missing evidence is different, including after a reconnect or a cancel.
        if (message.Direction == "C→S" && message.Key == "crush_request")
        {
            correlation.PendingCrush = null;
            var fields = body.Length <= 64 ? ProtoWire.ReadFields(body) : null;
            if (fields is not null && LiveForgemagingProtocol.Scalar(fields, 1) == 1 &&
                LiveForgemagingProtocol.Scalar(fields, 2) is > 0)
            {
                ulong? effect = fields.Any(f => f.Number == 3) ? LiveForgemagingProtocol.Scalar(fields, 3) : 0;
                if (effect.HasValue) correlation.PendingCrush = (lease, message.ObservedAtUtc, effect.Value);
            }
            return;
        }
        if (message.Key == "kbr" && message.Direction == "S→C") correlation.PendingCrush = null;
        if(message.Direction=="S→C" && message.Key==map.InventoryRemove &&
            SemanticDecoders.TryDecodeInventoryRemove(body) is { } removedItem)
            itemDetails.RememberRemoval(removedItem.ItemUid,message.ObservedAtUtc);
        if (map.PersonalMarketHistory is not null && message.Key == map.PersonalMarketHistory)
        {
            if (message.Direction == "S→C")
                observationWriter.PersistPersonalMarketHistory(body, message.CandidateWindow, message.ObservedAtUtc, lease);
            return;
        }
        if (map.MarketMeanPrices is not null && message.Key == map.MarketMeanPrices)
        {
            if (message.Direction == "S→C")
                observationWriter.PersistHistoryAvailability(body, message.ObservedAtUtc, lease);
            return;
        }
        if (correlation.Acquisitions.Observe(map, message, body, lease) is { } acquisition)
            await observationWriter.PersistEquipmentAcquisitionAsync(acquisition, lease, cancellationToken);

        if (message.Key == map.CurrentPurchaseOffer)
        {
            // For equipment, only a known jet within a recent complete list can
            // update the minimum. The writer validates the catalogue type.
            if (correlation.Acquisitions.RefreshOffer(message, body, lease) is { } equipmentMarket)
                await observationWriter.PersistMarketAsync(
                    equipmentMarket, message.ObservedAtUtc, lease, cancellationToken,
                    requireEquipment: true, verifiedWindow: message.CandidateWindow,
                    captureEpoch: message.CaptureEpoch);

            // Stackables carry their public four-lot minima directly.
            if (message.Direction == "S→C" &&
                CurrentPurchaseDecoder.DecodeStackableMarket(body) is { } refreshedMarket)
            {
                if (track) resources.Refresh(refreshedMarket.Offers[0], message.ObservedAtUtc);
                await observationWriter.PersistMarketAsync(
                    refreshedMarket, message.ObservedAtUtc, lease, cancellationToken,
                    requireStackable: true, verifiedWindow: message.CandidateWindow,
                    captureEpoch: message.CaptureEpoch);
            }
            else if (track && message.Direction == "S→C" && CurrentPurchaseDecoder.DecodePurchaseLadder(body) is {} quote)
                resources.Refresh(quote, message.ObservedAtUtc);
            return;
        }

        if (map.GlobalMarketHistoryRequest is not null && message.Key == map.GlobalMarketHistoryRequest)
        {
            if (message.Direction == "C→S")
            {
                correlation.PendingGlobalHistoryItem = GlobalMarketHistoryDecoder.DecodeRequest(body);
                correlation.PendingGlobalHistoryAtUtc = message.ObservedAtUtc;
                correlation.PendingGlobalHistoryLease = lease;
            }
            return;
        }
        if (map.GlobalMarketHistoryResponse is not null && message.Key == map.GlobalMarketHistoryResponse)
        {
            long? expected = correlation.PendingGlobalHistoryItem;
            bool inTime = message.ObservedAtUtc >= correlation.PendingGlobalHistoryAtUtc &&
                message.ObservedAtUtc - correlation.PendingGlobalHistoryAtUtc <= TimeSpan.FromSeconds(15);
            if (message.Direction != "S→C") return;
            correlation.PendingGlobalHistoryItem = null;
            if (expected is { } id && inTime && correlation.PendingGlobalHistoryLease == lease &&
                GlobalMarketHistoryDecoder.DecodeResponse(body, id, new DateTimeOffset(message.ObservedAtUtc)) is { } history)
                await observationWriter.PersistGlobalHistoryAsync(history, message.ObservedAtUtc, lease, cancellationToken);
            return;
        }

        if ((map.ItemDetail is not null &&
             string.Equals(
                 message.Key,
                 map.ItemDetail,
                 StringComparison.Ordinal)) ||
            (map.CurrentItemDetail is not null &&
             string.Equals(
                 message.Key,
                 map.CurrentItemDetail,
                 StringComparison.Ordinal)))
        {
            ItemDetailObservation? item =
                SemanticDecoders.TryDecodeItemDetail(
                    body);

            if (item is not null)
            {
                if(message.Key==map.CurrentItemDetail)
                {
                    ForgemagingWireItem? current;
                    var descriptions = ProtoWire.ReadFields(message.Body)?.Where(field => field.Number == 3).ToArray();
                    if (descriptions is { Length: > 1 })
                    {
                        // The current workshop may describe several objects in one
                        // message. Cache each exact UID before a later multi-crush;
                        // the existing first-object focus behavior stays unchanged.
                        if (message.Body.Length > 256 * 1024 || descriptions.Length > 4096 ||
                            descriptions.Any(field => field.WireType != ProtoWireType.LengthDelimited || field.Bytes is null))
                            return;
                        var batch = descriptions.Select(field => LiveForgemagingProtocol.Item(
                            LiveForgemagingProtocol.Child(LiveForgemagingProtocol.Fields(field.Bytes!), 1))).ToArray();
                        if (batch.Any(value => value is null) || batch.Select(value => value!.Uid).Distinct().Count() != batch.Length)
                            return;
                        foreach (var additional in batch.Skip(1))
                            itemDetails.Remember(new(additional!.Uid, (ulong)additional.ItemId, additional.Quantity,
                                additional.Effects.Where(effect => effect.Value.HasValue)
                                    .Select(effect => new ItemStatObservation(effect.Code, effect.Value!.Value)).ToArray())
                            { ObservedAtUtc = message.ObservedAtUtc, StatsComplete = false, EffectWire = additional.EffectWire });
                        current = batch[0];
                    }
                    else current=LiveForgemagingProtocol.Item(LiveForgemagingProtocol.Child(
                        LiveForgemagingProtocol.Child(LiveForgemagingProtocol.Fields(message.Body),3),1));
                    item=item with{StatsComplete=false,EffectWire=current is not null && current.Uid==item.ItemUid &&
                        (ulong)current.ItemId==item.ItemId?current.EffectWire:null};
                }
                itemDetails.Remember(item with { ObservedAtUtc = message.ObservedAtUtc });
                await observationWriter.RememberLastEquipmentAsync(
                    item.ItemId,
                    message.ObservedAtUtc,
                    lease,
                    cancellationToken,
                    message.CandidateWindow,
                    message.CaptureEpoch);

                await debugWriter.WriteEventDebugAsync(
                    message.ObservedAtUtc,
                    $"[ITEM] UID={item.ItemUid} ItemId={item.ItemId} x{item.Quantity} | {FormatStats(item.Stats)}",
                    cancellationToken);
            }

            return;
        }

        if (map.InventoryAdd is not null &&
            string.Equals(
                message.Key,
                map.InventoryAdd,
                StringComparison.Ordinal))
        {
            ItemDetailObservation? item =
                SemanticDecoders.TryDecodeInventoryAdd(
                    body);

            if (item is not null)
            {
                itemDetails.Remember(item with { ObservedAtUtc = message.ObservedAtUtc });
                await observationWriter.RememberLastEquipmentAsync(
                    item.ItemId,
                    message.ObservedAtUtc,
                    lease,
                    cancellationToken,
                    message.CandidateWindow,
                    message.CaptureEpoch);

                await debugWriter.WriteEventDebugAsync(
                    message.ObservedAtUtc,
                    $"[INVENTORY-ADD] UID={item.ItemUid} ItemId={item.ItemId} x{item.Quantity} | {FormatStats(item.Stats)}",
                    cancellationToken);
            }

            return;
        }

        if (map.CraftOutput is not null &&
            string.Equals(
                message.Key,
                map.CraftOutput,
                StringComparison.Ordinal))
        {
            ItemDetailObservation? item =
                SemanticDecoders.TryDecodeCraftOutput(
                    body);

            if (item is not null)
            {
                itemDetails.Remember(item with { ObservedAtUtc = message.ObservedAtUtc });
                await observationWriter.RememberLastEquipmentAsync(
                    item.ItemId,
                    message.ObservedAtUtc,
                    lease,
                    cancellationToken,
                    message.CandidateWindow,
                    message.CaptureEpoch);

                await debugWriter.WriteEventDebugAsync(
                    message.ObservedAtUtc,
                    $"[CRAFT-OUTPUT] UID={item.ItemUid} ItemId={item.ItemId} x{item.Quantity} | {FormatStats(item.Stats)}",
                    cancellationToken);
            }

            return;
        }

        if (map.SmithmagicResult is not null &&
            string.Equals(
                message.Key,
                map.SmithmagicResult,
                StringComparison.Ordinal))
        {
            SmithmagicResultObservation? result =
                SemanticDecoders.TryDecodeSmithmagicResult(
                    body);

            if (result is not null)
            {
                itemDetails.Remember(result.Item with { ObservedAtUtc = message.ObservedAtUtc });

                await observationWriter.RememberLastEquipmentAsync(
                    result.Item.ItemId,
                    message.ObservedAtUtc,
                    lease,
                    cancellationToken,
                    message.CandidateWindow,
                    message.CaptureEpoch);

                await debugWriter.WriteEventDebugAsync(
                    message.ObservedAtUtc,
                    $"[WORKSHOP-RESULT] code={result.ResultCode} UID={result.Item.ItemUid} ItemId={result.Item.ItemId} | {FormatStats(result.Item.Stats)}",
                    cancellationToken);
            }

            return;
        }

        if (map.PurchaseRequest is not null &&
            string.Equals(
                message.Key,
                map.PurchaseRequest,
                StringComparison.Ordinal))
        {
            PurchaseRequestObservation? purchase =
                SemanticDecoders.TryDecodePurchaseRequest(
                    body);

            if (purchase is not null)
            {
                correlation.PendingPurchaseRequest =
                    purchase;

                correlation.PendingPurchaseRequestAtUtc =
                    message.ObservedAtUtc;

                await debugWriter.WriteEventDebugAsync(
                    message.ObservedAtUtc,
                    $"[PURCHASE-REQUEST] offer={purchase.OfferId} x{purchase.Quantity} price={purchase.Price} K",
                    cancellationToken);
            }

            return;
        }

        if (map.PurchaseOffer is not null &&
            string.Equals(
                message.Key,
                map.PurchaseOffer,
                StringComparison.Ordinal))
        {
            PurchaseOfferObservation? offer =
                SemanticDecoders.TryDecodePurchaseOffer(
                    body);

            bool matchesRecentPurchase =
                offer is not null &&
                correlation.PendingPurchaseRequest is not null &&
                offer.OfferId ==
                    correlation.PendingPurchaseRequest.OfferId &&
                message.ObservedAtUtc -
                    correlation.PendingPurchaseRequestAtUtc <=
                        TimeSpan.FromSeconds(5);

            if (offer is not null &&
                matchesRecentPurchase)
            {
                await debugWriter.WriteEventDebugAsync(
                    message.ObservedAtUtc,
                    $"[MARKET-REFRESH] source=kef ItemId={offer.ItemId} ladder=[{string.Join(", ", offer.Ladder)}]",
                    cancellationToken);

                if (offer.Ladder.Count > 0)
                {
                    MarketObservation refreshedMarket =
                        new(
                            offer.ItemId,
                            [
                                new MarketOffer(
                                    offer.OfferId,
                                    offer.ItemId,
                                    offer.Ladder)
                            ]
                        );

                    // For stackable objects (resources/runes), kef is the
                    // exact refreshed x1/x10/x100/x1000 ladder shown by Dofus
                    // immediately after the purchase. Equipment offers carry
                    // per-instance information, so jzn remains authoritative
                    // for their market-wide minimum.
                    await observationWriter.PersistMarketAsync(
                        refreshedMarket,
                        message.ObservedAtUtc,
                        lease,
                        cancellationToken,
                        allowEquipmentPriceRefresh: false,
                        requireStackable: offer.Ladder.Count == 4 && offer.Ladder.All(price => price <= long.MaxValue),
                        verifiedWindow: message.CandidateWindow,
                        captureEpoch: message.CaptureEpoch);
                }
            }

            return;
        }

        if (map.PurchaseReceipt is not null &&
            string.Equals(
                message.Key,
                map.PurchaseReceipt,
                StringComparison.Ordinal))
        {
            PurchaseReceiptObservation? receipt =
                SemanticDecoders.TryDecodePurchaseReceipt(
                    body);

            if (receipt is not null &&
                correlation.PendingPurchaseRequest is not null &&
                receipt.OfferId ==
                    correlation.PendingPurchaseRequest.OfferId)
            {
                await debugWriter.WriteEventDebugAsync(
                    message.ObservedAtUtc,
                    $"[PURCHASE-CONFIRMED] offer={receipt.OfferId} x{correlation.PendingPurchaseRequest.Quantity} price={correlation.PendingPurchaseRequest.Price} K",
                    cancellationToken);

                correlation.PendingPurchaseRequest = null;
                correlation.PendingPurchaseRequestAtUtc = default;
            }

            return;
        }

        if ((map.CurrentMarketListingRequest is not null && message.Key == map.CurrentMarketListingRequest) ||
            (map.MarketListingRequest is not null && message.Key == map.MarketListingRequest))
        {
            if (message.Direction == "C→S")
            {
                correlation.PendingListing = MarketListingDecoder.DecodeRequest(body);
                correlation.PendingListingEvidence = correlation.PendingListing is { } pending
                    ? observationWriter.ListingEvidence(message.CandidateWindow, pending.ItemUid, lease) : null;
                correlation.PendingListingAtUtc = message.ObservedAtUtc;
                correlation.PendingListingLease = lease;
                correlation.PendingListingCreatedKey = message.Key == map.CurrentMarketListingRequest
                    ? map.CurrentMarketListingCreated : map.MarketListingCreated;
            }
            return;
        }
        if (map.CurrentMarketListingCreated is not null && message.Key == map.CurrentMarketListingCreated)
        {
            if (message.Direction != "S→C") return;
            var request = correlation.PendingListing;
            bool inTime = message.ObservedAtUtc >= correlation.PendingListingAtUtc &&
                message.ObservedAtUtc - correlation.PendingListingAtUtc <= TimeSpan.FromSeconds(15);
            correlation.PendingListing = null;
            if (request is not null && inTime && correlation.PendingListingLease == lease &&
                correlation.PendingListingCreatedKey == message.Key &&
                MarketListingDecoder.DecodeCreated(body) is { } confirmed &&
                request.Quantity == confirmed.Quantity && request.Price == confirmed.Price)
            {
                observationWriter.PersistMarketListing(confirmed, message.ObservedAtUtc, lease, correlation.PendingListingEvidence);
                await debugWriter.WriteEventDebugAsync(message.ObservedAtUtc,
                    $"[LISTING-CURRENT-CONFIRMED] MarketUid={confirmed.MarketListingUid} ItemId={confirmed.ItemId} x{confirmed.Quantity} price={confirmed.Price} K",
                    cancellationToken);
            }
            return;
        }

        if (map.MarketListingCreated is not null &&
            string.Equals(
                message.Key,
                map.MarketListingCreated,
                StringComparison.Ordinal))
        {
            MarketListingCreatedObservation? listing =
                SemanticDecoders.TryDecodeMarketListingCreated(
                    body);

            if (message.Direction == "S→C" && listing is not null)
            {
                var request = correlation.PendingListing;
                bool inTime = message.ObservedAtUtc >= correlation.PendingListingAtUtc &&
                    message.ObservedAtUtc - correlation.PendingListingAtUtc <= TimeSpan.FromSeconds(15);
                correlation.PendingListing = null;
                if (request is not null && inTime && correlation.PendingListingLease == lease &&
                    correlation.PendingListingCreatedKey == message.Key &&
                    request.Quantity == listing.Quantity && request.Price == listing.Price)
                    observationWriter.PersistMarketListing(listing, message.ObservedAtUtc, lease, correlation.PendingListingEvidence);
                await observationWriter.RememberLastEquipmentAsync(
                    listing.ItemId,
                    message.ObservedAtUtc,
                    lease,
                    cancellationToken,
                    message.CandidateWindow,
                    message.CaptureEpoch);

                await debugWriter.WriteEventDebugAsync(
                    message.ObservedAtUtc,
                    $"[LISTING] MarketUid={listing.MarketListingUid} ItemId={listing.ItemId} x{listing.Quantity} price={listing.Price} K",
                    cancellationToken);
            }

            return;
        }

        if (map.MarketSelectionResponse is not null &&
            string.Equals(
                message.Key,
                map.MarketSelectionResponse,
                StringComparison.Ordinal))
        {
            ulong? itemId =
                SemanticDecoders.TryDecodeMarketSelectionItemId(
                    body);

            if (message.Direction == "S→C")
            {
                correlation.Acquisitions.ForgetOffers();
                // Empty follow-ups carry no replacement offer. A subsequent request
                // still has to match the original offer ID, amount and freshness.
                if (itemId is null) resources.ForgetOffers();
            }

            if (SoulMarketDecoder.IsBossSoulSelection(body))
            {
                // Dedicated boss/loot-slot offers must never flow into generic item minima.
                resources.ForgetOffers();
                if (message.Direction == "S→C" && SoulMarketDecoder.Decode(body) is { } souls)
                    await observationWriter.PersistSoulMarketAsync(souls, message.ObservedAtUtc, lease, cancellationToken);
                return;
            }

            if (itemId is not null)
            {
                if (message.Direction == "S→C")
                    await observationWriter.PersistPetPricesAsync(body, message.ObservedAtUtc, lease, cancellationToken);
                // A selection is not a price observation. The writer
                // resolves the ID against the equipment table and checks
                // that the capture lease is still authoritative.
                await observationWriter.RememberLastEquipmentAsync(
                    itemId.Value,
                    message.ObservedAtUtc,
                    lease,
                    cancellationToken,
                    message.CandidateWindow,
                    message.CaptureEpoch);

                await debugWriter.WriteEventDebugAsync(
                    message.ObservedAtUtc,
                    $"[MARKET-SELECTION] ItemId={itemId.Value}",
                    cancellationToken);

                // The current jzs offer list differs from legacy jzn.
                // Keep separate validation for equipment x1 and for the
                // independently verified four-lot rune/resource prices.
                // Invalid or empty rows never flow into SQLite.
                MarketObservation? prices =
                    SemanticDecoders.TryDecodeJzsEquipmentPrices(body);

                if (prices is not null &&
                    prices.ItemId == itemId.Value)
                {
                    observationWriter.PersistBreedingMarketLevels(body, message.ObservedAtUtc, lease);
                    await debugWriter.WriteEventDebugAsync(
                        message.ObservedAtUtc,
                        $"[MARKET-JZS-VERIFIED-X1] {FormatMarketDebug(prices)}",
                        cancellationToken);

                    correlation.Acquisitions.RememberOffers(prices, message, lease);
                    await observationWriter.PersistMarketAsync(
                        prices,
                        message.ObservedAtUtc,
                        lease,
                        cancellationToken,
                        requireEquipment: true,
                        verifiedWindow: message.CandidateWindow,
                        captureEpoch: message.CaptureEpoch);
                }

                MarketObservation? stackablePrices =
                    SemanticDecoders.TryDecodeJzsStackablePrices(body);

                if (stackablePrices is not null &&
                    stackablePrices.ItemId == itemId.Value)
                {
                    if (track && message.Direction == "S→C") resources.Offers(stackablePrices, message.ObservedAtUtc);
                    // No category inference from the wire group number:
                    // the writer verifies that the ID belongs to a
                    // catalogue rune or resource, never equipment.
                    await observationWriter.PersistMarketAsync(
                        stackablePrices,
                        message.ObservedAtUtc,
                        lease,
                        cancellationToken,
                        requireStackable: true,
                        verifiedWindow: message.CandidateWindow,
                        captureEpoch: message.CaptureEpoch);
                }
            }

            return;
        }

        if (map.PriceList is not null &&
            string.Equals(
                message.Key,
                map.PriceList,
                StringComparison.Ordinal))
        {
            MarketObservation? market =
                SemanticDecoders.TryDecodeMarket(
                    body);

            if (market is not null)
            {
                await debugWriter.WriteEventDebugAsync(
                    message.ObservedAtUtc,
                    FormatMarketDebug(market),
                    cancellationToken);

                await observationWriter.PersistMarketAsync(
                    market,
                    message.ObservedAtUtc,
                    lease,
                    cancellationToken,
                        verifiedWindow: message.CandidateWindow,
                        captureEpoch: message.CaptureEpoch);
            }

            return;
        }

        if ((map.CrushResult is not null &&
             string.Equals(
                 message.Key,
                 map.CrushResult,
                 StringComparison.Ordinal)) ||
            (map.CurrentCrushResult is not null &&
             string.Equals(
                 message.Key,
                 map.CurrentCrushResult,
                 StringComparison.Ordinal)))
        {
            if (message.Direction != "S→C") return;
            var request = correlation.PendingCrush;
            correlation.PendingCrush = null;
            ulong? effect = request is { } pending && pending.Lease == lease &&
                (message.ObservedAtUtc - pending.At).TotalSeconds is >= 0 and <= 10 ? pending.Effect : null;
            CrushObservation? crush =
                SemanticDecoders.TryDecodeCrush(
                    body);

            if (crush is not null)
            {
                var crushedItems=itemDetails.TakeForCrush(crush.Lines.Select(l=>l.ItemUid),message.ObservedAtUtc);
                foreach (CrushLineObservation line in crush.Lines)
                {
                    crushedItems.TryGetValue(
                        line.ItemUid,
                        out ItemDetailObservation? knownItem);

                    await debugWriter.WriteEventDebugAsync(
                        message.ObservedAtUtc,
                        FormatCrushDebug(
                            line,
                            knownItem),
                        cancellationToken);
                }

                await observationWriter.PersistCrushAsync(
                    crush,
                    crushedItems,
                    message.ObservedAtUtc,
                    lease,
                    cancellationToken,
                    message.CandidateWindow,
                    message.CaptureEpoch,
                    effect);
            }
        }
    }


    private static string FormatStats(
        IReadOnlyList<ItemStatObservation> stats)
    {
        return stats.Count == 0
            ? "stats=(none)"
            : "stats=" +
              string.Join(
                  ", ",
                  stats.Select(
                      stat =>
                          $"{stat.EffectId}={stat.Value}"));
    }

    private static string FormatMarketDebug(
        MarketObservation market)
    {
        int[] quantities =
            [1, 10, 100, 1000];

        List<string> prices = [];

        for (
            int index = 0;
            index < quantities.Length;
            index++)
        {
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
            {
                continue;
            }

            prices.Add(
                $"x{quantities[index]}={candidates.Min()} K");
        }

        return
            $"[MARKET] ItemId={market.ItemId} offers={market.Offers.Count}" +
            (
                prices.Count == 0
                    ? " | no-price"
                    : " | " +
                      string.Join(
                          " | ",
                          prices)
            );
    }

    private static string FormatCrushDebug(
        CrushLineObservation line,
        ItemDetailObservation? item)
    {
        string runes =
            line.Runes.Count == 0
                ? "(none)"
                : string.Join(
                    ", ",
                    line.Runes.Select(
                        rune =>
                            $"{rune.RuneItemId}x{rune.Quantity}"));

        return
            $"[CRUSH] UID={line.ItemUid} " +
            $"ItemId={(item?.ItemId.ToString() ?? "?")} " +
            $"coefficient={line.CoefficientPercent:0.#####}% " +
            $"runes={runes}";
    }


}
