using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using ReceiptExtractor.Api.Analyst;

namespace ReceiptExtractor.Tests;

/// <summary>The SQL and answer caches in analyst.db: exact keys only, old entries purged, failures are misses.</summary>
public sealed class AnalystCacheTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("analyst-cache-").FullName;
    private static readonly DateTimeOffset Now = new(2026, 11, 18, 4, 0, 0, TimeSpan.Zero);
    private static readonly DateOnly Today = new(2026, 11, 18);

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private string DbPath => Path.Combine(_dir, "analyst.db");

    [Fact]
    public void NoAnalystCache_never_hits()
    {
        IAnalystCache cache = new NoAnalystCache();

        cache.PutSql("k", new CachedSql("SELECT 1", "x", "local", "m"));
        cache.PutAnswer("k", "a");

        Assert.Null(cache.TryGetSql("k"));
        Assert.Null(cache.TryGetAnswer("k"));
    }

    private sealed class FixedTime(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    internal sealed class ListLogger<T> : ILogger<T>
    {
        public List<string> Warnings { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Warning) Warnings.Add(formatter(state, exception));
        }
    }

    private AnalystCache Cache(DateTimeOffset? now = null, bool enabled = true, string? path = null,
        ListLogger<AnalystCache>? logger = null) =>
        new(path ?? DbPath, new FixedTime(now ?? Now),
            Options.Create(new AnalystOptions { Cache = { Enabled = enabled, MaxAgeDays = 30 } }),
            logger ?? new ListLogger<AnalystCache>());

    private static readonly CachedSql Entry = new("SELECT 1", "One.", "local", "qwen3-vl:8b-instruct");

    [Fact]
    public void Normalize_keeps_numbers_and_words()
    {
        Assert.Equal("top 5 merchants", AnalystCache.Normalize("  Top 5 Merchants?? "));
        Assert.Equal("top 5 merchants", AnalystCache.Normalize("top\t5  merchants"));
        Assert.NotEqual(AnalystCache.Normalize("top 3 merchants"), AnalystCache.Normalize("top 5 merchants"));
        Assert.Equal("magkano sa grab", AnalystCache.Normalize("Magkano sa Grab?"));
        Assert.Equal("how much at 7-eleven", AnalystCache.Normalize("How much at 7-Eleven?!."));
    }

    [Fact]
    public void Sql_round_trip_and_key_parts()
    {
        var cache = Cache();
        var key = AnalystCache.SqlKey("How much?", Today);

        cache.PutSql(key, Entry);

        Assert.Equal(Entry, cache.TryGetSql(key));
        Assert.Equal(key, AnalystCache.SqlKey("how much", Today));
        Assert.NotEqual(key, AnalystCache.SqlKey("How much?", Today.AddDays(1)));
        Assert.Null(cache.TryGetSql(AnalystCache.SqlKey("How much?", Today.AddDays(1))));
    }

    [Fact]
    public void Answer_round_trip()
    {
        var cache = Cache();
        var key = AnalystCache.AnswerKey("q", "SELECT 1", ["total"], [[12.5]], 0, 0);

        cache.PutAnswer(key, "You spent ₱12.50.");
        cache.PutAnswer(key, "You spent ₱12.50 in all."); // upsert

        Assert.Equal("You spent ₱12.50 in all.", cache.TryGetAnswer(key));
    }

    [Fact]
    public void Answer_key_changes_with_rows_and_counts()
    {
        string Key(object?[][] rows, int unconfirmed = 0, int undated = 0, string sql = "SELECT 1") =>
            AnalystCache.AnswerKey("q", sql, ["total"], rows, unconfirmed, undated);

        var key = Key([[12.5]]);
        Assert.Equal(key, Key([[12.5]]));
        Assert.Equal(key, AnalystCache.AnswerKey("Q?", "SELECT 1", ["total"], [[12.5]], 0, 0));
        Assert.NotEqual(key, Key([[12.51]]));
        Assert.NotEqual(key, Key([[12.5], [1.0]]));
        Assert.NotEqual(key, Key([[12.5]], unconfirmed: 1));
        Assert.NotEqual(key, Key([[12.5]], undated: 1));
        Assert.NotEqual(key, Key([[12.5]], sql: "SELECT 2"));
        Assert.NotEqual(Key([[null]]), Key([["null"]]));
        Assert.NotEqual(key, AnalystCache.AnswerKey("q", "SELECT 1", ["total"], [[12.5]], 0, 0, truncated: true));
        Assert.NotEqual(Key([["a", "b"]]), Key([["a\nb"]])); // no separator collisions
    }

    [Fact]
    public void Old_entries_are_purged_on_first_open()
    {
        var old = Cache(Now.AddDays(-31));
        old.PutSql("old", Entry);
        old.PutAnswer("old", "old answer");
        var recent = Cache(Now.AddDays(-29));
        recent.PutSql("recent", Entry);

        var cache = Cache(Now);

        Assert.Null(cache.TryGetSql("old"));
        Assert.Null(cache.TryGetAnswer("old"));
        Assert.Equal(Entry, cache.TryGetSql("recent"));
    }

    [Fact]
    public void Disabled_cache_never_hits_or_creates_the_file()
    {
        var cache = Cache(enabled: false);

        cache.PutSql("k", Entry);
        cache.PutAnswer("k", "a");

        Assert.Null(cache.TryGetSql("k"));
        Assert.Null(cache.TryGetAnswer("k"));
        Assert.False(File.Exists(DbPath));
    }

    [Fact]
    public void Broken_cache_file_is_a_miss()
    {
        var folder = Path.Combine(_dir, "folder.db");
        Directory.CreateDirectory(folder);
        var junk = Path.Combine(_dir, "junk.db");
        File.WriteAllBytes(junk, Enumerable.Range(0, 4096).Select(i => (byte)(i * 7)).ToArray());

        foreach (var path in new[] { folder, junk })
        {
            var logger = new ListLogger<AnalystCache>();
            var cache = Cache(path: path, logger: logger);

            cache.PutSql("k", Entry);
            cache.PutAnswer("k", "a");

            Assert.Null(cache.TryGetSql("k"));
            Assert.Null(cache.TryGetAnswer("k"));
            Assert.NotEmpty(logger.Warnings);
        }
    }
}
