namespace ReceiptExtractor.Api.Analyst;

/// <summary>
/// The fields of one receipt the analyst's views read, as a visitor's browser posts them (the live demo has no
/// receipts.db). <see cref="Status"/> is a <c>ReceiptStatus</c> name such as "Confirmed".
/// </summary>
public sealed record AnalystReceipt(string Id, string Status, string? Merchant, DateOnly? Date, decimal? Total,
    decimal? VatAmount, decimal? VatableSales, decimal? VatExemptSales, decimal? Discount, decimal? ServiceCharge,
    string? Category);
