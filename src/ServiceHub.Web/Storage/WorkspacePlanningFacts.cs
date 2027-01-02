using System.Data.Common;
using System.Text.Json;
using ServiceHub.Domain;

namespace ServiceHub.Storage;

internal static class WorkspacePlanningFacts
{
    public static PlanningFacts? Read(DbConnection database)
    {
        using var command = database.CreateCommand();
        command.CommandText = "SELECT 1 FROM sqlite_schema WHERE type = 'table' AND name = 'planning_facts'";
        if (command.ExecuteScalar() is null)
            return null;

        command.CommandText = "SELECT facts FROM planning_facts WHERE id = 1";
        return command.ExecuteScalar() is string json ? JsonSerializer.Deserialize<PlanningFacts>(json) : null;
    }

    public static void Replace(DbConnection database, PlanningFacts facts)
    {
        using var transaction = database.BeginTransaction();
        using var command = database.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            CREATE TABLE IF NOT EXISTS planning_facts (id INTEGER PRIMARY KEY CHECK (id = 1), facts TEXT NOT NULL);
            INSERT INTO planning_facts (id, facts) VALUES (1, $facts)
            ON CONFLICT (id) DO UPDATE SET facts = excluded.facts;
            """;
        var value = command.CreateParameter();
        value.ParameterName = "$facts";
        value.Value = JsonSerializer.Serialize(facts);
        command.Parameters.Add(value);
        command.ExecuteNonQuery();
        transaction.Commit();
    }
}
