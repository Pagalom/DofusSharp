using BestCrush.Domain;
using BestCrush.Domain.Models;
using Microsoft.EntityFrameworkCore;

namespace BestCrush.Services.Sharing;

internal record Observation(Guid Id, string Server, MarketObjectType Type, long Item, DateTime At,
    int Quantity, long Price, double? Percent, int Order)
{
    internal bool Valid(int days) => Id!=Guid.Empty && Server is {Length: >0 and <=64} &&
        Server.Trim()==Server && !Server.Any(char.IsControl) && Enum.IsDefined(Type) && Item is >0 and <=int.MaxValue &&
        At>= (days==0 ? DateTime.UnixEpoch : DateTime.UtcNow.AddDays(-days)) && At<=DateTime.UtcNow.AddSeconds(5) &&
        (Percent is null ? Quantity is 1 or 10 or 100 or 1000 && Price is >0 and <= 1000000000000 && Order==0 :
         Type==MarketObjectType.Equipment && Percent is >0 and <=100000 && Quantity==0 && Price==0 && Order>=0);
}

internal sealed class ObservationStore(IDbContextFactory<BestCrushDbContext> factory,MarketDataChangeNotifier changes)
{
    private readonly SemaphoreSlim writer=new(1);
    // Keep provenance separate. Neither an imported file nor a peer becomes an original scanner.
    private static Task Prepare(BestCrushDbContext db,CancellationToken ct) =>
        db.Database.ExecuteSqlRawAsync("CREATE TABLE IF NOT EXISTS SharedObservations (Id TEXT PRIMARY KEY NOT NULL)",ct);

    internal async IAsyncEnumerable<Observation[]> Read(DateTime since,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct=default)
    {
        await using var db=await factory.CreateDbContextAsync(ct);
        await Prepare(db,ct);
        var imported=db.Database.SqlQueryRaw<Guid>("SELECT Id AS Value FROM SharedObservations");
        var prices=db.MarketPriceObservations.AsNoTracking()
            .Where(x=>x.ObservedAtUtc>=since && x.Source==MarketPriceSource.InGameAutomatic && !x.IsCleared && !imported.Contains(x.Id))
            .Select(x=>new Observation(x.Id,x.ServerName,x.ObjectType,x.DofusDbId,x.ObservedAtUtc,x.Quantity,x.Price,null,0));
        var coeffs=db.CoefficientObservations.AsNoTracking()
            .Where(x=>x.ObservedAtUtc>=since && x.Source==CoefficientSource.InGameAutomatic && !x.IsCleared && !imported.Contains(x.Id))
            .Select(x=>new Observation(x.Id,x.ServerName,MarketObjectType.Equipment,x.DofusDbId,x.ObservedAtUtc,0,0,x.CoefficientPercent,x.CaptureOrder));
        List<Observation> rows=new(512);
        foreach(var query in new[]{coeffs,prices})
            await foreach(var row in query.AsAsyncEnumerable().WithCancellation(ct))
            {
                if(!row.Valid(0)) continue;
                rows.Add(row with {At=DateTime.SpecifyKind(row.At,DateTimeKind.Utc)});
                if(rows.Count==512) { yield return rows.ToArray(); rows.Clear(); }
            }
        if(rows.Count>0) yield return rows.ToArray();
    }
    internal async Task<int> Import(Observation[] data,CancellationToken ct=default)
    {
        if(data.Any(x=>x==null || !x.Valid(0))) throw new InvalidDataException();
        await writer.WaitAsync(ct);
        List<Observation> added=[];
        try
        {
            await using var db=await factory.CreateDbContextAsync(ct);
            await Prepare(db,ct);
            await using var tx=await db.Database.BeginTransactionAsync(ct);
            foreach(var batch in data.DistinctBy(x=>x.Id).Chunk(512))
            {
                var ids=batch.Select(x=>x.Id).ToArray();
                var known=await db.MarketPriceObservations.Where(x=>ids.Contains(x.Id)).Select(x=>x.Id)
                    .Union(db.CoefficientObservations.Where(x=>ids.Contains(x.Id)).Select(x=>x.Id)).ToHashSetAsync(ct);
                foreach(var x in batch.Where(x=>!known.Contains(x.Id)))
                {
                    var date=DateTime.SpecifyKind(x.At,DateTimeKind.Utc);
                    if(x.Percent is double percent)
                    {
                        var row=new CoefficientObservation { ServerName=x.Server,DofusDbId=x.Item,ObservedAtUtc=date,
                            CoefficientPercent=percent,Source=CoefficientSource.InGameAutomatic,CaptureOrder=x.Order };
                        db.Entry(row).Property(p=>p.Id).CurrentValue=x.Id;
                        db.CoefficientObservations.Add(row);
                    }
                    else
                    {
                        var row=new MarketPriceObservation { ServerName=x.Server,DofusDbId=x.Item,ObservedAtUtc=date,
                            Source=MarketPriceSource.InGameAutomatic,Quantity=x.Quantity,Price=x.Price,ObjectType=x.Type };
                        db.Entry(row).Property(p=>p.Id).CurrentValue=x.Id;
                        db.MarketPriceObservations.Add(row);
                    }
                    added.Add(x);
                    await db.Database.ExecuteSqlInterpolatedAsync($"INSERT OR IGNORE INTO SharedObservations (Id) VALUES ({x.Id})",ct);
                }
                await db.SaveChangesAsync(ct);
                db.ChangeTracker.Clear();
            }
            await tx.CommitAsync(ct);
        }
        finally { writer.Release(); }
        foreach(var group in added.GroupBy(x=>(x.Type,x.Server)))
        {
            if(group.Count()>32) changes.Notify(group.Key.Type,0,group.Key.Server);
            else foreach(var x in group) changes.Notify(x.Type,x.Item,x.Server,x.Quantity);
        }
        return added.Count;
    }
}
