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
    internal bool RequiresSourceWorkflow(Guid id) => types.TryGetValue(id, out var type) && type.RequiresSourceWorkflow;
    internal bool UsesSourceDelivery(Guid id) => types.TryGetValue(id, out var type) &&
        type.RequiresSourceWorkflow && !type.AllowsDirectResourceDelivery;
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

        if (types.RequiresSourceWorkflow(draft.AssignmentTypeId) || !ValidDraft(draft))
            return new(AssignmentOutcome.Invalid);

        var id = Guid.NewGuid();
        store.Insert(id, workspaceId, owner, draft);
        return new(AssignmentOutcome.Success, id);
    }

    public AssignmentResult PublishSource(Guid workspaceId, Guid id, CreateAssignmentDraft draft, DiscoverySummary summary)
    {
        if (AuthorizedUser(workspaceId) is not Guid owner)
            return new(AssignmentOutcome.NotFound);
        if (id == Guid.Empty || !types.RequiresSourceWorkflow(draft.AssignmentTypeId) || !ValidDraft(draft) ||
            draft.AttachmentReference is null || !ValidSummary(summary))
            return new(AssignmentOutcome.Invalid);

        using var publication = store.BeginPublication();
        if (!publication.EnsureSourceDraft(id, workspaceId, owner, draft, !types.UsesSourceDelivery(draft.AssignmentTypeId)))
            return new(AssignmentOutcome.Conflict);
        var result = Publish(publication, workspaceId, owner, id, summary);
        publication.Commit();
        return result;
    }

    private bool ValidDraft(CreateAssignmentDraft draft) =>
        types.Contains(draft.AssignmentTypeId) && ValidText(draft.Title, 120) &&
        ValidText(draft.Description, 2000) && draft.SourceReference is not { Length: > 1024 } &&
        draft.AttachmentReference is not { Length: > 1024 };

    private static bool ValidSummary(DiscoverySummary summary) =>
        ValidText(summary.Title, 120) && ValidText(summary.Summary, 500);

    public AssignmentResult Publish(Guid workspaceId, Guid assignmentId, DiscoverySummary summary)
    {
        if (AuthorizedUser(workspaceId) is not Guid owner)
            return new(AssignmentOutcome.NotFound);
        if (!ValidSummary(summary))
            return new(AssignmentOutcome.Invalid);

        using var publication = store.BeginPublication();
        var result = Publish(publication, workspaceId, owner, assignmentId, summary);
        publication.Commit();
        return result;
    }

    private AssignmentResult Publish(AssignmentStore.PublicationTransaction publication, Guid workspaceId,
        Guid owner, Guid assignmentId, DiscoverySummary summary)
    {
        var result = publication.Publish(workspaceId, owner, assignmentId, summary);
        if (result.Published is { } published)
        {
            var source = RequiresDirectSource(published.AssignmentTypeId)
                ? publication.Source(workspaceId, published.AssignmentTypeId, assignmentId) : null;
            var recipients = publication.Subscribers(published.AssignmentTypeId)
                .Where(provider => provider != owner && Eligible(provider, workspaceId, published.AssignmentTypeId, assignmentId, source))
                .ToArray();
            publication.AddNotices(assignmentId, recipients);
        }
        return result;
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

        return store.ListPublished(workspaceId, user)
            .Where(listing => Eligible(user, workspaceId, listing.AssignmentTypeId, listing.AssignmentId)).ToArray();
    }

    private Guid? AuthorizedUser(Guid workspaceId) =>
        workspaceId != Guid.Empty && actor.UserId is Guid user && user != Guid.Empty &&
        workspaces.CanAccess(user, workspaceId) ? user : null;

    internal static bool ValidText(string? value, int maxLength) =>
        !string.IsNullOrWhiteSpace(value) && value.Length <= maxLength;
}
