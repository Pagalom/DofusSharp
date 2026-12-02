using System.Reflection;
using BestCrush.Components;
using BestCrush.Components.Pure;
using BestCrush.Domain.Models;
using BestCrush.Domain.Services;
using BestCrush.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Tests.BestCrush.Utils;

namespace Tests.BestCrush;

public sealed class DataHistoryDatesTest
{
    [Theory]
    [InlineData(MarketObjectType.Resource)]
    [InlineData(MarketObjectType.Rune)]
    [InlineData(MarketObjectType.Equipment)]
    public async Task LatestDateIncludesAllSourcesLotsAndResetsButNeverAnotherServer(MarketObjectType type)
    {
        using var database=new TestDatabase();using var db=database.CreateContext();
        var now=DateTime.UtcNow;
        db.MarketPriceObservations.AddRange(
            Quote("A",1,MarketPriceSource.Manual,now.AddDays(-1)),
            Quote("A",100,MarketPriceSource.InGameAutomatic,now),
            Quote("B",1,MarketPriceSource.Manual,now.AddDays(1)));
        await db.SaveChangesAsync();
        var history=new HistoryService(db);
        Assert.Equal(now,(await history.GetLatestMarketDatesAsync("A",type))[42]);
        Assert.Equal(now,(await history.GetLatestMarketDatesAsync("A"))[(type,42)]);
        var reset=Quote("A",1,MarketPriceSource.Manual,now.AddMinutes(1),true);
        db.MarketPriceObservations.Add(reset);await db.SaveChangesAsync();
        Assert.Equal(reset.ObservedAtUtc,(await history.GetLatestMarketDatesAsync("A",type))[42]);
        Assert.Empty(await history.GetLatestMarketDatesAsync("No observations",type));
        MarketPriceObservation Quote(string server,int lot,MarketPriceSource source,DateTime at,bool cleared=false)=>new(){
            ServerName=server,DofusDbId=42,ObjectType=type,Quantity=lot,Price=123,Source=source,ObservedAtUtc=at,IsCleared=cleared};
    }
    [Fact]
    public async Task UnknownFallbackDoesNotInventADateForCoefficients()
    {
        using var database=new TestDatabase();using var db=database.CreateContext();var now=DateTime.UtcNow;
        db.CoefficientObservations.AddRange(
            new(){ServerName="A",DofusDbId=42,CoefficientPercent=100,Source=CoefficientSource.Unknown,ObservedAtUtc=now},
            new(){ServerName="A",DofusDbId=43,CoefficientPercent=120,Source=CoefficientSource.Manual,ObservedAtUtc=now.AddDays(-1)},
            new(){ServerName="A",DofusDbId=43,CoefficientPercent=150,Source=CoefficientSource.InGameAutomatic,ObservedAtUtc=now});
        await db.SaveChangesAsync();var dates=await new HistoryService(db).GetLatestCoefficientDatesAsync("A");
        Assert.False(dates.ContainsKey(42));Assert.Equal(now,dates[43]);
    }
    [Fact]
    public async Task HistoryButtonShowsTheDateAndOpensTheExactCoefficientHistory()
    {
        var workspace=new WorkspaceNavigation();
        var button=new DataHistoryButton{ServerName="A",ItemId=42,Name="Objet",ObjectType=MarketObjectType.Equipment,
            RecordedAtUtc=new DateTime(2026,11,30,14,5,0,DateTimeKind.Local),DataKind=ItemHistoryDataKind.Coefficient,Workspace=workspace};
        await (Task)typeof(DataHistoryButton).GetMethod("Open",BindingFlags.Instance|BindingFlags.NonPublic)!.Invoke(button,null)!;
        Assert.Equal(42,workspace.HistorySelection!.ItemId);Assert.Equal(ItemHistoryDataKind.Coefficient,workspace.HistorySelection.DataKind);
        Assert.Equal(WorkspaceDataTab.History,workspace.DataTab);
        using var services=new ServiceCollection().AddLogging().BuildServiceProvider();
        await using var renderer=new HtmlRenderer(services,services.GetRequiredService<ILoggerFactory>());
        var html=await renderer.Dispatcher.InvokeAsync(async()=>
            (await renderer.RenderComponentAsync<DataHistoryButton>(ParameterView.FromDictionary(new Dictionary<string,object?>{
                [nameof(DataHistoryButton.RecordedAtUtc)]=button.RecordedAtUtc,[nameof(DataHistoryButton.Name)]="Objet"}))).ToHtmlString());
        Assert.Contains("30/11/26 - 14:05",html);Assert.Contains("<button",html);
    }
    [Fact]
    public void MountHistoryPreservesPreviousPricesAcrossUpdatesAndRestart()
    {
        string folder=Path.Combine(Path.GetTempPath(),"mount-price-history-"+Guid.NewGuid());Directory.CreateDirectory(folder);
        try
        {
            string file=Path.Combine(folder,"market.sqlite");var repo=new GlobalSalesRepository(file);
            var now=DateTimeOffset.UtcNow;
            repo.SaveBreedingPrices("A",new(42,[new(1,1000,true)]),now.AddMinutes(-1));
            repo.SaveBreedingPrices("A",new(42,[new(1,2000,true)]),now);
            repo.SaveBreedingPrices("A",new(42,[new(1,2000,true)]),now);
            repo.SaveBreedingPrices("B",new(42,[new(1,3000,true)]),now);
            var reopened=new GlobalSalesRepository(file);
            Assert.Equal(new long[]{2000,1000},reopened.ReadBreedingPriceHistory("A",42).Select(p=>p.Price));
            Assert.Equal(2000,Assert.Single(reopened.ReadBreedingPrices("A",DateTimeOffset.MinValue,now)).Price);
            Assert.Empty(reopened.ReadBreedingPriceHistory("A",99));
        }
        finally{Directory.Delete(folder,true);}
    }
}
