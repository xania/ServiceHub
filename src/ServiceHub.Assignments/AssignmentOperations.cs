using System.Collections.Immutable;

namespace ServiceHub.Assignments;

public sealed class AssignmentTypes
{
    private readonly ImmutableDictionary<Guid, AssignmentType> types;

    internal AssignmentTypes(IEnumerable<AssignmentType> descriptors)
    {
        types = descriptors.ToImmutableDictionary(type => type.AssignmentTypeId);
        if (types.Values.Any(type => type.AssignmentTypeId == Guid.Empty ||
            !AssignmentOperations.ValidText(type.DisplayName, 120)))
        {
            throw new ArgumentException("Each source must register a nonempty type ID and display name.", nameof(descriptors));
        }
    }

    public IEnumerable<AssignmentType> All => types.Values;
    internal bool Contains(Guid id) => types.ContainsKey(id);
    internal bool AllowsDraft(Guid id) => types.TryGetValue(id, out var type) && !type.RequiresSource;
}

public sealed partial class AssignmentOperations
{
    private readonly AssignmentStore store;
    private readonly AssignmentTypes types;
    private readonly IAssignmentActor actor;
    private readonly IAssignmentWorkspaceAccess workspaces;
    private readonly IAssignmentProviderEligibility providers;

    internal AssignmentOperations(AssignmentStore store, AssignmentTypes types, IAssignmentActor actor,
        IAssignmentWorkspaceAccess workspaces, IAssignmentProviderEligibility providers)
    {
        this.store = store;
        this.types = types;
        this.actor = actor;
        this.workspaces = workspaces;
        this.providers = providers;
    }

    public AssignmentResult CreateDraft(Guid workspaceId, CreateAssignmentDraft draft)
    {
        if (AuthorizedUser(workspaceId) is not Guid owner)
            return new(AssignmentOutcome.NotFound);

        if (!types.AllowsDraft(draft.AssignmentTypeId) || !ValidText(draft.Title, 120) ||
            !ValidText(draft.Description, 2000) || draft.SourceReference is { Length: > 1024 } ||
            draft.AttachmentReference is { Length: > 1024 })
            return new(AssignmentOutcome.Invalid);

        var id = Guid.NewGuid();
        store.Insert(id, workspaceId, owner, draft);
        return new(AssignmentOutcome.Success, id);
    }

    public AssignmentResult Publish(Guid workspaceId, Guid assignmentId, DiscoverySummary summary)
    {
        if (AuthorizedUser(workspaceId) is not Guid owner)
            return new(AssignmentOutcome.NotFound);

        if (!ValidText(summary.Title, 120) || !ValidText(summary.Summary, 500))
            return new(AssignmentOutcome.Invalid);

        using var publication = store.BeginPublication();
        var result = publication.Publish(workspaceId, owner, assignmentId, summary);
        CompletePublication(publication, result, workspaceId, owner);
        return result;
    }

    public AssignmentResult PublishSource(Guid workspaceId, Guid publicationId, Guid typeId,
        DiscoverySummary summary, string attachmentReference)
    {
        if (AuthorizedUser(workspaceId) is not Guid owner)
            return new(AssignmentOutcome.NotFound);
        if (publicationId == Guid.Empty || !types.Contains(typeId) ||
            !ValidText(summary.Title, 120) || !ValidText(summary.Summary, 500) ||
            !ValidText(attachmentReference, 1024))
            return new(AssignmentOutcome.Invalid);

        using var publication = store.BeginPublication();
        var result = publication.InsertPublished(workspaceId, owner, publicationId, typeId, summary, attachmentReference);
        CompletePublication(publication, result, workspaceId, owner);
        return result;
    }

    private void CompletePublication(AssignmentStore.PublicationTransaction publication, AssignmentResult result,
        Guid workspaceId, Guid owner)
    {
        if (result.Published is { } published)
        {
            var recipients = publication.Subscribers(published.AssignmentTypeId)
                .Where(provider => provider != owner && Eligible(provider, workspaceId, published.AssignmentTypeId))
                .ToArray();
            publication.AddNotices(published.AssignmentId, recipients);
        }
        publication.Commit();
    }

    public AssignmentResult Withdraw(Guid workspaceId, Guid assignmentId) =>
        AuthorizedUser(workspaceId) is Guid owner
            ? store.Withdraw(workspaceId, owner, assignmentId)
            : new(AssignmentOutcome.NotFound);

    public IReadOnlyList<OwnerAssignment>? ListOwned(Guid workspaceId) =>
        AuthorizedUser(workspaceId) is Guid owner ? store.ListOwned(workspaceId, owner) : null;

    public IReadOnlyList<AssignmentListing>? Discover(Guid workspaceId)
    {
        if (AuthorizedUser(workspaceId) is not Guid user)
            return null;

        var eligibleTypes = types.All
            .Where(type => providers.IsEligible(user, workspaceId, type.AssignmentTypeId))
            .Select(type => type.AssignmentTypeId)
            .ToHashSet();
        return store.ListPublished(workspaceId, user)
            .Where(listing => eligibleTypes.Contains(listing.AssignmentTypeId)).ToArray();
    }

    private Guid? AuthorizedUser(Guid workspaceId) =>
        workspaceId != Guid.Empty && actor.UserId is Guid user && user != Guid.Empty &&
        workspaces.CanAccess(user, workspaceId) ? user : null;

    internal static bool ValidText(string? value, int maxLength) =>
        !string.IsNullOrWhiteSpace(value) && value.Length <= maxLength;
}
