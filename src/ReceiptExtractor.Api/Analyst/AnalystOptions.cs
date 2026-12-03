namespace ReceiptExtractor.Api.Analyst;

/// <summary>"Analyst" section of appsettings.json.</summary>
public sealed class AnalystOptions
{
    /// <summary>Most rows a query returns (SqlGuard forces this LIMIT).</summary>
    public int MaxRows { get; set; } = 500;

    /// <summary>A query running longer than this is stopped.</summary>
    public int QueryTimeoutSeconds { get; set; } = 5;
}
