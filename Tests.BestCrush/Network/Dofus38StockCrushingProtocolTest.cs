using System.Text;
using BestCrush.Network.Protocol;
using BestCrush.Services;
using static Tests.BestCrush.Network.NetworkPayload;

namespace Tests.BestCrush.Network;

// Synthetic 3.8.4.9 messages based on the verified client field tags. They use
// distinct UIDs, catalogue IDs, quantities and effects to detect crossed parents.
// The production profile is loaded, rather than recreating its mapping in tests.
public sealed class Dofus38StockCrushingProtocolTest
{
    private static ProtocolMap LoadMap() => ProtocolMap.Load(
        Path.Combine(AppContext.BaseDirectory, "NetworkFixtures", "protocol-map.json"));

    private static byte[] Live(string physicalKey, string expectedCanonical, byte[] raw)
    {
        var map = LoadMap();
        Assert.True(map.IngressAdapter.Enabled);
        Assert.Equal("3.8.4.9", map.IngressAdapter.ClientBuild);
        Assert.True(map.IngressAdapter.TryNormalize(physicalKey, raw, out var key, out var body));
        Assert.Equal(expectedCanonical, key);
        return body;
    }

    [Fact]
    public void FullInventoryKeepsEachItemsIdentityQuantityAndSignedEffectsTogether()
    {
        var raw = Message(
            Bytes(1, NewItem(701, 4201, 13, (118, 45), (156, -30))),
            Bytes(1, NewItem(702, 4202, 27, (119, 8), (125, 0))),
            Unsigned(3, 7654321));

        var snapshot = InventoryBankSnapshotDecoder.Decode("irl", Live("crcp", "irl", raw));

        Assert.NotNull(snapshot);
        Assert.Equal("inventory", snapshot.Container);
        Assert.Equal(StockSnapshotCandidateStatus.CompleteCandidate, snapshot.Status);
        Assert.Equal(2, snapshot.Rows.Count);
        AssertStock(snapshot.Rows[0], 701, 4201, 13, (118, 45), (156, -30));
        AssertStock(snapshot.Rows[1], 702, 4202, 27, (119, 8), (125, 0));
    }

    [Fact]
    public void NonEmptyBankAndExplicitBodylessBankRemainDifferentCompleteSnapshots()
    {
        var nonEmpty = InventoryBankSnapshotDecoder.Decode("irp", Live("cree", "irp", Message(
            Bytes(1, NewItem(801, 4301, 31, (118, -4))), Unsigned(3, 8000))));
        Assert.NotNull(nonEmpty);
        Assert.Equal("bank", nonEmpty.Container);
        Assert.Equal(StockSnapshotCandidateStatus.CompleteCandidate, nonEmpty.Status);
        AssertStock(Assert.Single(nonEmpty.Rows), 801, 4301, 31, (118, -4));

        var map = LoadMap();
        var typeOnly = Bytes(1, Encoding.UTF8.GetBytes("type.ankama.com/cree"));
        var frame = AnkamaFrameDecoder.FindAny(typeOnly, map.IngressAdapter.AllowedBodylessKeys);
        Assert.NotNull(frame);
        Assert.Equal("cree", frame.Key);
        var empty = InventoryBankSnapshotDecoder.Decode("irp", Live("cree", "irp", frame.Body));
        Assert.NotNull(empty);
        Assert.Equal(StockSnapshotCandidateStatus.EmptyCandidate, empty.Status);
        Assert.Empty(empty.Rows);
        Assert.False(map.IngressAdapter.TryNormalize("irp", [], out _, out _));
    }

