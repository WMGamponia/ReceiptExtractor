namespace ReceiptExtractor.Api.Analyst;

/// <summary>Where model calls are recorded.</summary>
public interface ILlmCallLog
{
    void Record(LlmCall call);
}

/// <summary>A call log that records nothing: for an analyst that must not touch any file.</summary>
public sealed class NoLlmCallLog : ILlmCallLog
{
    public void Record(LlmCall call) { }
}
