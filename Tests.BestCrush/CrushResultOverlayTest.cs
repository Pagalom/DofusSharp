using System.Net;
using BestCrush.Components.Overlays;
using BestCrush.Domain.Models;
using BestCrush.Domain.Services;
using BestCrush.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Tests.BestCrush.Utils;
using static Tests.BestCrush.Utils.EconomicTestData;

namespace Tests.BestCrush;

public sealed class CrushResultOverlayTest
{
    private static OverlayWorkspaceService Workspace(IServiceProvider provider) =>
        new(provider.GetRequiredService<IServiceScopeFactory>(), new CurrentServerState(), new CurrentDofusClientsState(),
            null!, null!, new MarketDataChangeNotifier(), NullLogger<OverlayWorkspaceService>.Instance);

    private static CrushHistorySessionWriteModel Session(DateTime at)
    {
        CrushHistoryEquipmentWriteModel Copy(int row, int quantity, double coefficient, int fm) =>
            new(42, "Bottes", coefficient, CoefficientSource.InGameAutomatic, row)
            {
                Comparison = new(80, quantity * 98, null, 2, fm, 0, 40,
                    [new CrushRuneComparison("Ancien libellé", 2, quantity) { DofusDbId = 7 }])
                { RecordedAcquisitionCost = row == 1 ? 50 : null, Crafted = row == 2,
                    FmBreakdown = [new CrushFmRuneUse("Rune Ine", ForgemagingOutcome.Neutral, 2, fm, 0) { RuneId = 9 }] }
            };
        return new(Server, at, at, 500, 2, 490, [Copy(2, 3, 125, 6), Copy(1, 2, 130, 4)],
            [new(7, "Rune Fo", 5, 500, [new(5, 10, 1000, true, MarketPriceSource.Manual, at)])]);
    }

    [Fact]
    public void SameEquipmentCopiesKeepTheirOwnRuneCountsCoefficientAndExpenses()
    {
        var cards = CrushOverlayPresentation.Build(Session(DateTime.UtcNow)).Cards;
        Assert.Equal(new[] { "Total", "Bottes #1", "Bottes #2" }, cards.Select(c => c.Title));
        Assert.Equal(490, cards[0].Lines.Single().Total);
        Assert.Equal(196, cards[1].Lines.Single().Total);
        Assert.Equal(294, cards[2].Lines.Single().Total);
        Assert.Equal(4, cards[0].Crush!.Receipt.Count);
        Assert.Equal(2.5, Assert.Single(cards[0].Crush!.Receipt.Lines).UnitPrice);
        Assert.Equal(4, cards[1].Crush!.Receipt.KnownCost);
        Assert.Equal(6, cards[2].Crush!.Receipt.KnownCost);
        Assert.Equal(130, cards[1].Crush!.Coefficient);
        Assert.Equal(125, cards[2].Crush!.Coefficient);
        Assert.Equal(2, cards[1].Lines.Single().Quantity);
        Assert.Equal("Rune Fo", cards[2].Lines.Single().Name);
        Assert.Equal(3, cards[2].Lines.Single().Quantity);
        Assert.Equal("Achat", cards[1].Crush!.CostLabel);
        Assert.Equal("Craft", cards[2].Crush!.CostLabel);
        Assert.Contains("Achat", cards[0].Crush!.CostBreakdown);
        Assert.Contains("Craft", cards[0].Crush!.CostBreakdown);
        Assert.Equal(54, cards[1].Crush!.Price);
        Assert.Equal(46, cards[2].Crush!.Price);
        Assert.Equal(196, cards[1].Crush!.Gain);
        Assert.Equal(294, cards[2].Crush!.Gain);
        Assert.Equal(10, cards[0].Crush!.Tax);
        Assert.Equal(390, cards[0].Crush!.Benefit);
        Assert.Equal(cards[0].Crush!.Benefit, cards.Skip(1).Sum(c => c.Crush!.Benefit));
    }

