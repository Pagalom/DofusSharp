using System.Threading.Channels;
using BestCrush.Domain.Models;
using BestCrush.Domain.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace BestCrush.Services;

public sealed record LiveForgemagingView(bool Enabled, string Status, ForgemagingSession? Session,
    IReadOnlyList<ForgemagingRune> Runes, bool IsLoading = false, ForgemagingCrushContext? Crushing = null)
{
    public bool CanTrack { get; init; }
    public string? Visit { get; init; }
    public ForgemagingSession? LastSession { get; init; }
    public long Activation { get; init; }
    public string? StockKey { get; init; }
    public long? EquipmentIconId { get; init; }
    public CrushingFocusChoice? CrushFocus { get; init; }
    internal Lazy<CrushingPreparationPlan>? Advice { get; init; }
    public CrushingPreparationPlan? Preparation => Advice?.Value;
}

/// <summary>Automatic passive workshop observer. OS/socket identities and instance UIDs stay in RAM.</summary>
public sealed class LiveForgemagingService : IDisposable
{
    private readonly IServiceScopeFactory _scopes;
    private readonly CurrentDofusClientsState _clients;
    private readonly CurrentServerState _servers;
    private readonly LiveDofusClientNetworkBindings _bindings;
    private readonly ActivityCatalogService _catalog;
    private readonly ForgemagingSessionStore _store;
    private readonly ILogger<LiveForgemagingService> _logger;
    private readonly MarketDataChangeNotifier? _priceChanges;
    private int _refreshRequested, _refreshRunning;
    private readonly object _sync = new();
    private readonly SemaphoreSlim _save = new(1, 1);
    private readonly CancellationTokenSource _stop = new();
    private readonly Channel<(long Generation, DofusWireMessage Message)> _queue = Channel.CreateBounded<(long, DofusWireMessage)>(512);
    private readonly Task _worker;
    private DofusClientWindowKey? _window;
    private string _server = "", _status = "Déposez un objet dans l’atelier de forgemagie pour activer le suivi en jeu.";
    private long _generation, _epoch = -1, _connection, _activation;
    private NetworkCaptureLease? _flowLease;
    private bool _syntheticReplay;
    private (DofusClientWindowKey? Window, NetworkCaptureLease Lease, long Epoch, long Connection)? _openedWorkshop;
    private ulong _targetUid, _putUid;
    private ForgemagingWorkshopTracker? _tracker;
    private bool _isLoading;
    private ForgemagingSession? _session, _lastSession;
    private string? _lastVisit;
    private IReadOnlyList<ForgemagingRune> _runes = [];
    private ForgemagingCrushContext? _crushing;
    private CrushingFocusChoice? _crushFocus;
    private Lazy<CrushingPreparationPlan>? _advice;
    private long? _equipmentIconId;
    private Dictionary<ulong, ForgemagingEffectDefinition> _effects = [];
    public event Action? Changed;

