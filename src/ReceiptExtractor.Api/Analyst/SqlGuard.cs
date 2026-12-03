using System.Diagnostics;
using Microsoft.Data.Sqlite;
using SQLitePCL;

namespace ReceiptExtractor.Api.Analyst;

public sealed record QueryResult(IReadOnlyList<string> Columns, IReadOnlyList<object?[]> Rows, bool Truncated);

/// <summary>Executed = the query ran (Result set); otherwise BlockedReason says why, in words fit for the model.</summary>
public sealed record GuardVerdict(bool Executed, string? BlockedReason, QueryResult? Result)
{
    public static GuardVerdict Blocked(string reason) => new(false, reason, null);
}

/// <summary>
/// Runs model-written SQL only if SQLite itself shows it is one read-only SELECT over the analyst views.
/// Layers (each holds alone): read-only file + query_only (AnalystConnection); a SELECT/WITH start; an authorizer
/// that allows only reads of the views and allowlisted functions; one statement (prepare leaves no tail);
/// sqlite3_stmt_readonly; a forced LIMIT; a timeout. Messages are fixed text or SQLite's own, which quotes only SQL,
/// never row data.
/// </summary>
public static class SqlGuard
{
    public const int MaxQueryLength = 4000;

    public static readonly IReadOnlySet<string> AllowedFunctions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "sum", "count", "avg", "min", "max", "total", "round", "abs", "coalesce", "ifnull", "nullif", "lower", "upper",
        "trim", "length", "substr", "replace", "instr", "strftime", "date", "julianday", "iif", "printf", "group_concat",
        "like", "glob", // SQLite reports the LIKE and GLOB operators as function calls
    };

    private const string EmptyOrTooLong = "The query is empty or too long.";
    private const string OnlySelect = "Only SELECT queries are allowed.";
    private const string OnlyReading = "Only reading is allowed.";
    private const string OneStatement = "Only one statement is allowed.";
    private const string TooSlow = "The query took too long.";
    private static readonly string OnlyViews = $"Only these views can be used: {string.Join(", ", AnalystConnection.ViewNames)}.";

    public static GuardVerdict Run(AnalystConnection connection, string sql, AnalystOptions options, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(sql) || sql.Length > MaxQueryLength || SkipCommentsAndSpace(sql, 0) == sql.Length)
            return GuardVerdict.Blocked(EmptyOrTooLong);

        var start = SkipCommentsAndSpace(sql, 0);
        if (!StartsWithWord(sql, start, "SELECT") && !StartsWithWord(sql, start, "WITH"))
            return GuardVerdict.Blocked(OnlySelect);

        var handle = connection.Connection.Handle!;
        string? denied = null;
        var views = new HashSet<string>(AnalystConnection.ViewNames, StringComparer.OrdinalIgnoreCase);

        int Authorize(object userData, int action, string param0, string param1, string dbName, string innermostView)
        {
            switch (action)
            {
                case raw.SQLITE_SELECT:
                case raw.SQLITE_RECURSIVE:
                    return raw.SQLITE_OK;
                case raw.SQLITE_READ:
                    // The views are temp tables (AnalystConnection materializes them), so no base-table read is ever
                    // needed. dbName is null for a CTE or subquery the query defines itself (e.g. a recursive CTE),
                    // but also for a column-less read of a real table (count(*) FROM Receipts): so a null dbName
                    // passes only if the name isn't a real table.
                    if (views.Contains(param0) && (dbName is null || dbName == "temp"))
                        return raw.SQLITE_OK;
                    if (dbName is null && !connection.TableNames.Contains(param0))
                        return raw.SQLITE_OK;
                    denied ??= OnlyViews;
                    return raw.SQLITE_DENY;
                case raw.SQLITE_FUNCTION:
                    if (AllowedFunctions.Contains(param1))
                        return raw.SQLITE_OK;
                    denied ??= $"Function {param1} is not allowed.";
                    return raw.SQLITE_DENY;
                default:
                    denied ??= OnlyReading;
                    return raw.SQLITE_DENY;
            }
        }

        var watch = Stopwatch.StartNew();
        var timeout = TimeSpan.FromSeconds(options.QueryTimeoutSeconds);
        int Progress(object userData) => watch.Elapsed > timeout || ct.IsCancellationRequested ? 1 : 0;

        raw.sqlite3_set_authorizer(handle, (strdelegate_authorizer)Authorize, null);
        raw.sqlite3_progress_handler(handle, 1000, Progress, null);
        try
        {
            // Prepare once to check it: one statement, read-only. The authorizer runs here.
            var rc = raw.sqlite3_prepare_v2(handle, sql, out var statement, out var tail);
            string statementSql;
            try
            {
                if (rc != raw.SQLITE_OK)
                    return GuardVerdict.Blocked(denied ?? $"The query has an error: {raw.sqlite3_errmsg(handle).utf8_to_string()}");
                if (statement.IsInvalid)
                    return GuardVerdict.Blocked(EmptyOrTooLong);
                if (tail is not null && SkipCommentsAndSpace(tail, 0, skipSemicolons: true) < tail.Length)
                    return GuardVerdict.Blocked(OneStatement);
                if (raw.sqlite3_stmt_readonly(statement) == 0)
                    return GuardVerdict.Blocked(OnlyReading);
                statementSql = sql[..(sql.Length - (tail?.Length ?? 0))].TrimEnd().TrimEnd(';');
            }
            finally
            {
                statement?.Dispose();
            }

            return Execute(connection.Connection, statementSql, options.MaxRows, () => denied);
        }
        catch (SqliteException e) when (e.SqliteErrorCode == raw.SQLITE_INTERRUPT)
        {
            return GuardVerdict.Blocked(TooSlow);
        }
        finally
        {
            raw.sqlite3_set_authorizer(handle, (strdelegate_authorizer)null!, null);
            raw.sqlite3_progress_handler(handle, 0, null, null);
        }
    }

    private static GuardVerdict Execute(SqliteConnection connection, string statementSql, int maxRows, Func<string?> denied)
    {
        using var command = connection.CreateCommand();
        // Newlines: a trailing "--" comment in the model's SQL must not swallow the closing parenthesis.
        command.CommandText = $"SELECT * FROM (\n{statementSql}\n) LIMIT {maxRows + 1}";
        try
        {
            using var reader = command.ExecuteReader();
            var columns = Enumerable.Range(0, reader.FieldCount).Select(reader.GetName).ToList();
            var rows = new List<object?[]>();
            var truncated = false;
            while (reader.Read())
            {
                if (rows.Count == maxRows)
                {
                    truncated = true;
                    break;
                }
                var row = new object?[reader.FieldCount];
                for (var i = 0; i < row.Length; i++)
                    row[i] = reader.IsDBNull(i) ? null : reader.GetValue(i);
                rows.Add(row);
            }
            return new GuardVerdict(true, null, new QueryResult(columns, rows, truncated));
        }
        catch (SqliteException e) when (e.SqliteErrorCode != raw.SQLITE_INTERRUPT)
        {
            return GuardVerdict.Blocked(denied() ?? $"The query has an error: {e.Message}");
        }
    }

    /// <summary>Index of the first character that isn't whitespace or part of a comment (or a ';' if asked).</summary>
    private static int SkipCommentsAndSpace(string text, int i, bool skipSemicolons = false)
    {
        while (i < text.Length)
        {
            if (char.IsWhiteSpace(text[i]) || (skipSemicolons && text[i] == ';'))
                i++;
            else if (string.CompareOrdinal(text, i, "--", 0, 2) == 0)
            {
                var end = text.IndexOf('\n', i);
                i = end < 0 ? text.Length : end + 1;
            }
            else if (string.CompareOrdinal(text, i, "/*", 0, 2) == 0)
            {
                var end = text.IndexOf("*/", i + 2, StringComparison.Ordinal);
                i = end < 0 ? text.Length : end + 2;
            }
            else
                break;
        }
        return i;
    }

    private static bool StartsWithWord(string text, int i, string word) =>
        string.Compare(text, i, word, 0, word.Length, StringComparison.OrdinalIgnoreCase) == 0
        && (i + word.Length == text.Length || !char.IsLetterOrDigit(text[i + word.Length]) && text[i + word.Length] != '_');
}
