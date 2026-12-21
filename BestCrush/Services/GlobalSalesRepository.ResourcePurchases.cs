using BestCrush.Domain;
using BestCrush.Domain.Models;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace BestCrush.Services;

internal sealed partial class NetworkObservationWriter
{
    internal async Task SaveResourcePurchaseAsync(ConfirmedLot purchase, NetworkCaptureLease lease, CancellationToken token)
    {
        if (!settings.ResourceCaptureEnabled || !currentServerState.IsCaptureLeaseActive(lease)) return;
        try
        {
            using var scope = serviceScopeFactory.CreateScope();
            if (scope.ServiceProvider.GetService<GlobalSalesRepository>() is not {} repository) return;
            var db = scope.ServiceProvider.GetRequiredService<BestCrushDbContext>();
            if (await ResolveMarketObjectTypeAsync(purchase.ItemId, db, token) != MarketObjectType.Resource ||
                !currentServerState.IsCaptureLeaseActive(lease)) return;
            repository.SaveResourcePurchase(lease.ServerName, purchase);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Unable to save a confirmed resource purchase.");
        }
    }
}

public sealed partial class GlobalSalesRepository
{
    internal event Action<string>? ResourcePurchased;

    internal void SaveResourcePurchase(string server, ConfirmedLot lot)
    {
        if (string.IsNullOrWhiteSpace(server) || lot.ItemId <= 0 || lot.Price <= 0 ||
            lot.Quantity is not (1 or 10 or 100 or 1000)) return;
        using var db = Open();
        using var command = db.CreateCommand();
        command.CommandText = """
            INSERT OR IGNORE INTO resource_purchases(server,item_id,bought_at,quantity,price)
            VALUES($server,$item,$at,$quantity,$price);
            """;
        command.Parameters.AddWithValue("$server",server.Trim());
        command.Parameters.AddWithValue("$item",lot.ItemId);
        command.Parameters.AddWithValue("$at",lot.AtUtc.Ticks);
        command.Parameters.AddWithValue("$quantity",lot.Quantity);
        command.Parameters.AddWithValue("$price",lot.Price);
        if (command.ExecuteNonQuery() == 1) ResourcePurchased?.Invoke(server);
    }

    internal Dictionary<long, FoodHabit> FoodHabits(string server, DateTime now)
    {
        using var db = Open();
        using var command = db.CreateCommand();
        command.CommandText = """
            SELECT item_id, COUNT(*), SUM(quantity), SUM(1.0 * price) / SUM(quantity),
                   COUNT(DISTINCT bought_at / 864000000000)
            FROM resource_purchases
            WHERE server=$server AND bought_at BETWEEN $start AND $end GROUP BY item_id;
            """;
        command.Parameters.AddWithValue("$server",server.Trim());
        command.Parameters.AddWithValue("$start",now.AddDays(-30).Ticks);
        command.Parameters.AddWithValue("$end",now.Ticks);
        using var reader = command.ExecuteReader();
        var result = new Dictionary<long,FoodHabit>();
        while (reader.Read()) result.Add(reader.GetInt64(0),
            new(reader.GetInt32(1),reader.GetInt64(2),reader.GetDouble(3),reader.GetInt32(4)));
        return result;
    }
}
