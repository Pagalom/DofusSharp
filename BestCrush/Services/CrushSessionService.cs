#if WINDOWS
using Microsoft.UI.Windowing;
using Windows.Graphics;
using System.Runtime.InteropServices;
#endif

using BestCrush.Models;
using BestCrush.Domain.Models;
using BestCrush.Domain.Services;
using BestCrush.Overlay;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Maui.ApplicationModel;

namespace BestCrush.Services;

public sealed record CrushSessionRuneLotLine(
    long Count,
    int LotQuantity,
    long LotPrice,
    bool IsEstimated,
    MarketPriceSource? PriceSource = null,
    DateTime? PriceObservedAtUtc = null
);

public sealed record CrushSessionRuneLine(
    string Name,
    int Quantity,
    double? Value,
    IReadOnlyList<CrushSessionRuneLotLine> Lots
)
{
    public long DofusDbId { get; init; }
}

public sealed record NetworkCrushRuneResult(
    long DofusDbId,
    int Quantity
);

public sealed record NetworkCrushResultLine(
    long EquipmentDofusDbId,
    double CoefficientPercent,
    IReadOnlyList<NetworkCrushRuneResult> Runes
)
{
    internal BestCrush.Network.Protocol.ItemDetailObservation? ObservedItem { get; init; }
    internal ulong? FocusEffect { get; init; }
    internal CrushInitialEstimate? Initial { get; init; }
    internal CoefficientObservation? PriorCoefficient { get; init; }
    internal int Iteration { get; init; } = 1;
}

public sealed record CrushSessionSnapshot(
    bool IsRunning,
    int ScannedCells,
    int IdleCaptures,
    int? LastCursorX,
    int? LastCursorY,
    int NetworkCrushCount,
    IReadOnlyList<CrushSessionRuneLine> Runes,
    double? TotalValue,
    double DiscountPercent,
    double? DiscountedTotalValue,
    string? ErrorMessage
);

public sealed class CrushSessionService
{
    private OverlayWindowsService? _modern;
    private OverlayWorkspaceService? _workspace;
    internal void AttachOverlays(OverlayWindowsService windows, OverlayWorkspaceService workspace)
    { _modern = windows; _workspace = workspace; }
    private readonly IServiceScopeFactory serviceScopeFactory;
    private readonly OverlayControlBarService overlayControlBarService;
    private readonly OverlayLayoutSettingsService overlayLayoutSettingsService;
    private readonly IBestCrushSettingsProvider settingsProvider;
    private readonly CurrentServerState currentServerState;
    private readonly ILogger<CrushSessionService> logger;

    // All three are singletons in MauiProgram. Subscribe once, not each time
    // the overlay is shown; a hidden overlay still owns the latest result.
    public CrushSessionService(
        IServiceScopeFactory serviceScopeFactory,
        OverlayControlBarService overlayControlBarService,
        OverlayLayoutSettingsService overlayLayoutSettingsService,
        IBestCrushSettingsProvider settingsProvider,
        MarketDataChangeNotifier notifier,
        CurrentServerState currentServerState,
        ILogger<CrushSessionService> logger)
    {
        this.serviceScopeFactory = serviceScopeFactory;
        this.overlayControlBarService = overlayControlBarService;
        this.overlayLayoutSettingsService = overlayLayoutSettingsService;
        this.settingsProvider = settingsProvider;
        this.currentServerState = currentServerState;
        this.logger = logger;

        notifier.Changed += OnMarketDataChanged;
    }

    private Window? _window;
    private CrushSessionOverlayPage? _page;

    private bool _isRunning;

    private readonly object
        _stateLock = new();

    private int _idleCaptureCount;

    private int? _lastCursorX;
    private int? _lastCursorY;

    private string? _errorMessage;

    private readonly List<
        ScannedRuneCellIdentity>
        _scannedRuneCells = [];

    private readonly Dictionary<
        long,
        AccumulatedRune>
        _runes = [];

    private readonly Dictionary<
        long,
        CrushCoefficientScanResult>
        _sessionEquipments = [];

    private DateTime
        _sessionStartedAtUtc;

    private string?
        _sessionServerName;

    private double
        _sessionDiscountPercent;

    private bool
        _historySaveRequested;

    private bool
        _historySaveStarted;

    private bool
        _historySaved;

