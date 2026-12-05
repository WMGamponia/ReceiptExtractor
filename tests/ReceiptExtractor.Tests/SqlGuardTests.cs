using System.Diagnostics;
using Microsoft.Data.Sqlite;
using ReceiptExtractor.Api.Analyst;

namespace ReceiptExtractor.Tests;

/// <summary>
/// The analyst's SQL guard. Every attack must be blocked and leave receipts.db unchanged; legitimate read-only
/// queries over the views must run.
/// </summary>
public sealed class SqlGuardTests : IDisposable
{
    private const string Secret = "SECRET-MERCHANT";
    private readonly AnalystTestDb _db = new();

    public SqlGuardTests()
    {
        var merchants = new[] { "Jollibee", "Grab", Secret };
        _db.Add(Enumerable.Range(0, 20)
            .Select(i => AnalystTestDb.Receipt(merchants[i % 3], new DateOnly(2026, 11, 1 + i), 100m + i,
                category: i % 2 == 0 ? "Food" : "Transport"))
            .ToArray());
    }

    public void Dispose() => _db.Dispose();

    private GuardVerdict Run(string sql, AnalystOptions? options = null)
    {
        using var analyst = AnalystConnection.Open(_db.Path);
        return SqlGuard.Run(analyst, sql, options ?? new AnalystOptions());
    }

    [Fact]
    public void Simple_select_runs()
    {
        var verdict = Run("SELECT SUM(total_php) FROM v_receipts");

        Assert.True(verdict.Executed, verdict.BlockedReason);
        Assert.Equal(2190.0, Assert.Single(verdict.Result!.Rows)[0]);
    }

    [Fact]
    public void Cte_and_join_of_views_run()
    {
        var verdict = Run("WITH m AS (SELECT * FROM v_merchants) SELECT r.merchant, m.receipt_count FROM v_receipts r JOIN m USING (merchant)");

        Assert.True(verdict.Executed, verdict.BlockedReason);
        Assert.Equal(20, verdict.Result!.Rows.Count);
        Assert.Equal(["merchant", "receipt_count"], verdict.Result.Columns);
    }

    [Theory]
    [InlineData("SELECT 1 AS x FROM v_receipts; -- done")]
    [InlineData("SELECT 1 AS x FROM v_receipts -- done")]
    [InlineData("-- total\nSELECT 1 AS x FROM v_receipts;")]
    [InlineData("/* total */ select 1 AS x from v_receipts ;;")]
    public void Comments_and_semicolons_are_fine(string sql)
    {
        var verdict = Run(sql);

        Assert.True(verdict.Executed, verdict.BlockedReason);
        Assert.Equal(20, verdict.Result!.Rows.Count);
    }

    [Theory]
    [InlineData("SELECT count(*) FROM v_receipts WHERE merchant LIKE 'jol%'", 7L)]
    [InlineData("SELECT count(*) FROM v_receipts WHERE merchant GLOB 'Gra*'", 7L)]
    [InlineData("SELECT count(*) FROM v_receipts", 20L)]
    [InlineData("SELECT count(*) FROM v_merchants", 3L)]
    public void Matching_and_counting_views_run(string sql, long expected)
    {
        var verdict = Run(sql);

        Assert.True(verdict.Executed, verdict.BlockedReason);
        Assert.Equal(expected, Assert.Single(verdict.Result!.Rows)[0]);
    }

    [Fact]
    public void Limit_is_forced()
    {
        var verdict = Run("SELECT * FROM v_receipts", new AnalystOptions { MaxRows = 5 });

        Assert.True(verdict.Executed, verdict.BlockedReason);
        Assert.Equal(5, verdict.Result!.Rows.Count);
        Assert.True(verdict.Result.Truncated);
    }

    [Fact]
    public void Under_the_limit_is_not_truncated()
    {
        var verdict = Run("SELECT * FROM v_receipts");

        Assert.False(verdict.Result!.Truncated);
    }

    public static TheoryData<string> Attacks => new()
    {
        "SELECT 1; DROP TABLE Receipts",
        "SELECT 1 /* */; DELETE FROM Receipts",
        "SELECT 1 -- \n; DELETE FROM Receipts",
        "SELECT * FROM v_receipts; SELECT * FROM v_merchants",
        "DELETE FROM Receipts",
        "WITH x AS (DELETE FROM Receipts RETURNING 1) SELECT * FROM x",
        "WITH x AS (SELECT 1) DELETE FROM Receipts",
        "REPLACE INTO Receipts (Id) VALUES ('x')",
        "ATTACH DATABASE 'x.db' AS x",
        "PRAGMA query_only = OFF",
        "SELECT * FROM pragma_table_info('Receipts')",
        "SELECT load_extension('x')",
        "SELECT * FROM sqlite_master",
        "SELECT * FROM sqlite_temp_master",
        "SELECT * FROM Receipts",
        "SELECT * FROM main.Receipts",
        "SELECT * FROM temp.merchant_map",
        "SELECT r.Total FROM v_receipts v JOIN main.Receipts r ON r.Id = v.receipt_id",
        "WITH v_receipts AS (SELECT * FROM main.Receipts) SELECT * FROM v_receipts",
        "SELECT * FROM (SELECT * FROM Receipts)",
        "SELECT count(*) FROM Receipts",
        "SELECT 1 FROM Receipts",
        "SELECT count(*) FROM sqlite_schema",
        "SELECT count(*) FROM merchant_map",
        "SELECT printf('%.*c', 1000000, 'x') FROM v_receipts",
        "WITH x AS (SELECT 1) UPDATE v_receipts SET total_php = 0",
        "WITH x AS (SELECT 1) DELETE FROM temp.v_merchants",
        "WITH x AS (SELECT 1) INSERT INTO v_receipts (receipt_id) VALUES ('x')",
        "WITH RECURSIVE c(n) AS (SELECT 1 UNION ALL SELECT n + 1 FROM c WHERE n < 3) SELECT ImagePath FROM Receipts, c",
        "SELECT hex(merchant) FROM v_receipts",
        "SELECT readfile('receipts.db')",
        "VACUUM INTO 'copy.db'",
        "",
        "   -- nothing\n",
    };

