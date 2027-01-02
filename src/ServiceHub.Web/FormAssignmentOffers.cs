using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Antiforgery;
using ServiceHub.Assignments;
using ServiceHub.Domain;
using ServiceHub.Forms;
using ServiceHub.Storage;

namespace ServiceHub.Web;

internal static class FormAssignmentOffers
{
    public static void Map(WebApplication app)
    {

        var offers = app.MapGroup("/forms/instances/{id:guid}/offer").RequireAuthorization();
        offers.AddEndpointFilter(async (context, next) =>
        {
            var http = context.HttpContext;
            http.Response.Headers.CacheControl = "no-store";
            http.Response.Headers["Referrer-Policy"] = "no-referrer";
            return await next(context);
        });
        offers.MapGet("", Page);
        offers.MapPost("", Publish);
    }

    private static IResult Page(Guid id, HttpContext http, FormsPublication forms, SqliteUsers users,
        IAssignmentActor actor, IAntiforgery antiforgery)
    {
        if (actor.UserId is not { } owner || forms.Inspect(http.User, id) is not { } resource)
            return Results.NotFound();

        var workspaces = string.Concat(users.ListWorkspaces(new UserId(owner)).Select(membership =>
            $"""<option value="{membership.Id.Value:D}">{Encode(membership.Name)}</option>"""));
        var tokens = antiforgery.GetAndStoreTokens(http);
        return ServiceHubApplication.Page("Offer as assignment", $"""
            <p>Eligible workspace providers can see the title and summary. Leave out personal information,
            form content, and download links.</p>
            <form method="post" action="/forms/instances/{id:D}/offer">
              <input type="hidden" name="{Encode(tokens.FormFieldName)}" value="{Encode(tokens.RequestToken)}">
              <input type="hidden" name="revision" value="{Encode(resource.Revision)}">
              <label>Workspace <select name="workspace" required>{workspaces}</select></label>
              <label>Public title <input name="title" maxlength="120" required></label>
              <label>Public summary <textarea name="summary" maxlength="500" required></textarea></label>
              <label><input type="checkbox" name="pdf" required> Select this saved PDF for sharing if I grant access when awarding</label>
              <button>Publish assignment offer</button>
            </form>
            """);
    }

    private static async Task<IResult> Publish(Guid id, HttpContext http, FormsPublication forms,
        AssignmentOperations assignments, IAssignmentPublisher publisher, IAntiforgery antiforgery, IAssignmentWorkspaceAccess workspaces, IAssignmentActor actor)
    {
        if (!http.Request.HasFormContentType || !await antiforgery.IsRequestValidAsync(http))
            return Results.BadRequest();
        var input = await http.Request.ReadFormAsync(http.RequestAborted);
        if (input["pdf"] != "on" || !Guid.TryParse(input["workspace"], out var workspace))
            return Results.BadRequest();
        if (workspace == TranslationHost.Marketplace || actor.UserId is not Guid user || !workspaces.CanAccess(user, workspace))
            return Results.NotFound();
        var result = PublishApprovedRevision(http, forms, assignments, id, input, workspace);
        if (result.Published is { } publication)
            await publisher.PublishAsync(publication);
        return result.Outcome switch
        {
            AssignmentOutcome.Success => Results.LocalRedirect($"/workspaces/{workspace:D}/assignments"),
            AssignmentOutcome.Conflict => Results.Conflict(
                "The saved form changed or already has an offer. Review the saved form and its assignment."),
            AssignmentOutcome.Invalid => Results.BadRequest(),
            _ => Results.NotFound()
        };
    }

    private static AssignmentResult PublishApprovedRevision(HttpContext http, FormsPublication forms,
        AssignmentOperations assignments, Guid id, IFormCollection input, Guid workspace)
    {
        using var authorization = forms.BeginOffer(http.User, id);
        if (authorization is null)
            return new(AssignmentOutcome.NotFound);
        var resource = authorization.Resource;
        if (input["revision"] != resource.Revision)
            return new(AssignmentOutcome.Conflict);
        var summary = new DiscoverySummary(input["title"].ToString().Trim(), input["summary"].ToString().Trim());
        return assignments.PublishSource(workspace, resource.PublicationId,
            new(resource.TemplateId, summary.Title, summary.Summary, AttachmentReference: $"{id:N}{resource.Revision}"), summary);

    }

    private static string Encode(string? value) => HtmlEncoder.Default.Encode(value ?? "");

    internal sealed class PdfAccess(FormsPublication forms, IAssignmentWorkspaceAccess workspaces)
        : IAssignmentResourceAccess
    {
        public Guid AssignmentTypeId => FormsPublication.SyntheticTemplateId;

        public ValueTask<Stream?> OpenReadAsync(AssignmentResourceGrant grant, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var reference = grant.OpaqueReference.AsSpan();
            var stream = grant.Resource == AssignmentResource.Attachment && reference.Length == 64 &&
                Guid.TryParseExact(reference[..32], "N", out var instance) &&
                grant.WorkspaceId != TranslationHost.Marketplace &&
                workspaces.CanAccess(grant.OwnerId, grant.WorkspaceId)
                ? forms.OpenPdf(grant.OwnerId, instance, grant.AssignmentTypeId, grant.AssignmentId,
                    reference[32..].ToString()) : null;
            return ValueTask.FromResult(stream);
        }
    }
}
