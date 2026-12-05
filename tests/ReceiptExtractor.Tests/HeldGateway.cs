using ReceiptExtractor.Api.Analyst;

namespace ReceiptExtractor.Tests;

/// <summary>A model that never answers: every call waits until it's cancelled (a slow model, for timeouts).</summary>
public sealed class HeldGateway : ILlmGateway
{
    private int _calls;

    public int Calls => Volatile.Read(ref _calls);

    public async Task<LlmResult> CompleteAsync(LlmRequest request, CancellationToken ct)
    {
        Interlocked.Increment(ref _calls);
        await Task.Delay(Timeout.Infinite, ct);
        throw new InvalidOperationException("unreachable");
    }
}