    public LiveForgemagingService(IServiceScopeFactory scopes, CurrentDofusClientsState clients, CurrentServerState servers,
        LiveDofusClientNetworkBindings bindings, ActivityCatalogService catalog, ForgemagingSessionStore store,
        ILogger<LiveForgemagingService> logger, MarketDataChangeNotifier? priceChanges = null)
    {
        _scopes = scopes; _clients = clients; _servers = servers; _bindings = bindings;
        _catalog = catalog; _store = store; _logger = logger;
        _priceChanges = priceChanges;
        if (_priceChanges is not null) _priceChanges.Changed += RunePricesChanged;
        _clients.Changed += ClientChanged;
        _bindings.Changed += ContextChanged;
        _servers.ServerSelectionChanged += ContextChanged;_servers.PlayedServerChanged += ContextChanged;
        _worker = Task.Run(ConsumeAsync);
    }
    internal (string Server, LiveForgemagingView View) ActiveWorkshop()
    {
        lock (_sync) return (_server,View(_server));
    }
    public LiveForgemagingView View(string? server)
    {
        lock (_sync)
        {
            bool active = _window is not null && _clients.SelectedClient is { HasCharacterTitle: true } client && client.Key == _window &&
                string.Equals(server, _server, StringComparison.OrdinalIgnoreCase);
            bool current = active && _flowLease is { } lease && _servers.IsCaptureLeaseActive(lease) &&
                (_syntheticReplay || _bindings.IsCurrentConnection(_epoch, _connection, _window!.Value));
            string unavailable = _clients.SelectedClient?.HasCharacterTitle != true
                ? "Connectez et ciblez un personnage pour le suivi en jeu."
                : "Déposez un objet dans l’atelier de forgemagie sur le serveur du personnage pour activer le suivi en jeu.";
            var snapshot = current && _session is not null && _tracker is not null ? ForgemagingSessionStore.Copy(_session) : null;
            bool tracking = snapshot is not null && _tracker is not null && !_isLoading;
            if (tracking && _advice is null)
            {
                // One immutable input per live revision. Both UIs evaluate the
                // same lazy result outside the network observer's lock.
                var input = new ForgemagingSession
                {
                    Level = snapshot!.Level, Budget = snapshot.Budget, Sink = snapshot.Sink,
                    Lines = snapshot.Lines.Select(line => line.Copy()).ToList(), Attempts = snapshot.Attempts
                };
                var runes = _runes;
                var context = _crushing;
                if (_crushFocus?.Stat is { } stat && !CrushingFocusRules.IsAvailable(input.Lines, stat))
                    _crushFocus = null;
                var focus = _crushFocus;
                _advice = new(() => CrushingPreparationPlanner.Plan(input, runes, context, focus));
            }
            return new(active, active ? _status : unavailable,
                snapshot, current ? _runes.ToArray() : [], current && _isLoading, current ? _crushing : null)
            {
                CanTrack = tracking,
                LastSession = current && !tracking && !_isLoading ? _lastSession : null,
                Visit = current ? _tracker?.Visit ?? _lastVisit : null,
                CrushFocus = tracking ? _crushFocus : null,
                Advice = tracking ? _advice : null,
                Activation = _activation,
                EquipmentIconId = current ? _equipmentIconId : null,
                StockKey = current && _session is not null && _targetUid > 0
                    ? ForgemagedEquipmentStock.InstanceKey(_server, _session.ItemId, _targetUid) : null
            };
        }
    }
    public void Start(string server)
    {
        lock (_sync)
        {
            if (_clients.SelectedClient is not { } client || string.IsNullOrWhiteSpace(server))
                throw new ArgumentException("Ciblez votre fenêtre Dofus et son serveur avant de démarrer le suivi.");
            _window = client.Key; _server = server; _generation++; ResetFlow();
            _status = "En attente de l’atelier : retirez puis redéposez l’objet si nécessaire.";
        }
        Changed?.Invoke();
    }
    // A recommendation is tied to one snapshot of the roll, prices and sink.
    // Replacing that snapshot automatically returns the selection to its best step.
    public void ChooseCrushingRune(CrushingPreparationPlan displayed, long runeId)
    {
        lock (_sync)
        {
            if (_tracker is null || _isLoading || _window != _clients.SelectedClient?.Key ||
                _flowLease is not { } lease || !_servers.IsCaptureLeaseActive(lease) ||
                _advice is not { IsValueCreated: true } current || !ReferenceEquals(current.Value, displayed)) return;
            var selected = displayed.SelectRune(runeId);
            if (ReferenceEquals(selected, displayed)) return;
            _advice = new(() => selected);
        }
        Changed?.Invoke();
    }

    public void ChooseCrushingFocus(string? recording, CrushingFocusChoice? choice)
    {
        lock (_sync)
        {
            if (_session is null || string.IsNullOrEmpty(recording) || recording != _session.GameRecordingId ||
                _tracker is null || _isLoading || _crushFocus == choice || _window != _clients.SelectedClient?.Key ||
                _flowLease is not { } lease || !_servers.IsCaptureLeaseActive(lease)) return;
            if (choice?.Stat is { } stat && !CrushingFocusRules.IsAvailable(_session.Lines, stat)) return;
            _crushFocus = choice;
            _advice = null;
        }
        Changed?.Invoke();
    }