    private int
        _activeCaptureCount;

    private int
        _pendingProcessingCount;

    private int
        _networkCrushCount;

    private long _sessionId;

    // Prevent delayed reads from writing over a new crush or a newer
    // price notification. The history write model is NEVER updated here.
    private long _valuationRefreshRevision;

    private Task _lastValuationRefresh = Task.CompletedTask;

    internal Task LastValuationRefreshForTests
    {
        get
        {
            lock (_stateLock)
                return _lastValuationRefresh;
        }
    }

    public bool IsVisible
    {
        get
        {
            if (_modern is not null) return _modern.IsVisible(WorkspaceOverlayKind.Crush);
#if WINDOWS
            return
                _window is not null &&
                _isVisible;
#else
            return
                _window is not null;
#endif
        }
    }

#if WINDOWS
    private AppWindow? _appWindow;

    private IntPtr _windowHwnd =
        IntPtr.Zero;

    private bool _isVisible;

    private int _currentX = 750;
    private int _currentY = 80;

    private int _currentWidth = 390;
    private int _currentHeight = 520;

    private int _dragStartX;
    private int _dragStartY;

    private int _resizeStartX;
    private int _resizeStartY;
    private int _resizeStartWidth;
    private int _resizeStartHeight;

    private OverlayResizeEdge
        _resizeEdge;

    private const int MinimumOverlayWidth = 300;
    private const int MinimumOverlayHeight = 220;

    private const int GwlExStyle = -20;
    private const long WsExLayered =
        0x00080000L;

    private const uint LwaAlpha =
        0x00000002;

    private const int SwHide = 0;
    private const int SwShowNoActivate = 4;

#endif

    public void Show()
    {
        if (_modern is not null) { _modern.Show(WorkspaceOverlayKind.Crush); return; }
        EnsureWindow();

#if WINDOWS
        _isVisible = true;

        if (_windowHwnd !=
            IntPtr.Zero)
        {
            ShowWindow(
                _windowHwnd,
                SwShowNoActivate
            );

            if (_appWindow?.Presenter
                is OverlappedPresenter
                presenter)
            {
                presenter.IsAlwaysOnTop =
                    true;
            }
        }
#endif

        PublishSnapshot();

        overlayControlBarService
            .RefreshState();
    }

    public void Hide()
    {
        if (_modern is not null) { _modern.Hide(WorkspaceOverlayKind.Crush.ToString()); return; }
#if WINDOWS
        _isVisible = false;

        if (_windowHwnd ==
            IntPtr.Zero)
        {
            return;
        }

        ShowWindow(
            _windowHwnd,
            SwHide
        );
#endif

        overlayControlBarService
            .RefreshState();
    }

    public bool ContainsScreenPoint(
        int x,
        int y)
    {
#if WINDOWS
        if (!_isVisible ||
            _window is null)
        {
            return false;
        }

        return
            x >= _currentX &&
            y >= _currentY &&
            x < _currentX + _currentWidth &&
            y < _currentY + _currentHeight;
#else
        return false;
#endif
    }

    public void CloseAndReset()
    {
        _isRunning = false;

        _sessionId++;

        ResetSessionState();

        if (_window is null)
        {
            return;
        }

        Window window =
            _window;

        _window = null;
        _page = null;

#if WINDOWS
        _windowHwnd =
            IntPtr.Zero;

        _isVisible =
            false;
#endif

        Application.Current?
            .CloseWindow(
                window
            );
    }

