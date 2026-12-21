using System.Globalization;
using BestCrush.Domain.Models;
using Microsoft.Data.Sqlite;

namespace BestCrush.Services;

/// <summary>
/// Stores global sale PERIODS separately from asking prices and personal trades.
/// Re-reading a period replaces its summary instead of adding its units again.
/// No network opcode is assumed to carry these statistics until characterized.
/// </summary>
public sealed partial class GlobalSalesRepository
{
    private readonly string _path;

    public GlobalSalesRepository(string path)
    {
        _path = Path.GetFullPath(path);
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        SQLitePCL.Batteries_V2.Init();
        using var db = Open();
        using var command = db.CreateCommand();
        command.CommandText = """
            PRAGMA journal_mode=WAL;
            CREATE TABLE IF NOT EXISTS resource_purchases(
                server TEXT NOT NULL COLLATE NOCASE,item_id INTEGER NOT NULL,bought_at INTEGER NOT NULL,
                quantity INTEGER NOT NULL,price INTEGER NOT NULL,
                PRIMARY KEY(server,bought_at,item_id,quantity,price));
            CREATE INDEX IF NOT EXISTS ix_resource_purchase_time ON resource_purchases(bought_at);
            DELETE FROM resource_purchases WHERE bought_at < $purchaseCutoff;
            CREATE TABLE IF NOT EXISTS soul_market_prices(
                server TEXT NOT NULL,item_id INTEGER NOT NULL,boss_id INTEGER NOT NULL,
                lot_quantity INTEGER NOT NULL,lot_price INTEGER NOT NULL CHECK(lot_price>0),group_id INTEGER NOT NULL,
                observed_at TEXT NOT NULL,PRIMARY KEY(server,item_id,lot_quantity));
            CREATE TABLE IF NOT EXISTS soul_capture_quotes(
                server TEXT NOT NULL,boss_id INTEGER NOT NULL,
                price INTEGER NOT NULL CHECK(price>0),observed_at TEXT NOT NULL,
                PRIMARY KEY(server,boss_id));
            CREATE TABLE IF NOT EXISTS global_sales_histories(
                server TEXT NOT NULL, object_type INTEGER NOT NULL, item_id INTEGER NOT NULL,
                variant TEXT NOT NULL, observed_at TEXT NOT NULL, history_json TEXT NOT NULL,
                PRIMARY KEY(server,object_type,item_id,variant));
            CREATE TABLE IF NOT EXISTS market_history_availability(
                server TEXT NOT NULL PRIMARY KEY,observed_at TEXT NOT NULL,available_ids TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS production_market_listings(
                server TEXT NOT NULL, listing_uid TEXT NOT NULL, scope TEXT NOT NULL, item_id INTEGER NOT NULL,
                instance_uid TEXT NOT NULL, level INTEGER NOT NULL, variant TEXT NOT NULL, fertile INTEGER,
                observed_at TEXT NOT NULL, price INTEGER NOT NULL DEFAULT 0, PRIMARY KEY(server,listing_uid));
            CREATE TABLE IF NOT EXISTS production_market_sales(
                server TEXT NOT NULL, scope TEXT NOT NULL, sale_uid TEXT NOT NULL, listing_uid TEXT NOT NULL,
                sold_at TEXT NOT NULL, PRIMARY KEY(server,scope,sale_uid), UNIQUE(server,scope,listing_uid));
            CREATE TABLE IF NOT EXISTS production_market_returns(
                server TEXT NOT NULL, scope TEXT NOT NULL, return_uid TEXT NOT NULL, listing_uid TEXT NOT NULL,
                returned_at TEXT NOT NULL, PRIMARY KEY(server,scope,return_uid), UNIQUE(server,scope,listing_uid));
            CREATE TABLE IF NOT EXISTS global_sales_periods(
                server TEXT NOT NULL, object_type INTEGER NOT NULL, item_id INTEGER NOT NULL,
                variant TEXT NOT NULL, period_start TEXT NOT NULL, period_end TEXT NOT NULL,
                units_sold INTEGER NOT NULL CHECK(units_sold >= 0), observed_at TEXT NOT NULL,
                PRIMARY KEY(server,object_type,item_id,variant,period_start,period_end));
            CREATE TABLE IF NOT EXISTS personal_market_listings(
                server TEXT NOT NULL, listing_uid TEXT NOT NULL, item_id INTEGER NOT NULL,
                quantity INTEGER NOT NULL CHECK(quantity > 0), observed_at TEXT NOT NULL,
                PRIMARY KEY(server,listing_uid));
            CREATE INDEX IF NOT EXISTS personal_market_listings_time
                ON personal_market_listings(server,observed_at);
            CREATE TABLE IF NOT EXISTS breeding_market_price_observations(
                server TEXT NOT NULL,item_id INTEGER NOT NULL,level INTEGER NOT NULL,price INTEGER NOT NULL,
                fertile INTEGER NOT NULL,observed_at TEXT NOT NULL,PRIMARY KEY(server,item_id,level,fertile,observed_at,price));
            CREATE TABLE IF NOT EXISTS breeding_market_levels(
                server TEXT NOT NULL, item_id INTEGER NOT NULL,
                level INTEGER NOT NULL CHECK(level BETWEEN 1 AND 200), price INTEGER NOT NULL CHECK(price > 0),
                fertile INTEGER NOT NULL CHECK(fertile IN (0,1)),
                observed_at TEXT NOT NULL, PRIMARY KEY(server,item_id,level,fertile));
            CREATE TABLE IF NOT EXISTS breeding_market_summary(
                server TEXT NOT NULL,item_id INTEGER NOT NULL,level INTEGER NOT NULL,
                fertile INTEGER NOT NULL,quartile INTEGER NOT NULL CHECK(quartile>0),
                offer_count INTEGER NOT NULL CHECK(offer_count>0),
                PRIMARY KEY(server,item_id,level,fertile));
            CREATE TABLE IF NOT EXISTS pet_market_snapshots(
                server TEXT NOT NULL,item_id INTEGER NOT NULL,observed_at TEXT NOT NULL,snapshot_json TEXT NOT NULL,
                PRIMARY KEY(server,item_id));
            """;
        command.Parameters.AddWithValue("$purchaseCutoff",DateTime.UtcNow.AddDays(-30).Ticks);
        command.ExecuteNonQuery();
        command.Parameters.Clear();
        using (var schema = db.CreateCommand())
        {
            schema.CommandText = "PRAGMA table_info(production_market_listings)";
            bool hasPrice = false;
            using (var reader = schema.ExecuteReader()) while (reader.Read()) hasPrice |= reader.GetString(1) == "price";
            if (!hasPrice) { schema.CommandText = "ALTER TABLE production_market_listings ADD COLUMN price INTEGER NOT NULL DEFAULT 0"; schema.ExecuteNonQuery(); }
        }
        command.CommandText = "INSERT OR IGNORE INTO breeding_market_price_observations(server,item_id,level,price,fertile,observed_at) SELECT server,item_id,level,price,fertile,observed_at FROM breeding_market_levels;";
        command.ExecuteNonQuery();
        MigrateSoulPrices(db);
    }

