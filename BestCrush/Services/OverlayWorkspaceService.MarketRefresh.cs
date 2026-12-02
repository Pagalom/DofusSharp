using BestCrush.Domain.Models;
using Microsoft.Extensions.Logging;

namespace BestCrush.Services;

public sealed partial class OverlayWorkspaceService
{
    private readonly object _profitRefreshSync=new();
    private readonly Dictionary<(MarketObjectType,long),MarketDataChangedEventArgs> _profitPriceChanges=[];
    private bool _profitRefreshRunning;
    internal Task ProfitPriceRefreshTask {get;private set;}=Task.CompletedTask;

    internal bool UsesPrice(MarketDataChangedEventArgs change)
    {
        if(_item is not {} item || !string.Equals(change.ServerName,_server,StringComparison.OrdinalIgnoreCase))return false;
        if(change.DofusDbId==0 || item.DofusDbId==change.DofusDbId)return true;
        var focused=Profitability?.FocusId==_focusId?Profitability:null;
        if(focused?.Ingredients.Concat(focused.RuneChecks).Any(line=>line.ItemId==change.DofusDbId)==true)return true;
        if(item is Equipment equipment)
        {
            if(change.ObjectType==MarketObjectType.Resource)return equipment.Recipe.Any(line=>line.Resource.DofusDbId==change.DofusDbId);
            if(change.ObjectType==MarketObjectType.Equipment)return equipment.EquipmentRecipe.Any(line=>line.IngredientEquipment.DofusDbId==change.DofusDbId);
            // Until the first result exists we cannot yet know all rune IDs. Recheck after it completes.
            return change.ObjectType==MarketObjectType.Rune && focused is null;
        }
        return item is CraftedProduct && change.ObjectType==MarketObjectType.Resource && focused is null;
    }

    internal void QueueProfitPriceRefresh(MarketDataChangedEventArgs change)
    {
        if(!UsesPrice(change) || _stop.IsCancellationRequested)return;
        lock(_profitRefreshSync)
        {
            _profitPriceChanges[(change.ObjectType,change.DofusDbId)]=change;
            if(_profitRefreshRunning)return;
            _profitRefreshRunning=true;
            ProfitPriceRefreshTask=Task.Run(RefreshProfitPricesAsync);
        }
    }
    private async Task RefreshProfitPricesAsync()
    {
        bool completed=false;
        try
        {
            while(!_stop.IsCancellationRequested)
            {
                await Task.Delay(120,_stop.Token);
                // A confirmation during an existing calculation must not invalidate its result.
                await _calculationGate.WaitAsync(_stop.Token);
                _calculationGate.Release();
                MarketDataChangedEventArgs[] changes;
                lock(_profitRefreshSync){changes=_profitPriceChanges.Values.ToArray();_profitPriceChanges.Clear();}
                if(changes.Any(UsesPrice))await RefreshAsync();
                lock(_profitRefreshSync)
                {
                    if(_profitPriceChanges.Count>0)continue;
                    _profitRefreshRunning=false;completed=true;return;
                }
            }
        }
        catch(OperationCanceledException) when(_stop.IsCancellationRequested){}
        catch(Exception error){logger.LogWarning(error,"Could not refresh focused market prices");}
        finally{if(!completed)lock(_profitRefreshSync){_profitRefreshRunning=false;_profitPriceChanges.Clear();}}
    }
}
