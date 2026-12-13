using System.Text.Json;
using BestCrush.Services;

namespace Tests.BestCrush.Network;

public sealed class NetworkRawDiagnosticsTest
{
    private static readonly DateTime At = new(2026, 12, 9, 12, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void CanonicalRoutingPreservesTheExactOriginalWireKeyAndBytesInDiagnostics()
    {
        byte[] raw = [0, 255, 1, 128, 9];
        byte[] canonical = [8, 42];
        var original = new DofusWireMessage("S→C", "new-wire", raw, At,
            new("PrivateServer", 11), 7, ConnectionId: 99, CandidateWindow: new(777, 888));
        var normalized = original with
        {
            RawKey = original.Key, RawBody = original.Body, Key = "kch", Body = canonical,
            IsCanonicalProtocol = true, RawDebugWritten = true
        };
        // A later ownership check and lease update retain the transport envelope.
        normalized = normalized with { CandidateWindow = null, CaptureLease = null };
        using var json = JsonDocument.Parse(NetworkDebugWriter.SerializeWireMessage(normalized));
        Assert.Equal("new-wire", json.RootElement.GetProperty("key").GetString());
        Assert.Equal(raw.Length, json.RootElement.GetProperty("bodyLength").GetInt32());
        Assert.Equal(raw, Convert.FromBase64String(json.RootElement.GetProperty("bodyBase64").GetString()!));
        Assert.Equal("kch", normalized.Key);
        Assert.Same(canonical, normalized.Body);
        Assert.True(normalized.RawDebugWritten);
        Assert.True(normalized.IsCanonicalProtocol);
        Assert.Equal(new[] { "bodyBase64", "bodyLength", "direction", "key", "utc" },
            json.RootElement.EnumerateObject().Select(field => field.Name).Order().ToArray());
    }

    [Fact]
    public void LegacyReplayDiagnosticsKeepTheOriginalFiveFieldContractWithoutExtraContext()
    {
        var message = new DofusWireMessage("C→S", "kbf", [8, 1], At,
            new("PrivateServer", 12), 9, ConnectionId: 30, CandidateWindow: new(123, 456));
        using var json = JsonDocument.Parse(NetworkDebugWriter.SerializeWireMessage(message));
        Assert.Equal("kbf", json.RootElement.GetProperty("key").GetString());
        Assert.Equal("C→S", json.RootElement.GetProperty("direction").GetString());
        Assert.Equal(At, json.RootElement.GetProperty("utc").GetDateTime());
        Assert.Equal(message.Body, Convert.FromBase64String(json.RootElement.GetProperty("bodyBase64").GetString()!));
        Assert.False(message.RawDebugWritten);
        Assert.False(message.IsCanonicalProtocol);
        Assert.Equal(5, json.RootElement.EnumerateObject().Count());
    }
}
