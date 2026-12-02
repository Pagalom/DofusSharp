using System.Reflection;
using BestCrush.Components.Pure;
using BestCrush.Domain.Models;
using BestCrush.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Rendering;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Maui.Storage;

namespace Tests.BestCrush;

public sealed class PetFoodOverlayRefinementTest
{
    private sealed class MemoryPreferences : IPreferences
    {
        private readonly Dictionary<string, object> _values=[];
        public bool ContainsKey(string key,string? sharedName=null)=>_values.ContainsKey(key);
        public void Remove(string key,string? sharedName=null)=>_values.Remove(key);
        public void Clear(string? sharedName=null)=>_values.Clear();
        public void Set<T>(string key,T value,string? sharedName=null)=>_values[key]=value!;
        public T Get<T>(string key,T defaultValue,string? sharedName=null)=>_values.TryGetValue(key,out var value)?(T)value:defaultValue;
    }
    public sealed class Host : ComponentBase
    {
        protected override void BuildRenderTree(RenderTreeBuilder builder)
        {for(int i=0;i<3;i++){builder.OpenComponent<PetFoodBudget>(0);builder.SetKey(i);builder.CloseComponent();}}
    }
    private sealed class Capture : IComponentActivator
    {
        public List<PetFoodBudget> Budgets=[];
        public IComponent CreateInstance(Type type)
        {var component=(IComponent)Activator.CreateInstance(type)!;if(component is PetFoodBudget budget)Budgets.Add(budget);return component;}
    }
    [Fact]
    public async Task FormattedBudgetCommitsOnceAndUpdatesAllThreeFields()
    {
        var settings=new BestCrushSettingsService(new MemoryPreferences());var capture=new Capture();
        using var services=new ServiceCollection().AddLogging().AddSingleton(settings).AddSingleton<IComponentActivator>(capture).BuildServiceProvider();
        await using var renderer=new HtmlRenderer(services,services.GetRequiredService<ILoggerFactory>());
        var root=await renderer.Dispatcher.InvokeAsync(()=>renderer.RenderComponentAsync<Host>());
        int changes=0;settings.PetFoodBudgetChanged+=()=>changes++;
        async Task Edit(string method,string value)=>await renderer.Dispatcher.InvokeAsync(async()=>
        {
            typeof(PetFoodBudget).GetMethod(method,BindingFlags.Instance|BindingFlags.NonPublic)!.Invoke(capture.Budgets[0],[new ChangeEventArgs{Value=value}]);
            await capture.Budgets[0].SetParametersAsync(ParameterView.Empty);
        });
        await Edit("Input","4000000");
        Assert.Null(settings.PetFoodBudgetKamas);Assert.Equal(0,changes);
        Assert.Contains("value=\"4 000 000\"",await renderer.Dispatcher.InvokeAsync(root.ToHtmlString));
        await Edit("Commit","4\u202f000\u00a0000");
        Assert.Equal(4_000_000,settings.PetFoodBudgetKamas);Assert.Equal(1,changes);
        Assert.Equal(3,(await renderer.Dispatcher.InvokeAsync(root.ToHtmlString)).Split("value=\"4 000 000\"").Length-1);
        await Edit("Commit","");Assert.Null(settings.PetFoodBudgetKamas);Assert.Equal(2,changes);
    }
    [Fact]
    public async Task LotWarningUsesThePriceOfWholeLotsAndOnlyMarksPricesAboveTheirCeiling()
    {
        MarketPriceObservation Quote(int quantity,long price)=>new(){DofusDbId=1,ServerName="A",Quantity=quantity,Price=price,
            ObjectType=MarketObjectType.Resource,Source=MarketPriceSource.Manual,ObservedAtUtc=DateTime.UtcNow};
        var row=new PetFoodMarketRow(new(){DofusDbId=1,Name="Aliment"},[Quote(1,10),Quote(10,90),Quote(100,600)],null,null,101,null){Limit=1000};
        Assert.Equal(9,row.Ceiling(1));Assert.Equal(90,row.Ceiling(10));Assert.Equal(500,row.Ceiling(100));
        Assert.True(row.IsAboveCeiling(row.Lots[0]));Assert.False(row.IsAboveCeiling(row.Lots[1]));Assert.True(row.IsAboveCeiling(row.Lots[2]));
        using var services=new ServiceCollection().AddLogging().BuildServiceProvider();
        await using var renderer=new HtmlRenderer(services,services.GetRequiredService<ILoggerFactory>());
        string html=await renderer.Dispatcher.InvokeAsync(async()=>
            (await renderer.RenderComponentAsync<PetFoodLotTable>(ParameterView.FromDictionary(new Dictionary<string,object?>{{nameof(PetFoodLotTable.Row),row}}))).ToHtmlString());
        Assert.Equal(2,html.Split("class=\"over-budget\"").Length-1);
        Assert.False((row with{Limit=null}).IsAboveCeiling(row.Lots[0]));
    }
}
