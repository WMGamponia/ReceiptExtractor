using System.Globalization;
using Microsoft.Data.Sqlite;
using SQLitePCL;

namespace ReceiptExtractor.Api.Analyst;

/// <summary>
/// One question's connection to receipts.db: read-only file, unpooled, with the analyst views (views.sql) in the
/// temp schema and <c>query_only</c> on. Open one per question and dispose it, so new receipts are always seen and
/// nothing set on it (SqlGuard's authorizer) reaches another connection.
/// </summary>
public sealed class AnalystConnection : IDisposable
{
    /// <summary>The views the model may query.</summary>
    public static IReadOnlyList<string> ViewNames { get; } = ["v_receipts", "v_merchants"];

    public SqliteConnection Connection { get; }

    /// <summary>Receipts not yet confirmed (queued, being read, or waiting for review): not in the views.</summary>
    public int UnconfirmedCount { get; private init; }

    /// <summary>Confirmed receipts without a date: not in the views.</summary>
    public int UndatedCount { get; private init; }

    /// <summary>
    /// Every real table name in main and temp, plus SQLite's own schema tables. SqlGuard needs them because SQLite
    /// reports a column-less read (<c>count(*) FROM t</c>) without a database name, like a CTE.
    /// </summary>
    public IReadOnlySet<string> TableNames { get; private init; } = new HashSet<string>();

    /// <summary>Longest string or blob a query may build (SQLITE_LIMIT_LENGTH), so a query can't exhaust memory.</summary>
    public const int MaxValueLength = 100_000;

    private AnalystConnection(SqliteConnection connection) => Connection = connection;