    private void EnsureWindow()
    {
        if (_window is not null)
        {
            return;
        }

        _isVisible = true;

        LoadStoredLayout();

        CrushSessionOverlayPage page =
            new(
                this
            );

        Window window =
            new(page)
            {
                Title =
                    "BestCrush — Résultat concassage",

                Width = _currentWidth,
                Height = _currentHeight,

                X = _currentX,
                Y = _currentY
            };

        window.Created +=
            (_, _) =>
            {
#if WINDOWS
                if (window.Handler?.PlatformView
                    is not
                    Microsoft.UI.Xaml.Window
                    nativeWindow)
                {
                    return;
                }

                IntPtr hwnd =
                    WinRT.Interop.WindowNative
                        .GetWindowHandle(
                            nativeWindow
                        );

                _windowHwnd =
                    hwnd;

                Microsoft.UI.WindowId
                    windowId =
                        Microsoft.UI
                            .Win32Interop
                            .GetWindowIdFromWindow(
                                hwnd
                            );

                _appWindow =
                    AppWindow
                        .GetFromWindowId(
                            windowId
                        );

                if (_appWindow.Presenter
                    is OverlappedPresenter
                    presenter)
                {
                    presenter.IsAlwaysOnTop =
                        true;

                    presenter.IsResizable =
                        false;

                    presenter.IsMaximizable =
                        false;

                    presenter.IsMinimizable =
                        false;

                    presenter
                        .SetBorderAndTitleBar(
                            false,
                            false
                        );
                }

                _appWindow.Resize(
                    new SizeInt32(
                        _currentWidth,
                        _currentHeight
                    )
                );

                _appWindow.Move(
                    new PointInt32(
                        _currentX,
                        _currentY
                    )
                );

                MakeTransparent(
                    hwnd,
                    225
                );

                if (!_isVisible)
                {
                    ShowWindow(
                        hwnd,
                        SwHide
                    );
                }
#endif
            };

        window.Destroying +=
            (_, _) =>
            {
                _isRunning =
                    false;

                _sessionId++;

                ResetSessionState();

                _window =
                    null;

                _page =
                    null;

#if WINDOWS
                _windowHwnd =
                    IntPtr.Zero;

                _isVisible =
                    false;
#endif
            };

        _page = page;
        _window = window;

        Application.Current?
            .OpenWindow(
                window
            );
    }

    private void ResetSessionState()
    {
        lock (_stateLock)
        {
            _valuationRefreshRevision++;
            _idleCaptureCount = 0;

            _lastCursorX = null;
            _lastCursorY = null;

            _errorMessage = null;

            _sessionStartedAtUtc =
                default;

            _sessionServerName =
                null;

            _sessionDiscountPercent =
                0.0;

            _historySaveRequested =
                false;

            _historySaveStarted =
                false;

            _historySaved =
                false;

            _activeCaptureCount =
                0;

            _pendingProcessingCount =
                0;

            _networkCrushCount =
                0;

            _sessionEquipments
                .Clear();

            _scannedRuneCells
                .Clear();

            _runes.Clear();
        }
    }

    public void BeginDrag()
    {
#if WINDOWS
        _dragStartX =
            _currentX;

        _dragStartY =
            _currentY;
#endif
    }

    public void Drag(
        double totalX,
        double totalY)
    {
#if WINDOWS
        if (_appWindow is null)
        {
            return;
        }

        OverlayWindowLayout constrained =
            overlayLayoutSettingsService
                .ConstrainToVisibleScreen(
                    new OverlayWindowLayout(
                        _dragStartX +
                            (int)Math.Round(
                                totalX
                            ),
                        _dragStartY +
                            (int)Math.Round(
                                totalY
                            ),
                        _currentWidth,
                        _currentHeight
                    ),
                    MinimumOverlayWidth,
                    MinimumOverlayHeight
                );

        ApplyLayout(
            constrained
        );
#endif
    }

    public void EndDrag()
    {
#if WINDOWS
        SaveCurrentLayout();
#endif
    }

    public void BeginResize(
        OverlayResizeEdge edge)
    {
#if WINDOWS
        _resizeEdge =
            edge;

        _resizeStartX =
            _currentX;

        _resizeStartY =
            _currentY;

        _resizeStartWidth =
            _currentWidth;

        _resizeStartHeight =
            _currentHeight;
#endif
    }

    public void Resize(
        double totalX,
        double totalY)
    {
#if WINDOWS
        if (_appWindow is null)
        {
            return;
        }

        int dx =
            (int)Math.Round(
                totalX
            );

        int dy =
            (int)Math.Round(
                totalY
            );

        int newX =
            _resizeStartX;

        int newY =
            _resizeStartY;

        int newWidth =
            _resizeStartWidth;

        int newHeight =
            _resizeStartHeight;

        if (_resizeEdge.HasFlag(
            OverlayResizeEdge.Right))
        {
            newWidth =
                _resizeStartWidth +
                dx;
        }

        if (_resizeEdge.HasFlag(
            OverlayResizeEdge.Bottom))
        {
            newHeight =
                _resizeStartHeight +
                dy;
        }

        if (_resizeEdge.HasFlag(
            OverlayResizeEdge.Left))
        {
            newWidth =
                _resizeStartWidth -
                dx;

            newX =
                _resizeStartX +
                dx;
        }

        if (_resizeEdge.HasFlag(
            OverlayResizeEdge.Top))
        {
            newHeight =
                _resizeStartHeight -
                dy;

            newY =
                _resizeStartY +
                dy;
        }

        OverlayWindowLayout constrained =
            overlayLayoutSettingsService
                .ConstrainToVisibleScreen(
                    new OverlayWindowLayout(
                        newX,
                        newY,
                        newWidth,
                        newHeight
                    ),
                    MinimumOverlayWidth,
                    MinimumOverlayHeight
                );

        ApplyLayout(
            constrained
        );
#endif
    }

