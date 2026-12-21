using BestCrush.Domain.Models;
using BestCrush.Domain.Services;
using BestCrush.Network.Protocol;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace BestCrush.Services;

public sealed partial class OverlayWorkspaceService
{
    private readonly System.Collections.Concurrent.ConcurrentDictionary<WorkspaceOverlayKind,OverlayModuleView> _modules=new();
    private PetOpportunityReport? _pets;
    public PetOpportunityReport? PetReport => _pets;
    public bool PetAnalysisLoading => Volatile.Read(ref _petLoading)!=0;
    public bool PetServerKnown => ActiveGameServer is not null;
    public string? PetMarketServer => ActiveGameServer;
    public string? PetError {get;private set;}
    private long _petRevision;
    private DateTime _petRetryAfter;
    private DateTime _petLoadedAt;
    private string? _breedingSignature;
    private CrushingPreparationPlan? _fmPlan;
    private int _pollTicks;
    private bool _petsRequested;
    private volatile bool _petDirty=true;
    private volatile bool _ownedStockDirty;
    private int _ownedRefreshing;
    private string? _ownedStockSignature;
    private void StockInputsChanged(){PetInputsChanged();_ownedStockDirty=true;Notify();}
    private async Task RefreshOwnedFocusAsync()
    {
        if(Interlocked.Exchange(ref _ownedRefreshing,1)!=0)return;
        _ownedStockDirty=false;
        try
        {
            var key=_instanceIdentity;var item=_item;var server=_server;var window=TargetWindow;var intent=FocusVersion;
            if(key is null || item is null || server is null || window is null || stock.ForWindow(window.Value) is not { } source)return;
            var entry=source.Containers.Where(c=>c.Complete && !c.Stale && c.Container is "inventory" or "bank")
                .SelectMany(c=>c.Items).FirstOrDefault(i=>i.ItemId==(ulong)item.DofusDbId && ForgemagedEquipmentStock.InstanceKey(server,item.DofusDbId,i.Uid)==key);
            if(entry is null)return;
            var signature=$"{key}:{entry.EffectIssue}:"+(entry.EffectWire is { } raw
                ? string.Join(';',raw.Select(Convert.ToHexString))
                : string.Join(';',entry.Effects?.Select(e=>$"{e.EffectCode}:{e.Value}") ?? []));
            if(signature==_ownedStockSignature)return;
            using var scope=scopes.CreateScope();var s=scope.ServiceProvider;
            var rows=await ForgemagedEquipmentStock.LoadAsync(source,server,s.GetRequiredService<ForgemagingSessionStore>(),
                s.GetRequiredService<ForgemagingDataService>(),s.GetRequiredService<ActivityCatalogService>(),
                s.GetRequiredService<CoefficientService>(),s.GetRequiredService<IBestCrushSettingsProvider>(),true,_stop.Token,item.DofusDbId);
            if(intent!=FocusVersion || TargetWindow!=window || _instanceIdentity!=key)return;
            if(rows.FirstOrDefault(r=>r.Key==key) is {Roll:not null} owned)
            {_ownedStockSignature=signature;await FocusOwnedAsync(owned,server,show:false);}
        }
        catch(Exception ex) when(!_stop.IsCancellationRequested){logger.LogDebug(ex,"Owned overlay roll refresh unavailable");}
        finally{Interlocked.Exchange(ref _ownedRefreshing,0);}
    }
    private void PetInputsChanged(){Interlocked.Increment(ref _petRevision);_petDirty=true;_petLoadedAt=default;_petRetryAfter=default;}
    public void OverlayVisibilityChanged(WorkspaceOverlayKind kind,bool visible){if(kind==WorkspaceOverlayKind.Pets)_petsRequested=visible;if(kind==WorkspaceOverlayKind.Runes)_runesRequested=visible;}
    public void ChooseFmRune(CrushingPreparationPlan displayed, long runeId) =>
        fm.ChooseCrushingRune(displayed, runeId);
    public void ChooseFmFocus(string? recording, CrushingFocusChoice? choice) =>
        fm.ChooseCrushingFocus(recording, choice);
    private IReadOnlyDictionary<int,BreedingSpecies> _mountSpecies=new Dictionary<int,BreedingSpecies>();
    private int _mountNamesLoading;
    private int _petLoading;
    private long _focusIntent;
    private bool _replayingCrush;
    private CrushHistorySessionWriteModel? _currentCrush;
    public void BeginCrush(CrushHistorySessionWriteModel? session = null)
    {
        _replayingCrush = false;
        _currentCrush = session;
    }
    public DofusClientWindowKey? TargetWindow => clients.SelectedClient?.Key;
    public event Action<string, ProfitabilityOverlaySnapshot?>? ModuleRequested;
    public void OpenModule(string slug, ProfitabilityOverlaySnapshot? item = null) => ModuleRequested?.Invoke(slug, item);
    public OverlayModuleView Module(WorkspaceOverlayKind kind) => _modules.GetValueOrDefault(kind) ??
        new(OverlayWindowsService.Title(kind),[],kind switch{
            WorkspaceOverlayKind.Crush=>"Aucun concassage relevé.",WorkspaceOverlayKind.Forgemaging=>"Déposez un objet à l’atelier.",
            WorkspaceOverlayKind.Breeding=>"Ouvrez vos enclos dans Dofus.",WorkspaceOverlayKind.Pets=>"Synchronisez l’inventaire et consultez les prix en HDV.",
            _=>"Choisissez un objectif dans BestCrush."},kind switch{WorkspaceOverlayKind.Forgemaging=>"forgemagie",WorkspaceOverlayKind.Breeding=>"elevage",WorkspaceOverlayKind.Pets=>"familiers-xp",_=>"routine"});
    public void RefreshModule(WorkspaceOverlayKind kind)
    {
        if(kind==WorkspaceOverlayKind.Runes){_runesRequested=true;RuneInputsChanged();_=LoadRuneRankingAsync();}
        if(kind==WorkspaceOverlayKind.Pets){_petsRequested=true;_=Task.Run(LoadPetsAsync);}
        if(kind==WorkspaceOverlayKind.Breeding){ReadBreeding();_=LoadMountNamesAsync();}
        if(kind==WorkspaceOverlayKind.Forgemaging)ReadFm();
        if(kind==WorkspaceOverlayKind.Journey)ReadJourney();
    }
    private async Task PollAsync(CancellationToken token)
    {
        try
        {
            while(!token.IsCancellationRequested)
            {
                await Task.Delay(1000,token);
                try
                {
                    ReadFm(); ReadBreeding();
                    if(_runesRequested && _runesDirty)_=LoadRuneRankingAsync();
                    if(_ownedStockDirty)_=RefreshOwnedFocusAsync();
                    if(++_pollTicks%5==0)ReadJourney();
                    if(_petsRequested && _petDirty)_=Task.Run(LoadPetsAsync);
                    Notify();
                }
                catch(Exception ex) when(!token.IsCancellationRequested){logger.LogWarning(ex,"Overlay live refresh failed");}
            }
        }
        catch(OperationCanceledException) when(token.IsCancellationRequested){}
        catch(Exception ex){logger.LogWarning(ex,"Overlay live readings interrupted");}
    }
    public async Task LoadOwnedAsync(bool inventoryOnly=false,long? itemId=null)
    {
        if(TargetWindow is not { } window || stock.ForWindow(window) is not {ServerName:{ } server} source)
        {Owned=[];OwnedServer=null;Notify();return;}
        using var scope=scopes.CreateScope();var s=scope.ServiceProvider;
        var result=await ForgemagedEquipmentStock.LoadAsync(source,server,s.GetRequiredService<ForgemagingSessionStore>(),
            s.GetRequiredService<ForgemagingDataService>(),s.GetRequiredService<ActivityCatalogService>(),
            s.GetRequiredService<CoefficientService>(),s.GetRequiredService<IBestCrushSettingsProvider>(),true,_stop.Token,itemId);
        if(TargetWindow==window && ReferenceEquals(source,stock.ForWindow(window)))
        {Owned=result.Where(item=>!inventoryOnly || item.Container=="inventory").Select(item=>new OverlayOwnedChoice(item)).ToArray();OwnedServer=server;Notify();}
    }
    internal async Task FocusAcquisitionAsync(ObservedEquipmentAcquisition acquisition,NetworkCaptureLease lease)
    {
        if(lease.Window is not { } window || TargetWindow!=window || !servers.IsCaptureLeaseActive(lease))return;
        // Buying from the item being compared must not switch the market view
        // to the paid cost of an owned copy. The store already has its UID.
        if(acquisition.Acquisition.Kind==EquipmentAcquisitionKind.Purchase && _window==window &&
            _item?.DofusDbId==acquisition.ItemId && _instanceIdentity is null && _origin is null &&
            string.Equals(_server,lease.ServerName,StringComparison.OrdinalIgnoreCase))return;
        var intent=Interlocked.Increment(ref _focusIntent);
        try
        {
            // The stock observer and acquisition correlation complete independently.
            for(int attempt=0;attempt<8;attempt++)
            {
                if(intent!=Volatile.Read(ref _focusIntent) || !servers.IsCaptureLeaseActive(lease) || TargetWindow!=window)return;
                if(stock.ForWindow(window) is { } source)
                {
                    using var scope=scopes.CreateScope();var s=scope.ServiceProvider;
                    var rows=await ForgemagedEquipmentStock.LoadAsync(source,lease.ServerName,s.GetRequiredService<ForgemagingSessionStore>(),
                        s.GetRequiredService<ForgemagingDataService>(),s.GetRequiredService<ActivityCatalogService>(),s.GetRequiredService<CoefficientService>(),
                        s.GetRequiredService<IBestCrushSettingsProvider>(),true,_stop.Token,acquisition.ItemId);
                    var key=ForgemagedEquipmentStock.InstanceKey(lease.ServerName,acquisition.ItemId,acquisition.Uid);
                    if(rows.FirstOrDefault(row=>row.Key==key) is { } owned && intent==Volatile.Read(ref _focusIntent) && servers.IsCaptureLeaseActive(lease) && TargetWindow==window)
                    {await FocusOwnedAsync(owned,lease.ServerName,show:false);AutomaticShowRequested?.Invoke(WorkspaceOverlayKind.Profitability);return;}
                }
                await Task.Delay(150,_stop.Token);
            }
            using var fallbackScope=scopes.CreateScope();
            var item=await fallbackScope.ServiceProvider.GetRequiredService<ItemsService>().GetEquipmentAsync(acquisition.ItemId,_stop.Token);
            if(item is not null && intent==Volatile.Read(ref _focusIntent) && servers.IsCaptureLeaseActive(lease) && TargetWindow==window)
            {
                await FocusCoreAsync(item,lease.ServerName,null,acquisition.Acquisition.Kind==EquipmentAcquisitionKind.Craft?OverlayAcquisition.Craft:OverlayAcquisition.Purchase,
                    acquisition.Acquisition.PricePaid,"Jet réel indisponible",0,true,
                    ForgemagedEquipmentStock.InstanceKey(lease.ServerName,acquisition.ItemId,acquisition.Uid));
                AutomaticShowRequested?.Invoke(WorkspaceOverlayKind.Profitability);
            }
        }
        catch(Exception ex) when(!_stop.IsCancellationRequested){logger.LogWarning(ex,"Could not focus acquired equipment");}
    }
    private void FmChanged(){ReadFm();_=FocusLiveFmAsync();Notify();}
    private async Task FocusLiveFmAsync()
    {
        var server=ActiveGameServer;var view=fm.View(server);
        if(!view.CanTrack || view.Session is not { } session || session.Lines.Any(l=>l.Current is null))return;
        var signature=$"{view.StockKey}:{session.LastObservedRollAtUtc:O}:{session.Attempts.Count}:"+
            string.Join(';',session.Lines.Select(l=>$"{l.Characteristic}:{l.Current}"));
        if(signature==_lastFm)return;
        _lastFm=signature;var intent=Interlocked.Increment(ref _focusIntent);var window=TargetWindow;
        try
        {
            using var scope=scopes.CreateScope();
            var item=await scope.ServiceProvider.GetRequiredService<ItemsService>().GetEquipmentAsync(session.ItemId,_stop.Token);
            if(item is null || TargetWindow!=window || intent!=Volatile.Read(ref _focusIntent) || fm.View(server).StockKey!=view.StockKey)return;
            var acquisition=server is not null && view.StockKey is { } stockKey
                ? scope.ServiceProvider.GetRequiredService<ForgemagingSessionStore>().GetAcquisitions(server,[(session.ItemId,stockKey)]).GetValueOrDefault(stockKey) : null;
            long? cost=acquisition?.PricePaid;
            if(acquisition?.Kind==EquipmentAcquisitionKind.Craft && server is not null)
                cost=(await scope.ServiceProvider.GetRequiredService<ForgemagingDataService>().GetEquipmentCraftCostsAsync(server,[session.ItemId],_stop.Token)).GetValueOrDefault(session.ItemId)?.TotalCost;
            if(TargetWindow!=window || intent!=Volatile.Read(ref _focusIntent))return;
            var receipt=session.Receipt;
            await FocusCoreAsync(item,server,session.Lines.ToDictionary(l=>l.Characteristic,l=>(double)l.Current!.Value),
                acquisition?.Kind==EquipmentAcquisitionKind.Craft?OverlayAcquisition.Craft:OverlayAcquisition.Purchase,
                cost,"Jet réel · FM",receipt.KnownCost,receipt.Unpriced==0,view.StockKey,receipt:receipt);
            AutomaticShowRequested?.Invoke(WorkspaceOverlayKind.Profitability);
            ApplyWorkshopChoice(fm.View(server));
            AutomaticShowRequested?.Invoke(WorkspaceOverlayKind.Forgemaging);
        }
        catch(Exception ex) when(!_stop.IsCancellationRequested){logger.LogWarning(ex,"Could not focus workshop equipment");}
    }
    private void ApplyWorkshopChoice(LiveForgemagingView view)
    {
        if (!view.CanTrack || view.StockKey is null || view.StockKey != _instanceIdentity ||
            Profitability is not { } profit || profit.Item.DofusDbId != view.Session?.ItemId) return;
        if (view.CrushFocus is { } choice)
        {
            if (profit.Scenario(choice.Stat) is not null) Selection.SelectFocus(choice.Stat);
        }
        else if (Selection.ManualFocus) Selection.AutoFocus(profit);
    }

