using System.Text;
using BestCrush.Domain.Models;
using BestCrush.Services;
using static Tests.BestCrush.Network.NetworkPayload;

namespace Tests.BestCrush.Network;

public sealed partial class DofusNetworkRoutingTest
{
    private static byte[] Market38(ulong item, ulong offer, params ulong[] prices) =>
        Message(Unsigned(1, 15), Unsigned(3, item), Bytes(2, Message(
            Unsigned(1, offer), Bytes(2, Packed(prices)), Unsigned(3, 15), Unsigned(5, item))));

    [Fact]
    public async Task RawEquipmentDeltasPersistTheMinimumAcrossJetsOnlyForTheCurrentListing()
    {
        await using var harness = await RoutingHarness.CreateAsync();
        var window = new DofusClientWindowKey(101, 1201);
        int tick = 0;
        async Task Receive(string key, byte[] raw, long connection = 21) =>
            await harness.Service.ReplayMessageAsync("S→C", key, raw, ObservedAt.AddSeconds(tick++),
                connectionId: connection, candidateWindow: window, rawProtocolInput: true);
        byte[] Delta(ulong id, ulong price) => Message(Bytes(1, Packed(price, 0, 0, 0)),
            Bytes(2, Unsigned(2, 118)), Unsigned(3, 42), Unsigned(4, id), Unsigned(5, 15));
        async Task<long> Minimum() =>
            Assert.Single(await harness.ReadCurrentPricesAsync(MarketObjectType.Equipment, 42)).Price;

        await Receive("csrv", Message(Market38(42, 501, 100, 0, 0, 0), Bytes(2, Message(
            Unsigned(1, 502), Bytes(2, Packed(200, 0, 0, 0)), Unsigned(3, 15), Unsigned(5, 42)))));
        Assert.Equal(100, await Minimum());
        await Receive("csno", Delta(501, 300), 22);
        await Receive("csno", Delta(999, 1));
        Assert.Equal(100, await Minimum());
        await Receive("csno", Delta(501, 220));
        Assert.Equal(200, await Minimum());
        await Receive("csno", Delta(502, 250));
        Assert.Equal(220, await Minimum());
        await Receive("csrv", Message(Unsigned(1, 15), Unsigned(3, 43)));
        await Receive("csno", Delta(501, 1));
        Assert.Equal(220, await Minimum());
    }

    [Fact]
    public async Task RawDofus38PricesPassTheIngressOnceBeforeDatabasePersistence()
    {
        await using var harness = await RoutingHarness.CreateAsync();
        await harness.Service.ReplayMessageAsync("S→C", "csrv", Market38(200, 501, 17, 143, 1253, 10883),
            ObservedAt, rawProtocolInput: true);
        var quotes = await harness.ReadCurrentPricesAsync(MarketObjectType.Resource, 200);
        Assert.Equal(new[] { (1, 17L), (10, 143L), (100, 1253L), (1000, 10883L) },
            quotes.OrderBy(x => x.Quantity).Select(x => (x.Quantity, x.Price)));
    }

