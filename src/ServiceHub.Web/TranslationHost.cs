using System.Collections.Immutable;
using ServiceHub.Forms;
using ServiceHub.Assignments;
using ServiceHub.Domain;
using ServiceHub.Storage;
using ServiceHub.Translation;
using ServiceHub.TranslatorOnboarding;

namespace ServiceHub.Web;

internal static class TranslationHost
{
    // The marketplace scope is shared. Private translation workspaces are keyed by their owner.
    internal static Guid Marketplace { get; } = new("358c44a3-77df-4751-b425-4d143d400c82");

    public static void AddTranslationWorkflow(this IServiceCollection services, string directory,
        string centralDatabase, string formsDatabase, bool enableForms, string? formProviders, params string[] excludedDirectories)
    {
        var assignments = Path.Combine(directory, "assignments");
        var documents = Path.Combine(directory, "documents");
        var assignmentDatabase = AssignmentModule.DatabasePath(assignments);
        var translationDatabase = TranslationModule.DatabasePath(documents);
        SqliteStoragePaths.RequireSeparate(assignmentDatabase, translationDatabase);
        var databaseFiles = SqliteStoragePaths.DatabaseFiles(assignmentDatabase)
            .Concat(SqliteStoragePaths.DatabaseFiles(translationDatabase)).ToArray();
        var protectedDirectories = excludedDirectories.Append(Path.GetDirectoryName(formsDatabase)!);
        var protectedFiles = SqliteStoragePaths.DatabaseFiles(centralDatabase)
            .Concat(SqliteStoragePaths.DatabaseFiles(formsDatabase));
        if (protectedDirectories.Any(excluded => SqliteStoragePaths.OverlapsDirectory(excluded, directory) ||
            databaseFiles.Any(file => SqliteStoragePaths.OverlapsDirectory(excluded, file))) ||
            protectedFiles.Any(file => SqliteStoragePaths.OverlapsDirectory(directory, file)))
            throw new InvalidOperationException("Translation storage must be separate and private.");
        foreach (var database in new[] { assignmentDatabase, translationDatabase })
        {
            SqliteStoragePaths.RequireSeparate(centralDatabase, database);
            SqliteStoragePaths.RequireSeparate(formsDatabase, database);
        }

        services.AddHttpContextAccessor();
        services.AddScoped<TranslationActor>();
        services.AddScoped<ITranslationIdentity>(services => services.GetRequiredService<TranslationActor>());
        services.AddScoped<IAssignmentActor>(services => services.GetRequiredService<TranslationActor>());
        services.AddScoped<IAssignmentWorkspaceAccess>(services => new TranslationMarketplaceAccess(services.GetRequiredService<SqliteUsers>(), enableForms));
        var providers = enableForms ? (formProviders ?? "").Split(',', StringSplitOptions.TrimEntries |
            StringSplitOptions.RemoveEmptyEntries).Select(Guid.Parse).ToImmutableHashSet() : ImmutableHashSet<Guid>.Empty;
        services.AddScoped<IAssignmentProviderEligibility>(services => new TranslationRole(
            services.GetRequiredService<ITranslatorEligibility>(), services.GetRequiredService<ITranslationRequestLanguages>(),
            services.GetRequiredService<FormsPublication>(), services.GetRequiredService<SqliteUsers>(), providers, enableForms));
        if (enableForms)
            services.AddScoped<IAssignmentResourceAccess, FormAssignmentOffers.PdfAccess>();
        services.AddScoped<ITranslationAssignmentAccess, TranslationAssignmentAccess>();
        services.AddScoped<ITranslationAssignmentPublication, TranslationAssignmentPublication>();
        services.AddScoped<ITranslationEvents, TranslationEvents>();
        AssignmentType translation = new(TranslationType.Id, TranslationType.Name, RequiresSourceWorkflow: true);
        services.AddAssignments(assignments, enableForms
            ? [translation, new(FormsPublication.SyntheticTemplateId, FormsPublication.SyntheticTemplateName,
                RequiresSourceWorkflow: true) { AllowsDirectResourceDelivery = true }]
            : [translation]);
        services.AddTranslation(documents);
    }
}

internal sealed class TranslationActor(IHttpContextAccessor contexts, SqliteUsers users)
    : ITranslationIdentity, IAssignmentActor
{
    public Guid? UserId =>
        contexts.HttpContext is { } context && ServiceHubApplication.CurrentUser(context.User) is { } id &&
        users.Find(id) is not null ? id.Value : null;

    public TranslationOwner? PersonalWorkspace => UserId is Guid id ? new(id, id) : null;
}

internal sealed class TranslationMarketplaceAccess(SqliteUsers users, bool enableForms) : IAssignmentWorkspaceAccess
{
    public bool CanAccess(Guid userId, Guid workspaceId) =>
        workspaceId == TranslationHost.Marketplace ? users.Find(new UserId(userId)) is not null :
            enableForms && users.FindMembership(new UserId(userId), new WorkspaceId(workspaceId)) is not null;
}

