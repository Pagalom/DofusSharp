namespace BestCrush.Network.Protocol;

/// <summary>Current HDV purchase messages, verified against a single-item equipment purchase.</summary>
public static class CurrentPurchaseDecoder
{
    // The new client exposes a success result without an interpreted offer UID.
    // Keep this contract separate from legacy UID-bearing receipt messages.
    public const string ConfirmationKey = "purchase_confirmation";

    public static bool? DecodeConfirmation(byte[] body)
    {
        if (body.Length > 128) return null;
        try
        {
            var fields = ProtoWire.ReadFields(body);
            if (fields is null || fields.Any(field =>
                    field.Number is < 1 or > 3 || field.WireType != ProtoWireType.Varint) ||
                fields.GroupBy(field => field.Number).Any(group => group.Count() != 1))
                return null;
            var success = fields.SingleOrDefault(field => field.Number == 1);
            // Protobuf omits a false boolean. The other two integers are opaque:
            // neither is used as an offer UID, item ID or purchased quantity.
            return success is null ? false : success.Varint switch
            {
                0 => false,
                1 => true,
                _ => null
            };
        }
        catch (Exception error) when (error is OverflowException or ArgumentOutOfRangeException)
        {
            return null;
        }
    }

    public static PurchaseRequestObservation? DecodeRequest(byte[] body)
    {
        var fields = ProtoWire.ReadFields(body);
        return Scalar(fields, 1) is > 0 and var quantity && Scalar(fields, 3) is > 0 and var offer &&
            Scalar(fields, 5) is > 0 and var price ? new(price, quantity, offer) : null;
    }

    public static PurchaseOfferObservation? DecodeOffer(byte[] body)
    {
        var fields = ProtoWire.ReadFields(body);
        return Scalar(fields, 2) is > 0 and var item && Scalar(fields, 4) is > 0 and var offer
            ? new(item, offer, [], []) : null;
    }

    /// <summary>
    /// Public lot minima refreshed after a purchase or a listing. This is not
    /// the player's requested listing price or a completed-sale receipt.
    /// The caller must resolve the item as a catalogue rune/resource.
    /// </summary>
    public static MarketObservation? DecodeStackableMarket(byte[] body)
    {
        var row = DecodeMarketRow(body, allowEffects: false);
        return row is null ? null : new(row.ItemId, [row]);
    }

    // A quoted offer may include effects. Only the exact offer and lot are usable
    // for matching a purchase. Do not write this as a public minimum.
    public static MarketOffer? DecodePurchaseLadder(byte[] body) => DecodeMarketRow(body, allowEffects: true);

    // One equipment jet, never a market-wide minimum. Its optional effects
    // are repeated field 5 after ingress normalization.
    public static MarketOffer? DecodeEquipmentOffer(byte[] body)
    {
        var row = DecodeMarketRow(body, allowEffects: true);
        return row?.Ladder is [> 0, 0, 0, 0]
            ? new(row.OfferId, row.ItemId, [row.Ladder[0]]) : null;
    }

    private static MarketOffer? DecodeMarketRow(byte[] body, bool allowEffects)
    {
        if (body.Length == 0 || body.Length > (allowEffects ? 16384 : 128)) return null;
        var fields = ProtoWire.ReadFields(body);
        if (fields is null || fields.Any(field => field.Number is < 1 or > 4 &&
                !(allowEffects && field.Number == 5 && field.WireType == ProtoWireType.LengthDelimited)) ||
            Scalar(fields, 2) is not (> 0 and <= int.MaxValue and var item) ||
            Scalar(fields, 3) is not (> 0 and <= int.MaxValue) ||
            Scalar(fields, 4) is not (> 0 and var offer)) return null;
        var prices = fields.Where(field => field.Number == 1).ToArray();
        if (prices is not [{ WireType: ProtoWireType.LengthDelimited, Bytes: { } packed }]) return null;
        var ladder = ProtoWire.ReadPackedVarints(packed);
        if (ladder is not { Count: 4 } || ladder.Any(price => price > long.MaxValue) ||
            !ladder.Any(price => price > 0)) return null;
        return new(offer, item, ladder);
    }

    public static PurchaseReceiptObservation? DecodeReceipt(byte[] body)
    {
        var fields = ProtoWire.ReadFields(body);
        return Scalar(fields, 2) is > 0 and var offer && Scalar(fields, 3) is > 0 and var quantity
            ? new(quantity, offer) : null;
    }

    private static ulong? Scalar(List<ProtoField>? fields, int number)
    {
        var matching = fields?.Where(field => field.Number == number).Take(2).ToArray();
        return matching is [{ WireType: ProtoWireType.Varint } field] ? field.Varint : null;
    }
}
