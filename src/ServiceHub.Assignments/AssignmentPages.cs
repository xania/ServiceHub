using System.Text;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Http;

namespace ServiceHub.Assignments;

internal static partial class AssignmentPages
{
    public static IResult Page(Guid workspaceId, AssignmentOperations operations, AssignmentTypes types,
        HttpContext context, IAntiforgery antiforgery)
    {
        if (operations.ListOwned(workspaceId) is not { } owned || operations.Discover(workspaceId) is not { } catalog)
            return Results.NotFound();

        var tokens = antiforgery.GetAndStoreTokens(context);
        var token = $"""<input type="hidden" name="{Encode(tokens.FormFieldName)}" value="{Encode(tokens.RequestToken!)}">""";
        var path = PathFor(context, workspaceId);
        var html = new StringBuilder("""
            <!doctype html><html lang="en"><meta charset="utf-8"><meta name="viewport" content="width=device-width">
            <title>Assignments</title><main><h1>Assignments</h1>
            """);
        RenderDraftForm(html, path, token, types);
        html.Append("<h2>Your assignments</h2>");

        foreach (var assignment in owned)
        {
            var action = $"{path}/{assignment.AssignmentId:D}";
            html.Append($"""
                <article><h3>{Encode(assignment.Title)}</h3>
                <p>{Encode(assignment.Description)}</p><p>{assignment.State}</p>
                """);
            if (assignment.State == AssignmentState.Draft)
            {
                html.Append($"""
                    <form method="post" action="{action}/publish">{token}
                    <p>Eligible providers can see this title and summary. Leave out personal details,
                    source identifiers, and attachment links.</p>
                    <label>Discovery title <input name="title" maxlength="120" required></label>
                    <label>Discovery summary <textarea name="summary" maxlength="500" required></textarea></label>
                    <button>Publish</button></form>
                    """);
            }
            if (assignment.State == AssignmentState.Published)
                html.Append($"""<form method="post" action="{action}/withdraw">{token}<button>Withdraw</button></form>""");
            if (assignment.State == AssignmentState.Awarded && !types.UsesSourceDelivery(assignment.AssignmentTypeId) && (assignment.HasSource || assignment.HasAttachment))
                html.Append($"""<form method="post" action="{action}/revoke-resources">{token}<button>Revoke resource access</button></form>""");
            html.Append("</article>");
        }

        html.Append("<h2>Available assignments</h2>");
        foreach (var listing in catalog)
            RenderListing(html, path, token, listing);

        RenderProviderFlow(html, path, token, workspaceId, operations, types, owned);
        html.Append("</main></html>");
        return Results.Content(html.ToString(), "text/html; charset=utf-8");
    }

    private static void RenderDraftForm(StringBuilder html, string path, string token, AssignmentTypes types)
    {
        var generic = types.All.Where(type => !type.RequiresSourceWorkflow)
            .OrderBy(type => type.DisplayName, StringComparer.Ordinal).ToArray();
        if (generic.Length == 0)
            return;

        html.Append($"""
            <h2>Create a private draft</h2>
            <form method="post" action="{path}/draft">{token}
            <label>Type <select name="type" required>
            """);
        foreach (var type in generic)
            html.Append($"""<option value="{type.AssignmentTypeId:D}">{Encode(type.DisplayName)}</option>""");
        html.Append("""
            </select></label>
            <label>Private title <input name="title" maxlength="120" required></label>
            <label>Private description <textarea name="description" maxlength="2000" required></textarea></label>
            <button>Create draft</button></form>
            """);
    }

    public static async Task<IResult> Create(Guid workspaceId, AssignmentOperations operations,
        HttpContext context, IAntiforgery antiforgery)
    {
        if (await ValidForm(context, antiforgery) is not { } form || !Guid.TryParse(form["type"], out var type))
            return Results.BadRequest();

        var result = operations.CreateDraft(workspaceId, new(type, form["title"].ToString(), form["description"].ToString()));
        return FormResponse(context, workspaceId, result);
    }

    public static async Task<IResult> Publish(Guid workspaceId, Guid assignmentId, AssignmentOperations operations,
        IAssignmentPublisher publisher, HttpContext context, IAntiforgery antiforgery)
    {
        if (await ValidForm(context, antiforgery) is not { } form)
            return Results.BadRequest();

        var result = operations.Publish(workspaceId, assignmentId, new(form["title"].ToString(), form["summary"].ToString()));
        if (result.Published is { } publication)
            await publisher.PublishAsync(publication);
        return FormResponse(context, workspaceId, result);
    }

    public static async Task<IResult> Withdraw(Guid workspaceId, Guid assignmentId, AssignmentOperations operations,
        HttpContext context, IAntiforgery antiforgery)
    {
        if (await ValidForm(context, antiforgery) is null)
            return Results.BadRequest();

        return FormResponse(context, workspaceId, operations.Withdraw(workspaceId, assignmentId));
    }

    public static async Task<IResult> RevokeResources(Guid workspaceId, Guid assignmentId, AssignmentOperations operations,
        HttpContext context, IAntiforgery antiforgery) =>
        await ValidForm(context, antiforgery) is null ? Results.BadRequest()
            : FormResponse(context, workspaceId, operations.RevokeResources(workspaceId, assignmentId));

    private static async Task<IFormCollection?> ValidForm(HttpContext context, IAntiforgery antiforgery)
    {
        if (!context.Request.HasFormContentType || !await antiforgery.IsRequestValidAsync(context))
            return null;

        return await context.Request.ReadFormAsync(context.RequestAborted);
    }

    private static IResult FormResponse(HttpContext context, Guid workspaceId, AssignmentResult result) =>
        result.Outcome == AssignmentOutcome.Success
            ? Results.LocalRedirect(PathFor(context, workspaceId))
            : AssignmentModule.Respond(result);

    private static string PathFor(HttpContext context, Guid workspaceId) =>
        $"{context.Request.PathBase.ToUriComponent()}/workspaces/{workspaceId:D}/assignments";

    private static string Encode(string value) => HtmlEncoder.Default.Encode(value);
}