    public void EndResize()
    {
#if WINDOWS
        SaveCurrentLayout();
#endif
    }

    public void RestoreDefaultLayout()
    {
#if WINDOWS
        OverlayWindowLayout layout =
            overlayLayoutSettingsService
                .GetDefaultLayout(
                    OverlayLayoutKind
                        .Crush
                );

        layout =
            overlayLayoutSettingsService
                .ConstrainToVisibleScreen(
                    layout,
                    MinimumOverlayWidth,
                    MinimumOverlayHeight
                );

        ApplyLayout(
            layout
        );

        SaveCurrentLayout();
#endif
    }

    private void LoadStoredLayout()
    {
#if WINDOWS
        OverlayWindowLayout layout =
            overlayLayoutSettingsService
                .GetValidatedLayout(
                    OverlayLayoutKind
                        .Crush,
                    MinimumOverlayWidth,
                    MinimumOverlayHeight,
                    allowResize: true
                );

        _currentX =
            layout.X;

        _currentY =
            layout.Y;

        _currentWidth =
            layout.Width;

        _currentHeight =
            layout.Height;
#endif
    }

    private void ApplyLayout(
        OverlayWindowLayout layout)
    {
#if WINDOWS
        _currentX =
            layout.X;

        _currentY =
            layout.Y;

        _currentWidth =
            layout.Width;

        _currentHeight =
            layout.Height;

        if (_appWindow is null)
        {
            return;
        }

        _appWindow.Resize(
            new SizeInt32(
                _currentWidth,
                _currentHeight
            )
        );

        _appWindow.Move(
            new PointInt32(
                _currentX,
                _currentY
            )
        );
#endif
    }

    private void SaveCurrentLayout()
    {
#if WINDOWS
        overlayLayoutSettingsService
            .SaveLayout(
                OverlayLayoutKind
                    .Crush,
                new OverlayWindowLayout(
                    _currentX,
                    _currentY,
                    _currentWidth,
                    _currentHeight
                )
            );
#endif
    }

    private CrushSessionSnapshot
        CreateSnapshot()
    {
        lock (_stateLock)
        {
            IReadOnlyList<
                CrushSessionRuneLine>
                runeLines =
                    _runes.OrderBy(entry => entry.Value.Name)
                        .Select(entry => new CrushSessionRuneLine(entry.Value.Name, entry.Value.Quantity,
                            entry.Value.Value, entry.Value.Lots) { DofusDbId = entry.Key }).ToArray();

            double? totalValue =
                (runeLines.Count > 0 || _networkCrushCount > 0) &&
                runeLines.All(
                    rune =>
                        rune.Value
                            is not null
                )
                    ? runeLines.Sum(
                        rune =>
                            rune.Value
                                .GetValueOrDefault()
                    )
                    : null;

            double? discountedTotalValue = totalValue * (1 - _sessionDiscountPercent / 100);

            return new CrushSessionSnapshot(
                _isRunning,
                _scannedRuneCells.Count,
                _idleCaptureCount,
                _lastCursorX,
                _lastCursorY,
                _networkCrushCount,
                runeLines,
                totalValue,
                _sessionDiscountPercent,
                discountedTotalValue,
                _errorMessage
            );
        }
    }

    private void PublishSnapshot()
    {
        CrushSessionSnapshot snapshot;
        lock (_stateLock)
        {
            snapshot = CreateSnapshot();
            _workspace?.PublishCrush(snapshot,
                string.Join(" · ", _sessionEquipments.Values.Select(item => item.EquipmentName)), _sessionServerName ?? "");
        }

        MainThread
            .BeginInvokeOnMainThread(
                () =>
                {
                    _page?.Update(
                        snapshot
                    );
                }
            );
    }

