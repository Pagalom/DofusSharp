using System.Text.Json;

namespace BestCrush.Network.Protocol;

/// <summary>
/// Explicit protobuf path projection. Every repeated source parent is projected
/// independently; scalar encodings are copied without semantic conversion.
/// </summary>
public sealed class ProtocolStructuralProjection
{
    private const int MaximumDepth = 16;
    private const int MaximumRules = 4096;
    private const int MaximumPayloadBytes = 16 * 1024 * 1024;
    private const int MaximumWorkBytes = 64 * 1024 * 1024;
    private const int MaximumNodes = 65536;
    private const int MaximumFields = 500000;
    private sealed record Rule(int Canonical, int[] Path, IReadOnlyList<Rule>? Children);
    private readonly IReadOnlyList<Rule> _rules;
    private ProtocolStructuralProjection(IReadOnlyList<Rule> rules) => _rules = rules;

    public static ProtocolStructuralProjection Read(JsonElement node)
    {
        int ruleCount = 0;
        return new(ReadRules(node, 0, ref ruleCount, legacyFields: false));
    }

    public bool TryApply(byte[] raw, out byte[] body)
    {
        ArgumentNullException.ThrowIfNull(raw);
        body = [];
        if (raw.Length > MaximumPayloadBytes) return false;
        try
        {
            var context = new Context(raw);
            body = context.Project(new(0, raw.Length), _rules, 0);
            return true;
        }
        catch (ProjectionRejectedException) { return false; }
        catch (OverflowException) { return false; }
    }

    private static IReadOnlyList<Rule> ReadRules(JsonElement node, int depth, ref int count, bool legacyFields)
    {
        if (depth > MaximumDepth || node.ValueKind != JsonValueKind.Object)
            throw Invalid("invalid structural projection scope");
        var result = new List<Rule>();
        var seen = new HashSet<int>();
        foreach (var entry in node.EnumerateObject())
        {
            if (++count > MaximumRules || !int.TryParse(entry.Name, out int canonical) || !FieldNumber(canonical) || !seen.Add(canonical))
                throw Invalid("invalid or duplicate structural projection field");
            int[] path;
            IReadOnlyList<Rule>? children = null;
            if (legacyFields)
            {
                if (entry.Value.ValueKind == JsonValueKind.Number && entry.Value.TryGetInt32(out int wire) && FieldNumber(wire))
                    path = [wire];
                else if (entry.Value.ValueKind == JsonValueKind.Object && entry.Value.TryGetProperty("wire", out var source) &&
                    source.ValueKind == JsonValueKind.Number && source.TryGetInt32(out int nested) && FieldNumber(nested))
                {
                    path = [nested];
                    if (entry.Value.TryGetProperty("fields", out var nestedFields))
                    {
                        var selected = ReadRules(nestedFields, depth + 1, ref count, legacyFields: true);
                        if (selected.Count > 0) children = selected;
                    }
                }
                else throw Invalid("invalid nested field mapping in structural projection");
            }
            else
            {
                if (entry.Value.ValueKind != JsonValueKind.Object || !entry.Value.TryGetProperty("path", out var pathNode) ||
                    pathNode.ValueKind != JsonValueKind.Array || pathNode.GetArrayLength() > MaximumDepth)
                    throw Invalid("structural projection path must be a bounded field-number array");
                foreach (var property in entry.Value.EnumerateObject())
                    if (property.Name is not ("path" or "projection" or "fields")) throw Invalid("unsupported structural projection expression");
                path = pathNode.EnumerateArray().Select(value => value.ValueKind == JsonValueKind.Number &&
                    value.TryGetInt32(out int number) && FieldNumber(number) ? number : throw Invalid("invalid structural projection path field")).ToArray();
                bool hasProjection = entry.Value.TryGetProperty("projection", out var projection);
                bool hasFields = entry.Value.TryGetProperty("fields", out var fields);
                if (hasProjection && hasFields) throw Invalid("a structural projection field cannot also contain a field mapping");
                if (hasProjection) children = ReadRules(projection, depth + 1, ref count, legacyFields: false);
                else if (hasFields)
                {
                    var selected = ReadRules(fields, depth + 1, ref count, legacyFields: true);
                    if (selected.Count > 0) children = selected;
                }
                if (path.Length == 0 && children is not { Count: > 0 })
                    throw Invalid("an empty source path requires an explicit child projection");
            }
            result.Add(new(canonical, path, children));
        }
        return result;
    }

    private static bool FieldNumber(int number) => number is > 0 and <= 536870911;
    private static InvalidDataException Invalid(string reason) => new("protocol-map.json: " + reason + ".");
    private sealed class ProjectionRejectedException : Exception { }
    private readonly record struct Slice(int Offset, int Length);
    private readonly record struct Field(int Number, int WireType, Slice Payload);

