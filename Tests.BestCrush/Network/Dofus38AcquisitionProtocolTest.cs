using BestCrush.Network.Protocol;
using BestCrush.Services;
using static Tests.BestCrush.Network.NetworkPayload;

namespace Tests.BestCrush.Network;

public sealed class Dofus38AcquisitionProtocolTest
{
    private static readonly DateTime At = new(2026, 12, 10, 20, 0, 0, DateTimeKind.Utc);
    private static readonly NetworkCaptureLease Lease = new("Kourial", 1);
    private static readonly DofusClientWindowKey Window = new(111, 222);

    private static ProtocolMap LoadMap() => ProtocolMap.Load(
        Path.Combine(AppContext.BaseDirectory, "NetworkFixtures", "protocol-map.json"));

    private static DofusWireMessage Normalize(ProtocolMap map, string physicalKey, byte[] raw,
        int seconds, string direction = "S→C")
    {
        Assert.True(map.IngressAdapter.Enabled);
        Assert.True(map.IngressAdapter.TryNormalize(physicalKey, raw, out var key, out var body));
        return new(direction, key, body, At.AddSeconds(seconds), Lease, 1,
            ConnectionId: 1, CandidateWindow: Window);
    }

    [Fact]
    public void RepeatedPurchasesKeepPaidPricesSeparateFromTheNextPriceOfEachJet()
    {
        var map = LoadMap();
        var tracker = new EquipmentAcquisitionTracker();
        byte[] Row(ulong id, ulong price) => Bytes(2, Message(Unsigned(1, id),
            Bytes(2, Packed(price, 0, 0, 0)), Unsigned(3, 2), Unsigned(5, 42)));
        var listing = Normalize(map, "csrv", Message(Unsigned(1, 2), Unsigned(3, 42),
            Row(501, 99), Row(502, 100), Row(503, 100), Row(504, 220), Row(505, 499)), -1);
        var market = Assert.IsType<MarketObservation>(SemanticDecoders.TryDecodeJzsEquipmentPrices(
            map.NormalizeBody(listing.Key, listing.Body)));
        tracker.RememberOffers(market, listing, Lease);

        ObservedEquipmentAcquisition? Observe(DofusWireMessage m) =>
            tracker.Observe(map, m, map.NormalizeBody(m.Key, m.Body), Lease);
        (ulong id, ulong paid, ulong next, ulong minimum)[] purchases =
        [
            (501, 99, 100, 100), (501, 100, 220, 100), (502, 100, 200, 100),
            (503, 100, 100, 100), (503, 100, 220, 200), (502, 200, 250, 220)
        ];
        for (int i = 0; i < purchases.Length; i++)
        {
            var (id, paid, next, minimum) = purchases[i];
            ulong uid = 90UL + (ulong)i;
            Assert.Null(Observe(Normalize(map, "csnc", Message(
                Unsigned(1, id), Unsigned(2, paid), Unsigned(3, 1)), i * 3, "C→S")));
            var delta = Normalize(map, "csno", Message(Bytes(1, Packed(next, 0, 0, 0)),
                Bytes(2, Unsigned(2, 118)), Bytes(2, Unsigned(2, 125)),
                Unsigned(3, 42), Unsigned(4, id), Unsigned(5, 2)), i * 3 + 1);
            Assert.Null(Observe(delta));
            var changed = tracker.RefreshOffer(delta, map.NormalizeBody(delta.Key, delta.Body), Lease);
            Assert.Equal(paid == next, changed is null);
            market = changed ?? market;
            Assert.Equal(minimum, market.Offers.Min(o => o.Ladder[0]));
            Assert.Null(Observe(Normalize(map, "crdd", Bytes(1, Message(Unsigned(1, 63), Bytes(2,
                Message(Unsigned(4, uid), Unsigned(5, 1), Unsigned(6, 42))))), i * 3 + 1)));
            var acquired = Assert.IsType<ObservedEquipmentAcquisition>(Observe(Normalize(map, "csnk",
                Message(Unsigned(1, 777), Unsigned(2, 1)), i * 3 + 2)));
            Assert.Equal(uid, acquired.Uid);
            Assert.Equal((long)paid, acquired.Acquisition.PricePaid);
        }
        Assert.Equal(new ulong[] { 220, 220, 220, 250, 499 }, market.Offers.Select(o => o.Ladder[0]).Order());
    }

