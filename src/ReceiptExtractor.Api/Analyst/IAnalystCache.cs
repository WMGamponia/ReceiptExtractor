namespace ReceiptExtractor.Api.Analyst;

/// <summary>The SQL and answer caches as <see cref="AnalystService"/> uses them.</summary>
public interface IAnalystCache
{
    CachedSql? TryGetSql(string key);
    void PutSql(string key, CachedSql value);
    string? TryGetAnswer(string key);
    void PutAnswer(string key, string answer);
}

/// <summary>A cache that always misses and stores nothing: for an analyst that must not touch any file.</summary>
public sealed class NoAnalystCache : IAnalystCache
{
    public CachedSql? TryGetSql(string key) => null;
    public void PutSql(string key, CachedSql value) { }
    public string? TryGetAnswer(string key) => null;
    public void PutAnswer(string key, string answer) { }
}
