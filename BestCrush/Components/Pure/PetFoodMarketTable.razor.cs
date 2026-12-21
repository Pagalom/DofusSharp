using BestCrush.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;

namespace BestCrush.Components.Pure;

public partial class PetFoodMarketTable
{
    [Parameter] public EventCallback<IEnumerable<string>> CopyRequested { get; set; }
    [Inject] private IServiceProvider Services { get; set; } = null!;
    private FoodList _list;
    private FoodReview? _review;
    private int _revision, _purchaseRevision;
    private bool _busy;
    private string? _feedback;
    private PeriodicTimer? _clock;

    private void ClearList()
    {
        _revision++;
        _clock?.Dispose();
        _clock = null;
        _review = null;
        _feedback = null;
        _list = FoodList.All;
        _busy = false;
    }

    private void Filter()
    {
        _hidden = AllowHiding ? Preferences.Hidden(Server) : new HashSet<long>();
        var candidates = _rows.Where(row=>!_hidden.Contains(row.Food.Id) &&
            row.Food.Name.Contains(_search,StringComparison.CurrentCultureIgnoreCase));
        if (_list!=FoodList.All && _review is not null)
            candidates = _review.Rank(candidates,_list,Preferences.Hidden(Server),DateTime.UtcNow);
        _visible = _tableSort.Apply(candidates,SortValue,row=>row.Food.Name).ToList();
    }

    private async Task Choose(FoodList list, bool copy)
    {
        if (_busy || Server is not {} server) return;
        if (!copy && _list==list)
        {
            ClearList();
            _tableSort.Reset();
            Filter();
            return;
        }
        int revision=++_revision;
        _busy=true;
        _feedback=null;
        try
        {
            var review=await Market.ReviewAsync(server,_stop.Token);
            if (_disposed || revision!=_revision || Server!=server) return;
            _review=review;
            if (_list!=list) _tableSort.Reset();
            _list=list;
            Filter();
            if (_clock is null) _=TickAsync(_clock=new PeriodicTimer(TimeSpan.FromMinutes(1)));
            if (!copy || _visible.Count==0) return;
            var names=_visible.Select(row=>row.Food.Name).ToArray();
            if (CopyRequested.HasDelegate) await CopyRequested.InvokeAsync(names);
            else
            {
                var result=await Services.GetRequiredService<MarketClipboardQueue>().CopyAsync(names,Clients.SelectedClient?.Key);
                if (revision!=_revision) return;
                _feedback=result.Count==1 ? "Copié" : $"{result.Count} noms copiés";
                StateHasChanged();
                _=ClearFeedbackAsync(revision);
            }
        }
        catch (OperationCanceledException) when (_disposed) { }
        catch (Exception) { if (revision==_revision) _feedback="Liste indisponible"; }
        finally { if (revision==_revision) _busy=false; }
    }

    private async Task ClearFeedbackAsync(int revision)
    {
        try
        {
            await Task.Delay(1800,_stop.Token);
            if (!_disposed && revision==_revision) { _feedback=null; StateHasChanged(); }
        }
        catch (OperationCanceledException) { }
    }

    private async Task TickAsync(PeriodicTimer timer)
    {
        while (await timer.WaitForNextTickAsync())
        {
            if (_disposed || timer!=_clock) return;
            Filter();
            StateHasChanged();
        }
    }

    private void Purchased(string server)
    {
        if (_disposed || _list==FoodList.All) return;
        _=InvokeAsync(async () =>
        {
            if (_disposed || _review is not {} review || !string.Equals(Server,server,StringComparison.OrdinalIgnoreCase)) return;
            try
            {
                int purchase=++_purchaseRevision;
                int version=_revision;
                var habits=await Market.HabitsAsync(server,_stop.Token);
                if (_disposed || version!=_revision || purchase!=_purchaseRevision) return;
                _review=review with { Habits=habits };
                Filter();
                StateHasChanged();
            }
            catch (OperationCanceledException) when (_disposed) { }
            catch (Exception) { if (!_disposed) { _feedback="Liste indisponible"; StateHasChanged(); } }
        });
    }
}
