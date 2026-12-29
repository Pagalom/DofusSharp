using BestCrush.Domain.Models;
using BestCrush.Domain.Services;

namespace BestCrush.Services;

public sealed record MarketDataChangedEventArgs(
    MarketObjectType ObjectType,
    long DofusDbId,
    string ServerName,
    int Quantity
);

public sealed class MarketDataChangeNotifier(MarketPriceReadCache? cache=null)
{
    private readonly object _sync = new();
    private long _revision;
    private readonly Dictionary<string, Dictionary<(MarketObjectType Type, long Id), (long Revision, MarketDataChangedEventArgs Change)>> _latest = new(StringComparer.OrdinalIgnoreCase);
    public long Revision { get { lock (_sync) return _revision; } }
    public (long Revision, IReadOnlyList<MarketDataChangedEventArgs> Changes) ChangesSince(string serverName, long revision)
    {
        lock (_sync)
            return (_revision, _latest.TryGetValue(serverName, out var latest)
                ? latest.Values.Where(x => x.Revision > revision).Select(x => x.Change).ToArray() : []);
    }

    // Only the capture writer raises this event, never an import or a manual change.
    internal event Action<Sharing.Observation>? Scanned;
    internal void ScannedLots(BestCrush.Domain.BestCrushDbContext db)
    {
        if(Scanned==null)return;
        foreach(var row in db.MarketPriceObservations.Local) ScannedPrice(row);
    }
    internal void ScannedPrice(MarketPriceObservation row)
    {
        if(row.Source==MarketPriceSource.InGameAutomatic && !row.IsCleared)
            Scanned?.Invoke(new(row.Id,row.ServerName,row.ObjectType,row.DofusDbId,row.ObservedAtUtc,row.Quantity,row.Price,null,0));
    }
    internal void ScannedCoefficient(CoefficientObservation row)
    {
        if(row.Source==CoefficientSource.InGameAutomatic && !row.IsCleared)
            Scanned?.Invoke(new(row.Id,row.ServerName,MarketObjectType.Equipment,row.DofusDbId,row.ObservedAtUtc,0,0,row.CoefficientPercent,row.CaptureOrder));
    }

    public event EventHandler<MarketDataChangedEventArgs>?
        Changed;

    public void Notify(
        MarketObjectType objectType,
        long dofusDbId,
        string serverName,
        int quantity = 0)
    {
        cache?.Invalidate(serverName,objectType,dofusDbId);
        var change = new MarketDataChangedEventArgs(objectType, dofusDbId, serverName, quantity);
        lock (_sync)
        {
            if (!_latest.TryGetValue(serverName, out var latest)) _latest[serverName] = latest = [];
            latest[(objectType, dofusDbId)] = (++_revision, change);
        }
        Changed?.Invoke(this, change);
    }
}
