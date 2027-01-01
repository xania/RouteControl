using Microsoft.Data.Sqlite;
using RouteControl.Domain;

namespace RouteControl.Storage;

internal sealed record SeedProfile(UserId Id, string Name);
internal sealed record SeedRegistryWorkspace(WorkspaceId Id, string Name);
internal sealed record SeedMembership(UserId User, WorkspaceId Workspace, string Role);

internal sealed partial class SqliteUsers
{
    // This issuer is reserved for fixtures and is not used by an external sign-in handler.
    internal const string SyntheticIssuer = "https://routecontrol-demo.invalid";

    internal static void RequireFixtureRegistry(string path, IEnumerable<SeedMembership> administrators)
    {
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false
        }.ToString());
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA user_version";
        if (!Equals(command.ExecuteScalar(), (long)SchemaVersion))
        {
            throw new InvalidDataException("The demo registry has an unexpected schema version.");
        }

        // Resolve every column used by the central stores even when their tables are empty.
        command.CommandText = """
            SELECT u.id, u.issuer, u.subject, u.display_name, u.email, w.id, w.name,
                   m.user_id, m.workspace_id, m.role, s.user_id, s.workspace_id,
                   i.id, i.workspace_id, i.token_hash, i.delivery_email, i.expires_at, i.redeemed_by, i.revoked
            FROM users u, workspaces w, memberships m, workspace_selections s, workspace_invitations i
            LIMIT 0
            """;
        try
        {
            using var schema = command.ExecuteReader();
            schema.Read();
        }
        catch (SqliteException error)
        {
            throw new InvalidDataException("The demo registry schema is incomplete.", error);
        }

        command.CommandText = "PRAGMA foreign_key_check";
        if (command.ExecuteScalar() is not null)
        {
            throw new InvalidDataException("The demo registry has invalid foreign keys.");
        }

        command.CommandText = """
            SELECT 1 FROM memberships m
            JOIN users u ON u.id = m.user_id
            JOIN workspaces w ON w.id = m.workspace_id
            WHERE u.id = $user AND u.issuer = $issuer AND u.subject = u.id
                AND w.id = $workspace AND m.role = $role
            """;
        command.Parameters.AddWithValue("$issuer", SyntheticIssuer);
        var user = command.Parameters.Add("$user", SqliteType.Text);
        var workspace = command.Parameters.Add("$workspace", SqliteType.Text);
        var role = command.Parameters.Add("$role", SqliteType.Text);
        foreach (var administrator in administrators)
        {
            user.Value = administrator.User.Value.ToString("D");
            workspace.Value = administrator.Workspace.ToString();
            role.Value = administrator.Role;
            if (command.ExecuteScalar() is null)
            {
                throw new InvalidDataException("A seeded workspace or its synthetic administrator is missing.");
            }
        }
    }

    internal void AddFixtures(IReadOnlyList<SeedProfile> profiles,
        IReadOnlyList<SeedRegistryWorkspace> workspaces, IReadOnlyList<SeedMembership> memberships)
    {
        using var connection = Open();
        using var transaction = connection.BeginTransaction();
        using var command = connection.CreateCommand();
        command.Transaction = transaction;

        foreach (var profile in profiles)
        {
            command.CommandText = "INSERT INTO users (id, issuer, subject, display_name) VALUES ($id, $issuer, $id, $name)";
            command.Parameters.AddWithValue("$id", profile.Id.Value.ToString("D"));
            command.Parameters.AddWithValue("$issuer", SyntheticIssuer);
            command.Parameters.AddWithValue("$name", profile.Name);
            command.ExecuteNonQuery();
            command.Parameters.Clear();
        }

        foreach (var workspace in workspaces)
        {
            command.CommandText = "INSERT INTO workspaces (id, name) VALUES ($id, $name)";
            command.Parameters.AddWithValue("$id", workspace.Id.ToString());
            command.Parameters.AddWithValue("$name", workspace.Name);
            command.ExecuteNonQuery();
            command.Parameters.Clear();
        }

        foreach (var membership in memberships)
        {
            command.CommandText = "INSERT INTO memberships (user_id, workspace_id, role) VALUES ($user, $workspace, $role)";
            command.Parameters.AddWithValue("$user", membership.User.Value.ToString("D"));
            command.Parameters.AddWithValue("$workspace", membership.Workspace.ToString());
            command.Parameters.AddWithValue("$role", membership.Role);
            command.ExecuteNonQuery();
            command.Parameters.Clear();
        }

        transaction.Commit();
    }
}
