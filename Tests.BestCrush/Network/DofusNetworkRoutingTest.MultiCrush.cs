using BestCrush.Domain.Models;
using BestCrush.Services;
using FluentAssertions;
using static Tests.BestCrush.Network.NetworkPayload;

namespace Tests.BestCrush.Network;

public sealed partial class DofusNetworkRoutingTest
{
    private static byte[] StockEquipment(ulong uid, ulong id) =>
        Message(Unsigned(3, 1), Unsigned(4, id), Unsigned(5, uid));

    private static byte[] StockUpdate(string opcode, params (ulong Uid, ulong Id)[] items) =>
        Bytes(opcode == "iqx" ? 2 : 1,
            Message(items.Select(item => Bytes(1, StockEquipment(item.Uid, item.Id))).ToArray()));

    private static void AssertCrushedLine(NetworkCrushResultLine line,
        long id, ulong uid, double percent, int runeQuantity)
    {
        line.EquipmentDofusDbId.Should().Be(id);
        line.ObservedItem!.ItemUid.Should().Be(uid);
        line.ObservedItem.ItemId.Should().Be((ulong)id);
        line.CoefficientPercent.Should().BeApproximately(percent, .0001);
        line.Runes.Should().Equal(new NetworkCrushRuneResult(100, runeQuantity));
    }

    [Theory]
    [InlineData("S→C", true, true)]
    [InlineData("C→S", true, false)]
    [InlineData("S→C", false, false)]
    public async Task SingleInventoryUpdateRequiresInboundDirectionAndVerifiedWindow(string direction,
        bool hasWindow, bool expected)
    {
        await using var harness = await RoutingHarness.CreateAsync();
        DofusClientWindowKey? window = hasWindow ? new(500, 600) : null;
        await harness.Service.ReplayMessageAsync(direction, "iqy", StockUpdate("iqy", (8001, 42)),
            ObservedAt, candidateWindow: window);
        await harness.Service.ReplayMessageAsync("S→C", "kag",
            CurrentCrush(CurrentCrushRow(8001, 1.5f)), ObservedAt.AddSeconds(1), candidateWindow: window);

        harness.Crushes.Count.Should().Be(expected ? 1 : 0);
        (await harness.ReadCoefficientsAsync(42)).Count.Should().Be(expected ? 1 : 0);
    }

    [Theory]
    [InlineData("kag")]
    [InlineData("kci")]
    public async Task MultiCrushMatchesEachCoefficientByUidEvenWhenResultOrderIsReversed(string resultKey)
    {
        await using var harness = await RoutingHarness.CreateAsync();
        var window = new DofusClientWindowKey(500, 600);
        await harness.Service.ReplayMessageAsync("S→C", "iqx",
            StockUpdate("iqx", (8001, 42), (8002, 43)), ObservedAt, candidateWindow: window);
        var at = ObservedAt.AddSeconds(1);
        byte[] result = resultKey == "kag"
            ? CurrentCrush(CurrentCrushRow(8002, .75f, CurrentCrushRune(100, 3)),
                CurrentCrushRow(8001, 1.5f, CurrentCrushRune(100, 2)))
            : Message(Bytes(1, CrushRow(8002, .75f, Rune(100, 3))),
                Bytes(1, CrushRow(8001, 1.5f, Rune(100, 2))));
        await harness.Service.ReplayMessageAsync("S→C", resultKey, result, at, candidateWindow: window);

        var lines = Assert.Single(harness.Crushes).Lines;
        lines.Should().HaveCount(2);
        AssertCrushedLine(lines[0], 43, 8002, 75, 3);
        AssertCrushedLine(lines[1], 42, 8001, 150, 2);
        var first = Assert.Single(await harness.ReadCoefficientsAsync(42));
        var second = Assert.Single(await harness.ReadCoefficientsAsync(43));
        first.CoefficientPercent.Should().Be(150);
        second.CoefficientPercent.Should().Be(75);
        first.ObservedAtUtc.Should().Be(at);
        second.ObservedAtUtc.Should().Be(at);
        first.Source.Should().Be(CoefficientSource.InGameAutomatic);
        second.Source.Should().Be(CoefficientSource.InGameAutomatic);
        harness.Notifications.Select(change => change.DofusDbId).Should().Equal(43, 42);
    }

