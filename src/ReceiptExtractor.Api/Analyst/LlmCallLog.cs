using System.Globalization;
using Microsoft.Data.Sqlite;

namespace ReceiptExtractor.Api.Analyst;

/// <summary>One model call as the log keeps it: numbers and fixed error text only, never prompt or answer text.</summary>
public sealed record LlmCall(DateTimeOffset At, LlmTask Task, string Tier, string Provider, string Model, int TokensIn,
    int TokensOut, decimal CostUsd, int LatencyMs, bool CacheHit, string? RoutingReason, bool Success, string? Error);

/// <summary>
/// The llm_calls table in analyst.db, a file separate from receipts.db. A failed write is logged as a warning and
/// never fails the call it describes.
/// </summary>
public sealed class LlmCallLog(string path, ILogger<LlmCallLog> logger) : ILlmCallLog
{
    private readonly Lock _lock = new();
    private bool _created;

    private const string CreateTable = """
        CREATE TABLE IF NOT EXISTS llm_calls (
          id INTEGER PRIMARY KEY, at_utc TEXT NOT NULL, task TEXT NOT NULL, tier TEXT NOT NULL, provider TEXT NOT NULL,
          model TEXT NOT NULL, tokens_in INTEGER NOT NULL, tokens_out INTEGER NOT NULL, cost_usd REAL NOT NULL,
          latency_ms INTEGER NOT NULL, cache_hit INTEGER NOT NULL, routing_reason TEXT, success INTEGER NOT NULL,
          error TEXT)
        """;

    public string Path => path;

    public void Record(LlmCall call)
    {
        try
        {
            lock (_lock)
            {
                using var conn = Open();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = """
                    INSERT INTO llm_calls (at_utc, task, tier, provider, model, tokens_in, tokens_out, cost_usd,
                      latency_ms, cache_hit, routing_reason, success, error)
                    VALUES ($at, $task, $tier, $provider, $model, $in, $out, $cost, $latency, $cache, $reason, $ok, $error)
                    """;
                cmd.Parameters.AddWithValue("$at", call.At.UtcDateTime.ToString("O", CultureInfo.InvariantCulture));
                cmd.Parameters.AddWithValue("$task", call.Task.ToString().ToLowerInvariant());
                cmd.Parameters.AddWithValue("$tier", call.Tier);
                cmd.Parameters.AddWithValue("$provider", call.Provider);
                cmd.Parameters.AddWithValue("$model", call.Model);
                cmd.Parameters.AddWithValue("$in", call.TokensIn);
                cmd.Parameters.AddWithValue("$out", call.TokensOut);
                cmd.Parameters.AddWithValue("$cost", (double)call.CostUsd);
                cmd.Parameters.AddWithValue("$latency", call.LatencyMs);
                cmd.Parameters.AddWithValue("$cache", call.CacheHit ? 1 : 0);
                cmd.Parameters.AddWithValue("$reason", (object?)call.RoutingReason ?? DBNull.Value);
                cmd.Parameters.AddWithValue("$ok", call.Success ? 1 : 0);
                cmd.Parameters.AddWithValue("$error", (object?)call.Error ?? DBNull.Value);
                cmd.ExecuteNonQuery();
            }
        }
        catch (Exception e)
        {
            logger.LogWarning("Couldn't write the analyst call log at {Path}: {Error}", path, e.Message);
        }
    }

    /// <summary>The calls since <paramref name="from"/>; a log that can't be read gives none (and a warning).</summary>
    public IReadOnlyList<LlmCall> Since(DateTimeOffset from)
    {
        if (!File.Exists(path)) return [];
        try
        {
            return Read(from);
        }
        catch (SqliteException e)
        {
            logger.LogWarning("Couldn't read the analyst call log at {Path}: {Error}", path, e.Message);
            return [];
        }
    }

    private List<LlmCall> Read(DateTimeOffset from)
    {
        lock (_lock)
        {
            using var conn = Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT at_utc, task, tier, provider, model, tokens_in, tokens_out, cost_usd, latency_ms, cache_hit,
                       routing_reason, success, error
                FROM llm_calls WHERE at_utc >= $from ORDER BY id
                """;
            cmd.Parameters.AddWithValue("$from", from.UtcDateTime.ToString("O", CultureInfo.InvariantCulture));
            using var reader = cmd.ExecuteReader();
            var calls = new List<LlmCall>();
            while (reader.Read())
                calls.Add(new LlmCall(
                    DateTimeOffset.Parse(reader.GetString(0), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal),
                    Enum.Parse<LlmTask>(reader.GetString(1), ignoreCase: true), reader.GetString(2), reader.GetString(3),
                    reader.GetString(4), reader.GetInt32(5), reader.GetInt32(6), (decimal)reader.GetDouble(7),
                    reader.GetInt32(8), reader.GetInt32(9) == 1, reader.IsDBNull(10) ? null : reader.GetString(10),
                    reader.GetInt32(11) == 1, reader.IsDBNull(12) ? null : reader.GetString(12)));
            return calls;
        }
    }

    private SqliteConnection Open()
    {
        if (!_created)
        {
            var dir = System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(path));
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        }
        var conn = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path, Pooling = false,
            Mode = SqliteOpenMode.ReadWriteCreate,
            DefaultTimeout = 1, // a locked file (another writer, a DB browser) costs at most a second, not 30
        }.ToString());
        try
        {
            conn.Open();
            if (!_created)
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = CreateTable;
                cmd.ExecuteNonQuery();
                _created = true;
            }
            return conn;
        }
        catch
        {
            conn.Dispose(); // don't leave the file open (and locked) behind a failure
            throw;
        }
    }
}
