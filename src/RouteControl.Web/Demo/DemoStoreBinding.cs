using System.Collections.Immutable;
using System.Security.Cryptography;
using Microsoft.Data.Sqlite;
using RouteControl.Storage;

namespace RouteControl.Demo;

internal sealed record DemoManifest(int Version, Guid GenerationId, ImmutableArray<SeedWorkspace> Seeds);

// The manifest is immutable release data; bind every generated store to its
// exact bytes and an independently assigned generation and store identity.
// These records are written once in staging, never updated during app use.
internal sealed record DemoStoreBinding(Guid GenerationId, string ManifestSha256)
{
    public static DemoStoreBinding FromManifest(DemoManifest manifest, byte[] bytes) =>
        new(manifest.GenerationId, Convert.ToHexString(SHA256.HashData(bytes)));

    public void Stamp(string path, string store)
    {
        using var connection = Open(path, SqliteOpenMode.ReadWrite);
        using var transaction = connection.BeginTransaction();
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            CREATE TABLE demo_generation (
                id INTEGER PRIMARY KEY CHECK (id = 1),
                generation TEXT NOT NULL,
                manifest_sha256 TEXT NOT NULL,
                store TEXT NOT NULL
            );
            INSERT INTO demo_generation (id, generation, manifest_sha256, store)
            VALUES (1, $generation, $digest, $store);
            """;
        command.Parameters.AddWithValue("$generation", GenerationId.ToString("N"));
        command.Parameters.AddWithValue("$digest", ManifestSha256);
        command.Parameters.AddWithValue("$store", store);
        command.ExecuteNonQuery();
        transaction.Commit();
    }

    public void Require(string path, string store)
    {
        using var connection = Open(path, SqliteOpenMode.ReadOnly);
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT id, generation, manifest_sha256, store FROM demo_generation";
        using var rows = command.ExecuteReader();
        if (!rows.Read() || !Equals(rows.GetValue(0), 1L) ||
            !Equals(rows.GetValue(1), GenerationId.ToString("N")) ||
            !Equals(rows.GetValue(2), ManifestSha256) || !Equals(rows.GetValue(3), store) || rows.Read())
        {
            throw new InvalidDataException("Demo generation stores do not match the complete release manifest.");
        }
    }

    public static string Workspace(Guid id) => "workspace:" + id.ToString("N");

    private static SqliteConnection Open(string path, SqliteOpenMode mode)
    {
        SqliteStoragePaths.RejectLinks(path);
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = mode,
            Pooling = false
        }.ToString());
        try
        {
            connection.Open();
            return connection;
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }
}
