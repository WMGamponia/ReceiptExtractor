using ReceiptExtractor.Api.Analyst;
using ReceiptExtractor.Api.Data;
using ReceiptExtractor.Api.Endpoints;
using ReceiptExtractor.Api.Validation;

namespace ReceiptExtractor.Api.LiveDemo;

/// <summary>One of the visitor's receipts, as the demo site posts it with a question (JSON, camelCase).</summary>
public sealed record LiveAskReceipt(string? Id, string? Status, string? Merchant, DateOnly? Date, decimal? Total,
    decimal? VatAmount, decimal? VatableSales, decimal? VatExemptSales, decimal? Discount, decimal? ServiceCharge,
    string? Category);

/// <summary>POST /api/ask on the live demo: a question about the receipts the visitor's browser holds.</summary>
public sealed record LiveAskRequest(string? Question, DateOnly? Today, IReadOnlyList<LiveAskReceipt>? Receipts)
{
    /// <summary>
    /// The app's rules for the question and for confirmed receipts (except that a confirmed receipt may have no date).
    /// One bad receipt rejects the whole question: dropping it would give a wrong total. Other statuses keep only
    /// their id and status. <see cref="Today"/> is kept when within a day of Manila's, so a visitor west of Manila
    /// gets their own "this month"; anything further off is ignored.
    /// </summary>
    public (LiveAskInput? Valid, Dictionary<string, string[]> Errors) Check(DateOnly manilaToday)
    {
        var errors = new Dictionary<string, string[]>();
        var question = Question?.Trim() ?? "";
        if (question.Length == 0 || question.Length > AnalystService.MaxQuestionLength)
            errors["question"] = [AnalystEndpoints.TooLong];

        var sent = Receipts ?? [];
        var rows = new List<AnalystReceipt>(Math.Min(sent.Count, LiveAsk.MaxReceipts));
        var problems = new List<string>();
        if (sent.Count > LiveAsk.MaxReceipts)
            problems.Add($"At most {LiveAsk.MaxReceipts} receipts at a time.");
        else
        {
            var ids = new HashSet<string>(StringComparer.Ordinal);
            foreach (var receipt in sent)
            {
                if (LiveAsk.Check(receipt, ids, problems) is { } row)
                    rows.Add(row);
            }
        }
        if (problems.Count > 0)
            errors["receipts"] = problems.Distinct().ToArray();

        if (errors.Count > 0)
            return (null, errors);

        var today = Today is { } visitor && Math.Abs(visitor.DayNumber - manilaToday.DayNumber) <= 1 ? visitor : manilaToday;
        return (new LiveAskInput(question, today, rows), errors);
    }
}

/// <summary>A checked question: what the analyst is asked, over which receipts, on which day.</summary>
public sealed record LiveAskInput(string Question, DateOnly Today, IReadOnlyList<AnalystReceipt> Receipts);

public static class LiveAsk
{
    /// <summary>Like the app's bulk limit.</summary>
    public const int MaxReceipts = 500;

    public const int MaxIdLength = 64;

    /// <summary>A bound the app doesn't need (its merchants come from the model).</summary>
    public const int MaxMerchantLength = 200;

    public const string DuplicateId = "Each receipt needs its own id.";
    public static readonly string BadId = $"Receipt ids must be 1-{MaxIdLength} characters.";
    public static readonly string BadStatus = $"Receipt status must be one of: {string.Join(", ", Enum.GetNames<ReceiptStatus>())}.";
    public static readonly string LongMerchant = $"Merchant names can be at most {MaxMerchantLength} characters.";

    /// <summary>The analyst's row for one receipt, or null with the reasons added to <paramref name="problems"/>.</summary>
    internal static AnalystReceipt? Check(LiveAskReceipt r, HashSet<string> ids, List<string> problems)
    {
        var before = problems.Count;
        if (string.IsNullOrEmpty(r.Id) || r.Id.Length > MaxIdLength)
            problems.Add(BadId);
        else if (!ids.Add(r.Id))
            problems.Add(DuplicateId);
        // By name only: Enum.TryParse would also take "4".
        if (r.Status is null || !Enum.GetNames<ReceiptStatus>().Contains(r.Status, StringComparer.Ordinal))
            problems.Add(BadStatus);
        if (problems.Count > before)
            return null;

        if (r.Status != nameof(ReceiptStatus.Confirmed))
            return new AnalystReceipt(r.Id!, r.Status!, null, null, null, null, null, null, null, null, null);

        // Same rules and messages as confirming (ReceiptEndpoints.Confirm), except the date.
        var merchant = MerchantRules.Normalize(r.Merchant);
        var category = Categories.Normalize(r.Category);
        if (r.Total is not > 0) problems.Add("Total is required and must be more than zero.");
        if (category is null) problems.Add($"Category must be one of: {string.Join(", ", Categories.All)}.");
        if (r.VatExemptSales < 0) problems.Add("VAT-exempt sales can't be negative.");
        if (r.Discount < 0) problems.Add("Enter the discount as a positive amount.");
        if (r.ServiceCharge < 0) problems.Add("Enter the service charge as a positive amount.");
        if (merchant?.Length > MaxMerchantLength) problems.Add(LongMerchant);
        if (problems.Count > before)
            return null;

        return new AnalystReceipt(r.Id!, r.Status, merchant, r.Date, r.Total, r.VatAmount, r.VatableSales,
            r.VatExemptSales, r.Discount, r.ServiceCharge, category);
    }
}
