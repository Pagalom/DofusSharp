using BestCrush.Domain;
using BestCrush.Domain.Models;
using BestCrush.Domain.Services;
using BestCrush.Services;
using Tests.BestCrush.Utils;
using static Tests.BestCrush.Utils.EconomicTestData;

namespace Tests.BestCrush;

public sealed class CrushingRollTest
{
    [Theory]
    [InlineData(CrushYieldEstimationMode.Average, 100.5, 185.63745, 67290)]
    [InlineData(CrushYieldEstimationMode.Conservative, 81, 157.8909, 57232)]
    public async Task CapeRiktusUsesIdenticalVitalityYieldAndNetRevenue(CrushYieldEstimationMode mode,
        double vitality, double yieldCount, double net)
    {
        var item = new Equipment(99) { Name = "Cape Riktus", Level = 90 };
        item.Characteristics = [
            new(item, Characteristic.DamageFlatFire, 4, 5), new(item, Characteristic.ResistanceFlatCritical, 11, 15),
            new(item, Characteristic.ResistancePercentNeutral, 4, 5), new(item, Characteristic.Healing, 7, 10),
            new(item, Characteristic.Intelligence, 41, 50), new(item, Characteristic.Vitality, 81, 120),
            new(item, Characteristic.MpReduction, 2, 3)];
        var lines = CrushingRoll.Create(item, mode);
        var values = CrushingRoll.Values(item, mode);
        Assert.All(lines, line => Assert.Equal(values[line.Characteristic], line.Copy().CrushingValue));
        Assert.Equal(vitality, values[Characteristic.Vitality]);

        using var database = new TestDatabase();
        using var db = database.CreateContext();
        var rune = new Rune(1523) { Name = "Rune Vi", Characteristic = Characteristic.Vitality };
        db.Runes.Add(rune);
        await db.SaveChangesAsync();
        var prices = Prices(Price(1523, 1000, 369876, type: MarketObjectType.Rune));
        var page = ForgemagingCrushAssessment.EstimateRoll(90, lines,
            [new(1523, "Rune Vi", Characteristic.Vitality, 5, 369.876)], new(102, null) { ResalePrices = prices });
        var vi = page.Lines.Single(l => l.Stat == Characteristic.Vitality);
        Assert.Equal(yieldCount, vi.FocusQuantity!.Value, 6);
        Assert.Equal(net, Math.Round(vi.FocusValue!.Value));

        var priority = new TestDataPriorityProvider();
        var pricing = new MarketPriceService(db, priority);
        var calculator = new EquipmentProfitabilityService(null!, new CrushService(database),
            new CoefficientService(db, priority), pricing, new CraftCostService(pricing), Moq.Mock.Of<IBestCrushSettingsProvider>());
        var context = new EquipmentProfitabilityContext
        {
            EquipmentPrices = Prices(), ResourcePrices = Prices(), RunePrices = prices,
            Coefficients = new() { [99] = new() { DofusDbId = 99, ServerName = Server, CoefficientPercent = 102,
                ObservedAtUtc = DateTime.UtcNow, Source = CoefficientSource.InGameAutomatic } }
        };
        var result = await calculator.CalculateAsync(item, Server, context, includeThresholds: false,
            allowRemoteCoefficient: false, includeUnpricedScenarios: true, observedLines: values);
        var overlay = new ProfitabilityOverlaySnapshot(item, Server, "", result, 55000, 102489, null, [], [], []);
        const Characteristic focus = Characteristic.Vitality;
        Assert.Equal(vi.FocusValue.Value, overlay.NetRuneValue(focus)!.Value, 6);
        Assert.Equal(net - 55000, Math.Round(overlay.Gain(OverlayRoute.PurchaseCrush, focus)!.Value));
        Assert.Equal(net - 102489, Math.Round(overlay.Gain(OverlayRoute.CraftCrush, focus)!.Value));
    }
}