    public async Task ApplyNetworkCrushAsync(
        IReadOnlyList<NetworkCrushResultLine> lines,
        DateTime observedAtUtc,
        string serverName,
        CancellationToken cancellationToken = default)
    {
        if (lines.Count == 0)
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(serverName))
            return;

        using IServiceScope scope =
            serviceScopeFactory.CreateScope();

        RunesService runesService =
            scope.ServiceProvider
                .GetRequiredService<RunesService>();

        ItemsService itemsService =
            scope.ServiceProvider
                .GetRequiredService<ItemsService>();

        MarketPriceService marketPriceService =
            scope.ServiceProvider
                .GetRequiredService<MarketPriceService>();

        IReadOnlyCollection<Rune> runeCatalog =
            await runesService
                .GetLocalRunesAsync(
                    cancellationToken);

        Dictionary<long, Rune> runesById =
            runeCatalog.ToDictionary(
                rune => rune.DofusDbId);

        Dictionary<long, Equipment?> equipments =
            [];

        foreach (
            long equipmentId in lines
                .Select(line =>
                    line.EquipmentDofusDbId)
                .Where(id =>
                    id > 0)
                .Distinct())
        {
            equipments[equipmentId] =
                await itemsService
                    .GetEquipmentAsync(
                        equipmentId,
                        cancellationToken);
        }

        IReadOnlyDictionary<
            (long DofusDbId, int Quantity),
            MarketPriceObservation>
            observations =
                await marketPriceService.GetRunePricesAsync(serverName, cancellationToken);

        CrushHistorySessionWriteModel?
            history = null;
        long capturedSessionId;
        lines = CrushOperationAssessment.PrepareBatch(lines);
        var networkEquipment = lines.Select((line, index) => new CrushHistoryEquipmentWriteModel(
            line.EquipmentDofusDbId, equipments.GetValueOrDefault(line.EquipmentDofusDbId)?.Name ?? $"Objet #{line.EquipmentDofusDbId}",
            line.CoefficientPercent, CoefficientSource.InGameAutomatic, index + 1)
        {
            // Preserve the actual split immediately, even when enrichment fails.
            Comparison = new(null, line.Runes.Count == 0 ? 0 : null, null, 0, 0, 0, null,
                line.Runes.Where(r => r.DofusDbId > 0 && r.Quantity > 0).GroupBy(r => r.DofusDbId)
                    .Select(g => new CrushRuneComparison(runesById.GetValueOrDefault(g.Key)?.Name ?? $"Rune #{g.Key}",
                        null, g.Sum(r => r.Quantity)) { DofusDbId = g.Key }).ToArray()) { CostsAvailable = false,
                    Initial = CrushOperationAssessment.InitialQuote(line, equipments.GetValueOrDefault(line.EquipmentDofusDbId)?.Level),
                    PredictedCoefficient = CrushOperationAssessment.Prediction(line, equipments.GetValueOrDefault(line.EquipmentDofusDbId)?.Level),
                    FocusEvidence = CrushFocusEvidence.Unknown }
        }).ToArray();

