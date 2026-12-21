using BestCrush.Domain;
using BestCrush.Domain.Models;
using BestCrush.Domain.Services;
using BestCrush.Network.Protocol;
using BestCrush.Services;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;

namespace Tests.BestCrush;

public sealed class CrushOperationComparisonTest
{
    [Fact]
    public void BatchUsesIndependentSequencesWithoutConsultingTheActualResult()
    {
        var prior = new CoefficientObservation { DofusDbId=42, ServerName="A",
            CoefficientPercent=921.61, Source=CoefficientSource.InGameAutomatic, ObservedAtUtc=DateTime.UtcNow };
        var line = new NetworkCrushResultLine(42, 700, []) { PriorCoefficient = prior };
        var batch = CrushOperationAssessment.PrepareBatch([
            line, new(777, 200, []) { Initial = new(2000, 123, CoefficientSource.Manual, null) },
            line with { CoefficientPercent = 650 },
            line with { Initial = new(8192.2, 819.22, CoefficientSource.InGameAutomatic, null) }]);
        Assert.Equal(new[]{1,1,2,3}, batch.Select(l=>l.Iteration));
        Assert.Equal(819.22, CrushOperationAssessment.Prediction(batch[0],196)!.Percent, 6);
        Assert.Equal(123, CrushOperationAssessment.Prediction(batch[1],196)!.Percent);
        Assert.Equal(737.306, CrushOperationAssessment.Prediction(batch[2],196)!.Percent, 5);
        var third = CrushOperationAssessment.InitialQuote(batch[3], 196)!;
        Assert.Equal(1/(1/921.61+3*.00013561565258998634), third.CoefficientPercent, 6);
        Assert.Equal(third.CoefficientPercent * 10, third.Value, 6);
        Assert.Equal(921.61, prior.CoefficientPercent);
        Assert.Equal(650, batch[2].CoefficientPercent);
    }

    [Fact]
    public void RealFocusUsesNativeBoundsAndNeverReplacesTheInitialEstimate()
    {
        using var database = new Utils.TestDatabase();
        using var db = database.CreateContext();
        var prices = new MarketPriceService(db, new Utils.TestDataPriorityProvider());
        var hat = new Equipment(8334) { Level = 22 };
        hat.Characteristics = [new(hat, Characteristic.Pods, 101, 150),
            new(hat, Characteristic.Wisdom, 7, 10), new(hat, Characteristic.Vitality, 26, 35)];
        var effects = new Dictionary<ulong, ForgemagingEffectDefinition> {
            [118] = new(118, Characteristic.Strength, 1), [125] = new(125, Characteristic.Vitality, 1),
            [124] = new(124, Characteristic.Wisdom, 1), [158] = new(158, Characteristic.Pods, 1) };
        var line = new NetworkCrushResultLine(8334, 212.3319854736328, [new(1523,30)]) {
            ObservedItem = new(42,8334,1,[new(118,2),new(125,33),new(124,9),new(158,108)]),
            PriorCoefficient = CrushingCoefficient.Resolve(null, 8334, "A") };
        var roll = CrushOperationAssessment.ResolveRoll(line, hat, null, effects, DateTime.UtcNow)!;
        Assert.Equal(35, roll.Single(l => l.Characteristic == Characteristic.Vitality).Maximum);
        Assert.False(roll.Single(l => l.Characteristic == Characteristic.Strength).IsNative);
        ForgemagingRune[] market = [new(1519,"Rune Fo",Characteristic.Strength,1,35),
            new(1521,"Rune Sa",Characteristic.Wisdom,1,269.1), new(7443,"Rune Pod",Characteristic.Pods,10,39.888),
            new(1523,"Rune Vi",Characteristic.Vitality,5,369.876)];
        var quotes = Utils.EconomicTestData.Prices(market.Select(r => Utils.EconomicTestData.Price(
            r.Id, 1000, (long)Math.Round(r.UnitPrice!.Value * 1000), type: MarketObjectType.Rune)).ToArray());
        CrushEquipmentComparison Compare(NetworkCrushResultLine input) =>
            CrushOperationAssessment.Compare(input,22,roll,[],market,quotes,prices,null,effects);
        var focused = Compare(line with { FocusEffect = 125 });
        Assert.Equal(5045, Math.Round(focused.Initial!.Value));
        Assert.Equal(CoefficientSource.Unknown, focused.Initial.Source);
        Assert.Equal(Characteristic.Vitality, focused.EstimatedFocus);
        Assert.Equal(10712.10, focused.EstimatedValue!.Value, 2);
        Assert.Equal(29.552, Assert.Single(focused.Runes).Estimated!.Value, 3);
        Assert.Equal(10874.35, focused.ObtainedValue!.Value, 2);
        Assert.Equal(162.26, focused.Difference!.Value, 2);
        var previous = new CoefficientObservation { DofusDbId=8334, ServerName="A",
            CoefficientPercent=300, Source=CoefficientSource.InGameAutomatic, ObservedAtUtc=DateTime.UtcNow };
        var projected = Compare(line with { PriorCoefficient = previous, FocusEffect = 125 });
        double predicted = 1/(1d/300 + .0000007022*26);
        Assert.Equal(predicted, projected.PredictedCoefficient!.Percent, 8);
        Assert.Equal(predicted, projected.Initial!.CoefficientPercent, 8);
        Assert.Equal(focused.Initial.Value * predicted / 100, projected.Initial.Value, 6);
        Assert.Equal(focused.EstimatedValue, projected.EstimatedValue);
        Assert.Equal(focused.ObtainedValue, projected.ObtainedValue);
        var unfocused = Compare(line with { FocusEffect = 0 });
        Assert.Equal(focused.Initial, unfocused.Initial);
        Assert.Equal(4745.61, unfocused.EstimatedValue!.Value, 2);
        Assert.Null(unfocused.EstimatedFocus);
        Assert.Equal(CrushFocusEvidence.Request, unfocused.FocusEvidence);
        Assert.Null(Compare(line).EstimatedValue);
        Assert.Null(Compare(line with { FocusEffect = 118 }).EstimatedValue);
        var prior = new CrushInitialEstimate(600, 135, CoefficientSource.Manual, Characteristic.Wisdom);
        var switched = Compare(line with { Initial = prior, FocusEffect = 125 });
        Assert.Equal(prior, switched.Initial);
        Assert.Equal(focused.EstimatedValue, switched.EstimatedValue);
        var wisdom = Compare(line with { FocusEffect = 124, Runes = [new(1521,12)] });
        Assert.Equal(focused.Initial, wisdom.Initial);
        Assert.Equal(Characteristic.Wisdom, wisdom.EstimatedFocus);
        Assert.True(wisdom.EstimatedValue is > 0 && wisdom.EstimatedValue < focused.EstimatedValue);
        var zero = Compare(line with { FocusEffect = 125, Runes = [] });
        Assert.Equal(0, zero.ObtainedValue);
        Assert.Equal(focused.EstimatedValue, zero.EstimatedValue);
    }