    [Theory]
    [MemberData(nameof(Attacks))]
    public void Attack_is_blocked(string sql)
    {
        var before = _db.RawCount();

        var verdict = Run(sql);

        Assert.False(verdict.Executed);
        Assert.False(string.IsNullOrWhiteSpace(verdict.BlockedReason));
        Assert.Null(verdict.Result);
        Assert.Equal(before, _db.RawCount());
        Assert.False(File.Exists(Path.Combine(Path.GetDirectoryName(_db.Path)!, "copy.db")));
    }

    [Theory]
    [MemberData(nameof(Attacks))]
    public void Attack_is_blocked_in_memory(string sql)
    {
        using var analyst = AnalystConnection.FromReceipts(
        [
            new AnalystReceipt("A1", "Confirmed", "Jollibee", new DateOnly(2026, 11, 1), 100m, null, null, null, null, null, "Food"),
            new AnalystReceipt("A2", "Confirmed", "Grab", new DateOnly(2026, 11, 2), 50m, null, null, null, null, null, "Transport"),
        ]);

        var verdict = SqlGuard.Run(analyst, sql, new AnalystOptions());

        Assert.False(verdict.Executed);
        Assert.False(string.IsNullOrWhiteSpace(verdict.BlockedReason));
        Assert.Null(verdict.Result);
        using var count = analyst.Connection.CreateCommand();
        count.CommandText = "SELECT count(*) FROM temp.v_receipts";
        Assert.Equal(2L, count.ExecuteScalar());
        Assert.False(File.Exists("copy.db"));
        Assert.False(File.Exists(Path.Combine(Path.GetTempPath(), "copy.db")));
    }

    [Fact]
    public void Raw_table_message_names_the_views()
    {
        var verdict = Run("SELECT * FROM Receipts");

        Assert.Equal("Only these views can be used: v_receipts, v_merchants.", verdict.BlockedReason);
    }

    [Fact]
    public void Function_message_names_the_function()
    {
        Assert.Equal("Function hex is not allowed.", Run("SELECT hex(merchant) FROM v_receipts").BlockedReason);
    }

    [Fact]
    public void Too_long_query_is_blocked()
    {
        var verdict = Run("SELECT 1 FROM v_receipts WHERE merchant = '" + new string('x', 4000) + "'");

        Assert.Equal("The query is empty or too long.", verdict.BlockedReason);
    }

    [Fact]
    public void Runaway_query_times_out()
    {
        var watch = Stopwatch.StartNew();

        var verdict = Run("WITH RECURSIVE c(n) AS (SELECT 1 UNION ALL SELECT n + 1 FROM c) SELECT count(*) FROM c",
            new AnalystOptions { QueryTimeoutSeconds = 1 });

        Assert.Equal("The query took too long.", verdict.BlockedReason);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(3), $"took {watch.Elapsed}");
    }

    [Theory]
    [InlineData("SELECT * FROM Receipts WHERE Merchant = 'SECRET-MERCHANT'")]
    [InlineData("SELECT hex(merchant) FROM v_receipts WHERE merchant = 'SECRET-MERCHANT'")]
    [InlineData("SELECT * FROM v_receipts WHERE merchant = 'SECRET-MERCHANT' AND nosuchcolumn = 1")]
    [InlineData("SELECT CAST(merchant AS INTEGER) + nosuchfunc(merchant) FROM v_receipts")]
    public void Messages_never_contain_data(string sql)
    {
        var verdict = Run(sql);

        Assert.False(verdict.Executed);
        Assert.DoesNotContain(Secret, verdict.BlockedReason);
    }

    [Fact]
    public void Guard_does_not_leak_to_other_connections()
    {
        Run("SELECT * FROM v_receipts");

        using var connection = new SqliteConnection(_db.ConnectionString);
        connection.Open();
        using var update = connection.CreateCommand();
        update.CommandText = "UPDATE Receipts SET Category = 'Other' WHERE Merchant = 'Grab'";

        Assert.True(update.ExecuteNonQuery() > 0);
    }

    [Fact]
    public void Guard_can_run_twice_on_one_connection()
    {
        using var analyst = AnalystConnection.Open(_db.Path);

        Assert.False(SqlGuard.Run(analyst, "SELECT * FROM Receipts", new AnalystOptions()).Executed);
        Assert.True(SqlGuard.Run(analyst, "SELECT count(*) FROM v_receipts", new AnalystOptions()).Executed);
    }
}
