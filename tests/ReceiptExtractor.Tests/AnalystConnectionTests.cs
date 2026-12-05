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

    private static AnalystReceipt Posted(ReceiptRecord r) => new(r.Id.ToString().ToUpperInvariant(), r.Status.ToString(),
        r.Merchant, r.Date, r.Total, r.VatAmount, r.VatableSales, r.VatExemptSales, r.Discount, r.ServiceCharge, r.Category);

    [Fact]
    public void FromReceipts_matches_Open()
    {
        var receipts = new[]
        {
            AnalystTestDb.Receipt("Jollibee", new DateOnly(2026, 11, 2), 250.50m),
            AnalystTestDb.Receipt("JOLLIBEE FOODS CORP", new DateOnly(2026, 11, 3), 99m),
            AnalystTestDb.Receipt("Grab", null, 75m),
            AnalystTestDb.Receipt("Grab", new DateOnly(2026, 11, 4), 80m, ReceiptStatus.NeedsReview),
            AnalystTestDb.Receipt("Mercury Drug", new DateOnly(2026, 11, 5), 10m, ReceiptStatus.Failed, "Health"),
            AnalystTestDb.Receipt(null, new DateOnly(2026, 11, 6), 12.25m, category: null),
        };
        receipts[0].VatAmount = 26.84m;
        receipts[0].VatableSales = 223.66m;
        receipts[1].Discount = 5.5m;
        receipts[1].ServiceCharge = 9m;
        receipts[5].VatExemptSales = 12.25m;
        _db.Add(receipts);

        using var fromFile = AnalystConnection.Open(_db.Path);
        using var inMemory = AnalystConnection.FromReceipts(receipts.Select(Posted).ToList());

        foreach (var sql in new[] { "SELECT * FROM v_receipts ORDER BY receipt_id", "SELECT * FROM v_merchants ORDER BY merchant" })
        {
            var expected = Query(fromFile, sql);
            var actual = Query(inMemory, sql);
            Assert.NotEmpty(expected);
            Assert.Equal(expected.Count, actual.Count);
            for (var i = 0; i < expected.Count; i++)
                Assert.Equal(expected[i], actual[i]);
        }
        Assert.Equal(fromFile.UnconfirmedCount, inMemory.UnconfirmedCount);
        Assert.Equal(fromFile.UndatedCount, inMemory.UndatedCount);
        Assert.Equal(1, inMemory.UnconfirmedCount);
        Assert.Equal(1, inMemory.UndatedCount);
    }

    [Fact]
    public void FromReceipts_is_query_only()
    {
        using var analyst = AnalystConnection.FromReceipts(
            [new AnalystReceipt("A1", "Confirmed", "Grab", new DateOnly(2026, 11, 2), 10m, null, null, null, null, null, "Food")]);

        Assert.Throws<SqliteException>(() => Query(analyst, "INSERT INTO temp.v_receipts (receipt_id) VALUES ('x')"));
    }

    [Fact]
    public void FromReceipts_has_every_column_the_views_read()
    {
        using var analyst = AnalystConnection.FromReceipts([]);
        var columns = Query(analyst, "SELECT name FROM pragma_table_info('Receipts', 'main')")
            .Select(r => (string)r[0]!).ToHashSet();

        var read = System.Text.RegularExpressions.Regex.Matches(AnalystResources.ViewsSql, @"(?<![\w.])r\.(\w+)")
            .Select(m => m.Groups[1].Value).Distinct().ToList();

        Assert.NotEmpty(read);
        Assert.All(read, column => Assert.Contains(column, columns));
    }

    [Fact]
    public void FromReceipts_keeps_temp_data_in_memory()
    {
        using var analyst = AnalystConnection.FromReceipts([]);

        Assert.Equal(2L, Query(analyst, "PRAGMA temp_store").Single()[0]); // 2 = MEMORY
    }

    [Fact]
    public void Merchant_names_are_data()
    {
        const string name = "'); DROP TABLE Receipts; --";
        using var analyst = AnalystConnection.FromReceipts(
            [new AnalystReceipt("A1", "Confirmed", name, new DateOnly(2026, 11, 2), 10m, null, null, null, null, null, "Food")]);

        Assert.Equal(name, Assert.Single(Query(analyst, "SELECT merchant_as_printed FROM v_receipts"))[0]);
    }
}