    public void Stop()
    {
        lock (_sync) { _generation++; _window = null; _openedWorkshop = null; ResetFlow(); }
        Changed?.Invoke();
    }
    public void ClearLive()
    {
        lock (_sync) { _generation++; _openedWorkshop = null; ResetFlow(); _status = "Capture interrompue. Rouvrez l’atelier pour reprendre le suivi."; }
        Changed?.Invoke();
    }
    private void ResetFlow()
    {
        _epoch = -1; _connection = 0; _targetUid = _putUid = 0; _flowLease = null; _syntheticReplay = false;
        _crushFocus = null; _advice = null;
        _lastSession = null; _lastVisit = null; _session = null; _runes = []; _crushing = null; _tracker = null; _isLoading = false;
    }
    private void PauseWorkshop()
    {
        if (_tracker is not null && _session is not null)
        {
            _lastSession = ForgemagingSessionStore.Copy(_session);
            _lastVisit = _tracker.Visit;
        }
        _tracker = null;
        _putUid = 0;
        _isLoading = false;
        _advice = null;
    }
    private void InvalidateJet()
    {
        _tracker?.Invalidate(); _tracker = null; _isLoading = false;
        if (_session is not null) { _session.Sink = null; foreach (var line in _session.Lines) line.Current = null; }
    }
    private void ClientChanged()
    {
        bool stop;
        lock (_sync) stop = _window is not null && _clients.SelectedClient?.Key != _window;
        if (stop) Stop(); else Changed?.Invoke();
    }
    private void ContextChanged() => Changed?.Invoke();
    private bool ValidCandidate(DofusWireMessage message) => _clients.SelectedClient is { HasCharacterTitle: true } client &&
        message.CandidateWindow == client.Key && message.ConnectionId > 0 && message.CaptureLease is { } lease &&
        _servers.IsCaptureLeaseActive(lease) &&
        (message.SyntheticWindowForReplay || _bindings.IsCurrentConnection(message.CaptureEpoch, message.ConnectionId, client.Key));
    private bool Valid(DofusWireMessage message) => ValidCandidate(message) && _window is { } window &&
        message.CandidateWindow == window && string.Equals(message.CaptureLease!.Value.ServerName, _server, StringComparison.OrdinalIgnoreCase);