    private SqliteConnection Open()
    {
        var db = new SqliteConnection(new SqliteConnectionStringBuilder
            { DataSource = _path, Pooling = false }.ToString());
        db.Open();
        return db;
    }

    public bool Save(GlobalSalesObservation observation)
    {
        ArgumentNullException.ThrowIfNull(observation);
        using var db = Open();
        using var command = db.CreateCommand();
        command.CommandText = """
            INSERT INTO global_sales_periods VALUES($s,$t,$id,$v,$start,$end,$units,$at)
            ON CONFLICT(server,object_type,item_id,variant,period_start,period_end)
            DO UPDATE SET units_sold=$units,observed_at=$at
            WHERE excluded.observed_at > global_sales_periods.observed_at;
            """;
        BindMarket(command, observation.Market);
        command.Parameters.AddWithValue("$start", Format(observation.PeriodStartUtc));
        command.Parameters.AddWithValue("$end", Format(observation.PeriodEndUtc));
        command.Parameters.AddWithValue("$units", observation.UnitsSold);
        command.Parameters.AddWithValue("$at", Format(observation.ObservedAtUtc));
        return command.ExecuteNonQuery() > 0;
    }

    public GlobalSalesObservation? ReadLatest(SalesMarketKey market, DateTimeOffset asOfUtc)
    {
        ArgumentNullException.ThrowIfNull(market);
        using var db = Open();
        using var command = db.CreateCommand();
        // Select ONE period. Overlapping rolling windows are never added.
        // Future observations cannot hide an earlier usable snapshot.
        command.CommandText = """
            SELECT period_start,period_end,units_sold,observed_at FROM global_sales_periods
            WHERE server=$s AND object_type=$t AND item_id=$id AND variant=$v
                AND observed_at<=$at AND period_end<=$at
            ORDER BY period_end DESC,observed_at DESC,period_start ASC LIMIT 1;
            """;
        BindMarket(command, market);
        command.Parameters.AddWithValue("$at", Format(asOfUtc));
        using var reader = command.ExecuteReader();
        return reader.Read() ? new(market, Parse(reader.GetString(0)), Parse(reader.GetString(1)),
            reader.GetInt64(2), Parse(reader.GetString(3))) : null;
    }

    private static void BindMarket(SqliteCommand command, SalesMarketKey market)
    {
        command.Parameters.AddWithValue("$s", market.ServerName);
        command.Parameters.AddWithValue("$t", (int)market.ObjectType);
        command.Parameters.AddWithValue("$id", market.ItemId);
        command.Parameters.AddWithValue("$v", market.Variant);
    }
    private static string Format(DateTimeOffset time) => time.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);
    private static DateTimeOffset Parse(string time) => DateTimeOffset.Parse(time, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
}
