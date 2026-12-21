using BestCrush.Domain.Models;
using BestCrush.Domain.Services;
using BestCrush.Services;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Tests.BestCrush.Utils;
using static Tests.BestCrush.Utils.EconomicTestData;

namespace Tests.BestCrush;

public sealed class ItemEconomicGraphServiceTest
{
    private static readonly DateTime Start = new(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);

    private static Equipment Recipe()
    {
        var item = new Equipment(1) { Name = "Objet", Level = 100 };
        item.Recipe.Add(new(item, new Resource(2) { Name = "Bois" }, 3));
        return item;
    }

    private static IReadOnlyList<ItemEconomicGraphPoint> Timeline(Equipment? item,
        MarketPriceObservation[] prices, CoefficientObservation[]? coefficients = null,
        MarketPriceSource preferred = MarketPriceSource.InGameAutomatic)
    {
        var market = new MarketPriceService(null!, new TestDataPriorityProvider());
        return ItemEconomicGraphService.BuildHistory(item, MarketObjectType.Equipment, 1,
            Start, Start.AddDays(2), prices, coefficients ?? [], (_, _, _) => preferred,
            preferred, new CraftCostService(market));
    }

    [Fact]
    public void HistoricalCraftCarriesOlderQuotesWithoutReadingFuturePricesAndStopsWhenLotIsWithdrawn()
    {
        var rows = Timeline(Recipe(), [
            Price(2, 1, 10, at: Start.AddDays(-4)),
            Price(1, 1, 100, type: MarketObjectType.Equipment, at: Start.AddDays(-3)),
            Price(2, 1, 40, at: Start.AddDays(1)),
            Price(2, 1, 0, at: Start.AddHours(36), cleared: true),
            Price(2, 1, 999, at: Start.AddDays(3))
        ]);
        Assert.Equal(30, rows[0].Craft);
        Assert.Equal(100, rows[0].Purchase);
        Assert.Equal(120, rows.Single(p => p.AtUtc == Start.AddDays(1)).Craft);
        Assert.Null(rows.Single(p => p.AtUtc == Start.AddHours(36)).Craft);
        Assert.Null(rows[^1].Craft);
        Assert.DoesNotContain(rows, p => p.Craft == 2997 || p.AtUtc > Start.AddDays(2));
    }

    [Fact]
    public void HistoricalEffectiveSourceUsesPreferenceFallbackAndClearMarkers()
    {
        MarketPriceObservation[] prices = [
            Price(2, 1, 10, at: Start.AddDays(-2)),
            Price(2, 1, 20, source: MarketPriceSource.Manual, at: Start.AddDays(-1)),
            Price(2, 1, 0, source: MarketPriceSource.Manual, at: Start.AddHours(12), cleared: true),
            Price(2, 1, 0, at: Start.AddDays(1), cleared: true)
        ];
        var manual = Timeline(Recipe(), prices, preferred: MarketPriceSource.Manual);
        Assert.Equal(60, manual[0].Craft);
        Assert.Equal(30, manual.Single(p => p.AtUtc == Start.AddHours(12)).Craft);
        Assert.Null(manual.Single(p => p.AtUtc == Start.AddDays(1)).Craft);
        var game = Timeline(Recipe(), prices);
        Assert.Equal(30, game[0].Craft);
        Assert.Null(game[^1].Craft);
    }

    [Fact]
    public void MissingHistoryDoesNotInventAHundredPercentCoefficientAndCapturesLatestBatchOrder()
    {
        Assert.All(Timeline(null, []), point => Assert.Null(point.Coefficient));
        CoefficientObservation Coefficient(double percent, int order) => new()
        {
            DofusDbId = 1, ServerName = Server, CoefficientPercent = percent, CaptureOrder = order,
            ObservedAtUtc = Start.AddDays(1), Source = CoefficientSource.InGameAutomatic
        };
        var history = Timeline(null, [], [Coefficient(120, 1), Coefficient(110, 2)]);
        Assert.Null(history[0].Coefficient);
        Assert.Equal(110, history.Single(p => p.AtUtc == Start.AddDays(1)).Coefficient);
    }

    [Fact]
    public void HistoricalSeriesIsBoundedSortedAndRetainsLastEffectiveState()
    {
        var prices = Enumerable.Range(0, 1500).Select(i =>
            Price(1, 1, i + 1, type: MarketObjectType.Equipment, at: Start.AddMinutes(i))).ToArray();
        var rows = Timeline(null, prices);
        Assert.Equal(ItemEconomicGraphService.MaximumHistoryPoints, rows.Count);
        Assert.Equal(rows.OrderBy(p => p.AtUtc), rows);
        Assert.Equal(1500, rows[^1].Purchase);
    }

