namespace BestCrush.Services;

public sealed class TableSortState
{
    public string? Column {get;private set;}
    public bool Ascending {get;private set;}=true;
    public string Key=>$"{Column}:{Ascending}";
    public void Select(string column){Ascending=Column!=column || !Ascending;Column=column;}
    public void Reset(){Column=null;Ascending=true;}
    public string AriaSort(string column)=>Column!=column?"none":Ascending?"ascending":"descending";
    public string Icon(string column)=>Column!=column?"":Ascending?"▲":"▼";
    public IEnumerable<T> Apply<T>(IEnumerable<T> rows,Func<T,IComparable?> value,Func<T,string>? name=null)
    {
        if(Column is null)return rows;
        var present=rows.OrderByDescending(row=>value(row) is not null);
        var ordered=Ascending?present.ThenBy(value,Values):present.ThenByDescending(value,Values);
        return name is null?ordered:ordered.ThenBy(name,StringComparer.CurrentCultureIgnoreCase);
    }
    private static readonly IComparer<IComparable?> Values=Comparer<IComparable?>.Create((a,b)=>
        a is null?b is null?0:-1:b is null?1:a is string sa && b is string sb
            ?StringComparer.CurrentCultureIgnoreCase.Compare(sa,sb):a.CompareTo(b));
}
