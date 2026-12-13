using System.Text.Json;
using BestCrush.Network.Protocol;
using static Tests.BestCrush.Network.NetworkPayload;

namespace Tests.BestCrush.Network;

public sealed class ProtocolStructuralProjectionTest
{
    private static ProtocolIngressAdapter Read(string projection)
    {
        using var document = JsonDocument.Parse("""
            {"ingress_profile":{"clientBuild":"synthetic-wrapper-profile","messages":{
                "newItems":{"canonical":"irl","projection":
            """ + projection + "}}}}");
        return ProtocolIngressAdapter.Read(document.RootElement);
    }

    private const string ItemProjection = """
        {"1":{"path":[9],"projection":{
          "3":{"path":[2,5]},"4":{"path":[2,6]},"5":{"path":[2,4]},
          "7":{"path":[2,2],"projection":{"5":{"path":[2]},"10":{"path":[8]}}}
        }}}
        """;

    private static byte[] WrappedItem(ulong uid, ulong item, ulong quantity, long effect) => Message(
        Unsigned(1, 63), Bytes(2, Message(Unsigned(4, uid), Unsigned(5, quantity), Unsigned(6, item),
            Bytes(2, Message(Unsigned(2, unchecked((ulong)effect)), Unsigned(8, 125))), Unsigned(77, 999))),
        Unsigned(3, 1));

    private static byte[] CanonicalItem(ulong uid, ulong item, ulong quantity, long effect) =>
        Bytes(1, Message(Unsigned(3, quantity), Unsigned(4, item), Unsigned(5, uid),
            Bytes(7, Message(Unsigned(5, unchecked((ulong)effect)), Unsigned(10, 125)))));

    [Fact]
    public void LiftedItemPropertiesAndEffectsStayInsideTheirOwnRepeatedParent()
    {
        var adapter = Read(ItemProjection);
        var raw = Message(Bytes(9, WrappedItem(11, 100, 2, 55)), Bytes(9, WrappedItem(22, 200, 3, -15)));
        Assert.True(adapter.TryNormalize("newItems", raw, out var key, out var body));
        Assert.Equal("irl", key);
        Assert.Equal(Message(CanonicalItem(11, 100, 2, 55), CanonicalItem(22, 200, 3, -15)), body);
        var rows = ProtoWire.ReadFields(body)!;
        Assert.Equal(2, rows.Count);
        Assert.All(rows, row => Assert.DoesNotContain(ProtoWire.ReadFields(row.Bytes!)!, field => field.Number == 77));
    }

    [Fact]
    public void MultiLevelRepeatedPathsFlattenRowsInOrderWithoutDuplicatingSiblings()
    {
        var adapter = Read("""
            {"2":{"path":[7,8],"projection":{"3":{"path":[1]},"4":{"path":[2]}}}}
            """);
        var raw = Message(Bytes(7, Message(Bytes(8, Message(Unsigned(1, 2), Unsigned(2, 100))),
            Bytes(8, Message(Unsigned(1, 3), Unsigned(2, 200))))),
            Bytes(7, Bytes(8, Message(Unsigned(1, 4), Unsigned(2, 300)))));
        Assert.True(adapter.TryNormalize("newItems", raw, out _, out var body));
        Assert.Equal(Message(Bytes(2, Message(Unsigned(3, 2), Unsigned(4, 100))),
            Bytes(2, Message(Unsigned(3, 3), Unsigned(4, 200))),
            Bytes(2, Message(Unsigned(3, 4), Unsigned(4, 300)))), body);
    }

    [Fact]
    public void EmptySourcePathCanConstructExplicitKnownWrappersFromTheCurrentParent()
    {
        var adapter = Read("""
            {"1":{"path":[],"projection":{"1":{"path":[],"projection":{
                "3":{"path":[2]},"4":{"path":[3]}
            }}}}}
            """);
        var raw = Message(Unsigned(2, 7), Bytes(3, [0x42, 0x6f, 0x62]), Unsigned(9, 999));
        Assert.True(adapter.TryNormalize("newItems", raw, out _, out var body));
        Assert.Equal(Bytes(1, Bytes(1, Message(Unsigned(3, 7), Bytes(4, [0x42, 0x6f, 0x62])))), body);
    }

