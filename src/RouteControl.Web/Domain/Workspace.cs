namespace RouteControl.Domain;

internal readonly record struct WorkspaceId(Guid Value)
{
    public override string ToString() => Value.ToString("N");

    public static bool TryParse(string value, out WorkspaceId id)
    {
        var valid = Guid.TryParseExact(value, "N", out var parsed) && parsed != Guid.Empty;
        id = new WorkspaceId(parsed);
        return valid;
    }
}

internal sealed record WorkspaceMembership(WorkspaceId Id, string Name, string Role, bool IsSelected);