    [Theory]
    [InlineData(125, 1, 125)]
    [InlineData(0, 1, 0)]
    [InlineData(125, 11, -1)]
    public async Task CrushRequestIsConsumedOnceForItsOwnConnection(int effect, int delay, int expected)
    {
        await using var harness = await RoutingHarness.CreateAsync();
        var window = new DofusClientWindowKey(500, 600);
        await harness.Service.ReplayMessageAsync("S→C", "iqx", StockUpdate("iqx", (8001, 42), (8002, 43)),
            ObservedAt, candidateWindow: window);
        byte[] request = effect == 0 ? Message(Unsigned(1,1), Unsigned(2,1))
            : Message(Unsigned(1,1), Unsigned(2,1), Unsigned(3,(ulong)effect));
        await harness.Service.ReplayMessageAsync("C→S", "cspq", request, ObservedAt,
            rawProtocolInput: true, candidateWindow: window);
        await harness.Service.ReplayMessageAsync("C→S", "cspq", Message(Unsigned(1,1),Unsigned(2,1),Unsigned(3,115)),
            ObservedAt, connectionId: 99, rawProtocolInput: true, candidateWindow: window);
        foreach (ulong uid in new ulong[] { 8001, 8002 })
            await harness.Service.ReplayMessageAsync("S→C", "kag",
                CurrentCrush(CurrentCrushRow(uid, 1.5f, CurrentCrushRune(100, 2))),
                ObservedAt.AddSeconds(delay), candidateWindow: window);
        Assert.Equal(2, harness.Crushes.Count);
        Assert.Equal(expected < 0 ? (ulong?)null : (ulong)expected, harness.Crushes[0].Lines.Single().FocusEffect);
        Assert.Null(harness.Crushes[1].Lines.Single().FocusEffect);
    }

    [Theory]
    [InlineData("iqx")]
    [InlineData("iqy")]
    public async Task IdenticalEquipmentsKeepBothInstanceCoefficientsAndTheLastOneBecomesEffective(string stockKey)
    {
        await using var harness = await RoutingHarness.CreateAsync();
        var window = new DofusClientWindowKey(500, 600);
        foreach (ulong uid in new ulong[] { 8001, 8002 })
            await harness.Service.ReplayMessageAsync("S→C", stockKey,
                StockUpdate(stockKey, (uid, 42)), ObservedAt, candidateWindow: window);
        await harness.Service.ReplayMessageAsync("S→C", "kag",
            CurrentCrush(CurrentCrushRow(8002, 1.5f, CurrentCrushRune(100, 2)),
                CurrentCrushRow(8001, 1.25f, CurrentCrushRune(100, 3))),
            ObservedAt.AddSeconds(1), candidateWindow: window);

        var lines = Assert.Single(harness.Crushes).Lines;
        lines.Should().HaveCount(2);
        Assert.All(lines, line => Assert.Equal(CoefficientSource.Unknown, line.PriorCoefficient!.Source));
        AssertCrushedLine(lines[0], 42, 8002, 150, 2);
        AssertCrushedLine(lines[1], 42, 8001, 125, 3);
        (await harness.ReadCoefficientsAsync(42)).Select(row => row.CoefficientPercent)
            .Should().BeEquivalentTo(new double[] { 150, 125 });
        (await harness.ReadEffectiveCoefficientAsync(42))!.CoefficientPercent.Should().Be(125);
        (await harness.ReadEffectiveCoefficientFromServerListAsync(42)).CoefficientPercent.Should().Be(125);
        (await harness.ReadGameCoefficientFromSourceListAsync(42)).CoefficientPercent.Should().Be(125);
        (await harness.ReadCoefficientsAsync(43)).Should().BeEmpty();
    }

