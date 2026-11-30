using BestCrush.Services;
using Microsoft.Maui.ApplicationModel;
using Microsoft.Extensions.Logging;

namespace BestCrush;

public partial class App : Application
{
    private readonly OverlayService _overlayService;
    private readonly DofusNetworkCaptureService
        _networkCaptureService;
    private readonly ILogger<App> _logger;

    public App(
        OverlayService overlayService,
        DofusNetworkCaptureService networkCaptureService,ILogger<App> logger)
    {
        InitializeComponent();

        _overlayService = overlayService;
        _networkCaptureService = networkCaptureService;
        _logger=logger;
    }

    protected override Window CreateWindow(
        IActivationState? activationState)
    {
        Window mainWindow = new(new MainPage())
        {
            Title =
                $"Best Crush v{CurrentVersion.Version.WithoutMetadata()}"
        };

        mainWindow.Created += (_, _) =>
        {
            _networkCaptureService.Start();

            StartOverlays();
        };
        mainWindow.Activated+=(_,_)=>StartOverlays();
        void StartOverlays()=>mainWindow.Dispatcher.Dispatch(()=>
        {
            try{_overlayService.Initialize();}
            catch(Exception error){_logger.LogError(error,"Unable to start overlays; retrying on the next activation.");}
        });

        mainWindow.Destroying += (_, _) =>
        {
            _networkCaptureService.Stop();
            _overlayService.Shutdown();
        };

        return mainWindow;
    }
}