    [Fact]
    public async Task UnknownPhysicalLegacyCollisionCannotOverwriteAValidDofus38Price()
    {
        await using var harness = await RoutingHarness.CreateAsync();
        await harness.Service.ReplayMessageAsync("S→C", "csrv", Market38(200, 501, 17, 143, 1253, 10883),
            ObservedAt, rawProtocolInput: true);
        await harness.Service.ReplayMessageAsync("S→C", "jzs", JzsMarket(200, 15, JzsOffer(200, 901, 15, 999, 9999, 99999, 999999)),
            ObservedAt.AddSeconds(1), rawProtocolInput: true);
        var quotes = await harness.ReadCurrentPricesAsync(MarketObjectType.Resource, 200);
        Assert.Equal(17, quotes.Single(x => x.Quantity == 1).Price);
        var history = await harness.ReadPricesAsync(MarketObjectType.Resource, 200);
        Assert.Single(history.Where(x => x.Quantity == 1));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RawRosterIsNormalizedBeforeAutomaticServerAttributionAndEconomicWrites(bool matchingId)
    {
        await using var harness = await RoutingHarness.CreateAsync(automaticRouting: true);
        var window = new DofusClientWindowKey(101, 1201);
        const long connection = 21;
        // Separate synthetic rows mirror the observed login structure. A matching name
        // and level alone must never suffice to bind the selected character.
        static byte[] Row(ulong id, string name, ulong level) =>
            Message(Unsigned(1, id), Bytes(2, Message(Unsigned(1, level),
                Bytes(2, Encoding.UTF8.GetBytes(name)), Bytes(5, Unsigned(6, 6)))));
        var roster = Message(Bytes(1, Row(776, "Synthetic-One", 11)), Bytes(1, Row(777, "Synthetic-Two", 199)));
        var selected = Bytes(1, Bytes(2, Row(matchingId ? 777UL : 778UL, "Synthetic-Two", 199)));
        harness.AutomaticAttributions.ObserveSelection(window, harness.Service.CaptureEpochForReplay,
            1021, 295, ObservedAt.AddSeconds(-5));
        await harness.Service.ReplayMessageAsync("S→C", "ctgj", roster, ObservedAt,
            connectionId: connection, candidateWindow: window, rawProtocolInput: true);
        await harness.Service.ReplayMessageAsync("S→C", "ctfu", selected, ObservedAt.AddSeconds(1),
            connectionId: connection, candidateWindow: window, rawProtocolInput: true);
        var diagnostics = harness.AutomaticAttributions.ReadDiagnostics();
        Assert.Equal(1, diagnostics.GameWithSelection);
        Assert.Equal(matchingId ? 1 : 0, diagnostics.Confirmed);
        if (!matchingId)
        {
            Assert.Null(harness.ServerState.GetWindowCaptureLease(window));
            return;
        }
        Assert.Equal("Draconiros", harness.AutomaticAttributions.ForWindow(window)?.ServerName);
        await harness.Service.ReplayMessageAsync("S→C", "csrv", Market38(200, 501, 17, 143, 1253, 10883),
            ObservedAt.AddSeconds(2), connectionId: connection, candidateWindow: window, rawProtocolInput: true);
        Assert.Equal(17, Assert.Single((await harness.ReadPricesAsync(MarketObjectType.Resource, 200, "Draconiros"))
            .Where(x => x.Quantity == 1)).Price);
        Assert.Empty(await harness.ReadPricesAsync(MarketObjectType.Resource, 200, "Kourial"));
    }

    [Fact]
    public async Task RawDofus38MultiCrushKeepsEachUidCoefficientAndRunesAssociated()
    {
        await using var harness = await RoutingHarness.CreateAsync();
        byte[] Item38(ulong uid, ulong id) => Message(Unsigned(1, 63), Bytes(2,
            Message(Unsigned(4, uid), Unsigned(5, 1), Unsigned(6, id))));
        await harness.Service.ReplayMessageAsync("S→C", "csqa", Message(Bytes(4, Item38(8001, 42)), Bytes(4, Item38(8002, 43))),
            ObservedAt, rawProtocolInput: true);
        byte[] Result38(ulong uid, float coefficient, ulong quantity) =>
            Message(Bytes(1, Message(Unsigned(1, quantity), Unsigned(2, 100))),
                Float(2, coefficient), Bytes(3, Unsigned(1, 999)), Unsigned(5, uid), Float(7, coefficient));
        await harness.Service.ReplayMessageAsync("S→C", "csmd", Message(Bytes(1, Result38(8002, 2.5f, 7)),
            Bytes(1, Result38(8001, 1.25f, 3))), ObservedAt.AddSeconds(1), rawProtocolInput: true);
        var crush = Assert.Single(harness.Crushes);
        Assert.Equal(new[] { 43L, 42L }, crush.Lines.Select(x => x.EquipmentDofusDbId));
        Assert.Equal(new[] { 250d, 125d }, crush.Lines.Select(x => x.CoefficientPercent));
        Assert.Equal(new[] { 7, 3 }, crush.Lines.Select(x => Assert.Single(x.Runes).Quantity));
    }

    [Fact]
    public async Task ConflictingUidsInABatchedDescriptionDoNotSeedACrushingIdentity()
    {
        await using var harness = await RoutingHarness.CreateAsync();
        byte[] Item38(ulong id) => Message(Unsigned(1, 63), Bytes(2,
            Message(Unsigned(4, 8001), Unsigned(5, 1), Unsigned(6, id))));
        await harness.Service.ReplayMessageAsync("S→C", "csqa", Message(Bytes(4, Item38(42)), Bytes(4, Item38(43))),
            ObservedAt, rawProtocolInput: true);
        await harness.Service.ReplayMessageAsync("S→C", "csmd", Bytes(1, Message(Unsigned(5, 8001),
            Float(2, 1.25f), Float(7, 1.25f), Bytes(1, Message(Unsigned(1, 3), Unsigned(2, 100))))),
            ObservedAt.AddSeconds(1), rawProtocolInput: true);
        Assert.Empty(harness.Crushes);
    }
}
