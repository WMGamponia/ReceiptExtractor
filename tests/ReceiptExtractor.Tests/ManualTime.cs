namespace ReceiptExtractor.Tests;

/// <summary>A clock the test moves by hand.</summary>
public sealed class ManualTime(DateTimeOffset start) : TimeProvider
{
    public ManualTime() : this(new DateTimeOffset(2026, 12, 5, 9, 0, 0, TimeSpan.FromHours(8))) { }

    public DateTimeOffset Now { get; set; } = start;

    public void Advance(TimeSpan by) => Now += by;

    public override DateTimeOffset GetUtcNow() => Now.ToUniversalTime();
}
