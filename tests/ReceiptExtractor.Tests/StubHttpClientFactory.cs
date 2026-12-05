namespace ReceiptExtractor.Tests;

/// <summary>Hands out one HttpClient (no timeout of its own: each tier sets one), as the "analyst" named client.</summary>
public sealed class StubHttpClientFactory(HttpClient client) : IHttpClientFactory
{
    public StubHttpClientFactory(HttpMessageHandler handler)
        : this(new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan }) { }

    public HttpClient CreateClient(string name) => client;
}
