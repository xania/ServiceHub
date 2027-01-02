namespace ServiceHub.Assignments;

public sealed partial class AssignmentOperations
{
    public IReadOnlyList<AssignmentType>? EligibleSubscriptionTypes(Guid workspace) =>
        AuthorizedUser(workspace) is Guid user
            ? types.All.Where(type => providers.IsEligible(user, workspace, type.AssignmentTypeId)).ToArray()
            : null;

    public IReadOnlyList<Guid>? Subscriptions(Guid workspace) =>
        AuthorizedUser(workspace) is Guid user ? store.Subscriptions(user) : null;

    public AssignmentResult SetSubscription(Guid workspace, Guid type, bool subscribe)
    {
        if (AuthorizedUser(workspace) is not Guid user || !types.Contains(type) ||
            (subscribe && !providers.IsEligible(user, workspace, type)))
            return new(AssignmentOutcome.NotFound);

        store.SetSubscription(user, type, subscribe);
        return new(AssignmentOutcome.Success);
    }

    public IReadOnlyList<AssignmentNotice>? Inbox(Guid workspace) =>
        AuthorizedUser(workspace) is Guid user
            ? store.Inbox(workspace, user).Where(notice => notice.Kind == AssignmentNoticeKind.AwardConfirmed ||
                Eligible(user, workspace, notice.AssignmentTypeId, notice.AssignmentId)).ToArray()
            : null;

    public AssignmentResult ExpressInterest(Guid workspace, Guid assignment, AssignmentInterest interest)
    {
        if (AuthorizedUser(workspace) is not Guid user)
            return new(AssignmentOutcome.NotFound);
        if (!ValidContact(interest.SharedContact))
            return new(AssignmentOutcome.Invalid);
        if (store.OpenType(workspace, assignment) is not Guid type || !Eligible(user, workspace, type, assignment))
            return new(AssignmentOutcome.NotFound);

        using var sourceLease = BeginDirectEligibility(user, workspace, type, assignment);
        if (RequiresDirectSource(type) && sourceLease is null)
            return new(AssignmentOutcome.NotFound);
        return Mutation(store.AddInterest(workspace, assignment, user, interest.SharedContact), assignment);
    }

    public IReadOnlyList<Guid>? ListInterested(Guid workspace, Guid assignment)
    {
        if (AuthorizedUser(workspace) is not Guid owner || store.OpenType(workspace, assignment, owner) is not Guid type)
            return null;

        return store.Interested(workspace, assignment, owner)
            .Where(provider => Eligible(provider, workspace, type, assignment)).ToArray();
    }

    public AssignmentResult Award(Guid workspace, Guid assignment, AssignmentAward award)
    {
        if (AuthorizedUser(workspace) is not Guid owner)
            return new(AssignmentOutcome.NotFound);
        if (award.ProviderId == Guid.Empty || !ValidContact(award.SharedContact))
            return new(AssignmentOutcome.Invalid);
        if (store.OpenType(workspace, assignment, owner) is not Guid type)
            return new(AssignmentOutcome.NotFound);
        if (types.UsesSourceDelivery(type) && !award.ShareAttachment)
            return new(AssignmentOutcome.Invalid);
        if (!Eligible(award.ProviderId, workspace, type, assignment))
            return new(AssignmentOutcome.Conflict);

        using var sourceLease = BeginDirectEligibility(award.ProviderId, workspace, type, assignment);
        if (RequiresDirectSource(type) && sourceLease is null)
            return new(AssignmentOutcome.Conflict);
        return Mutation(store.Award(workspace, assignment, owner, award), assignment);
    }

    public AssignmentResourceGrant? AuthorizeResource(Guid workspace, Guid assignment, AssignmentResource resource)
    {
        if (resource is not (AssignmentResource.Source or AssignmentResource.Attachment) ||
            AuthorizedUser(workspace) is not Guid user)
            return null;

        var grant = store.Resource(workspace, assignment, user, resource);
        return grant is not null && Eligible(user, workspace, grant.AssignmentTypeId, grant.AssignmentId) ? grant : null;
    }

    public AssignmentResult RevokeResources(Guid workspace, Guid assignment) =>
        AuthorizedUser(workspace) is Guid owner &&
        store.ListOwned(workspace, owner).SingleOrDefault(item => item.AssignmentId == assignment) is { } owned &&
        !types.UsesSourceDelivery(owned.AssignmentTypeId) && store.RevokeResources(workspace, assignment, owner)
            ? new(AssignmentOutcome.Success, assignment) : new(AssignmentOutcome.NotFound);

    public AssignmentHandoff? Handoff(Guid workspace, Guid assignment)
    {
        if (AuthorizedUser(workspace) is not Guid user || store.Handoff(workspace, assignment, user) is not { } handoff ||
            !Eligible(handoff.Provider, workspace, handoff.Type, assignment))
            return null;

        return new(handoff.Contact);
    }

    private bool RequiresDirectSource(Guid type) =>
        types.RequiresSourceWorkflow(type) && !types.UsesSourceDelivery(type);

    private bool Eligible(Guid user, Guid workspace, Guid type, Guid assignment, AssignmentSourceContext? source = null) =>
        types.Contains(type) && workspaces.CanAccess(user, workspace) &&
        (RequiresDirectSource(type)
            ? (source ?? store.Source(workspace, type, assignment)) is { } current && providers.IsEligible(user, current)
            : providers.IsEligible(user, workspace, type, assignment));

    private IDisposable? BeginDirectEligibility(Guid user, Guid workspace, Guid type, Guid assignment) =>
        RequiresDirectSource(type) && workspaces.CanAccess(user, workspace) &&
        store.Source(workspace, type, assignment) is { } source ? providers.BeginEligibility(user, source) : null;

    private static bool ValidContact(string? contact) => contact is null || ValidText(contact, 254);

    private static AssignmentResult Mutation(bool applied, Guid assignment) =>
        applied ? new(AssignmentOutcome.Success, assignment) : new(AssignmentOutcome.Conflict);
}
