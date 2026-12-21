using BestCrush.Domain.Models;
using BestCrush.Services;
using static Tests.BestCrush.Network.NetworkPayload;

namespace Tests.BestCrush.Network;

public sealed partial class DofusNetworkRoutingTest
{
    [Theory]
    [InlineData(1,17,true)]
    [InlineData(10,143,false)]
    [InlineData(100,1253,true)]
    [InlineData(1000,10883,false)]
    public async Task TracksOnlyPaidResourceLotsAndActualInventoryIncreases(int size,int price,bool replyFirst)
    {
        var folder=Directory.CreateTempSubdirectory("bc-buys-");
        try
        {
            var sales=new GlobalSalesRepository(Path.Combine(folder.FullName,"sales.db"));
            await using var harness=await RoutingHarness.CreateAsync(purchases:sales);
            var window=new DofusClientWindowKey(101,1201);
            int tick=0;
            async Task Send(string key,byte[] raw,long connection=21) =>
                await harness.Service.ReplayMessageAsync(key=="csnc"?"C→S":"S→C",key,raw,
                    ObservedAt.AddMilliseconds(100*tick++),connectionId:connection,candidateWindow:window,rawProtocolInput:true);
            byte[] Request(int amount) => Message(Unsigned(1,501),Unsigned(2,(ulong)amount),Unsigned(3,(ulong)size));
            byte[] Stock(int quantity) => Bytes(1,Bytes(2,Message(Unsigned(4,88),Unsigned(5,(ulong)quantity),Unsigned(6,200))));
            byte[] Count(int quantity) => Bytes(2,Message(Unsigned(1,(ulong)quantity),Unsigned(2,88)));
            Dictionary<long,FoodHabit> Read()=>sales.FoodHabits(RoutingHarness.Server,ObservedAt.AddMinutes(1));

            await Send("csrv",Market38(200,501,19,147,1254,10888));
            await Send("csno",Message(Bytes(1,Packed(17,143,1253,10883)),Bytes(2,Unsigned(2,118)),
                Unsigned(3,200),Unsigned(4,501),Unsigned(5,15)));
            await Send("csrv",Message(Unsigned(1,15),Unsigned(3,200)));
            await Send("crdd",Stock(7));
            await Send("csnc",Request(price));
            await Send("csnk",Unsigned(2,0));
            await Send("crde",Count(7+size));
            await Send("csnc",Request(price+1));
            await Send("csnk",Unsigned(2,1));
            await Send("crde",Count(7+2*size));
            Assert.Empty(Read());

            await Send("csnc",Request(price));
            if (replyFirst) await Send("csnk",Unsigned(2,1));
            else await Send("crde",Count(7+3*size));
            Assert.Empty(Read());
            if (replyFirst) await Send("crde",Count(7+3*size));
            else await Send("csnk",Unsigned(2,1));
            await Send("csnk",Unsigned(2,1));
            await Send("crde",Count(7+3*size));
            var habit=Assert.Single(Read()).Value;
            Assert.Equal(1,habit.Purchases);
            Assert.Equal(size,habit.Units);
            Assert.Equal((double)price/size,habit.UnitPrice,6);
            Assert.Empty(sales.FoodHabits("Other",ObservedAt.AddMinutes(1)));

            await Send("csnc",Request(price));
            await Send("csnk",Unsigned(2,1),22);
            await Send("crde",Count(7+4*size));
            Assert.Equal(1,Read()[200].Purchases);
        }
        finally {folder.Delete(true);}
    }
}

public sealed class FoodReviewTest
{
    private static readonly DateTime Now=new(2026,12,20,10,0,0,DateTimeKind.Utc);
    private static PetFoodMarketRow Row(int id)=>new(
        new(){DofusDbId=id,Name=$"Food{id}",MarketType=MarketObjectType.Resource,Experience=1},
        [],null,null,101,new MarketPurchaseResult(1000,101,101,new Dictionary<int,int>()))
        {Server="A",Limit=1100,LastRecordedAt=Now.AddMinutes(-30)};

    [Fact]
    public void HabitsAreRollingPersistedAndIsolatedByServer()
    {
        var folder=Directory.CreateTempSubdirectory("bc-history-");
        try
        {
            string path=Path.Combine(folder.FullName,"sales.db");
            var sales=new GlobalSalesRepository(path);
            var now=DateTime.UtcNow;
            var first=new ConfirmedLot(42,10,100,now.AddDays(-4));
            sales.SaveResourcePurchase("A",first);
            sales.SaveResourcePurchase("A",first);
            sales.SaveResourcePurchase("B",first);
            sales.SaveResourcePurchase("A",new(42,1,21,now.AddHours(-2)));
            sales.SaveResourcePurchase("A",new(43,1,42,now.AddDays(-31)));
            var reopened=new GlobalSalesRepository(path);
            Assert.Equal(new FoodHabit(2,11,11,2),Assert.Single(reopened.FoodHabits("a",now)).Value);
            Assert.Equal(1,Assert.Single(reopened.FoodHabits("B",now)).Value.Purchases);
            Assert.Empty(reopened.FoodHabits("A",now.AddDays(31)));
        }
        finally {folder.Delete(true);}
    }

    [Fact]
    public void OnlyDueVisibleResourcesFromTheActiveServerEnterTheLists()
    {
        var review=new FoodReview("A",new(){[1]=new(2,5,10,1),[2]=new(10,100,10,4)},[]);
        PetFoodMarketRow[] rows=[Row(1),Row(2),Row(3),Row(4) with{LastRecordedAt=Now.AddMinutes(-29)},
            Row(5) with{Server="B"},Row(6),Row(7) with{Quantity100=null}];
        var hidden=new HashSet<long>{6};
        Assert.Equal(new long[]{2,1},review.Rank(rows,FoodList.Usual,hidden,Now).Select(r=>r.Food.Id));
        Assert.Equal(3,Assert.Single(review.Rank(rows,FoodList.Opportunities,hidden,Now)).Food.Id);
    }

    [Fact]
    public void UsesWholeLotsAndCountsEachDayOnce()
    {
        var review=new FoodReview("A",[],new(){
            [1]=[new(1,100,600,Now.AddDays(-1))],
            [2]=[new(2,10,99,Now.AddDays(-1))],
            [3]=[new(3,1,8,Now.AddDays(-2)),new(3,1,14,Now.AddDays(-1))]});
        var result=review.Rank([Row(1),Row(2),Row(3)],FoodList.Opportunities,new HashSet<long>(),Now);
        // 101 units require two lots of 100 or eleven lots of 10.
        Assert.Equal(new long[]{2,3,1},result.Select(r=>r.Food.Id));
    }

    [Fact]
    public void OpportunitiesRotateWithoutChangingTheEconomicRanking()
    {
        var rows=Enumerable.Range(1,80).Select(Row).ToArray();
        var review=new FoodReview("A",[],[]);
        long[] Ids(DateTime when)=>review.Rank(rows,FoodList.Opportunities,new HashSet<long>(),when)
            .Select(r=>r.Food.Id).ToArray();
        var today=Ids(Now);
        Assert.Equal(20,today.Distinct().Count());
        Assert.Equal(today,Ids(Now.AddMinutes(1)));
        Assert.Equal(today.Take(17),Ids(Now.AddDays(1)).Take(17));
        Assert.False(today.SequenceEqual(Ids(Now.AddDays(1))));
        Assert.Equal(1,rows[0].Food.Id);
    }
}
