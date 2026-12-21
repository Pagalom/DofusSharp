using System.Net;
using System.Reflection;
using System.Text.RegularExpressions;
using BestCrush.Components.Pages;
using BestCrush.Components.Pure;
using BestCrush.Domain;
using BestCrush.Domain.Models;
using BestCrush.Domain.Services;
using BestCrush.Services;
using BestCrush.Models;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Tests.BestCrush.Utils;

namespace Tests.BestCrush;

public sealed class ForgemagingWorkspaceTest
{
    private const BindingFlags Hidden = BindingFlags.Instance | BindingFlags.NonPublic;
    private sealed class PriorityStub : IDataPriorityProvider { public DataPriority Priority { get; set; } = DataPriority.InGameAutomatic; }
    private sealed class Capture : IComponentActivator
    {
        public ForgemagingWorkspace Workspace = null!;
        public CrushingItemDetail CrushingDetail = null!;
        public ServiceResult Result = null!;
        public IComponent CreateInstance(Type type)
        {
            var component = (IComponent)Activator.CreateInstance(type)!;
            if (component is ForgemagingWorkspace workspace) Workspace = workspace;
            if (component is CrushingItemDetail detail) CrushingDetail = detail;
            if (component is ServiceResult result) Result = result;
            return component;
        }
    }
    private static async Task Seed(TestDatabase database)
    {
        await using var db = database.CreateContext();
        var item = new Equipment(1) { Name = "Objet de test", Level = 200 };
        item.Characteristics.Add(new(item, Characteristic.Strength, 0, 20)); db.Equipments.Add(item);
        db.Runes.AddRange(new Rune(10) { Name = "Rune Fo", Characteristic = Characteristic.Strength, DofusDbIconId = 78043 },
            new Rune(11) { Name = "Rune Pa Fo", Characteristic = Characteristic.Strength },
            new Rune(12) { Name = "Rune Ra Fo", Characteristic = Characteristic.Strength },
            new Rune(13) { Name = "Rune Cha", Characteristic = Characteristic.Chance });
        foreach (var server in new[] { "A", "B" })
        foreach (long id in new[] { 10L, 11L }) db.MarketPriceObservations.Add(new() { ObjectType = MarketObjectType.Rune,
            DofusDbId = id, ServerName = server, Price = server == "A" ? 100 : 1000, Quantity = 10,
            Source = MarketPriceSource.InGameAutomatic, ObservedAtUtc = DateTime.UtcNow });
        foreach (var server in new[] { "A", "B" })
            db.MarketPriceObservations.Add(Utils.EconomicTestData.Price(10, 1, server == "A" ? 11 : 101,
                server: server, type: MarketObjectType.Rune, at: DateTime.UtcNow));
        await db.SaveChangesAsync();
    }
    private static ServiceCollection Services(TestDatabase database, Capture capture, string path)
    {
        var services = new ServiceCollection(); services.AddLogging(); services.AddSingleton<IComponentActivator>(capture);
        services.AddSingleton(new ForgemagingSessionStore(path)); services.AddSingleton<MarketDataChangeNotifier>();
        services.AddSingleton<IDataPriorityProvider>(new PriorityStub()); services.AddScoped(_ => database.CreateContext());
        services.AddScoped<MarketPriceService>(); services.AddScoped<ForgemagingDataService>(); return services;
    }

