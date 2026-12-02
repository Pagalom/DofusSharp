using BestCrush.Domain.Models;
using Microsoft.EntityFrameworkCore;

namespace BestCrush.Domain.Services;

public sealed partial class HistoryService
{
    public async Task<IReadOnlyDictionary<long,DateTime>> GetLatestMarketDatesAsync(string server,MarketObjectType type,CancellationToken token=default,IReadOnlyCollection<long>? itemIds=null) =>
        await context.MarketPriceObservations.AsNoTracking().Where(q=>q.ServerName==server && q.ObjectType==type && (itemIds==null || itemIds.Contains(q.DofusDbId)))
            .GroupBy(q=>q.DofusDbId).Select(g=>new{Id=g.Key,At=g.Max(q=>q.ObservedAtUtc)}).ToDictionaryAsync(q=>q.Id,q=>q.At,token);

    public async Task<IReadOnlyDictionary<(MarketObjectType Type,long Id),DateTime>> GetLatestMarketDatesAsync(string server,CancellationToken token=default,IReadOnlyCollection<long>? itemIds=null)
    {
        var dates=await context.MarketPriceObservations.AsNoTracking().Where(q=>q.ServerName==server && (itemIds==null || itemIds.Contains(q.DofusDbId)))
            .GroupBy(q=>new{q.ObjectType,q.DofusDbId}).Select(g=>new{Type=g.Key.ObjectType,Id=g.Key.DofusDbId,At=g.Max(q=>q.ObservedAtUtc)}).ToArrayAsync(token);
        return dates.ToDictionary(q=>(q.Type,q.Id),q=>q.At);
    }
    public async Task<IReadOnlyDictionary<long,DateTime>> GetLatestCoefficientDatesAsync(string server,CancellationToken token=default) =>
        await context.CoefficientObservations.AsNoTracking().Where(q=>q.ServerName==server && q.Source!=CoefficientSource.Unknown)
            .GroupBy(q=>q.DofusDbId).Select(g=>new{Id=g.Key,At=g.Max(q=>q.ObservedAtUtc)}).ToDictionaryAsync(q=>q.Id,q=>q.At,token);
}
