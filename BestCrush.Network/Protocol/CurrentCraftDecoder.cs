namespace BestCrush.Network.Protocol;

public sealed record CraftedItemIdentity(long ItemId, ulong ItemUid, ulong Quantity);

/// <summary>Single crafted item from the current shared craft/FM result contract.</summary>
public static class CurrentCraftDecoder
{
    public const string CanonicalKey = "kco";

    public static CraftedItemIdentity? Decode(byte[] body)
    {
        if (body.Length is 0 or > 16384) return null;
        try
        {
            var root = ProtoWire.ReadFields(body);
            // Ingress copies the current result to both fields1 and13. Legacy
            // replay messages have no marker and retain their existing handling.
            if (root is null || Scalar(root, 1) != 2 || Scalar(root, 13) != 2 ||
                root.Any(field => field.Number is not (1 or 2 or 13))) return null;
            var description = Child(root, 2);
            // Presence, including explicitly recorded zero, identifies an FM
            // result in the client. A malformed status is not a craft fallback.
            if (description is null || description.Any(field => field.Number == 3)) return null;
            var item = Child(description, 4);
            return item is not null && Scalar(item, 3) == 1 &&
                Scalar(item, 4) is > 0 and <= int.MaxValue and var id &&
                Scalar(item, 5) is > 0 and var uid
                ? new((long)id, uid, 1) : null;
        }
        catch (Exception error) when (error is OverflowException or ArgumentOutOfRangeException)
        {
            return null;
        }
    }

    private static ulong? Scalar(List<ProtoField> fields, int number) =>
        fields.Where(field => field.Number == number).ToArray() is
            [{ WireType: ProtoWireType.Varint } field] ? field.Varint : null;

    private static List<ProtoField>? Child(List<ProtoField> fields, int number) =>
        fields.Where(field => field.Number == number).ToArray() is
            [{ WireType: ProtoWireType.LengthDelimited, Bytes: { } bytes }]
            ? ProtoWire.ReadFields(bytes) : null;
}
