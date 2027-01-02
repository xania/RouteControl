namespace ServiceHub.Domain;

public readonly record struct UserId(Guid Value);

public sealed record UserProfile(UserId Id, string? DisplayName, string? Email)
{
    public bool IsTranslator { get; init; }
}

public interface IUserProfiles
{
    UserProfile? Find(UserId id);
}
