using System.Collections.Frozen;
using ServiceHub.Domain;
using ServiceHub.Storage;
using ServiceHub.TranslatorOnboarding;

namespace ServiceHub.Web;

internal sealed class TranslatorIdentity(SqliteUsers users, string? reviewerIds) : ITranslatorIdentity
{
    private readonly FrozenSet<Guid> reviewers = (reviewerIds ?? "")
        .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
        .Select(Guid.Parse).ToFrozenSet();

    public TranslatorActor? Resolve(HttpContext context) =>
        context.User.Identity?.IsAuthenticated == true &&
        ServiceHubApplication.CurrentUser(context.User) is { } id && users.Find(id) is not null
            ? new(id.Value, reviewers.Contains(id.Value))
            : null;
}

internal sealed class ProfessionalProfiles(SqliteUsers users, ITranslatorEligibility translators) : IUserProfiles
{
    public UserProfile? Find(UserId id) => users.Find(id) is { } profile
        ? profile with { IsTranslator = translators.HasActiveRole(id.Value) }
        : null;
}
