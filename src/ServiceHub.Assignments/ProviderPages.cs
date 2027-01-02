using System.Text;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Http;

namespace ServiceHub.Assignments;

internal static partial class AssignmentPages
{
    private static void RenderProviderFlow(StringBuilder html, string path, string token, Guid workspace,
        AssignmentOperations operations, AssignmentTypes types, IReadOnlyList<OwnerAssignment> owned)
    {
        var subscriptions = operations.Subscriptions(workspace) ?? [];
        var eligible = operations.EligibleSubscriptionTypes(workspace) ?? [];
        html.Append("<h2>Type subscriptions</h2>");
        foreach (var type in eligible)
        {
            var action = subscriptions.Contains(type.AssignmentTypeId) ? "Unsubscribe" : "Subscribe";
            RenderSubscription(html, path, token, type.AssignmentTypeId, type.DisplayName, action);
        }
        foreach (var type in subscriptions.Except(eligible.Select(type => type.AssignmentTypeId)))
            RenderSubscription(html, path, token, type, type.ToString("D"), "Unsubscribe");

        html.Append("<h2>Interested providers</h2>");
        foreach (var assignment in owned.Where(assignment => assignment.State == AssignmentState.Published))
            RenderAward(html, path, token, assignment, operations.ListInterested(workspace, assignment.AssignmentId) ?? [],
                types.RequiresSourceWorkflow(assignment.AssignmentTypeId));

        html.Append("<h2>Inbox</h2><ul>");
        foreach (var notice in operations.Inbox(workspace) ?? [])
            RenderNotice(html, path, workspace, operations, notice,
                types.RequiresSourceWorkflow(notice.AssignmentTypeId));
        html.Append("</ul>");
    }

    private static void RenderListing(StringBuilder html, string path, string token, AssignmentListing listing) =>
        html.Append($"""
            <article><h3>{Encode(listing.Title)}</h3><p>{Encode(listing.Summary)}</p>
            <form method="post" action="{path}/{listing.AssignmentId:D}/interest">{token}
            <label>Contact to share with the owner if selected (optional)
            <input name="contact" maxlength="254"></label>
            <button>Express interest</button></form></article>
            """);

    private static void RenderSubscription(StringBuilder html, string path, string token, Guid type,
        string label, string action) =>
        html.Append($"""
            <form method="post" action="{path}/subscriptions/{type:D}">{token}
            {Encode(label)} <button name="action" value="{action}">{action}</button></form>
            """);

    private static void RenderAward(StringBuilder html, string path, string token, OwnerAssignment assignment,
        IReadOnlyList<Guid> providers, bool sourceWorkflow)
    {
        if (providers.Count == 0)
            return;

        html.Append($"""
            <form method="post" action="{path}/{assignment.AssignmentId:D}/award">{token}
            <h3>{Encode(assignment.Title)} ({assignment.AssignmentId:D})</h3>
            <label>Provider <select name="provider" required>
            """);
        foreach (var provider in providers)
            html.Append($"""<option value="{provider:D}">{provider:D}</option>""");
        html.Append("</select></label>");
        if (assignment.HasSource)
            html.Append("""<label><input type="checkbox" name="source"> Share source resource</label>""");
        if (assignment.HasAttachment)
            html.Append("""<label><input type="checkbox" name="attachment"> Share attachment</label>""");
        html.Append("""
            <label>Contact to share with the selected provider (optional)
            <input name="contact" maxlength="254"></label><button>Award assignment</button></form>
            """);
    }

    private static void RenderNotice(StringBuilder html, string path, Guid workspace, AssignmentOperations operations,
        AssignmentNotice notice, bool sourceWorkflow)
    {
        var action = $"{path}/{notice.AssignmentId:D}";
        var message = notice.Kind switch
        {
            AssignmentNoticeKind.Published => "New assignment available",
            AssignmentNoticeKind.Awarded => "You were awarded an assignment",
            _ => "You awarded an assignment"
        };
        html.Append($"<li>{message} ({notice.AssignmentId:D})");
        if (notice.Kind != AssignmentNoticeKind.Published)
            html.Append($""" <a href="{action}/handoff">Contact handoff</a>""");
        if (notice.Kind == AssignmentNoticeKind.Awarded && !sourceWorkflow)
        {
            foreach (var resource in Enum.GetValues<AssignmentResource>())
            {
                if (operations.AuthorizeResource(workspace, notice.AssignmentId, resource) is not null)
                    html.Append($""" <a href="{action}/resources/{resource}">Download {resource}</a>""");
            }
        }
        html.Append("</li>");
    }

    public static async Task<IResult> Subscription(Guid workspaceId, Guid typeId, AssignmentOperations operations,
        HttpContext context, IAntiforgery antiforgery)
    {
        if (await ValidForm(context, antiforgery) is not { } form ||
            form["action"].ToString() is not ("Subscribe" or "Unsubscribe"))
            return Results.BadRequest();

        return FormResponse(context, workspaceId, operations.SetSubscription(workspaceId, typeId,
            form["action"].ToString() == "Subscribe"));
    }

    public static async Task<IResult> Interest(Guid workspaceId, Guid assignmentId, AssignmentOperations operations,
        HttpContext context, IAntiforgery antiforgery)
    {
        if (await ValidForm(context, antiforgery) is not { } form)
            return Results.BadRequest();

        return FormResponse(context, workspaceId, operations.ExpressInterest(workspaceId, assignmentId,
            new(OptionalContact(form))));
    }

    public static async Task<IResult> Award(Guid workspaceId, Guid assignmentId, AssignmentOperations operations,
        HttpContext context, IAntiforgery antiforgery)
    {
        if (await ValidForm(context, antiforgery) is not { } form || !Guid.TryParse(form["provider"], out var provider))
            return Results.BadRequest();

        var award = new AssignmentAward(provider, form.ContainsKey("source"), form.ContainsKey("attachment"),
            OptionalContact(form));
        return FormResponse(context, workspaceId, operations.Award(workspaceId, assignmentId, award));
    }

    private static string? OptionalContact(IFormCollection form) =>
        string.IsNullOrWhiteSpace(form["contact"].ToString()) ? null : form["contact"].ToString();
}
