using System.Reflection;
using System.Text.RegularExpressions;
using BestCrush.Components.Pure;
using BestCrush.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Maui.Storage;

namespace Tests.BestCrush;

public sealed class DataTableSortingTest
{
    private sealed record Entry(string Name, long? Price, DateTime? Date);

    [Fact]
    public void NumericSortingKeepsMissingValuesLastInBothDirections()
    {
        Entry[] rows=[new("Missing",null,null),new("Ten",10,null),new("Two",2,null),new("Zero",0,null)];
        var sort=new TableSortState();
        Assert.Equal(rows,sort.Apply(rows,row=>row.Price));
        sort.Select("Price");
        Assert.Equal(new[]{"Zero","Two","Ten","Missing"},sort.Apply(rows,row=>row.Price).Select(row=>row.Name));
        sort.Select("Price");
        Assert.Equal(new[]{"Ten","Two","Zero","Missing"},sort.Apply(rows,row=>row.Price).Select(row=>row.Name));
        Assert.Equal("descending",sort.AriaSort("Price"));
        sort.Reset();
        Assert.Equal(rows,sort.Apply(rows,row=>row.Price));
    }

    [Fact]
    public void ChangingColumnsStartsAscendingAndDatesUseChronologicalOrder()
    {
        Entry[] rows=[new("beta",null,new(2026,1,2)),new("Alpha",null,new(2025,12,31)),new("gamma",null,null)];
        var sort=new TableSortState();sort.Select("Name");sort.Select("Name");sort.Select("Date");
        Assert.True(sort.Ascending);
        Assert.Equal(new[]{"Alpha","beta","gamma"},sort.Apply(rows,row=>row.Date).Select(row=>row.Name));
        sort.Select("Name");
        Assert.Equal(new[]{"Alpha","beta","gamma"},sort.Apply(rows,row=>row.Name).Select(row=>row.Name));
        Assert.Equal("none",sort.AriaSort("Date"));
    }

    private const BindingFlags Hidden=BindingFlags.Instance|BindingFlags.NonPublic;
    private sealed class Capture:IComponentActivator
    {
        public PetFoodMarketTable Table=null!;
        public object Pager=null!;
        public List<SortableHeader> Headers=[];
        public IComponent CreateInstance(Type type)
        {
            var component=(IComponent)Activator.CreateInstance(type)!;
            if(component is PetFoodMarketTable table)Table=table;
            if(component is SortableHeader header)Headers.Add(header);
            if(type.IsGenericType && type.GetGenericTypeDefinition()==typeof(PagedDataTable<>))Pager=component;
            return component;
        }
    }

