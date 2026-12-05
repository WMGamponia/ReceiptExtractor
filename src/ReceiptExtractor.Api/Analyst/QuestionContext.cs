using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace ReceiptExtractor.Api.Analyst;

/// <summary>
/// Asia/Manila as a fixed UTC+08:00: the Philippines has had no daylight saving since 1978, and the Linux Docker
/// image may have no time-zone data.
/// </summary>
public static class Manila
{
    public static readonly TimeSpan Offset = TimeSpan.FromHours(8);

    public static DateOnly Today(TimeProvider time) => DateOnly.FromDateTime(time.GetUtcNow().ToOffset(Offset).DateTime);
}

public sealed record DateRange(DateOnly From, DateOnly To);

/// <summary>
/// What code tells the model before it writes SQL: today, ready-made date ranges (so the model never does date math)
/// and the merchants the question seems to name.
/// </summary>
public sealed record QuestionContext(DateOnly Today, IReadOnlyDictionary<string, DateRange> Ranges,
    IReadOnlyList<string> MerchantHints)
{
    private static readonly string[] Months =
    [
        "January (Enero)", "February (Pebrero)", "March (Marso)", "April (Abril)", "May (Mayo)", "June (Hunyo)",
        "July (Hulyo)", "August (Agosto)", "September (Setyembre)", "October (Oktubre)", "November (Nobyembre)",
        "December (Disyembre)",
    ];

    private static readonly JsonWriterOptions Relaxed = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public static QuestionContext Build(DateOnly today, string question, IReadOnlyList<string> merchants) =>
        new(today, RangesFor(today), MerchantMatcher.Hints(question, merchants));

    /// <summary>Weeks run Monday-Sunday; quarters are calendar quarters; a bare month name is its latest occurrence
    /// that has started (on 18 Nov 2026, "December" is Dec 2025).</summary>
    private static Dictionary<string, DateRange> RangesFor(DateOnly today)
    {
        var monday = today.AddDays(-(((int)today.DayOfWeek + 6) % 7));
        var month = new DateOnly(today.Year, today.Month, 1);
        var quarter = new DateOnly(today.Year, (today.Month - 1) / 3 * 3 + 1, 1);

        var ranges = new Dictionary<string, DateRange>
        {
            ["today"] = new(today, today),
            ["this_week"] = new(monday, monday.AddDays(6)),
            ["last_week"] = new(monday.AddDays(-7), monday.AddDays(-1)),
            ["this_month"] = new(month, month.AddMonths(1).AddDays(-1)),
            ["last_month"] = new(month.AddMonths(-1), month.AddDays(-1)),
            ["this_quarter"] = new(quarter, quarter.AddMonths(3).AddDays(-1)),
            ["this_year"] = new(new DateOnly(today.Year, 1, 1), new DateOnly(today.Year, 12, 31)),
            ["last_year"] = new(new DateOnly(today.Year - 1, 1, 1), new DateOnly(today.Year - 1, 12, 31)),
        };
        for (var m = 1; m <= 12; m++)
        {
            var start = new DateOnly(m <= today.Month ? today.Year : today.Year - 1, m, 1);
            ranges[Months[m - 1]] = new(start, start.AddMonths(1).AddDays(-1));
        }
        return ranges;
    }

    /// <summary>{"today":"2026-11-18","weekday":"Wednesday","ranges":{key:[from,to]},"merchant_hints":[...]}</summary>
    public string ToJson()
    {
        using var stream = new MemoryStream();
        using (var json = new Utf8JsonWriter(stream, Relaxed))
        {
            json.WriteStartObject();
            json.WriteString("today", Iso(Today));
            json.WriteString("weekday", Today.DayOfWeek.ToString());
            json.WriteStartObject("ranges");
            foreach (var (key, range) in Ranges)
            {
                json.WriteStartArray(key);
                json.WriteStringValue(Iso(range.From));
                json.WriteStringValue(Iso(range.To));
                json.WriteEndArray();
            }
            json.WriteEndObject();
            json.WriteStartArray("merchant_hints");
            foreach (var hint in MerchantHints) json.WriteStringValue(hint);
            json.WriteEndArray();
            json.WriteEndObject();
        }
        return System.Text.Encoding.UTF8.GetString(stream.ToArray());
    }

    private static string Iso(DateOnly date) => date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
}
