using Microsoft.Data.Sqlite;
using RouteControl.Domain;

namespace RouteControl.Storage;

internal sealed record PendingInvitation(string Id, string Email, long ExpiresAt);
internal sealed record InvitationTarget(string Id, WorkspaceId Workspace, string Name);

internal sealed partial class SqliteUsers
{
    private const string Administrator = """
        EXISTS (SELECT 1 FROM memberships
                WHERE workspace_id = $workspace AND user_id = $user AND role = 'administrator')
        """;
    private const string Pending = "redeemed_by IS NULL AND revoked = 0 AND expires_at > $now";

    public bool CreateInvitation(UserId admin, WorkspaceId workspace, PendingInvitation invitation, string hash)
    {
        using var connection = Open();
        using var command = AdminInvitationCommand(connection, admin, workspace);
        command.CommandText = $"""
            INSERT INTO workspace_invitations (id, workspace_id, token_hash, delivery_email, expires_at)
            SELECT $id, $workspace, $hash, $email, $expiry WHERE {Administrator}
            """;
        command.Parameters.AddWithValue("$id", invitation.Id);
        command.Parameters.AddWithValue("$hash", hash);
        command.Parameters.AddWithValue("$email", invitation.Email);
        command.Parameters.AddWithValue("$expiry", invitation.ExpiresAt);
        return command.ExecuteNonQuery() == 1;
    }

    public IReadOnlyList<PendingInvitation> ListInvitations(UserId admin, WorkspaceId workspace, long now)
    {
        using var connection = Open();
        using var command = AdminInvitationCommand(connection, admin, workspace);
        command.CommandText = $"""
            SELECT id, delivery_email, expires_at FROM workspace_invitations
            WHERE workspace_id = $workspace AND {Pending} AND {Administrator}
            ORDER BY expires_at, id
            """;
        command.Parameters.AddWithValue("$now", now);
        using var reader = command.ExecuteReader();
        var invitations = new List<PendingInvitation>();
        while (reader.Read())
        {
            invitations.Add(new(reader.GetString(0), reader.GetString(1), reader.GetInt64(2)));
        }
        return invitations;
    }

    public bool RevokeInvitation(UserId admin, WorkspaceId workspace, string id, long now)
    {
        using var connection = Open();
        using var command = AdminInvitationCommand(connection, admin, workspace);
        command.CommandText = $"""
            UPDATE workspace_invitations SET revoked = 1
            WHERE id = $id AND workspace_id = $workspace AND {Pending} AND {Administrator}
            """;
        command.Parameters.AddWithValue("$id", id);
        command.Parameters.AddWithValue("$now", now);
        return command.ExecuteNonQuery() == 1;
    }

    public InvitationTarget? FindInvitation(string hash, long now)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = $"""
            SELECT i.id, w.id, w.name FROM workspace_invitations i
            JOIN workspaces w ON w.id = i.workspace_id
            WHERE token_hash = $hash AND {Pending}
            """;
        command.Parameters.AddWithValue("$hash", hash);
        command.Parameters.AddWithValue("$now", now);
        using var reader = command.ExecuteReader();
        return reader.Read()
            ? new(reader.GetString(0), new WorkspaceId(Guid.ParseExact(reader.GetString(1), "N")), reader.GetString(2))
            : null;
    }

    public WorkspaceId? RedeemInvitation(UserId user, string id, string hash)
    {
        using var connection = Open();
        using var transaction = connection.BeginTransaction(deferred: false);
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = $"""
            UPDATE workspace_invitations SET redeemed_by = $user
            WHERE id = $id AND token_hash = $hash AND {Pending}
                AND EXISTS (SELECT 1 FROM users WHERE id = $user)
            RETURNING workspace_id
            """;
        command.Parameters.AddWithValue("$id", id);
        command.Parameters.AddWithValue("$hash", hash);
        command.Parameters.AddWithValue("$user", user.Value.ToString("D"));
        command.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        if (command.ExecuteScalar() is not string workspace)
        {
            return null;
        }

        using var grant = connection.CreateCommand();
        grant.Transaction = transaction;
        grant.CommandText = """
            INSERT INTO memberships (user_id, workspace_id, role)
            VALUES ($user, $workspace, 'member')
            ON CONFLICT (user_id, workspace_id) DO NOTHING
            """;
        grant.Parameters.AddWithValue("$user", user.Value.ToString("D"));
        grant.Parameters.AddWithValue("$workspace", workspace);
        grant.ExecuteNonQuery();
        transaction.Commit();
        return new WorkspaceId(Guid.ParseExact(workspace, "N"));
    }

    private static SqliteCommand AdminInvitationCommand(SqliteConnection connection, UserId admin, WorkspaceId workspace)
    {
        var command = connection.CreateCommand();
        command.Parameters.AddWithValue("$user", admin.Value.ToString("D"));
        command.Parameters.AddWithValue("$workspace", workspace.ToString());
        return command;
    }
}