    [Fact]
    public void ScalarAndOpaquePayloadBytesKeepTheirWireEncoding()
    {
        var adapter = Read("""
            {"1":{"path":[9]},"2":{"path":[8]},"3":{"path":[7]}}
            """);
        // The scalar uses a valid non-minimal encoding. Projection copies its
        // payload rather than interpreting it as a different protobuf scalar.
        var raw = Message([0x48, 0x81, 0x00], Float(8, 1.25f), Bytes(7, [0xff, 0x00, 0x81]));
        Assert.True(adapter.TryNormalize("newItems", raw, out _, out var body));
        Assert.Equal(Message([0x08, 0x81, 0x00], Float(2, 1.25f), Bytes(3, [0xff, 0x00, 0x81])), body);
    }

    [Fact]
    public void NestedFieldsSugarProjectsOnlyExplicitChildren()
    {
        var adapter = Read("""
            {"1":{"path":[9],"fields":{"3":5,"4":{"wire":6,"fields":{"10":8}}}}}
            """);
        var raw = Bytes(9, Message(Unsigned(5, 2), Bytes(6, Message(Unsigned(8, 125), Unsigned(9, 999))), Unsigned(8, 777)));
        Assert.True(adapter.TryNormalize("newItems", raw, out _, out var body));
        Assert.Equal(Bytes(1, Message(Unsigned(3, 2), Bytes(4, Unsigned(10, 125)))), body);
    }

    [Fact]
    public void MalformedLaterRepeatedParentRejectsTheEntireProjection()
    {
        var adapter = Read(ItemProjection);
        var raw = Message(Bytes(9, WrappedItem(11, 100, 2, 55)), Bytes(9, Bytes(2, [0xff])));
        Assert.False(adapter.TryNormalize("newItems", raw, out var key, out var body));
        Assert.Empty(key);
        Assert.Empty(body);
    }

    [Fact]
    public void WrongIntermediateWireTypeAndAllMissingSelectionsDoNotInventPayloads()
    {
        var adapter = Read(ItemProjection);
        Assert.False(adapter.TryNormalize("newItems", Bytes(9, Unsigned(2, 5)), out _, out _));
        Assert.False(adapter.TryNormalize("newItems", Unsigned(8, 999), out _, out _));
    }

    public static IEnumerable<object[]> InvalidProjections()
    {
        yield return ["{\"1\":{\"path\":[]}}"];
        yield return ["{\"1\":{\"path\":[0]}}"];
        yield return ["{\"1\":{\"path\":[1],\"projection\":{},\"fields\":{}}}"];
        yield return ["{\"1\":{\"path\":[1],\"constant\":5}}"];
        yield return ["{\"1\":{\"path\":[1]},\"1\":{\"path\":[2]}}"];
        yield return ["{\"1\":{\"path\":[1,1,1,1,1,1,1,1,1,1,1,1,1,1,1,1,1]}}"];
    }

    [Theory]
    [MemberData(nameof(InvalidProjections))]
    public void InvalidStructuralExpressionsFailWhenTheProfileIsLoaded(string projection)
    {
        Assert.Throws<InvalidDataException>(() => Read(projection));
    }

    [Fact]
    public void PayloadBoundsRejectOversizedInputBeforeParsing()
    {
        using var document = JsonDocument.Parse("{\"1\":{\"path\":[1]}}");
        var projection = ProtocolStructuralProjection.Read(document.RootElement);
        Assert.False(projection.TryApply(new byte[16 * 1024 * 1024 + 1], out var body));
        Assert.Empty(body);
    }
}
