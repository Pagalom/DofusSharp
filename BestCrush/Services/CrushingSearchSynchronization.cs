using BestCrush.Domain.Models;
using BestCrush.Models;
using BestCrush.Domain.Services;

namespace BestCrush.Services;

/// <summary>Immutable common filters shared by the module and overlay, isolated by market server.</summary>
public sealed record CrushingSearchFilters(string Text, int? LevelMin, int? LevelMax, long? JobId,
    EquipmentType[] Types, RuneFilterCriterion[] Runes, RuneFilterMatchMode RuneMatchMode)
{
    public CoefficientOrigins Origins { get; init; }
    public long[] JobIds { get; init; } = [];
    public long[] SelectedJobIds => JobIds.Concat(JobId is { } job ? new[] { job } : []).Distinct().Order().ToArray();
    public static bool MatchesRunes(Equipment item,IReadOnlyCollection<Characteristic> criteria,RuneFilterMatchMode mode)
    {
        if(criteria.Count==0)return true;
        bool Positive(Characteristic stat)=>item.Characteristics.Any(c=>c.Characteristic==stat && ((double)c.From+c.To)/2>0);
        return mode==RuneFilterMatchMode.All?criteria.All(Positive):criteria.Any(Positive);
    }
    public static CrushingSearchFilters From(SearchItemsModel model) => new(model.SearchText ?? "", model.LevelMin, model.LevelMax,
        model.CraftJobId, model.EquipmentType.GetSelectedTypes().Order().ToArray(),
        model.RuneFilters.Where(r=>CrushingFocusRules.IsFilterRune(r.RuneName)).OrderBy(r=>r.DofusDbId).Select(r=>new RuneFilterCriterion { DofusDbId=r.DofusDbId, Characteristic=r.Characteristic, RuneName=r.RuneName }).ToArray(), model.RuneMatchMode) { Origins = model.Origins, JobIds = model.CraftJobIds.Order().ToArray() };
    public void ApplyTo(SearchItemsModel model)
    {
        model.Origins=Origins; model.SearchText=Text; model.LevelMin=LevelMin; model.LevelMax=LevelMax; model.CraftJobIds=SelectedJobIds.ToHashSet();
        model.EquipmentType.SetSelectedTypes(Types);
        model.RuneFilters=Runes.Where(r=>CrushingFocusRules.IsFilterRune(r.RuneName)).Select(r=>new RuneFilterCriterion { DofusDbId=r.DofusDbId, Characteristic=r.Characteristic, RuneName=r.RuneName }).ToList();
        model.RuneMatchMode=RuneMatchMode;
    }
    public bool EquivalentTo(CrushingSearchFilters other) => Origins==other.Origins && Text==other.Text && LevelMin==other.LevelMin && LevelMax==other.LevelMax &&
        SelectedJobIds.SequenceEqual(other.SelectedJobIds) && RuneMatchMode==other.RuneMatchMode && Types.SequenceEqual(other.Types) &&
        Runes.Select(r=>(r.DofusDbId,r.Characteristic)).SequenceEqual(other.Runes.Select(r=>(r.DofusDbId,r.Characteristic)));
}
public sealed record CrushingSearchUpdate(string Server, CrushingSearchFilters Filters, long Version, bool Analyze, Guid Origin)
{
    public IReadOnlyList<Equipment>? Results {get;init;}
    public IReadOnlyDictionary<long,OverlayEquipmentIndicators> Indicators {get;init;} = new Dictionary<long,OverlayEquipmentIndicators>();
    public bool IsAnalyzing {get;init;}
    public string? Error {get;init;}
}
public sealed class CrushingSearchSynchronization
{
    private readonly object _gate=new();
    private readonly Dictionary<string,CrushingSearchUpdate> _states=new(StringComparer.OrdinalIgnoreCase);
    private long _version;
    public event Action<CrushingSearchUpdate>? Changed;
    public CrushingSearchUpdate? ForServer(string server){lock(_gate)return _states.GetValueOrDefault(server);}
    public CrushingSearchUpdate Publish(string server,CrushingSearchFilters filters,bool analyze,Guid origin)
    {
        CrushingSearchUpdate update;
        lock(_gate)
        {
            if(!analyze && _states.TryGetValue(server,out var previous) && previous.Filters.EquivalentTo(filters))return previous;
            update=new(server,filters,++_version,analyze,origin);_states[server]=update;
        }
        Changed?.Invoke(update);return update;
    }
    public bool PublishResults(string server,long version,IEnumerable<Equipment> results,IReadOnlyDictionary<long,OverlayEquipmentIndicators>? indicators=null)
    {
        CrushingSearchUpdate update;
        lock(_gate)
        {
            if(!_states.TryGetValue(server,out var state) || state.Version!=version)return false;
            update=state with{Results=results.DistinctBy(e=>e.DofusDbId).Select(OverlayEquipmentSearchState.Lightweight).ToArray(),Indicators=indicators??new Dictionary<long,OverlayEquipmentIndicators>(),IsAnalyzing=false,Error=null};_states[server]=update;
        }
        Changed?.Invoke(update);return true;
    }
    public bool BeginAnalysis(string server,long version) => SetAnalysisStatus(server,version,true,null);
    public bool FailAnalysis(string server,long version,string error) => SetAnalysisStatus(server,version,false,error);
    private bool SetAnalysisStatus(string server,long version,bool analyzing,string? error)
    {
        CrushingSearchUpdate update;
        lock(_gate)
        {
            if(!_states.TryGetValue(server,out var state) || state.Version!=version || (!analyzing && !state.IsAnalyzing))return false;
            update=state with{Results=null,IsAnalyzing=analyzing,Error=error};_states[server]=update;
        }
        Changed?.Invoke(update);return true;
    }
}
