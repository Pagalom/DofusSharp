using BestCrush.Domain.Services;
using BestCrush.Models;
using Microsoft.Maui.Storage;
using System.Text.Json;

namespace BestCrush.Services;

public sealed class BestCrushSettingsService
    : IBestCrushSettingsProvider
{
    private readonly IPreferences? _breedingPreferences;
    private IPreferences BreedingPreferences => _breedingPreferences ?? Preferences.Default;
    public BestCrushSettingsService() { }
    internal BestCrushSettingsService(IPreferences breedingPreferences) => _breedingPreferences = breedingPreferences;
    private const string EquipmentCaptureKey =
        "Settings.EquipmentCaptureEnabled";

    private const string RuneCaptureKey =
        "Settings.RuneCaptureEnabled";

    private const string ResourceCaptureKey =
        "Settings.ResourceCaptureEnabled";

    private const string CoefficientCaptureKey =
        "Settings.CoefficientCaptureEnabled";

    private const string TargetRoiKey =
        "Settings.TargetRoiPercent";

    private const string CrushYieldEstimationModeKey =
        "Settings.CrushYieldEstimationMode";



    private const string SearchFilterPresetsKey =
        "Settings.SearchFilterPresets";

    private const string
        DevToolRemoveScreenshotsByDefaultKey =
            "Settings.DevTool_RemoveScreenshotsByDefault";

    public bool EquipmentCaptureEnabled
    {
        get =>
            Preferences.Get(
                EquipmentCaptureKey,
                true
            );

        set =>
            Preferences.Set(
                EquipmentCaptureKey,
                value
            );
    }

    public bool RuneCaptureEnabled
    {
        get =>
            Preferences.Get(
                RuneCaptureKey,
                true
            );

        set =>
            Preferences.Set(
                RuneCaptureKey,
                value
            );
    }

    public bool ResourceCaptureEnabled
    {
        get =>
            Preferences.Get(
                ResourceCaptureKey,
                true
            );

        set =>
            Preferences.Set(
                ResourceCaptureKey,
                value
            );
    }

    public bool CoefficientCaptureEnabled
    {
        get =>
            Preferences.Get(
                CoefficientCaptureKey,
                true
            );

        set =>
            Preferences.Set(
                CoefficientCaptureKey,
                value
            );
    }

    public bool DevTool_RemoveScreenshotsByDefault
    {
        get =>
            Preferences.Get(
                DevToolRemoveScreenshotsByDefaultKey,
                true
            );

        set =>
            Preferences.Set(
                DevToolRemoveScreenshotsByDefaultKey,
                value
            );
    }

    // Nouveau nom fonctionnel du DevTool.
    // On conserve la préférence historique afin de ne pas
    // casser les réglages existants : "keep" est simplement
    // l'inverse de l'ancien "remove screenshots".
    public bool DevTool_KeepDebugArtifacts
    {
        get =>
            !DevTool_RemoveScreenshotsByDefault;

        set =>
            DevTool_RemoveScreenshotsByDefault =
                !value;
    }

    public CrushYieldEstimationMode CrushYieldEstimationMode
    {
        get
        {
            int storedValue =
                Preferences.Get(
                    CrushYieldEstimationModeKey,
                    (int)CrushYieldEstimationMode.Average
                );

            return Enum.IsDefined(
                typeof(CrushYieldEstimationMode),
                storedValue
            )
                ? (CrushYieldEstimationMode)storedValue
                : CrushYieldEstimationMode.Average;
        }

        set =>
            Preferences.Set(
                CrushYieldEstimationModeKey,
                (int)value
            );
    }

    public event Action? TargetRoiChanged;

    public event Action? BreedingSettingsChanged;
    public event Action? PetFoodBudgetChanged;
    public event Action? PetFoodDisplayChanged;
    public long? PetFoodBudgetKamas
    {
        get=>long.TryParse(BreedingPreferences.Get("Settings.PetFoodBudgetKamas",""),out var value)?Math.Max(0,value):null;
        set
        {
            var next=value is {} amount?Math.Max(0,amount):(long?)null;
            if(next==PetFoodBudgetKamas)return;
            BreedingPreferences.Set("Settings.PetFoodBudgetKamas",next?.ToString(System.Globalization.CultureInfo.InvariantCulture)??"");
            PetFoodBudgetChanged?.Invoke();
        }
    }
    public bool PetFoodShowPrice
    {
        get=>BreedingPreferences.Get("Settings.PetFoodShowPrice",false);
        set{if(value==PetFoodShowPrice)return;BreedingPreferences.Set("Settings.PetFoodShowPrice",value);PetFoodDisplayChanged?.Invoke();}
    }

    public int BreedingMinimumChancePercent
    {
        get => Math.Clamp(BreedingPreferences.Get("Settings.BreedingMinimumChancePercent", 65), 0, 100);
        set
        {
            int threshold = Math.Clamp(value, 0, 100);
            if (threshold == BreedingMinimumChancePercent) return;
            BreedingPreferences.Set("Settings.BreedingMinimumChancePercent", threshold);
            BreedingSettingsChanged?.Invoke();
        }
    }

    public BreedingPlanningMode BreedingPlanningMode
    {
        get
        {
            int stored = BreedingPreferences.Get("Settings.BreedingPlanningMode", (int)global::BestCrush.Services.BreedingPlanningMode.Economy);
            return Enum.IsDefined(typeof(BreedingPlanningMode), stored) ? (BreedingPlanningMode)stored : global::BestCrush.Services.BreedingPlanningMode.Economy;
        }
        set
        {
            if (!Enum.IsDefined(value)) throw new ArgumentOutOfRangeException(nameof(value));
            if (value == BreedingPlanningMode) return;
            BreedingPreferences.Set("Settings.BreedingPlanningMode", (int)value);
            BreedingSettingsChanged?.Invoke();
        }
    }

    public int BreedingCapturesPerDay
    {
        get => Math.Clamp(BreedingPreferences.Get("Settings.BreedingCapturesPerDay", 0), 0, 10000);
        set
        {
            int limit = Math.Clamp(value, 0, 10000);
            if (limit == BreedingCapturesPerDay) return;
            BreedingPreferences.Set("Settings.BreedingCapturesPerDay", limit);
            BreedingSettingsChanged?.Invoke();
        }
    }

    public long ProductionBudgetKamas
    {
        get => Math.Max(0, BreedingPreferences.Get("Settings.ProductionBudgetKamas", 0L));
        set
        {
            long budget = Math.Max(0, value);
            if (budget == ProductionBudgetKamas) return;
            BreedingPreferences.Set("Settings.ProductionBudgetKamas", budget);
            BreedingSettingsChanged?.Invoke();
        }
    }

    public BreedingPlanningOptions BreedingPlanning => new(BreedingMinimumChancePercent, BreedingPlanningMode)
        { CapturesPerDay = BreedingCapturesPerDay, BudgetKamas = ProductionBudgetKamas > 0 ? ProductionBudgetKamas : null };

    public double TargetRoiPercent
    {
        get =>
            Preferences.Get(
                TargetRoiKey,
                15.0
            );

        set
        {
            double target = Math.Clamp(value, 0.0, 1000.0);
            if (target == TargetRoiPercent)
                return;

            Preferences.Set(
                TargetRoiKey,
                target
            );
            TargetRoiChanged?.Invoke();
        }
    }

    public IReadOnlyList<SearchFilterPreset>
        GetSearchFilterPresets()
    {
        string json =
            Preferences.Get(
                SearchFilterPresetsKey,
                string.Empty
            );

        if (string.IsNullOrWhiteSpace(
            json))
        {
            return [];
        }

        try
        {
            return JsonSerializer
                .Deserialize<List<SearchFilterPreset>>(
                    json
                )
                ?? [];
        }
        catch
        {
            return [];
        }
    }

    public void SaveSearchFilterPresets(
        IEnumerable<SearchFilterPreset> presets)
    {
        string json =
            JsonSerializer.Serialize(
                presets
                    .OrderBy(
                        preset => preset.Name,
                        StringComparer.CurrentCultureIgnoreCase
                    )
                    .ToList()
            );

        Preferences.Set(
            SearchFilterPresetsKey,
            json
        );
    }

    double IBestCrushSettingsProvider
        .TargetRoiPercent =>
            TargetRoiPercent;


}
