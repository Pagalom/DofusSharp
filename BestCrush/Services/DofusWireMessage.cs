namespace BestCrush.Services;

internal sealed record DofusWireMessage(
    string Direction,
    string Key,
    byte[] Body,
    DateTime ObservedAtUtc,
    NetworkCaptureLease? CaptureLease,
    long CaptureEpoch,
    TaskCompletionSource<bool>? Completion = null,
    long ConnectionId = 0,
    // Local Windows client association ONLY; never a verified Ankama identity.
    DofusClientWindowKey? CandidateWindow = null,
    // Internal replay tests can supply a synthetic *prevalidated* OS window.
    // Real Npcap messages never set this flag and are always revalidated.
    bool SyntheticWindowForReplay = false)
{
    // Transport bytes are retained only for opted-in diagnostic serialization.
    // Business decoders receive the known canonical protocol key/body instead.
    public string? RawKey { get; init; }
    public byte[]? RawBody { get; init; }
    public bool RawDebugWritten { get; init; }
    public bool IsCanonicalProtocol { get; init; }
}