    private static string Spent(ForgemagingReceipt ticket) => ticket.Unpriced == 0 ? Money(ticket.KnownCost)
        : ticket.Count == ticket.Unpriced ? "—" : "≥ " + Money(ticket.KnownCost);

    private void ReadFm()
    {
        var view = fm.View(ActiveGameServer);
        if (!view.CanTrack || view.Session is not { } session)
        {
            _fmPlan = null;
            if (view.LastSession is { } last && view.StockKey is { } keyLast)
            {
                if (_modules.TryGetValue(WorkspaceOverlayKind.Forgemaging, out var previous) &&
                    previous.Cards.FirstOrDefault() is { Forgemaging: { } live } prior && prior.Key == keyLast &&
                    live.Session.LastObservedRollAtUtc == last.LastObservedRollAtUtc)
                {
                    if (!live.Paused)
                        _modules[WorkspaceOverlayKind.Forgemaging] = new("Forgemagie",
                            [prior with { Forgemaging = live with { Paused = true, Advice = null } }], "", "forgemagie");
                    return;
                }
                var frozen = new OverlayActionCard(last.ItemName, $"Niv. {last.Level}",
                    [new("Dépensé", Spent(last.Receipt)), new("Reliquat", last.Sink?.ToString("N1") ?? "—")], [])
                {
                    Key = keyLast, ItemId = last.ItemId, IconId = view.EquipmentIconId,
                    Forgemaging = new(last, []) { Paused = true }
                };
                _modules[WorkspaceOverlayKind.Forgemaging] = new("Forgemagie", [frozen], "", "forgemagie");
                return;
            }
            _modules.TryRemove(WorkspaceOverlayKind.Forgemaging, out _);
            return;
        }
        // Import a choice made on this exact owned copy before it entered
        // the workshop. An explicit switch back to Auto must remain possible.
        if (_fmPlan is null && view.CrushFocus is null && Selection.ManualFocus &&
            view.StockKey is { } key && key == _instanceIdentity &&
            Profitability is { } selected && selected.FocusId == _selectionFocusId &&
            selected.Item.DofusDbId == session.ItemId)
        {
            fm.ChooseCrushingFocus(key, new(Selection.Focus));
            if (fm.View(ActiveGameServer).CrushFocus is not null) return;
        }
        if (view.Preparation is not { } plan || ReferenceEquals(_fmPlan, plan)) return;
        _fmPlan = plan;
        ApplyWorkshopChoice(view);
        var table = new OverlayForgemagingTable(session, view.Runes, plan, view.CrushFocus);
        var card = new OverlayActionCard(session.ItemName, $"Niv. {session.Level}",
            [new("Dépensé", Spent(table.Receipt)), new("Reliquat", session.Sink?.ToString("N1") ?? "—"),
             new("Brisage estimé", Money(plan.Current?.Value))], [])
        {
            Key = view.StockKey, ItemId = session.ItemId, IconId = view.EquipmentIconId,
            Forgemaging = table
        };
        _modules[WorkspaceOverlayKind.Forgemaging] = new("Forgemagie", [card], "", "forgemagie");
    }
    public Task AddFmExtraAsync(string? recording, Characteristic stat) => fm.AddExtraLineAsync(recording, stat);
    public Task RemoveFmExtraAsync(string? recording, Characteristic stat) => fm.RemoveGoalLineAsync(recording, stat);

