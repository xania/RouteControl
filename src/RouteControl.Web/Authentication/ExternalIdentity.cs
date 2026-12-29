using RouteControl.Domain;

namespace RouteControl.Authentication;

public sealed record ExternalIdentity(string Issuer, string Subject);

public sealed record ExternalProfile(string? DisplayName, string? Email);

public interface IExternalSignIns
{
    UserId GetOrCreate(ExternalIdentity identity, ExternalProfile profile);
}