    [Fact]
    public async Task CrushingDetailLocksOwnedRollAndOnlyShowsSimulationControlsForCatalogue()
    {
        using var database = new TestDatabase();
        await Seed(database);
        string path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".json");
        var capture = new Capture();
        var services = Services(database, capture, path);
        services.AddScoped<CoefficientService>();
        await using (var db = database.CreateContext())
        {
            db.CoefficientObservations.Add(new() { DofusDbId = 1, ServerName = "A", Source = CoefficientSource.InGameAutomatic,
                ObservedAtUtc = DateTime.UtcNow, CoefficientPercent = 200 });
            db.MarketPriceObservations.Add(Utils.EconomicTestData.Price(1, 1, 100,
                server: "A", type: MarketObjectType.Equipment, at: DateTime.UtcNow));
            db.MarketPriceObservations.Add(new() { ObjectType = MarketObjectType.Rune,
                DofusDbId = 10, ServerName = "A", Price = 999, Quantity = 1,
                Source = MarketPriceSource.Manual, ObservedAtUtc = DateTime.UtcNow.AddSeconds(1) });
            await db.SaveChangesAsync();
        }
        await using var provider = services.BuildServiceProvider();
        await using var renderer = new HtmlRenderer(provider, provider.GetRequiredService<ILoggerFactory>());
        var item = new Equipment(1) { Name = "Objet", Level = 200 };
        item.Characteristics.Add(new(item, Characteristic.Strength, 0, 20));
        var owned = new OwnedForgemagingEquipment("instance", item, "inventory", 1,
            [new() { Characteristic = Characteristic.Strength, Current = 19, Minimum = 0, Maximum = 20 }],
            false, [], null, null, true, true, 0, 0, false);
        async Task<string> RenderDetailAsync(OwnedForgemagingEquipment? instance)
        {
            var parameters = new Dictionary<string, object?> { ["Equipment"] = item, ["ServerName"] = "A", ["Owned"] = instance };
            var root = await renderer.Dispatcher.InvokeAsync(() => renderer.RenderComponentAsync<CrushingItemDetail>(
                ParameterView.FromDictionary(parameters)));
            return WebUtility.HtmlDecode(await renderer.Dispatcher.InvokeAsync(root.ToHtmlString));
        }
        string catalogue = await RenderDetailAsync(null);
        Assert.Contains("Jet minimum", catalogue);
        Assert.Contains("Jet moyen", catalogue);
        Assert.Contains("Jet maximum", catalogue);
        Assert.Contains("+ Exo", catalogue);
        Assert.Matches("Prix de vente conseillé</dt>\\s*<dd[^>]*>99 K", catalogue);
        Assert.Contains("Total kamas sans focus", catalogue);
        Assert.DoesNotMatch("(?s)<tbody[^>]*>.*?crush-multiplier.*?</tbody>", catalogue);
        Assert.DoesNotContain("Multiplicateur selon le focus", catalogue);
        Assert.Contains("img/runes/78043.png", catalogue);
        Assert.Contains(">10 K</td>", catalogue);
        Assert.DoesNotContain(">998 K</td>", catalogue);
        string stock = await RenderDetailAsync(owned);
        Assert.Contains(">19</strong>", stock);
        Assert.DoesNotContain("Jet maximum", stock);
        Assert.DoesNotContain("+ Exo", stock);
        Assert.DoesNotContain("Jet de simulation", stock);

        var cardParameters = new Dictionary<string, object?>
        {
            ["Equipment"] = item, ["ServerName"] = "A", ["InitiallyExpanded"] = true,
            ["Identity"] = (RenderFragment)(builder => builder.AddContent(0, item.Name)),
            ["RankedSummary"] = new CrushingResultSummary(450, 350, 100)
        };
        var card = await renderer.Dispatcher.InvokeAsync(() => renderer.RenderComponentAsync<CrushingResultCard>(
            ParameterView.FromDictionary(cardParameters)));
        async Task<string> CardHtml() => WebUtility.HtmlDecode(await renderer.Dispatcher.InvokeAsync(card.ToHtmlString));
        var before = await CardHtml();
        Assert.Single(Regex.Matches(before, ">Gain estimé<"));
        Assert.Single(Regex.Matches(before, ">Rentabilité<"));
        Assert.Single(Regex.Matches(before, ">Valeur des runes<"));
        Assert.Single(Regex.Matches(before, ">Coefficient<"));
        const double scale = 1 / (1 + 200 * 204 * .0000007022);
        Assert.Contains($"{607.6 * scale - 100:N0} K</strong>", before);
        Assert.DoesNotContain("350 K</strong>", before);

