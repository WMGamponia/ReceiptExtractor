using System.Reflection;
using Microsoft.Data.Sqlite;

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

            Execute(connection, ReadResource("analyst/views.sql"));
            Materialize(connection);

            var unconfirmed = Count(connection,
                "SELECT count(*) FROM main.Receipts WHERE Status IN ('Queued', 'Processing', 'Extracted', 'NeedsReview')");
            var undated = Count(connection, "SELECT count(*) FROM main.Receipts WHERE Status = 'Confirmed' AND Date IS NULL");

            Execute(connection, "PRAGMA query_only = ON");
            return new AnalystConnection(connection) { UnconfirmedCount = unconfirmed, UndatedCount = undated };
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }

    public void Dispose() => Connection.Dispose();

    internal static string ReadResource(string logicalName)
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(logicalName)
            ?? throw new InvalidOperationException($"Embedded resource {logicalName} is missing.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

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
