using Microsoft.Data.Sqlite;
using RouteControl.Authentication;
using RouteControl.Domain;

namespace RouteControl.Storage;

internal sealed class SqliteUsers(string path) : IUserProfiles, IExternalSignIns
{
    private readonly string connectionString = new SqliteConnectionStringBuilder
    {
        DataSource = path,
        Pooling = false
    }.ToString();

    public void Initialize()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var connection = Open();
        using var transaction = connection.BeginTransaction(deferred: false);
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "PRAGMA user_version";
        switch (command.ExecuteScalar())
        {
            case 0L:
                command.CommandText = """
                    CREATE TABLE users (
                        id TEXT PRIMARY KEY NOT NULL,
                        issuer TEXT NOT NULL,
                        subject TEXT NOT NULL,
                        display_name TEXT,
                        email TEXT,
                        UNIQUE (issuer, subject)
                    );
                    PRAGMA user_version = 1;
                    """;
                command.ExecuteNonQuery();
                break;
            case 1L:
                break;
            default:
                throw new InvalidOperationException("Unsupported RouteControl database version.");
        }
        transaction.Commit();
    }

    public UserId GetOrCreate(ExternalIdentity identity, ExternalProfile profile)
    {
        using var connection = Open();
        using var transaction = connection.BeginTransaction(deferred: false);
        using var insert = connection.CreateCommand();
        insert.Transaction = transaction;
        insert.CommandText = """
            INSERT INTO users (id, issuer, subject, display_name, email)
            VALUES ($id, $issuer, $subject, $name, $email)
            ON CONFLICT (issuer, subject) DO NOTHING
            """;
        insert.Parameters.AddWithValue("$id", Guid.NewGuid().ToString("D"));
        insert.Parameters.AddWithValue("$issuer", identity.Issuer);
        insert.Parameters.AddWithValue("$subject", identity.Subject);
        insert.Parameters.AddWithValue("$name", (object?)profile.DisplayName ?? DBNull.Value);
        insert.Parameters.AddWithValue("$email", (object?)profile.Email ?? DBNull.Value);
        insert.ExecuteNonQuery();

        using var select = connection.CreateCommand();
        select.Transaction = transaction;
        select.CommandText = "SELECT id FROM users WHERE issuer = $issuer AND subject = $subject";
        select.Parameters.AddWithValue("$issuer", identity.Issuer);
        select.Parameters.AddWithValue("$subject", identity.Subject);
        var id = new UserId(Guid.Parse((string)select.ExecuteScalar()!));
        transaction.Commit();
        return id;
    }

    public UserProfile? Find(UserId id)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT display_name, email FROM users WHERE id = $id";
        command.Parameters.AddWithValue("$id", id.Value.ToString("D"));
        using var reader = command.ExecuteReader();
        return reader.Read()
            ? new UserProfile(id, reader.IsDBNull(0) ? null : reader.GetString(0),
                reader.IsDBNull(1) ? null : reader.GetString(1))
            : null;
    }

    private SqliteConnection Open()
    {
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
