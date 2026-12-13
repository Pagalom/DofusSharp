using System.Collections.Frozen;
using System.Text.Json;

namespace BestCrush.Network.Protocol;

/// <summary>
/// Translates an explicitly selected client profile to the known live routing
/// schema, before stock, character, profession and workshop consumers see it.
/// The separate semantic decoder normalizer still runs downstream.
/// </summary>
public sealed class ProtocolIngressAdapter
{
    private const int MaximumKeyLength = 128;
    private sealed record FieldRule(int Canonical, Scope? Children);
    private sealed record Scope(IReadOnlyDictionary<int, FieldRule> ByWire);
    private sealed record MessageRule(string Canonical, Scope Fields, bool ExplicitEmptySchema, ProtocolStructuralProjection? Projection = null);

    private readonly IReadOnlyDictionary<string, MessageRule> _messages;
    private readonly ProtocolWireNormalizer _normalizer;

    private ProtocolIngressAdapter(bool enabled, string? clientBuild,
        IReadOnlyDictionary<string, MessageRule> messages, IReadOnlySet<string> allowedBodyless,
        ProtocolWireNormalizer normalizer)
    {
        Enabled = enabled;
        ClientBuild = clientBuild;
        _messages = messages;
        AllowedBodylessKeys = allowedBodyless;
        CanonicalKeys = messages.Values.Select(message => message.Canonical).ToFrozenSet(StringComparer.Ordinal);
        _normalizer = normalizer;
    }

    public static ProtocolIngressAdapter Empty { get; } = new(false, null,
        new Dictionary<string, MessageRule>(StringComparer.Ordinal).ToFrozenDictionary(StringComparer.Ordinal),
        Array.Empty<string>().ToFrozenSet(StringComparer.Ordinal), ProtocolWireNormalizer.Empty);

    public bool Enabled { get; }
    public string? ClientBuild { get; }
    public IReadOnlySet<string> AllowedBodylessKeys { get; }
    public IReadOnlySet<string> CanonicalKeys { get; }

    public static ProtocolIngressAdapter Read(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object)
            throw Invalid("the protocol root must be an object");
        if (!root.TryGetProperty("ingress_profile", out var profile)) return Empty;
        if (profile.ValueKind != JsonValueKind.Object)
            throw Invalid("ingress_profile must be an object");
        if (root.TryGetProperty("schema_version", out var version) &&
            (version.ValueKind != JsonValueKind.Number || !version.TryGetInt32(out int schemaVersion) || schemaVersion != 1))
            throw Invalid("unsupported schema_version (expected 1)");
        if (!profile.TryGetProperty("clientBuild", out var client) || client.ValueKind != JsonValueKind.String ||
            client.GetString() is not { } clientBuild || string.IsNullOrWhiteSpace(clientBuild) || clientBuild.Length > MaximumKeyLength)
            throw Invalid("ingress_profile.clientBuild must be a nonempty bounded string");
        if (!profile.TryGetProperty("messages", out var entries) || entries.ValueKind != JsonValueKind.Object)
            throw Invalid("ingress_profile.messages must be an object");

