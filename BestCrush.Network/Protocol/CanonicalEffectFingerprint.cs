using System.Security.Cryptography;

namespace BestCrush.Network.Protocol;

/// <summary>
/// Keeps legacy effect fingerprints byte-for-byte compatible. The 3.8 ingress
/// marker is transport provenance, not part of a pet power or sale identity.
/// Unknown variants retain their opaque representation; no legacy layout is
/// guessed for them and no field ordering or scalar encoding is rewritten.
/// </summary>
internal static class CanonicalEffectFingerprint
{
    private const int MaximumEffectBytes = 1024;

    internal static bool TryCompute(byte[] effect, out string fingerprint)
    {
        fingerprint = "";
        if (effect.Length is 0 or > MaximumEffectBytes) return false;
        Span<byte> clean = stackalloc byte[MaximumEffectBytes];
        int offset = 0, written = 0, markers = 0, actions = 0;
        ulong marker = 0, action = 0;
        bool validMarker = true, validAction = true;
        while (offset < effect.Length)
        {
            int start = offset;
            if (!ProtoWire.TryReadVarint(effect, ref offset, out ulong tag) || tag == 0 ||
                (tag >> 3) is 0 or > 536870911) return false;
            int number = (int)(tag >> 3), wire = (int)(tag & 7);
            ulong scalar = 0;
            switch (wire)
            {
                case 0:
                    if (!ProtoWire.TryReadVarint(effect, ref offset, out scalar)) return false;
                    break;
                case 1:
                    if (effect.Length - offset < 8) return false;
                    offset += 8;
                    break;
                case 2:
                    if (!ProtoWire.TryReadVarint(effect, ref offset, out ulong length) ||
                        length > (ulong)(effect.Length - offset)) return false;
                    offset += (int)length;
                    break;
                case 5:
                    if (effect.Length - offset < 4) return false;
                    offset += 4;
                    break;
                default: return false;
            }
            if (number == 10)
            {
                actions++;
                action = scalar;
                validAction &= wire == 0;
            }
            if (number == 13)
            {
                markers++;
                marker = scalar;
                validMarker &= wire == 0;
            }
            else
            {
                effect.AsSpan(start, offset - start).CopyTo(clean[written..]);
                written += offset - start;
            }
        }
        if (markers != 0 && (markers != 1 || actions != 1 || !validMarker ||
            !validAction || action == 0 || marker != action)) return false;

        // Without provenance, hashing the original bytes preserves all IDs
        // already recorded by earlier versions, including their wire order.
        fingerprint = Convert.ToHexString(SHA256.HashData(
            markers == 0 ? effect.AsSpan() : clean[..written]));
        return true;
    }
}