    [Fact]
    public void DownsamplingPreservesBriefMissingPriceAndRecoveryIntervals()
    {
        var prices = Enumerable.Range(0, 1500).Select(i =>
            Price(1, 1, i + 1, type: MarketObjectType.Equipment, at: Start.AddMinutes(i))).Concat([
                Price(2, 1, 10, at: Start.AddDays(-1)),
                Price(2, 1, 0, at: Start.AddMinutes(501.25), cleared: true),
                Price(2, 1, 20, at: Start.AddMinutes(501.5))]).ToArray();
        var rows = Timeline(Recipe(), prices);
        Assert.True(rows.Count <= ItemEconomicGraphService.MaximumHistoryPoints);
        Assert.Null(rows.Single(p => p.AtUtc == Start.AddMinutes(501.25)).Craft);
        Assert.Equal(60, rows.Single(p => p.AtUtc == Start.AddMinutes(501.5)).Craft);
    }

    [Fact]
    public void TooManyAvailabilityTransitionsShortenTheWindowInsteadOfConnectingAcrossMissingPrices()
    {
        var rows = Timeline(Recipe(), Enumerable.Range(0, 700).Select(i =>
            Price(2, 1, i % 2 == 0 ? 10 : 0, at: Start.AddMinutes(i), cleared: i % 2 != 0)).ToArray());
        Assert.Equal(ItemEconomicGraphService.MaximumHistoryPoints, rows.Count);
        Assert.True(rows[0].AtUtc > Start);
        Assert.Null(rows[^1].Craft);
        Assert.Contains(rows, p => p.Craft == 30);
        Assert.Contains(rows, p => p.Craft is null);
    }

    [Fact]
    public void OfferBookIsUsedOnlyWhenItsMinimumStillMatchesTheEffectiveAutomaticQuote()
    {
        var book = new EquipmentMarketOfferSnapshot(Start, [100, 120]);
        var automatic = Price(1, 1, 100, type: MarketObjectType.Equipment);
        Assert.Same(book, ItemEconomicGraphService.ValidPurchaseOffers(automatic, book));
        Assert.Null(ItemEconomicGraphService.ValidPurchaseOffers(Price(1, 1, 120, type: MarketObjectType.Equipment), book));
        Assert.Null(ItemEconomicGraphService.ValidPurchaseOffers(Price(1, 1, 100, source: MarketPriceSource.Manual, type: MarketObjectType.Equipment), book));
        Assert.Null(ItemEconomicGraphService.ValidPurchaseOffers(Price(1, 1, 0, type: MarketObjectType.Equipment, cleared: true), book));
        Assert.Null(ItemEconomicGraphService.ValidPurchaseOffers(automatic, book with { Prices = [] }));
        Assert.Null(ItemEconomicGraphService.ValidPurchaseOffers(null, book));
    }

    [Fact]
    public void CraftedResourceHistoryUsesTypedRecipeAndCannotFillClearedPricesWithFutureQuotes()
    {
        var market = new MarketPriceService(null!, new TestDataPriorityProvider());
        var rows = ItemEconomicGraphService.BuildHistory(null, MarketObjectType.Resource, 1, Start, Start.AddDays(2), [
            Price(1, 1, 100, at: Start.AddDays(-1)),
            Price(2, 1, 10, at: Start.AddDays(-1)),
            Price(2, 1, 0, at: Start.AddDays(1), cleared: true),
            Price(2, 1, 999, at: Start.AddDays(3))
        ], [], (_, _, _) => MarketPriceSource.InGameAutomatic, MarketPriceSource.InGameAutomatic,
            new CraftCostService(market), [new(2, "Bois", MarketObjectType.Resource, 3, null)], market);
        Assert.Equal(100, rows[0].Purchase);
        Assert.Equal(30, rows[0].Craft);
        Assert.Null(rows.Single(p => p.AtUtc == Start.AddDays(1)).Craft);
        Assert.Null(rows[^1].Craft);
    }

