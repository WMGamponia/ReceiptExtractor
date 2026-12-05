using Microsoft.Data.Sqlite;
using ReceiptExtractor.Api.Analyst;
using ReceiptExtractor.Api.Data;

namespace ReceiptExtractor.Tests;

public sealed class AnalystConnectionTests : IDisposable
{
    private readonly AnalystTestDb _db = new();

    public void Dispose() => _db.Dispose();

    private static List<object?[]> Query(AnalystConnection analyst, string sql)
    {
        using var command = analyst.Connection.CreateCommand();
        command.CommandText = sql;
        using var reader = command.ExecuteReader();
        var rows = new List<object?[]>();
        while (reader.Read())
        {
            var row = new object?[reader.FieldCount];
            for (var i = 0; i < row.Length; i++)
                row[i] = reader.IsDBNull(i) ? null : reader.GetValue(i);
            rows.Add(row);
        }
        return rows;
    }

    [Fact]
    public void Only_confirmed_dated_receipts_are_in_v_receipts()
    {
        _db.Add(
            AnalystTestDb.Receipt("Jollibee", new DateOnly(2026, 11, 2), 250m),
            AnalystTestDb.Receipt("Jollibee", null, 99m),
            AnalystTestDb.Receipt("Jollibee", new DateOnly(2026, 11, 3), 300m, ReceiptStatus.NeedsReview));

        using var analyst = AnalystConnection.Open(_db.Path);

        Assert.Single(Query(analyst, "SELECT * FROM v_receipts"));
        Assert.Equal(1, analyst.UnconfirmedCount);
        Assert.Equal(1, analyst.UndatedCount);
    }

    [Fact]
    public void Money_is_numeric()
    {
        _db.Add(AnalystTestDb.Receipt("Jollibee", new DateOnly(2026, 11, 2), 1234.50m));

        using var analyst = AnalystConnection.Open(_db.Path);
        var row = Query(analyst, "SELECT typeof(total_php), total_php FROM v_receipts").Single();

        Assert.Equal("real", row[0]);
        Assert.Equal(1234.5, row[1]);
    }

    [Fact]
    public void Merchant_spellings_group_together()
    {
        _db.Add(
            AnalystTestDb.Receipt("JOLLIBEE FOODS CORP", new DateOnly(2026, 11, 2), 100m),
            AnalystTestDb.Receipt("Jollibee", new DateOnly(2026, 11, 3), 200m));

        using var analyst = AnalystConnection.Open(_db.Path);

        Assert.Equal(["Jollibee"], Query(analyst, "SELECT DISTINCT merchant FROM v_receipts").Select(r => r[0]));
        var merchant = Query(analyst, "SELECT merchant, receipt_count, total_php FROM v_merchants").Single();
        Assert.Equal(["Jollibee", 2L, 300.0], merchant);
    }

    [Fact]
    public void Unknown_or_unnamed_merchants_show_as_printed()
    {
        _db.Add(
            AnalystTestDb.Receipt("Corp", new DateOnly(2026, 11, 2), 100m),
            AnalystTestDb.Receipt(null, new DateOnly(2026, 11, 3), 200m));

        using var analyst = AnalystConnection.Open(_db.Path);

        var merchants = Query(analyst, "SELECT merchant FROM v_receipts ORDER BY total_php").Select(r => r[0]);
        Assert.Equal(["Corp", null], merchants);
    }

    [Fact]
    public void Database_file_is_not_writable()
    {
        _db.Add(AnalystTestDb.Receipt("Jollibee", new DateOnly(2026, 11, 2), 100m));
        var before = File.GetLastWriteTimeUtc(_db.Path);

        using (var analyst = AnalystConnection.Open(_db.Path))
            Assert.Throws<SqliteException>(() => Query(analyst, "DELETE FROM main.Receipts"));

        Assert.Equal(1, _db.RawCount());
        Assert.Equal(before, File.GetLastWriteTimeUtc(_db.Path));
    }

    [Fact]
    public void New_receipts_show_up_on_the_next_open()
    {
        _db.Add(AnalystTestDb.Receipt("Jollibee", new DateOnly(2026, 11, 2), 100m));
        using (var first = AnalystConnection.Open(_db.Path))
            Assert.Single(Query(first, "SELECT * FROM v_receipts"));

        _db.Add(AnalystTestDb.Receipt("Grab", new DateOnly(2026, 11, 3), 180m));

        using var second = AnalystConnection.Open(_db.Path);
        Assert.Equal(2, Query(second, "SELECT * FROM v_receipts").Count);
        Assert.Equal(2, Query(second, "SELECT * FROM v_merchants").Count);
    }

    [Fact]
    public void Opens_a_wal_database_while_the_app_has_it_open()
    {
        _db.Add(AnalystTestDb.Receipt("Jollibee", new DateOnly(2026, 11, 2), 100m));
        using var app = new SqliteConnection(_db.ConnectionString);
        app.Open();
        using (var wal = app.CreateCommand())
        {
            wal.CommandText = "PRAGMA journal_mode=WAL";
            Assert.Equal("wal", wal.ExecuteScalar());
        }
        _db.Add(AnalystTestDb.Receipt("Grab", new DateOnly(2026, 11, 3), 50m)); // lands in the -wal file
        Assert.Equal(2, _db.RawCount());

        using var analyst = AnalystConnection.Open(_db.Path);

        Assert.Equal(2, Query(analyst, "SELECT * FROM v_receipts").Count);
    }
}