    [Fact]
    public void EquipmentDeltaRequiresAnUnambiguousRecentOfferInTheSameContext()
    {
        var tracker = new EquipmentAcquisitionTracker();
        var msg = new DofusWireMessage("S→C", "kas", [], At, Lease, 1, ConnectionId: 1, CandidateWindow: Window);
        var delta = Message(Bytes(1, Packed(220, 0, 0, 0)), Unsigned(2, 42), Unsigned(3, 2), Unsigned(4, 501));
        Assert.Null(tracker.RefreshOffer(msg, delta, Lease));
        tracker.RememberOffers(new(42, [new(501, 42, [99]), new(501, 42, [100])]), msg, Lease);
        Assert.Null(tracker.RefreshOffer(msg, delta, Lease));
        tracker.RememberOffers(new(42, [new(501, 42, [99])]), msg, Lease);
        Assert.Null(tracker.RefreshOffer(msg with { Direction = "C→S" }, delta, Lease));
        Assert.Null(tracker.RefreshOffer(msg with { CandidateWindow = new DofusClientWindowKey(1, 2) }, delta, Lease));
        Assert.Null(tracker.RefreshOffer(msg with { ObservedAtUtc = At.AddMinutes(6) }, delta, Lease));
        Assert.Null(tracker.RefreshOffer(msg, delta, new("Other", 2)));
        Assert.Null(tracker.RefreshOffer(msg, Message(delta, Unsigned(4, 502)), Lease));
        Assert.Null(tracker.RefreshOffer(msg, Message(Bytes(1, Packed(220, 1, 0, 0)),
            Unsigned(2, 42), Unsigned(3, 2), Unsigned(4, 501)), Lease));
        Assert.NotNull(tracker.RefreshOffer(msg, delta, Lease));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PhysicalOfferRequestConfirmationAndInventoryIdentifyTheSamePurchasedInstance(bool confirmationFirst)
    {
        var map = LoadMap();
        var tracker = new EquipmentAcquisitionTracker();
        var listing = Normalize(map, "csrv", Message(Unsigned(1, 2), Unsigned(3, 42), Bytes(2,
            Message(Unsigned(1, 501), Bytes(2, Packed(1234, 0, 0, 0)),
                Unsigned(3, 2), Unsigned(5, 42)))), -1);
        var market = Assert.IsType<MarketObservation>(SemanticDecoders.TryDecodeJzsEquipmentPrices(
            map.NormalizeBody(listing.Key, listing.Body)));
        tracker.RememberOffers(market, listing, Lease);

        ObservedEquipmentAcquisition? Observe(DofusWireMessage message) => tracker.Observe(map,
            message, map.NormalizeBody(message.Key, message.Body), Lease);
        Assert.Null(Observe(Normalize(map, "csnc", Message(
            Unsigned(1, 501), Unsigned(2, 1234), Unsigned(3, 1)), 0, "C→S")));
        // The confirmation's integer siblings are deliberately different from
        // offer UID and quantity. Only its proven boolean is interpreted.
        var confirmation = Normalize(map, "csnk", Message(
            Unsigned(1, 777), Unsigned(2, 1), Unsigned(3, 888)), confirmationFirst ? 1 : 2);
        var inventory = Normalize(map, "crdd", Bytes(1, Message(Unsigned(1, 63), Bytes(2,
            Message(Unsigned(4, 88), Unsigned(5, 1), Unsigned(6, 42))))), confirmationFirst ? 2 : 1);
        Assert.Null(Observe(confirmationFirst ? confirmation : inventory));
        var acquisition = Assert.IsType<ObservedEquipmentAcquisition>(
            Observe(confirmationFirst ? inventory : confirmation));
        Assert.Equal(42L, acquisition.ItemId);
        Assert.Equal(88UL, acquisition.Uid);
        Assert.Equal(EquipmentAcquisitionKind.Purchase, acquisition.Acquisition.Kind);
        Assert.Equal(1234L, acquisition.Acquisition.PricePaid);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PhysicalSharedResultSeparatesCraftFromExplicitZeroPoolStatus(bool forgemaging)
    {
        var map = LoadMap();
        var item = Message(Unsigned(4, 88), Unsigned(5, 1), Unsigned(6, 42));
        var message = Normalize(map, "csoy", Message(Unsigned(3, 2), Bytes(2,
            Message(Bytes(1, item), forgemaging ? Unsigned(2, 0) : []))), 0);
        Assert.Equal(CurrentCraftDecoder.CanonicalKey, message.Key);
        var tracker = new EquipmentAcquisitionTracker();
        var acquisition = tracker.Observe(map, message,
            map.NormalizeBody(message.Key, message.Body), Lease);
        if (forgemaging)
            Assert.Null(acquisition);
        else
        {
            Assert.NotNull(acquisition);
            Assert.Equal(42L, acquisition.ItemId);
            Assert.Equal(88UL, acquisition.Uid);
            Assert.Equal(EquipmentAcquisitionKind.Craft, acquisition.Acquisition.Kind);
            Assert.Null(acquisition.Acquisition.PricePaid);
        }
    }
}