    private async Task LoadMountNamesAsync()
    {
        if(_mountSpecies.Count>0 || Interlocked.Exchange(ref _mountNamesLoading,1)!=0)return;
        try
        {
            using var scope=scopes.CreateScope();
            _mountSpecies=(await scope.ServiceProvider.GetRequiredService<ActivityCatalogService>().GetBreedingSpeciesAsync(_stop.Token))
                .ToDictionary(m=>(int)m.Id);
            _breedingSignature=null;ReadBreeding();Notify();
        }
        catch(Exception ex) when(!_stop.IsCancellationRequested){logger.LogDebug(ex,"Mount names unavailable");}
        finally{_mountNamesLoading=0;}
    }
    private void ReadBreeding()
    {
        using var scope=scopes.CreateScope();var breeding=scope.ServiceProvider.GetRequiredService<LiveBreedingService>();
        if(TargetWindow is not { } window || breeding.ViewForWindow(window) is not { } view)
        {_modules.TryRemove(WorkspaceOverlayKind.Breeding,out _);return;}
        var goals=breeding.ResaleGoalsForWindow(window);var now=DateTime.UtcNow;
        var signature=string.Join(';',view.Enclosures.Select(e=>$"{e.Enclosure}:{e.ObservedAtUtc:O}:{OverlayBreedingPresentation.IsOld(e.ObservedAtUtc,now)}"))+
            $":{view.StableObservedAtUtc:O}:{view.Stable.Count}:"+string.Join(';',goals.OrderBy(g=>g.Key));
        if(signature==_breedingSignature)return;_breedingSignature=signature;
        var cards=view.Enclosures.Select(reading=>OverlayBreedingPresentation.Enclosure(reading,_mountSpecies,goals,now)).ToList();
        if(view.Stable.Count>0)cards.Add(new("Étable",$"{view.Stable.Count} montures",[],[])
        {Mounts=view.Stable.Select(entry=>OverlayBreedingPresentation.Mount(entry.Reading,_mountSpecies)).ToArray(),
            OldReading=view.StableObservedAtUtc is {} stableAt && OverlayBreedingPresentation.IsOld(stableAt,now)});
        _modules[WorkspaceOverlayKind.Breeding]=new("Élevage",cards,"Ouvrez vos enclos dans Dofus.","elevage");
    }
    internal async Task LoadPetsAsync()
    {
        if(Interlocked.Exchange(ref _petLoading,1)!=0)return;
        var window=TargetWindow;var server=ActiveGameServer;var revision=Interlocked.Read(ref _petRevision);
        bool Current()=>TargetWindow==window && ActiveGameServer==server && revision==Interlocked.Read(ref _petRevision);
        if(server is null || DateTime.UtcNow<_petRetryAfter || !_petDirty && _pets?.Server==server && DateTime.UtcNow-_petLoadedAt<TimeSpan.FromSeconds(15)){_petLoading=0;return;}
        try
        {
            _petDirty=false;PetError=null;Notify();
            using var scope=scopes.CreateScope();
            var report=await scope.ServiceProvider.GetRequiredService<PetAnalysisService>().LoadAsync(window,server,_stop.Token,partial=>{
                if(Current())PublishPets(partial);return Task.CompletedTask;
            });
            if(report is not null && Current()){PublishPets(report);_petLoadedAt=DateTime.UtcNow;}
        }
        catch(OperationCanceledException) when(!_stop.IsCancellationRequested){_petDirty=true;}
        catch(Exception ex) when(!_stop.IsCancellationRequested)
        {
            if(Current()){PetError="Analyse indisponible";_petDirty=true;_petRetryAfter=DateTime.UtcNow.AddSeconds(15);}
            logger.LogWarning(ex,"Could not load pet overlay");
        }
        finally{if(!Current())_petDirty=true;_petLoading=0;Notify();}
    }
    public void PublishPets(PetOpportunityReport report)
    {
        if(!string.Equals(report.Server,ActiveGameServer,StringComparison.OrdinalIgnoreCase))return;
        _pets=report;
        var cards=report.Purchases.Select(p=>{
            var plan=p.Best;var nutrition=plan?.Nutrition;
            var food=nutrition?.Meals.Select(m=>new OverlayPriceLine(m.Food.Name,m.Quantity,null,null,
                $"Stock {m.FromStock} · craft {m.Crafted} · achat {m.Bought}",false,m.Food.Id)).ToArray()??[];
            return new OverlayActionCard(p.Species.Name,$"Niv. {p.Purchase?.Level.ToString()??"—"} → {plan?.Level.ToString()??"—"}",
                [new("À débourser",Money(nutrition?.CashRequired)),new("Vente conseillée",Money(plan?.SalePrice)),new("Gain estimé",Money(plan?.Margin),plan?.Margin>=0?"positive":"negative")],
                food,plan is null?p.Issue:"Nourrir jusqu’au niveau conseillé, puis vendre.")
                {Key=$"{p.Species.Id}:{p.Purchase?.Level}",ItemId=p.Species.Id,IconId=p.Species.IconId};
        }).ToArray();
        _modules[WorkspaceOverlayKind.Pets]=new("Familiers",cards,report.AnalysisComplete?"Achat rentable non chiffré":"Analyse en cours…","familiers-xp");Notify();
    }
    private void ReadJourney()
    {
        using var scope=scopes.CreateScope();var s=scope.ServiceProvider;var cards=new List<OverlayActionCard>();
        try
        {
            if(ProductionTrackingScope.For(clients,TargetWindow,servers.ServerName ?? "") is { } key)
            {
                var breeding=s.GetRequiredService<BreedingObjectiveProgressStore>().Read(key);
                var selected=breeding.Selected is { } id?breeding.Goals.GetValueOrDefault(id):null;
                if(selected is not null)
                {
                    var step=selected.Steps.Select((value,index)=>(value,index)).FirstOrDefault(v=>!selected.Done.Contains(v.index));
                    cards.Add(new("Objectif élevage",null,[],[],step.value?.Name,BreedingObjectiveProgressStore.Percent(selected)));
                }
                var pets=s.GetRequiredService<PetObjectiveProgressStore>().Read(key);
                foreach(var goal in pets.Goals.Values.Where(g=>g.Percent<100).Take(2))
                    cards.Add(new(goal.Name,$"Niveau cible {goal.TargetLevel}",[],[],goal.PendingListings.Count>0?"Attendre la vente encaissée":"Poursuivre le nourrissage",goal.Percent));
            }
            var routine=s.GetRequiredService<WeeklyRoutineStore>().Read();var today=WeeklyRoutinePlanner.Today(DateTimeOffset.UtcNow);
            foreach(var task in routine.Activities.Where(a=>WeeklyRoutinePlanner.Eligible(routine,a) && !WeeklyRoutinePlanner.DoneOn(routine,a,today)).OrderBy(a=>a.Priority).Take(3))
                cards.Add(new(task.Title,null,task.EstimatedNetKamas is { } gain?[new("Gain estimé",Money(gain))]:[],[],task.Notes));
        }
        catch(Exception ex) when(ex is IOException or UnauthorizedAccessException){logger.LogDebug(ex,"Overlay journal unavailable");}
        _modules[WorkspaceOverlayKind.Journey]=new("Parcours",cards,"Choisissez un objectif dans BestCrush.","routine");
    }
    public void PublishCrush(CrushSessionSnapshot snapshot, string title, string server)
    {
        if (snapshot.NetworkCrushCount == 0 || _replayingCrush) return;
        var current = _currentCrush;
        if (current is not null && current.ServerName != server) return;
        var runes = snapshot.Runes.Select(r => new CrushHistoryRuneWriteModel(r.DofusDbId, r.Name, r.Quantity, r.Value,
            r.Lots.Select(l => new CrushHistoryRuneLotWriteModel(l.Count, l.LotQuantity, l.LotPrice,
                l.IsEstimated, l.PriceSource, l.PriceObservedAtUtc)).ToArray())).ToArray();
        var live = new CrushHistorySessionWriteModel(server, current?.StartedAtUtc ?? DateTime.UtcNow,
            current?.CompletedAtUtc ?? DateTime.UtcNow, snapshot.TotalValue, snapshot.DiscountPercent,
            snapshot.DiscountedTotalValue, current?.Equipments ?? [], runes);
        _currentCrush = live;
        _modules[WorkspaceOverlayKind.Crush] = CrushOverlayPresentation.Build(live, title);
        Notify();
    }