        lock (_stateLock)
        {
            // The Dofus result window represents one crushing
            // transaction. Mirror that behavior: each kci replaces
            // the previous result instead of accumulating forever.
            _sessionId++;
            capturedSessionId = _sessionId;
            _valuationRefreshRevision++;

            _isRunning = false;
            _errorMessage = null;

            _scannedRuneCells.Clear();
            _runes.Clear();
            _sessionEquipments.Clear();

            _idleCaptureCount = 0;
            _lastCursorX = null;
            _lastCursorY = null;

            _networkCrushCount =
                lines.Count;

            _sessionStartedAtUtc =
                observedAtUtc;

            _sessionServerName =
                serverName;

            _sessionDiscountPercent = RuneSaleValuation.ListingTaxPercent;

            _historySaveRequested =
                false;
            _historySaveStarted =
                false;
            _historySaved =
                false;
            _activeCaptureCount =
                0;
            _pendingProcessingCount =
                0;

            int rowIndex = 0;

            foreach (
                NetworkCrushResultLine line
                in lines)
            {
                rowIndex++;

                if (line.EquipmentDofusDbId > 0)
                {
                    string equipmentName =
                        equipments.TryGetValue(
                                line.EquipmentDofusDbId,
                                out Equipment? equipment) &&
                            equipment is not null
                            ? equipment.Name
                            : $"Item #{line.EquipmentDofusDbId}";

                    _sessionEquipments[
                        line.EquipmentDofusDbId] =
                            new CrushCoefficientScanResult(
                                line.EquipmentDofusDbId,
                                equipmentName,
                                line.CoefficientPercent,
                                rowIndex);
                }

                foreach (
                    NetworkCrushRuneResult runeResult
                    in line.Runes)
                {
                    if (runeResult.DofusDbId <= 0 ||
                        runeResult.Quantity <= 0)
                    {
                        continue;
                    }

                    if (!_runes.TryGetValue(
                            runeResult.DofusDbId,
                            out AccumulatedRune?
                                accumulatedRune))
                    {
                        string runeName =
                            runesById.TryGetValue(
                                    runeResult.DofusDbId,
                                    out Rune? rune)
                                ? rune.Name
                                : $"Rune #{runeResult.DofusDbId}";

                        accumulatedRune =
                            new AccumulatedRune
                            {
                                Name =
                                    runeName
                            };

                        _runes[
                            runeResult.DofusDbId] =
                                accumulatedRune;
                    }

                    accumulatedRune.Quantity =
                        checked(
                            accumulatedRune.Quantity +
                            runeResult.Quantity);
                }
            }

            foreach (
                KeyValuePair<long, AccumulatedRune>
                    rune in _runes)
            {
                MarketValueResult? value =
                    marketPriceService
                        .CalculateValue(
                            rune.Key,
                            rune.Value.Quantity,
                            observations);

                rune.Value.Value =
                    value?.Value;

                rune.Value.Lots = BuildRuneLotBreakdown(value);
            }

            // Each passive kci is already a complete and final result,
            // so it can be written to crushing history immediately.
            _historySaveRequested =
                true;

            history =
                TryPrepareHistorySaveLocked(
                    _sessionId, networkEquipment);
            _workspace?.BeginCrush(history);
        }

        PublishSnapshot();
        if (history is not null)
            _ = PersistHistoryAsync(capturedSessionId, history, services =>
                CrushOperationAssessment.AddToHistoryAsync(services, history, lines, equipments, runesById, observations));

