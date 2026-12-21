using System.Reflection;
using BestCrush.Domain;
using BestCrush.Domain.Models;
using BestCrush.Domain.Services;
using BestCrush.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Maui.Storage;
using Tests.BestCrush.Utils;

namespace Tests.BestCrush;

public sealed class MarketRefreshOptimizationTest
{
    private static MarketPriceObservation Quote(long id,int lot,long price,DateTime? at=null,MarketPriceSource source=MarketPriceSource.InGameAutomatic)=>
        new(){ObjectType=MarketObjectType.Resource,DofusDbId=id,ServerName="A",Quantity=lot,Price=price,Source=source,ObservedAtUtc=at??DateTime.UtcNow};
    private sealed class Materialized:IMaterializationInterceptor
    {
        public List<long> Items=[];
        public object InitializedInstance(MaterializationInterceptionData data,object entity)
        {if(entity is MarketPriceObservation quote)Items.Add(quote.DofusDbId);return entity;}
    }
    [Fact]
    public async Task CurrentReadsReloadOnlyTheChangedItemAndMatchUncachedOutlierAndSourceRules()
    {
        using var database=new TestDatabase();await using var setup=database.CreateContext();
        setup.AddRange(Quote(1,1,156),Quote(1,10,1992),Quote(1,100,24997),Quote(1,1000,5_000_000),
            Quote(1,1,180,source:MarketPriceSource.Manual),Quote(2,1,200),Quote(2,1,220,source:MarketPriceSource.Manual));await setup.SaveChangesAsync();
        var materialized=new Materialized();
        var options=new DbContextOptionsBuilder<BestCrushDbContext>().UseSqlite(setup.Database.GetDbConnection()).AddInterceptors(materialized).Options;
        await using var db=new BestCrushDbContext(options);
        var priority=new TestDataPriorityProvider{Priority=DataPriority.InGameAutomatic};var cache=new MarketPriceReadCache();
        var cached=new MarketPriceService(db,priority,cache);var direct=new MarketPriceService(db,priority);
        async Task Compare()
        {
            var actual=await cached.GetLatestObservationsForServerAsync(MarketObjectType.Resource,"A",excludeUnavailableLots:true);
            var expected=await direct.GetLatestObservationsForServerAsync(MarketObjectType.Resource,"A",excludeUnavailableLots:true);
            Assert.Equal(expected.OrderBy(p=>p.Key),actual.OrderBy(p=>p.Key),new QuotePairComparer());
        }
        await Compare();
        Assert.DoesNotContain((1L,1000),(await cached.GetLatestObservationsForServerAsync(MarketObjectType.Resource,"A",excludeUnavailableLots:true)).Keys);
        await cached.GetLatestLocalSourceObservationsForServerAsync(MarketObjectType.Resource,"A");
        materialized.Items.Clear();
        await cached.GetLatestObservationsForServerAsync(MarketObjectType.Resource,"A",excludeUnavailableLots:true);
        Assert.Empty(materialized.Items);
        await cached.AddObservationAsync(MarketObjectType.Resource,1,"A",170,1,MarketPriceSource.InGameAutomatic);
        materialized.Items.Clear();
        var updated=await cached.GetLatestObservationsForServerAsync(MarketObjectType.Resource,"A",excludeUnavailableLots:true);
        Assert.Equal(170,updated[(1,1)].Price);Assert.Equal(200,updated[(2,1)].Price);
        Assert.NotEmpty(materialized.Items);Assert.All(materialized.Items,id=>Assert.Equal(1,id));
        await Compare();
        await cached.ClearLocalAsync(MarketObjectType.Resource,1,"A",1);
        await Compare();
        var local=await cached.GetLatestLocalSourceObservationsForServerAsync(MarketObjectType.Resource,"A");
        Assert.DoesNotContain(local.Keys,key=>key.DofusDbId==1 && key.Quantity==1);
        priority.Priority=DataPriority.Manual;await Compare();
        priority.Priority=DataPriority.Custom;
        var choice=new DataSourcePreference{ServerName="A",ObjectType=MarketObjectType.Resource,ItemId=2,Quantity=1,Kind=DataValueKind.Price,Source=MarketPriceSource.InGameAutomatic};
        db.DataSourcePreferences.Add(choice);await db.SaveChangesAsync();await Compare();
        choice.Source=MarketPriceSource.Manual;await db.SaveChangesAsync();
        new MarketDataChangeNotifier(cache).Notify(MarketObjectType.Resource,2,"A",1);
        await Compare();
        Assert.Equal(220,(await cached.GetLatestObservationsForServerAsync(MarketObjectType.Resource,"A",excludeUnavailableLots:true))[(2,1)].Price);
    }
    private sealed class QuotePairComparer:IEqualityComparer<KeyValuePair<(long,int),MarketPriceObservation>>
    {
        public bool Equals(KeyValuePair<(long,int),MarketPriceObservation> a,KeyValuePair<(long,int),MarketPriceObservation> b)=>
            a.Key==b.Key && a.Value.Price==b.Value.Price && a.Value.Source==b.Value.Source && a.Value.ObservedAtUtc==b.Value.ObservedAtUtc;
        public int GetHashCode(KeyValuePair<(long,int),MarketPriceObservation> value)=>value.Key.GetHashCode();
    }
    [Fact]
    public async Task ConfirmationKeepsTheNewDateAndFreshnessWhileEarlierHistoryRemainsAvailable()
    {
        using var database=new TestDatabase();await using var db=database.CreateContext();
        db.Add(Quote(1,1,100,DateTime.UtcNow.AddHours(-73)));await db.SaveChangesAsync();
        var cache=new MarketPriceReadCache();var service=new MarketPriceService(db,new TestDataPriorityProvider(),cache);
        var before=await service.GetLatestObservationsForServerAsync(MarketObjectType.Resource,"A");
        Assert.Equal(DataFreshness.Stale,DataFreshnessEvaluator.Evaluate(before[(1,1)].ObservedAtUtc));
        var confirmation=await service.AddObservationAsync(MarketObjectType.Resource,1,"A",100,1,MarketPriceSource.InGameAutomatic);
        var after=await service.GetLatestObservationsForServerAsync(MarketObjectType.Resource,"A");
        Assert.Equal(confirmation.ObservedAtUtc,after[(1,1)].ObservedAtUtc);
        Assert.Equal(DataFreshness.Fresh,DataFreshnessEvaluator.Evaluate(after[(1,1)].ObservedAtUtc));
        Assert.Equal(2,await db.MarketPriceObservations.CountAsync());
    }
    [Fact]
    public async Task AnInvalidationDuringAReadIsNotLostAndConcurrentReadersShareTheSnapshot()
    {
        var cache=new MarketPriceReadCache();var key=new MarketPriceReadCache.Key("A",MarketObjectType.Resource,DataPriority.Manual,DataPriority.Manual,false,false,null);
        var started=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);int reads=0;
        async Task<IReadOnlyList<MarketPriceObservation>> Load(long[]? ids)
        {int n=Interlocked.Increment(ref reads);if(n==1){started.SetResult();await finish.Task;}else Assert.Equal(new long[]{1},ids);return [Quote(1,1,n*100)];}
        var first=cache.ReadAsync(key,Load,default);await started.Task;
        cache.Invalidate("a",MarketObjectType.Resource,1);finish.SetResult();await first;
        var next=await Task.WhenAll(cache.ReadAsync(key,Load,default),cache.ReadAsync(key,Load,default));
        Assert.Equal(2,reads);Assert.All(next,rows=>Assert.Equal(200,Assert.Single(rows).Price));
    }
    [Fact]
    public async Task FoodUpdateReusesOtherNutritionPlansAndUpdatesTheRankingAndDate()
    {
        using var database=new TestDatabase();await using(var db=database.CreateContext())
        {db.AddRange(Quote(1,1,10),Quote(2,1,20),Quote(3,1,30));await db.SaveChangesAsync();}
        var services=new ServiceCollection();services.AddScoped(_=>database.CreateDbContext());
        services.AddSingleton<IDataPriorityProvider,TestDataPriorityProvider>();services.AddSingleton<MarketPriceReadCache>();
        services.AddSingleton<MarketDataChangeNotifier>();services.AddScoped<MarketPriceService>();
        services.AddSingleton(new BestCrushSettingsService(Moq.Mock.Of<IPreferences>()));services.AddSingleton<PetFoodMarketService>();
        await using var provider=services.BuildServiceProvider();var market=provider.GetRequiredService<PetFoodMarketService>();
        PetFoodDefinition[] definitions=Enumerable.Range(1,3).Select(id=>new PetFoodDefinition{DofusDbId=id,Name=$"Food{id}",Experience=100,MarketType=MarketObjectType.Resource}).ToArray();
        typeof(PetFoodMarketService).GetField("_definitions",BindingFlags.Instance|BindingFlags.NonPublic)!.SetValue(market,definitions);
        var before=await market.LoadAsync("A",default);
        var review=await market.ReviewAsync("A",default);
        Assert.Equal(3,review.History.Count);
        Assert.Empty(review.Rank(before.Rows,FoodList.Opportunities,new HashSet<long>(),DateTime.UtcNow));
        Assert.Empty((await market.ReviewAsync("B",default)).History);
        using(var scope=provider.CreateScope())await scope.ServiceProvider.GetRequiredService<MarketPriceService>().AddObservationAsync(MarketObjectType.Resource,1,"A",25,1,MarketPriceSource.InGameAutomatic);
        provider.GetRequiredService<MarketDataChangeNotifier>().Notify(MarketObjectType.Resource,1,"A");
        var after=await market.LoadAsync("A",default);
        Assert.Equal(new long[]{2,1,3},after.Rows.Select(row=>row.Food.Id));
        Assert.Same(before.Rows.Single(row=>row.Food.Id==2).Cost100,after.Rows.Single(row=>row.Food.Id==2).Cost100);
        Assert.Same(before.Rows.Single(row=>row.Food.Id==3),after.Rows.Single(row=>row.Food.Id==3));
        Assert.True(after.Rows.Single(row=>row.Food.Id==1).LastRecordedAt>=before.Rows.Single(row=>row.Food.Id==1).LastRecordedAt);
    }
    [Fact]
    public void AContextChangeClearsTheLoadingIndicatorEvenIfItsOldCalculationCannotPublish()
    {
        var overlay=new OverlayWorkspaceService(new CountingScopes(),new CurrentServerState(),new(),null!,null!,new(),NullLogger<OverlayWorkspaceService>.Instance);
        const BindingFlags hidden=BindingFlags.Instance|BindingFlags.NonPublic;
        typeof(OverlayWorkspaceService).GetField("_contextServer",hidden)!.SetValue(overlay,"old-server");
        typeof(OverlayWorkspaceService).GetProperty(nameof(overlay.Loading))!.SetValue(overlay,true);
        typeof(OverlayWorkspaceService).GetMethod("ClientChanged",hidden)!.Invoke(overlay,null);
        Assert.False(overlay.Loading);
    }

    private sealed class CountingScopes:IServiceScopeFactory
    {
        public int Calls;
        public IServiceScope CreateScope(){Interlocked.Increment(ref Calls);throw new InvalidOperationException("Diagnostic scope");}
    }
    [Fact]
    public async Task ProfitabilityWaitsForTheCurrentCalculationAndCoalescesTheRelatedLots()
    {
        var scopes=new CountingScopes();var clients=new CurrentDofusClientsState();
        var overlay=new OverlayWorkspaceService(scopes,new CurrentServerState(),clients,null!,null!,new(),NullLogger<OverlayWorkspaceService>.Instance);
        var equipment=new Equipment(10){Name="Item"};equipment.Recipe.Add(new(equipment,new Resource(1),2));
        const BindingFlags hidden=BindingFlags.Instance|BindingFlags.NonPublic;
        typeof(OverlayWorkspaceService).GetField("_item",hidden)!.SetValue(overlay,equipment);
        typeof(OverlayWorkspaceService).GetField("_server",hidden)!.SetValue(overlay,"A");
        typeof(OverlayWorkspaceService).GetField("_revision",hidden)!.SetValue(overlay,7L);
        var gate=(SemaphoreSlim)typeof(OverlayWorkspaceService).GetField("_calculationGate",hidden)!.GetValue(overlay)!;
        await gate.WaitAsync();
        try
        {
            Assert.False(overlay.UsesPrice(new(MarketObjectType.Resource,999,"A",1)));
            foreach(int lot in new[]{1,10,100,1000})overlay.QueueProfitPriceRefresh(new(MarketObjectType.Resource,1,"A",lot));
            await Task.Delay(180);
            Assert.Equal(0,scopes.Calls);Assert.Equal(7L,typeof(OverlayWorkspaceService).GetField("_revision",hidden)!.GetValue(overlay));
        }
        finally{gate.Release();}
        await overlay.ProfitPriceRefreshTask.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal(1,scopes.Calls);Assert.False(overlay.Loading);
    }
}