    [Fact]
    public async Task FullFoodDataTableSortsBeforePagingAndPreservesTheSharedFoodChoice()
    {
        using var database = new Utils.TestDatabase();
        string[] copied = [];
        var copy = EventCallback.Factory.Create<IEnumerable<string>>(this,
            (IEnumerable<string> names) => { copied = names.ToArray(); });
        var capture=new Capture();var clients=new CurrentDofusClientsState();
        var foodChoice=new PetFoodPreferences();
        var rows=Enumerable.Range(1,105).Reverse().Select(id=>new PetFoodMarketRow(
            new(){DofusDbId=id,Name=$"Food{id:000}",Experience=id,MarketType=global::BestCrush.Domain.Models.MarketObjectType.Resource},[],id,null,id,null)).ToArray();
        foodChoice.Select(99,rows.Select(row=>row.Food.Id));
        var services=new ServiceCollection().AddLogging();
        services.AddScoped(_ => database.CreateDbContext());
        services.AddSingleton<IComponentActivator>(capture);
        services.AddSingleton(new BestCrushSettingsService(Moq.Mock.Of<IPreferences>()));
        services.AddSingleton(foodChoice);services.AddSingleton(clients);
        services.AddSingleton(new FoodRankingPreferences(Path.Combine(Path.GetTempPath(),Guid.NewGuid()+".json")));
        services.AddSingleton(new LiveStockService(null!,clients));
        services.AddSingleton(new OverlayWindowsService(null!,new OverlayLayoutSettingsService(Path.Combine(Path.GetTempPath(),Guid.NewGuid()+".json"))));
        services.AddSingleton<MarketDataChangeNotifier>();services.AddSingleton<PetFoodMarketService>();
        await using var provider=services.BuildServiceProvider();
        await using var renderer=new HtmlRenderer(provider,provider.GetRequiredService<ILoggerFactory>());
        var root=await renderer.Dispatcher.InvokeAsync(()=>renderer.RenderComponentAsync<PetFoodMarketTable>(
            ParameterView.FromDictionary(new Dictionary<string,object?>{{"FullSize",true},{"ShowHistory",true},{"IsActive",false},{"Server","A"},{"CopyRequested",copy}})));
        await renderer.Dispatcher.InvokeAsync(()=>
        {
            typeof(PetFoodMarketTable).GetField("_rows",Hidden)!.SetValue(capture.Table,rows);
            typeof(PetFoodMarketTable).GetMethod("Filter",Hidden)!.Invoke(capture.Table,null);
            typeof(ComponentBase).GetMethod("StateHasChanged",Hidden)!.Invoke(capture.Table,null);
        });
        string html=await renderer.Dispatcher.InvokeAsync(root.ToHtmlString);
        Assert.Contains("food-data-table",html);Assert.DoesNotContain("food-table-scroll",html);
        Assert.Equal(51,Regex.Matches(html,"<tr(?:[ >])").Count);
        Assert.Contains("Food105",html);Assert.DoesNotContain("Food001",html);
        async Task ClickExperience()=>await renderer.Dispatcher.InvokeAsync(async()=>
        {
            var header=capture.Headers.Last(header=>header.Column=="Experience");
            await (Task)typeof(SortableHeader).GetMethod("Select",Hidden)!.Invoke(header,null)!;
        });
        await ClickExperience();
        html=await renderer.Dispatcher.InvokeAsync(root.ToHtmlString);
        Assert.Contains("Food001",html);Assert.DoesNotContain("Food105",html);
        Assert.Equal(50,Regex.Matches(html,"trade-item-image inline-stock").Count);
        Assert.Equal(50,Regex.Matches(html,"stock-item-artwork").Count);
        await renderer.Dispatcher.InvokeAsync(()=>
        {
            capture.Pager.GetType().GetMethod("Next",Hidden)!.Invoke(capture.Pager,null);
            typeof(ComponentBase).GetMethod("StateHasChanged",Hidden)!.Invoke(capture.Pager,null);
        });
        html=await renderer.Dispatcher.InvokeAsync(root.ToHtmlString);
        Assert.Contains("Food051",html);Assert.DoesNotContain("Food001",html);
        await ClickExperience();
        html=await renderer.Dispatcher.InvokeAsync(root.ToHtmlString);
        Assert.Contains("Food105",html);Assert.DoesNotContain("Food001",html);
        Assert.Contains("Achats habituels", html);
        async Task Choose(FoodList list, bool copyNames) => await renderer.Dispatcher.InvokeAsync(async () =>
        {
            await (Task)typeof(PetFoodMarketTable).GetMethod("Choose", Hidden)!
                .Invoke(capture.Table, new object[]{list, copyNames})!;
            typeof(ComponentBase).GetMethod("StateHasChanged", Hidden)!.Invoke(capture.Table, null);
        });
        await Choose(FoodList.Opportunities, true);
        html = await renderer.Dispatcher.InvokeAsync(root.ToHtmlString);
        Assert.Equal(20, copied.Distinct().Count());
        Assert.All(copied, name => Assert.Contains(name, html));
        await Choose(FoodList.Usual, false);
        Assert.Contains("Aucune ressource", await renderer.Dispatcher.InvokeAsync(root.ToHtmlString));
        await Choose(FoodList.Usual, false);
        Assert.Contains("Food105", await renderer.Dispatcher.InvokeAsync(root.ToHtmlString));
        Assert.Equal(99,foodChoice.Selection.FocusedFoodId);
    }
}
