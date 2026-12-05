using System.Runtime.CompilerServices;
using Microsoft.Data.Sqlite;

namespace ReceiptExtractor.Tests;

/// <summary>
/// The analyst eval builds fixture.db from eval/analyst/receipts_table.sql. It must be the table the app creates
/// (EnsureCreated + SchemaPatches), or the eval would test SQL against a different schema.
/// </summary>
public class FixtureSchemaTests
{
    private static string RepoFile(string relativePath, [CallerFilePath] string thisFile = "") =>
        Path.GetFullPath(Path.Combine(Path.GetDirectoryName(thisFile)!, "..", "..", relativePath));

    private static List<string> Rows(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        using var reader = command.ExecuteReader();
        var rows = new List<string>();
        while (reader.Read())
            rows.Add(string.Join("|", Enumerable.Range(0, reader.FieldCount).Select(i => reader.IsDBNull(i) ? "NULL" : reader.GetValue(i).ToString())));
        return rows;
    }

    [Fact]
    public void Fixture_table_matches_the_app()
    {
        using var app = new AnalystTestDb();
        using var appConnection = new SqliteConnection(app.ConnectionString);
        appConnection.Open();

        using var fixture = new SqliteConnection("Data Source=:memory:");
        fixture.Open();
        using (var create = fixture.CreateCommand())
        {
            create.CommandText = File.ReadAllText(RepoFile("eval/analyst/receipts_table.sql"));
            create.ExecuteNonQuery();
        }

        // cid, name, type, notnull, dflt_value, pk
        const string columns = "SELECT cid, name, type, \"notnull\", dflt_value, pk FROM pragma_table_info('Receipts')";
        Assert.Equal(Rows(appConnection, columns), Rows(fixture, columns));

        const string indexes = "SELECT name, \"unique\" FROM pragma_index_list('Receipts') ORDER BY name";
        Assert.Equal(Rows(appConnection, indexes), Rows(fixture, indexes));
    }
}
