namespace ReceiptExtractor.Api.Extraction;

/// <summary>
/// When the date or total scores below <see cref="OllamaOptions.MinConfidence"/>, a receipt gets one flag, which sends
/// it to Needs review instead of Ready to confirm. Same rules and wording as web/src/confidence.ts
/// (tests/confidence-cases.json).
/// </summary>
public static class ConfidenceGate
{
    private static readonly Dictionary<string, string> Labels = new()
    {
        ["date"] = "Date", ["total"] = "Total", ["vat_amount"] = "VAT", ["vatable_sales"] = "VATable sales",
        ["vat_exempt_sales"] = "VAT-exempt sales", ["discount"] = "Discount", ["service_charge"] = "Service charge",
    };

    /// <summary>
    /// The fields whose score decides review. The VAT fields are left to the VAT checks, which catch their misreads
    /// (eval/RESULTS.md): gating on them too only sent right receipts to review. Same as GATED_FIELDS in confidence.ts.
    /// </summary>
    public static readonly string[] GatedFields = ["date", "total"];

    /// <summary>Fields the user corrected and kept for a re-extraction are theirs, not the model's guess: 1.0.</summary>
    public static Confidence WithLocked(Confidence c, IReadOnlySet<string> locked)
    {
        if (c.Overall is null)
            return c;
        var fields = c.Fields.ToDictionary(p => p.Key, p => p.Value);
        foreach (var name in ConfidenceScorer.ScoredFields.Where(locked.Contains))
            fields[name] = 1.0;
        return new(fields.Values.Min(), fields);
    }

    /// <summary>The flag to add, or null when the date and total are at or above the threshold (or there is no score).</summary>
    public static string? Flag(Confidence c, double minConfidence)
    {
        var unsure = GatedFields
            .Where(f => c.Fields.TryGetValue(f, out var v) && v < minConfidence)
            .ToList();
        if (unsure.Count == 0)
            return null;
        var lowest = unsure.Min(f => c.Fields[f]);
        var labels = unsure.Select(f => Labels[f]).ToList();
        return labels.Count == 1
            ? $"The model was unsure about {labels[0]} ({Percent(lowest)}). Check it against the photo."
            : $"The model was unsure about {string.Join(", ", labels)} (lowest {Percent(lowest)}). Check them against the photo.";
    }

    /// <summary>0.62 -> "62%". Rounds down, so a score under the threshold never shows as the threshold.</summary>
    public static string Percent(double x) => $"{Math.Floor(x * 100 + 1e-9):0}%";
}
