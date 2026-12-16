using System.Text;
using BestCrush.Network.Protocol;
using static Tests.BestCrush.Network.NetworkPayload;

namespace Tests.BestCrush.Network;

/// <summary>Synthetic 3.8.4.9 wire fixtures; independent UID/GID/lot values detect field inversions.</summary>
public sealed class Dofus38MarketProtocolTest
{
    private static ProtocolMap Map() => ProtocolMap.Load(Path.Combine(AppContext.BaseDirectory, "NetworkFixtures", "protocol-map.json"));

    private static byte[] Decode(string wire, byte[] raw, string canonical)
    {
        var map = Map();
        Assert.Equal("3.8.4.9", map.IngressAdapter.ClientBuild);
        Assert.True(map.IngressAdapter.TryNormalize(wire, raw, out var key, out var live));
        Assert.Equal(canonical, key);
        return map.NormalizeBody(key, live);
    }

    private static byte[] Offer(ulong uid, ulong item, ulong category, params ulong[] prices) =>
        Message(Unsigned(1, uid), Bytes(2, Packed(prices)), Unsigned(3, category), Unsigned(5, item));

    [Fact]
    public void AshWoodPricesUseTheCurrentMarketKeyOnly()
    {
        var raw = Message(Unsigned(1, 38), Bytes(2, Offer(501, 303, 38, 40, 380, 1000, 44858)), Unsigned(3, 303));
        var market = Assert.IsType<MarketObservation>(SemanticDecoders.TryDecodeJzsStackablePrices(Decode("csrv", raw, "jzs")));
        Assert.Equal(303UL, market.ItemId);
        Assert.Equal(new ulong[] { 40, 380, 1000, 44858 }, Assert.Single(market.Offers).Ladder);
        Assert.False(Map().IngressAdapter.TryNormalize("kjo", raw, out _, out _));
    }

    [Theory]
    [InlineData(2)]
    [InlineData(15)]
    [InlineData(78)]
    public void FullMarketKeepsCatalogueIdDistinctFromOfferIdsAndPreservesAllFourLots(int category)
    {
        var raw = Message(Unsigned(1, (ulong)category), Unsigned(3, 42),
            Bytes(2, Offer(501, 42, (ulong)category, 17, 143, 1253, 10883)),
            Bytes(2, Offer(902, 42, (ulong)category, 19, 157, 1459, 11971)));
        var market = Assert.IsType<MarketObservation>(SemanticDecoders.TryDecodeJzsStackablePrices(Decode("csrv", raw, "jzs")));
        Assert.Equal(42UL, market.ItemId);
        Assert.Equal(new ulong[] { 501, 902 }, market.Offers.Select(x => x.OfferId));
        Assert.All(market.Offers, x => Assert.Equal(42UL, x.ItemId));
        Assert.Equal(new ulong[] { 17, 143, 1253, 10883 }, market.Offers[0].Ladder);
        Assert.Equal(new ulong[] { 19, 157, 1459, 11971 }, market.Offers[1].Ladder);
    }

    [Fact]
    public void EquipmentKeepsTheUnitPriceRatherThanTreatingOtherSlotsAsItsPrice()
    {
        var raw = Message(Unsigned(1, 2), Unsigned(3, 42), Bytes(2, Offer(501, 42, 2, 45, 50, 0, 0)));
        var market = Assert.IsType<MarketObservation>(SemanticDecoders.TryDecodeJzsEquipmentPrices(Decode("csrv", raw, "jzs")));
        Assert.Equal(new ulong[] { 45 }, Assert.Single(market.Offers).Ladder);
    }

    [Fact]
    public void PetMarketKeepsLevelAndExperienceFromTheirStructuredEffects()
    {
        var row = Message(Offer(501, 42, 18, 2000, 0, 0, 0),
            Bytes(4, Message(Unsigned(8, 2821), Bytes(11, Message(Unsigned(4, 18), Unsigned(1, 27))))),
            Bytes(4, Message(Unsigned(8, 2819), Bytes(11, Unsigned(1, 12345)))));
        var raw = Message(Unsigned(1, 18), Unsigned(3, 42), Bytes(2, row));
        var result = Assert.IsType<PetMarketSnapshot>(PetMarketDecoder.Decode(Decode("csrv", raw, "jzs")));
        var pet = Assert.Single(result.Offers);
        Assert.Equal(27, pet.Level);
        Assert.Equal(12345, pet.Experience);
        Assert.Equal(2000, pet.Price);
    }

    [Fact]
    public void SoulMarketKeepsBossAndGroupSeparateAfterTheNewDiceEnvelope()
    {
        var row = Message(Offer(501, 7010, 327, 100, 1000, 10000, 100000),
            Bytes(4, Message(Unsigned(8, 4057), Bytes(11, Message(Unsigned(4, 1), Unsigned(2, 123))))),
            Bytes(4, Message(Unsigned(8, 4058), Bytes(11, Message(Unsigned(4, 5), Unsigned(1, 456))))),
            Bytes(4, Message(Unsigned(8, 70), Unsigned(2, 1))));
        var raw = Message(Unsigned(1, 327), Unsigned(3, 7010), Bytes(2, row));
        var result = Assert.IsType<SoulMarketObservation>(SoulMarketDecoder.Decode(Decode("csrv", raw, "jzs")));
        var soul = Assert.Single(result.Offers);
        Assert.Equal(123, soul.GroupId);
        Assert.Equal(456, soul.BossId);
        Assert.Equal(501, soul.OfferId);
    }

