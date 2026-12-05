using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using ReceiptExtractor.Api.Data;

namespace ReceiptExtractor.Tests;

/// <summary>A real receipts.db file in a temp folder (the analyst opens files, not in-memory databases).</summary>
public sealed class AnalystTestDb : IDisposable
{
    private readonly string _folder = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "analyst-tests-" + Guid.NewGuid().ToString("N"));

    public string Path { get; }

    public AnalystTestDb()
    {
        Directory.CreateDirectory(_folder);
        Path = System.IO.Path.Combine(_folder, "receipts.db");
        using var db = Context();
        db.Database.EnsureCreated();
        SchemaPatches.Apply(db);
    }

    public string ConnectionString => $"Data Source={Path};Pooling=False";

    public AppDbContext Context() => new(new DbContextOptionsBuilder<AppDbContext>().UseSqlite(ConnectionString).Options);

    public static ReceiptRecord Receipt(string? merchant, DateOnly? date, decimal? total,
        ReceiptStatus status = ReceiptStatus.Confirmed, string? category = "Food") => new()
    {
        Id = Guid.NewGuid(),
        Status = status,
        OriginalFileName = "r.jpg",
        ImagePath = "r.jpg",
        ContentType = "image/jpeg",
        UploadedAtUtc = DateTime.UtcNow,
        Merchant = merchant,
        Date = date,
        Total = total,
        Category = category,
    };

    public void Add(params ReceiptRecord[] receipts)
    {
        using var db = Context();
        db.Receipts.AddRange(receipts);
        db.SaveChanges();
    }

    public int RawCount()
    {
        using var connection = new SqliteConnection(ConnectionString);
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT count(*) FROM Receipts";
        return Convert.ToInt32(command.ExecuteScalar());
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_folder, recursive: true); } catch (IOException) { /* best effort */ }
    }
}