    private sealed class Context(byte[] raw)
    {
        private readonly Dictionary<Slice, IReadOnlyList<Field>> _nodes = [];
        private int _fields, _workBytes;

        internal byte[] Project(Slice source, IReadOnlyList<Rule> rules, int depth)
        {
            if (depth > MaximumDepth) throw new ProjectionRejectedException();
            // Validate even an empty projection, without interpreting unselected
            // length-delimited fields as messages or copying their payloads.
            Read(source);
            using var output = new MemoryStream();
            foreach (var rule in rules)
            {
                if (rule.Path.Length == 0)
                {
                    var wrapper = Project(source, rule.Children!, depth + 1);
                    if (wrapper.Length > 0) Write(output, rule.Canonical, wrapper);
                    continue;
                }
                foreach (var field in Select(source, rule.Path, 0, depth))
                {
                    if (rule.Children is { } children)
                    {
                        if (field.WireType != 2) throw new ProjectionRejectedException();
                        var nested = Project(field.Payload, children, depth + rule.Path.Length);
                        // Presence of the selected source message matters even when its
                        // projected repeated list is empty (e.g. a successful empty stable).
                        Write(output, rule.Canonical, nested);
                    }
                    else
                    {
                        Varint(output, ((ulong)rule.Canonical << 3) | (uint)field.WireType);
                        if (field.WireType == 2) Varint(output, (ulong)field.Payload.Length);
                        Append(output, raw.AsSpan(field.Payload.Offset, field.Payload.Length));
                    }
                }
            }
            return output.ToArray();
        }

        private IEnumerable<Field> Select(Slice source, int[] path, int step, int depth)
        {
            if (depth + step > MaximumDepth) throw new ProjectionRejectedException();
            foreach (var field in Read(source))
            {
                if (field.Number != path[step]) continue;
                if (step == path.Length - 1) yield return field;
                else
                {
                    if (field.WireType != 2) throw new ProjectionRejectedException();
                    foreach (var nested in Select(field.Payload, path, step + 1, depth)) yield return nested;
                }
            }
        }

        private IReadOnlyList<Field> Read(Slice source)
        {
            if (_nodes.TryGetValue(source, out var cached)) return cached;
            if (_nodes.Count >= MaximumNodes) throw new ProjectionRejectedException();
            List<Field> fields = [];
            int offset = source.Offset, end = checked(source.Offset + source.Length);
            while (offset < end)
            {
                if (++_fields > MaximumFields) throw new ProjectionRejectedException();
                ulong tag = ReadVarint(ref offset, end);
                if ((tag >> 3) > 536870911 || !FieldNumber((int)(tag >> 3))) throw new ProjectionRejectedException();
                int number = (int)(tag >> 3), type = (int)(tag & 7), start = offset, length;
                switch (type)
                {
                    case 0:
                        ReadVarint(ref offset, end);
                        length = offset - start;
                        break;
                    case 1:
                        length = 8;
                        offset = checked(offset + length);
                        break;
                    case 2:
                        ulong size = ReadVarint(ref offset, end);
                        if (size > MaximumPayloadBytes || size > (ulong)(end - offset)) throw new ProjectionRejectedException();
                        start = offset;
                        length = (int)size;
                        offset += length;
                        break;
                    case 5:
                        length = 4;
                        offset = checked(offset + length);
                        break;
                    default: throw new ProjectionRejectedException();
                }
                if (offset > end) throw new ProjectionRejectedException();
                fields.Add(new(number, type, new(start, length)));
            }
            _nodes.Add(source, fields);
            return fields;
        }

        private ulong ReadVarint(ref int offset, int end)
        {
            ulong result = 0;
            for (int i = 0; i < 10 && offset < end; i++)
            {
                byte value = raw[offset++];
                if (i == 9 && value > 1) throw new ProjectionRejectedException();
                result |= (ulong)(value & 127) << (7 * i);
                if (value < 128) return result;
            }
            throw new ProjectionRejectedException();
        }

        private void Write(MemoryStream output, int field, byte[] payload)
        {
            Varint(output, ((ulong)field << 3) | 2);
            Varint(output, (ulong)payload.Length);
            Append(output, payload);
        }

        private void Varint(MemoryStream output, ulong value)
        {
            Span<byte> bytes = stackalloc byte[10];
            int length = 0;
            while (value >= 128) { bytes[length++] = (byte)((value & 127) | 128); value >>= 7; }
            bytes[length++] = (byte)value;
            Append(output, bytes[..length]);
        }

        private void Append(MemoryStream output, ReadOnlySpan<byte> bytes)
        {
            if (bytes.Length > MaximumPayloadBytes - output.Length || bytes.Length > MaximumWorkBytes - _workBytes)
                throw new ProjectionRejectedException();
            _workBytes += bytes.Length;
            output.Write(bytes);
        }
    }
}
