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

    private static byte[] Direct(ulong uid = 2002, ulong quantity = 1) =>
        Message(Unsigned(1, uid), Unsigned(2, quantity), Unsigned(5, 1));

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public void SignatureAndRegularRuneHaveOneResultAndOnlyConfirmedCosts(bool first, bool consumed)
    {
        var (session, tracker) = Create();
        void AddSignature()
        {
            Observe(tracker, "C→S", "csne", Message(Unsigned(1, 2003), Unsigned(2, 1)));
            tracker.SetSpecial(2003, new(810, "Rune de Signature", default, 0, 7) { IsSpecial = true });
        }
        if (first) AddSignature();
        Slot(tracker);
        if (!first) AddSignature();
        Ready(tracker);
        Consume(tracker);
        if (consumed)
            Observe(tracker, "S→C", "crde", Bytes(2, Message(Unsigned(1, 0), Unsigned(2, 2003))));
        Assert.Equal(ForgemagingTrackingUpdate.Recorded, Observe(tracker, "S→C", "csoy", Result()));
        var attempt = Assert.Single(session.Attempts);
        Assert.Equal(1523, attempt.Rune.Id);
        Assert.Equal(consumed, attempt.Signature is not null);
        Assert.Equal(consumed ? 252 : 245, attempt.Cost);
        Assert.Equal(consumed ? 2 : 1, session.Receipt.Count);
        Assert.Equal(attempt.Cost, session.Receipt.KnownCost);
    }

    [Fact]
    public void DirectClicksUpdateRollAndOddsIncludingFailureAndLastRune()
    {
        byte[] Stat(ulong code, ulong value) => Bytes(2, Message(Unsigned(8, code), Unsigned(2, value)));
        byte[] Hat(ulong strength, ulong intelligence) => Message(Unsigned(4, 1001), Unsigned(5, 1), Unsigned(6, 2411),
            Stat(118, strength), Stat(126, intelligence));
        var (_, body) = Normalize("csqa", Bytes(4, Message(Unsigned(1, 63), Bytes(2, Hat(16, 16)))));
        var initial = LiveForgemagingProtocol.WorkshopItem(body)!.Value;
        var session = new ForgemagingSession { ItemId = 2411, Level = 20, GameRecordingId = "direct", Sink = initial.Sink,
            Lines = [new() { Characteristic = Characteristic.Strength, Minimum = 16, Maximum = 20, Current = 16 },
                     new() { Characteristic = Characteristic.Intelligence, Minimum = 16, Maximum = 20, Current = 16 }] };
        var rune = new ForgemagingRune(1547, "Rune Pa Ine", Characteristic.Intelligence, 3, 10);
        var tracker = new ForgemagingWorkshopTracker(session, initial.Item, [rune],
            item => item.Effects.ToDictionary(e => e.Code == 118 ? Characteristic.Strength : Characteristic.Intelligence,
                e => (int)e.Value!.Value));
        var detail = Bytes(4, Message(Unsigned(1, 63), Bytes(2, Message(
            Unsigned(4, 2002), Unsigned(5, 1), Unsigned(6, 1547), Stat(126, 3)))));
        (int force, int intelligence, int code)[] rolls = [(16, 19, 2), (16, 19, 1), (14, 21, 2), (14, 24, 2)];
        for (int i = 0; i < rolls.Length; i++)
        {
            var before = ForgemagingPlanner.Evaluate(session.Level, session.Lines, rune);
            var (force, intelligence, code) = rolls[i];
            var (key, request) = Normalize("csqt", Direct());
            Assert.True(ForgemagingWireDiagnostics.IsWorkshopMessage(key));
            tracker.Observe("C→S", key, request, At);
            Observe(tracker, "S→C", "csqa", detail);
            if (i == 3) Observe(tracker, "S→C", "crcr", Unsigned(1, 2002));
            else Consume(tracker, (ulong)(3 - i));
            var result = Message(Unsigned(3, (ulong)code), Bytes(2, Message(
                Bytes(1, Hat((ulong)force, (ulong)intelligence)), Unsigned(2, 0))));
            Assert.Equal(ForgemagingTrackingUpdate.Recorded, Observe(tracker, "S→C", "csoy", result));
            Assert.Equal(ForgemagingTrackingUpdate.Ignored, Observe(tracker, "S→C", "csoy", result));
            Assert.Equal(before, session.Attempts.Last().PredictedOdds);
            Assert.Equal(force, session.Lines.Single(l => l.Characteristic == Characteristic.Strength).Current);
            Assert.Equal(intelligence, session.Lines.Single(l => l.Characteristic == Characteristic.Intelligence).Current);
        }
        Assert.Equal(4, session.Attempts.Count);
        Assert.Equal(40, session.KnownSpent);
        Assert.Equal(ForgemagingOutcome.Failure, session.Attempts[1].Outcome);
        Assert.NotEqual(session.Attempts[0].PredictedOdds, ForgemagingPlanner.Evaluate(session.Level, session.Lines, rune));
    }

    [Fact]
    public void DirectClickAfterSlotRemovalIgnoresUnrelatedConsumptionAndCanSwitchBack()
    {
        var (session, tracker) = Create();
        Slot(tracker);
        Observe(tracker, "C→S", "csne", Message(Unsigned(1, 2002), Unsigned(2, unchecked((ulong)-10L))));
        Observe(tracker, "C→S", "csqt", Direct());
        Observe(tracker, "S→C", "csqa", Detail(2002, 1523, 5));
        Observe(tracker, "S→C", "crde", Bytes(2, Message(Unsigned(1, 7), Unsigned(2, 9999))));
        Consume(tracker);
        Assert.Equal(ForgemagingTrackingUpdate.Recorded, Observe(tracker, "S→C", "csoy", Result()));
        Slot(tracker); Ready(tracker); Consume(tracker, 8);
        Assert.Equal(ForgemagingTrackingUpdate.Recorded, Observe(tracker, "S→C", "csoy", Result(20)));
        Assert.Equal(2, session.Attempts.Count);
    }

    [Fact]
    public void DirectClickNeedsMatchingDescriptionEvenWhenReusingTheSameStack()
    {
        var (session, tracker) = Create();
        Observe(tracker, "C→S", "csqt", Direct());
        Observe(tracker, "S→C", "csqa", Detail(2002, 1523, 5));
        Consume(tracker);
        Observe(tracker, "S→C", "csoy", Result());
        Observe(tracker, "C→S", "csqt", Direct());
        Observe(tracker, "S→C", "csqa", Detail(7777, 1523, 5));
        Consume(tracker, 8);
        Assert.Equal(ForgemagingTrackingUpdate.Gap, Observe(tracker, "S→C", "csoy", Result(20)));
        Assert.Single(session.Attempts);
    }

    [Fact]
    public void InvalidDirectQuantityCannotCreateAnAttempt()
    {
        var (session, tracker) = Create();
        Assert.Equal(ForgemagingTrackingUpdate.Gap, Observe(tracker, "C→S", "csqt", Direct(quantity: 2)));
        Observe(tracker, "S→C", "csqa", Detail(2002, 1523, 5));
        Consume(tracker);
        Observe(tracker, "S→C", "csoy", Result());
        Assert.Empty(session.Attempts);
    }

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
