using System.Net;
using Tests.BestCrush.Utils;
using Microsoft.Extensions.Logging.Abstractions;
using System.Reflection;
using BestCrush.Components.Overlays;
using BestCrush.Domain.Models;
using BestCrush.Domain.Services;
using BestCrush.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Tests.BestCrush;

public sealed class RuneRankingOverlayTest
{
    private static Rune Rune(long id,string? name=null)=>new(id){Name=name??$"Rune Fo {id}",Characteristic=Characteristic.Strength};
    private static MarketPriceObservation Quote(long id,long price,int lot=1,string server="Kourial")=>new(){DofusDbId=id,Price=price,Quantity=lot,ObjectType=MarketObjectType.Rune,ServerName=server,Source=MarketPriceSource.InGameAutomatic,ObservedAtUtc=DateTime.UtcNow};
    private static IReadOnlyList<RuneRankingEntry> Rows()=>OverlayWorkspaceService.RankRunes(Enumerable.Range(1,8).Select(i=>Rune(i)),
        Enumerable.Range(1,8).ToDictionary(i=>((long)i,1),i=>Quote(i,900-i*100)));

    [Fact]
    public void RankingUsesOnlyKamasPerWeightAndTheSameLotReferenceAsTheDataTable()
    {
        var rows=OverlayWorkspaceService.RankRunes([Rune(1,"Rune Ra Fo"),Rune(2,"Rune Fo"),Rune(3)],
            new Dictionary<(long,int),MarketPriceObservation>{{(1,1),Quote(1,1000)},{(2,1),Quote(2,300)},{(2,100),Quote(2,20000,100)}});
        Assert.Equal(new long[]{2,1,3},rows.Select(r=>r.Rune.DofusDbId));
        Assert.Equal(200,rows[0].Ratio);Assert.Equal(100,rows[1].Ratio);Assert.Null(rows[2].Ratio);
        Assert.Equal(RuneMarketRanking.Ratio(1,300,null,20000,null),rows[0].Ratio);
        Assert.Equal(100,rows[0].Reference!.Value.Lot);
    }

    [Fact]
    public void HiddenRunesSurviveRepricingAndRestartAndRemainScopedToTheServer()
    {
        string path=Path.Combine(Path.GetTempPath(),"rune-ranking-"+Guid.NewGuid()+".json");
        try
        {
            var preferences=new RuneRankingPreferences(path);preferences.Hide("Kourial",1);preferences.Hide("Brial",2);
            var updated=OverlayWorkspaceService.RankRunes([Rune(1),Rune(2)],new Dictionary<(long,int),MarketPriceObservation>{{(1,1),Quote(1,99999)},{(2,1),Quote(2,10)}});
            var reopened=new RuneRankingPreferences(path);
            Assert.Equal(2,Assert.Single(updated.Where(r=>!reopened.Hidden("Kourial").Contains(r.Rune.DofusDbId))).Rune.DofusDbId);
            Assert.Contains(1,reopened.Hidden("kourial"));Assert.DoesNotContain(1,reopened.Hidden("Brial"));
            reopened.Restore("Kourial",1);Assert.Empty(reopened.Hidden("Kourial"));
            reopened.Hide("Kourial",1);reopened.Reset("Kourial");Assert.Empty(new RuneRankingPreferences(path).Hidden("Kourial"));
            Assert.Contains(2,new RuneRankingPreferences(path).Hidden("Brial"));
        }
        finally{if(File.Exists(path))File.Delete(path);}
    }

