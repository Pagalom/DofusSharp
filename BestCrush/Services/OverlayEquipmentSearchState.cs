using BestCrush.Domain.Models;
using BestCrush.Models;
using BestCrush.Domain.Services;

namespace BestCrush.Services;

/// <summary>Session-only catalogue search. Keeps lightweight metadata, never recipe graphs or character data.</summary>
public sealed class OverlayEquipmentSearchState
{
    private readonly object _gate = new();
    private Equipment[] _catalogue = [];
    private CraftingJob[] _jobs = [];
    private Query? _applied;
    private CrushingSearchFilters? _moduleResultFilters;
    private RuneFilterCriterion[] _importedRunes=[];
    public string Text { get; set; } = "";
    public int? LevelMin { get; set; }
    public int? LevelMax { get; set; }
    public HashSet<long> JobIds { get; } = [];
    public long? JobId
    {
        get => JobIds.Count == 1 ? JobIds.Single() : null;
        set { JobIds.Clear(); if (value is { } id) JobIds.Add(id); }
    }
    public HashSet<EquipmentType> Types { get; } = [];
    public CoefficientOrigins Origins { get; set; }
    public HashSet<long> RuneIds { get; } = [];
    public RuneFilterMatchMode RuneMatchMode { get; set; }
    public bool FiltersOpen { get; set; }
    public bool ResultsOpen { get; set; }
    public bool HasSearched => _applied is not null;
    public bool AnalysisPending {get;private set;}
    public bool CatalogueReady { get; private set; }
    public bool JobsReady { get; private set; }
    public string? Error { get; internal set; }
    public string? JobsError { get; internal set; }
    public IReadOnlyList<Rune> Runes { get; private set; } = [];
    public EquipmentJobFilterCatalog? Jobs { get; private set; }
    public IReadOnlyList<Equipment> Results { get; private set; } = [];
    public IReadOnlyDictionary<long,OverlayEquipmentIndicators> Indicators {get;private set;} = new Dictionary<long,OverlayEquipmentIndicators>();
    public int VisibleCount { get; set; } = 20;
    public int FilterCount => Origins.SelectedCount() + Types.Count + RuneIds.Count + JobIds.Count + (LevelMin.HasValue ? 1 : 0) + (LevelMax.HasValue ? 1 : 0);
    public string? IndicatorError {get;internal set;}
    internal long[] MissingIndicatorIds(IEnumerable<long>? additional=null)
    {lock(_gate)return Results.Take(VisibleCount).Select(item=>item.DofusDbId).Concat(additional??[]).Distinct()
        .Where(id=>!Indicators.TryGetValue(id,out var value)||!value.Loaded).ToArray();}
    internal void MergeIndicators(IReadOnlyDictionary<long,OverlayEquipmentIndicators> updates)
    {
        lock(_gate)
        {
            var merged=Indicators.ToDictionary();
            foreach(var entry in updates)merged[entry.Key]=entry.Value;
            Indicators=merged;IndicatorError=null;
        }
    }
    internal void InvalidateIndicators(MarketDataChangedEventArgs change)
    {
        lock(_gate)Indicators=Indicators.Where(entry=>change.DofusDbId!=0 && !entry.Value.Groups.Any(group=>
            group.Lines.Any(line=>line.ItemId==change.DofusDbId))).ToDictionary();
    }