internal sealed class TranslationRole(ITranslatorEligibility eligibility, ITranslationRequestLanguages requests,
    FormsPublication forms, SqliteUsers users, ImmutableHashSet<Guid> formProviders, bool enableForms)
    : IAssignmentProviderEligibility
{
    public bool IsEligible(Guid userId, Guid workspaceId, Guid assignmentTypeId) =>
        workspaceId == TranslationHost.Marketplace
            ? assignmentTypeId == TranslationType.Id && eligibility.HasActiveRole(userId)
            : enableForms && formProviders.Contains(userId) && forms.IsAvailable(assignmentTypeId);

    public bool IsEligible(Guid userId, Guid workspaceId, Guid assignmentTypeId, Guid assignmentId) =>
        workspaceId == TranslationHost.Marketplace
            ? assignmentTypeId == TranslationType.Id && requests.FrozenPair(assignmentId) is { } pair &&
                eligibility.IsEligible(userId, pair.SourceLanguage, pair.TargetLanguage)
            : false;

    public bool IsEligible(Guid userId, AssignmentSourceContext source) =>
        FormSource(userId, source, out var instance, out var revision) &&
        forms.IsCurrent(source.OwnerId, instance, source.AssignmentTypeId, source.AssignmentId, revision);

    public IDisposable? BeginEligibility(Guid userId, AssignmentSourceContext source) =>
        FormSource(userId, source, out var instance, out var revision)
            ? forms.BeginCurrent(source.OwnerId, instance, source.AssignmentTypeId, source.AssignmentId, revision) : null;

    private bool FormSource(Guid userId, AssignmentSourceContext source, out Guid instance, out string revision)
    {
        instance = Guid.Empty;
        revision = "";
        if (source.WorkspaceId == TranslationHost.Marketplace || !IsEligible(userId, source.WorkspaceId, source.AssignmentTypeId) ||
            users.FindMembership(new UserId(source.OwnerId), new WorkspaceId(source.WorkspaceId)) is null ||
            source.AttachmentReference is not { Length: 64 } reference ||
            !Guid.TryParseExact(reference.AsSpan(0, 32), "N", out instance))
            return false;
        revision = reference[32..];
        return true;
    }
}

internal sealed class TranslationAssignmentAccess(AssignmentOperations operations, IHttpContextAccessor contexts)
    : ITranslationAssignmentAccess
{
    public string WorkflowPath => $"{contexts.HttpContext?.Request.PathBase}/workspaces/{TranslationHost.Marketplace:D}/assignments";

    public IReadOnlyList<Guid> AwardedRequests() =>
        operations.Inbox(TranslationHost.Marketplace)?.Where(notice =>
            notice.AssignmentTypeId == TranslationType.Id && notice.Kind == AssignmentNoticeKind.Awarded)
            .Select(notice => notice.AssignmentId).ToArray() ?? [];

    public bool HasConfirmedAward(Guid requestId) =>
        operations.Inbox(TranslationHost.Marketplace)?.Any(notice => notice.AssignmentId == requestId &&
            notice.AssignmentTypeId == TranslationType.Id && notice.Kind == AssignmentNoticeKind.AwardConfirmed) == true;

    public bool CanUseDocuments(Guid requestId, TranslationOwner owner) =>
        operations.AuthorizeResource(TranslationHost.Marketplace, requestId, AssignmentResource.Attachment) is { } grant &&
        grant.AssignmentTypeId == TranslationType.Id && grant.OwnerId == owner.UserId &&
        owner.WorkspaceId == owner.UserId && grant.OpaqueReference == requestId.ToString("D");
}

internal sealed class TranslationAssignmentPublication(AssignmentOperations operations) : ITranslationAssignmentPublication
{
    public TranslationPublishResult Publish(TranslationOffer offer)
    {
        var title = TranslationType.Name;
        var languagePair = $"{offer.SourceLanguage} to {offer.TargetLanguage}";
        var summary = offer.Summary is null ? languagePair : $"{languagePair}. {offer.Summary}";
        var result = operations.PublishSource(TranslationHost.Marketplace, offer.RequestId,
            new(TranslationType.Id, title, languagePair, AttachmentReference: offer.RequestId.ToString("D")),
            new(title, summary));
        return new(result.Outcome switch
        {
            AssignmentOutcome.Success => TranslationPublishStatus.Published,
            AssignmentOutcome.Conflict => TranslationPublishStatus.Conflict,
            _ => TranslationPublishStatus.Unavailable
        }, result.Published is { } publication ? new(publication.AssignmentId, publication.Title, publication.Summary) : null);
    }
}

internal sealed class TranslationEvents(IAssignmentPublisher publisher) : ITranslationEvents
{
    public ValueTask PublishedAsync(TranslationPublication publication) =>
        publisher.PublishAsync(new(publication.RequestId, TranslationType.Id, publication.Title, publication.Summary));
}