    public static AnalystConnection Open(string databasePath)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = databasePath,
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false,
        }.ToString());
        try
        {
            connection.Open();
            return Prepare(connection);
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }

    /// <summary>
    /// The same connection built from receipts posted with the question instead of read from receipts.db: a private
    /// in-memory database (no shared cache, no file) with a <c>main.Receipts</c> table holding the columns the views
    /// read, then exactly the preparation <see cref="Open"/> does. Nothing outlives the connection.
    /// </summary>
    public static AnalystConnection FromReceipts(IReadOnlyList<AnalystReceipt> receipts)
    {
        var connection = new SqliteConnection("Data Source=:memory:");
        try
        {
            connection.Open();
            Execute(connection, """
                CREATE TABLE main.Receipts (
                  Id TEXT NOT NULL PRIMARY KEY, Status TEXT NOT NULL, Merchant TEXT, Date TEXT, Total TEXT,
                  VatAmount TEXT, VatableSales TEXT, VatExemptSales TEXT, Discount TEXT, ServiceCharge TEXT,
                  Category TEXT)
                """);
            using (var transaction = connection.BeginTransaction())
            {
                using var insert = connection.CreateCommand();
                insert.CommandText = """
                    INSERT INTO main.Receipts (Id, Status, Merchant, Date, Total, VatAmount, VatableSales,
                      VatExemptSales, Discount, ServiceCharge, Category)
                    VALUES ($id, $status, $merchant, $date, $total, $vat, $vatable, $exempt, $discount, $service,
                      $category)
                    """;
                foreach (var name in new[] { "$id", "$status", "$merchant", "$date", "$total", "$vat", "$vatable",
                             "$exempt", "$discount", "$service", "$category" })
                    insert.Parameters.Add(name, SqliteType.Text);
                foreach (var r in receipts)
                {
                    insert.Parameters["$id"].Value = r.Id;
                    insert.Parameters["$status"].Value = r.Status;
                    insert.Parameters["$merchant"].Value = (object?)r.Merchant ?? DBNull.Value;
                    insert.Parameters["$date"].Value = r.Date is { } d
                        ? d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) : DBNull.Value;
                    insert.Parameters["$total"].Value = Money(r.Total);
                    insert.Parameters["$vat"].Value = Money(r.VatAmount);
                    insert.Parameters["$vatable"].Value = Money(r.VatableSales);
                    insert.Parameters["$exempt"].Value = Money(r.VatExemptSales);
                    insert.Parameters["$discount"].Value = Money(r.Discount);
                    insert.Parameters["$service"].Value = Money(r.ServiceCharge);
                    insert.Parameters["$category"].Value = (object?)r.Category ?? DBNull.Value;
                    insert.ExecuteNonQuery();
                }
                transaction.Commit();
            }
            // The temp schema (the materialized views) and sorter spills would otherwise go to files in %TEMP%.
            // SqlGuard blocks PRAGMA, so a query can't undo this.
            Execute(connection, "PRAGMA temp_store = MEMORY");
            return Prepare(connection);
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }

    // Money as EF Core writes it to SQLite: an invariant-culture decimal string.
    private static object Money(decimal? value) =>
        value is { } m ? m.ToString(CultureInfo.InvariantCulture) : DBNull.Value;

    /// <summary>Everything after the connection is open: merchant map, views, counts, table names, lockdown.</summary>
    private static AnalystConnection Prepare(SqliteConnection connection)
    {
        var names = new List<string?>();
        using (var read = connection.CreateCommand())
        {
            read.CommandText = "SELECT Merchant FROM main.Receipts WHERE Merchant IS NOT NULL";
            using var reader = read.ExecuteReader();
            while (reader.Read())
                names.Add(reader.GetString(0));
        }

        Execute(connection, "CREATE TEMP TABLE merchant_map (raw TEXT PRIMARY KEY, merchant TEXT NOT NULL)");
        using (var transaction = connection.BeginTransaction())
        {
            using var insert = connection.CreateCommand();
            insert.CommandText = "INSERT INTO temp.merchant_map (raw, merchant) VALUES ($raw, $merchant)";
            var raw = insert.Parameters.Add("$raw", SqliteType.Text);
            var merchant = insert.Parameters.Add("$merchant", SqliteType.Text);
            foreach (var (name, display) in MerchantNames.Canonicalize(names))
            {
                raw.Value = name;
                merchant.Value = display;
                insert.ExecuteNonQuery();
            }
            transaction.Commit();
        }

        Execute(connection, AnalystResources.ViewsSql);
        Materialize(connection);

        var unconfirmed = Count(connection,
            "SELECT count(*) FROM main.Receipts WHERE Status IN ('Queued', 'Processing', 'Extracted', 'NeedsReview')");
        var undated = Count(connection, "SELECT count(*) FROM main.Receipts WHERE Status = 'Confirmed' AND Date IS NULL");

        var tables = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "sqlite_schema", "sqlite_master", "sqlite_temp_schema", "sqlite_temp_master", "sqlite_sequence",
        };
        using (var read = connection.CreateCommand())
        {
            read.CommandText = "SELECT name FROM main.sqlite_schema WHERE type = 'table' UNION SELECT name FROM temp.sqlite_schema WHERE type = 'table'";
            using var reader = read.ExecuteReader();
            while (reader.Read())
                tables.Add(reader.GetString(0));
        }

        Execute(connection, "PRAGMA query_only = ON");
        raw.sqlite3_limit(connection.Handle, raw.SQLITE_LIMIT_LENGTH, MaxValueLength);
        return new AnalystConnection(connection)
        {
            UnconfirmedCount = unconfirmed, UndatedCount = undated, TableNames = tables,
        };
    }

    public void Dispose() => Connection.Dispose();

    /// <summary>
    /// Replaces each view with a temp table holding its rows. The model's SQL then never needs to read a base table,
    /// so SqlGuard can deny every base-table read outright. (With live views it would have to allow base-table reads
    /// "inside a view", and SQLite reports a CTE named like a view the same way, so a query could fake one.)
    /// </summary>
    private static void Materialize(SqliteConnection connection)
    {
        foreach (var view in ViewNames)
            Execute(connection, $"CREATE TEMP TABLE \"{view}_rows\" AS SELECT * FROM temp.\"{view}\"");
        foreach (var view in ViewNames)
            Execute(connection, $"DROP VIEW temp.\"{view}\"");
        foreach (var view in ViewNames)
            Execute(connection, $"ALTER TABLE temp.\"{view}_rows\" RENAME TO \"{view}\"");
    }

    private static void Execute(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    private static int Count(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return Convert.ToInt32(command.ExecuteScalar());
    }
}
