using BestCrush.Services;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.Logging;
using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;
using Microsoft.Extensions.DependencyInjection;

namespace BestCrush.Components.Pure;

public partial class ItemEconomicGraphDialog
{
    private ItemEconomicGraphRequest? _request;
    private ItemEconomicGraphSnapshot? _snapshot;
    private CancellationTokenSource? _load, _refresh;
    private bool _loading, _disposed, _iterations;
    private string? _error;
    private int _horizon = 50, _days = 60;
    private ElementReference _dialog;
    private IJSObjectReference? _js, _focus;
    private bool _focusPending, _focusing;
    private long _focusGeneration;

    protected override void OnInitialized()
    {
        GraphState.Changed += RequestChanged;
        MarketChanges.Changed += MarketChanged;
        if (GraphState.Current is not null) RequestChanged();
    }

    private void RequestChanged() => _ = InvokeAsync(async () =>
    {
        if (_disposed) return;
        _load?.Cancel();
        _refresh?.Cancel();
        _request = GraphState.Current;
        _snapshot = null;
        _error = null;
        _iterations = _request?.Crushing == true;
        _focusPending = _request is not null;
        _focusGeneration++;
        await ReleaseFocusAsync();
        if (_request is not null) await ReloadAsync();
        StateHasChanged();
    });

    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        if (!_focusPending || _focusing || _request is null || _disposed || Services.GetService<IJSRuntime>() is not { } js) return;
        _focusing = true;
        long generation = _focusGeneration;
        try
        {
            _js ??= await js.InvokeAsync<IJSObjectReference>("import", "./js/equipment-graph.js");
            if (_disposed || generation != _focusGeneration) return;
            var handle = await _js.InvokeAsync<IJSObjectReference>("attach", _dialog);
            if (_disposed || generation != _focusGeneration)
            { await handle.InvokeVoidAsync("dispose"); await handle.DisposeAsync(); return; }
            _focus = handle;
            _focusPending = false;
        }
        catch (Exception error) when (error is JSException or InvalidOperationException or ObjectDisposedException) { }
        finally { _focusing = false; }
    }

    private async Task ReleaseFocusAsync()
    {
        if (_focus is not { } focus) return;
        _focus = null;
        try { await focus.InvokeVoidAsync("dispose"); await focus.DisposeAsync(); }
        catch (Exception error) when (error is JSException or ObjectDisposedException) { }
    }

    private async Task ReloadAsync()
    {
        if (_disposed || _request is not { } request) return;
        _load?.Cancel();
        _load?.Dispose();
        var source = _load = new();
        _loading = true;
        _error = null;
        StateHasChanged();
        try
        {
            var snapshot = await Graphs.LoadAsync(request, source.Token);
            if (_disposed || source.IsCancellationRequested || !ReferenceEquals(_request, request)) return;
            _snapshot = snapshot;
            if (!snapshot.CanCrush) _iterations = false;
        }
        catch (OperationCanceledException) when (source.IsCancellationRequested) { }
        catch (Exception error)
        {
            if (source.IsCancellationRequested || _disposed || !ReferenceEquals(_request, request)) return;
            Logger.LogWarning(error, "Could not load item economic graph");
            _error = "Graphique indisponible.";
        }
        finally
        {
            if (ReferenceEquals(_load, source) && !_disposed)
            {
                _loading = false;
                StateHasChanged();
            }
        }
    }

    private void MarketChanged(object? sender, MarketDataChangedEventArgs change)
    {
        if (_disposed || _request is not { } request || !string.Equals(request.ServerName, change.ServerName, StringComparison.OrdinalIgnoreCase)) return;
        if (change.DofusDbId != 0 && (change.ObjectType != request.ObjectType || change.DofusDbId != request.ItemId) &&
            _snapshot?.Dependencies.Contains((change.ObjectType, change.DofusDbId)) != true) return;
        _ = InvokeAsync(async () =>
        {
            if (_disposed || !ReferenceEquals(request, _request)) return;
            _refresh?.Cancel();
            _refresh?.Dispose();
            var source = _refresh = new();
            try
            {
                await Task.Delay(750, source.Token);
                if (!_disposed && !source.IsCancellationRequested && ReferenceEquals(request, _request)) await ReloadAsync();
            }
            catch (OperationCanceledException) when (source.IsCancellationRequested) { }
        });
    }

    private void KeyDown(KeyboardEventArgs args)
    {
        if (args.Key == "Escape") GraphState.Close();
    }

    public async ValueTask DisposeAsync()
    {
        _disposed = true;
        GraphState.Changed -= RequestChanged;
        MarketChanges.Changed -= MarketChanged;
        _load?.Cancel(); _load?.Dispose();
        _refresh?.Cancel(); _refresh?.Dispose();
        await ReleaseFocusAsync();
        if (_js is not null)
            try { await _js.DisposeAsync(); } catch (Exception error) when (error is JSException or ObjectDisposedException) { }
    }
}