        // A passive kci is an explicit crushing result:
        // surface it immediately even if the user had hidden
        // the overlay previously.
        await MainThread
            .InvokeOnMainThreadAsync(
                Show
            );
    }

    private string? RuneMarketServer => _workspace?.RuneMarketServer ?? currentServerState.ServerName;

    private void OnMarketDataChanged(
        object? sender,
        MarketDataChangedEventArgs change)
    {
        if (change.ObjectType != MarketObjectType.Rune)
            return;

        long sessionId;
        long revision;
        (long RuneId, int Quantity)[] runeQuantities;

        lock (_stateLock)
        {
            // Don't change an old result after switching servers, and
            // never refresh for unrelated runes or an empty session.
            if (_networkCrushCount <= 0 ||
                _runes.Count == 0 ||
                (change.DofusDbId!=0 && !_runes.ContainsKey(change.DofusDbId)) ||
                !string.Equals(
                    _sessionServerName,
                    change.ServerName,
                    StringComparison.Ordinal) ||
                !string.Equals(
                    RuneMarketServer,
                    change.ServerName,
                    StringComparison.Ordinal))
            {
                return;
            }

            sessionId = _sessionId;
            revision = ++_valuationRefreshRevision;
            runeQuantities = _runes
                .Select(entry =>
                    (RuneId: entry.Key, Quantity: entry.Value.Quantity))
                .ToArray();
        }

        // Notifications are synchronous and can originate on the network
        // worker. Never await SQLite or the UI inside that worker.
        Task refresh = RefreshCurrentRuneValuesAsync(
            sessionId,
            revision,
            change.ServerName,
            runeQuantities);

        lock (_stateLock)
        {
            if (_sessionId == sessionId &&
                _valuationRefreshRevision == revision)
            {
                _lastValuationRefresh = refresh;
            }
        }
    }

    private async Task RefreshCurrentRuneValuesAsync(
        long sessionId,
        long revision,
        string serverName,
        IReadOnlyList<(long RuneId, int Quantity)> runeQuantities)
    {
        try
        {
            using IServiceScope scope = serviceScopeFactory.CreateScope();

            MarketPriceService marketPriceService =
                scope.ServiceProvider.GetRequiredService<MarketPriceService>();

            IReadOnlyDictionary<
                (long DofusDbId, int Quantity),
                MarketPriceObservation> observations =
                    await marketPriceService.GetRunePricesAsync(serverName);

            Dictionary<
                long,
                (double? Value, IReadOnlyList<CrushSessionRuneLotLine> Lots)>
                valuations = [];

            foreach ((long runeId, int quantity) in runeQuantities)
            {
                MarketValueResult? value =
                    marketPriceService.CalculateValue(
                        runeId, quantity, observations);

                valuations[runeId] = (
                    value?.Value,
                    BuildRuneLotBreakdown(value));
            }

            lock (_stateLock)
            {
                if (_sessionId != sessionId ||
                    _valuationRefreshRevision != revision ||
                    _networkCrushCount <= 0 ||
                    !string.Equals(
                        _sessionServerName, serverName,
                        StringComparison.Ordinal) ||
                    !string.Equals(
                        RuneMarketServer, serverName,
                        StringComparison.Ordinal))
                {
                    return;
                }

                foreach (KeyValuePair<
                    long,
                    (double? Value, IReadOnlyList<CrushSessionRuneLotLine> Lots)>
                    entry in valuations)
                {
                    if (!_runes.TryGetValue(
                        entry.Key, out AccumulatedRune? rune))
                        return;

                    rune.Value = entry.Value.Value;
                    rune.Lots = entry.Value.Lots;
                }
            }

            // Never change the saved HistoryService write model or save
            // another session on an ordinary price update.
            if (_page is not null || _workspace is not null)
                PublishSnapshot();
        }
        catch (Exception exception)
        {
            logger.LogWarning(
                exception,
                "Actualisation de la valorisation du concassage impossible.");
        }
    }

    internal static IReadOnlyList<CrushSessionRuneLotLine> BuildRuneLotBreakdown(MarketValueResult? value) =>
        value?.UnitValuation is { } unit
            ? [new((long)unit.Quantity, unit.Reference.Quantity, unit.Reference.Price, unit.Reference.Quantity > 1,
                unit.Reference.Source, unit.Reference.ObservedAtUtc)]
            : value?.Lots.Select(lot => new CrushSessionRuneLotLine(lot.Count, lot.Observation.Quantity, lot.Price,
                false, lot.Observation.Source, lot.Observation.ObservedAtUtc)).ToArray() ?? [];

    private CrushHistorySessionWriteModel?
        TryPrepareHistorySaveLocked(
            long sessionId, IReadOnlyList<CrushHistoryEquipmentWriteModel>? networkEquipment = null)
    {
        if (sessionId !=
                _sessionId ||
            !_historySaveRequested ||
            _historySaveStarted ||
            _historySaved ||
            _activeCaptureCount > 0 ||
            _pendingProcessingCount > 0 ||
            _errorMessage is not null ||
            (_runes.Count == 0 && networkEquipment is null) ||
            string.IsNullOrWhiteSpace(
                _sessionServerName))
        {
            return null;
        }

        IReadOnlyList<
            CrushHistoryEquipmentWriteModel>
            equipments = networkEquipment ??
                _sessionEquipments
                    .Values
                    .OrderBy(result =>
                        result.RowY)
                    .Select(result =>
                        new
                        CrushHistoryEquipmentWriteModel(
                            result.DofusDbId,
                            result.EquipmentName,
                            result.CoefficientPercent,
                            CoefficientSource
                                .InGameAutomatic,
                            result.RowY
                        )
                    )
                    .ToArray();

        IReadOnlyList<
            CrushHistoryRuneWriteModel>
            runes =
                _runes
                    .OrderBy(entry =>
                        entry.Value.Name)
                    .Select(entry =>
                        new
                        CrushHistoryRuneWriteModel(
                            entry.Key,
                            entry.Value.Name,
                            entry.Value.Quantity,
                            entry.Value.Value,
                            entry.Value.Lots
                                .Select(lot =>
                                    new
                                    CrushHistoryRuneLotWriteModel(
                                        lot.Count,
                                        lot.LotQuantity,
                                        lot.LotPrice,
                                        lot.IsEstimated,
                                        lot.PriceSource,
                                        lot.PriceObservedAtUtc
                                    )
                                )
                                .ToArray()
                        )
                    )
                    .ToArray();

        double? totalValue =
            runes.All(rune =>
                rune.Value is not null)
                ? runes.Sum(rune =>
                    rune.Value
                        .GetValueOrDefault())
                : null;

        double? discountedTotalValue = totalValue * (1 - _sessionDiscountPercent / 100);

        _historySaveStarted =
            true;

        return new CrushHistorySessionWriteModel(
            _sessionServerName!,
            _sessionStartedAtUtc == default
                ? DateTime.UtcNow
                : _sessionStartedAtUtc,
            DateTime.UtcNow,
            totalValue,
            _sessionDiscountPercent,
            discountedTotalValue,
            equipments,
            runes
        );
    }

    private async Task PersistHistoryAsync(
        long sessionId,
        CrushHistorySessionWriteModel
            history, Func<IServiceProvider, Task<CrushHistorySessionWriteModel>>? enrich = null)
    {
        try
        {
            using IServiceScope scope =
                serviceScopeFactory
                    .CreateScope();

            HistoryService historyService =
                scope
                    .ServiceProvider
                    .GetRequiredService<
                        HistoryService>();

            if (enrich is not null)
            {
                try { history = await enrich(scope.ServiceProvider); }
                catch (Exception error)
                {
                    scope.ServiceProvider.GetService<ILogger<CrushSessionService>>()?
                        .LogWarning(error, "Could not compare the observed crushing result; saving the original result");
                }
            }
            lock (_stateLock)
            {
                if (sessionId == _sessionId) _workspace?.PublishCrushHistory(history, show: false);
            }
            await historyService
                .SaveCrushSessionAsync(
                    history
                );

            lock (_stateLock)
            {
                if (sessionId ==
                    _sessionId)
                {
                    _historySaved =
                        true;
                }
            }
        }
        catch
        {
            lock (_stateLock)
            {
                if (sessionId ==
                    _sessionId)
                {
                    _historySaveStarted =
                        false;
                }
            }

            // L'historique ne doit jamais casser
            // une session F9 ou l'overlay.
        }
    }

