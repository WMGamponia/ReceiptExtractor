using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Options;

namespace ReceiptExtractor.Api.Analyst;

/// <summary>A query that ran for this question today, and the model that wrote it.</summary>
public sealed record CachedSql(string Sql, string? Interpretation, string Tier, string Model);

/// <summary>
/// The SQL cache and the answer cache (spec section 4), tables <c>sql_cache</c> and <c>answer_cache</c> in analyst.db
/// next to the call log. Keys are exact: a SHA-256 of the normalized question and everything the entry depends on, so
/// a change to the receipts, the prompts, the views or the day is a miss. Entries older than
/// <see cref="CacheOptions.MaxAgeDays"/> are deleted the first time the file is opened. A cache that can't be read or
/// written is a miss (logged as a warning), never an error.
/// </summary>
public sealed partial class AnalystCache(string path, TimeProvider time, IOptions<AnalystOptions> options,
    ILogger<AnalystCache> logger) : IAnalystCache
{
    private readonly Lock _lock = new();
    private bool _opened;

    private const string CreateTables = """
        CREATE TABLE IF NOT EXISTS sql_cache (
          key TEXT PRIMARY KEY, sql TEXT NOT NULL, interpretation TEXT, tier TEXT NOT NULL, model TEXT NOT NULL,
          created_utc TEXT NOT NULL);
        CREATE TABLE IF NOT EXISTS answer_cache (key TEXT PRIMARY KEY, answer TEXT NOT NULL, created_utc TEXT NOT NULL);
        """;

    [GeneratedRegex(@"\s+")]
    private static partial Regex Spaces();

    private bool Enabled => options.Value.Cache.Enabled;

    /// <summary>Lower-case, single spaces, trimmed, without trailing ? . or !.</summary>
    public static string Normalize(string question) =>
        Spaces().Replace(question.ToLowerInvariant(), " ").Trim().TrimEnd('?', '.', '!').TrimEnd();

    /// <summary>The question on this Manila day, with this schema and these prompts.</summary>
    public static string SqlKey(string question, DateOnly today) => Key(
        ["sql", Normalize(question), today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            AnalystResources.SchemaVersion, AnalystResources.PromptVersion]);

    /// <summary>
    /// The question, the SQL that ran, every result row, whether SqlGuard cut it off and the review counts, with these
    /// prompts.
    /// </summary>
    public static string AnswerKey(string question, string sql, IReadOnlyList<string> columns,
        IReadOnlyList<object?[]> rows, int unconfirmed, int undated, bool truncated = false) => Key(
        ["answer", Normalize(question), sql, columns.ToArray(), rows.Select(r => r.Select(Tagged).ToArray()).ToArray(),
            unconfirmed, undated, truncated, AnalystResources.PromptVersion]);

    public CachedSql? TryGetSql(string key) => Use(conn =>
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT sql, interpretation, tier, model FROM sql_cache WHERE key = $key";
        cmd.Parameters.AddWithValue("$key", key);
        using var reader = cmd.ExecuteReader();
        return reader.Read()
            ? new CachedSql(reader.GetString(0), reader.IsDBNull(1) ? null : reader.GetString(1), reader.GetString(2),
                reader.GetString(3))
            : null;
    }, "read");

    public void PutSql(string key, CachedSql value) => Use<object?>(conn =>
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT OR REPLACE INTO sql_cache (key, sql, interpretation, tier, model, created_utc)
            VALUES ($key, $sql, $interpretation, $tier, $model, $at)
            """;
        cmd.Parameters.AddWithValue("$key", key);
        cmd.Parameters.AddWithValue("$sql", value.Sql);
        cmd.Parameters.AddWithValue("$interpretation", (object?)value.Interpretation ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$tier", value.Tier);
        cmd.Parameters.AddWithValue("$model", value.Model);
        cmd.Parameters.AddWithValue("$at", Stamp(time.GetUtcNow()));
        cmd.ExecuteNonQuery();
        return null;
    }, "write");

    public string? TryGetAnswer(string key) => Use(conn =>
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT answer FROM answer_cache WHERE key = $key";
        cmd.Parameters.AddWithValue("$key", key);
        return cmd.ExecuteScalar() as string;
    }, "read");

    public void PutAnswer(string key, string answer) => Use<object?>(conn =>
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "INSERT OR REPLACE INTO answer_cache (key, answer, created_utc) VALUES ($key, $answer, $at)";
        cmd.Parameters.AddWithValue("$key", key);
        cmd.Parameters.AddWithValue("$answer", answer);
        cmd.Parameters.AddWithValue("$at", Stamp(time.GetUtcNow()));
        cmd.ExecuteNonQuery();
        return null;
    }, "write");

    private T? Use<T>(Func<SqliteConnection, T?> action, string what)
    {
        if (!Enabled) return default;
        try
        {
            lock (_lock)
            {
                using var conn = Open();
                return action(conn);
            }
        }
        catch (Exception e) when (e is SqliteException or IOException or UnauthorizedAccessException)
        {
            logger.LogWarning("Couldn't {What} the analyst cache at {Path}: {Error}", what, path, e.Message);
            return default;
        }
    }

    private SqliteConnection Open()
    {
        if (!_opened)
        {
            var dir = Path.GetDirectoryName(Path.GetFullPath(path));
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        }
        var conn = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path, Pooling = false, Mode = SqliteOpenMode.ReadWriteCreate, DefaultTimeout = 1,
        }.ToString());
        try
        {
            conn.Open();
            if (!_opened)
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = CreateTables + """
                    DELETE FROM sql_cache WHERE created_utc < $cutoff;
                    DELETE FROM answer_cache WHERE created_utc < $cutoff;
                    """;
                cmd.Parameters.AddWithValue("$cutoff",
                    Stamp(time.GetUtcNow().AddDays(-options.Value.Cache.MaxAgeDays)));
                cmd.ExecuteNonQuery();
                _opened = true;
            }
            return conn;
        }
        catch
        {
            conn.Dispose();
            throw;
        }
    }

    private static string Stamp(DateTimeOffset at) => at.UtcDateTime.ToString("O", CultureInfo.InvariantCulture);

    // A JSON array keeps the parts apart (no separator can collide); values carry their type, so NULL ≠ "null".
    private static string Key(object?[] parts) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(parts))));

    private static string? Tagged(object? value) => value switch
    {
        null => null,
        double d => "d:" + d.ToString("R", CultureInfo.InvariantCulture),
        float f => "d:" + ((double)f).ToString("R", CultureInfo.InvariantCulture),
        decimal m => "m:" + m.ToString(CultureInfo.InvariantCulture),
        long or int or short or byte => "i:" + Convert.ToInt64(value, CultureInfo.InvariantCulture),
        byte[] bytes => "b:" + Convert.ToBase64String(bytes),
        _ => "s:" + Convert.ToString(value, CultureInfo.InvariantCulture),
    };
}
