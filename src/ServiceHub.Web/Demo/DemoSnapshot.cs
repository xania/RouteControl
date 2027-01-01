using System.Collections.Immutable;
using System.Text.Json;
using System.Text.Json.Serialization;
using ServiceHub.Domain;
using ServiceHub.Forms;

namespace ServiceHub.Demo;

internal sealed record FixtureProfile(Guid Id, string Name);
internal sealed record FixtureWorkspace(Guid Id, string Key, string Name, string Note);
internal sealed record FixtureMembership(Guid ProfileId, Guid WorkspaceId, string Role);
internal sealed record FixtureOffer(Guid Id, Guid OwnerId, FreightOfferDraft Details, DateTimeOffset PublishedAt);
internal sealed record FixtureSnapshot(int Version, ImmutableArray<FixtureProfile> Profiles,
    ImmutableArray<FixtureWorkspace> Workspaces, ImmutableArray<FixtureMembership> Memberships,
    ImmutableArray<FixtureOffer> Offers, SampleCatalogFixture? FormsTemplate = null);
internal sealed record SeedWorkspace(string Key, Guid WorkspaceId, Guid AdministratorId);

internal sealed record DemoSnapshot(FixtureSnapshot Fixtures, ImmutableArray<SeedWorkspace> Seeds,
    ImmutableArray<FreightOffer> Offers)
{
    public static DemoSnapshot Read(Stream source)
    {
        var fixtures = JsonSerializer.Deserialize<FixtureSnapshot>(source, new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
            RespectRequiredConstructorParameters = true,
            RespectNullableAnnotations = true,
            AllowDuplicateProperties = false,
            Converters = { new ExplicitOffset() }
        }) ?? throw Invalid();
        if (fixtures.Version != 1 || fixtures.Profiles.IsDefaultOrEmpty || fixtures.Workspaces.Length < 2 ||
            fixtures.Memberships.IsDefaultOrEmpty || fixtures.Offers.IsDefaultOrEmpty)
        {
            throw Invalid();
        }

        var profileIds = new HashSet<Guid>();
        foreach (var profile in fixtures.Profiles)
        {
            if (profile is null || profile.Id == Guid.Empty || !profileIds.Add(profile.Id) || !ValidText(profile.Name, 100))
            {
                throw Invalid();
            }
        }

        var workspaceIds = new HashSet<Guid>();
        var keys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var workspace in fixtures.Workspaces)
        {
            if (workspace is null || workspace.Id == Guid.Empty || !workspaceIds.Add(workspace.Id) ||
                !ValidKey(workspace.Key) || !keys.Add(workspace.Key) ||
                !ValidText(workspace.Name, 100) || !ValidText(workspace.Note, 500))
            {
                throw Invalid();
            }
        }

        var memberships = new HashSet<(Guid ProfileId, Guid WorkspaceId)>();
        var admins = new Dictionary<Guid, Guid>();
        foreach (var member in fixtures.Memberships)
        {
            if (member is null || !profileIds.Contains(member.ProfileId) || !workspaceIds.Contains(member.WorkspaceId) ||
                !memberships.Add((member.ProfileId, member.WorkspaceId)) || member.Role is not ("administrator" or "member"))
            {
                throw Invalid();
            }
            if (member.Role == "administrator")
            {
                admins.TryAdd(member.WorkspaceId, member.ProfileId);
            }
        }

        var seeds = fixtures.Workspaces.Select(workspace => new SeedWorkspace(workspace.Key, workspace.Id,
            admins.TryGetValue(workspace.Id, out var admin) ? admin : throw Invalid())).ToImmutableArray();

        var offerIds = new HashSet<Guid>();
        var offers = ImmutableArray.CreateBuilder<FreightOffer>();
        foreach (var offer in fixtures.Offers)
        {
            if (offer is null || !profileIds.Contains(offer.OwnerId) || !offerIds.Add(offer.Id))
            {
                throw Invalid();
            }
            offers.Add(FreightOffer.Create(new(offer.Id), new(offer.OwnerId), offer.Details, offer.PublishedAt));
        }
        return new(fixtures, seeds, offers.ToImmutable());
    }

    internal static bool ValidKey(string key) =>
        key is { Length: >= 1 and <= 64 } && key[0] is >= 'a' and <= 'z' &&
        key.All(character => character is (>= 'a' and <= 'z') or (>= '0' and <= '9') or '-');

    private static bool ValidText(string text, int limit) =>
        !string.IsNullOrWhiteSpace(text) && text.Length <= limit && !text.Any(char.IsControl);

    private static InvalidDataException Invalid() => new("Invalid version 1 demo snapshot.");

    private sealed class ExplicitOffset : JsonConverter<DateTimeOffset>
    {
        public override DateTimeOffset Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options)
        {
            var text = reader.TokenType == JsonTokenType.String ? reader.GetString() : null;
            if (text is null ||
                !(text.EndsWith('Z') || (text.Length >= 6 && text[^6] is '+' or '-' && text[^3] == ':')) ||
                !reader.TryGetDateTimeOffset(out var timestamp))
            {
                throw new JsonException("Demo timestamps must include an explicit offset.");
            }
            return timestamp;
        }

        public override void Write(Utf8JsonWriter writer, DateTimeOffset value, JsonSerializerOptions options) =>
            writer.WriteStringValue(value);
    }
}