#if WINDOWS
    private static void MakeTransparent(
        IntPtr hwnd,
        byte opacity)
    {
        nint style =
            GetWindowLongPtr(
                hwnd,
                GwlExStyle
            );

        SetWindowLongPtr(
            hwnd,
            GwlExStyle,
            style |
            (nint)WsExLayered
        );

        SetLayeredWindowAttributes(
            hwnd,
            0,
            opacity,
            LwaAlpha
        );
    }

    [DllImport(
        "user32.dll",
        EntryPoint =
            "GetWindowLongPtrW"
    )]
    private static extern nint
        GetWindowLongPtr(
            IntPtr hwnd,
            int index
        );

    [DllImport(
        "user32.dll",
        EntryPoint =
            "SetWindowLongPtrW"
    )]
    private static extern nint
        SetWindowLongPtr(
            IntPtr hwnd,
            int index,
            nint newStyle
        );

    [DllImport("user32.dll")]
    [return: MarshalAs(
        UnmanagedType.Bool)]
    private static extern bool
        ShowWindow(
            IntPtr hWnd,
            int nCmdShow
        );

    [DllImport("user32.dll")]
    [return: MarshalAs(
        UnmanagedType.Bool)]
    private static extern bool
        SetLayeredWindowAttributes(
            IntPtr hwnd,
            uint colorKey,
            byte alpha,
            uint flags
        );
#endif

    private sealed record
        ScannedRuneCellIdentity(
            ulong RowFingerprint,
            int RowHeight,
            int RowOccurrence,
            int ColumnIndex,
            int RuneLineIndex
        );

    private sealed class
        AccumulatedRune
    {
        public required string Name
        {
            get;
            init;
        }

        public int Quantity
        {
            get;
            set;
        }

        public double? Value
        {
            get;
            set;
        }

        public IReadOnlyList<
            CrushSessionRuneLotLine> Lots
        {
            get;
            set;
        } = [];
    }

}
