using System.Text;
using BestCrush.Domain;
using BestCrush.Domain.Services;
using BestCrush.Domain.Services.Upgrades;
using DofusSharp.Dofocus.ApiClients;
using DofusSharp.DofusDb.ApiClients;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Serilog.Events;
using Serilog.Extensions.Logging;
using ILogger = Microsoft.Extensions.Logging.ILogger;
using BestCrush.Services;

namespace BestCrush;

public static class MauiProgram
{
    const string DatabaseFileName = "bestcrush.db";

    public static MauiApp CreateMauiApp()
    {
        string dataDirectory = GetDataDirectory();
        // By default the web view data folder is next to the executable, which might be in a protected location like Program Files.
        Environment.SetEnvironmentVariable("WEBVIEW2_USER_DATA_FOLDER", dataDirectory);

        string dbPath = Path.Combine(dataDirectory, "Data", DatabaseFileName);
        string logPath = Path.Combine(dataDirectory, "Logs", "bestcrush.log");

        SetupSerilog(logPath);

        try
        {
            SerilogLoggerFactory loggerFactory = new(Log.Logger);
            ILogger logger = loggerFactory.CreateLogger("Bootstrap");

            logger.LogInformation("Application starting...");
            logger.LogInformation("Version of binaries: {Version}.", CurrentVersion.Version);

            MauiAppBuilder builder = MauiApp.CreateBuilder();
            builder.UseMauiApp<App>().ConfigureFonts(fonts => { fonts.AddFont("OpenSans-Regular.ttf", "OpenSansRegular"); });

            builder.Services.AddMauiBlazorWebView();
            builder.Services.AddHttpClient("DofusSharp");
#if DEBUG
            builder.Services.AddBlazorWebViewDeveloperTools();
#endif

            ConfigureDatabase(builder, dbPath, logger);

            builder.Services.AddSingleton(new ImageCache(Path.Combine(dataDirectory, "Cache", "images")));
            builder.Services.AddSingleton<IWorkspacePreferences, MauiWorkspacePreferences>();
            builder.Services.AddSingleton<CurrentCharacterState>();
            builder.Services.AddSingleton(new BreedingObjectiveProgressStore(Path.Combine(dataDirectory, "Data", "breeding-objectives.json")));
            builder.Services.AddSingleton(new PetObjectiveProgressStore(Path.Combine(dataDirectory, "Data", "pet-objectives.json")));
            builder.Services.AddSingleton(new WeeklyRoutineStore(Path.Combine(dataDirectory, "Data", "weekly-routine.json")));
            builder.Services.AddSingleton<CurrentDofusClientsState>();
            builder.Services.AddSingleton(new LiveStockRepository(Path.Combine(dataDirectory, "Data", "stock-current.db")));
            builder.Services.AddSingleton<LiveStockService>();
            builder.Services.AddSingleton(_ => new GlobalSalesRepository(Path.Combine(dataDirectory, "Data", "global-sales.db")));
            builder.Services.AddSingleton<ServerViewFilterState>();
            // Inactive by default; only an explicitly opted-in Debug capture
            // exposes ephemeral unverified network candidate cards.
            builder.Services.AddSingleton<CurrentCandidateWindowCardsState>();
#if DEBUG
            builder.Services.AddSingleton(new WindowServerAttributionState(
                diagnosticsEnabled: string.Equals(
                    Environment.GetEnvironmentVariable(
                        "BESTCRUSH_SERVER_LINK_DIAGNOSTICS"), "1",
                    StringComparison.Ordinal)));
#else
            builder.Services.AddSingleton<WindowServerAttributionState>();
#endif
            builder.Services.AddSingleton<LiveDofusClientNetworkBindings>();
            builder.Services.AddSingleton<CurrentAccountProfessionsState>();
            builder.Services.AddSingleton<CurrentWindowProfessionsState>();
            builder.Services.AddSingleton<ServersService>();
            builder.Services.AddSingleton<RunesService>();
            builder.Services.AddSingleton<CrushService>();
            builder.Services.AddSingleton<StartupInitializationService>();
            builder.Services.AddSingleton<BestCrush.Services.OverlayLayoutSettingsService>();
            builder.Services.AddSingleton<BestCrush.Services.MarketCaptureOverlayService>();
            builder.Services.AddSingleton<BestCrush.Services.OverlayControlBarService>();
            builder.Services.AddSingleton<BestCrush.Services.OverlayService>();
            builder.Services.AddSingleton<RuneRankingPreferences>();
            builder.Services.AddSingleton<BestCrush.Services.OverlayWorkspaceService>();
            builder.Services.AddSingleton<BestCrush.Services.OverlayWindowsService>();
            builder.Services.AddSingleton<BestCrush.Services.CrushSessionService>();
            builder.Services.AddSingleton<ItemEconomicGraphState>();
            builder.Services.AddSingleton<ItemEconomicGraphService>();
            builder.Services.AddSingleton<EquipmentMarketOfferBook>();
            builder.Services.AddSingleton<MarketPriceReadCache>();
            builder.Services.AddSingleton<BestCrush.Services.MarketDataChangeNotifier>();
            builder.Services.AddSingleton<BestCrush.Services.Sharing.ObservationStore>();
            builder.Services.AddSingleton<BestCrush.Services.Sharing.SharingService>();
            builder.Services.AddSingleton<BestCrush.Services.DofusWindowService>();
            builder.Services.AddSingleton<BestCrush.Services.MarketClipboardQueue>();
            builder.Services.AddSingleton<BestCrush.Services.DofusCaptureService>();
            builder.Services.AddSingleton<BestCrush.Services.NpcapPrerequisiteService>();
            builder.Services.AddSingleton<BestCrush.Services.DofusNetworkCaptureService>();
            builder.Services.AddSingleton<BestCrush.Services.DofusOcrService>();
            builder.Services.AddSingleton<BestCrush.Services.CurrentServerState>(
                serviceProvider => new CurrentServerState(
                    serviceProvider.GetRequiredService<WindowServerAttributionState>(),
                    automaticRoutingEnabled: true));
            builder.Services.AddSingleton<BestCrush.Domain.Services.IDataPriorityProvider,BestCrush.Services.DataPriorityService>();
            builder.Services.AddSingleton<BestCrush.Services.MarketSourceSelectionService>();
            builder.Services.AddSingleton<BestCrush.Services.BestCrushSettingsService>();
            builder.Services.AddSingleton(provider => new BestCrush.Services.MarketAnalyticsPresetService(
                provider.GetRequiredService<IWorkspacePreferences>(),
                Path.Combine(dataDirectory,"Data","analytics-presets.json")));
            builder.Services.AddSingleton<BestCrush.Domain.Services.IBestCrushSettingsProvider>(serviceProvider => serviceProvider.GetRequiredService<BestCrush.Services.BestCrushSettingsService>());
            builder.Services.AddSingleton<FocusedEquipmentState>();
            builder.Services.AddSingleton<LastNetworkEquipmentState>();
            builder.Services.AddSingleton<WindowScopedNetworkEquipmentState>();
            builder.Services.AddScoped<BestCrush.Services.DofusItemRecognitionService>();
            builder.Services.AddScoped<BestCrush.Services.DofusItemTooltipDetectionService>();
            builder.Services.AddScoped<MarketPriceService>();
            builder.Services.AddScoped<MarketAnalyticsService>();
            builder.Services.AddScoped<ForgemagingDataService>();
            builder.Services.AddSingleton<LiveForgemagingService>();
            builder.Services.AddSingleton<LiveBreedingService>();
            builder.Services.AddScoped<BreedingRefillService>();
            builder.Services.AddScoped<BreedingTradeService>();
            builder.Services.AddScoped<PetOpportunityService>();
            builder.Services.AddSingleton<PetFoodPreferences>();
            builder.Services.AddSingleton<PetFoodMarketService>();
            builder.Services.AddSingleton<FoodRankingPreferences>();
            builder.Services.AddSingleton<PetAnalysisService>();
            builder.Services.AddScoped<PetFoodCatalogService>();
            builder.Services.AddSingleton(new ForgemagingSessionStore(Path.Combine(dataDirectory, "Data", "fm-sessions.json")));
            builder.Services.AddScoped<CoefficientService>();
            builder.Services.AddScoped<CraftCostService>();
            builder.Services.AddScoped<StockCraftPlanner>();
            builder.Services.AddScoped<IOpportunityProvider, CraftOpportunityProvider>();
            builder.Services.AddScoped<IOpportunityProvider, CrushingOpportunityProvider>();
            builder.Services.AddScoped<StockOpportunityService>();
            builder.Services.AddSingleton(provider => new ActivityCatalogService(
                provider.GetRequiredService<IDofusDbClientsFactory>(), provider.GetRequiredService<IHttpClientFactory>(),
                Path.Combine(dataDirectory, "Cache", "activities")));
            builder.Services.AddScoped<ActivityOpportunityService>();
            builder.Services.AddScoped<EquipmentProfitabilityService>();
            builder.Services.AddScoped<HistoryService>();
            builder.Services.AddScoped<ApplicationUpgradesHandler>();
            builder.Services.AddScoped<GameDataUpgradeHandler>();
            builder.Services.AddScoped<ItemsService>();

#if DEBUG
            builder.Services.AddSingleton(DofusDbQuery.Beta(new Uri("https://github.com/DofusSharp/DofusSharp/tree/main/BestCrush")));
            builder.Services.AddSingleton(DofusDbClient.Beta(new Uri("https://github.com/DofusSharp/DofusSharp/tree/main/BestCrush")));
#else
            builder.Services.AddSingleton(DofusDbQuery.Production(new Uri("https://github.com/DofusSharp/DofusSharp/tree/main/BestCrush")));
            builder.Services.AddSingleton(DofusDbClient.Production(new Uri("https://github.com/DofusSharp/DofusSharp/tree/main/BestCrush")));
#endif

            builder.Services.AddSingleton(DofocusClient.Production());

            builder.Logging.ClearProviders();
            builder.Logging.AddSerilog(Log.Logger, true);

            MauiApp app = builder.Build();

            logger.LogInformation("Application started.");

            return app;
        }
        catch (Exception ex)
        {
            Log.Fatal(ex, "Application start-up failed.");
            throw;
        }
    }

