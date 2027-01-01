using System.Text.Json;
using Microsoft.Data.Sqlite;
using RouteControl.Domain;

namespace RouteControl.Storage;

public sealed class SqliteFreightOffers : IFreightOfferRepository
{
    internal const long SchemaVersion = 51002;
    private readonly string path;
    private readonly string connectionString;

    public SqliteFreightOffers(string directory)
    {
        path = DatabasePath(directory);
        connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Pooling = false
        }.ToString();

        SqliteStoragePaths.RejectLinks(path);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        Initialize();
    }

    internal static string DatabasePath(string directory) =>
        Path.Combine(Path.GetFullPath(directory), "marketplace.db");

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
                command.CommandText = $"""
                    CREATE TABLE freight_offers (
                        id TEXT PRIMARY KEY NOT NULL,
                        owner_id TEXT NOT NULL,
                        details TEXT NOT NULL,
                        published_utc_ticks INTEGER NOT NULL CHECK (
                            typeof(published_utc_ticks) = 'integer' AND
                            published_utc_ticks BETWEEN 0 AND 3155378975999999999
                        )
                    );
                    PRAGMA user_version = {SchemaVersion};
                    """;
                command.ExecuteNonQuery();
                break;
            case SchemaVersion:
                command.CommandText = "SELECT id, owner_id, details, published_utc_ticks FROM freight_offers LIMIT 0";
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
            INSERT INTO freight_offers (id, owner_id, details, published_utc_ticks)
            VALUES ($id, $owner, $details, $published)
            """;
        command.Parameters.AddWithValue("$id", offer.Id.Value.ToString("D"));
        command.Parameters.AddWithValue("$owner", offer.Owner.Value.ToString("D"));
        command.Parameters.AddWithValue("$details", details);
        command.Parameters.AddWithValue("$published", offer.PublishedAt.UtcTicks);
        command.ExecuteNonQuery();
    }

    public IReadOnlyList<FreightOffer> List()
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT id, owner_id, details, published_utc_ticks FROM freight_offers ORDER BY id";
        using var reader = command.ExecuteReader();
        var offers = new List<FreightOffer>();
        // Older details can omit the nullable pickup property. A coordinate object needs both numbers.
        var serialization = new JsonSerializerOptions { RespectRequiredConstructorParameters = true };
        while (reader.Read())
        {
            var details = JsonSerializer.Deserialize<FreightOfferDraft>(reader.GetString(2), serialization)
                ?? throw new InvalidDataException("The freight offer has no details.");
            offers.Add(FreightOffer.Create(new FreightOfferId(Guid.Parse(reader.GetString(0))),
                new UserId(Guid.Parse(reader.GetString(1))), details, new DateTimeOffset(reader.GetInt64(3), TimeSpan.Zero)));
        }

        return offers.AsReadOnly();
    }

    private SqliteConnection Open()
    {
        SqliteStoragePaths.RejectLinks(path);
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
}
