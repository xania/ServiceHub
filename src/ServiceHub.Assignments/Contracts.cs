namespace ServiceHub.Assignments;

public sealed record AssignmentType(Guid AssignmentTypeId, string DisplayName, bool RequiresSourceWorkflow = false)
{
    public bool AllowsDirectResourceDelivery { get; init; }
}

public sealed record CreateAssignmentDraft(Guid AssignmentTypeId, string Title, string Description,
    string? SourceReference = null, string? AttachmentReference = null);

public sealed record DiscoverySummary(string Title, string Summary);

public enum AssignmentState { Draft = 0, Published = 1, Withdrawn = 2, Awarded = 3 }

public sealed record OwnerAssignment(Guid AssignmentId, Guid AssignmentTypeId, string Title,
    string Description, AssignmentState State, bool HasSource = false, bool HasAttachment = false);

public enum AssignmentNoticeKind { Published, Awarded, AwardConfirmed }

public sealed record AssignmentNotice(Guid AssignmentId, Guid AssignmentTypeId, AssignmentNoticeKind Kind);

public sealed record AssignmentInterest(string? SharedContact = null);

public sealed record AssignmentAward(Guid ProviderId, bool ShareSource, bool ShareAttachment,
    string? SharedContact = null);

public sealed record AssignmentHandoff(string? SharedContact);

public enum AssignmentResource { Source, Attachment }

public sealed record AssignmentResourceGrant(Guid AssignmentId, Guid AssignmentTypeId, Guid WorkspaceId,
    Guid OwnerId, Guid ProviderId, AssignmentResource Resource, string OpaqueReference);

public interface IAssignmentResourceAccess
{
    Guid AssignmentTypeId { get; }
    ValueTask<Stream?> OpenReadAsync(AssignmentResourceGrant grant, CancellationToken cancellationToken);
}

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

public sealed record AssignmentSourceContext(Guid AssignmentId, Guid AssignmentTypeId, Guid WorkspaceId,
    Guid OwnerId, string? AttachmentReference);

public interface IAssignmentProviderEligibility
{
    bool IsEligible(Guid userId, Guid workspaceId, Guid assignmentTypeId);

    // Type eligibility controls subscription. An adapter can impose a narrower
    // decision for an individual trusted assignment without changing other hosts.
    bool IsEligible(Guid userId, Guid workspaceId, Guid assignmentTypeId, Guid assignmentId) =>
        IsEligible(userId, workspaceId, assignmentTypeId);

    // Trusted source context comes only from the exact persisted assignment.
    bool IsEligible(Guid userId, AssignmentSourceContext source) =>
        IsEligible(userId, source.WorkspaceId, source.AssignmentTypeId, source.AssignmentId);

    // Direct source delivery mutations require a source-held validation lifetime.
    IDisposable? BeginEligibility(Guid userId, AssignmentSourceContext source) => null;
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
