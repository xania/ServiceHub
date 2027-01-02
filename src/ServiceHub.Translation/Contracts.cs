using System.Collections.Immutable;

namespace ServiceHub.Translation;

public static class TranslationType
{
    public static Guid Id { get; } = new("0b5fdcc6-e0ab-4ecd-8e22-f59e33725a1a");
    public const string Name = "Document translation";
}

public readonly record struct TranslationOwner(Guid UserId, Guid WorkspaceId);

public sealed record TranslationOffer(Guid RequestId, string SourceLanguage, string TargetLanguage, string? Summary);
public sealed record TranslationLanguagePair(string SourceLanguage, string TargetLanguage);

// Host-side lookup of the frozen request associated with an assignment ID.
// Does not expose owner identity, documents, delivery content or discovery text.
public interface ITranslationRequestLanguages
{
    TranslationLanguagePair? FrozenPair(Guid requestId);
}
public sealed record TranslationPublication(Guid RequestId, string Title, string Summary);
public enum TranslationPublishStatus { Published, Unavailable, Conflict }
public sealed record TranslationPublishResult(TranslationPublishStatus Status, TranslationPublication? Event = null);

public interface ITranslationIdentity
{
    TranslationOwner? PersonalWorkspace { get; }
}

public interface ITranslationAssignmentAccess
{
    string WorkflowPath { get; }
    IReadOnlyList<Guid> AwardedRequests();
    bool HasConfirmedAward(Guid requestId);
    bool CanUseDocuments(Guid requestId, TranslationOwner owner);
}

public interface ITranslationAssignmentPublication
{
    TranslationPublishResult Publish(TranslationOffer offer);
}

public interface ITranslationEvents
{
    ValueTask PublishedAsync(TranslationPublication publication);
}

internal sealed record TranslationFile(Guid Id, string Name, ReadOnlyMemory<byte> Content);
internal sealed record TranslationDraft(Guid Revision, string SourceLanguage, string TargetLanguage, string? Summary,
    ImmutableArray<TranslationFile> Files);
internal sealed record TranslationDelivery(Guid Id, ImmutableArray<TranslationFile> Files);
internal sealed record TranslationRequest(TranslationOwner Owner, long Generation, TranslationDraft Draft,
    ImmutableArray<Guid> Shared, bool Closed, bool Accepted, TranslationDelivery? Delivery)
{
    public bool Frozen => !Shared.IsDefaultOrEmpty;
}