    static LoggerConfiguration SetupSerilog(string logPath)
    {
        TimeSpan flushInterval = new(0, 0, 1);

        LoggerConfiguration configuration = new LoggerConfiguration()
            .MinimumLevel.Verbose()
            .MinimumLevel.Override("Microsoft", LogEventLevel.Warning)
            .Enrich.FromLogContext()
            .WriteTo.Console()
            .WriteTo.File(logPath, flushToDiskInterval: flushInterval, encoding: Encoding.UTF8, rollingInterval: RollingInterval.Day, fileSizeLimitBytes: 100_000_000);

#if DEBUG
        configuration.WriteTo.Debug();
#endif

        Log.Logger = configuration.CreateLogger();

        return configuration;
    }

    static void ConfigureDatabase(MauiAppBuilder builder, string dbPath, ILogger logger)
    {
        string? directory = Path.GetDirectoryName(dbPath);
        if (directory is not null && !Directory.Exists(directory))
        {
            Directory.CreateDirectory(directory);
        }

        builder.Services.AddDbContextFactory<BestCrushDbContext>(
            options =>
                options.UseSqlite(
                    $"Data Source={dbPath}"));

        logger.LogInformation("Databases configured at {DbPath}.", dbPath);
    }

    static string GetDataDirectory()
    {
#if WINDOWS
        // use %LOCALAPPDATA% on Windows because it is the path that is cleaned by the installer on uninstall
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "BestCrush");
#else
        return FileSystem.AppDataDirectory;
#endif
    }
}
