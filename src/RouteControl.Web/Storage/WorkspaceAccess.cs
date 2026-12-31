using System.Data.Common;
using RouteControl.Domain;

namespace RouteControl.Storage;

internal sealed class WorkspaceAccess(SqliteUsers registry, IWorkspaceStorage storage)
{
    public (WorkspaceMembership Membership, DbConnection Database)? Open(UserId user, WorkspaceId id)
    {
        var membership = registry.FindMembership(user, id);
        return membership is null ? null : (membership, storage.Open(membership.Id));
    }
}
