using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace ReceiptExtractor.Api.Analyst;

/// <summary>
/// Everything code does around the answer model: format values (money as ₱1,234.50), pass rows as data, check that
/// every number in the answer came from the rows, the question or the SQL, and build a plain answer when it didn't.
/// </summary>
public static partial class AnswerChecks
{
    public const int MaxRowsShown = 50;
    public const int MaxTemplateRows = 10;
    public const string NothingFound = "I didn't find any receipts matching that.";

    private const decimal Tolerance = 0.005m;
    private static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;
    private static readonly string[] NotMoney = ["percent", "pct", "ratio", "share", "count"];
    private static readonly JsonWriterOptions Relaxed = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    [GeneratedRegex(@"\d[\d,]*(?:\.\d+)?")]
    private static partial Regex NumberPattern();

    /// <summary>
    /// A REAL is money (₱1,234.50) unless its column name says percent, pct, ratio, share or count; an integer is
    /// 1,234; NULL is "none"; text as is.
    /// </summary>
    public static string Format(string column, object? value)
    {
        switch (value)
        {
            case null:
                return "none";
            case double or float or decimal:
                var number = Round(Convert.ToDouble(value, Invariant));
                var text = Math.Abs(number).ToString("N2", Invariant);
                var money = !NotMoney.Any(w => column.Contains(w, StringComparison.OrdinalIgnoreCase));
                return (number < 0 ? "-" : "") + (money ? "₱" : "") + text;
            case long or int or short or byte:
                return Convert.ToInt64(value, Invariant).ToString("N0", Invariant);
            case byte[]:
                return "(binary)";
            default:
                return Convert.ToString(value, Invariant) ?? "";
        }
    }

    /// <summary>
    /// {"columns":[...],"row_count":N,"rows":[{column: formatted}]} with the first <paramref name="max"/> rows. When
    /// SqlGuard cut the result off, row_count is "more than N": N isn't the real count.
    /// </summary>
    public static string RowsJson(IReadOnlyList<string> columns, IReadOnlyList<object?[]> rows, bool truncated = false,
        int max = MaxRowsShown)
    {
        using var stream = new MemoryStream();
        using (var json = new Utf8JsonWriter(stream, Relaxed))
        {
            json.WriteStartObject();
            json.WriteStartArray("columns");
            foreach (var column in columns) json.WriteStringValue(column);
            json.WriteEndArray();
            if (truncated) json.WriteString("row_count", $"more than {rows.Count}");
            else json.WriteNumber("row_count", rows.Count);
            json.WriteStartArray("rows");
            foreach (var row in rows.Take(max))
            {
                json.WriteStartObject();
                for (var i = 0; i < columns.Count; i++) json.WriteString(columns[i], Format(columns[i], row[i]));
                json.WriteEndObject();
            }
            json.WriteEndArray();
            json.WriteEndObject();
        }
        return Encoding.UTF8.GetString(stream.ToArray());
    }

    /// <summary>Numbers the answer may use: the rows shown (as stored and as formatted, and digits inside text such as
    /// dates), the row count (null when the result was cut off, so it isn't the real count), and the numbers in the
    /// question and the executed SQL. Signs are ignored.</summary>
    public static IReadOnlySet<decimal> AllowedNumbers(string question, string sql, IReadOnlyList<object?[]> rowsShown,
        int? rowCount)
    {
        var allowed = new HashSet<decimal>();
        if (rowCount is { } count) allowed.Add(count);
        allowed.UnionWith(Numbers(question));
        allowed.UnionWith(Numbers(sql));
        foreach (var value in rowsShown.SelectMany(r => r))
        {
            switch (value)
            {
                case double or float or decimal:
                    var number = Math.Abs(Convert.ToDouble(value, Invariant));
                    if (number < (double)decimal.MaxValue)
                    {
                        allowed.Add((decimal)number);
                        allowed.Add((decimal)Round(number));
                    }
                    break;
                case long or int or short or byte:
                    allowed.Add(Math.Abs(Convert.ToInt64(value, Invariant)));
                    break;
                case string text:
                    allowed.UnionWith(Numbers(text));
                    break;
            }
        }
        return allowed;
    }

    /// <summary>Every number written in the text, thousands commas removed ("₱1,234.50" → 1234.50).</summary>
    public static IReadOnlyList<decimal> Numbers(string text)
    {
        var numbers = new List<decimal>();
        foreach (Match match in NumberPattern().Matches(text))
        {
            var digits = match.Value.TrimEnd(',', '.').Replace(",", "");
            if (decimal.TryParse(digits, NumberStyles.AllowDecimalPoint, Invariant, out var number))
                numbers.Add(number);
        }
        return numbers;
    }

    /// <summary>True when every number in the answer is one of the allowed numbers (within 0.005).</summary>
    public static bool NumbersCheck(string answer, IReadOnlySet<decimal> allowed) =>
        Numbers(answer).All(n => allowed.Contains(n) || allowed.Any(a => Math.Abs(a - n) <= Tolerance));

    /// <summary>A plain answer built from the rows, for when the model's answer can't be used.</summary>
    public static string Template(IReadOnlyList<string> columns, IReadOnlyList<object?[]> rows, bool truncated = false)
    {
        if (rows.Count == 0) return NothingFound;
        if (rows.Count == 1 && columns.Count == 1) return $"The answer is {Format(columns[0], rows[0][0])}.";

        var text = new StringBuilder("Here's what I found:");
        foreach (var row in rows.Take(MaxTemplateRows))
            text.Append("\n- ").Append(string.Join(", ", columns.Select((c, i) => $"{c}: {Format(c, row[i])}")));
        if (truncated) text.Append("\n(and more)");
        else if (rows.Count > MaxTemplateRows) text.Append($"\n(and {rows.Count - MaxTemplateRows} more)");
        return text.ToString();
    }

    /// <summary>The lines about receipts the answer doesn't count, or "" when there are none.</summary>
    public static string ReviewLines(int unconfirmed, int undated)
    {
        var lines = new List<string>();
        if (unconfirmed == 1) lines.Add("1 receipt is still waiting for review and isn't counted.");
        else if (unconfirmed > 1) lines.Add($"{unconfirmed} receipts are still waiting for review and aren't counted.");
        if (undated == 1) lines.Add("1 confirmed receipt has no date and isn't counted.");
        else if (undated > 1) lines.Add($"{undated} confirmed receipts have no date and aren't counted.");
        return string.Join("\n", lines);
    }

    private static double Round(double value) => Math.Round(value, 2, MidpointRounding.AwayFromZero);
}