        var messages = new Dictionary<string, MessageRule>(StringComparer.Ordinal);
        var layouts = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var entry in entries.EnumerateObject())
        {
            if (!ValidKey(entry.Name) || entry.Value.ValueKind != JsonValueKind.Object ||
                !entry.Value.TryGetProperty("canonical", out var canonicalNode) || canonicalNode.ValueKind != JsonValueKind.String ||
                canonicalNode.GetString() is not { } canonical || !ValidKey(canonical))
                throw Invalid("invalid message alias or canonical key");
            bool explicitFields = entry.Value.TryGetProperty("fields", out var fields);
            bool explicitProjection = entry.Value.TryGetProperty("projection", out var projectedFields);
            if (explicitFields && explicitProjection) throw Invalid("a message cannot contain both fields and projection");
            var projection = explicitProjection ? ProtocolStructuralProjection.Read(projectedFields) : null;
            Scope scope = explicitFields ? ReadScope(fields, 0) : new(new Dictionary<int, FieldRule>());
            bool emptySchema = explicitFields && !fields.EnumerateObject().Any();
            if (!messages.TryAdd(entry.Name, new(canonical, scope, emptySchema, projection)))
                throw Invalid("duplicate message alias");
            if (explicitFields) layouts.Add(entry.Name, fields.Clone());
        }
        if (messages.Count == 0) throw Invalid("ingress_profile.messages must contain an explicit alias");

        var allowedBodyless = new HashSet<string>(StringComparer.Ordinal);
        if (profile.TryGetProperty("allow_bodyless", out var bodyless))
        {
            if (bodyless.ValueKind != JsonValueKind.Array) throw Invalid("allow_bodyless must be an array");
            foreach (var entry in bodyless.EnumerateArray())
            {
                if (entry.ValueKind != JsonValueKind.String || entry.GetString() is not { } key ||
                    !messages.TryGetValue(key, out var message) || message.Canonical != "irp" || !allowedBodyless.Add(key))
                    throw Invalid("bodyless aliases must be distinct registered bank snapshot messages");
            }
        }

        using var normalizedProfile = JsonDocument.Parse(JsonSerializer.SerializeToUtf8Bytes(new
        {
            schema_version = 1,
            field_mappings = layouts
        }));
        var normalizer = ProtocolWireNormalizer.Read(normalizedProfile.RootElement,
            key => messages.ContainsKey(key) ? key : null);
        return new(true, clientBuild, messages.ToFrozenDictionary(StringComparer.Ordinal),
            allowedBodyless.ToFrozenSet(StringComparer.Ordinal), normalizer);
    }

    public bool TryNormalize(string wireKey, byte[] raw, out string canonicalKey, out byte[] body)
    {
        ArgumentNullException.ThrowIfNull(raw);
        if (!Enabled)
        {
            canonicalKey = wireKey;
            body = raw;
            return true;
        }
        canonicalKey = "";
        body = [];
        if (!ValidKey(wireKey) || !_messages.TryGetValue(wireKey, out var message)) return false;
        if (raw.Length == 0)
        {
            if (message.Canonical == "irp" ? !AllowedBodylessKeys.Contains(wireKey) : !message.ExplicitEmptySchema)
                return false;
            canonicalKey = message.Canonical;
            body = raw;
            return true;
        }
        try
        {
            byte[] rewritten;
            if (message.Projection is { } projection)
            {
                if (!projection.TryApply(raw, out rewritten)) return false;
            }
            else
            {
                if (!ValidateTargets(raw, message.Fields, 0)) return false;
                rewritten = _normalizer.Normalize(wireKey, raw);
            }
            if (rewritten.Length == 0) return false;
            canonicalKey = message.Canonical;
            body = rewritten;
            return true;
        }
        catch (OverflowException) { return false; }
    }

    private static bool ValidKey(string key) => !string.IsNullOrEmpty(key) && key.Length <= MaximumKeyLength &&
        key.All(character => char.IsAsciiLetterOrDigit(character) || character is '_' or '-' or '.');

    private static Scope ReadScope(JsonElement node, int depth)
    {
        if (depth > 8 || node.ValueKind != JsonValueKind.Object) throw Invalid("invalid field mapping scope");
        var fields = new Dictionary<int, FieldRule>();
        var canonicalNumbers = new HashSet<int>();
        foreach (var entry in node.EnumerateObject())
        {
            if (!int.TryParse(entry.Name, out int canonical) || canonical is <= 0 or > 536870911 || !canonicalNumbers.Add(canonical))
                throw Invalid("invalid or duplicate canonical field number");
            int wire;
            Scope? children = null;
            if (entry.Value.ValueKind == JsonValueKind.Number && entry.Value.TryGetInt32(out int scalar)) wire = scalar;
            else if (entry.Value.ValueKind == JsonValueKind.Object && entry.Value.TryGetProperty("wire", out var source) &&
                source.ValueKind == JsonValueKind.Number && source.TryGetInt32(out int nested))
            {
                wire = nested;
                if (entry.Value.TryGetProperty("fields", out var nestedFields)) children = ReadScope(nestedFields, depth + 1);
            }
            else throw Invalid("invalid field mapping");
            if (wire is <= 0 or > 536870911 || !fields.TryAdd(wire, new(canonical, children)))
                throw Invalid("invalid or duplicate wire field number");
        }
        return new(fields);
    }

    private static bool ValidateTargets(byte[] bytes, Scope scope, int depth)
    {
        if (depth > 8 || ProtoWire.ReadFields(bytes) is not { } fields) return false;
        var sourcesByTarget = new Dictionary<int, int>();
        foreach (var field in fields)
        {
            scope.ByWire.TryGetValue(field.Number, out var rule);
            int target = rule?.Canonical ?? field.Number;
            if (sourcesByTarget.TryGetValue(target, out int previous) && previous != field.Number) return false;
            sourcesByTarget[target] = field.Number;
            if (rule?.Children is { } children &&
                (field.WireType != ProtoWireType.LengthDelimited || field.Bytes is null || !ValidateTargets(field.Bytes, children, depth + 1)))
                return false;
        }
        return true;
    }

    private static InvalidDataException Invalid(string reason) => new("protocol-map.json: " + reason + ".");
}
