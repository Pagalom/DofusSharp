using System.Net;
using System.Reflection;
using BestCrush.Components.Overlays;
using BestCrush.Domain;
using BestCrush.Domain.Models;
using BestCrush.Domain.Services;
using BestCrush.Models;
using BestCrush.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Tests.BestCrush.Utils;

namespace Tests.BestCrush;

public sealed class OverlayEquipmentSearchTest
{
    private static Equipment Item(long id, string name, int level, EquipmentType type, params (Characteristic Stat,int From,int To)[] lines)
    {
        var item=new Equipment(id){Name=name,Level=level,Type=type};
        item.Characteristics=lines.Select(l=>new ItemCharacteristicLine(item,l.Stat,l.From,l.To)).ToArray();return item;
    }
    private static readonly Rune[] Runes=[new(10){Name="Rune Fo",Characteristic=Characteristic.Strength},new(11){Name="Rune Sa",Characteristic=Characteristic.Wisdom}];
    [Fact]
    public async Task OriginSelectionUsesServerObservationsBeforeLimitingVisibleRows()
    {
        using var database = new TestDatabase();
        using var db = database.CreateContext();
        foreach (var (id, server, source) in new[] {
            (21, "Kourial", CoefficientSource.InGameAutomatic), (22, "Kourial", CoefficientSource.Manual),
            (23, "Kourial", CoefficientSource.DofocusInitial), (24, "Brial", CoefficientSource.Manual) })
            db.CoefficientObservations.Add(new() { DofusDbId = id, ServerName = server, CoefficientPercent = 100,
                Source = source, ObservedAtUtc = DateTime.UtcNow });
        await db.SaveChangesAsync();
        var priority = new TestDataPriorityProvider();
        var prices = new MarketPriceService(db, priority);
        using var provider = new ServiceCollection().AddSingleton(new ItemsService(db, null!, null!, null!, null!))
            .AddSingleton(prices).AddSingleton(new CoefficientService(db, priority)).AddSingleton(new CraftCostService(prices))
            .AddSingleton(new CrushService(database)).AddSingleton<IBestCrushSettingsProvider>(new Conservative())
            .AddSingleton<EquipmentProfitabilityService>().BuildServiceProvider();
        var data = Data(provider);
        var search = data.EquipmentSearch;
        search.Load(Enumerable.Range(1, 24).Select(id => Item(id, $"Amulette {id:00}", 10, EquipmentType.Amulet)), Runes);
        search.Origins = CoefficientOrigins.Known;
        Assert.True(await data.ApplyEquipmentSearchAsync());
        Assert.Equal(new long[] { 21, 22 }, search.Results.Select(e => e.DofusDbId));
        search.Origins |= CoefficientOrigins.Dofocus;
        Assert.True(await data.ApplyEquipmentSearchAsync());
        Assert.Equal(2, search.FilterCount);
        Assert.Equal(new long[] { 21, 22, 23 }, search.Results.Select(e => e.DofusDbId));
        search.Origins = CoefficientOrigins.Unknown;
        Assert.True(await data.ApplyEquipmentSearchAsync());
        Assert.Equal(21, search.Results.Count);
        Assert.Equal(24, search.Results.Last().DofusDbId);
        search.ResetFilters();
        Assert.True(await data.ApplyEquipmentSearchAsync());
        Assert.Equal(0, search.FilterCount);
        Assert.Equal(24, search.Results.Count);
    }

