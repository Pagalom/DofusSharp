using BestCrush.Domain;
using BestCrush.Models;
using BestCrush.Domain.Models;
using BestCrush.Domain.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace BestCrush.Services;

public sealed partial class OverlayWorkspaceService
{
    public OverlayEquipmentSearchState EquipmentSearch { get; } = new();
    // Price lookups may use the displayed server even before the game connection is attributed.
    public string? EquipmentSearchServer => servers.GetMarketViewServer(TargetWindow);
    private readonly CrushingSearchSynchronization _crushingSearch=new();
    private readonly Guid _overlaySearchOrigin=Guid.NewGuid();
    private int _searchSyncInitialized;
    private string? _searchSyncServer;
    public CrushingSearchSynchronization CrushingSearch
    {
        get { if(Interlocked.Exchange(ref _searchSyncInitialized,1)==0)_crushingSearch.Changed+=SharedCrushingSearchChanged;return _crushingSearch; }
    }
    public void PublishEquipmentSearchFilters(bool analyze=false)
    {
        if(EquipmentSearchServer is not {} server)return;
        _searchSyncServer=server;
        CrushingSearch.Publish(server,EquipmentSearch.ExportFilters(),analyze,_overlaySearchOrigin);
    }
    private void ReconcileEquipmentSearchServer()
    {
        var server=EquipmentSearchServer;
        if(string.Equals(server,_searchSyncServer,StringComparison.OrdinalIgnoreCase))return;
        Interlocked.Increment(ref _indicatorRevision);
        if(_searchSyncServer is not null)EquipmentSearch.ResetServer();
        else EquipmentSearch.Error=null;
        _searchSyncServer=server;
        if(server is not null && CrushingSearch.ForServer(server) is {} update)ApplyCrushingSearchUpdate(update, restoring: true);
    }
    private void SharedCrushingSearchChanged(CrushingSearchUpdate update) =>
        ApplyCrushingSearchUpdate(update, restoring: false);