    [Fact]
    public async Task MixedMultiCrushThenSingleCrushDoNotShareAnExpectedItemCount()
    {
        await using var harness = await RoutingHarness.CreateAsync();
        var window = new DofusClientWindowKey(500, 600);
        await harness.Service.ReplayMessageAsync("S→C", "iqx",
            StockUpdate("iqx", (8001, 42), (8002, 43)), ObservedAt, candidateWindow: window);
        await harness.Service.ReplayMessageAsync("S→C", "kag",
            CurrentCrush(CurrentCrushRow(8001, 1.5f), CurrentCrushRow(8002, .75f)),
            ObservedAt.AddSeconds(1), candidateWindow: window);
        await harness.Service.ReplayMessageAsync("S→C", "iqy",
            StockUpdate("iqy", (8003, 43)), ObservedAt.AddSeconds(2), candidateWindow: window);
        await harness.Service.ReplayMessageAsync("S→C", "kag",
            CurrentCrush(CurrentCrushRow(8003, .5f, CurrentCrushRune(100, 4))),
            ObservedAt.AddSeconds(3), candidateWindow: window);

        harness.Crushes.Should().HaveCount(2);
        AssertCrushedLine(Assert.Single(harness.Crushes[1].Lines), 43, 8003, 50, 4);
        (await harness.ReadCoefficientsAsync(42)).Should().ContainSingle();
        (await harness.ReadEffectiveCoefficientAsync(43))!.CoefficientPercent.Should().Be(50);
    }

    [Fact]
    public async Task UnknownUidBetweenKnownMultiCrushRowsCannotBorrowTheirIdentities()
    {
        await using var harness = await RoutingHarness.CreateAsync();
        await harness.ReplayAsync("kch", CurrentItemDetail(8001, 42), ObservedAt);
        await harness.ReplayAsync("kch", CurrentItemDetail(8002, 43), ObservedAt);
        await harness.ReplayAsync("kag", CurrentCrush(
            CurrentCrushRow(8002, .75f, CurrentCrushRune(100, 3)),
            CurrentCrushRow(9999, 9f, CurrentCrushRune(100, 99)),
            CurrentCrushRow(8001, 1.5f, CurrentCrushRune(100, 2))), ObservedAt.AddSeconds(1));

        var lines = Assert.Single(harness.Crushes).Lines;
        lines.Should().HaveCount(2);
        AssertCrushedLine(lines[0], 43, 8002, 75, 3);
        AssertCrushedLine(lines[1], 42, 8001, 150, 2);
        (await harness.ReadCoefficientsAsync(42)).Should().ContainSingle().Which.CoefficientPercent.Should().Be(150);
        (await harness.ReadCoefficientsAsync(43)).Should().ContainSingle().Which.CoefficientPercent.Should().Be(75);
    }

