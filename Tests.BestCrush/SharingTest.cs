using BestCrush.Domain.Models;
using BestCrush.Domain.Services;
using BestCrush.Components.Pure;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using BestCrush.Services;
using BestCrush.Services.Sharing;
using Microsoft.Extensions.Logging.Abstractions;
using Tests.BestCrush.Utils;
using System.Net;
using Microsoft.EntityFrameworkCore;

namespace Tests.BestCrush;

public class SharingTest
{
    static Observation Price()=>new(Guid.NewGuid(),"Kourial",MarketObjectType.Resource,75,DateTime.UtcNow.AddMinutes(-4),10,1599,null,0);
    static SharedSheet Draft()=>new(SheetKind.Concassage,"Kourial","Cape",25,90){Materials=[new("Bois",2,123)]};

    [Fact] public void EveryoneSeesGoldLocallyAndSevenDistinctPeers()
    {
        for(int i=0;i<8;i++)
        {
            Assert.Equal("#E4C27A",GroupHub.Color(i,i));
            Assert.Equal(8,Enumerable.Range(0,8).Select(j=>GroupHub.Color(i,j)).Distinct().Count());
        }
    }

    [Fact] public void OnlyInvitedMembersReceiveTheDocumentAfterAccepting()
    {
        List<(Guid Who,Message M)> events=[];
        var hub=new GroupHub((id,msg)=>events.Add((id,msg)));
        var ids=Enumerable.Range(0,9).Select(_=>Guid.NewGuid()).ToArray();
        for(int i=0;i<8;i++) hub.Join(ids[i],"User "+i,10);
        Assert.Throws<InvalidDataException>(()=>hub.Join(ids[8],"Ninth",10));
        events.Clear();
        hub.Handle(ids[0],new("create",Targets:[ids[1],ids[2]],Sheet:Draft()));
        var room=events.First().M.Room;
        Assert.All(events.Where(x=>x.Who!=ids[0]),x=>Assert.Null(x.M.State));
        hub.Handle(ids[1],new("leave",room));
        hub.Handle(ids[1],new("accept",room));
        hub.Handle(ids[3],new("accept",room));
        hub.Handle(ids[2],new("accept",room));
        hub.Handle(ids[3],new("edit",room,Edit:new("percent",0,15)));
        hub.Handle(ids[2],new("edit",room,Edit:new("material",0,500)));
        Assert.All(events.Where(x=>x.M.State!=null),x=>Assert.Contains(x.Who,new[]{ids[0],ids[2]}));
        Assert.Equal(100,events.Last().M.State!.Sheet.Percent);
        Assert.Equal(500,events.Last().M.State!.Sheet.Materials[0].Cost);
        hub.Disconnect(ids[0]);
        Assert.Contains(events,x=>x.Who==ids[2] && x.M.Op=="closed");
    }

    [Fact] public async Task OriginalDatesAndIdsSurviveOnceAndImportsAreNotReexported()
    {
        using var db=new TestDatabase();
        var store=new ObservationStore(db,new());
        var row=Price();
        var coeff=new Observation(Guid.NewGuid(),row.Server,MarketObjectType.Equipment,17,row.At,0,0,350.5,4);
        Assert.Equal(2,await store.Import([row,coeff,row]));
        Assert.Equal(0,await store.Import([row,coeff]));
        await using var verify=db.CreateDbContext();
        Assert.Equal(row.Id,(await verify.MarketPriceObservations.SingleAsync()).Id);
        Assert.Equal(row.At,(await verify.CoefficientObservations.SingleAsync()).ObservedAtUtc);
        Assert.Equal(4,(await verify.CoefficientObservations.SingleAsync()).CaptureOrder);
        foreach(var source in new[]{MarketPriceSource.Manual,MarketPriceSource.InGameAutomatic})
            verify.MarketPriceObservations.Add(new(){ServerName=row.Server,Price=99,DofusDbId=42,
                ObservedAtUtc=row.At,ObjectType=MarketObjectType.Resource,Source=source});
        await verify.SaveChangesAsync();
        List<Observation> rows=[];
        await foreach(var batch in store.Read(DateTime.UnixEpoch)) rows.AddRange(batch);
        Assert.Equal(42,Assert.Single(rows).Item);
        await Assert.ThrowsAsync<InvalidDataException>(()=>store.Import([Price(),row with { Price=-2 }]));
        Assert.Equal(3,await verify.MarketPriceObservations.CountAsync());
    }

