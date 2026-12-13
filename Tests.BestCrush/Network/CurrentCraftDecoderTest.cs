using BestCrush.Network.Protocol;
using BestCrush.Services;
using static Tests.BestCrush.Network.NetworkPayload;

namespace Tests.BestCrush.Network;

public sealed class CurrentCraftDecoderTest
{
    private static byte[] Item(ulong quantity = 1) =>
        Message(Unsigned(3, quantity), Unsigned(4, 42), Unsigned(5, 88));

    private static byte[] Result(byte[] description, ulong result = 2, ulong marker = 2) =>
        Message(Unsigned(1, result), Bytes(2, description), Unsigned(13, marker));

    [Fact]
    public void CurrentSuccessfulCraftHasAnInstanceIdentity()
    {
        var identity = Assert.IsType<CraftedItemIdentity>(CurrentCraftDecoder.Decode(Result(Bytes(4, Item()))));
        Assert.Equal(42L, identity.ItemId);
        Assert.Equal(88UL, identity.ItemUid);
        Assert.Equal(1UL, identity.Quantity);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public void ExplicitPoolStatusAlwaysIdentifiesForgemaging(int poolStatus) =>
        Assert.Null(CurrentCraftDecoder.Decode(Result(Message(Unsigned(3, (ulong)poolStatus), Bytes(4, Item())))));

    [Fact]
    public void MalformedPoolStatusDoesNotBecomeACraft() =>
        Assert.Null(CurrentCraftDecoder.Decode(Result(Message(Bytes(3, [0]), Bytes(4, Item())))));

    [Theory]
    [InlineData(1, 1)]
    [InlineData(2, 1)]
    [InlineData(3, 3)]
    [InlineData(4, 4)]
    public void FailureOrMismatchingCurrentMarkerCannotIdentifyCraft(int result, int marker) =>
        Assert.Null(CurrentCraftDecoder.Decode(Result(Bytes(4, Item()), (ulong)result, (ulong)marker)));

    [Fact]
    public void LegacyResultWithoutTheNewIngressMarkerIsUnaffected() =>
        Assert.Null(CurrentCraftDecoder.Decode(Message(Unsigned(1, 2), Bytes(2, Bytes(4, Item())))));

    [Fact]
    public void AQuantityGreaterThanOneDoesNotDescribeASingleAcquiredEquipment() =>
        Assert.Null(CurrentCraftDecoder.Decode(Result(Bytes(4, Item(2)))));

    [Fact]
    public void DuplicateOrIncompleteInstanceIdentityIsRejected()
    {
        Assert.Null(CurrentCraftDecoder.Decode(Result(Message(Bytes(4, Item()), Bytes(4, Item())))));
        Assert.Null(CurrentCraftDecoder.Decode(Result(Bytes(4, Message(Item(), Unsigned(5, 99))))));
        Assert.Null(CurrentCraftDecoder.Decode(Result(Bytes(4, Message(Unsigned(3, 1), Unsigned(4, 42))))));
        Assert.Null(CurrentCraftDecoder.Decode(Result(Bytes(4, Message(Unsigned(3, 1), Unsigned(5, 88))))));
        Assert.Null(CurrentCraftDecoder.Decode(Result(Bytes(4, [0x80]))));
    }

    [Fact]
    public void TrackerRemembersOnlyTheSuccessfulCurrentCraft()
    {
        var tracker = new EquipmentAcquisitionTracker();
        var lease = new NetworkCaptureLease("Kourial", 1);
        var window = new DofusClientWindowKey(111, 222);
        var map = ProtocolMap.Load("missing-fixture-map.json");
        var at = new DateTime(2026, 12, 10, 20, 0, 0, DateTimeKind.Utc);
        ObservedEquipmentAcquisition? Observe(byte[] body, string direction = "S→C") => tracker.Observe(map,
            new(direction, CurrentCraftDecoder.CanonicalKey, body, at, lease, 1,
                ConnectionId: 1, CandidateWindow: window), body, lease);

        Assert.Null(Observe(Result(Bytes(4, Item())), "C→S"));
        Assert.Null(Observe(Result(Message(Unsigned(3, 0), Bytes(4, Item())))));
        var acquisition = Assert.IsType<ObservedEquipmentAcquisition>(Observe(Result(Bytes(4, Item()))));
        Assert.Equal(42L, acquisition.ItemId);
        Assert.Equal(88UL, acquisition.Uid);
        Assert.Equal(EquipmentAcquisitionKind.Craft, acquisition.Acquisition.Kind);
        Assert.Null(acquisition.Acquisition.PricePaid);
    }
}
