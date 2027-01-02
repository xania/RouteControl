using System.Data.Common;
using ServiceHub.Domain;

namespace ServiceHub.Storage;

internal sealed class WorkspaceAccess(SqliteUsers registry, IWorkspaceStorage storage)
{
    public (WorkspaceMembership Membership, DbConnection Database)? Open(UserId user, WorkspaceId id)
        => Open(user, id, _ => true);

    public DbConnection? OpenForPlanning(UserId user, WorkspaceId id, IPlanningEntitlement entitlement) =>
        Open(user, id, membership => entitlement.Allows(user, membership.Id))?.Database;

    private (WorkspaceMembership Membership, DbConnection Database)? Open(
        UserId user, WorkspaceId id, Func<WorkspaceMembership, bool> allows)
    {
        var membership = registry.FindMembership(user, id);
        return membership is null || !allows(membership) ? null : (membership, storage.Open(membership.Id));
    }
}

internal interface IPlanningEntitlement
{
    bool Allows(UserId user, WorkspaceId workspace);
}

internal sealed class DenyPlanningEntitlement : IPlanningEntitlement
{
    public bool Allows(UserId user, WorkspaceId workspace) => false;
}