    [Fact] public void CombinesNameJobTypesLevelsAndAnyOrAllPositiveAverageRunes()
    {
        var state=new OverlayEquipmentSearchState();
        var a=Item(1,"Anneau A",100,EquipmentType.Ring,(Characteristic.Strength,1,20),(Characteristic.Wisdom,2,3));
        var b=Item(2,"Anneau B",120,EquipmentType.Ring,(Characteristic.Strength,10,20));
        var c=Item(3,"Anneau C",130,EquipmentType.Ring,(Characteristic.Wisdom,-5,-1));
        var d=Item(4,"Amulette",100,EquipmentType.Amulet,(Characteristic.Strength,1,2));
        state.Load([a,b,c,d],Runes);state.LoadJobs([new(16,"Bijoutier",[1,2,3,4])]);
        state.Text="anneau";state.JobId=16;state.Types.Add(EquipmentType.Ring);state.LevelMin=100;state.LevelMax=120;
        state.RuneIds.UnionWith([10,11]);state.Apply();Assert.Equal(new long[]{1,2},state.Results.Select(e=>e.DofusDbId));
        state.RuneMatchMode=RuneFilterMatchMode.All;state.Apply();Assert.Equal(1,Assert.Single(state.Results).DofusDbId);
        state.ResetFilters();state.Text="";state.RuneIds.Add(11);state.Apply();Assert.Equal(1,Assert.Single(state.Results).DofusDbId);
    }
    [Fact] public void ResultsSurviveClosingDraftEditsAndCatalogueUpdatesWithoutKeepingRecipeGraphs()
    {
        var state=new OverlayEquipmentSearchState();var source=Item(1,"Anneau A",100,EquipmentType.Ring,(Characteristic.Strength,10,20));
        state.Load([source],Runes);state.Text="Anneau";state.Apply();
        state.ResultsOpen=false;state.Text="Autre recherche non validée";
        state.Merge([Item(1,"Anneau A",101,EquipmentType.Ring,(Characteristic.Strength,20,30)),Item(2,"Anneau B",110,EquipmentType.Ring)]);
        Assert.Equal(2,state.Results.Count);Assert.False(state.ResultsOpen);Assert.Equal("Autre recherche non validée",state.Text);
        Assert.Equal(101,state.Results[0].Level);Assert.Equal(20,Assert.Single(state.Results[0].Characteristics).From);
        Assert.NotSame(source,state.Results[0]);Assert.Empty(state.Results[0].Recipe);Assert.Empty(state.Results[0].EquipmentRecipe);
        state.LevelMin=150;state.LevelMax=100;state.Apply();Assert.NotNull(state.Error);Assert.Equal(2,state.Results.Count);
    }
    [Fact] public async Task LoadsNonCraftableItemsLocallyAndDoesNotReloadTheCatalogueOnEverySearch()
    {
        using var database=new TestDatabase();using(var db=database.CreateContext())
        {db.Equipments.Add(Item(1,"Sans recette",1,EquipmentType.Sword,(Characteristic.Strength,10,20)));db.Runes.AddRange(Runes.Select(r=>new Rune(r.DofusDbId){Name=r.Name,Characteristic=r.Characteristic}));await db.SaveChangesAsync();}
        using var provider=new ServiceCollection().AddSingleton<IDbContextFactory<BestCrushDbContext>>(database).BuildServiceProvider();
        var data=Data(provider);await data.PrepareEquipmentSearchAsync();data.EquipmentSearch.Apply();
        Assert.Equal("Sans recette",Assert.Single(data.EquipmentSearch.Results).Name);
        using(var db=database.CreateContext()){db.Equipments.Add(Item(2,"Ajout ultérieur",1,EquipmentType.Ring));await db.SaveChangesAsync();}
        await data.PrepareEquipmentSearchAsync();data.EquipmentSearch.Apply();Assert.Single(data.EquipmentSearch.Results);
        data.PublishEquipmentSearchCatalogue([Item(2,"Ajout ultérieur",1,EquipmentType.Ring)]);Assert.Equal(2,data.EquipmentSearch.Results.Count);
    }
    [Fact] public async Task SearchFollowsSharedPresetAndKeepsFractionalRollOnRefresh()
    {
        using var database=new TestDatabase();using var db=database.CreateContext();
        var item=Item(1,"Anneau",100,EquipmentType.Ring,(Characteristic.Strength,10,31));db.Equipments.Add(item);
        db.Runes.Add(new(10){Name="Rune Fo",Characteristic=Characteristic.Strength});
        db.CoefficientObservations.Add(new(){DofusDbId=1,ServerName="Kourial",CoefficientPercent=100,ObservedAtUtc=DateTime.UtcNow,Source=CoefficientSource.InGameAutomatic});await db.SaveChangesAsync();
        var priority=new TestDataPriorityProvider();var prices=new MarketPriceService(db,priority);var settings=new Conservative();
        using var provider=new ServiceCollection().AddSingleton(new ItemsService(db,null!,null!,null!,null!)).AddSingleton(prices)
            .AddSingleton(new CoefficientService(db,priority)).AddSingleton(new CraftCostService(prices)).AddSingleton(new CrushService(database))
            .AddSingleton<IBestCrushSettingsProvider>(settings).AddSingleton<EquipmentProfitabilityService>().BuildServiceProvider();
        var data=Data(provider);Assert.True(await data.FocusSearchEquipmentAsync(1));Assert.Null(data.Error);
        Assert.Equal("Kourial", data.Profitability!.Server);
        Assert.Equal(31, Assert.Single(((Equipment)data.Profitability.Item).Characteristics).To);
        void Check(string label, double strength)
        {
            Assert.Equal(label, data.Profitability!.RollLabel);
            var expected = new CrushService(database).GetCrushResult(new(){{Characteristic.Strength,strength}},100,1 / (1 + 100 * .00007301888342961738)).Single().Value;
            Assert.Equal(expected, data.Profitability.Scenario(null)!.Runes.Single().Value, 6);
        }
        Check("Jet minimum", 10);
        await data.SelectSimulationAsync("Kourial", 1, new(CrushYieldEstimationMode.Average));
        await data.RefreshAsync();
        Check("Jet moyen", 20.5);
        Assert.Null(data.SimulationFor("Brial", 1));
        Assert.Null(data.SimulationFor("Kourial", 2));
        await data.SelectSimulationAsync("Kourial", 1, new(CrushYieldEstimationMode.Maximum));
        Check("Jet maximum", 31);
        data.ResetSimulations();
        await data.RefreshAsync();
        Check("Jet minimum", 10);
    }
    [Fact]
    public async Task LateStartupUsesViewedMarketForSearchIndicatorsAndConfiguredRollUntilAPlayedServerIsKnown()
    {
        using var database = new TestDatabase();
        using var db = database.CreateContext();
        db.Equipments.Add(Item(1, "Bottes Vicieuses", 198, EquipmentType.Boots, (Characteristic.Strength, 10, 30)));
        db.Runes.Add(new(10) { Name = "Rune Fo", Characteristic = Characteristic.Strength });
        foreach (var (market, price) in new[] { ("Kourial", 12000), ("Brial", 34000) })
            db.MarketPriceObservations.Add(new() { DofusDbId = 1, ServerName = market, ObjectType = MarketObjectType.Equipment,
                Quantity = 1, Price = price, Source = MarketPriceSource.InGameAutomatic, ObservedAtUtc = DateTime.UtcNow });
        await db.SaveChangesAsync();

        var priority = new TestDataPriorityProvider();
        var pricing = new MarketPriceService(db, priority);
        using var provider = new ServiceCollection()
            .AddSingleton<IDbContextFactory<BestCrushDbContext>>(database)
            .AddSingleton(new ItemsService(db, null!, null!, null!, null!)).AddSingleton(pricing)
            .AddSingleton(new CoefficientService(db, priority)).AddSingleton(new CraftCostService(pricing))
            .AddSingleton(new CrushService(database)).AddSingleton<IBestCrushSettingsProvider>(new Conservative())
            .AddSingleton<EquipmentProfitabilityService>().BuildServiceProvider();
        var clients = new CurrentDofusClientsState();
        var window = new DofusClientWindowKey(111, 1111);
        clients.Update([new(new IntPtr(111), "Alpha - Ecaflip - 3.8.4.9 - Release", "Dofus", 0, 0, 100, 100)
            { ProcessId = 1111 }], window);
        var attribution = new WindowServerAttributionState();
        attribution.Reset(1);
        var servers = new CurrentServerState(attribution, true);
        var data = new OverlayWorkspaceService(provider.GetRequiredService<IServiceScopeFactory>(),
            servers, clients, null!, null!, new(), NullLogger<OverlayWorkspaceService>.Instance,
            rollSettings: provider.GetService<IBestCrushSettingsProvider>());
        void ContextChanged() => typeof(OverlayWorkspaceService)
            .GetMethod("ClientChanged", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(data, null);
        Assert.False(await data.FocusSearchEquipmentAsync(1));
        servers.SelectServer("Kourial");
        ContextChanged();
        await data.PrepareEquipmentSearchAsync();
        Assert.Null(data.EquipmentSearch.Error);
        data.EquipmentSearch.Text = "vicieuse";
        data.EquipmentSearch.Apply();
        data.PublishEquipmentSearchFilters(analyze: true);
        Assert.Equal("vicieuse", data.CrushingSearch.ForServer("Kourial")!.Filters.Text);
        await data.PrepareEquipmentIndicatorsAsync();
        Assert.Null(data.EquipmentSearch.IndicatorError);
        Assert.True(data.EquipmentSearch.Indicators[1].Loaded);
        Assert.True(await data.FocusSearchEquipmentAsync(1));
        Assert.Null(data.EquipmentSearch.Error);
        Assert.Equal("Jet minimum", data.Profitability!.RollLabel);
        Assert.Equal(12000, data.Profitability.Purchase);
        Assert.Null(servers.GetWindowCaptureLease(window));

        servers.SelectServer("Brial");
        ContextChanged();
        Assert.Empty(data.EquipmentSearch.Indicators);
        Assert.Empty(data.EquipmentSearch.Results);
        Assert.Null(data.Profitability);
        Assert.True(await data.FocusSearchEquipmentAsync(1));
        Assert.Equal(34000, data.Profitability!.Purchase);

        Assert.True(attribution.AssignPlayedServer(clients.SelectedClient!, "Kourial"));
        ContextChanged();
        Assert.Equal("Kourial", data.EquipmentSearchServer);
        Assert.Equal("vicieuse", data.EquipmentSearch.Text);
        Assert.True(await data.FocusSearchEquipmentAsync(1));
        Assert.Equal(12000, data.Profitability!.Purchase);
        Assert.Null(servers.GetWindowCaptureLease(window));
    }

    [Fact] public async Task CompactFiltersUseNamedIconsAndKeepSearchResultsWhenReopened()
    {
        using var bootstrap=new ServiceCollection().BuildServiceProvider();var data=Data(bootstrap);
        data.EquipmentSearch.Load([Item(1,"Anneau A",100,EquipmentType.Ring)],Runes);data.EquipmentSearch.LoadJobs([new(16,"Bijoutier",[1])]);
        data.EquipmentSearch.Apply();data.EquipmentSearch.FiltersOpen=true;
        using var provider=new ServiceCollection().AddLogging().AddSingleton(data)
            .AddSingleton(new OverlayWindowsService(data,new OverlayLayoutSettingsService(Path.Combine(Path.GetTempPath(),Guid.NewGuid()+".json"))))
            .BuildServiceProvider();
        await using var renderer=new HtmlRenderer(provider,provider.GetRequiredService<ILoggerFactory>());
        async Task<string> Html()=>await renderer.Dispatcher.InvokeAsync(async()=>WebUtility.HtmlDecode((await renderer.RenderComponentAsync<ProfitabilitySearch>()).ToHtmlString()));
        var filters=await Html();Assert.Contains("img/dofus/jobs/16.png",filters);Assert.Contains("title=\"Bijoutier\"",filters);Assert.Contains("title=\"Rune Fo\"",filters);
        Assert.Contains("bi-egg", filters);
        Assert.Contains(">Coefficient :</span>", filters);
        Assert.Contains("title=\"Connu\"", filters);
        foreach (var origin in CoefficientOriginFilter.Options) Assert.Contains(origin.Label(), filters);
        Assert.DoesNotContain("ROI",filters);Assert.Contains("Niveau minimum",filters);Assert.Contains("Mes équipements",filters);
        data.EquipmentSearch.FiltersOpen=false;var results=await Html();Assert.Contains("Anneau A",results);
        Assert.DoesNotContain("Jet moyen",results);
        Assert.DoesNotContain("Jet minimum",results);
        Assert.DoesNotContain("title=\"Anneau A",results);
    }
    [Fact]
    public async Task ItemHoverUsesAverageRollThenTracksPreviewAndPresetWithoutChangingSelection()
    {
        using var bootstrap = new ServiceCollection().BuildServiceProvider();
        var data = Data(bootstrap);
        using var services = new ServiceCollection().AddLogging().AddSingleton(data).BuildServiceProvider();
        var item = Item(17, "Test", 100, EquipmentType.Hat, (Characteristic.Strength, 10, 11));
        item.Recipe.Add(new(item, new Resource(2) { Name = "Bois" }, 1));
        var rune = new Rune(3) { Characteristic = Characteristic.Strength, Name = "Rune Fo" };
        MarketPriceObservation Price(long id, MarketObjectType type, long price) => new()
        {
            DofusDbId = id, ObjectType = type, Price = price, Source = MarketPriceSource.InGameAutomatic,
            ObservedAtUtc = DateTime.UtcNow, ServerName = "Kourial"
        };
        var calculation = new EquipmentProfitabilityResult(item, null, Price(17, MarketObjectType.Equipment, 100),
            new([new(2, "Bois", 1, new MarketPurchaseResult(220, 1, 1, new Dictionary<int, int>()))]), [], [])
        {
            PotentialRunes = [rune],
            PotentialRuneUnitValues = new Dictionary<Rune, MarketValueResult>
                { [rune] = new(20, false, [Price(3, MarketObjectType.Rune, 20)]) }
        };
        var indicators = OverlayMarketFreshness.From(item, calculation);
        data.EquipmentSearch.Load([item], [rune]);
        data.EquipmentSearch.MergeIndicators(new Dictionary<long, OverlayEquipmentIndicators> { [17] = indicators });
        var host = new OverlayWindowsService(data, null!);
        var popup = host.ResolvePopup(new("summary:17:market:Kourial", item.Name, [])
            { MarketItemId = 17, MarketServer = "Kourial", MarketGroup = "summary" });
        Assert.Equal(OverlayLayoutKind.PopupSummary, popup.LayoutKind);
        Assert.Same(indicators, popup.SummaryIndicators);
        await using var renderer = new HtmlRenderer(services, services.GetRequiredService<ILoggerFactory>());
        var root = await renderer.Dispatcher.InvokeAsync(() => renderer.RenderComponentAsync<EquipmentSearchSummary>(
            ParameterView.FromDictionary(new Dictionary<string, object?> { ["Server"] = "Kourial", ["Indicators"] = indicators })));
        async Task<string> Html() => WebUtility.HtmlDecode(await renderer.Dispatcher.InvokeAsync(root.ToHtmlString));
        var html = await Html();
        Assert.Contains("220 K", html);
        Assert.Contains("100 K", html);
        Assert.Contains("Coût retenu", html);
        Assert.Contains("[100 %]", html);
        // Average 10.5, level 100, 20 K/u, after listing tax.
        Assert.Contains("328 K", html);
        Assert.Contains("228 K", html);
        Assert.DoesNotContain("Jet ", html);
        data.PreviewCoefficient("Kourial", 17, 200);
        Assert.Contains("557 K", await Html());
        data.PreviewCoefficient("Kourial", 17, null);
        Assert.Contains("228 K", await Html());
        var fromPage = indicators with { Mode = ProfitabilityFilterMode.Craft, Ranked = new(420, 200, 220) };
        var ranked = await renderer.Dispatcher.InvokeAsync(async () => WebUtility.HtmlDecode(
            (await renderer.RenderComponentAsync<EquipmentSearchSummary>(ParameterView.FromDictionary(
                new Dictionary<string, object?> { ["Server"] = "Kourial", ["Indicators"] = fromPage }))).ToHtmlString()));
        Assert.Contains("420 K", ranked);
        Assert.Contains("200 K", ranked);
        Assert.Contains($"{100d * 200 / 220:N1} %", ranked);
        await data.SelectSimulationAsync("Kourial", 17, new(CrushYieldEstimationMode.Maximum));
        Assert.Contains("243 K", await Html());
        Assert.Null(data.Profitability);
    }

    private static OverlayWorkspaceService Data(IServiceProvider services)
    {var servers=new CurrentServerState();servers.SelectServer("Kourial");return new(services.GetRequiredService<IServiceScopeFactory>(),servers,new(),null!,null!,new(),NullLogger<OverlayWorkspaceService>.Instance,
        rollSettings: services.GetService<IBestCrushSettingsProvider>());}
    private sealed class Conservative:IBestCrushSettingsProvider
    {
        public bool EquipmentCaptureEnabled=>true;public bool RuneCaptureEnabled=>true;public bool ResourceCaptureEnabled=>true;public bool CoefficientCaptureEnabled=>true;
        public CrushYieldEstimationMode CrushYieldEstimationMode=>CrushYieldEstimationMode.Conservative;public double TargetRoiPercent=>0;public double CrushValueDiscountPercent=>0;
    }
}
