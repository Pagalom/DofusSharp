using BestCrush.Network.Protocol;
using BestCrush.Services;

namespace Tests.BestCrush;

public sealed class EquipmentMarketOfferBookTest
{
    private static readonly DateTime At = new(2026, 12, 7, 12, 0, 0, DateTimeKind.Utc);
    private static MarketOffer Offer(ulong id, ulong price, ulong item = 42) => new(id, item, [price]);

    [Fact]
    public void RepeatedSnapshotsReplaceOffersInsteadOfInventingDepth()
    {
        var book = new EquipmentMarketOfferBook();
        MarketOffer[] snapshot = [Offer(2, 200), Offer(1, 100), Offer(1, 100), Offer(3, 200)];
        book.Observe("Kourial", 42, snapshot, At);
        book.Observe("Kourial", 42, snapshot, At.AddSeconds(1));
        Assert.Equal([100d, 200d, 200d], book.PricesFor("Kourial", 42, At.AddSeconds(2)));
        book.Observe("Kourial", 42, [Offer(4, 350)], At.AddSeconds(3));
        Assert.Equal([350d], book.PricesFor("Kourial", 42, At.AddSeconds(4)));
    }

    [Fact]
    public void ReadCopiesAndServerItemKeysAreIsolated()
    {
        var book = new EquipmentMarketOfferBook();
        book.Observe("Kourial", 42, [Offer(1, 100)], At);
        book.Observe("Tylezia", 42, [Offer(1, 300)], At);
        book.Observe("Kourial", 43, [Offer(1, 900, 43)], At);
        var copy = book.PricesFor("kourial", 42, At);
        copy[0] = 9999;
        Assert.Equal([100d], book.PricesFor("Kourial", 42, At));
        Assert.Equal([300d], book.PricesFor("Tylezia", 42, At));
        Assert.Equal([900d], book.PricesFor("Kourial", 43, At));
    }

    [Fact]
    public void FutureSnapshotsAreNotExposedAndOlderKnownQuotesRetainTheirDate()
    {
        var book = new EquipmentMarketOfferBook();
        book.Observe("Kourial", 42, [Offer(1, 100)], At);
        Assert.Empty(book.PricesFor("Kourial", 42, At.AddSeconds(-1)));
        Assert.Single(book.PricesFor("Kourial", 42, At.AddMinutes(4)));
        Assert.Equal([100d], book.PricesFor("Kourial", 42, At.AddDays(5)));
        Assert.Equal(At, book.SnapshotFor("Kourial", 42, At.AddDays(5))!.ObservedAtUtc);
    }

    [Fact]
    public void OlderPartialConflictingAndStackableSnapshotsDoNotReplaceKnownOffers()
    {
        var book = new EquipmentMarketOfferBook();
        book.Observe("Kourial", 42, [Offer(1, 100)], At);
        book.Observe("Kourial", 42, [Offer(1, 50)], At.AddSeconds(-1));
        book.Observe("Kourial", 42, [], At.AddSeconds(1));
        book.Observe("Kourial", 42, [Offer(1, 10), Offer(1, 20)], At.AddSeconds(2));
        book.Observe("Kourial", 42, [new(1, 42, [1, 10, 100, 1000])], At.AddSeconds(3));
        book.Observe("Kourial", 42, [Offer(1, 10, 43)], At.AddSeconds(4));
        Assert.Equal([100d], book.PricesFor("Kourial", 42, At.AddSeconds(5)));
    }

    [Fact]
    public void InputAndRetainedOfferCountsAreBounded()
    {
        var book = new EquipmentMarketOfferBook();
        book.Observe("Kourial", 42, Enumerable.Range(1, 4097).Select(id => Offer((ulong)id, (ulong)id)).ToArray(), At);
        Assert.Empty(book.PricesFor("Kourial", 42, At));
        book.Observe("Kourial", 42, Enumerable.Range(1, 1024).Select(id => Offer((ulong)id, (ulong)id)).ToArray(), At);
        var known = book.PricesFor("Kourial", 42, At);
        Assert.Equal(512, known.Length);
        Assert.Equal(512d, known[^1]);
        book.Observe("Kourial", 43, [Offer(1, 100, 43)], At.AddSeconds(1));
        Assert.Empty(book.PricesFor("Kourial", 42, At.AddSeconds(1)));
        Assert.Equal([100d], book.PricesFor("Kourial", 43, At.AddSeconds(1)));
    }

    [Fact]
    public void RestartReloadsOnlyTheLastSnapshotAndDoesNotPersistOfferIdentifiers()
    {
        string folder = Path.Combine(Path.GetTempPath(), "offer-book-" + Guid.NewGuid());
        Directory.CreateDirectory(folder);
        try
        {
            string path = Path.Combine(folder, "market.db");
            var first = new EquipmentMarketOfferBook(new GlobalSalesRepository(path));
            first.Observe("Kourial", 42, [Offer(8001, 100), Offer(8002, 200)], At);
            first.Observe("Kourial", 42, [Offer(8003, 300)], At.AddMinutes(1));
            var restarted = new EquipmentMarketOfferBook(new GlobalSalesRepository(path));
            Assert.Empty(restarted.PricesFor("Kourial", 42, At));
            restarted.Observe("Kourial", 42, [Offer(8004, 10)], At);
            Assert.Equal([300d], restarted.PricesFor("Kourial", 42, At.AddDays(1)));
            Assert.Equal(At.AddMinutes(1), restarted.SnapshotFor("Kourial", 42, At.AddDays(1))!.ObservedAtUtc);
            using var db = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={path};Pooling=False");
            db.Open();
            using var command = db.CreateCommand();
            command.CommandText = "SELECT prices_json FROM equipment_market_offer_snapshots";
            Assert.Equal("[300]", command.ExecuteScalar());
        }
        finally { Directory.Delete(folder, true); }
    }

    [Fact]
    public void DiskSnapshotCountIsBoundedAndUpdatingOneItemDoesNotAppendHistory()
    {
        string folder = Path.Combine(Path.GetTempPath(), "offer-book-" + Guid.NewGuid());
        Directory.CreateDirectory(folder);
        try
        {
            string path = Path.Combine(folder, "market.db");
            var book = new EquipmentMarketOfferBook(new GlobalSalesRepository(path));
            for (int item = 1; item <= 260; item++)
                book.Observe("Kourial", item, [Offer(1, (ulong)item, (ulong)item)], At.AddSeconds(item));
            book.Observe("Kourial", 260, [Offer(2, 999, 260)], At.AddSeconds(261));
            using var db = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={path};Pooling=False");
            db.Open();
            using var command = db.CreateCommand();
            command.CommandText = "SELECT COUNT(*) FROM equipment_market_offer_snapshots";
            Assert.Equal(256L, command.ExecuteScalar());
            var restarted = new EquipmentMarketOfferBook(new GlobalSalesRepository(path));
            Assert.Empty(restarted.PricesFor("Kourial", 1, At.AddDays(1)));
            Assert.Equal([999d], restarted.PricesFor("Kourial", 260, At.AddDays(1)));
        }
        finally { Directory.Delete(folder, true); }
    }
}
