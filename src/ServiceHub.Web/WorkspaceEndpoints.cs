using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.Data.Sqlite;
using ServiceHub.Domain;
using ServiceHub.Storage;

namespace ServiceHub.Web;

internal static class WorkspaceEndpoints
{
    public static void Map(WebApplication app)
    {
        var group = app.MapGroup("/workspaces").RequireAuthorization();
        group.MapGet("/", List);
        group.MapPost("/", Create);
        group.MapGet("/{id}", Get);
        group.MapPost("/{id}/select", Select);
    }

    public static string Controls(IReadOnlyList<WorkspaceMembership> memberships, AntiforgeryTokenSet tokens,
        bool showAssignments)
    {
        var encoder = HtmlEncoder.Default;
        var token = $"""
            <input type="hidden" name="{encoder.Encode(tokens.FormFieldName)}" value="{encoder.Encode(tokens.RequestToken!)}">
            """;
        var current = memberships.SingleOrDefault(workspace => workspace.IsSelected);
        var selection = current is null ? "No workspace selected." : encoder.Encode(current.Name);
        var options = memberships.Select(workspace => workspace.IsSelected
            ? $"<li>{encoder.Encode(workspace.Name)} ({workspace.Role})</li>"
            : $"""
                <li><form action="/workspaces/{workspace.Id}/select" method="post">
                {token}<button type="submit">Switch to {encoder.Encode(workspace.Name)}</button> ({workspace.Role})
                </form></li>
                """);
        var invitationLinks = memberships.Where(workspace => workspace.Role == "administrator").Select(workspace =>
            $"""<li><a href="/workspaces/{workspace.Id}/invitations">Manage invitations for {encoder.Encode(workspace.Name)}</a></li>""");
        var assignmentLinks = showAssignments ? memberships.Select(workspace =>
            $"""<li><a href="/workspaces/{workspace.Id}/assignments">Assignments for {encoder.Encode(workspace.Name)}</a></li>""") : [];
        var list = memberships.Count == 0 ? "" : $"<ul>{string.Concat(options)}</ul>";
        return $"""
            <h2>Workspaces</h2>
            <p>Current workspace: {selection}</p>
            {list}<ul>{string.Concat(invitationLinks.Concat(assignmentLinks))}</ul>
            <form action="/workspaces" method="post">
                {token}
                <label for="workspace-name">Workspace name</label>
                <input id="workspace-name" name="name" maxlength="100" required>
                <button type="submit">Create workspace</button>
            </form>
            """;
    }

    private static IResult List(HttpContext context, SqliteUsers registry)
    {
        context.Response.Headers.CacheControl = "no-store";
        return ServiceHubApplication.CurrentUser(context.User) is { } user
            ? Results.Ok(registry.ListWorkspaces(user).Select(Describe))
            : Results.NotFound();
    }

    private static async Task<IResult> Create(HttpContext context, IAntiforgery antiforgery,
        SqliteUsers registry, IWorkspaceStorage storage, ILogger<WorkspaceAccess> logger)
    {
        if (ServiceHubApplication.CurrentUser(context.User) is not { } user || registry.Find(user) is null)
        {
            return Results.NotFound();
        }
        if (!context.Request.HasFormContentType || !await antiforgery.IsRequestValidAsync(context))
        {
            return Results.BadRequest();
        }
        var form = await context.Request.ReadFormAsync(context.RequestAborted);
        var name = form["name"].ToString().Trim();
        if (form["name"].Count != 1 || name.Length is 0 or > 100 || name.Any(char.IsControl))
        {
            return Results.BadRequest("Enter a workspace name of 1 to 100 characters.");
        }

        var id = new WorkspaceId(Guid.NewGuid());
        try
        {
            storage.Provision(id);
            registry.RegisterWorkspace(user, id, name);
            return Results.Redirect("/dashboard");
        }
        catch (Exception error) when (IsStorageError(error))
        {
            logger.LogError(error, "Workspace provisioning failed.");
            return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
        }
    }

    private static async Task<IResult> Select(string id, HttpContext context, IAntiforgery antiforgery,
        SqliteUsers registry)
    {
        if (!WorkspaceId.TryParse(id, out var workspace) ||
            ServiceHubApplication.CurrentUser(context.User) is not { } user)
        {
            return Results.NotFound();
        }
        if (!context.Request.HasFormContentType || !await antiforgery.IsRequestValidAsync(context))
        {
            return Results.BadRequest();
        }
        return registry.SelectWorkspace(user, workspace) ? Results.Redirect("/dashboard") : Results.NotFound();
    }

    private static IResult Get(string id, HttpContext context, WorkspaceAccess access, ILogger<WorkspaceAccess> logger)
    {
        context.Response.Headers.CacheControl = "no-store";
        if (!WorkspaceId.TryParse(id, out var workspace) ||
            ServiceHubApplication.CurrentUser(context.User) is not { } user)
        {
            return Results.NotFound();
        }
        try
        {
            var opened = access.Open(user, workspace);
            if (opened is not { } authorized)
            {
                return Results.NotFound();
            }
            using var database = authorized.Database;
            return Results.Ok(Describe(authorized.Membership));
        }
        catch (Exception error) when (IsStorageError(error))
        {
            logger.LogError(error, "Workspace storage could not be opened.");
            return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
        }
    }

    private static object Describe(WorkspaceMembership workspace) =>
        new { Id = workspace.Id.ToString(), workspace.Name, workspace.Role, workspace.IsSelected };

    private static bool IsStorageError(Exception error) =>
        error is IOException or UnauthorizedAccessException or SqliteException;
}
