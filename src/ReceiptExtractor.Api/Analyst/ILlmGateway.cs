namespace ReceiptExtractor.Api.Analyst;

/// <summary>The one way the analyst calls a model (the loop's tests script it).</summary>
public interface ILlmGateway
{
    Task<LlmResult> CompleteAsync(LlmRequest request, CancellationToken ct);
}
