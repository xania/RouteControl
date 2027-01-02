using System.Collections.Immutable;
using System.Security.Claims;
using ServiceHub.Domain;
using ServiceHub.Forms;

namespace ServiceHub.Web;

internal sealed class ServiceHubFormsAccess(IUserProfiles users, string? administrators) : IFormsAccess
{
    private readonly ImmutableHashSet<Guid> catalogAdministrators = (administrators ?? "")
        .Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
        .Select(Guid.Parse).ToImmutableHashSet();

    public Guid? AuthenticatedUser(ClaimsPrincipal principal) =>
        principal.Identity?.IsAuthenticated == true && ServiceHubApplication.CurrentUser(principal) is { } user &&
        users.Find(user) is not null ? user.Value : null;

    // The verified internal profile ID names its personal workspace in the Forms store.
    // Shared workspace selection and membership cannot change that binding.
    public Guid? PersonalWorkspace(Guid userId) => userId;

    public bool MayManageCatalog(ClaimsPrincipal principal, Guid userId) => catalogAdministrators.Contains(userId);
}