    public void PublishCrushHistory(CrushHistorySessionWriteModel session, bool show = true)
    {
        if (_replayingCrush && !show) return;
        if (!show)
        {
            // The async assessment can finish after a price update. Only merge the
            // per-copy assessment, leaving the live valuation and saved record separate.
            if (_currentCrush is { } live && live.ServerName == session.ServerName &&
                live.StartedAtUtc == session.StartedAtUtc && live.CompletedAtUtc == session.CompletedAtUtc)
                session = live with { Equipments = session.Equipments };
            _currentCrush = session;
        }
        _modules[WorkspaceOverlayKind.Crush] = CrushOverlayPresentation.Build(session);
        Notify();
        if (show) ShowRequested?.Invoke(WorkspaceOverlayKind.Crush);
    }

    public void RecallCrush(CrushHistorySession session)
    {
        _replayingCrush = true;
        PublishCrushHistory(new(session.ServerName, session.StartedAtUtc, session.CompletedAtUtc,
            session.TotalValue, session.DiscountPercent, session.DiscountedTotalValue,
            session.Equipments.Select(e => new CrushHistoryEquipmentWriteModel(e.DofusDbId, e.EquipmentName,
                e.CoefficientPercent, e.CoefficientSource, e.RowY) { Comparison = e.ReadComparison() }).ToArray(),
            session.Runes.Select(r => new CrushHistoryRuneWriteModel(r.DofusDbId, r.RuneName, r.Quantity, r.Value,
                r.Lots.Select(l => new CrushHistoryRuneLotWriteModel(l.Count, l.LotQuantity, l.LotPrice,
                    l.IsEstimated, l.PriceSource, l.PriceObservedAtUtc)).ToArray())).ToArray()));
    }
    private static string Money(double? value)=>value is { } v?$"{v:N0} K":"—";
    private static string Countdown(TimeSpan value)=>value<=TimeSpan.Zero?"Maintenant":value.TotalHours>=1?$"{(int)value.TotalHours} h {value.Minutes:00}":$"{value.Minutes} min {value.Seconds:00} s";
}
