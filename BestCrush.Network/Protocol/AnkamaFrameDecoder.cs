namespace BestCrush.Network.Protocol;

public sealed record AnkamaAny(string TypeUrl, string Key, byte[] Body);

public static class AnkamaFrameDecoder
{
    private const string Prefix = "type.ankama.com/";

    public static AnkamaAny? FindAny(byte[] frame, IReadOnlySet<string>? allowedBodylessKeys = null) =>
        FindAnyRecursive(frame, 0, allowedBodylessKeys);

    private static AnkamaAny? FindAnyRecursive(byte[] data, int depth, IReadOnlySet<string>? allowedBodylessKeys)
    {
        if (depth > 5)
            return null;

        List<ProtoField>? fields = ProtoWire.ReadFields(data);
        if (fields is null)
            return null;

        ProtoField? typeField = fields.FirstOrDefault(f =>
            f.Number == 1 &&
            f.WireType == ProtoWireType.LengthDelimited &&
            f.Bytes is not null &&
            ProtoWire.TryUtf8(f.Bytes) is string s &&
            s.StartsWith(Prefix, StringComparison.Ordinal));

        if (typeField?.Bytes is not null)
        {
            string typeUrl = ProtoWire.TryUtf8(typeField.Bytes)!;
            ProtoField? body = fields.FirstOrDefault(f =>
                f.Number == 2 &&
                f.WireType == ProtoWireType.LengthDelimited &&
                f.Bytes is not null);

            // Observed on 3.7.12.12: a bank with no items and no kamas
            // serializes Any with only its irp type_url. Preserve this exact
            // default-value form; an absent/invalid arbitrary body is not stock.
            string wireKey = typeUrl[Prefix.Length..];
            if (fields.Count == 1 && (allowedBodylessKeys is null ? wireKey == "irp" : allowedBodylessKeys.Contains(wireKey)))
                return new AnkamaAny(typeUrl, wireKey, []);

            if (body?.Bytes is not null)
            {
                string key = typeUrl[Prefix.Length..];
                return new AnkamaAny(typeUrl, key, body.Bytes);
            }
        }

        foreach (ProtoField field in fields)
        {
            if (field.WireType != ProtoWireType.LengthDelimited || field.Bytes is null)
                continue;

            AnkamaAny? nested = FindAnyRecursive(field.Bytes, depth + 1, allowedBodylessKeys);
            if (nested is not null)
                return nested;
        }

        return null;
    }
}