    [Theory]
    [InlineData("crdd", "iqx", 1, "inventory")]
    [InlineData("crdb", "iqy", 2, "inventory")]
    [InlineData("crej", "iqz", 1, "bank")]
    public void AddAndModifyOperationsReconstructTheCanonicalItemEnvelope(
        string physicalKey, string canonical, int wrapper, string container)
    {
        var raw = Bytes(wrapper, NewItem(901, 4401, 17, (118, -9)));

        var mutation = LiveStockProtocol.Decode(canonical, Live(physicalKey, canonical, raw));

        Assert.NotNull(mutation);
        Assert.Equal(container, mutation.Container);
        Assert.Equal(LiveStockOperation.Upsert, mutation.Operation);
        var item = Assert.Single(mutation.Items);
        Assert.Equal(901UL, item.Uid);
        Assert.Equal(4401UL, item.ItemId);
        Assert.Equal(17UL, item.Quantity);
        Assert.Equal(new StockEffectWireCandidate(118, -9), Assert.Single(item.Effects!));
    }

    [Fact]
    public void InventoryQuantityIsAbsoluteAndAnOmittedZeroQuantityDeletesOnlyItsOwnUid()
    {
        var at = new DateTime(2026, 12, 10, 20, 0, 0, DateTimeKind.Utc);
        var book = new LiveStockBook();
        book.Observe("irl", Live("crcp", "irl", Message(
            Bytes(1, NewItem(1001, 4501, 12)), Bytes(1, NewItem(1002, 4502, 50)),
            Unsigned(3, 1))), at);

        var changed = book.Observe("irx", Live("crde", "irx",
            Bytes(2, Message(Unsigned(1, 7), Unsigned(2, 1001)))), at.AddSeconds(1));
        Assert.NotNull(changed);
        Assert.True(changed.Complete);
        Assert.False(changed.Stale);
        Assert.Equal(7UL, changed.Items.Single(item => item.Uid == 1001).Quantity);
        Assert.Equal(50UL, changed.Items.Single(item => item.Uid == 1002).Quantity);

        var deleted = book.Observe("irx", Live("crde", "irx",
            Bytes(2, Unsigned(2, 1001))), at.AddSeconds(2));
        Assert.NotNull(deleted);
        Assert.False(deleted.Stale);
        Assert.Equal(1002UL, Assert.Single(deleted.Items).Uid);
    }

    [Theory]
    [InlineData("crcr", "iqm", "inventory")]
    [InlineData("crdm", "itf", "bank")]
    public void ExplicitRemovalKeepsItsContainerAndUid(string physicalKey, string canonical, string container)
    {
        var mutation = LiveStockProtocol.Decode(canonical, Live(physicalKey, canonical, Unsigned(1, 1101)));

        Assert.NotNull(mutation);
        Assert.Equal(container, mutation.Container);
        Assert.Equal(LiveStockOperation.Remove, mutation.Operation);
        Assert.Equal(1101UL, mutation.Uid);
        Assert.Empty(mutation.Items);
    }

    [Fact]
    public void DuplicateSnapshotUidsCannotBecomeAnAuthoritativeInventory()
    {
        var raw = Message(Bytes(1, NewItem(1201, 4601, 3)),
            Bytes(1, NewItem(1201, 4602, 9)), Unsigned(3, 1));

        var snapshot = InventoryBankSnapshotDecoder.Decode("irl", Live("crcp", "irl", raw));

        Assert.NotNull(snapshot);
        Assert.Equal(StockSnapshotCandidateStatus.Incomplete, snapshot.Status);
    }

    [Fact]
    public void MalformedSecondSnapshotItemRejectsTheWholeIngressMessage()
    {
        var raw = Message(Bytes(1, NewItem(1301, 4701, 3)),
            Bytes(1, Message(Unsigned(1, 63), Bytes(2, [0xff]))), Unsigned(3, 1));

        Assert.False(LoadMap().IngressAdapter.TryNormalize("crcp", raw, out _, out _));
    }

