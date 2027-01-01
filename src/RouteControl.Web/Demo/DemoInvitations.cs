using RouteControl.Storage;
using RouteControl.Web;

namespace RouteControl.Demo;

internal static class DemoInvitations
{
    public static void RequireInteractiveDelivery(bool inputRedirected, bool outputRedirected, string? ci, string? githubActions)
    {
        if (inputRedirected || outputRedirected || ci is not null || githubActions is not null)
        {
            throw new InvalidOperationException("Invitation delivery requires an interactive local admin terminal.");
        }
    }

    public static Uri Create(DemoRoot root, string seedKey, Uri origin)
    {
        var generation = root.Published;
        var seeds = generation.ReadReady();
        var seed = seeds.SingleOrDefault(seed => seed.Key == seedKey)
            ?? throw new InvalidOperationException("Unknown demo workspace key.");

        var token = InvitationToken.Create();
        var invitation = new PendingInvitation(Guid.NewGuid().ToString("N"), "demo-invitation@routecontrol.invalid",
            DateTimeOffset.UtcNow.Add(InvitationToken.Lifetime).ToUnixTimeSeconds());
        var users = new SqliteUsers(generation.Central);
        if (!users.CreateInvitation(new(seed.AdministratorId), new(seed.WorkspaceId), invitation,
            InvitationToken.Digest(token)))
        {
            throw new InvalidOperationException("The demo workspace administrator is unavailable.");
        }
        return InvitationToken.Link(origin, token);
    }
}
