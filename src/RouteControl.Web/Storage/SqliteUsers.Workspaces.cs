using Microsoft.Data.Sqlite;
using RouteControl.Domain;

namespace RouteControl.Storage;

internal sealed partial class SqliteUsers
{
    public IReadOnlyList<WorkspaceMembership> ListWorkspaces(UserId user)
    {
        using var connection = Open();
        using var command = MembershipQuery(connection, user);
        command.CommandText += " ORDER BY w.name, w.id";
        using var reader = command.ExecuteReader();
        var memberships = new List<WorkspaceMembership>();
        while (reader.Read())
        {
            memberships.Add(ReadMembership(reader));
        }
        return memberships;
    }

    public WorkspaceMembership? FindMembership(UserId user, WorkspaceId workspace)
    {
        using var connection = Open();
        using var command = MembershipQuery(connection, user);
        command.CommandText += " AND w.id = $workspace";
        command.Parameters.AddWithValue("$workspace", workspace.ToString());
        using var reader = command.ExecuteReader();
        return reader.Read() ? ReadMembership(reader) : null;
    }

    public void RegisterWorkspace(UserId creator, WorkspaceId workspace, string name)
    {
        using var connection = Open();
        using var transaction = connection.BeginTransaction(deferred: false);
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO workspaces (id, name) VALUES ($workspace, $name);
            INSERT INTO memberships (user_id, workspace_id, role)
            VALUES ($user, $workspace, 'administrator');
            """;
        command.Parameters.AddWithValue("$workspace", workspace.ToString());
        command.Parameters.AddWithValue("$user", creator.Value.ToString("D"));
        command.Parameters.AddWithValue("$name", name);
        command.ExecuteNonQuery();
        transaction.Commit();
    }

    public bool SelectWorkspace(UserId user, WorkspaceId workspace)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO workspace_selections (user_id, workspace_id)
            SELECT user_id, workspace_id FROM memberships
            WHERE user_id = $user AND workspace_id = $workspace
            ON CONFLICT (user_id) DO UPDATE SET workspace_id = excluded.workspace_id
            """;
        command.Parameters.AddWithValue("$user", user.Value.ToString("D"));
        command.Parameters.AddWithValue("$workspace", workspace.ToString());
        return command.ExecuteNonQuery() == 1;
    }

    private static SqliteCommand MembershipQuery(SqliteConnection connection, UserId user)
    {
        var command = connection.CreateCommand();
        command.CommandText = """
            SELECT w.id, w.name, m.role, s.workspace_id IS NOT NULL
            FROM memberships m
            JOIN workspaces w ON w.id = m.workspace_id
            LEFT JOIN workspace_selections s ON s.user_id = m.user_id AND s.workspace_id = w.id
            WHERE m.user_id = $user
            """;
        command.Parameters.AddWithValue("$user", user.Value.ToString("D"));
        return command;
    }

    private static WorkspaceMembership ReadMembership(SqliteDataReader reader) =>
        new(new WorkspaceId(Guid.ParseExact(reader.GetString(0), "N")),
            reader.GetString(1), reader.GetString(2), reader.GetBoolean(3));
}