    [Fact]
    public void MultiCrushKeepsEachCoefficientAndRuneListWithItsDestroyedUid()
    {
        var raw = Message(
            Bytes(1, NewCrush(1401, 5.6586f, 5.6542f, (1501, 201), (1502, 17))),
            Bytes(1, NewCrush(1402, .8386f, .8334f, (1503, 3), (1504, 29))));
        var map = LoadMap();
        var body = Live("csmd", "kag", raw);

        var result = SemanticDecoders.TryDecodeCrush(map.NormalizeBody("kag", body));

        Assert.NotNull(result);
        Assert.Equal(2, result.Lines.Count);
        var first = result.Lines[0];
        Assert.Equal(1401UL, first.ItemUid);
        Assert.InRange(first.CoefficientPercent, 565.859f, 565.861f);
        Assert.InRange(first.SecondaryPercent!.Value, 565.419f, 565.421f);
        Assert.Equal(new[] { new RuneDrop(1501, 201), new RuneDrop(1502, 17) }, first.Runes);
        var second = result.Lines[1];
        Assert.Equal(1402UL, second.ItemUid);
        Assert.InRange(second.CoefficientPercent, 83.859f, 83.861f);
        Assert.InRange(second.SecondaryPercent!.Value, 83.339f, 83.341f);
        Assert.Equal(new[] { new RuneDrop(1503, 3), new RuneDrop(1504, 29) }, second.Runes);
    }

    [Fact]
    public void WorkshopDetailFeedsTheLiveEnvelopeAndTheLegacyIdentityDecoderSeparately()
    {
        var raw = Message(Float(1, 13.75f), Unsigned(2, 1),
            Bytes(4, NewItem(1601, 4801, 1, (118, 43), (156, -12))));
        var liveBody = Live("csqa", "kch", raw);

        var workshop = LiveForgemagingProtocol.WorkshopItem(liveBody);

        Assert.NotNull(workshop);
        Assert.Equal(13.75, workshop.Value.Sink);
        Assert.Equal(1601UL, workshop.Value.Item.Uid);
        Assert.Equal(4801L, workshop.Value.Item.ItemId);
        Assert.Equal(1UL, workshop.Value.Item.Quantity);
        Assert.Equal(new[] { new ForgemagingWireEffect(118, 43), new ForgemagingWireEffect(156, -12) },
            workshop.Value.Item.Effects);
        var description = LiveForgemagingProtocol.Child(LiveForgemagingProtocol.Fields(liveBody), 3);
        Assert.Equal(63UL, LiveForgemagingProtocol.Scalar(description, 4));

        var identity = SemanticDecoders.TryDecodeItemDetail(LoadMap().NormalizeBody("kch", liveBody));
        Assert.NotNull(identity);
        Assert.Equal(1601UL, identity.ItemUid);
        Assert.Equal(4801UL, identity.ItemId);
        Assert.Equal(1UL, identity.Quantity);
    }

    private static byte[] NewItem(ulong uid, ulong itemId, ulong quantity,
        params (ulong Code, long Value)[] effects) => Message(
        Unsigned(1, 63),
        Bytes(2, Message(
            Message(effects.Select(effect => Bytes(2, Message(
                Unsigned(2, unchecked((ulong)effect.Value)), Unsigned(8, effect.Code)))).ToArray()),
            Unsigned(4, uid), Unsigned(5, quantity), Unsigned(6, itemId))));

    private static byte[] NewCrush(ulong uid, float coefficient, float secondary,
        params (ulong ItemId, ulong Quantity)[] runes) => Message(
        Message(runes.Select(rune => Bytes(1, Message(
            Unsigned(1, rune.Quantity), Unsigned(2, rune.ItemId), Unsigned(3, 999)))).ToArray()),
        Float(2, coefficient), Bytes(3, Unsigned(1, 999)), Unsigned(4, 999),
        Unsigned(5, uid), Float(6, 123), Float(7, secondary));

    private static void AssertStock(StockItemWireCandidate row, ulong uid, ulong itemId, ulong quantity,
        params (ulong Code, long Value)[] effects)
    {
        Assert.Equal(uid, row.Field5InstanceUidCandidate);
        Assert.Equal(itemId, row.Field4ItemIdCandidate);
        Assert.Equal(quantity, row.Field3QuantityCandidate);
        Assert.Equal(effects.Select(effect => new StockEffectWireCandidate(effect.Code, effect.Value)), row.Effects!);
    }
}