    [Fact]
    public async Task RankingReadsViewedPricesBeforeCaptureAndPrefersThePlayedServerWhenKnown()
    {
        using var database = new TestDatabase();
        using var db = database.CreateContext();
        db.Runes.Add(Rune(1, "Rune Fo"));
        var brial = Quote(1, 200, server: "Brial");
        db.MarketPriceObservations.AddRange(Quote(1, 59), brial);
        await db.SaveChangesAsync();
        using var provider = new ServiceCollection()
            .AddSingleton(new RunesService(database))
            .AddSingleton(new MarketPriceService(db, new TestDataPriorityProvider()))
            .BuildServiceProvider();
        var clients = new CurrentDofusClientsState();
        var window = new DofusClientWindowKey(111, 1111);
        clients.Update([new(new IntPtr(111), "Alpha - Ecaflip - 3.7.14.18 - Release", "Dofus", 0, 0, 100, 100)
            { ProcessId = 1111 }], window);
        var attribution = new WindowServerAttributionState();
        attribution.Reset(1);
        var servers = new CurrentServerState(attribution, true);
        var data = new OverlayWorkspaceService(provider.GetRequiredService<IServiceScopeFactory>(),
            servers, clients, null!, null!, new(), NullLogger<OverlayWorkspaceService>.Instance);
        await data.LoadRuneRankingAsync();
        Assert.Null(data.RuneRankingServer);
        Assert.Empty(data.RuneRanking);

        async Task Check(string expectedServer, double unitPrice)
        {
            await data.LoadRuneRankingAsync();
            Assert.Null(data.RuneRankingError);
            Assert.Equal(expectedServer, data.RuneRankingServer);
            Assert.Equal(unitPrice, Assert.Single(data.RuneRanking).UnitPrice);
        }
        servers.SelectServer("Kourial");
        await Check("Kourial", 59);
        servers.SelectServer("Brial");
        await Check("Brial", 200);
        Assert.True(attribution.AssignPlayedServer(clients.SelectedClient!, "Kourial"));
        await Check("Kourial", 59);
        Assert.Null(servers.GetWindowCaptureLease(window));
        Assert.Null(servers.GetCaptureLease());
        attribution.Reset(2);
        await Check("Brial", 200);
        servers.Clear();
        await data.LoadRuneRankingAsync();
        Assert.Null(data.RuneRankingServer);
        Assert.Empty(data.RuneRanking);
    }

    private sealed class Capture:IComponentActivator
    {
        public RuneRankingOverlay Overlay=null!;
        public IComponent CreateInstance(Type type)
        {var c=(IComponent)Activator.CreateInstance(type)!;if(c is RuneRankingOverlay overlay)Overlay=overlay;return c;}
    }

    [Fact]
    public async Task NameSearchAndSortableColumnsKeepPriceAndDensityIndependent()
    {
        var path = Path.Combine(Path.GetTempPath(), $"rune-sort-{Guid.NewGuid()}.json");
        try
        {
            var capture = new Capture();
            var preferences = new RuneRankingPreferences(path);
            using var provider = new ServiceCollection().AddLogging().AddSingleton(preferences)
                .AddSingleton<IComponentActivator>(capture).BuildServiceProvider();
            await using var renderer = new HtmlRenderer(provider, provider.GetRequiredService<ILoggerFactory>());
            RuneRankingEntry[] rows =
            [
                new(Rune(1, "Rune Ré Feu"), 2, 200, (100, 40000)),
                new(Rune(2, "Rune Age"), 1, 175, (1, 175)),
                new(Rune(3, "Rune Ra Fo"), 10, 100, (10, 10000)),
                new(Rune(4, "Rune Ré Terre"), 2, null, null)
            ];
            var root = await renderer.Dispatcher.InvokeAsync(() => renderer.RenderComponentAsync<RuneRankingOverlay>(
                ParameterView.FromDictionary(new Dictionary<string, object?> { ["Rows"] = rows, ["Server"] = "Kourial" })));
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
            var sort = typeof(RuneRankingOverlay).GetMethod("SortBy", flags)!;
            Task Render(Action update) => renderer.Dispatcher.InvokeAsync(() =>
            {
                update();
                typeof(ComponentBase).GetMethod("StateHasChanged", flags)!.Invoke(capture.Overlay, null);
            });
            Task Sort(string column) => Render(() => sort.Invoke(capture.Overlay,
                [Enum.Parse(sort.GetParameters().Single().ParameterType, column)]));
            Task Search(string term) => Render(() => typeof(RuneRankingOverlay).GetField("_query", flags)!.SetValue(capture.Overlay, term));
            async Task<string> Html() => WebUtility.HtmlDecode(await renderer.Dispatcher.InvokeAsync(root.ToHtmlString));
            async Task Check(params long[] ids)
            {
                var html = await Html();
                var matches = System.Text.RegularExpressions.Regex.Matches(html, "aria-label=\"Masquer (Rune [^\"]+)\"");
                Assert.Equal(ids.Select(id => rows.Single(r => r.Rune.DofusDbId == id).Rune.Name),
                    matches.Select(match => match.Groups[1].Value));
            }

            var initial = await Html();
            var headers = System.Text.RegularExpressions.Regex.Matches(initial, "aria-label=\"Trier par ([^\"]+)\"");
            Assert.Equal(new[] { "Nom", "K/d", "K/u", "Densité" }, headers.Select(h => h.Groups[1].Value));
            var cells = System.Text.RegularExpressions.Regex.Matches(initial, @"<td[^>]*>(.*?)</td>",
                System.Text.RegularExpressions.RegexOptions.Singleline);
            Assert.Contains($"{200:N2}</strong>", cells[1].Groups[1].Value);
            Assert.Equal($"{400:N2}", cells[2].Groups[1].Value);
            Assert.Equal("2", cells[3].Groups[1].Value);
            await Check(1, 2, 3);
            await Sort("Density"); await Check(3, 1, 2);
            await Sort("Density"); await Check(2, 1, 3);
            await Sort("UnitPrice"); await Check(3, 1, 2);
            await Sort("UnitPrice"); await Check(2, 1, 3);
            await Sort("Name"); await Check(2, 3, 1);
            await Sort("Name"); await Check(1, 3, 2);
            await Sort("Ratio"); await Check(1, 2, 3);
            await Sort("Ratio"); await Check(3, 2, 1);
            await Search("400"); await Check();
            await Search("  RE  "); await Check(1, 4);
            await Search("ré feu"); await Check(1);
            await Render(() => preferences.Hide("Kourial", 1));
            await Check();
            await Render(() => typeof(RuneRankingOverlay).GetMethod("Reset", flags)!.Invoke(capture.Overlay, null));
            await Check(1, 2, 3);
        }
        finally { if (File.Exists(path)) File.Delete(path); }
    }