    internal void Observe(DofusWireMessage message)
    {
        if (!ForgemagingWireDiagnostics.IsWorkshopMessage(message.Key) || message.Body.Length > 16384) return;
        bool overflow = false;
        lock (_sync)
        {
            if (!ValidCandidate(message) || message.CaptureLease is not { } lease) return;
            if (message.Direction == "S→C")
            {
                // Both the crusher and FM use jys/kch, even with the same job ID.
                // Match the opening in arrival order, before the async consumer can lag behind.
                var flow = (message.CandidateWindow, lease, message.CaptureEpoch, message.ConnectionId);
                if (message.Key == "jyz")
                    _openedWorkshop = LiveForgemagingProtocol.Scalar(LiveForgemagingProtocol.Fields(message.Body), 1) is > 0 ? flow : null;
                else if (message.Key == "kbr" && _openedWorkshop == flow)
                    _openedWorkshop = null;
                else if (message.Key == "kch" && _openedWorkshop != flow &&
                         !LiveForgemagingProtocol.HasExplicitSink(message.Body))
                    return;
            }
            if (_window != message.CandidateWindow || !string.Equals(_server, lease.ServerName, StringComparison.OrdinalIgnoreCase) ||
                (_flowLease is { } previousLease && previousLease != lease))
            {
                // Only a real item-deposit request can arm a new automatic stream. A result alone is insufficient.
                if (message.Direction != "C→S" || message.Key != "jys") return;
                var fields = LiveForgemagingProtocol.Fields(message.Body);
                if (LiveForgemagingProtocol.Scalar(fields, 1) is not > 0 ||
                    LiveForgemagingProtocol.Scalar(fields, 3) is not (> 0 and <= long.MaxValue)) return;
                _window = message.CandidateWindow; _server = lease.ServerName;
                _generation++; ResetFlow(); _status = "En attente du jet de l’objet déposé dans l’atelier…";
            }
            if (!Valid(message)) return;
            if (!_queue.Writer.TryWrite((_generation, message)))
            { _generation++; ResetFlow(); _status = "Suivi interrompu : trop de messages. Retirez puis redéposez l’objet."; overflow = true; }
        }
        if (overflow) Changed?.Invoke();
    }
    private async Task ConsumeAsync()
    {
        try
        {
            await foreach (var entry in _queue.Reader.ReadAllAsync(_stop.Token))
            {
                try { await ProcessAsync(entry.Generation, entry.Message, _stop.Token); }
                catch (OperationCanceledException) when (_stop.IsCancellationRequested) { break; }
                catch (Exception error)
                {
                    _logger.LogWarning(error, "Could not process workshop observation");
                    lock (_sync) { if (entry.Generation == _generation) { InvalidateJet(); _status = "Observation incomplète. Retirez puis redéposez l’objet pour reprendre."; } }
                    Changed?.Invoke();
                }
            }
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
    }
    private async Task ProcessAsync(long generation, DofusWireMessage message, CancellationToken token)
    {
        lock (_sync) { if (generation != _generation || !Valid(message)) return; }
        await ForgemagingWireDiagnostics.WriteIfEnabledAsync(message, token);
        ForgemagingWireItem? load = null;
        var description = message.Direction == "S→C" && message.Key == "kch"
            ? LiveForgemagingProtocol.WorkshopItem(message.Body) : null;
        bool isEquipment = false;
        ForgemagingRune? special = null;
        if (description is { Item: var candidate })
        {
            bool isSlot, check;
            lock (_sync)
            {
                isSlot = _tracker?.IsRequestedSlot(candidate.Uid) == true;
                check = (isSlot || candidate.Uid == _putUid && candidate.Quantity == 1) &&
                    !_runes.Any(r => r.Id == candidate.ItemId);
            }
            if (check)
            {
                using var scope = _scopes.CreateScope();
                var data = scope.ServiceProvider.GetRequiredService<ForgemagingDataService>();
                isEquipment = candidate.Quantity == 1 && await data.IsWorkshopEquipmentAsync(candidate.ItemId, token);
                if (!isEquipment && isSlot)
                    special = await ReadConsumableAsync(data, candidate.ItemId, message.CaptureLease!.Value.ServerName, token);
            }
        }
        bool save;
        lock (_sync)
        {
            if (generation != _generation || !Valid(message)) return;
            if (_epoch != message.CaptureEpoch || _connection != message.ConnectionId)
            { ResetFlow(); _epoch = message.CaptureEpoch; _connection = message.ConnectionId; _flowLease = message.CaptureLease; _syntheticReplay = message.SyntheticWindowForReplay; }
            int attempts = _session?.Attempts.Count ?? 0;
            if (message.Direction == "C→S")
            {
                if (message.Key == "jys")
                {
                    var fields = LiveForgemagingProtocol.Fields(message.Body);
                    _putUid = LiveForgemagingProtocol.Scalar(fields, 1) ?? 0;
                    if (_putUid == _targetUid && LiveForgemagingProtocol.Scalar(fields, 3) is { } rawQuantity && unchecked((long)rawQuantity) < 0)
                    { PauseWorkshop(); _status = "Objet retiré de l’atelier."; }
                    if (_putUid > 0 && LiveForgemagingProtocol.Scalar(fields, 13) == _putUid)
                        ApplyTrackingUpdate(_tracker?.Observe(message.Direction, message.Key, message.Body, message.ObservedAtUtc));
                }
                else ApplyTrackingUpdate(_tracker?.Observe(message.Direction, message.Key, message.Body, message.ObservedAtUtc));
            }
            else if (message.Direction == "S→C")
            {
                if (message.Key == "kbr")
                { PauseWorkshop(); _status = "Atelier fermé."; }
                else if (description is { } observed)
                {
                    if (_runes.Any(r => r.Id == observed.Item.ItemId))
                    { ApplyTrackingUpdate(_tracker?.Observe(message.Direction, message.Key, message.Body, message.ObservedAtUtc)); }
                    else if (special is not null) _tracker?.SetSpecial(observed.Item.Uid, special);
                    else if (isEquipment && observed.Item.Uid == _putUid && observed.Item.Quantity == 1)
                    {
                        _putUid = 0;
                        _lastSession = null; _lastVisit = null;
                        if (_targetUid != observed.Item.Uid) { _session = null; _crushFocus = null; }
                        _targetUid = observed.Item.Uid; _tracker = null;
                        load = observed.Item; _isLoading = true;
                        _status = "Chargement du jet et des prix de runes…";
                    }
                }
                else ApplyTrackingUpdate(_tracker?.Observe(message.Direction, message.Key, message.Body, message.ObservedAtUtc));
            }
            save = (_session?.Attempts.Count ?? 0) > attempts;
        }
        Changed?.Invoke();
        if (load is not null)
        {
            var effects = _effects.Count > 0 ? _effects : (await _catalog.GetForgemagingEffectsAsync(token)).ToDictionary(e => e.Code);
            ForgemagingEquipmentData data;
            using (var scope = _scopes.CreateScope()) data = await scope.ServiceProvider.GetRequiredService<ForgemagingDataService>().LoadAsync(load.ItemId, message.CaptureLease!.Value.ServerName, token);
            lock (_sync)
            {
                if (generation != _generation || !Valid(message) || _targetUid != load.Uid) return;
                _effects = effects; _runes = data.Runes; _crushing = data.Crushing; _equipmentIconId = data.EquipmentIconId;
                if (Map(load) is not { } values) { InvalidateJet(); _status = "Jet partiellement reconnu. Le suivi attend un relevé complet."; }
                else
                {
                    string key = ForgemagedEquipmentStock.InstanceKey(_server, load.ItemId, load.Uid);
                    if (_session?.GameRecordingId != key)
                        _session = _store.GetObserved(_server, load.ItemId, key) ?? data.Session;
                    _session.GameRecordingId ??= key;
                    // A saved session can predate the correction of a native effect, such as Hunting.
                    foreach (var native in data.Session.Lines)
                    {
                        var existing = _session.Lines.FirstOrDefault(line => line.Characteristic == native.Characteristic);
                        if (existing is null) _session.Lines.Add(native);
                        else { existing.Minimum = native.Minimum; existing.Maximum = native.Maximum; }
                    }
                    ApplyValues(_session, values);
                    _session.LastObservedRollAtUtc = message.ObservedAtUtc;
                    _session.Sink = LiveForgemagingProtocol.WorkshopItem(message.Body)!.Value.Sink;
                    _advice = null;
                    _tracker = new(_session, load, _runes, Map); _isLoading = false; _activation++;
                    save = true;
                    _status = string.Empty;
                }
            }
            Changed?.Invoke();
        }
        if (save) await SaveAsync(generation);
    }
    private async Task<ForgemagingRune> ReadConsumableAsync(ForgemagingDataService data, long id, string server, CancellationToken token)
    {
        var rune = new ForgemagingRune(id, $"Rune #{id}", default, 0, null) { IsSpecial = true };
        try
        {
            rune = await data.WorkshopConsumableAsync(id, server, token);
            if (rune.Name == $"Rune #{id}")
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                timeout.CancelAfter(TimeSpan.FromSeconds(1));
                var item = (await _catalog.GetItemsAsync([id], timeout.Token)).FirstOrDefault(i => i.Id == id);
                if (item is not null) rune = rune with { Name = item.Name, IconId = item.IconId };
            }
        }
        catch (Exception ex) when (!token.IsCancellationRequested)
        {
            _logger.LogDebug(ex, "Special rune metadata unavailable for {ItemId}", id);
        }
        return rune;
    }