    [Fact]
    public async Task LoadCraftedResourceIncludesCurrentCraftCostHistoricalReconstructionAndDependencies()
    {
        using var database = new TestDatabase();
        var now = DateTime.UtcNow;
        using (var db = database.CreateContext())
        {
            db.MarketPriceObservations.AddRange(
                Price(1, 1, 100, at: now.AddHours(-2)),
                Price(2, 1, 10, at: now.AddDays(-70)),
                Price(2, 1, 20, at: now.AddDays(-1)));
            await db.SaveChangesAsync();
        }
        var services = new ServiceCollection();
        services.AddScoped(_ => database.CreateDbContext());
        services.AddSingleton<IDataPriorityProvider>(new TestDataPriorityProvider { Priority = DataPriority.InGameAutomatic });
        services.AddScoped<MarketPriceService>();
        services.AddScoped<CraftCostService>();
        await using var provider = services.BuildServiceProvider();
        var service = new ItemEconomicGraphService(provider.GetRequiredService<IServiceScopeFactory>());
        var snapshot = await service.LoadAsync(new(Server, MarketObjectType.Resource, 1, "Produit")
        { Recipe = [new(2, "Bois", MarketObjectType.Resource, 3, null)] });
        Assert.Equal(100, snapshot.PurchaseCost);
        Assert.Equal(60, snapshot.CraftCost);
        Assert.Contains(snapshot.History, p => p.Craft == 30);
        Assert.Contains(snapshot.History, p => p.Craft == 60);
        Assert.True(snapshot.HasHistoricalCraftReconstruction);
        Assert.False(snapshot.CanCrush);
        Assert.Null(snapshot.CoefficientPercent);
        Assert.Contains((MarketObjectType.Resource, 2L), snapshot.Dependencies);
    }

    [Fact]
    public async Task ScopedLoadedPriceResolutionUsesTheSameAutomaticOutlierFilterAsNormalMarketReads()
    {
        using var database = new TestDatabase();
        using var db = database.CreateContext();
        var at = DateTime.UtcNow.AddHours(-1);
        MarketPriceObservation[] observations = [Price(2, 1, 156, at: at), Price(2, 10, 1992, at: at),
            Price(2, 100, 24997, at: at), Price(2, 1000, 5000000, at: at)];
        db.MarketPriceObservations.AddRange(observations);
        await db.SaveChangesAsync();
        var market = new MarketPriceService(db, new TestDataPriorityProvider { Priority = DataPriority.InGameAutomatic });
        var normal = await market.GetLatestObservationsForServerAsync(MarketObjectType.Resource, Server,
            excludeUnavailableLots: true);
        var scoped = market.ResolveLoadedObservations(MarketObjectType.Resource, observations,
            new Dictionary<(long, int), MarketPriceSource>());
        Assert.False(scoped.ContainsKey((2, 1000)));
        Assert.Equal(normal.Keys.Order(), scoped.Keys.Order());
        foreach (var key in normal.Keys) Assert.Equal(normal[key].Price, scoped[key].Price);
    }

    [Theory]
    [InlineData(CoefficientSource.InGameAutomatic, 819.22)]
    [InlineData(CoefficientSource.DofocusInitial, 819.22)]
    [InlineData(CoefficientSource.Manual, 921.61)]
    public void GraphAndForecastShareTheSameFirstAttempt(CoefficientSource source, double expected)
    {
        var observation = new CoefficientObservation { DofusDbId=1, ServerName=Server,
            CoefficientPercent=921.61, Source=source, ObservedAtUtc=Start };
        var snapshot = new ItemEconomicGraphSnapshot([], expected - 1, null, 921.61, source, 100, 196, true);
        var points = ItemEconomicGraphService.Project(snapshot, 2);
        Assert.Equal(expected, points[1].Coefficient, 7);
        Assert.Equal(expected, CrushingCoefficient.ForCrush(196, observation), 7);
        Assert.Equal(1, ItemEconomicGraphService.ForecastProfitableCrushes(196, observation,
            points[1].NetRuneValue!.Value, expected - 1, 0, [])!.Value.Count);
        Assert.Equal(921.61, points[0].Coefficient);
    }

    [Fact]
    public void ReciprocalProjectionUsesMeasuredLevelFactorAndKnownOffersThenLastQuote()
    {
        var snapshot = new ItemEconomicGraphSnapshot([], 100, 90, 921.61, CoefficientSource.InGameAutomatic, 100, 196, true)
        { KnownPurchaseOffers = [210, 150] };
        var points = ItemEconomicGraphService.Project(snapshot, 3);
        Assert.Equal(921.61, points[0].Coefficient, 8);
        Assert.Equal(819.22, points[1].Coefficient, 8);
        Assert.Equal(737.3060001953125, points[2].Coefficient, 8);
        Assert.Equal(100, points[0].Purchase);
        Assert.Equal(150, points[1].Purchase);
        Assert.Equal(210, points[2].Purchase);
        Assert.Equal(210, points[3].Purchase);
        Assert.All(points, point => { Assert.Equal(90, point.Craft); Assert.Equal(point.Coefficient, point.NetRuneValue!.Value, 9); });
    }