    [Theory]
    [InlineData("iqm", "iqx")]
    [InlineData("irx", "iqy")]
    public async Task MultiCrushRetainsEachDestroyedIdentityWhenYieldedRunesReuseBothUids(string removalKey, string stockKey)
    {
        await using var harness = await RoutingHarness.CreateAsync();
        var window = new DofusClientWindowKey(500, 600);
        await harness.Service.ReplayMessageAsync("S→C", "iqx",
            StockUpdate("iqx", (8001, 42), (8002, 43)), ObservedAt, candidateWindow: window);
        foreach (ulong uid in new ulong[] { 8001, 8002 })
        {
            byte[] removal = removalKey == "iqm" ? Unsigned(1, uid) : Bytes(3, Unsigned(3, uid));
            await harness.Service.ReplayMessageAsync("S→C", removalKey, removal,
                ObservedAt.AddSeconds(1), candidateWindow: window);
            await harness.Service.ReplayMessageAsync("S→C", stockKey, StockUpdate(stockKey, (uid, 100)),
                ObservedAt.AddSeconds(1).AddMilliseconds(1), candidateWindow: window);
        }
        await harness.Service.ReplayMessageAsync("S→C", "kag", CurrentCrush(
            CurrentCrushRow(8002, .75f, CurrentCrushRune(100, 3)),
            CurrentCrushRow(8001, 1.5f, CurrentCrushRune(100, 2))),
            ObservedAt.AddSeconds(2), candidateWindow: window);

        var lines = Assert.Single(harness.Crushes).Lines;
        lines.Should().HaveCount(2);
        AssertCrushedLine(lines[0], 43, 8002, 75, 3);
        AssertCrushedLine(lines[1], 42, 8001, 150, 2);
        (await harness.ReadCoefficientsAsync(100)).Should().BeEmpty();
    }

    [Fact]
    public async Task MultiCrushSameUidsOnTwoClientsStayOnTheirOwnEquipmentAndServer()
    {
        await using var harness = await RoutingHarness.CreateAsync(automaticRouting: true);
        var a = new DofusClientWindowKey(101, 1201);
        var b = new DofusClientWindowKey(102, 1202);
        await LoadAutoWindowAsync(harness, a, 295, 21, 101, "Alpha-One", ObservedAt);
        await LoadAutoWindowAsync(harness, b, 293, 22, 201, "Bravo-Two", ObservedAt.AddSeconds(4));
        await harness.Service.ReplayMessageAsync("S→C", "iqx", StockUpdate("iqx", (8001, 42), (8002, 43)),
            ObservedAt.AddSeconds(8), connectionId: 21, candidateWindow: a);
        await harness.Service.ReplayMessageAsync("S→C", "iqx", StockUpdate("iqx", (8001, 43), (8002, 42)),
            ObservedAt.AddSeconds(9), connectionId: 22, candidateWindow: b);
        await harness.Service.ReplayMessageAsync("S→C", "kag", CurrentCrush(
            CurrentCrushRow(8002, .75f, CurrentCrushRune(100, 3)),
            CurrentCrushRow(8001, 1.5f, CurrentCrushRune(100, 2))),
            ObservedAt.AddSeconds(10), connectionId: 21, candidateWindow: a);
        await harness.Service.ReplayMessageAsync("S→C", "kag", CurrentCrush(
            CurrentCrushRow(8001, 2f, CurrentCrushRune(100, 4)),
            CurrentCrushRow(8002, .5f, CurrentCrushRune(100, 5))),
            ObservedAt.AddSeconds(11), connectionId: 22, candidateWindow: b);

        harness.Crushes.Should().HaveCount(2);
        AssertCrushedLine(harness.Crushes[0].Lines[0], 43, 8002, 75, 3);
        AssertCrushedLine(harness.Crushes[0].Lines[1], 42, 8001, 150, 2);
        AssertCrushedLine(harness.Crushes[1].Lines[0], 43, 8001, 200, 4);
        AssertCrushedLine(harness.Crushes[1].Lines[1], 42, 8002, 50, 5);
        (await harness.ReadCoefficientsAsync(42, "Draconiros")).Should().ContainSingle().Which.CoefficientPercent.Should().Be(150);
        (await harness.ReadCoefficientsAsync(43, "Draconiros")).Should().ContainSingle().Which.CoefficientPercent.Should().Be(75);
        (await harness.ReadCoefficientsAsync(42, "Tylezia")).Should().ContainSingle().Which.CoefficientPercent.Should().Be(50);
        (await harness.ReadCoefficientsAsync(43, "Tylezia")).Should().ContainSingle().Which.CoefficientPercent.Should().Be(200);
        (await harness.ReadCoefficientsAsync(42)).Should().BeEmpty();
    }
}