        var setPreset = typeof(CrushingItemDetail).GetMethod("SetPreset", Hidden)!;
        var maximum = Enum.Parse(setPreset.GetParameters().Single().ParameterType, "Maximum");
        await renderer.Dispatcher.InvokeAsync(() => (Task)setPreset.Invoke(capture.CrushingDetail, [maximum])!);
        var after = await CardHtml();
        Assert.Contains($"{1195.6 * scale:N0} K</strong>", after);
        Assert.Contains($"{1195.6 * scale - 100:N0} K</strong>", after);
        Assert.Contains($"{1195.6 * scale - 100:N1} %</strong>", after);
    }

    [Theory]
    [InlineData(ProfitabilityFilterMode.Best, 569333, 988000, "Craft")]
    [InlineData(ProfitabilityFilterMode.Best, 988000, 569333, "Achat")]
    [InlineData(ProfitabilityFilterMode.Purchase, 569333, 988000, "Achat")]
    [InlineData(ProfitabilityFilterMode.Craft, 988000, 569333, "Craft")]
    public async Task CrushHeaderShowsBothMarginsAndOnlyTheRetainedRoute(
        ProfitabilityFilterMode mode, long craft, long purchase, string chosen)
    {
        using var database = new TestDatabase();
        await Seed(database);
        await using (var db = database.CreateContext())
        {
            db.MarketPriceObservations.Add(EconomicTestData.Price(1, 1, purchase, server: "A",
                type: MarketObjectType.Equipment, at: DateTime.UtcNow));
            await db.SaveChangesAsync();
        }
        var services = Services(database, new Capture(), Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".json"));
        services.AddScoped<CoefficientService>();
        await using var provider = services.BuildServiceProvider();
        await using var renderer = new HtmlRenderer(provider, provider.GetRequiredService<ILoggerFactory>());
        var item = new Equipment(1) { Name = "Objet", Level = 154 };
        item.Recipe.Add(new(item, new Resource(2) { Name = "Bois" }, 1));
        item.Characteristics.Add(new(item, Characteristic.Strength, 10, 20));
        var cost = chosen == "Craft" ? craft : purchase;
        async Task<string> Render(bool expanded)
        {
            var parameters = new Dictionary<string, object?>
            {
                ["Equipment"] = item, ["ServerName"] = "A", ["InitiallyExpanded"] = expanded,
                ["Identity"] = (RenderFragment)(builder => builder.AddContent(0, item.Name)),
                ["Mode"] = mode,
                ["Coefficient"] = new CoefficientObservation { DofusDbId = 1, ServerName = "A", ObservedAtUtc = new DateTime(2026, 12, 21, 12, 0, 0, DateTimeKind.Local).ToUniversalTime(), CoefficientPercent = 392, Source = CoefficientSource.DofocusInitial },
                ["Purchase"] = EconomicTestData.Price(1, 1, purchase, type: MarketObjectType.Equipment),
                ["Craft"] = new CraftCostResult([new(2, "Bois", 1, new MarketPurchaseResult(craft, 1, 1, new Dictionary<int,int>()))]),
                ["RankedSummary"] = new CrushingResultSummary(607259, 607259 - cost, cost)
            };
            var card = await renderer.Dispatcher.InvokeAsync(() => renderer.RenderComponentAsync<CrushingResultCard>(
                ParameterView.FromDictionary(parameters)));
            return WebUtility.HtmlDecode(await renderer.Dispatcher.InvokeAsync(card.ToHtmlString));
        }
        var header = await Render(false);
        Assert.Single(Regex.Matches(header, "Coût retenu"));
        Assert.Contains($"</i>{chosen}</small>", header);
        Assert.Contains($"data-bs-title=\"{37926:+#,0} K · {6.7:+0.0} %\"", header);
        Assert.Contains($"data-bs-title=\"-{380741:#,0} K · -{38.5:0.0} %\"", header);
        Assert.Contains("data-bs-title=\"précédent coeff réel : 392% date : 21/12/26\"", header);
        Assert.DoesNotContain("Prix de vente conseillé", header);
        var expandedCard = await Render(true);
        var split = expandedCard.Split("</summary>");
        Assert.Contains($"</i>{chosen}</small>", split[0]);
        Assert.DoesNotContain("Prix de vente conseillé", split[0]);
        Assert.Contains("Prix de vente conseillé", split[1]);
    }

    [Fact]
    public async Task CrushingCardUsesTheChosenScenarioUntilResetOrJetBecomesInvalid()
    {
        using var database = new TestDatabase();
        await Seed(database);
        await using (var db = database.CreateContext())
        {
            db.MarketPriceObservations.AddRange(
                EconomicTestData.Price(13, 1, 100, server: "A", type: MarketObjectType.Rune, at: DateTime.UtcNow),
                EconomicTestData.Price(1, 1, 100, server: "A", type: MarketObjectType.Equipment, at: DateTime.UtcNow));
            await db.SaveChangesAsync();
        }
        var capture = new Capture();
        var services = Services(database, capture, Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".json"));
        services.AddScoped<CoefficientService>();
        using var bootstrap = new ServiceCollection().BuildServiceProvider();
        var workspace = new OverlayWorkspaceService(bootstrap.GetRequiredService<IServiceScopeFactory>(),
            new CurrentServerState(), new CurrentDofusClientsState(), null!, null!, new MarketDataChangeNotifier(),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<OverlayWorkspaceService>.Instance);
        services.AddSingleton(workspace);
        await using var provider = services.BuildServiceProvider();
        await using var renderer = new HtmlRenderer(provider, provider.GetRequiredService<ILoggerFactory>());
        var item = new Equipment(1) { Name = "Objet", Level = 200 };
        item.Characteristics.Add(new(item, Characteristic.Strength, 0, 21));
        item.Characteristics.Add(new(item, Characteristic.Chance, 10, 10));
        var card = await renderer.Dispatcher.InvokeAsync(() => renderer.RenderComponentAsync<CrushingResultCard>(
            ParameterView.FromDictionary(new Dictionary<string, object?>
            {
                ["Equipment"] = item, ["ServerName"] = "A", ["InitiallyExpanded"] = true,
                ["Identity"] = (RenderFragment)(builder => builder.AddContent(0, item.Name))
            })));
        async Task<string> Html() => WebUtility.HtmlDecode(await renderer.Dispatcher.InvokeAsync(card.ToHtmlString));
        Task Select(Characteristic? stat) => renderer.Dispatcher.InvokeAsync(() =>
            (Task)typeof(CrushingItemDetail).GetMethod("SelectFocus", Hidden)!.Invoke(capture.CrushingDetail, [stat])!);
        CrushingRollEstimate Estimate() => (CrushingRollEstimate)typeof(CrushingItemDetail)
            .GetField("_estimate", Hidden)!.GetValue(capture.CrushingDetail)!;
        var estimate = Estimate();
        Assert.Equal(Characteristic.Chance, estimate.Best!.Focus);
        var force = estimate.Lines.Single(row => row.Stat == Characteristic.Strength).FocusValue!.Value;
        await Select(Characteristic.Strength);
        var html = await Html();
        Assert.Contains("aria-pressed=\"true\"", html);
        Assert.Contains("aria-label=\"Focus Force\"", html);
        Assert.Contains($"{force:N0} K</strong>", html);
        Assert.Contains($"{force - 100:N0} K</strong>", html);
        Assert.Contains($"{force - 100:N1} %</strong>", html);
        Task Toggle() => renderer.Dispatcher.InvokeAsync(() =>
            (Task)typeof(ServiceResult).GetMethod("Toggle", Hidden)!.Invoke(capture.Result, null)!);
        await Toggle();
        Assert.Contains($"{force:N0} K</strong>", await Html());
        await using (var db = database.CreateContext())
        {
            db.MarketPriceObservations.Add(EconomicTestData.Price(1, 1, 125,
                server: "A", type: MarketObjectType.Equipment, at: DateTime.UtcNow));
            await db.SaveChangesAsync();
        }
        provider.GetRequiredService<MarketDataChangeNotifier>().Notify(MarketObjectType.Equipment, 1, "A");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (!(await Html()).Contains($"{force - 125:N0} K</strong>")) await Task.Delay(20, timeout.Token);
        await Toggle();
        Assert.Contains("aria-label=\"Focus Force\"", await Html());
        await Select(null);
        html = await Html();
        Assert.DoesNotContain("class=\"crush-summary-focus\"", html);
        Assert.Contains($"{estimate.StandardTotal:N0} K</strong>", html);
        await Select(null);
        Assert.Contains($"{estimate.Best.Value:N0} K</strong>", await Html());
        await Select(Characteristic.Strength);
        var preset = typeof(CrushingItemDetail).GetMethod("SetPreset", Hidden)!;
        Task Set(string name) => renderer.Dispatcher.InvokeAsync(() => (Task)preset.Invoke(capture.CrushingDetail,
            [Enum.Parse(preset.GetParameters().Single().ParameterType, name)])!);
        await Set("Maximum");
        Assert.Equal(CrushYieldEstimationMode.Maximum, workspace.SimulationFor("A", 1)!.Preset);
        await workspace.SelectSimulationAsync("A", 1, new(CrushYieldEstimationMode.Average));
        Assert.Contains("value=\"10.5\"", await Html());
        Assert.Contains("aria-label=\"Focus Force\"", await Html());
        await Set("Conservative");
        Assert.Contains("aria-label=\"Focus Chance\"", await Html());
        await Select(Characteristic.Strength);
        Assert.DoesNotMatch("<button[^>]*class=\"crush-choice[^>]*aria-pressed=\"true\"", await Html());
    }

    [Fact]
    public async Task WorkshopUsesOnlyObservedRollAndRefreshesPricesWithoutManualAction()
    {
        using var database=new TestDatabase();await Seed(database);
        string folder=Path.Combine(Path.GetTempPath(),"fm-auto-"+Guid.NewGuid());
        string path=Path.Combine(folder,"sessions.json");
        var clients=new CurrentDofusClientsState();var window=new DofusClientWindowKey(111,1);
        clients.Update([new(new IntPtr(window.Handle),"Pagalom - Eniripsa - 3.7.13.17 - Release","Dofus",0,0,100,100){ProcessId=window.ProcessId}],window);
        var servers=new CurrentServerState();servers.SelectServer("A");
        var capture=new Capture();var services=Services(database,capture,path);
        services.AddSingleton(clients);services.AddSingleton(servers);services.AddSingleton<LiveDofusClientNetworkBindings>();
        services.AddSingleton(new ActivityCatalogService(Moq.Mock.Of<DofusSharp.DofusDb.ApiClients.IDofusDbClientsFactory>(),
            Moq.Mock.Of<IHttpClientFactory>(),folder));
        services.AddSingleton<LiveForgemagingService>();
        try
        {
            await using var provider=services.BuildServiceProvider();
            var live=provider.GetRequiredService<LiveForgemagingService>();
            // Fixed validated effect metadata; the test never contacts the public catalogue.
            typeof(LiveForgemagingService).GetField("_effects",Hidden)!.SetValue(live,
                new Dictionary<ulong,ForgemagingEffectDefinition>{{118,new(118,Characteristic.Strength,1)}});
            var store=provider.GetRequiredService<ForgemagingSessionStore>();
            store.Save("A",new(){ItemId=1,ItemName="Manuel",Level=200,Sink=4,
                Lines=[new(){Characteristic=Characteristic.Strength,Minimum=0,Maximum=20,Current=5,Target=20}]});
            await using var renderer=new HtmlRenderer(provider,provider.GetRequiredService<ILoggerFactory>());
            var root=await renderer.Dispatcher.InvokeAsync(()=>renderer.RenderComponentAsync<ForgemagingWorkspace>(
                ParameterView.FromDictionary(new Dictionary<string,object?>{{"ServerName","A"}})));
            async Task<string> Html()=>await renderer.Dispatcher.InvokeAsync(root.ToHtmlString);
            async Task Until(Func<bool> condition)
            {
                using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(8));
                while(!await renderer.Dispatcher.InvokeAsync(condition))await Task.Delay(10,timeout.Token);
            }
            DofusWireMessage Wire(string direction,string key,byte[] body)=>new(direction,key,body,DateTime.UtcNow,
                servers.GetCaptureLease(),1,ConnectionId:1,CandidateWindow:window,SyntheticWindowForReplay:true);
            byte[] V(int field,ulong value) { List<byte> bytes=[(byte)(field*8)];do{bytes.Add((byte)((value&127)|(value>=128?128UL:0)));value>>=7;}while(value>0);return bytes.ToArray(); }
            byte[] B(int field,byte[] bytes)=>[(byte)(field*8+2),(byte)bytes.Length,..bytes];
            byte[] item=[..V(3,1),..V(4,1),..V(5,500),..B(7,[..V(5,8),..V(10,118)])];
            byte[] description=[21,0,0,0,0,..B(3,[..B(1,item),..V(4,63)])];
            void Deposit()
            {
                live.Observe(Wire("C→S","jys",[..V(1,500),..V(3,1)]));
                live.Observe(Wire("S→C","kch",description));
            }
            Assert.Null(Field<ForgemagingSession?>(capture.Workspace, "_session"));
            string standby = WebUtility.HtmlDecode(await Html());
            Assert.DoesNotContain("Suivi manuel", standby);
            Assert.DoesNotContain("Manuel", standby);
            live.Observe(Wire("S→C","kch",description));
            live.Observe(Wire("C→S","jys",[..V(1,500),..V(3,1)]) with { CandidateWindow = new(999, 9) });
            Assert.False(live.View("A").CanTrack);
            Deposit();
            await Until(() => Field<ForgemagingSession?>(capture.Workspace, "_session") is not null);
            Assert.Equal(8, Field<ForgemagingSession>(capture.Workspace, "_session").Lines.Single().Current);
            Assert.Equal(5, store.Get("A")!.Lines.Single().Current);
            var html = WebUtility.HtmlDecode(await Html());
            Assert.Contains("Prochaine étape", html);
            Assert.Contains("data-bs-title=\"Rune Fo · +1 Force\"", html);
            Assert.Contains("/servers/A?item=1&owned=true&instance=" + ForgemagedEquipmentStock.InstanceKey("A", 1, 500), html);
            Assert.DoesNotContain("Actualiser les données", html);
            Assert.DoesNotContain("Détail du jet", html);
            Assert.DoesNotContain("Jet actuel :", html);
            Assert.Contains("Objectif : Force", html);

            var recording = live.View("A").Session!.GameRecordingId!;
            await renderer.Dispatcher.InvokeAsync(() => (Task)typeof(ForgemagingWorkspace).GetMethod("AddExtraAsync", Hidden)!
                .Invoke(capture.Workspace, [Characteristic.Chance])!);
            await Until(() => Field<ForgemagingSession>(capture.Workspace, "_session").Lines.Any(l => l.Characteristic == Characteristic.Chance));
            Assert.Contains("Supprimer l’objectif : Chance", WebUtility.HtmlDecode(await Html()));
            Assert.DoesNotContain("Supprimer l’objectif : Force", WebUtility.HtmlDecode(await Html()));
            var added = live.View("A").Session!.Lines.Single(l => l.Characteristic == Characteristic.Chance);
            Assert.Equal(0, added.Current); Assert.Equal(0, added.Target);
            Assert.Contains(store.GetObserved("A", 1, recording)!.Lines, l => l.Characteristic == Characteristic.Chance);
            // A stale overlay callback must not delete another session's goal.
            await live.RemoveGoalLineAsync("old-recording", Characteristic.Chance);
            Assert.Contains(live.View("A").Session!.Lines, l => l.Characteristic == Characteristic.Chance);
            await live.RemoveGoalLineAsync(recording, Characteristic.Strength);
            Assert.Contains(live.View("A").Session!.Lines, l => l.Characteristic == Characteristic.Strength);
            // Overlay and module use this same service; its event updates the module view.
            await live.RemoveGoalLineAsync(recording, Characteristic.Chance);
            await Until(() => Field<ForgemagingSession>(capture.Workspace, "_session").Lines.All(l => l.Characteristic != Characteristic.Chance));
            Assert.DoesNotContain(store.GetObserved("A", 1, recording)!.Lines, l => l.Characteristic == Characteristic.Chance);
            await live.AddExtraLineAsync(recording, Characteristic.Chance);
            await Until(() => Field<ForgemagingSession>(capture.Workspace, "_session").Lines.Any(l => l.Characteristic == Characteristic.Chance));
            await renderer.Dispatcher.InvokeAsync(() => (Task)typeof(ForgemagingWorkspace).GetMethod("RemoveExtraAsync", Hidden)!
                .Invoke(capture.Workspace, [Characteristic.Chance])!);
            Assert.DoesNotContain(live.View("A").Session!.Lines, l => l.Characteristic == Characteristic.Chance);
            Assert.DoesNotContain(store.GetObserved("A", 1, recording)!.Lines, l => l.Characteristic == Characteristic.Chance);
            Assert.Empty(live.View("A").Session!.Attempts);

            await renderer.Dispatcher.InvokeAsync(() =>
            {
                var workspace = capture.Workspace;
                typeof(ForgemagingWorkspace).GetField("_prepareCrushing", Hidden)!.SetValue(workspace, true);
                typeof(ForgemagingWorkspace).GetMethod("Recalculate", Hidden)!.Invoke(workspace, null);
                typeof(ComponentBase).GetMethod("StateHasChanged", Hidden)!.Invoke(workspace, null);
            });
            string preparation = WebUtility.HtmlDecode(await Html());
            Assert.DoesNotContain("Objectif : Force", preparation);
            Assert.DoesNotContain("+ Exo", preparation);
            Assert.Contains("Prochaine étape", preparation);
            Assert.Contains("Focus de concassage", preparation);
            Assert.Contains("Sans focus", preparation);
            var initial = live.View("A").Preparation;
            Assert.NotNull(initial);
            live.ChooseCrushingFocus("old-recording", new CrushingFocusChoice(null));
            live.ChooseCrushingFocus(recording, new CrushingFocusChoice(Characteristic.Chance));
            Assert.Same(initial, live.View("A").Preparation);
            live.ChooseCrushingFocus(recording, new CrushingFocusChoice(Characteristic.Strength));
            var selected = live.View("A");
            Assert.Equal(Characteristic.Strength, selected.CrushFocus?.Stat);
            Assert.NotSame(initial, selected.Preparation);
            Assert.Same(selected.Preparation, live.View("A").Preparation);
            await Until(() => ReferenceEquals(selected.Preparation, Field<CrushingPreparationPlan?>(capture.Workspace, "_crushPlan")));
            live.ChooseCrushingFocus(recording, new CrushingFocusChoice(null));
            var without = live.View("A");
            Assert.NotNull(without.CrushFocus);
            Assert.Null(without.CrushFocus.Value.Stat);
            Assert.NotSame(selected.Preparation, without.Preparation);
            await Until(() => ReferenceEquals(without.Preparation, Field<CrushingPreparationPlan?>(capture.Workspace, "_crushPlan")));
            Assert.DoesNotContain("Il manque des données pour conseiller une rune.", preparation);
            await using (var db = database.CreateContext())
            {
                db.MarketPriceObservations.Add(Utils.EconomicTestData.Price(11, 1, 4,
                    server: "A", type: MarketObjectType.Rune, at: DateTime.UtcNow));
                await db.SaveChangesAsync();
            }
            provider.GetRequiredService<MarketDataChangeNotifier>().Notify(MarketObjectType.Rune, 11, "A");
            await Until(() => Field<IReadOnlyList<ForgemagingRune>>(capture.Workspace, "_runes").Any(rune => rune.Id == 11 && rune.UnitPrice == 4));
            Assert.NotSame(without.Preparation, live.View("A").Preparation);
            Assert.Equal(without.CrushFocus, live.View("A").CrushFocus);
            // Special workshop consumables are not equipment, even when deposited as a single unit.
            await using (var db = database.CreateContext())
            {
                db.Resources.Add(new Resource(810) { Name = "Rune de Signature", Level = 1 });
                db.Resources.Add(new Resource(811) { Name = "Rune de Transcendance", Level = 1 });
                db.MarketPriceObservations.Add(Utils.EconomicTestData.Price(811, 10, 250,
                    server: "A", type: MarketObjectType.Resource, at: DateTime.UtcNow));
                await db.SaveChangesAsync();
            }
            var visit = live.View("A").Visit;
            void Special(ulong uid, ulong id, int value)
            {
                live.Observe(Wire("C→S", "jys", [..V(1,uid), ..V(3,1), ..V(13,uid)]));
                byte[] consumable = [..V(3,1), ..V(4,id), ..V(5,uid)];
                live.Observe(Wire("S→C", "kch", [21,0,0,0,0,..B(3,[..B(1,consumable),..V(4,63)])]));
                live.Observe(Wire("C→S", LiveForgemagingProtocol.ReadyKey, V(1,1)));
                live.Observe(Wire("S→C", "irx", B(3,[..V(1,0),..V(3,uid)])));
                byte[] updated = [..V(3,1),..V(4,1),..V(5,500),..B(7,[..V(5,(ulong)value),..V(10,118)])];
                live.Observe(Wire("S→C","kco",[..V(1,2),..B(2,[..V(3,0),..B(4,updated)])]));
            }
            Special(501,810,8);
            Special(502,811,11);
            await Until(() => live.View("A").Session?.Attempts.Count == 2);
            var modified = live.View("A").Session!;
            Assert.Equal(1, modified.ItemId);
            Assert.Equal(11, modified.Lines.Single(l => l.Characteristic == Characteristic.Strength).Current);
            Assert.All(modified.Attempts, a => { Assert.True(a.Rune.IsSpecial); Assert.Null(a.PredictedOdds); Assert.Equal(visit, a.Visit); });
            Assert.Equal(25, modified.Receipt.KnownCost);
            Assert.Equal(1, modified.Receipt.Unpriced);
            live.Observe(Wire("C→S","jys",[..V(1,500),..V(3,unchecked((ulong)-1L))]));
            await Until(() => live.View("A").LastSession is not null);
            Assert.False(live.View("A").CanTrack);
            Assert.Null(live.View("A").Preparation);
            Assert.Equal(2, live.View("A").LastSession!.Receipt.Count);
            live.Observe(Wire("S→C", "kbr", []));
            await Until(() => Field<ForgemagingSession?>(capture.Workspace, "_session") is null);
            Assert.Contains("Dernière FM", WebUtility.HtmlDecode(await Html()));
            Assert.DoesNotContain("Manuel", WebUtility.HtmlDecode(await Html()));
            // The same item enters the crusher. The shared description carries a UID,
            // but no pool. It must not start a new visit or replace the paused receipt.
            long activation = live.View("A").Activation;
            void DepositWithoutPool()
            {
                live.Observe(Wire("C→S", "jys", [..V(1,500), ..V(3,1), ..V(13,500)]));
                live.Observe(Wire("S→C", "kch", [..description[5..], ..V(13,500)]));
            }
            DepositWithoutPool();
            live.Observe(Wire("S→C", "kbr", []));
            live.Observe(Wire("S→C", "jyz", V(1,166)));
            DepositWithoutPool();
            await Until(() => live.View("A").CanTrack && Field<ForgemagingSession?>(capture.Workspace, "_session") is not null);
            Assert.Equal(activation + 1, live.View("A").Activation);
            Assert.DoesNotContain(live.View("A").Session!.Lines, l => l.Characteristic == Characteristic.Chance);
            Assert.NotEqual(visit, live.View("A").Visit);
            Assert.Equal(2, live.View("A").Session!.Attempts.Count);
            Assert.Contains("Passage actuel", WebUtility.HtmlDecode(await Html()));
            live.Observe(Wire("S→C","kbr",[]));
            await Until(() => live.View("A").LastSession is not null);
            servers.SelectServer("B");
            Assert.Null(live.View("B").LastSession);
            await Until(() => Field<ForgemagingSession?>(capture.Workspace, "_session") is null);
            Assert.False(live.View("A").CanTrack);
        }
        finally { if(Directory.Exists(folder))Directory.Delete(folder,true); }
    }

    private static T Field<T>(object instance, string name) => (T)instance.GetType().GetField(name, Hidden)!.GetValue(instance)!;

}
