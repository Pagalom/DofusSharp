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