    [Fact]
    public async Task ShowsAllRankedRunesSupportsHidingIndividualRestoreAndReset()
    {
        string path=Path.Combine(Path.GetTempPath(),"rune-ranking-ui-"+Guid.NewGuid()+".json");
        try
        {
            var capture=new Capture();var preferences=new RuneRankingPreferences(path);
            using var provider=new ServiceCollection().AddLogging().AddSingleton(preferences).AddSingleton<IComponentActivator>(capture).BuildServiceProvider();
            await using var renderer=new HtmlRenderer(provider,provider.GetRequiredService<ILoggerFactory>());
            var root=await renderer.Dispatcher.InvokeAsync(()=>renderer.RenderComponentAsync<RuneRankingOverlay>(ParameterView.FromDictionary(new Dictionary<string,object?>{{"Rows",Rows()},{"Server","Kourial"}})));
            async Task<string> Html()=>WebUtility.HtmlDecode(await renderer.Dispatcher.InvokeAsync(root.ToHtmlString));
            const BindingFlags flags=BindingFlags.Instance|BindingFlags.NonPublic;
            async Task Click(string method,params object[] args)=>await renderer.Dispatcher.InvokeAsync(()=>
            {typeof(RuneRankingOverlay).GetMethod(method,flags)!.Invoke(capture.Overlay,args);typeof(ComponentBase).GetMethod("StateHasChanged",flags)!.Invoke(capture.Overlay,null);});
            string html=await Html();Assert.Contains("K/d",html);Assert.DoesNotContain("point de poids",html);Assert.Contains("Masquer Rune Fo 8",html);Assert.Equal(8,System.Text.RegularExpressions.Regex.Matches(html,"aria-label=\"Masquer Rune Fo ").Count);
            await Click("Hide",1L);html=await Html();Assert.DoesNotContain("Masquer Rune Fo 1",html);Assert.Contains("Masquer Rune Fo 8",html);Assert.Equal(7,System.Text.RegularExpressions.Regex.Matches(html,"aria-label=\"Masquer Rune Fo ").Count);
            await renderer.Dispatcher.InvokeAsync(()=>{typeof(RuneRankingOverlay).GetField("_showHidden",flags)!.SetValue(capture.Overlay,true);typeof(ComponentBase).GetMethod("StateHasChanged",flags)!.Invoke(capture.Overlay,null);});
            Assert.Contains("Réafficher Rune Fo 1",await Html());
            await Click("Restore",1L);Assert.Contains("Masquer Rune Fo 1",await Html());
            await Click("Hide",1L);await Click("Reset");html=await Html();
            Assert.Contains("Masquer Rune Fo 1",html);Assert.Contains("Masquer Rune Fo 8",html);Assert.Equal(8,System.Text.RegularExpressions.Regex.Matches(html,"aria-label=\"Masquer Rune Fo ").Count);Assert.Empty(preferences.Hidden("Kourial"));
        }
        finally{if(File.Exists(path))File.Delete(path);}
    }
}
