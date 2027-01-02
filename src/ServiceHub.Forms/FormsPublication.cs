using System.Security.Claims;
using Microsoft.Data.Sqlite;

namespace ServiceHub.Forms;

public sealed record FormPublicationResource(Guid TemplateId, Guid PublicationId, string Revision);

public sealed class FormOfferAuthorization : IDisposable
{
    private readonly SqliteConnection connection;
    private readonly SqliteTransaction transaction;

    internal FormOfferAuthorization(FormPublicationResource resource, SqliteConnection connection,
        SqliteTransaction transaction)
    {
        Resource = resource;
        this.connection = connection;
        this.transaction = transaction;
    }

    public FormPublicationResource Resource { get; }

    public void Dispose()
    {
        try { transaction.Dispose(); }
        finally { connection.Dispose(); }
    }
}

// The host supplies the authenticated owner for offers, and the authorized owner
// and selected revision from its resource grant when opening a PDF.
public sealed class FormsPublication
{
    public static Guid SyntheticTemplateId { get; } = new("753c447c-9c96-41c7-b49d-ad4e4317c68f");
    public const string SyntheticTemplateName = "Synthetic sample record";

    private readonly FormsStore store;
    private readonly IFormsAccess access;

    internal FormsPublication(FormsStore store, IFormsAccess access)
    {
        this.store = store;
        this.access = access;
    }

    public bool IsAvailable(Guid template) =>
        template == SyntheticTemplateId && store.Catalog(false, template).SingleOrDefault()?.AssignmentEligible == true;

    public FormPublicationResource? Inspect(ClaimsPrincipal principal, Guid instance)
    {
        return ResolveOwner(principal) is { } owner && store.FindPublication(owner, instance) is { } saved
            ? new(SyntheticTemplateId, saved.PublicationId, saved.Revision) : null;
    }

    // Keep the source revision and catalog eligibility stable through the host's
    // synchronous publication commit. The host disposes this before dispatching events.
    public FormOfferAuthorization? BeginOffer(ClaimsPrincipal principal, Guid instance) =>
        ResolveOwner(principal) is { } owner ? store.BeginOffer(owner, instance) : null;

    private Owner? ResolveOwner(ClaimsPrincipal principal) =>
        access.AuthenticatedUser(principal) is { } user && access.PersonalWorkspace(user) is { } workspace
            ? new(user, workspace) : null;

    public bool IsCurrent(Guid owner, Guid instance, Guid template, Guid publicationId, string revision) =>
        template == SyntheticTemplateId && access.PersonalWorkspace(owner) is { } workspace &&
        store.FindPublication(new(owner, workspace), instance) is { } saved &&
        saved.PublicationId == publicationId && saved.Revision == revision;

    // The caller holds this source validation through its assignment mutation.
    // Lock order is Forms then Assignments, exactly as in source publication.
    public FormOfferAuthorization? BeginCurrent(Guid owner, Guid instance, Guid template, Guid publicationId, string revision)
    {
        if (template != SyntheticTemplateId || access.PersonalWorkspace(owner) is not { } workspace)
            return null;
        var authorization = store.BeginOffer(new(owner, workspace), instance);
        if (authorization is not null && authorization.Resource.PublicationId == publicationId &&
            authorization.Resource.Revision == revision)
            return authorization;
        authorization?.Dispose();
        return null;
    }

    public Stream? OpenPdf(Guid owner, Guid instance, Guid template, Guid publicationId, string revision)
    {
        if (template != SyntheticTemplateId || access.PersonalWorkspace(owner) is not { } workspace ||
            store.FindPublication(new(owner, workspace), instance) is not { } saved ||
            saved.PublicationId != publicationId || saved.Revision != revision)
            return null;

        return new MemoryStream(PdfDocument.SinglePage(SampleDefinition.PageContent(saved.Version, saved.Input)),
            writable: false);
    }
}

internal sealed partial class FormsStore
{
    public bool CanOffer(Guid template, int version) =>
        template == FormsPublication.SyntheticTemplateId &&
        Catalog(false, template).SingleOrDefault() is { AssignmentEligible: true } current &&
        current.Version == version;

    public (int Version, SampleInput Input, Guid PublicationId, string Revision)? FindPublication(Owner owner, Guid instance)
    {
        using var connection = Open();
        return FindPublication(connection, null, owner, instance);
    }

    public FormOfferAuthorization? BeginOffer(Owner owner, Guid instance)
    {
        var connection = Open();
        try
        {
            var transaction = connection.BeginTransaction(deferred: false);
            if (FindPublication(connection, transaction, owner, instance) is { } saved)
                return new(new(FormsPublication.SyntheticTemplateId, saved.PublicationId, saved.Revision),
                    connection, transaction);
            connection.Dispose();
            return null;
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }

    private static (int Version, SampleInput Input, Guid PublicationId, string Revision)? FindPublication(
        SqliteConnection connection, SqliteTransaction? transaction, Owner owner, Guid instance)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT i.version, i.label, i.reference, r.publication_id, r.revision
            FROM instances i
            JOIN templates t ON t.id = i.template_id
            JOIN publication_revisions r ON r.instance_id = i.id
            WHERE i.id = $id AND i.owner_id = $owner AND i.workspace_id = $workspace
                AND t.id = $template AND t.active = 1 AND t.assignment_eligible = 1 AND t.version = i.version
            """;
        BindOwner(command, owner);
        command.Parameters.AddWithValue("$id", instance.ToString("D"));
        command.Parameters.AddWithValue("$template", FormsPublication.SyntheticTemplateId.ToString("D"));
        using var rows = command.ExecuteReader();
        return rows.Read()
            ? (rows.GetInt32(0), new(rows.GetString(1), rows.GetString(2)), Guid.ParseExact(rows.GetString(3), "N"),
                rows.GetString(4))
            : null;
    }
}
