using System.Collections.Frozen;
using System.Numerics;

namespace BestCrush.Services;

public sealed record PetFoodSelection(bool UseStocks,IReadOnlySet<long> Skipped,long Revision)
{
    public long? FocusedFoodId {get;init;}
    public int ChoiceDepth=>Math.Max(Skipped.Count,FocusedFoodId is null?0:1);
    internal PetFoodMarketRow? Resolve(IReadOnlyList<PetFoodMarketRow> rows)=>
        (FocusedFoodId is {} id?rows.FirstOrDefault(row=>row.Food.Id==id):null)
        ?? rows.FirstOrDefault(row=>row.Cost100 is not null && row.Food.Experience>0 && !Skipped.Contains(row.Food.Id));
    public static PetFoodSelection Default {get;}=new(false,Array.Empty<long>().ToFrozenSet(),0);
    internal IReadOnlyDictionary<long,BigInteger> PlanningStock(IReadOnlyDictionary<long,BigInteger> stock) =>
        new Dictionary<long,BigInteger>();
}

// Session-only choices shared by the page, overlay and their common analysis.
public sealed class PetFoodPreferences
{
    private readonly object _gate=new();
    private PetFoodSelection _selection=PetFoodSelection.Default;
    private readonly List<long> _history=[];
    public PetFoodSelection Selection {get {lock(_gate)return _selection;}}
    public event Action? Changed;
    public void Select(long id,IEnumerable<long> ranking)
    {
        var ordered=ranking.Distinct().ToArray();int index=Array.IndexOf(ordered,id);
        if(id<=0 || index<0)return;
        lock(_gate)
        {
            if(_selection.FocusedFoodId==id)return;
            _history.Clear();_history.AddRange(ordered.Take(index));
            _selection=_selection with{FocusedFoodId=id,Skipped=_history.ToFrozenSet(),Revision=_selection.Revision+1};
        }
        Changed?.Invoke();
    }
    public void SetUseStocks(bool use)
    {
        lock(_gate){if(_selection.UseStocks==use)return;_selection=_selection with {UseStocks=use,Revision=_selection.Revision+1};}
        Changed?.Invoke();
    }
    public void Skip(long id)
    {
        lock(_gate)
        {
            if(id<=0 || _selection.Skipped.Contains(id))return;
            _history.Add(id);
            _selection=_selection with {FocusedFoodId=null,Skipped=_selection.Skipped.Append(id).ToFrozenSet(),Revision=_selection.Revision+1};
        }
        Changed?.Invoke();
    }
    public void Previous()
    {
        lock(_gate)
        {
            if(_history.Count==0 && _selection.FocusedFoodId is null)return;
            if(_history.Count>0)_history.RemoveAt(_history.Count-1);
            _selection=_selection with {FocusedFoodId=null,Skipped=_history.ToFrozenSet(),Revision=_selection.Revision+1};
        }
        Changed?.Invoke();
    }
    public void Reset()
    {
        lock(_gate)
        {
            if(_selection.Skipped.Count==0 && _selection.FocusedFoodId is null)return;
            _history.Clear();
            _selection=_selection with {FocusedFoodId=null,Skipped=PetFoodSelection.Default.Skipped,Revision=_selection.Revision+1};
        }
        Changed?.Invoke();
    }
}