    internal void Load(IEnumerable<Equipment> items, IEnumerable<Rune> runes)
    {
        lock (_gate)
        {
            _catalogue = items.Select(Lightweight).ToArray();
            Runes = runes.Where(r=>CrushingFocusRules.IsFilterRune(r.Name)).OrderBy(r => r.Name, StringComparer.CurrentCultureIgnoreCase).ToArray();
            CatalogueReady = true;
            Rebuild();
        }
    }
    internal void LoadJobs(IEnumerable<CraftingJob> jobs)
    {
        lock (_gate) { _jobs = jobs.ToArray(); JobsReady = true; JobsError = null; Rebuild(); }
    }
    internal void Merge(IEnumerable<Equipment> items)
    {
        lock (_gate)
        {
            var merged = _catalogue.ToDictionary(e => e.DofusDbId);
            foreach (var item in items) merged[item.DofusDbId] = Lightweight(item);
            _catalogue = merged.Values.ToArray();
            Rebuild();
        }
    }
    public void Apply(IReadOnlyDictionary<long, CoefficientObservation>? coefficients = null)
    {
        if (LevelMin is < 0 or > 200 || LevelMax is < 0 or > 200 || LevelMin > LevelMax)
        { Error = "Niveaux : 0 à 200, minimum ≤ maximum."; return; }
        if (JobIds.Any(job=>Jobs?.ContainsJob(job) != true))
        { Error = "Métier indisponible. Réessayez son chargement."; return; }
        lock (_gate)
        {
            Error = null;
            if (_moduleResultFilters is not null && !_moduleResultFilters.EquivalentTo(ExportFilters()))
            { _moduleResultFilters = null; Indicators=new Dictionary<long,OverlayEquipmentIndicators>(); }
            _applied = new(Text.Trim(), LevelMin, LevelMax, JobIds.Order().ToArray(), Types.ToHashSet(),
                Runes.Where(r => RuneIds.Contains(r.DofusDbId)).Select(r => r.Characteristic).Distinct().ToArray(), RuneMatchMode, Origins, coefficients);
            VisibleCount = 20; ResultsOpen = true; FiltersOpen = false;
            Rebuild();
        }
    }
    public void ResetFilters()
    {
        Origins = CoefficientOrigins.Unfiltered;
        LevelMin = LevelMax = null; JobId = null; Types.Clear(); RuneIds.Clear(); RuneMatchMode = RuneFilterMatchMode.Any;
    }
    public CrushingSearchFilters ExportFilters() => new(Text,LevelMin,LevelMax,JobId,Types.Order().ToArray(),
        RuneIds.Order().Select(id=>Runes.FirstOrDefault(r=>r.DofusDbId==id) is {} rune
            ? new RuneFilterCriterion{DofusDbId=id,Characteristic=rune.Characteristic,RuneName=rune.Name}
            : _importedRunes.FirstOrDefault(r=>r.DofusDbId==id)).OfType<RuneFilterCriterion>().Where(r=>CrushingFocusRules.IsFilterRune(r.RuneName)).ToArray(),RuneMatchMode) { Origins=Origins, JobIds=JobIds.Order().ToArray() };
    internal void ImportFilters(CrushingSearchFilters filters)
    {
        Origins=filters.Origins;
        Text=filters.Text;LevelMin=filters.LevelMin;LevelMax=filters.LevelMax;JobIds.Clear();JobIds.UnionWith(filters.SelectedJobIds);
        Types.Clear();Types.UnionWith(filters.Types);RuneIds.Clear();RuneIds.UnionWith(filters.Runes.Where(r=>CrushingFocusRules.IsFilterRune(r.RuneName)).Select(r=>r.DofusDbId));
        _importedRunes=filters.Runes;RuneMatchMode=filters.RuneMatchMode;Error=null;
    }
    internal void UseModuleResults(IReadOnlyList<Equipment> results,IReadOnlyDictionary<long,OverlayEquipmentIndicators>? indicators=null)
    {
        lock(_gate)
        {
            bool first=_applied is null;
            var filters=ExportFilters();
            _moduleResultFilters=filters;
            _applied=new(filters.Text.Trim(),filters.LevelMin,filters.LevelMax,filters.SelectedJobIds,filters.Types.ToHashSet(),
                filters.Runes.Select(r=>r.Characteristic).Distinct().ToArray(),filters.RuneMatchMode);
            Results=results;VisibleCount=Math.Max(20,VisibleCount);Error=null;AnalysisPending=false;
            Indicators=indicators??new Dictionary<long,OverlayEquipmentIndicators>();
            if(first)ResultsOpen=true;
        }
    }
    internal void SetAnalysisStatus(bool pending,string? error=null)
    {
        lock(_gate)
        {
            AnalysisPending=pending;
            Error=error;
            if(error is not null){Results=[];_moduleResultFilters=ExportFilters();}
        }
    }
    internal void ResetServer()
    {lock(_gate){ResetFilters();Text="";Results=[];Indicators=new Dictionary<long,OverlayEquipmentIndicators>();IndicatorError=null;_applied=null;_moduleResultFilters=null;Error=null;AnalysisPending=false;ResultsOpen=false;}}
    private void Rebuild()
    {
        if (JobsReady) Jobs = new(_jobs, _catalogue);
        // Once analysed, the page owns membership and order until another query is applied.
        if (AnalysisPending || _moduleResultFilters is not null) return;
        if (_applied is not { } query) return;
        Results = _catalogue.Where(e =>
            (query.Text.Length == 0 || e.Name.Contains(query.Text, StringComparison.CurrentCultureIgnoreCase)) &&
            (!query.Min.HasValue || e.Level >= query.Min) && (!query.Max.HasValue || e.Level <= query.Max) &&
            (query.Jobs.Length == 0 || Jobs?.MatchesAny(e, query.Jobs) == true) &&
            (query.Types.Count == 0 || query.Types.Contains(e.Type)) && MatchesRunes(e, query) &&
            query.Origins.Matches(query.Coefficients?.GetValueOrDefault(e.DofusDbId)))
            .OrderByDescending(e => e.Name.Equals(query.Text, StringComparison.CurrentCultureIgnoreCase))
            .ThenBy(e => e.Name, StringComparer.CurrentCultureIgnoreCase).ThenBy(e => e.DofusDbId).ToArray();
    }
    private static bool MatchesRunes(Equipment item, Query query)
        =>CrushingSearchFilters.MatchesRunes(item,query.Runes,query.Match);
    internal static Equipment Lightweight(Equipment source)
    {
        var item = new Equipment(source.DofusDbId) { Name = source.Name, Level = source.Level, Type = source.Type, DofusDbIconId = source.DofusDbIconId };
        item.Characteristics = source.Characteristics.Select(c => new ItemCharacteristicLine(item, c.Characteristic, c.From, c.To)).ToArray();
        return item;
    }
    private sealed record Query(string Text, int? Min, int? Max, long[] Jobs, HashSet<EquipmentType> Types, Characteristic[] Runes, RuneFilterMatchMode Match,
        CoefficientOrigins Origins = CoefficientOrigins.Unfiltered, IReadOnlyDictionary<long, CoefficientObservation>? Coefficients = null);
}
