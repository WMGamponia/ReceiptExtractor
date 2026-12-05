using System.Text.RegularExpressions;

namespace ReceiptExtractor.Api.Analyst;

/// <summary>One receipt behind an answer. <see cref="Value"/> is its value of the list's measure (raw, unformatted).</summary>
public sealed record AnswerReceiptItem(string Id, string? Date, string? Merchant, string? Category, object? Value);

/// <summary>
/// The confirmed receipts an answer was computed from, found by code (never the model) and shown only when they
/// reconcile with the answer's numbers. <see cref="Measure"/> is the v_receipts column the answer is about (its sum
/// is <see cref="Sum"/>); <see cref="Order"/> is newest, largest or smallest. Count and Sum cover every receipt; Items
/// at most <see cref="MaxItems"/>. See docs/superpowers/specs/2026-12-05-answer-receipts-design.md.
/// </summary>
public sealed partial record AnswerReceipts(int Count, string Measure, object? Sum, string Order,
    IReadOnlyList<AnswerReceiptItem> Items)
{
    public const int MaxItems = 200;

    public static readonly IReadOnlyList<string> MoneyColumns =
        ["total_php", "vat_php", "vatable_sales_php", "vat_exempt_php", "discount_php", "service_charge_php"];

    private const double Tolerance = 0.011;

    // One SELECT over v_receipts with optional alias, WHERE, GROUP BY, ORDER BY and LIMIT. Nothing taken from this
    // match is trusted: the derived queries go through SqlGuard and their numbers must reconcile with the answer.
    [GeneratedRegex(
        @"^SELECT\s+(?<sel>.+?)\s+FROM\s+v_receipts(?:\s+(?:AS\s+)?(?!(?:WHERE|GROUP|ORDER|LIMIT)\b)(?<alias>[A-Za-z_]\w*))?" +
        @"(?:\s+WHERE\s+(?<where>.+?))?(?:\s+GROUP\s+BY\s+(?<group>.+?))?(?:\s+ORDER\s+BY\s+(?<order>.+?))?" +
        @"(?:\s+LIMIT\s+(?<limit>\d+))?$",
        RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex Shape();

    // Shapes whose numbers can't be tied to one stat: subqueries, joins, set operations, CTEs, v_merchants, OFFSET or
    // "LIMIT a, b", and conditional sums (CASE, FILTER, iif) that add up only some of the receipts in scope.
    [GeneratedRegex(@"\(\s*SELECT\b|\bJOIN\b|\bUNION\b|\bINTERSECT\b|\bEXCEPT\b|^\s*WITH\b|v_merchants|\bOFFSET\b|" +
        @"\bLIMIT\s+\d+\s*,|\bCASE\b|\bFILTER\s*\(|\biif\s*\(", RegexOptions.IgnoreCase)]
    private static partial Regex Unsupported();

    // "ORDER BY total_php DESC" (optionally qualified): a one-row answer is that column's max (DESC) or min.
    [GeneratedRegex(@"^(?:[A-Za-z_]\w*\.)?(?<col>\w+)(?:\s+(?<dir>ASC|DESC))?$", RegexOptions.IgnoreCase)]
    private static partial Regex OrderByColumn();

    /// <summary>A column's stats; each is null when the query has no expression that could produce it.</summary>
    private sealed record Stats(double? Sum, double? Avg, double? Min, double? Max);

    /// <summary>
    /// The list behind <paramref name="result"/> (what <paramref name="sql"/> returned), or null when the query's shape
    /// isn't supported, a derived query is blocked or cut off, or the numbers don't reconcile. Never throws.
    /// </summary>
    public static AnswerReceipts? Find(AnalystConnection connection, string sql, QueryResult result,
        AnalystOptions options, CancellationToken ct)
    {
        try
        {
            return FindCore(connection, sql, result, options, ct);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            return null;
        }
    }

    private static AnswerReceipts? FindCore(AnalystConnection connection, string sql, QueryResult result,
        AnalystOptions options, CancellationToken ct)
    {
        if (result.Truncated || result.Rows.Count == 0) return null;
        var text = sql.Trim().TrimEnd(';').Trim();
        if (Unsupported().IsMatch(text)) return null;
        var shape = Shape().Match(text);
        if (!shape.Success) return null;

        var select = shape.Groups["sel"].Value;
        var from = "FROM v_receipts" + (shape.Groups["alias"].Success ? " " + shape.Groups["alias"].Value : "") +
            (shape.Groups["where"].Success ? " WHERE " + shape.Groups["where"].Value : "");
        var named = MoneyColumns.Where(c => Regex.IsMatch(select, $@"\b{c}\b", RegexOptions.IgnoreCase)).ToList();
        var measured = named.Contains("total_php") ? named : [.. named, "total_php"];

        // A one-row answer from "ORDER BY <col> DESC|ASC LIMIT 1" is that column's max or min. Ordered by anything
        // else (the latest receipt, say), no stat explains it.
        string? orderedMax = null, orderedMin = null;
        if (shape.Groups["limit"].Success && shape.Groups["order"].Success && !shape.Groups["group"].Success)
        {
            var by = OrderByColumn().Match(shape.Groups["order"].Value.Trim());
            var col = by.Groups["col"].Value.ToLowerInvariant();
            if (!by.Success || !named.Contains(col)) return null;
            if (by.Groups["dir"].Value.Equals("DESC", StringComparison.OrdinalIgnoreCase)) orderedMax = col;
            else orderedMin = col;
        }

        // count, then sum/avg/min/max of each column (total_php always, for the summary). A newline after the WHERE
        // text, so a trailing "-- comment" in it can't swallow what follows.
        var columns = string.Join(", ", measured.Select(c =>
            $"round(sum({c}), 2), round(avg({c}), 2), min({c}), max({c})"));
        var statsVerdict = SqlGuard.Run(connection, $"SELECT count(*), {columns} {from}\n", options, ct);
        if (!statsVerdict.Executed || statsVerdict.Result!.Truncated || statsVerdict.Result.Rows.Count != 1) return null;
        var row = statsVerdict.Result.Rows[0];
        var count = Number(row[0]) ?? 0;
        if (count == 0) return null;

        // Only the stats the query's own expressions can produce: sum(col) or total(col), avg(col), min(col), max(col),
        // or the ORDER BY col LIMIT 1 above. A bare column value matches nothing.
        bool Uses(string function, string column) => Regex.IsMatch(select,
            $@"\b{function}\s*\(\s*(?:[A-Za-z_]\w*\.)?{column}\s*\)", RegexOptions.IgnoreCase);
        var sums = measured.Select((c, i) => (Column: c, Sum: Number(row[1 + i * 4]))).ToDictionary(x => x.Column, x => x.Sum);
        var stats = named.ToDictionary(c => c, c =>
        {
            var i = measured.IndexOf(c);
            return new Stats(
                Uses("sum", c) || Uses("total", c) ? Number(row[1 + i * 4]) : null,
                Uses("avg", c) ? Number(row[2 + i * 4]) : null,
                Uses("min", c) || orderedMin == c ? Number(row[3 + i * 4]) : null,
                Uses("max", c) || orderedMax == c ? Number(row[4 + i * 4]) : null);
        });

        var reconciled = shape.Groups["group"].Success
            ? ReconcileGroups(result, shape, named, stats, count)
            : ReconcileRow(result, shape, named, stats, count);
        if (reconciled is not var (measure, order)) return null;

        var orderBy = order switch
        {
            "largest" => $"{measure} IS NULL, {measure} DESC, receipt_date DESC, receipt_id",
            "smallest" => $"{measure} IS NULL, {measure} ASC, receipt_date DESC, receipt_id",
            _ => "receipt_date DESC, receipt_id",
        };
        var items = SqlGuard.Run(connection,
            $"SELECT receipt_id, receipt_date, merchant, category, {measure} {from}\nORDER BY {orderBy} LIMIT {MaxItems}",
            options, ct);
        if (!items.Executed || items.Result!.Truncated) return null;

        return new AnswerReceipts((int)count, measure, sums[measure], order,
            items.Result.Rows.Select(r => new AnswerReceiptItem(Convert.ToString(r[0])!, r[1] as string, r[2] as string,
                r[3] as string, r[4])).ToList());
    }

    /// <summary>
    /// One row (no GROUP BY; LIMIT 1 at most): every numeric value equals the count or a stat of a column the query
    /// names. The measure is the first such column matched (total_php when only the count did).
    /// </summary>
    private static (string Measure, string Order)? ReconcileRow(QueryResult result, Match shape, List<string> named,
        Dictionary<string, Stats> stats, double count)
    {
        if (shape.Groups["limit"].Success && shape.Groups["limit"].Value != "1") return null;
        if (result.Rows.Count != 1) return null;
        var values = result.Rows[0].Select(Number).OfType<double>().ToList();
        if (values.Count == 0) return null;

        string? measure = null;
        foreach (var value in values)
        {
            // A stat of a named column first, then the count (a VAT sum of ₱2.00 over 2 receipts is about VAT).
            var column = named.FirstOrDefault(c => stats[c] is var s &&
                (Close(value, s.Sum) || Close(value, s.Avg) || Close(value, s.Min) || Close(value, s.Max)));
            if (column is not null) measure ??= column;
            else if (!Close(value, count)) return null;
        }
        measure ??= "total_php";

        var order = "newest";
        if (count > 1 && stats.TryGetValue(measure, out var m))
        {
            if (values.Any(v => Close(v, m.Max) && !Close(v, m.Sum))) order = "largest";
            else if (values.Any(v => Close(v, m.Min) && !Close(v, m.Sum))) order = "smallest";
        }
        return (measure, order);
    }

    /// <summary>
    /// GROUP BY without LIMIT: each numeric column, summed over the groups, equals the count or the sum of a column
    /// the query names (averages, minimums and maximums don't add up across groups).
    /// </summary>
    private static (string Measure, string Order)? ReconcileGroups(QueryResult result, Match shape, List<string> named,
        Dictionary<string, Stats> stats, double count)
    {
        if (shape.Groups["limit"].Success) return null;
        string? measure = null;
        var numeric = 0;
        for (var i = 0; i < result.Columns.Count; i++)
        {
            var cells = result.Rows.Select(r => r[i]).ToList();
            if (cells.Any(v => v is not null && Number(v) is null)) continue; // a text column (the group key)
            numeric++;
            var total = cells.Select(Number).OfType<double>().Sum();
            if (Close(total, count)) continue;
            var column = named.FirstOrDefault(c => Close(total, stats[c].Sum));
            if (column is null) return null;
            measure ??= column;
        }
        return numeric == 0 ? null : (measure ?? "total_php", "newest");
    }

    private static double? Number(object? value) => value switch
    {
        double d => d,
        float f => f,
        long l => l,
        int i => i,
        decimal m => (double)m,
        _ => null,
    };

    private static bool Close(double value, double? stat) => stat is { } s && Math.Abs(value - s) <= Tolerance;
}