    private void ApplyTrackingUpdate(ForgemagingTrackingUpdate? update)
    {
        if (update == ForgemagingTrackingUpdate.Gap)
        {
            _logger.LogWarning("FM tracking interrupted: {Reason}", _tracker?.LastGapReason ?? "unknown");
            InvalidateJet(); _status = "Suivi interrompu : redéposez l’objet.";
        }
        else if (update == ForgemagingTrackingUpdate.Recorded && _session?.Attempts.LastOrDefault() is { } attempt)
        {
            _advice = null;
            _session.LastObservedRollAtUtc = attempt.AtUtc;
            string result = attempt.Outcome switch { ForgemagingOutcome.Critical => "succès critique", ForgemagingOutcome.Neutral => "succès neutre",
                ForgemagingOutcome.Failure => "échec", _ => "résultat à confirmer" };
            _status = $"Dernier résultat : {result} · {attempt.Rune.Name} consommée. Jet et conseils actualisés.";
        }
    }

    private Dictionary<Characteristic, int>? Map(ForgemagingWireItem item)
        => ForgemagedEquipmentStock.MapEffects(item.Effects.Select(effect => (effect.Code, effect.Value)), _effects);
    private static void ApplyValues(ForgemagingSession session, IReadOnlyDictionary<Characteristic, int> values)
    {
        foreach (var stat in values.Keys.Except(session.Lines.Select(l => l.Characteristic))) session.Lines.Add(new() { Characteristic = stat });
        foreach (var line in session.Lines) line.Current = values.GetValueOrDefault(line.Characteristic);
    }
    public async Task AddExtraLineAsync(string? recording,Characteristic stat)
    {
        long generation;
        lock(_sync)
        {
            if(_session is null || string.IsNullOrWhiteSpace(recording) || _session.GameRecordingId!=recording ||
                _isLoading || _tracker is null || _flowLease is not { } lease || !_servers.IsCaptureLeaseActive(lease) ||
                !_runes.Any(rune=>rune.Characteristic==stat) || _session.Lines.Any(line=>line.Characteristic==stat))return;
            _session.Lines.Add(new(){Characteristic=stat,Current=0,Target=0});
            _advice = null;
            generation=_generation;
        }
        await SaveAsync(generation);
        Changed?.Invoke();
    }
    public async Task RemoveGoalLineAsync(string? recording, Characteristic stat)
    {
        long generation;
        lock (_sync)
        {
            if (_session is null || string.IsNullOrWhiteSpace(recording) || _session.GameRecordingId != recording ||
                _isLoading || _tracker is null || _flowLease is not { } lease || !_servers.IsCaptureLeaseActive(lease) ||
                !ForgemagingSessionActions.RemoveGoalLine(_session, stat)) return;
            _advice = null;
            generation = _generation;
        }
        await SaveAsync(generation);
        Changed?.Invoke();
    }

