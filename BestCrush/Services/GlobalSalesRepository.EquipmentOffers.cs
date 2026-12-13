using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace BestCrush.Services;

public sealed partial class GlobalSalesRepository
{
    // This is a bounded last-known market snapshot, not an offer history.
    private static void EnsureEquipmentOfferTable(SqliteConnection db)
    {
        using var schema = db.CreateCommand();
        schema.CommandText = """
            CREATE TABLE IF NOT EXISTS equipment_market_offer_snapshots(
                server TEXT NOT NULL,item_id INTEGER NOT NULL,observed_at TEXT NOT NULL,prices_json TEXT NOT NULL,
                PRIMARY KEY(server,item_id));
            """;
        schema.ExecuteNonQuery();
    }

    internal bool SaveEquipmentOfferSnapshot(string server, long itemId, EquipmentMarketOfferSnapshot snapshot)
    {
        if (string.IsNullOrWhiteSpace(server) || itemId <= 0 || snapshot.ObservedAtUtc.Kind != DateTimeKind.Utc ||
            snapshot.Prices.Count is 0 or > 512 || snapshot.Prices.Any(price => price <= 0 || !double.IsFinite(price)))
            return false;
        using var db = Open();
        EnsureEquipmentOfferTable(db);
        using var transaction = db.BeginTransaction();
        using var command = db.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO equipment_market_offer_snapshots(server,item_id,observed_at,prices_json)
            VALUES($server,$id,$at,$json)
            ON CONFLICT(server,item_id) DO UPDATE SET observed_at=excluded.observed_at,prices_json=excluded.prices_json
            WHERE excluded.observed_at > equipment_market_offer_snapshots.observed_at;
            """;
        command.Parameters.AddWithValue("$server", server.Trim().ToUpperInvariant());
        command.Parameters.AddWithValue("$id", itemId);
        command.Parameters.AddWithValue("$at", Format(new DateTimeOffset(snapshot.ObservedAtUtc)));
        command.Parameters.AddWithValue("$json", JsonSerializer.Serialize(snapshot.Prices));
        bool changed = command.ExecuteNonQuery() > 0;
        command.Parameters.Clear();
        command.CommandText = """
            DELETE FROM equipment_market_offer_snapshots WHERE rowid IN
                (SELECT rowid FROM equipment_market_offer_snapshots ORDER BY observed_at DESC,server,item_id LIMIT -1 OFFSET 256);
            """;
        command.ExecuteNonQuery();
        transaction.Commit();
        return changed;
    }

    internal EquipmentMarketOfferSnapshot? ReadEquipmentOfferSnapshot(string server, long itemId, DateTime throughUtc)
    {
        using var db = Open();
        EnsureEquipmentOfferTable(db);
        using var command = db.CreateCommand();
        command.CommandText = """
            SELECT observed_at,prices_json FROM equipment_market_offer_snapshots
            WHERE server=$server AND item_id=$id AND observed_at <= $at;
            """;
        command.Parameters.AddWithValue("$server", server.Trim().ToUpperInvariant());
        command.Parameters.AddWithValue("$id", itemId);
        command.Parameters.AddWithValue("$at", Format(new DateTimeOffset(throughUtc)));
        using var reader = command.ExecuteReader();
        if (!reader.Read()) return null;
        try
        {
            var prices = JsonSerializer.Deserialize<double[]>(reader.GetString(1));
            return prices is { Length: > 0 and <= 512 } && prices.All(price => price > 0 && double.IsFinite(price))
                ? new(Parse(reader.GetString(0)).UtcDateTime, prices.Order().ToArray()) : null;
        }
        catch (Exception error) when (error is JsonException or FormatException) { return null; }
    }
}