    [Fact]
    public void MissingRunePricesAllowCoefficientProjectionWithoutInventingRuneValueOrProfitability()
    {
        var snapshot = new ItemEconomicGraphSnapshot([], null, 90, 100, CoefficientSource.Unknown, null, 50, true);
        var points = ItemEconomicGraphService.Project(snapshot, 2);
        Assert.Equal(3, points.Count);
        Assert.All(points, point => { Assert.Null(point.Purchase); Assert.Null(point.NetRuneValue); });
        Assert.Equal(100, points[1].Coefficient);
        Assert.True(points[2].Coefficient < points[1].Coefficient);
        Assert.Empty(ItemEconomicGraphService.Project(snapshot with { CanCrush = false }, 3));
        Assert.Empty(ItemEconomicGraphService.Project(snapshot with { CoefficientPercent = double.NaN }, 3));
    }

    [Fact]
    public async Task LoadUsesSelectedRollSharedNetRuneValuationAndDoesNotSaveUnknownCoefficients()
    {
        using var database = new TestDatabase();
        var now = DateTime.UtcNow;
        using (var db = database.CreateContext())
        {
            var item = Recipe();
            item.Characteristics.Add(new(item, Characteristic.Strength, 10, 20));
            db.Equipments.Add(item);
            db.Runes.Add(new(10) { Name = "Rune Fo", Characteristic = Characteristic.Strength });
            db.Runes.Add(new(11) { Name = "Rune Cha", Characteristic = Characteristic.Chance });
            db.MarketPriceObservations.AddRange(
                Price(11, 1, 100, type: MarketObjectType.Rune, at: now.AddHours(-2)),
                Price(1, 1, 100, type: MarketObjectType.Equipment, at: now.AddHours(-2)),
                Price(2, 1, 10, at: now.AddDays(-70)),
                Price(10, 1, 10, type: MarketObjectType.Rune, at: now.AddHours(-2)));
            await db.SaveChangesAsync();
        }
        var services = new ServiceCollection();
        services.AddScoped(_ => database.CreateDbContext());
        services.AddSingleton<IDataPriorityProvider>(new TestDataPriorityProvider { Priority = DataPriority.InGameAutomatic });
        services.AddScoped<MarketPriceService>();
        services.AddScoped<CraftCostService>();
        services.AddScoped<CoefficientService>();
        services.AddScoped<ForgemagingDataService>();
        services.AddSingleton(Mock.Of<IBestCrushSettingsProvider>());
        await using var provider = services.BuildServiceProvider();
        var service = new ItemEconomicGraphService(provider.GetRequiredService<IServiceScopeFactory>());
        var request = new ItemEconomicGraphRequest(Server, MarketObjectType.Equipment, 1, "Objet", true)
        {
            Roll = [new() { Characteristic = Characteristic.Strength, Minimum = 10, Maximum = 20, Current = 19 },
                    new() { Characteristic = Characteristic.Chance, Minimum = 10, Maximum = 20, Current = 19 }]
        };
        var snapshot = await service.LoadAsync(request);
        Assert.Equal(100, snapshot.PurchaseCost);
        Assert.Equal(30, snapshot.CraftCost);
        Assert.Equal(100, snapshot.CoefficientPercent);
        Assert.Equal(CoefficientSource.Unknown, snapshot.CoefficientSource);
        Assert.True(snapshot.HasHistoricalCraftReconstruction);
        Assert.True(snapshot.CanCrush);
        using (var scope = provider.CreateScope())
        {
            var market = await scope.ServiceProvider.GetRequiredService<ForgemagingDataService>().GetRuneMarketAsync(Server, default);
            var estimate = ForgemagingCrushAssessment.EstimateRoll(100, request.Roll, market.Runes,
                new(100, null) { Source = CoefficientSource.Unknown, ResalePrices = market.ResalePrices });
            Assert.Equal(estimate.Best!.Value, snapshot.NetRuneValueAt100);
            var focus = await service.LoadAsync(request with { Choice = new CrushingFocusChoice(Characteristic.Strength) });
            var standard = await service.LoadAsync(request with { Choice = new CrushingFocusChoice(null) });
            Assert.Equal(estimate.Lines.Single(row => row.Stat == Characteristic.Strength).FocusValue, focus.NetRuneValueAt100);
            Assert.Equal(estimate.StandardTotal, standard.NetRuneValueAt100);
            Assert.NotEqual(snapshot.NetRuneValueAt100, standard.NetRuneValueAt100);
            Assert.NotEqual(standard.NetRuneValueAt100, focus.NetRuneValueAt100);
            Assert.All(snapshot.History, point => Assert.Null(point.Coefficient));
            Assert.Empty(scope.ServiceProvider.GetRequiredService<global::BestCrush.Domain.BestCrushDbContext>().CoefficientObservations);
        }
        Assert.Contains((MarketObjectType.Resource, 2L), snapshot.Dependencies);
        Assert.Contains((MarketObjectType.Rune, 10L), snapshot.Dependencies);
    }
}