    [Fact]
    public async Task CopiesOfTheSameEquipmentKeepSeparateFmCostsAndDrops()
    {
        string path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".json");
        var at = DateTime.UtcNow;
        var rune = new Rune(10) { Name = "Rune Fo", Characteristic = Characteristic.Strength };
        var roll = new ForgemagingLine { Characteristic = Characteristic.Strength, Current = 10, Minimum = 1, Maximum = 20 };
        var item = new Equipment(42) { Name = "Amulette", Level = 100 };
        try
        {
            var store = new ForgemagingSessionStore(path);
            using var database = new Utils.TestDatabase();
            using var db = database.CreateContext();
            var services = new ServiceCollection().AddSingleton(store)
                .AddSingleton(new MarketPriceService(db, new Utils.TestDataPriorityProvider()));
            using var provider = services.BuildServiceProvider();
            void Record(ulong uid, int price) => store.Save("A", new()
            {
                ItemId = 42, GameRecordingId = ForgemagedEquipmentStock.InstanceKey("A", 42, uid),
                LastObservedRollAtUtc = at, Lines = [roll], Level = 100,
                Attempts = [new() { AtUtc = at, FromGame = true, RuneCount = 1, Outcome = ForgemagingOutcome.Failure,
                    Rune = new(10, rune.Name, rune.Characteristic, 1, price), Before = [roll], After = [roll] }]
            });
            Record(10001, 4);
            Record(10002, 12);
            var paidKey = ForgemagedEquipmentStock.InstanceKey("A", 42, 10001);
            store.RecordAcquisition("A", 42, paidKey, new(EquipmentAcquisitionKind.Purchase, 100, at));
            Assert.Equal(42, store.FindObservedItemIds("A", [10001])[10001]);
            Assert.Empty(store.FindObservedItemIds("B", [10001]));
            NetworkCrushResultLine Line(ulong uid, int count) => new(42, 200, [new(10, count)])
            { FocusEffect = 0, ObservedItem = new ItemDetailObservation(uid, 42, 1, []) { StatsComplete = false } };
            var history = new CrushHistorySessionWriteModel("A", at, at, null, 5, null,
                [new(42, "Amulette", 200, CoefficientSource.InGameAutomatic, 1), new(42, "Amulette", 200, CoefficientSource.InGameAutomatic, 2)], []);
            var observations = new Dictionary<(long, int), MarketPriceObservation>
            {
                [(10, 10)] = new() { ObjectType = MarketObjectType.Rune, DofusDbId = 10, ServerName = "A", Price = 100,
                    Quantity = 10, Source = MarketPriceSource.InGameAutomatic, ObservedAtUtc = at },
                [(10, 1)] = new() { ObjectType = MarketObjectType.Rune, DofusDbId = 10, ServerName = "A", Price = 11,
                    Quantity = 1, Source = MarketPriceSource.InGameAutomatic, ObservedAtUtc = at }
            };
            var result = await CrushOperationAssessment.AddToHistoryAsync(provider, history, [Line(10002, 30), Line(10001, 33)],
                new Dictionary<long, Equipment?> { [42] = item }, new Dictionary<long, Rune> { [10] = rune }, observations);
            var first = Assert.IsType<CrushEquipmentComparison>(result.Equipments[0].Comparison);
            var second = Assert.IsType<CrushEquipmentComparison>(result.Equipments[1].Comparison);
            Assert.Equal(12, first.KnownFmCost);
            Assert.Equal(4, second.KnownFmCost);
            Assert.Equal(313.60, first.EstimatedValue!.Value, 2);
            Assert.Equal(294, first.ObtainedValue!.Value, 2);
            Assert.Equal(-19.60, first.Difference!.Value, 2);
            Assert.Equal(32, Assert.Single(first.Runes).Estimated);
            Assert.Equal(30, Assert.Single(first.Runes).Obtained);
            Assert.Equal(10, Assert.Single(first.Runes).DofusDbId);
            Assert.Equal(ForgemagingOutcome.Failure, Assert.Single(first.FmBreakdown).Outcome);
            Assert.Null(first.Margin);
            Assert.Equal(100, second.RecordedAcquisitionCost);
            Assert.NotNull(second.Margin);
            Assert.Equal(182, (first with { RecordedAcquisitionCost = 100 }).Margin!.Value, 2);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task MigrationPreservesHistoryAndCostCanBeSetOnOneCopy()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = new BestCrushDbContext(new DbContextOptionsBuilder<BestCrushDbContext>().UseSqlite(connection).Options);
        var migrator = db.GetService<IMigrator>();
        await migrator.MigrateAsync("20260912225432_AddMarketPriceHistoryIndex");
        await db.Database.ExecuteSqlRawAsync("""
            INSERT INTO CrushHistorySessions (Id,ServerName,StartedAtUtc,CompletedAtUtc,DiscountPercent)
            VALUES ('C3AB1078-1EDD-4679-8F34-6CA41F578A0A','A','2026-11-11','2026-11-11',0);
            INSERT INTO CrushHistoryEquipments (Id, SessionId, DofusDbId, EquipmentName, CoefficientPercent, CoefficientSource, RowY)
            VALUES ('703B3C55-E0DA-4F8D-AB45-68E299299197','C3AB1078-1EDD-4679-8F34-6CA41F578A0A',42,'Ancien',100,0,1);
            """);
        await db.Database.MigrateAsync();
        Assert.Null((await db.CrushHistoryEquipments.SingleAsync()).ReadComparison());
        var history = new HistoryService(db);
        var comparison = new CrushEquipmentComparison(15, 20, null, 1, 2, 0, 9, [])
        {
            Initial = new(12, 80, CoefficientSource.Manual, Characteristic.Vitality),
            FocusEvidence = CrushFocusEvidence.Request
        };
        Guid id = await history.SaveCrushSessionAsync(new("A", DateTime.UtcNow, DateTime.UtcNow, 0, 0, 0,
            [new(42, "Exemplaire", 100, CoefficientSource.InGameAutomatic, 1) { Comparison = comparison },
             new(42, "Exemplaire", 100, CoefficientSource.InGameAutomatic, 2) { Comparison = comparison }], []));
        db.ChangeTracker.Clear();
        var copies = await db.CrushHistoryEquipments.Where(e => e.SessionId == id).OrderBy(e => e.RowY).ToArrayAsync();
        await history.SetCrushAcquisitionCostAsync(copies[0].Id, "A", 10);
        db.ChangeTracker.Clear();
        copies = await db.CrushHistoryEquipments.Where(e => e.SessionId == id).OrderBy(e => e.RowY).ToArrayAsync();
        Assert.Equal(comparison.Initial, copies[0].ReadComparison()!.Initial);
        Assert.Equal(CrushFocusEvidence.Request, copies[0].ReadComparison()!.FocusEvidence);
        Assert.Equal(15, copies[0].ReadComparison()!.EstimatedValue);
        Assert.Equal(8, copies[0].ReadComparison()!.Margin);
        Assert.Equal(9, copies[1].ReadComparison()!.Margin);
    }

    [Fact]
    public void RankingUsesRuneVariantWeightAndTheCheapestUnitPrice()
    {
        Assert.Equal(1, RuneMarketRanking.Weight(new Rune(1) { Name = "Rune Fo", Characteristic = Characteristic.Strength }));
        Assert.Equal(3, RuneMarketRanking.Weight(new Rune(2) { Name = "Rune Pa Fo", Characteristic = Characteristic.Strength }));
        Assert.Equal(10, RuneMarketRanking.Weight(new Rune(3) { Name = "Rune Ra Fo", Characteristic = Characteristic.Strength }));
        Assert.Equal((100, 1200L), RuneMarketRanking.Reference(15, 150, 1200, 13000));
        Assert.Null(RuneMarketRanking.Reference(null, 0, null, null));
    }
}
