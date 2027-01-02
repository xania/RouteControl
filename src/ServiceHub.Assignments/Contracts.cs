namespace ServiceHub.Assignments;

public sealed record AssignmentType(Guid AssignmentTypeId, string DisplayName);

public sealed record CreateAssignmentDraft(Guid AssignmentTypeId, string Title, string Description,
    string? SourceReference = null, string? AttachmentReference = null);

public sealed record DiscoverySummary(string Title, string Summary);

public enum AssignmentState { Draft = 0, Published = 1, Withdrawn = 2 }

public sealed record OwnerAssignment(Guid AssignmentId, Guid AssignmentTypeId, string Title,
    string Description, AssignmentState State);

public sealed record AssignmentListing(Guid AssignmentId, Guid AssignmentTypeId, string Title, string Summary);

public sealed record AssignmentPublished(Guid AssignmentId, Guid AssignmentTypeId, string Title, string Summary);

public enum AssignmentOutcome { Success, Invalid, NotFound, Conflict }

public sealed record AssignmentResult(AssignmentOutcome Outcome, Guid? AssignmentId = null,
    AssignmentPublished? Published = null);

public interface IAssignmentActor
{
    Guid? UserId { get; }
}

public interface IAssignmentWorkspaceAccess
{
    bool CanAccess(Guid userId, Guid workspaceId);
}

public interface IAssignmentProviderEligibility
{
    bool IsEligible(Guid userId, Guid workspaceId, Guid assignmentTypeId);
}

// Intended for a host adapter after Assignments has authorized a specific resource request.
// Discovery and publication do not resolve attachments.
public interface IAssignmentAttachmentAccess
{
    ValueTask<Stream?> OpenReadAsync(Guid assignmentTypeId, string opaqueReference, CancellationToken cancellationToken);
}

public interface IAssignmentPublishedHandler
{
    ValueTask HandleAsync(AssignmentPublished publication);
}

public interface IAssignmentPublisher
{
    ValueTask PublishAsync(AssignmentPublished publication);
}