    public async Task UpdateGoalsAsync(ForgemagingSession edited)
    {
        long generation;
        lock (_sync)
        {
            if (_tracker is null || _session is null || _session.GameRecordingId != edited.GameRecordingId) return;
            foreach (var goal in edited.Lines)
            {
                if (_session.Lines.FirstOrDefault(l => l.Characteristic == goal.Characteristic) is { } line) line.Target = goal.Target;
                else _session.Lines.Add(new() { Characteristic = goal.Characteristic, Current = 0, Target = goal.Target });
            }
            _session.Budget = edited.Budget; generation = _generation;
            _advice = null;
        }
        Changed?.Invoke();
        await SaveAsync(generation);
    }
    private void RunePricesChanged(object? sender, MarketDataChangedEventArgs change)
    {
        if (change.ObjectType != MarketObjectType.Rune || _stop.IsCancellationRequested) return;
        lock (_sync)
        {
            if (_session is null || !string.Equals(_server, change.ServerName, StringComparison.OrdinalIgnoreCase)) return;
        }
        Interlocked.Exchange(ref _refreshRequested, 1);
        StartPriceRefresh();
    }

    private void StartPriceRefresh()
    {
        if (!_stop.IsCancellationRequested && Interlocked.Exchange(ref _refreshRunning, 1) == 0)
            _ = Task.Run(RefreshObservedPricesAsync);
    }

    private async Task RefreshObservedPricesAsync()
    {
        try
        {
            while (Volatile.Read(ref _refreshRequested) != 0)
            {
                await Task.Delay(250, _stop.Token);
                Interlocked.Exchange(ref _refreshRequested, 0);
                await RefreshPricesAsync(_stop.Token);
            }
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
        catch (Exception error) { _logger.LogWarning(error, "Could not refresh live FM prices"); }
        finally
        {
            Interlocked.Exchange(ref _refreshRunning, 0);
            if (Volatile.Read(ref _refreshRequested) != 0) StartPriceRefresh();
        }
    }

    public async Task RefreshPricesAsync(CancellationToken token = default)
    {
        long generation, item;
        string server, recording;
        lock (_sync)
        {
            if (_session?.GameRecordingId is not { } id) return;
            generation = _generation;
            item = _session.ItemId;
            server = _server;
            recording = id;
        }
        using var scope = _scopes.CreateScope();
        var data = await scope.ServiceProvider.GetRequiredService<ForgemagingDataService>().LoadAsync(item, server, token);
        lock (_sync)
        {
            if (generation != _generation || _session?.GameRecordingId != recording) return;
            _runes = data.Runes;
            _crushing = data.Crushing;
            _advice = null;
            _tracker?.RefreshRunes(_runes);
        }
        Changed?.Invoke();
    }
    private async Task SaveAsync(long generation)
    {
        await _save.WaitAsync(_stop.Token);
        try
        {
            ForgemagingSession snapshot; string server;
            lock (_sync) { if (generation != _generation || _session is null) return; snapshot = ForgemagingSessionStore.Copy(_session); server = _server; }
            _store.Save(server, snapshot);
        }
        finally { _save.Release(); }
    }
    public void Dispose()
    {
        if (_priceChanges is not null) _priceChanges.Changed -= RunePricesChanged;
        _clients.Changed -= ClientChanged; _bindings.Changed -= ContextChanged; _servers.ServerSelectionChanged -= ContextChanged;_servers.PlayedServerChanged -= ContextChanged; _queue.Writer.TryComplete(); _stop.Cancel();
    }
}
