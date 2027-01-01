using RouteControl.Domain;

namespace RouteControl.Storage;

internal sealed record SeedProfile(UserId Id, string Name);
internal sealed record SeedRegistryWorkspace(WorkspaceId Id, string Name);
internal sealed record SeedMembership(UserId User, WorkspaceId Workspace, string Role);

internal sealed partial class SqliteUsers
{
    // This issuer is reserved for fixtures and is not used by an external sign-in handler.
    internal const string SyntheticIssuer = "https://routecontrol-demo.invalid";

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