    [Fact] public async Task RealLoopbackHostCanPauseKickAndKeepRelaying()
    {
        using var a=new TestDatabase();using var b=new TestDatabase();using var c=new TestDatabase();
        static SharingService Make(TestDatabase db)
        {
            var notifier=new MarketDataChangeNotifier();
            return new(new(db,notifier),notifier,NullLogger<SharingService>.Instance);
        }
        using var host=Make(a); using var alice=Make(b); using var bob=Make(c);
        host.Host("Hôte",IPAddress.Loopback,10);
        string code=host.Code!;
        await alice.Join("Alice",code,10);
        await bob.Join("Bob",code,5);
        await Until(()=>alice.Members.Length==3);
        host.Pause(true);
        var data=Price();
        var sixDays=Price() with {At=DateTime.UtcNow.AddDays(-6)};
        alice.Post(new("data",Data:[data,sixDays,Price() with {At=DateTime.UtcNow.AddDays(-11)}],Days:30));
        await Until(()=>{using var context=c.CreateDbContext();return context.MarketPriceObservations.Any();});
        using var check=a.CreateDbContext();
        Assert.Empty(check.MarketPriceObservations);
        using var peer=c.CreateDbContext();
        Assert.Equal(new[]{data.Id,sixDays.Id},peer.MarketPriceObservations.OrderByDescending(x=>x.ObservedAtUtc).Select(x=>x.Id).ToArray());
        alice.Post(new("create",Targets:[bob.Me],Sheet:Draft()));
        await Until(()=>bob.Invitations.Length==1);
        bob.Answer(bob.Invitations.Single(),true);
        await Until(()=>bob.Rooms.Length==1);
        bob.Post(new("edit",bob.Rooms[0].Id,Edit:new("percent",0,150.5)));
        await Until(()=>alice.Rooms.Single().Sheet.Percent==150.5);
        Assert.Empty(host.Rooms);
        host.Rotate(bob.Me);
        await Until(()=>!bob.Connected && alice.Members.Length==2);
        Assert.NotEqual(code,host.Code);
        await Assert.ThrowsAnyAsync<Exception>(()=>bob.Join("Bob",code,5));
        await bob.Join("Bob",host.Code!,5);
        host.Stop();
        await Until(()=>!alice.Connected && !bob.Connected);
    }
    [Theory, InlineData(""), InlineData("groupe-test")]
    public async Task FilesRejectTamperingAndPreserveOriginalRows(string password)
    {
        var row=Price();
        async IAsyncEnumerable<Observation[]> Source(){await Task.Yield();yield return [row];}
        using var key=System.Security.Cryptography.ECDsa.Create(System.Security.Cryptography.ECCurve.NamedCurves.nistP256);
        var bytes=await ObservationFile.Pack(key,Source(),password);
        var preview=ObservationFile.Unpack(bytes,password);
        Assert.Equal(ObservationFile.Fingerprint(key),preview.Fingerprint);
        Assert.Equal(row,Assert.Single(preview.Rows));
        if(password!="")Assert.ThrowsAny<System.Security.Cryptography.CryptographicException>(()=>ObservationFile.Unpack(bytes,"wrong"));
        bytes[^1]^=1;
        Assert.Throws<InvalidDataException>(()=>ObservationFile.Unpack(bytes,password));
    }
    [Fact] public void DuoRequiresTheSamePhysicalItemAndBothParticipants()
    {
        List<(Guid Who,Message M)> events=[];
        var hub=new GroupHub((id,msg)=>events.Add((id,msg)));
        var a=Guid.NewGuid();var b=Guid.NewGuid();var c=Guid.NewGuid();
        hub.Join(a,"A",10);hub.Join(b,"B",10);hub.Join(c,"C",10);
        var key=new string('a',64);
        hub.Handle(a,new("workshop",Secret:key));
        hub.Handle(b,new("workshop",Secret:new string('b',64)));
        Assert.DoesNotContain(events,x=>x.M.Op=="duo");
        hub.Handle(b,new("workshop",Secret:key));
        Assert.Contains(events,x=>x.M.Op=="duo" && x.Who==b && x.M.Self==a);
        var sheet=Draft() with {Kind=SheetKind.Forgemagie};
        hub.Handle(b,new("create",Sheet:sheet,Targets:[c],Secret:key));
        Assert.DoesNotContain(events,x=>x.M.Op=="state");
        hub.Handle(b,new("create",Sheet:sheet,Targets:[a],Secret:key));
        var room=events.Last().M.State!;
        hub.Handle(a,new("roll",room.Id,Sheet:sheet with {Sink=24}));
        Assert.Equal(24,events.Last().M.State!.Sheet.Sink);
        Assert.DoesNotContain(events,x=>x.Who==c && x.M.State!=null);
    }
    [Fact] public void ResumeRequestsEachPeersOwnHistoryAndOnlyRelaysToTheRequester()
    {
        List<(Guid Who,Message M)> events=[];
        var hub=new GroupHub((id,msg)=>events.Add((id,msg)));
        var host=Guid.NewGuid();var a=Guid.NewGuid();var b=Guid.NewGuid();
        hub.Join(host,"Hôte",1);
        hub.Join(a,"Pagalom",10);
        hub.Join(b,"Bob",30);
        hub.Handle(a,new("sync",Days:0));
        events.Clear();
        var old=Price() with {At=DateTime.UtcNow.AddDays(-20)};
        hub.Handle(b,new("backfill",Self:a,Data:[old]));
        hub.Handle(a,new("data",Data:[Price()]));
        Assert.Empty(events);
        hub.Handle(a,new("sync",Days:10));
        Assert.Contains(events,x=>x.Who==host && x.M.Op=="catchup" && x.M.Self==a && x.M.Days==1);
        Assert.Contains(events,x=>x.Who==b && x.M.Op=="catchup" && x.M.Self==a && x.M.Days==30);
        events.Clear();
        hub.Handle(host,new("backfill",Self:a,Data:[old]));
        hub.Handle(b,new("backfill",Self:a,Data:[old]));
        var reply=Assert.Single(events);
        Assert.Equal(a,reply.Who);
        Assert.Equal(old,Assert.Single(reply.M.Data!));
        Assert.Equal(30,reply.M.Days);
    }

