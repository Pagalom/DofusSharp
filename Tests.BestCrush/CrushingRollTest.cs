using BestCrush.Domain;
using BestCrush.Components.Pure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using BestCrush.Domain.Models;
using BestCrush.Domain.Services;
using BestCrush.Services;
using Tests.BestCrush.Utils;
using static Tests.BestCrush.Utils.EconomicTestData;

namespace Tests.BestCrush;

public sealed class CrushingRollTest
{
    [Theory]
    [InlineData(286.29, -120, false, 287.29)]
    [InlineData(286.29, 120, false, 285.29)]
    [InlineData(100, -1, true, 110)]
    [InlineData(286.29, 1, true, 276.29)]
    [InlineData(.3, 120, false, .01)]
    [InlineData(.001, 120, true, .001)]
    [InlineData(42, 0, false, 42)]
    public void WheelAdjustsPercentagePoints(double current, double delta, bool shift, double expected) =>
        Assert.Equal(expected, CoefficientEditor.Adjust(current, delta, shift));

    [Theory]
    [InlineData("127,5", 127.5)]
    [InlineData("127.5 %", 127.5)]
    [InlineData("127,5 %", 127.5)]
    [InlineData("27%%", null)]
    [InlineData("12.34", 12.34)]
    [InlineData("0", null)]
    [InlineData("-4", null)]
    [InlineData("NaN", null)]
    [InlineData("1,2.3", null)]
    [InlineData("", null)]
    public void PreviewInputAcceptsPositivePercentages(string text, double? expected)
    {
        Assert.Equal(expected.HasValue, CoefficientEditor.TryRead(text, out var value));
        if (expected is not null) Assert.Equal(expected.Value, value);
    }

    [Theory]
    [InlineData(CrushYieldEstimationMode.Average, 100.5, 184.3959684434, 66840)]
    [InlineData(CrushYieldEstimationMode.Conservative, 81, 156.8349781464, 56849)]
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
            [new(1523, "Rune Vi", Characteristic.Vitality, 5, 369.876)], new(102, null) { Source = CoefficientSource.InGameAutomatic, ResalePrices = prices });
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

        using var provider = new ServiceCollection().AddSingleton(calculator).BuildServiceProvider();
        var workspace = new OverlayWorkspaceService(provider.GetRequiredService<IServiceScopeFactory>(),
            new CurrentServerState(), new CurrentDofusClientsState(), null!, null!,
            new MarketDataChangeNotifier(), NullLogger<OverlayWorkspaceService>.Instance);
        typeof(OverlayWorkspaceService).GetProperty(nameof(OverlayWorkspaceService.Profitability))!.SetValue(workspace, overlay);
        foreach (var percent in new[] { 250.5, 120.25 })
        {
            workspace.PreviewCoefficient(Server, item.DofusDbId, percent);
            Assert.Null(workspace.PreviewFor(Server + " B", item.DofusDbId));
            Assert.Null(workspace.PreviewFor(Server, 100));
            var preview = workspace.DisplayProfitability!;
            var expected = ForgemagingCrushAssessment.EstimateRoll(90, lines,
                [new(1523, "Rune Vi", Characteristic.Vitality, 5, 369.876)],
                new(percent, null) { Source = CoefficientSource.Manual, ResalePrices = prices });
            var simulated = expected.Lines.Single(l => l.Stat == focus);
            Assert.Equal(simulated.FocusValue!.Value, preview.NetRuneValue(focus)!.Value, 6);
            Assert.Equal(simulated.FocusQuantity!.Value, preview.Scenario(focus)!.Runes.Single().Value, 6);
            Assert.Equal(simulated.FocusValue.Value - 55000, preview.Gain(OverlayRoute.PurchaseCrush, focus)!.Value, 6);
            Assert.Same(overlay, workspace.Profitability);
            Assert.Equal(102, workspace.Profitability!.Crushing!.Coefficient!.CoefficientPercent);
            Assert.Equal(net, Math.Round(overlay.NetRuneValue(focus)!.Value));
        }
        workspace.PreviewCoefficient(Server, item.DofusDbId, null);
        Assert.Same(overlay, workspace.DisplayProfitability);
        Assert.False(db.ChangeTracker.HasChanges());
    }
}