    [Fact]
    public void LatestPricesAndDatesSurviveDelayedAssessmentAndNeverModifySavedResults()
    {
        using var provider = new ServiceCollection().BuildServiceProvider();
        var data = Workspace(provider);
        var now = DateTime.UtcNow;
        var saved = Session(now.AddDays(-4));
        data.BeginCrush(saved);
        data.PublishCrush(new(false, 0, 0, null, null, 2,
            [new CrushSessionRuneLine("Rune Fo", 5, 1000, [new(5, 1, 200, false, MarketPriceSource.InGameAutomatic, now)])
                { DofusDbId = 7 }], 1000, 2, 980, null), "Bottes", Server);
        data.PublishCrushHistory(saved, show: false);
        var cards = data.Module(WorkspaceOverlayKind.Crush).Cards;
        foreach (var card in cards)
        {
            var line = Assert.Single(card.Lines);
            Assert.Equal(200, line.Unit);
            Assert.Equal(now, line.ObservedAtUtc);
            Assert.Equal(DataFreshness.Fresh, line.CurrentFreshness);
            Assert.Equal(1, line.ReferenceLot);
            Assert.Equal(MarketPriceSource.InGameAutomatic, line.PriceSource);
        }
        Assert.Equal(980, cards[0].Crush!.Gain);
        Assert.Equal(392, cards[1].Crush!.Gain);
        Assert.Equal(588, cards[2].Crush!.Gain);
        Assert.Equal(820, cards[0].Crush!.Difference);
        Assert.Null(cards[0].Crush!.InitialEstimate);
        Assert.True(cards[0].Crush!.LegacyEstimate);
        Assert.Equal(490, saved.DiscountedTotalValue);
        Assert.Equal(500, saved.Runes[0].Value);
        Assert.Equal(MarketPriceSource.Manual, saved.Runes[0].Lots.Single().PriceSource);
    }

    [Fact]
    public void ReplayKeepsStoredLotsAndDoesNotInventMissingPerItemProceeds()
    {
        using var provider = new ServiceCollection().BuildServiceProvider();
        var data = Workspace(provider);
        var at = DateTime.UtcNow.AddHours(-36);
        var history = new CrushHistorySession(Server, at, at, 500, 5, 475);
        history.Equipments.Add(new(history, 1, null, "Coiffe", 100, CoefficientSource.InGameAutomatic, 1));
        history.Equipments.Add(new(history, 2, null, "Cape", 80, CoefficientSource.InGameAutomatic, 2));
        var rune = new CrushHistoryRune(history, 7, null, "Rune Fo", 5, 500);
        rune.Lots.Add(new(rune, 5, 10, 1000, true, MarketPriceSource.Manual, at));
        history.Runes.Add(rune);
        data.RecallCrush(history);
        var cards = data.Module(WorkspaceOverlayKind.Crush).Cards;
        Assert.Equal(475, cards[0].Crush!.Gain);
        Assert.Equal(5, cards[0].Crush!.TaxPercent);
        Assert.Equal(DataFreshness.Aging, cards[0].Lines.Single().CurrentFreshness);
        Assert.Equal(at, cards[0].Lines.Single().ObservedAtUtc);
        Assert.Equal("Cape", cards[2].Title);
        Assert.All(cards.Skip(1), c => { Assert.Empty(c.Lines); Assert.Null(c.Crush!.Gain); });
    }

