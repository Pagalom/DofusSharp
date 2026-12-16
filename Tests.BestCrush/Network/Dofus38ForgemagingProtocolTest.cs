using BestCrush.Domain.Models;
using BestCrush.Domain.Services;
using BestCrush.Network.Protocol;
using BestCrush.Services;
using static Tests.BestCrush.Network.NetworkPayload;

namespace Tests.BestCrush.Network;

public sealed class Dofus38ForgemagingProtocolTest
{
    private static readonly ProtocolMap Map = ProtocolMap.Load(Path.Combine(AppContext.BaseDirectory, "NetworkFixtures", "protocol-map.json"));
    private static readonly DateTime At = new(2026, 12, 10, 0, 0, 0, DateTimeKind.Utc);
    private static byte[] Effect(int vitality) => Message(Unsigned(8, 125), Unsigned(2, (ulong)vitality));
    private static byte[] Body(ulong uid, ulong item, int vitality, ulong quantity = 1) => Message(
        Unsigned(4, uid), Unsigned(5, quantity), Unsigned(6, item), Bytes(2, Effect(vitality)));
    private static byte[] Detail(ulong uid, ulong item, int vitality, ulong quantity = 1) =>
        Bytes(4, Message(Unsigned(1, 63), Bytes(2, Body(uid, item, vitality, quantity))));
    private static (string Key, byte[] Body) Normalize(string key, byte[] body)
    {
        Assert.True(Map.IngressAdapter.TryNormalize(key, body, out var canonical, out var normalized));
        return (canonical, normalized);
    }
    private static ForgemagingTrackingUpdate Observe(ForgemagingWorkshopTracker tracker, string direction, string key, byte[] raw)
    {
        var (canonical, body) = Normalize(key, raw);
        return tracker.Observe(direction, canonical, body, At);
    }
    private static Dictionary<Characteristic, int>? Stats(ForgemagingWireItem item)
    {
        var effect = item.Effects.SingleOrDefault();
        return effect is { Code: 125, Value: { } value }
            ? new() { [Characteristic.Vitality] = checked((int)value) } : null;
    }
    private static (ForgemagingSession Session, ForgemagingWorkshopTracker Tracker) Create()
    {
        var (_, body) = Normalize("csqa", Detail(1001, 42, 10));
        var initial = LiveForgemagingProtocol.WorkshopItem(body)!.Value;
        var session = new ForgemagingSession { ItemId = 42, ItemName = "Test", GameRecordingId = "synthetic-protocol38", Level = 1, Sink = initial.Sink,
            Lines = [new() { Characteristic = Characteristic.Vitality, Current = 10, Target = 20 }] };
        return (session, new(session, initial.Item, [new(1523, "Rune Vi", Characteristic.Vitality, 5, 245)], Stats));
    }
    private static void Slot(ForgemagingWorkshopTracker tracker)
    {
        Observe(tracker, "C→S", "csne", Message(Unsigned(1, 2002), Unsigned(2, 10)));
        Observe(tracker, "S→C", "csqa", Detail(2002, 1523, 5, 10));
    }
    private static void Ready(ForgemagingWorkshopTracker tracker, bool ready = true) =>
        Observe(tracker, "C→S", "cslu", Message(Unsigned(2, 987654), ready ? Unsigned(3, 1) : []));
    private static ForgemagingTrackingUpdate Consume(ForgemagingWorkshopTracker tracker, ulong quantity = 9) =>
        Observe(tracker, "S→C", "crde", Bytes(2, Message(Unsigned(1, quantity), Unsigned(2, 2002))));
    private static byte[] Result(int vitality = 15, ulong uid = 1001, bool smithmagic = true) =>
        Message(Unsigned(3, 2), Bytes(2, Message(Bytes(1, Body(uid, 42, vitality)), smithmagic ? Unsigned(2, 0) : [])));

    [Fact]
    public void ZeroPoolIsReadOnlyWithVerifiedIngressUidAndLegacyStillRequiresItsFloat()
    {
        var (_, body) = Normalize("csqa", Detail(1001, 42, 10));
        Assert.Equal(0, LiveForgemagingProtocol.WorkshopItem(body)!.Value.Sink);
        var fields = ProtoWire.ReadFields(body)!;
        Assert.Equal(1001UL, fields.Single(field => field.Number == 13).Varint);
        var legacyWithoutPool = Message(Bytes(3, Message(Bytes(1, Message(Unsigned(3, 1), Unsigned(4, 42), Unsigned(5, 1001))), Unsigned(4, 63))));
        Assert.Null(LiveForgemagingProtocol.WorkshopItem(legacyWithoutPool));
    }

    [Fact]
    public void ReadyUsesConfirmedSlotUidAndNeverTreatsExchangeStepAsRuneUid()
    {
        var (session, tracker) = Create(); Slot(tracker); Ready(tracker); Consume(tracker);
        Assert.Equal(ForgemagingTrackingUpdate.Recorded, Observe(tracker, "S→C", "csoy", Result()));
        var attempt = Assert.Single(session.Attempts);
        Assert.Equal(1523, attempt.Rune.Id);
        Assert.Equal(245, session.KnownSpent);
        Assert.Equal(15, session.Lines.Single().Current);
    }

    [Fact]
    public void ReadyWithoutTheConfirmedRuneSlotCannotCreateAnAttempt()
    {
        var (session, tracker) = Create(); Ready(tracker); Consume(tracker);
        Observe(tracker, "S→C", "csoy", Result());
        Assert.Empty(session.Attempts);
    }

    [Fact]
    public void MerelyPuttingARuneInTheWorkshopDoesNotConfirmConsumption()
    {
        var (session, tracker) = Create(); Slot(tracker);
        Assert.Equal(ForgemagingTrackingUpdate.Gap, Consume(tracker));
        Assert.Empty(session.Attempts);
    }

    [Fact]
    public void CancelledReadyCannotStartAnotherPaidAttempt()
    {
        var (session, tracker) = Create(); Slot(tracker); Ready(tracker); Ready(tracker, false);
        Assert.Equal(ForgemagingTrackingUpdate.Gap, Consume(tracker));
        Assert.Empty(session.Attempts);
    }

    [Fact]
    public void RemovingTheRuneInvalidatesTheAssociationBeforeAnotherReady()
    {
        var (session, tracker) = Create(); Slot(tracker); Ready(tracker);
        Observe(tracker, "C→S", "csne", Message(Unsigned(1, 2002), Unsigned(2, unchecked((ulong)-10L))));
        Ready(tracker); Consume(tracker); Observe(tracker, "S→C", "csoy", Result());
        Assert.Empty(session.Attempts);
    }

    [Fact]
    public void EachAutoRepeatStillRequiresItsOwnDecrementAndMatchingResult()
    {
        var (session, tracker) = Create(); Slot(tracker); Ready(tracker);
        Consume(tracker, 9); Observe(tracker, "S→C", "csoy", Result(15));
        Consume(tracker, 8); Observe(tracker, "S→C", "csoy", Result(20));
        Observe(tracker, "S→C", "csoy", Result(20));
        Assert.Equal(2, session.Attempts.Count);
        Assert.Equal(490, session.KnownSpent);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void OtherEquipmentAndOrdinaryCraftResultsDoNotCreateFmExpenses(bool otherEquipment)
    {
        var (session, tracker) = Create(); Slot(tracker); Ready(tracker); Consume(tracker);
        var result = otherEquipment ? Result(uid: 777) : Result(smithmagic: false);
        Assert.Equal(ForgemagingTrackingUpdate.Gap, Observe(tracker, "S→C", "csoy", result));
        Assert.Empty(session.Attempts);
    }
}