    [Fact]
    public void ARefreshedStackableMarketUsesItemOfferAndCategoryIndependently()
    {
        var raw = Message(Bytes(1, Packed(23, 211, 2003, 19001)), Unsigned(3, 42), Unsigned(4, 501), Unsigned(5, 15));
        var market = Assert.IsType<MarketObservation>(CurrentPurchaseDecoder.DecodeStackableMarket(Decode("csno", raw, "kas")));
        Assert.Equal(42UL, market.ItemId);
        Assert.Equal(501UL, Assert.Single(market.Offers).OfferId);
        Assert.Equal(new ulong[] { 23, 211, 2003, 19001 }, market.Offers[0].Ladder);
    }

    [Fact]
    public void PurchaseRequestKeepsTotalPriceQuantityAndOfferReference()
    {
        var request = CurrentPurchaseDecoder.DecodeRequest(Decode("csnc",
            Message(Unsigned(1, 501), Unsigned(2, 12345), Unsigned(3, 10)), "kbf"));
        Assert.Equal(new PurchaseRequestObservation(12345, 10, 501), request);
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(1, true)]
    public void PurchaseSuccessIsABooleanAndOpaqueIntegersDoNotBecomeAQuantity(int success, bool expected)
    {
        var raw = Message(Unsigned(1, 777), Unsigned(2, (ulong)success), Unsigned(3, 888));
        Assert.Equal(expected, CurrentPurchaseDecoder.DecodeConfirmation(Decode("csnk", raw, CurrentPurchaseDecoder.ConfirmationKey)));
    }

    [Fact]
    public void ListingRequestAndCreatedListingKeepTheirDistinctIdentifiers()
    {
        var request = Assert.IsType<MarketListingRequestObservation>(MarketListingDecoder.DecodeRequest(Decode("csmj",
            Bytes(1, Message(Unsigned(2, 501), Unsigned(3, 10), Unsigned(4, 12345))), "jyq")));
        Assert.Equal(501UL, request.ItemUid);
        Assert.Equal(10UL, request.Quantity);
        Assert.Equal(12345UL, request.Price);
        var created = Assert.IsType<MarketListingCreatedObservation>(MarketListingDecoder.DecodeCreated(Decode("csmh",
            Message(Unsigned(1, 99999), Unsigned(3, 12345), Bytes(5,
                Message(Unsigned(2, 42), Unsigned(3, 10), Unsigned(4, 902)))), "jxt")));
        Assert.Equal(902UL, created.MarketListingUid);
        Assert.Equal(42UL, created.ItemId);
        Assert.Equal(10UL, created.Quantity);
        Assert.Equal(12345UL, created.Price);
    }

    [Fact]
    public void BatchListingIsNeverMistakenForOneArbitrarySingleListing()
    {
        var raw = Message(Bytes(1, Message(Unsigned(2, 501), Unsigned(3, 10), Unsigned(4, 12345))),
            Bytes(1, Message(Unsigned(2, 902), Unsigned(3, 100), Unsigned(4, 54321))));
        Assert.Null(MarketListingDecoder.DecodeRequest(Decode("csmj", raw, "jyq")));
    }

    [Fact]
    public void MeanPricesRemainAvailabilityEvidenceAndDoNotTurnIntoHdvMinima()
    {
        var raw = Message(Bytes(1, Message(Unsigned(1, 42), Unsigned(3, 123), Bytes(2, Encoding.UTF8.GetBytes("metadata")))),
            Bytes(1, Unsigned(1, 43)));
        var result = Assert.IsType<MarketMeanPriceSnapshot>(MarketMeanPriceDecoder.Decode(Decode("crdl", raw, "isr")));
        Assert.Equal(2, result.EntryCount);
        Assert.Equal(new long[] { 42 }, result.WithMeanPrice);
    }

    private static byte[] SalePoint(ulong quantity, ulong price, string date) =>
        Message(Unsigned(1, quantity), Unsigned(2, price), Unsigned(3, 42), Bytes(4, Encoding.UTF8.GetBytes(date)));

    [Fact]
    public void HistoryKeepsDailyMonthlyAndYearlyPeriodsSeparate()
    {
        var request = GlobalMarketHistoryDecoder.DecodeRequest(Decode("crcu", Unsigned(1, 42), "iqp"));
        Assert.Equal(42, request);
        var raw = Message(Bytes(3, SalePoint(5, 110, "2026-12-10T10:00:00Z")),
            Bytes(1, SalePoint(90, 220, "2026-12-08T00:00:00Z")),
            Bytes(2, SalePoint(4000, 330, "2026-07-01T00:00:00Z")));
        var result = Assert.IsType<GlobalMarketHistory>(GlobalMarketHistoryDecoder.DecodeResponse(
            Decode("crdx", raw, "ire"), 42, new DateTimeOffset(2026, 12, 10, 20, 0, 0, TimeSpan.Zero)));
        Assert.Equal(110, Assert.Single(result.Last24Hours).UnitPrice);
        Assert.Equal(5, result.Last24Hours[0].UnitsSold);
        Assert.Equal(220, Assert.Single(result.Last30Days).UnitPrice);
        Assert.Equal(90, result.Last30Days[0].UnitsSold);
    }
}