    private void ApplyCrushingSearchUpdate(CrushingSearchUpdate update, bool restoring)
    {
        if(!string.Equals(update.Server,EquipmentSearchServer,StringComparison.OrdinalIgnoreCase))return;
        if(update.Results is {} results){EquipmentSearch.ImportFilters(update.Filters);EquipmentSearch.UseModuleResults(results,update.Indicators);Notify();_=PrepareEquipmentIndicatorsAsync();return;}
        if(update.IsAnalyzing || update.Error is not null)
        {EquipmentSearch.ImportFilters(update.Filters);EquipmentSearch.SetAnalysisStatus(update.IsAnalyzing,update.Error);Notify();return;}
        EquipmentSearch.SetAnalysisStatus(false);
        // Ignore our own live edits, but restore them when returning to this market.
        if(!restoring && update.Origin==_overlaySearchOrigin)return;
        EquipmentSearch.ImportFilters(update.Filters);Notify();
        if(update.Analyze)_=ApplySharedCrushingSearchAsync(update);
    }
    private async Task ApplySharedCrushingSearchAsync(CrushingSearchUpdate update)
    {
        await PrepareEquipmentSearchAsync(update.Filters.SelectedJobIds.Length > 0);
        if(!string.Equals(update.Server,EquipmentSearchServer,StringComparison.OrdinalIgnoreCase) ||
            CrushingSearch.ForServer(update.Server)?.Version!=update.Version || !EquipmentSearch.CatalogueReady)return;
        var current=CrushingSearch.ForServer(update.Server);
        if(current?.IsAnalyzing==true || current?.Error is not null || current?.Results is not null)return;
        EquipmentSearch.ImportFilters(update.Filters);
        bool applied = await ApplyEquipmentSearchAsync();
        if (CrushingSearch.ForServer(update.Server)?.Version != update.Version ||
            !string.Equals(EquipmentSearchServer, update.Server, StringComparison.OrdinalIgnoreCase)) return;
        if (!applied) { Notify(); return; }
        if(CrushingSearch.ForServer(update.Server) is {Results:{} results} completed)EquipmentSearch.UseModuleResults(results,completed.Indicators);
        Notify();
    }
    internal async Task<bool> ApplyEquipmentSearchAsync()
    {
        var filters = EquipmentSearch.ExportFilters();
        if (filters.Origins == CoefficientOrigins.Unfiltered)
        {
            EquipmentSearch.Apply();
            return EquipmentSearch.Error is null;
        }
        if (EquipmentSearchServer is not { } server)
        {
            EquipmentSearch.Error = "Sélectionnez un serveur dans BestCrush.";
            return false;
        }
        try
        {
            await _indicatorGate.WaitAsync(_stop.Token);
            try
            {
                if (server != EquipmentSearchServer || !filters.EquivalentTo(EquipmentSearch.ExportFilters())) return false;
                using var scope = scopes.CreateScope();
                // One snapshot per submission, even while unrelated HDV prices are being updated.
                var market = await LoadIndicatorMarketLockedAsync(scope.ServiceProvider, server, Volatile.Read(ref _indicatorRevision));
                if (server != EquipmentSearchServer || !filters.EquivalentTo(EquipmentSearch.ExportFilters())) return false;
                EquipmentSearch.Apply(market.Coefficients);
                return EquipmentSearch.Error is null;
            }
            finally { _indicatorGate.Release(); }
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
        catch (Exception error)
        {
            if (server == EquipmentSearchServer) EquipmentSearch.Error = "Coefficients indisponibles.";
            logger.LogWarning(error, "Unable to filter crushing search by coefficient origin");
        }
        return false;
    }

    private readonly SemaphoreSlim _searchCatalogueGate = new(1, 1);
    public async Task PrepareEquipmentSearchAsync(bool includeJobs = false)
    {
        _=CrushingSearch;
        ReconcileEquipmentSearchServer();
        try
        {
            await _searchCatalogueGate.WaitAsync(_stop.Token);
            try
            {
                using var scope = scopes.CreateScope();
                var services = scope.ServiceProvider;
                if (!EquipmentSearch.CatalogueReady)
                {
                    EquipmentSearch.Error = null;
                    await using var db = await services.GetRequiredService<IDbContextFactory<BestCrushDbContext>>().CreateDbContextAsync(_stop.Token);
                    var items = await db.Equipments.AsNoTracking().Include(e => e.Characteristics).ToArrayAsync(_stop.Token);
                    var runes = await db.Runes.AsNoTracking().ToArrayAsync(_stop.Token);
                    EquipmentSearch.Load(items, runes);
                }
                if (includeJobs && !EquipmentSearch.JobsReady)
                {
                    try { EquipmentSearch.LoadJobs(await services.GetRequiredService<ActivityCatalogService>().GetCraftingJobsAsync(_stop.Token)); }
                    catch (Exception ex) when (!_stop.IsCancellationRequested)
                    { EquipmentSearch.JobsError = "Métiers indisponibles"; logger.LogWarning(ex, "Overlay craft job catalogue unavailable"); }
                }
            }
            finally { _searchCatalogueGate.Release(); }
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
        catch (Exception ex)
        { EquipmentSearch.Error = "Recherche indisponible. Réessayez."; logger.LogWarning(ex, "Overlay equipment catalogue unavailable"); }
        finally { Notify(); }
    }
    public void PublishEquipmentSearchCatalogue(IEnumerable<Equipment> items)
    {
        EquipmentSearch.Merge(items);
        Notify();
    }
    public async Task<bool> FocusSearchEquipmentAsync(long id)
    {
        var server = EquipmentSearchServer;
        var window = TargetWindow;
        if (server is null) { EquipmentSearch.Error = "Sélectionnez un serveur dans BestCrush."; Notify(); return false; }
        var intent = Interlocked.Increment(ref _focusIntent);
        try
        {
            using var scope = scopes.CreateScope();
            var item = await scope.ServiceProvider.GetRequiredService<ItemsService>().GetEquipmentAsync(id, _stop.Token);
            if (item is null || intent != FocusVersion || server != EquipmentSearchServer || window != TargetWindow) return false;
            EquipmentSearch.Error = null;
            await FocusAsync(item, server,show:false);
            return true;
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested) { return false; }
        catch (Exception ex)
        { EquipmentSearch.Error = "Objet indisponible. Réessayez."; logger.LogWarning(ex, "Overlay search focus unavailable for {ItemId}", id); Notify(); return false; }
    }
}
