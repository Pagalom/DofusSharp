using BestCrush.Network.Protocol;
using BestCrush.Services;
using static Tests.BestCrush.Network.NetworkPayload;

namespace Tests.BestCrush.Network;

public sealed class CurrentPurchaseConfirmationTest
{
    private static readonly DateTime At = new(2026, 12, 10, 20, 0, 0, DateTimeKind.Utc);
    private static readonly NetworkCaptureLease Lease = new("Kourial", 1);
    private static readonly DofusClientWindowKey Window = new(111, 222);
    private static readonly ProtocolMap Map = ProtocolMap.Load("missing-fixture-map.json");

    private static byte[] Request(ulong price = 1234, ulong quantity = 1) =>
        Message(Unsigned(1, quantity), Unsigned(3, 501), Unsigned(5, price));

    private static byte[] Inventory(params ulong[] uids) => Bytes(2, Message(uids.Select(uid =>
        Bytes(1, Message(Unsigned(3, 1), Unsigned(4, 42), Unsigned(5, uid)))).ToArray()));

    private static ObservedEquipmentAcquisition? Observe(EquipmentAcquisitionTracker tracker,
        string key, byte[] body, int seconds = 0, string direction = "S→C", NetworkCaptureLease? lease = null)
    {
        var active = lease ?? Lease;
        return tracker.Observe(Map, new(direction, key, body, At.AddSeconds(seconds), active, 1,
            ConnectionId: 1, CandidateWindow: Window), body, active);
    }

    private static EquipmentAcquisitionTracker Ready(bool remember = true)
    {
        var tracker = new EquipmentAcquisitionTracker();
        if (remember) Remember(tracker);
        return tracker;
    }

    private static void Remember(EquipmentAcquisitionTracker tracker, int seconds = -1) =>
        tracker.RememberOffers(new(42, [new(501, 42, [1234])]),
            new("S→C", "jzs", [], At.AddSeconds(seconds), Lease, 1,
                ConnectionId: 1, CandidateWindow: Window), Lease);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ConfirmedSinglePurchaseUsesPreviouslyObservedOfferAndUniqueAddedInstance(bool confirmationFirst)
    {
        var tracker = Ready();
        Assert.Null(Observe(tracker, "kbf", Request(), direction: "C→S"));
        var confirmation = Message(Unsigned(1, 1), Unsigned(2, 777), Unsigned(3, 888));
        Assert.Null(confirmationFirst
            ? Observe(tracker, CurrentPurchaseDecoder.ConfirmationKey, confirmation, 1)
            : Observe(tracker, "iqx", Inventory(88), 1));
        var result = Assert.IsType<ObservedEquipmentAcquisition>(confirmationFirst
            ? Observe(tracker, "iqx", Inventory(88), 2)
            : Observe(tracker, CurrentPurchaseDecoder.ConfirmationKey, confirmation, 2));
        Assert.Equal(42, result.ItemId);
        Assert.Equal(88UL, result.Uid);
        Assert.Equal(1234L, result.Acquisition.PricePaid);
        Assert.Equal(EquipmentAcquisitionKind.Purchase, result.Acquisition.Kind);
        Assert.Null(Observe(tracker, CurrentPurchaseDecoder.ConfirmationKey, confirmation, 3));
    }

    [Fact]
    public void AnOfferFirstSeenAfterTheRequestCannotAuthorizeAnonymousConfirmation()
    {
        var tracker = Ready(remember: false);
        Observe(tracker, "kbf", Request(), direction: "C→S");
        Remember(tracker, 1);
        Observe(tracker, "kas", Message(Unsigned(2, 42), Unsigned(4, 501)), 1);
        Observe(tracker, "iqx", Inventory(88), 2);
        Assert.Null(Observe(tracker, CurrentPurchaseDecoder.ConfirmationKey, Unsigned(1, 1), 3));
    }

