using System.Text.Json;
using BestCrush.Network.Protocol;
using static Tests.BestCrush.Network.NetworkPayload;

namespace Tests.BestCrush.Network;

public sealed class ProtocolIngressAdapterTest
{
    private static ProtocolIngressAdapter Read(string json)
    {
        using var document = JsonDocument.Parse(json);
        return ProtocolIngressAdapter.Read(document.RootElement);
    }

    [Fact]
    public void MissingProfileKeepsHistoricalKeysAndBytesUnchanged()
    {
        var adapter = Read("{}");
        byte[] raw = [0xff];
        Assert.False(adapter.Enabled);
        Assert.Same(ProtocolIngressAdapter.Empty, adapter);
        Assert.True(adapter.TryNormalize("ksc", raw, out var key, out var body));
        Assert.Equal("ksc", key);
        Assert.Same(raw, body);
    }

    [Fact]
    public void StrictProfileRejectsUnknownWireKeyEvenIfItMatchesAnOldBusinessOpcode()
    {
        var adapter = Read("""
            {"ingress_profile":{"clientBuild":"test-client","messages":{"newRoster":{"canonical":"ksc"}}}}
            """);
        Assert.True(adapter.Enabled);
        Assert.Equal("test-client", adapter.ClientBuild);
        Assert.Contains("ksc", adapter.CanonicalKeys);
        Assert.False(adapter.TryNormalize("ksc", Unsigned(1, 25), out var key, out var body));
        Assert.Empty(key);
        Assert.Empty(body);
    }

    [Fact]
    public void RegisteredIdentityLayoutDoesNotCopyOrMutateTheWireBytes()
    {
        var adapter = Read("""
            {"ingress_profile":{"clientBuild":"test-client","messages":{"newItem":{"canonical":"kch","fields":{}}}}}
            """);
        byte[] raw = Unsigned(4, 25);
        byte[] original = raw.ToArray();
        Assert.True(adapter.TryNormalize("newItem", raw, out var key, out var body));
        Assert.Equal("kch", key);
        Assert.Same(raw, body);
        Assert.Equal(original, raw);
    }

    [Fact]
    public void NestedFieldsBecomeTheKnownLiveSchemaAndRepeatedValuesArePreserved()
    {
        var adapter = Read("""
            {"schema_version":1,"ingress_profile":{"clientBuild":"test-client","messages":{
              "newItems":{"canonical":"iqx","fields":{"2":{"wire":9,"fields":{"3":6,"4":7,"5":8}}}}
            }}}
            """);
        var raw = Message(Bytes(9, Message(Unsigned(6, 2), Unsigned(7, 100), Unsigned(8, 41))),
            Bytes(9, Message(Unsigned(6, 4), Unsigned(7, 200), Unsigned(8, 42))));
        Assert.True(adapter.TryNormalize("newItems", raw, out var key, out var body));
        Assert.Equal("iqx", key);
        Assert.Equal(Message(Bytes(2, Message(Unsigned(3, 2), Unsigned(4, 100), Unsigned(5, 41))),
            Bytes(2, Message(Unsigned(3, 4), Unsigned(4, 200), Unsigned(5, 42)))), body);
        Assert.Equal(2, ProtoWire.ReadFields(body)!.Count);
    }

    [Fact]
    public void DifferentWireFieldsCannotCollapseIntoOneCanonicalTarget()
    {
        var adapter = Read("""
            {"ingress_profile":{"clientBuild":"test-client","messages":{"newRoster":{"canonical":"ksc","fields":{"2":9}}}}}
            """);
        var raw = Message(Bytes(9, Unsigned(1, 42)), Bytes(2, Unsigned(1, 999)));
        Assert.False(adapter.TryNormalize("newRoster", raw, out var key, out var body));
        Assert.Empty(key);
        Assert.Empty(body);
    }

    [Fact]
    public void MalformedOrWrongNestedWireTypeDoesNotReachTheDecoders()
    {
        var adapter = Read("""
            {"ingress_profile":{"clientBuild":"test-client","messages":{"newRoster":{"canonical":"ksc","fields":{"2":{"wire":9,"fields":{"4":5}}}}}}}
            """);
        Assert.False(adapter.TryNormalize("newRoster", [0xff], out _, out _));
        Assert.False(adapter.TryNormalize("newRoster", Unsigned(9, 5), out _, out _));
        Assert.False(adapter.TryNormalize("newRoster", Bytes(9, [0xff]), out _, out _));
    }

    [Fact]
    public void EmptyBankRequiresItsExplicitProfileAllowlistEvenWhenFieldsAreIdentity()
    {
        var denied = Read("""
            {"ingress_profile":{"clientBuild":"test-client","messages":{"newBank":{"canonical":"irp","fields":{}}}}}
            """);
        Assert.False(denied.TryNormalize("newBank", [], out _, out _));
        var allowed = Read("""
            {"ingress_profile":{"clientBuild":"test-client","messages":{"newBank":{"canonical":"irp","fields":{}}},"allow_bodyless":["newBank"]}}
            """);
        Assert.Contains("newBank", allowed.AllowedBodylessKeys);
        Assert.True(allowed.TryNormalize("newBank", [], out var key, out var body));
        Assert.Equal("irp", key);
        Assert.Empty(body);
        Assert.False(allowed.TryNormalize("irp", [], out _, out _));
    }

    [Fact]
    public void ExplicitEmptyNonBankSchemaCanRepresentARegisteredControlMessage()
    {
        var adapter = Read("""
            {"ingress_profile":{"clientBuild":"test-client","messages":{"newClose":{"canonical":"kbr","fields":{}}}}}
            """);
        Assert.True(adapter.TryNormalize("newClose", [], out var key, out var body));
        Assert.Equal("kbr", key);
        Assert.Empty(body);
    }

    public static IEnumerable<object[]> InvalidProfiles()
    {
        yield return ["[]"];
        yield return ["{\"ingress_profile\":null}"];
        yield return ["{\"ingress_profile\":{\"clientBuild\":\"test-client\",\"messages\":{}}}"];
        yield return ["{\"ingress_profile\":{\"messages\":{\"new\":{\"canonical\":\"ksc\"}}}}"];
        yield return ["{\"ingress_profile\":{\"clientBuild\":\"test-client\",\"messages\":{\"bad key\":{\"canonical\":\"ksc\"}}}}"];
        yield return ["{\"ingress_profile\":{\"clientBuild\":\"test-client\",\"messages\":{\"new\":{\"canonical\":\"ksc\",\"fields\":{\"2\":9,\"2\":10}}}}}"];
        yield return ["{\"ingress_profile\":{\"clientBuild\":\"test-client\",\"messages\":{\"new\":{\"canonical\":\"ksc\",\"fields\":{\"2\":9,\"3\":9}}}}}"];
        yield return ["{\"ingress_profile\":{\"clientBuild\":\"test-client\",\"messages\":{\"new\":{\"canonical\":\"ksc\"}},\"allow_bodyless\":[\"new\"]}}"];
        yield return ["{\"ingress_profile\":{\"clientBuild\":\"test-client\",\"messages\":{\"new\":{\"canonical\":\"irp\"}},\"allow_bodyless\":[\"missing\"]}}"];
    }

    [Theory]
    [MemberData(nameof(InvalidProfiles))]
    public void MalformedProfileFailsAtLoadRatherThanPartiallyEnablingRouting(string json)
    {
        Assert.Throws<InvalidDataException>(() => Read(json));
    }
}
