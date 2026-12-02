using BestCrush.Domain.Models;

namespace BestCrush.Domain.Services;

/// <summary>Bounded current-price snapshots; invalidation reloads only changed items, never retains their histories.</summary>
public sealed class MarketPriceReadCache
{
    internal sealed record Key(string Server,MarketObjectType Type,DataPriority Priority,DataPriority Fallback,
        bool LocalSources,bool ExcludeUnavailable,MarketPriceSource? Source);
    private sealed class Entry
    {
        internal readonly SemaphoreSlim Gate=new(1,1);
        internal readonly HashSet<long> Pending=[];
        internal bool ReloadAll;
        internal MarketPriceObservation[]? Rows;
        internal long Used;
    }
    private readonly object _sync=new();
    private readonly Dictionary<Key,Entry> _entries=[];
    private long _clock;
    public void Invalidate(string server,MarketObjectType type,long item)
    {
        lock(_sync)
            foreach(var pair in _entries.Where(pair=>pair.Key.Type==type && string.Equals(pair.Key.Server,server,StringComparison.OrdinalIgnoreCase)))
                if(item==0)pair.Value.ReloadAll=true;else pair.Value.Pending.Add(item);
    }
    internal async Task<IReadOnlyList<MarketPriceObservation>> ReadAsync(Key key,
        Func<long[]?,Task<IReadOnlyList<MarketPriceObservation>>> load,CancellationToken token)
    {
        Entry entry;
        lock(_sync)
        {
            if(!_entries.TryGetValue(key,out entry!))
            {
                // A few source/lot views for two servers fit comfortably; old views cannot grow without bound.
                if(_entries.Count>=16)_entries.Remove(_entries.MinBy(pair=>pair.Value.Used).Key);
                _entries[key]=entry=new();
            }
            entry.Used=++_clock;
        }
        await entry.Gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            bool full;long[] ids;
            lock(_sync)
            {
                full=entry.Rows is null || entry.ReloadAll;ids=entry.Pending.ToArray();
                entry.Pending.Clear();entry.ReloadAll=false;
            }
            if(!full && ids.Length==0)return entry.Rows!;
            try
            {
                // SQLite's async reader still materializes synchronously. Keep it off the UI dispatcher.
                var rows=await Task.Run(()=>load(full?null:ids),token).ConfigureAwait(false);
                var changed=ids.ToHashSet();
                entry.Rows=full?rows.ToArray():entry.Rows!.Where(row=>!changed.Contains(row.DofusDbId)).Concat(rows).ToArray();
                return entry.Rows;
            }
            catch
            {
                lock(_sync){entry.ReloadAll|=full;entry.Pending.UnionWith(ids);}
                throw;
            }
        }
        finally{entry.Gate.Release();}
    }
}