    [Theory, InlineData(true), InlineData(false)]
    public async Task SharingWindowBelongsToSenderRegardlessOfHost(bool pagalomHosts)
    {
        using var a=new TestDatabase();
        using var b=new TestDatabase();
        static SharingService Make(TestDatabase database)
        {
            var notifier=new MarketDataChangeNotifier();
            return new(new(database,notifier),notifier,NullLogger<SharingService>.Instance);
        }
        static async Task Seed(TestDatabase database,long item)
        {
            await using var db=database.CreateDbContext();
            foreach(int age in new[]{5,20,31})
            {
                var date=DateTime.UtcNow.AddDays(-age);
                db.MarketPriceObservations.Add(new(){ServerName="Kourial",ObjectType=MarketObjectType.Resource,
                    DofusDbId=item,ObservedAtUtc=date,Quantity=1,Price=age,Source=MarketPriceSource.InGameAutomatic});
                db.CoefficientObservations.Add(new(){ServerName="Kourial",DofusDbId=item,ObservedAtUtc=date,
                    CoefficientPercent=age,Source=CoefficientSource.InGameAutomatic});
            }
            await db.SaveChangesAsync();
        }
        await Seed(a,1);
        await Seed(b,2);
        using var pagalom=Make(a);
        using var bob=Make(b);
        var host=pagalomHosts?pagalom:bob;
        var guest=pagalomHosts?bob:pagalom;
        host.Host("Hôte",IPAddress.Loopback,pagalomHosts?10:30);
        await guest.Join("Invité",host.Code!,pagalomHosts?30:10);
        await Until(()=>
        {
            using var left=a.CreateDbContext();
            using var right=b.CreateDbContext();
            return left.CoefficientObservations.Count(x=>x.DofusDbId==2)>=2 &&
                right.CoefficientObservations.Any(x=>x.DofusDbId==1);
        });
        using var pa=a.CreateDbContext();
        using var bo=b.CreateDbContext();
        Assert.Equal(new long[]{5,20},pa.MarketPriceObservations.Where(x=>x.DofusDbId==2).Select(x=>x.Price).Order().ToArray());
        Assert.Equal(new double[]{5,20},pa.CoefficientObservations.Where(x=>x.DofusDbId==2).Select(x=>x.CoefficientPercent).Order().ToArray());
        Assert.Equal(5,bo.MarketPriceObservations.Single(x=>x.DofusDbId==1).Price);
        Assert.Equal(5,bo.CoefficientObservations.Single(x=>x.DofusDbId==1).CoefficientPercent);
    }