    [Fact]
    public async Task RankingAndCrushShareTheResolvedLotAndInvalidateTheSameRevision()
    {
        using var database = new TestDatabase();
        await using var db = database.CreateContext();
        var at = DateTime.UtcNow.AddHours(-36);
        db.AddRange(
            Price(7, 1, 100, type: MarketObjectType.Rune, at: at),
            Price(7, 10, 850, MarketPriceSource.Manual, type: MarketObjectType.Rune, at: at),
            Price(7, 100, 1000, MarketPriceSource.Manual, type: MarketObjectType.Rune, at: at),
            Price(7, 100, 0, type: MarketObjectType.Rune, at: at.AddMinutes(1), cleared: true));
        await db.SaveChangesAsync();
        var cache = new MarketPriceReadCache();
        var prices = new MarketPriceService(db, new TestDataPriorityProvider { Priority = DataPriority.Manual }, cache);
        var book = await prices.GetRunePricesAsync(Server);
        Assert.Same(book, await prices.GetRunePricesAsync(Server));
        Assert.DoesNotContain((7L, 100), book.Keys);
        var rune = new Rune(7) { Name = "Rune Fo", Characteristic = Characteristic.Strength };
        var rank = OverlayWorkspaceService.RankRunes([rune], book).Single();
        var valuation = prices.CalculateValue(7, 5, book)!.Value;
        Assert.Same(rank.Quote!.Reference, valuation.UnitValuation!.Reference);
        Assert.Equal(85, rank.UnitPrice);
        Assert.Equal(425, valuation.Value);
        Assert.Equal(DataFreshness.Aging, valuation.Freshness);
        Assert.Equal(MarketPriceSource.Manual, rank.Quote.Reference.Source);
        db.Add(Price(7, 1, 60, type: MarketObjectType.Rune, at: DateTime.UtcNow));
        await db.SaveChangesAsync();
        new MarketDataChangeNotifier(cache).Notify(MarketObjectType.Rune, 7, Server);
        var updated = await prices.GetRunePricesAsync(Server);
        Assert.NotSame(book, updated);
        Assert.Equal(60, OverlayWorkspaceService.RankRunes([rune], updated).Single().UnitPrice);
        Assert.Equal(300, prices.CalculateValue(7, 5, updated)!.Value.Value);
        Assert.Equal(425, prices.CalculateValue(7, 5, book)!.Value.Value);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ConfirmingAnUnchangedAgingRuneResetsItsDateAndSkipsImmediateDuplicates(bool ladder)
    {
        using var database = new TestDatabase();
        await using var db = database.CreateContext();
        db.Add(Price(7, 1, 150, type: MarketObjectType.Rune, at: DateTime.UtcNow.AddMinutes(-31)));
        await db.SaveChangesAsync();
        var prices = new MarketPriceService(db, new TestDataPriorityProvider(), new MarketPriceReadCache());
        async Task<RuneQuote> Read() => RuneMarketRanking.Quote(7, await prices.GetRunePricesAsync(Server))!;
        async Task Scan()
        {
            if (ladder)
                await prices.RecordAutomaticLotSnapshotAsync(MarketObjectType.Rune, 7, Server,
                    new Dictionary<int,long?> { [1] = 150 }, default);
            else
                await prices.AddObservationAsync(MarketObjectType.Rune, 7, Server, 150, 1, MarketPriceSource.InGameAutomatic);
        }
        Assert.Equal(DataFreshness.Aging, (await Read()).Freshness);
        await Scan();
        var updated = await Read();
        Assert.Equal(DataFreshness.Fresh, updated.Freshness);
        await Scan();
        Assert.Same(updated, await Read());
        Assert.Equal(2, db.MarketPriceObservations.Count());
    }

    [Fact]
    public async Task AllRunesRenderAndTheNetSummaryExplainsTheTaxAndCosts()
    {
        using var provider = new ServiceCollection().AddLogging().BuildServiceProvider();
        await using var renderer = new HtmlRenderer(provider, provider.GetRequiredService<ILoggerFactory>());
        var session = Session(DateTime.UtcNow);
        var item = session.Equipments[0];
        var single = session with
        {
            Equipments = [item with { Comparison = item.Comparison! with { Crafted = false } }],
            Runes = Enumerable.Range(1, 17).Select(i => new CrushHistoryRuneWriteModel(i, $"Rune numéro {i}", 1, 100, [])).ToArray(),
            TotalValue = 1700, DiscountedTotalValue = 1666
        };
        Task<string> Render(CrushHistorySessionWriteModel model) => renderer.Dispatcher.InvokeAsync(async () =>
            WebUtility.HtmlDecode((await renderer.RenderComponentAsync<CrushResultView>(
                ParameterView.FromDictionary(new Dictionary<string,object?> { ["Result"] = CrushOverlayPresentation.Build(model) })))
                .ToHtmlString()));
        string html = await Render(single);
        Assert.Contains("Rune numéro 17", html);
        Assert.Equal(17, html.Split("class=\"price-row\"").Length - 1);
        Assert.DoesNotContain("crush-tabs", html);
        Assert.Contains("Gain réel", html);
        Assert.Contains("Taxe HDV 2 %", html);
        Assert.Contains("−34 K", html);
        Assert.Contains("title=\"Craft estimé\"", html);
        Assert.Contains("title=\"FM\"", html);
        Assert.Contains("Historique", html);
        var captured = item.Comparison! with { Initial = new(45, 100, CoefficientSource.Unknown, Characteristic.Wisdom),
            EstimatedFocus = Characteristic.Vitality, FocusEvidence = CrushFocusEvidence.Request };
        var two = await Render(single with { Equipments = [item with { Comparison = captured }] });
        Assert.Contains("Initiale", two);
        Assert.Contains("[100 %] · Sagesse", two);
        Assert.Contains("Recalculée", two);
        Assert.Contains("125 % · Vitalité", two);
        Assert.Contains("45 K", two);
        Assert.Contains("80 K", two);
        var predicted = captured with { Initial = new(50, 130.45, CoefficientSource.InGameAutomatic, Characteristic.Wisdom),
            PredictedCoefficient = new(130.45, CoefficientSource.InGameAutomatic) };
        var rendered = await Render(single with { Equipments = [item with { Comparison = predicted }] });
        Assert.Contains($"~{130.45:0.##} % · Sagesse", rendered);
        Assert.Contains("125 % · Vitalité", rendered);
        var missing = await Render(single with { Equipments = [item with { Comparison = predicted with { Initial = null } }] });
        Assert.Contains($"~{130.45:0.##} %", missing);
        Assert.Contains("125 % · Vitalité", missing);
        string multi = await Render(session);
        Assert.Contains("crush-tabs", multi);
        Assert.Contains("Bottes #1", multi);
        Assert.Contains("Bottes #2", multi);
    }
}
