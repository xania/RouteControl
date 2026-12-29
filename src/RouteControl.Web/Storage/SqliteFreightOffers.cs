using System.Text.Json;
using Microsoft.Data.Sqlite;
using RouteControl.Domain;

namespace RouteControl.Storage;

public sealed class SqliteFreightOffers : IFreightOfferRepository
{
    private readonly string path;
    private readonly string connectionString;

    public SqliteFreightOffers(string directory)
    {
        path = Path.Combine(Path.GetFullPath(directory), "marketplace.db");
        connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Pooling = false
        }.ToString();

        CheckPath();
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        Initialize();
    }

    private void Initialize()
    {
        using var connection = Open();
        using var transaction = connection.BeginTransaction(deferred: false);
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "PRAGMA user_version";
        var version = command.ExecuteScalar();
        command.CommandText = "SELECT count(*) FROM sqlite_schema";
        switch (version)
        {
            case 0L when Equals(command.ExecuteScalar(), 0L):
                command.CommandText = """
                    CREATE TABLE freight_offers (
                        id TEXT PRIMARY KEY NOT NULL,
                        owner_id TEXT NOT NULL,
                        details TEXT NOT NULL
                    );
                    PRAGMA user_version = 51001;
                    """;
                command.ExecuteNonQuery();
                break;
            case 51001L:
                command.CommandText = "SELECT id, owner_id, details FROM freight_offers LIMIT 0";
                using (command.ExecuteReader()) { }
                break;
            default:
                throw new InvalidOperationException("Expected a dedicated RouteControl marketplace database.");
        }
        transaction.Commit();
    }

    public void Add(FreightOffer offer)
    {
        ArgumentNullException.ThrowIfNull(offer);
        var details = JsonSerializer.Serialize(offer.Details);
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO freight_offers (id, owner_id, details)
            VALUES ($id, $owner, $details)
            """;
        command.Parameters.AddWithValue("$id", offer.Id.Value.ToString("D"));
        command.Parameters.AddWithValue("$owner", offer.Owner.Value.ToString("D"));
        command.Parameters.AddWithValue("$details", details);
        command.ExecuteNonQuery();
    }

    public IReadOnlyList<FreightOffer> List()
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT id, owner_id, details FROM freight_offers ORDER BY id";
        using var reader = command.ExecuteReader();
        var offers = new List<FreightOffer>();
        while (reader.Read())
        {
            var details = JsonSerializer.Deserialize<FreightOfferDraft>(reader.GetString(2))
                ?? throw new InvalidDataException("The freight offer has no details.");
            offers.Add(FreightOffer.Create(new FreightOfferId(Guid.Parse(reader.GetString(0))),
                new UserId(Guid.Parse(reader.GetString(1))), details));
        }

        return offers.AsReadOnly();
    }

    private SqliteConnection Open()
    {
        CheckPath();
        var connection = new SqliteConnection(connectionString);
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

    private void CheckPath()
    {
        for (var directory = new FileInfo(path).Directory; directory is not null; directory = directory.Parent)
        {
            RejectLink(directory.FullName);
        }

        RejectLink(path);
        RejectLink(path + "-journal");
        RejectLink(path + "-wal");
        RejectLink(path + "-shm");
    }

    private static void RejectLink(string candidate)
    {
        try
        {
            if ((File.GetAttributes(candidate) & FileAttributes.ReparsePoint) != 0)
            {
                throw new IOException("Links are forbidden in marketplace storage paths.");
            }
        }
        catch (FileNotFoundException)
        {
            // A new database or its sidecars may not exist yet.
        }
        catch (DirectoryNotFoundException)
        {
            // A new marketplace directory may not exist yet.
        }
    }
}
