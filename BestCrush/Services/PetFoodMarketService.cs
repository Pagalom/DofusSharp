using BestCrush.Domain.Models;
using BestCrush.Domain.Services;
using Microsoft.Extensions.DependencyInjection;

namespace BestCrush.Services;

public sealed record PetFoodMarketRow(PetFoodDefinition Definition,IReadOnlyList<MarketPriceObservation> Lots,
    int? Quantity80,MarketPurchaseResult? Cost80,int? Quantity100,MarketPurchaseResult? Cost100)
{
    public PetFood Food=>new(Definition.DofusDbId,Definition.Name,Definition.DofusDbIconId,Definition.MarketType,Definition.Experience??0,Definition.Craftable);
    public long? Limit {get;init;}
    public string? Server {get;init;}
    public bool OverBudget {get;init;}
    public double? UnitCeiling=>Limit is {} limit && Quantity100 is >0 and var quantity?(double)limit/quantity:null;
    public long? Ceiling(int lot=1)=>Limit is {} limit && Quantity100 is >0 and var count && lot>0
        ? limit/(((long)count+lot-1)/lot):null;
    public MarketPriceObservation? UnitQuote=>Cost100?.UsedObservations.MinBy(q=>(double)q.Price/q.Quantity)
        ?? Lots.MinBy(q=>(double)q.Price/q.Quantity);
    public string LotTooltip=>string.Join(Environment.NewLine,Lots.OrderBy(q=>q.Quantity).Select(q=>
        $"×{q.Quantity:N0} : {q.Price:N0} K    ⤒ {(Ceiling(q.Quantity) is {} cap?$"{cap:N0} K":"—")}"));
}
public sealed record PetFoodMarketSnapshot(string Server,IReadOnlyList<PetFoodMarketRow> Rows,EquipmentProfitabilityContext Market,long? Budget);

/// <summary>One current food market shared by all views. Only four canonical lot sizes are explored.</summary>
public sealed class PetFoodMarketService : IDisposable
{
    private readonly IServiceScopeFactory _scopes;
    private readonly MarketDataChangeNotifier _prices;
    private readonly BestCrushSettingsService _settings;
    private readonly SemaphoreSlim _gate=new(1,1);
    private IReadOnlyList<PetFoodDefinition>? _definitions;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string,long> _revisions=new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string,(long Revision,PetFoodMarketSnapshot Snapshot)> _snapshots=new(StringComparer.OrdinalIgnoreCase);
    public event Action<string?>? Changed;
    public PetFoodMarketService(IServiceScopeFactory scopes,MarketDataChangeNotifier prices,BestCrushSettingsService settings)
    {_scopes=scopes;_prices=prices;_settings=settings;prices.Changed+=PriceChanged;settings.PetFoodBudgetChanged+=BudgetChanged;}
    private void PriceChanged(object? sender,MarketDataChangedEventArgs change)
    {_revisions.AddOrUpdate(change.ServerName,1,(_,revision)=>revision+1);Changed?.Invoke(change.ServerName);}
    private void BudgetChanged()=>Changed?.Invoke(null);
    public async Task<PetFoodMarketSnapshot> LoadAsync(string server,CancellationToken token)
    {
        await _gate.WaitAsync(token);
        try
        {
            var revision=_revisions.GetValueOrDefault(server);var budget=_settings.PetFoodBudgetKamas;
            if(_snapshots.TryGetValue(server,out var entry) && entry.Revision==revision)
            {
                var cached=entry.Snapshot;
                if(cached.Budget==budget)return cached;
                var updated=cached with{Rows=Rank(cached.Rows,budget),Budget=budget};
                _snapshots[server]=(revision,updated);return updated;
            }
            using var scope=_scopes.CreateScope();var services=scope.ServiceProvider;
            _definitions??=await services.GetRequiredService<PetFoodCatalogService>().SynchronizeAsync(token);
            var pricing=services.GetRequiredService<MarketPriceService>();
            var market=new EquipmentProfitabilityContext{
                ResourcePrices=await pricing.GetLatestObservationsForServerAsync(MarketObjectType.Resource,server,token,excludeUnavailableLots:true),
                RunePrices=await pricing.GetLatestObservationsForServerAsync(MarketObjectType.Rune,server,token,excludeUnavailableLots:true),
                EquipmentPrices=await pricing.GetLatestObservationsForServerAsync(MarketObjectType.Equipment,server,token,excludeUnavailableLots:true),Coefficients=[]};
            var now=DateTime.UtcNow;
            var quotes=market.ResourcePrices.Values.Concat(market.RunePrices.Values).Concat(market.EquipmentPrices.Values)
                .Where(q=>q.Price>0 && !q.IsCleared && q.ObservedAtUtc<=now && q.Quantity is 1 or 10 or 100 or 1000)
                .GroupBy(q=>(q.ObjectType,q.DofusDbId)).ToDictionary(g=>g.Key,g=>(IReadOnlyList<MarketPriceObservation>)g.OrderBy(q=>q.Quantity).ToArray());
            var definitions=_definitions;
            var rows=await Task.Run(()=>definitions.Select(food=>Build(food,quotes.GetValueOrDefault((food.MarketType,food.DofusDbId))??[])).ToArray(),token);
            var snapshot=new PetFoodMarketSnapshot(server,Rank(rows,budget).Select(row=>row with{Server=server}).ToArray(),market,budget);
            // Keep the played server and one browsed server without accumulating every server's catalog.
            if(!_snapshots.ContainsKey(server)&&_snapshots.Count>=2)_snapshots.Remove(_snapshots.Keys.First());
            _snapshots[server]=(revision,snapshot);return snapshot;
        }
        finally{_gate.Release();}
    }
    internal static PetFoodMarketRow Build(PetFoodDefinition food,IReadOnlyList<MarketPriceObservation> quotes)
    {
        int? Count(int level)=>food.Experience is >0?PetExperience.UnitsFor(food.Experience.Value,PetExperience.RequiredAtLevel(level)):null;
        var q80=Count(80);var q100=Count(100);
        return new(food,quotes,q80,q80 is {} a?PetFoodPurchasing.Buy(quotes,a):null,q100,q100 is {} b?PetFoodPurchasing.Buy(quotes,b):null);
    }
    internal static IReadOnlyList<PetFoodMarketRow> Rank(IEnumerable<PetFoodMarketRow> rows,long? budget)
    {
        var ordered=rows.OrderBy(row=>row.Cost100?.TotalCost??long.MaxValue).ThenBy(row=>row.Definition.DofusDbId).ToArray();
        return ordered.Select((row,index)=>
        {
            long? nextCost=index+1<ordered.Length?ordered[index+1].Cost100?.TotalCost:null;
            long? limit=budget??(nextCost is {} cost?(long)Math.Min(long.MaxValue,cost*1.10m):null);
            return row with{Limit=limit,OverBudget=budget is {} cap && row.Cost100?.TotalCost>cap};
        }).ToArray();
    }
    public void Dispose(){_prices.Changed-=PriceChanged;_settings.PetFoodBudgetChanged-=BudgetChanged;}
}
