using Microsoft.Data.Sqlite;

namespace ServiceHub.TranslatorOnboarding;

internal sealed class TranslatorStore(string path) : ITranslatorEligibility
{
    private readonly string connectionString = new SqliteConnectionStringBuilder
    {
        DataSource = path,
        Pooling = false
    }.ToString();

    public void Initialize() => Execute("""
        CREATE TABLE IF NOT EXISTS translator_applications (
            user_id TEXT PRIMARY KEY NOT NULL,
            status TEXT NOT NULL CHECK (status IN ('Pending', 'Approved', 'Rejected', 'Revoked')),
            language_pairs TEXT NOT NULL,
            qualifications TEXT NOT NULL,
            evidence TEXT
        )
        """);

    public bool Submit(Application application) => Execute("""
        INSERT INTO translator_applications (user_id, status, language_pairs, qualifications, evidence)
        VALUES ($id, 'Pending', $pairs, $qualifications, $evidence)
        ON CONFLICT (user_id) DO NOTHING
        """, ("$id", application.UserId.ToString("D")), ("$pairs", application.LanguagePairs),
        ("$qualifications", application.Qualifications), ("$evidence", (object?)application.Evidence ?? DBNull.Value)) == 1;

    public bool Review(Guid userId, ReviewTransition transition) => Execute("""
        UPDATE translator_applications SET status = $next
        WHERE user_id = $id AND status = $previous
        """, ("$id", userId.ToString("D")), ("$previous", transition.From.ToString()),
        ("$next", transition.To.ToString())) == 1;

    public Application? Find(Guid userId)
    {
        using var connection = new SqliteConnection(connectionString);
        connection.Open();
        using var command = Command(connection, """
            SELECT status, language_pairs, qualifications, evidence
            FROM translator_applications WHERE user_id = $id
            """, ("$id", userId.ToString("D")));
        using var reader = command.ExecuteReader();
        return reader.Read()
            ? new(userId, Enum.Parse<ApplicationStatus>(reader.GetString(0)), reader.GetString(1),
                reader.GetString(2), reader.IsDBNull(3) ? null : reader.GetString(3))
            : null;
    }

    public IReadOnlyList<(Guid UserId, ApplicationStatus Status)> ReviewQueue()
    {
        using var connection = new SqliteConnection(connectionString);
        connection.Open();
        using var command = Command(connection, """
            SELECT user_id, status FROM translator_applications
            WHERE status IN ('Pending', 'Approved')
            ORDER BY status DESC, user_id
            """);
        using var reader = command.ExecuteReader();
        var entries = new List<(Guid, ApplicationStatus)>();
        while (reader.Read())
            entries.Add((Guid.Parse(reader.GetString(0)), Enum.Parse<ApplicationStatus>(reader.GetString(1))));

        return entries;
    }

    public bool HasActiveRole(Guid userId) => ActivePairs(userId) is not null;

    public bool IsEligible(Guid userId, string sourceLanguage, string targetLanguage) =>
        TranslatorApplication.NormalizePair(sourceLanguage, targetLanguage) is { } pair &&
        ActivePairs(userId)?.Split(',').Contains(pair, StringComparer.Ordinal) == true;

    private string? ActivePairs(Guid userId)
    {
        using var connection = new SqliteConnection(connectionString);
        connection.Open();
        using var command = Command(connection, """
            SELECT language_pairs FROM translator_applications WHERE user_id = $id AND status = 'Approved'
            """, ("$id", userId.ToString("D")));
        return (string?)command.ExecuteScalar();
    }

    private int Execute(string sql, params (string Name, object Value)[] parameters)
    {
        using var connection = new SqliteConnection(connectionString);
        connection.Open();
        using var command = Command(connection, sql, parameters);
        return command.ExecuteNonQuery();
    }

    private static SqliteCommand Command(SqliteConnection connection, string sql,
        params (string Name, object Value)[] parameters)
    {
        var command = connection.CreateCommand();
        command.CommandText = sql;
        foreach (var (name, value) in parameters)
            command.Parameters.AddWithValue(name, value);
        return command;
    }
}
