using System.Collections.Immutable;
using System.Globalization;

namespace ServiceHub.Translation;

internal sealed class TranslationOperations(TranslationStore store, ITranslationIdentity identity,
    ITranslationAssignmentAccess assignments)
{
    public IReadOnlyList<Guid>? Owned() => identity.PersonalWorkspace is { } owner ? store.List(owner) : null;

    public TranslationRequest? Owned(Guid id) =>
        identity.PersonalWorkspace is { } owner ? store.Read(id, owner) : null;

    public TranslationRequest? Granted(Guid id) =>
        store.ReadOwner(id) is { } owner && assignments.CanUseDocuments(id, owner) &&
        store.Read(id, owner) is { Frozen: true, Closed: false } request ? request : null;

    public bool Save(Guid id, Guid? previous, TranslationDraft draft)
    {
        if (identity.PersonalWorkspace is not { } owner)
            return false;
        return store.Save(id, owner, previous, draft) || Owned(id)?.Draft.Revision == draft.Revision;
    }

    public TranslationOffer? PrepareOffer(Guid id, Guid revision, ImmutableArray<Guid> shared)
    {
        if (Owned(id) is not { Closed: false } request || request.Draft.Revision != revision ||
            shared.IsDefaultOrEmpty || shared.Any(id => !request.Draft.Files.Any(file => file.Id == id)))
            return null;

        if (!store.Freeze(id, request.Owner, request.Generation, shared) &&
            (Owned(id) is not { Closed: false } current || current.Generation != request.Generation ||
                !current.Shared.SequenceEqual(shared)))
            return null;

        return new(id, request.Draft.SourceLanguage, request.Draft.TargetLanguage, request.Draft.Summary);
    }

    public bool Deliver(Guid id, TranslationDelivery delivery) =>
        Granted(id) is { } request &&
        (store.Deliver(id, request.Owner, delivery) || Granted(id)?.Delivery?.Id == delivery.Id);

    public bool Accept(Guid id) =>
        Owned(id) is { Delivery: not null } request &&
        (request.Accepted || store.Close(id, request.Owner, accept: true) || Owned(id)?.Accepted == true);

    public bool WithdrawAccess(Guid id) =>
        Owned(id) is { Frozen: true } request && assignments.HasConfirmedAward(id) &&
        (request.Closed || store.Close(id, request.Owner, accept: false) || Owned(id)?.Closed == true);

    public static string? Language(string value)
    {
        if (value.Length is < 2 or > 35)
            return null;
        return CultureInfo.GetCultures(CultureTypes.NeutralCultures | CultureTypes.SpecificCultures)
            .FirstOrDefault(culture => string.Equals(culture.Name, value, StringComparison.OrdinalIgnoreCase))?.Name;
    }
}
