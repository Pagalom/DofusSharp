using BestCrush.Domain;
using BestCrush.Domain.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace BestCrush.Services;

internal enum FoodList { All, Usual, Opportunities }
internal readonly record struct FoodHabit(int Purchases, long Units, double UnitPrice, int Days);
internal readonly record struct FoodQuote(long Id, int Lot, long Price, DateTime At);

internal sealed record FoodReview(string Server, Dictionary<long,FoodHabit> Habits,
    Dictionary<long,FoodQuote[]> History)
{
    internal const int Maximum = 20;
    private const int Discovery = 3;

    // Score each day once so that repeatedly scanning the same lot does not bias the trend.
    private double Value(PetFoodMarketRow row, FoodHabit habit, DateTime now)
    {
        if (row.Quantity100 is not > 0) return 0;
        var count = row.Quantity100.Value;
        var limit = row.Limit;
        double? reference = limit is > 0 ? (double)limit.Value/count :
            habit.UnitPrice > 0 ? habit.UnitPrice : null;
        if (reference is null) return 0;
        var quotes = History.GetValueOrDefault(row.Food.Id) ?? [];
        var daily = quotes.Where(q=>q.At>=now.AddDays(-30) && q.At<=now)
            .GroupBy(q=>q.At.Date)
            .Select(day=>day.Min(q=>q.Price * Math.Ceiling((double)count/q.Lot) / (reference.Value*count)))
            .Order().ToArray();
        if (daily.Length == 0) return 0;
        var under = daily.Count(r=>r<=1) / (double)daily.Length;
        var median = (daily[(daily.Length-1)/2] + daily[daily.Length/2])/2;
        return (.6*under + .4*Math.Clamp(1.5-median,0,1))*Math.Min(1, .6 + .1*daily.Length);
    }

    internal IReadOnlyList<PetFoodMarketRow> Rank(IEnumerable<PetFoodMarketRow> rows, FoodList list,
        IReadOnlySet<long> hidden, DateTime now)
    {
        List<(PetFoodMarketRow Row,double Score)> candidates = [];
        foreach (var row in rows)
        {
            long id = row.Food.Id;
            if (row.Definition.MarketType != MarketObjectType.Resource || row.Quantity100 is not > 0 ||
                hidden.Contains(id) || string.IsNullOrWhiteSpace(row.Food.Name) ||
                row.Server != null && !string.Equals(row.Server,Server,StringComparison.OrdinalIgnoreCase)) continue;
            var habit = Habits.GetValueOrDefault(id);
            if ((habit.Purchases >= 2) != (list == FoodList.Usual)) continue;
            var latest = row.LastRecordedAt;
            foreach (var lot in row.Lots)
                if (latest is null || lot.ObservedAtUtc > latest) latest = lot.ObservedAtUtc;
            if (latest is {} at && now-at < DataFreshnessEvaluator.PriceFreshFor) continue;
            double score = Value(row,habit,now);
            if (list==FoodList.Usual)
                score += .65*Math.Log(1+habit.Days) + .35*Math.Log(1+habit.Purchases) + .12*Math.Log(1+habit.Units);
            candidates.Add((row,score));
        }

        var ordered = candidates.OrderByDescending(c=>c.Score).ThenBy(c=>c.Row.Cost100?.TotalCost ?? long.MaxValue)
            .ThenBy(c=>c.Row.Food.Id).DistinctBy(c=>c.Row.Food.Name,StringComparer.OrdinalIgnoreCase).ToArray();
        if (list==FoodList.Usual) return ordered.Take(Maximum).Select(c=>c.Row).ToArray();

        // Three rotating slots, including foods without quotes. Stable for one UTC day.
        var best = ordered.Where(c=>c.Score>0 || c.Row.Cost100 is not null).Take(Maximum-Discovery).ToArray();
        var chosen = best.Select(c=>c.Row.Food.Id).ToHashSet();
        var rest = ordered.Where(c=>!chosen.Contains(c.Row.Food.Id)).ToArray();
        if (rest.Length==0) return best.Select(c=>c.Row).ToArray();
        int offset = DateOnly.FromDateTime(now).DayNumber * Discovery % rest.Length;
        return best.Concat(rest.Skip(offset)).Concat(rest.Take(offset)).Take(Maximum)
            .Select(c=>c.Row).ToArray();
    }
}

public sealed partial class PetFoodMarketService
{
    internal event Action<string>? HabitsChanged;
    private void OnPurchased(string server) => HabitsChanged?.Invoke(server);

    // Price history is queried only when opening a shortlist, never in the network worker.
    internal Task<FoodReview> ReviewAsync(string server,CancellationToken token) => Task.Run(async () =>
    {
        var now = DateTime.UtcNow;
        var since = now.AddDays(-30);
        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<BestCrushDbContext>();
        var quotes = db.MarketPriceObservations.AsNoTracking().Where(q=>
            q.ServerName==server && q.ObjectType==MarketObjectType.Resource &&
            q.ObservedAtUtc>=since && q.ObservedAtUtc<=now && q.Price>0 && !q.IsCleared &&
            (q.Quantity==1 || q.Quantity==10 || q.Quantity==100 || q.Quantity==1000))
            .Select(q => new FoodQuote(q.DofusDbId, q.Quantity, q.Price, q.ObservedAtUtc))
            .AsAsyncEnumerable();
        // Keep only the best quote per lot and day while reading a busy server.
        Dictionary<(long Id, DateTime Day, int Lot), FoodQuote> minima = [];
        await foreach (var quote in quotes.WithCancellation(token))
        {
            var key = (quote.Id, quote.At.Date, quote.Lot);
            if (!minima.TryGetValue(key, out var current) || quote.Price < current.Price)
                minima[key] = quote;
        }
        var history = minima.Values.GroupBy(q => q.Id).ToDictionary(g => g.Key, g => g.ToArray());
        return new FoodReview(server,_sales?.FoodHabits(server,now) ?? [],history);
    },token);

    internal Task<Dictionary<long,FoodHabit>> HabitsAsync(string server,CancellationToken token) =>
        Task.Run(()=>_sales?.FoodHabits(server,DateTime.UtcNow) ?? new Dictionary<long,FoodHabit>(),token);
}