    [Fact] public async Task ReconnectCatchesUpAndLiveFeedOnlyTakesScans()
    {
        using var a=new TestDatabase();using var b=new TestDatabase();
        var notifier=new MarketDataChangeNotifier();
        using var host=new SharingService(new(a,notifier),notifier,NullLogger<SharingService>.Instance);
        using var guest=new SharingService(new(b,new()),new(),NullLogger<SharingService>.Instance);
        using var source=a.CreateDbContext();
        var at=DateTime.UtcNow.AddDays(-2);
        foreach(var days in new[]{0,15})
            source.CoefficientObservations.Add(new(){ServerName="A",DofusDbId=11,ObservedAtUtc=at.AddDays(-days),
                CoefficientPercent=187.1,Source=CoefficientSource.InGameAutomatic});
        await source.SaveChangesAsync();
        host.Host("A",IPAddress.Loopback,10);
        await guest.Join("B",host.Code!,10);
        await Until(()=>{using var context=b.CreateDbContext();return context.CoefficientObservations.Any();});
        using var check=b.CreateDbContext();
        Assert.Equal(at,check.CoefficientObservations.Single().ObservedAtUtc);
        foreach(var type in new[]{MarketPriceSource.InGameAutomatic,MarketPriceSource.Manual})
            source.MarketPriceObservations.Add(new(){ServerName="A",DofusDbId=123,Price=750,Quantity=1,
                ObservedAtUtc=DateTime.UtcNow,ObjectType=MarketObjectType.Rune,Source=type});
        await source.SaveChangesAsync();
        notifier.ScannedLots(source);
        await Until(()=>{using var context=b.CreateDbContext();return context.MarketPriceObservations.Any();});
        Assert.Equal(750,check.MarketPriceObservations.Single().Price);
        guest.Stop();
        await Until(()=>host.Members.Length==1);
        await guest.Join("B",host.Code!,10);
        await Task.Delay(350);
        Assert.Single(check.CoefficientObservations);
        Assert.Single(check.MarketPriceObservations);
    }

    [Fact] public async Task PanelHasNoPermanentListAndCanShowRealSimulation()
    {
        using var database=new TestDatabase();
        var services=new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<Microsoft.EntityFrameworkCore.IDbContextFactory<global::BestCrush.Domain.BestCrushDbContext>>(database);
        services.AddSingleton<MarketDataChangeNotifier>();
        services.AddSingleton<ObservationStore>();
        services.AddSingleton<SharingService>();
        using var provider=services.BuildServiceProvider();
        var group=provider.GetRequiredService<SharingService>();
        group.Host("Moi",IPAddress.Loopback,10);
        using var otherDb=new TestDatabase();
        using var guest=new SharingService(new(otherDb,new()),new(),NullLogger<SharingService>.Instance);
        await guest.Join("Invité",group.Code!,10);
        await using var renderer=new HtmlRenderer(provider,provider.GetRequiredService<ILoggerFactory>());
        await renderer.Dispatcher.InvokeAsync(async ()=>
        {
            var root=await renderer.RenderComponentAsync<SharingPanel>();
            Assert.DoesNotContain("Invit",root.ToHtmlString());
            group.Pick(Draft());
            Assert.Contains("Invit",root.ToHtmlString());
            Assert.DoesNotContain(">Moi<",root.ToHtmlString());
            var sheet=SharedSheet.Roll(SheetKind.Concassage,"A","Casque",101,20,
                [new(){Characteristic=Characteristic.Vitality,Current=20,Minimum=15,Maximum=24,UseAverage=true}],
                [new(10,"Rune Vi",Characteristic.Vitality,5,50)],new(100,null),null);
            Assert.Equal(19.5,sheet.Stats.Single().Line().CrushingValue);
            var view=await renderer.RenderComponentAsync<SharedSimulation>(ParameterView.FromDictionary(
                new Dictionary<string,object?>{{"Room",new RoomState(Guid.NewGuid(),group.Me,[group.Me],sheet,group.Me)}}));
            Assert.Contains("Casque",view.ToHtmlString());
            Assert.Contains("19.5",view.ToHtmlString());
            Assert.Contains("Sans focus",view.ToHtmlString());
        });
    }

    [Fact] public void ShareCommonAndEconomicFiltersWithoutPersonalSettings()
    {
        var local=new global::BestCrush.Models.SearchItemsModel { SearchText="Cape",LevelMin=45,
            CraftJobIds=[1,3], MinimumRoiPercent=50,MinimumBenefit=100,FreshDataOnly=true,CompleteDataOnly=true,
            RespectJobLevels=true,OwnedOnly=true };
        var snapshot=SharedFilters.From(local);
        local.CraftJobIds.Clear();
        var copy=new global::BestCrush.Models.SearchItemsModel();
        snapshot.ApplyTo(copy);
        Assert.Equal("Cape",copy.SearchText);
        Assert.True(copy.CraftJobIds.SetEquals([1,3]));
        Assert.Equal(100,copy.MinimumBenefit);
        Assert.Equal(50,copy.MinimumRoiPercent);
        Assert.True(copy.CompleteDataOnly && copy.FreshDataOnly);
        Assert.False(copy.OwnedOnly || copy.RespectJobLevels);
    }

    static async Task Until(Func<bool> ok)
    {
        for(int i=0;i<300;i++){if(ok())return;await Task.Delay(20);}
        Assert.True(ok());
    }
}