    [Theory]
    [InlineData(1235, 1)]
    [InlineData(1234, 2)]
    public void MismatchingPriceOrMultiplePurchasedItemsCannotUseTheBooleanResult(int price, int quantity)
    {
        var tracker = Ready();
        Observe(tracker, "kbf", Request((ulong)price, (ulong)quantity), direction: "C→S");
        Observe(tracker, "iqx", Inventory(88), 1);
        Assert.Null(Observe(tracker, CurrentPurchaseDecoder.ConfirmationKey, Unsigned(1, 1), 2));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FailedOrMalformedResultsCancelThePendingPurchase(bool malformed)
    {
        var tracker = Ready();
        Observe(tracker, "kbf", Request(), direction: "C→S");
        Observe(tracker, "iqx", Inventory(88), 1);
        Assert.Null(Observe(tracker, CurrentPurchaseDecoder.ConfirmationKey,
            malformed ? Unsigned(1, 2) : Unsigned(2, 123), 2));
        Assert.Null(Observe(tracker, CurrentPurchaseDecoder.ConfirmationKey, Unsigned(1, 1), 3));
    }

    [Fact]
    public void TwoMatchingInventoryInstancesAreAmbiguous()
    {
        var tracker = Ready();
        Observe(tracker, "kbf", Request(), direction: "C→S");
        Observe(tracker, "iqx", Inventory(88, 89), 1);
        Assert.Null(Observe(tracker, CurrentPurchaseDecoder.ConfirmationKey, Unsigned(1, 1), 2));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ResultsOutsideTheLeaseOrTimeWindowCannotConfirm(bool changedLease)
    {
        var tracker = Ready();
        Observe(tracker, "kbf", Request(), direction: "C→S");
        Observe(tracker, "iqx", Inventory(88), 1);
        Assert.Null(Observe(tracker, CurrentPurchaseDecoder.ConfirmationKey, Unsigned(1, 1),
            changedLease ? 2 : 6, lease: changedLease ? new("Imagiro", 2) : Lease));
    }

    [Fact]
    public void OverlappingRequestsCannotShareAnUnidentifiedResult()
    {
        var tracker = Ready();
        Observe(tracker, "kbf", Request(), direction: "C→S");
        Observe(tracker, "kbf", Request(), 1, "C→S");
        Observe(tracker, "iqx", Inventory(88), 2);
        Assert.Null(Observe(tracker, CurrentPurchaseDecoder.ConfirmationKey, Unsigned(1, 1), 3));
    }

    [Fact]
    public void AStackRequestAlsoQuarantinesTheFollowingAnonymousResult()
    {
        var tracker = Ready();
        Observe(tracker, "kbf", Request(quantity: 10), direction: "C→S");
        Observe(tracker, "kbf", Request(), 1, "C→S");
        Observe(tracker, "iqx", Inventory(88), 2);
        Assert.Null(Observe(tracker, CurrentPurchaseDecoder.ConfirmationKey, Unsigned(1, 1), 3));
    }

    [Fact]
    public void ThreeOverlappingRequestsCannotResetTheAnonymousQuarantine()
    {
        var tracker = Ready();
        Observe(tracker, "kbf", Request(), direction: "C→S");
        Observe(tracker, "kbf", Request(quantity: 10), 1, "C→S");
        Observe(tracker, "kbf", Request(), 2, "C→S");
        Observe(tracker, "iqx", Inventory(88), 3);
        Assert.Null(Observe(tracker, CurrentPurchaseDecoder.ConfirmationKey, Unsigned(1, 1), 4));
    }

    [Fact]
    public void ANewRequestAfterThePreviousWindowIsEligible()
    {
        var tracker = Ready();
        Observe(tracker, "kbf", Request(), direction: "C→S");
        Observe(tracker, "kbf", Request(), 6, "C→S");
        Observe(tracker, "iqx", Inventory(88), 7);
        Assert.NotNull(Observe(tracker, CurrentPurchaseDecoder.ConfirmationKey, Unsigned(1, 1), 8));
    }

    [Fact]
    public void CompletedSinglePurchasesCanFollowEachOtherInsideTheTimeWindow()
    {
        var tracker = Ready();
        Observe(tracker, "kbf", Request(), direction: "C→S");
        Assert.Null(Observe(tracker, CurrentPurchaseDecoder.ConfirmationKey, Unsigned(1, 1), 1));
        Assert.NotNull(Observe(tracker, "iqx", Inventory(88), 1));
        Observe(tracker, "kbf", Request(), 2, "C→S");
        Assert.Null(Observe(tracker, "iqx", Inventory(89), 3));
        var second = Assert.IsType<ObservedEquipmentAcquisition>(
            Observe(tracker, CurrentPurchaseDecoder.ConfirmationKey, Unsigned(1, 1), 3));
        Assert.Equal(89UL, second.Uid);
        Assert.Equal(1234L, second.Acquisition.PricePaid);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public void ACompletedStackRequestDoesNotBlockTheNextSinglePurchase(int success)
    {
        var tracker = Ready();
        Observe(tracker, "kbf", Request(quantity: 10), direction: "C→S");
        Assert.Null(Observe(tracker, CurrentPurchaseDecoder.ConfirmationKey, Unsigned(1, (ulong)success), 1));
        Observe(tracker, "kbf", Request(), 2, "C→S");
        Observe(tracker, "iqx", Inventory(88), 3);
        Assert.NotNull(Observe(tracker, CurrentPurchaseDecoder.ConfirmationKey, Unsigned(1, 1), 3));
    }

    [Fact]
    public void AmbiguousPendingCannotBecomeEligibleAsOverlappingResultsArrive()
    {
        var tracker = Ready();
        Observe(tracker, "kbf", Request(quantity: 10), direction: "C→S");
        Observe(tracker, "kbf", Request(), 1, "C→S");
        Observe(tracker, "iqx", Inventory(88), 2);
        Assert.Null(Observe(tracker, CurrentPurchaseDecoder.ConfirmationKey, Unsigned(1, 1), 2));
        Assert.Null(Observe(tracker, CurrentPurchaseDecoder.ConfirmationKey, Unsigned(1, 1), 3));
        // Both replies are now consumed; a genuinely new request is distinct.
        Observe(tracker, "kbf", Request(), 4, "C→S");
        Observe(tracker, "iqx", Inventory(89), 4);
        Assert.NotNull(Observe(tracker, CurrentPurchaseDecoder.ConfirmationKey, Unsigned(1, 1), 4));
    }

    [Fact]
    public void ConfirmationDecoderOnlyAcceptsAProtobufBooleanAndOpaqueScalarSiblings()
    {
        Assert.True(CurrentPurchaseDecoder.DecodeConfirmation(Unsigned(1, 1)));
        Assert.False(CurrentPurchaseDecoder.DecodeConfirmation([]));
        Assert.False(CurrentPurchaseDecoder.DecodeConfirmation(Unsigned(1, 0)));
        Assert.False(CurrentPurchaseDecoder.DecodeConfirmation(Message(Unsigned(2, 501), Unsigned(3, 99))));
        Assert.Null(CurrentPurchaseDecoder.DecodeConfirmation(Unsigned(1, 2)));
        Assert.Null(CurrentPurchaseDecoder.DecodeConfirmation(Message(Unsigned(1, 1), Unsigned(1, 1))));
        Assert.Null(CurrentPurchaseDecoder.DecodeConfirmation(Bytes(1, [1])));
        Assert.Null(CurrentPurchaseDecoder.DecodeConfirmation(Unsigned(4, 1)));
        Assert.Null(CurrentPurchaseDecoder.DecodeConfirmation([0x80]));
        Assert.Null(CurrentPurchaseDecoder.DecodeConfirmation(new byte[129]));
    }
}
