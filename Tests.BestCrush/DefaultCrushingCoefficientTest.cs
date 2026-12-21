using System.Numerics;
using System.Net;
using BestCrush.Components.Pure;
using BestCrush.Domain.Models;
using BestCrush.Domain.Services;
using BestCrush.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Moq;
using Tests.BestCrush.Utils;
using static Tests.BestCrush.Utils.EconomicTestData;

namespace Tests.BestCrush;

public sealed class DefaultCrushingCoefficientTest
{
    private static Equipment Item()
    {
        var item=new Equipment(1){Name="Objet",Level=100};
        item.Characteristics.Add(new(item,Characteristic.Strength,10,10));
        return item;
    }
    private static EquipmentProfitabilityContext Market()=>new(){
        RunePrices=Prices(Price(10,1,10,type:MarketObjectType.Rune)),
        EquipmentPrices=Prices(Price(1,1,100,type:MarketObjectType.Equipment)),
        ResourcePrices=Prices(Price(2,1,10)),Coefficients=[]};

    [Fact]
    public async Task UnknownStartsAtHundredButOnlyAnObservedHundredDropsBeforeTheFirstCrush()
    {
        using var database=new TestDatabase();using var db=database.CreateContext();
        db.Runes.Add(new(10){Name="Rune Fo",Characteristic=Characteristic.Strength});await db.SaveChangesAsync();
        var priority=new TestDataPriorityProvider();var pricing=new MarketPriceService(db,priority);
        var coefficients=new CoefficientService(db,priority);
        var calculator=new EquipmentProfitabilityService(null!,new CrushService(database),coefficients,pricing,
            new CraftCostService(pricing),Mock.Of<IBestCrushSettingsProvider>());
        var market=Market();
        var unknown=await calculator.CalculateAsync(Item(),Server,market,allowRemoteCoefficient:false);
        Assert.Equal(100,unknown.Coefficient!.CoefficientPercent);Assert.True(unknown.Coefficient.IsUnknown);
        Assert.Empty(unknown.MissingData);Assert.NotEmpty(unknown.Scenarios);
        Assert.Empty(market.Coefficients);Assert.Empty(await db.CoefficientObservations.ToArrayAsync());
        await Assert.ThrowsAsync<ArgumentException>(()=>coefficients.AddObservationAsync(1,Server,100,CoefficientSource.Unknown));
        market.Coefficients[1]=await coefficients.AddObservationAsync(1,Server,100,CoefficientSource.InGameAutomatic);
        var known=await calculator.CalculateAsync(Item(),Server,market,allowRemoteCoefficient:false);
        Assert.False(known.Coefficient!.IsUnknown);
        foreach(var row in unknown.Scenarios)
        {
            var real=known.Scenarios.Single(candidate=>candidate.FocusedCharacteristic==row.FocusedCharacteristic);
            Assert.Equal(row.AdjustedRuneValue / (1 + 100 * .00007301888342961738),real.AdjustedRuneValue,6);
            Assert.Equal(real.AdjustedRuneValue - 100,real.PurchaseBenefit);
            Assert.Equal(real.PurchaseMinimumCoefficientPercent!.Value,row.PurchaseMinimumCoefficientPercent!.Value,5);
        }
        market.Coefficients[1]=await coefficients.AddObservationAsync(1,Server,250,CoefficientSource.InGameAutomatic);
        var updated=await calculator.CalculateAsync(Item(),Server,market,allowRemoteCoefficient:false);
        Assert.Equal(unknown.Scenarios[0].AdjustedRuneValue*2.5/(1 + 250 * .00007301888342961738),updated.Scenarios[0].AdjustedRuneValue,6);
    }

    [Fact]
    public async Task StockCrushingAlsoCalculatesWithAnUnknownHundredPercentCoefficient()
    {
        using var database=new TestDatabase();using var db=database.CreateContext();
        db.Runes.Add(new(10){Name="Rune Fo",Characteristic=Characteristic.Strength});await db.SaveChangesAsync();
        var priority=new TestDataPriorityProvider();var pricing=new MarketPriceService(db,priority);
        var calculator=new EquipmentProfitabilityService(null!,new CrushService(database),new CoefficientService(db,priority),pricing,
            new CraftCostService(pricing),Mock.Of<IBestCrushSettingsProvider>());
        var item=Item();item.Recipe.Add(new(item,new Resource(2){Name="Bois"},3));var market=Market();
        var plan=new StockCraftPlanner(pricing).Calculate(item,2,new Dictionary<long,BigInteger>{{2,6}},market);
        var results=await new CrushingOpportunityProvider(calculator,pricing).EvaluateAsync(new(Server,[plan],market),default);
        var result=Assert.Single(results);
        Assert.True(result.IsComplete);Assert.Equal(156.8 + 156.8/(1 + 100 * .00007301888342961738),result.Revenue!.Value,6);
        Assert.True(result.Evidence.Coefficient!.IsUnknown);Assert.Empty(await db.CoefficientObservations.ToArrayAsync());
    }

    [Fact]
    public void ForgemagingUsesHundredPercentWhenCoefficientIsMissing()
    {
        var session=new ForgemagingSession{Level=100,Lines=[new(){Characteristic=Characteristic.Strength,Current=10,Target=20,Minimum=0,Maximum=20}]};
        ForgemagingRune[] runes=[new(10,"Rune Fo",Characteristic.Strength,1,10)];
        var missing=new ForgemagingCrushContext(null,null){ResalePrices=Market().RunePrices};
        var assumed=ForgemagingCrushAssessment.Compare(session,runes,missing);
        var real=ForgemagingCrushAssessment.Compare(session,runes,missing with{CoefficientPercent=100});
        Assert.True(assumed.IsComplete);Assert.Empty(assumed.Missing);
        Assert.Equal(real.Current!.Value,assumed.Current!.Value);Assert.Equal(real.Target!.Value,assumed.Target!.Value);
        Assert.Equal(real.PreparationCeiling,assumed.PreparationCeiling);
    }

    [Fact]
    public async Task DefaultCoefficientIsGreyBracketedAndItsOriginIsUnknown()
    {
        var indicator=OverlayMarketFreshness.From(Item(),null).Groups.Single(group=>group.Key=="coefficient");
        Assert.True(indicator.IsUnknownCoefficient);Assert.Equal("[100 %]",indicator.HoverValue);
        Assert.Equal("INCONNUE",Assert.Single(indicator.Lines).ObservationLabel);
        using var services=new ServiceCollection().AddLogging().BuildServiceProvider();
        await using var renderer=new HtmlRenderer(services,services.GetRequiredService<ILoggerFactory>());
        var html=await renderer.Dispatcher.InvokeAsync(async()=>
            (await renderer.RenderComponentAsync<CoefficientValue>(ParameterView.FromDictionary(new Dictionary<string,object?>{
                [nameof(CoefficientValue.Value)]=100d,[nameof(CoefficientValue.Source)]=CoefficientSource.Unknown,
                [nameof(CoefficientValue.ItemName)]="Objet"}))).ToHtmlString());
        html=WebUtility.HtmlDecode(html);
        Assert.Contains("coefficient-value unknown",html);Assert.Contains("[100 %]",html);Assert.Contains("INCONNUE",html);
        Assert.DoesNotContain("0001",html);
    }
}
