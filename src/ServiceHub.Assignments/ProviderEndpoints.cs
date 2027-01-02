using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace ServiceHub.Assignments;

internal static class ProviderEndpoints
{
    public static void Map(RouteGroupBuilder routes, RouteGroupBuilder api)
    {
        api.MapGet("/subscription-types", (Guid workspaceId, AssignmentOperations operations) =>
            Read(operations.EligibleSubscriptionTypes(workspaceId)));
        api.MapGet("/subscriptions", (Guid workspaceId, AssignmentOperations operations) =>
            Read(operations.Subscriptions(workspaceId)));
        api.MapPut("/subscriptions/{typeId:guid}", (Guid workspaceId, Guid typeId, AssignmentOperations operations) =>
            AssignmentModule.Respond(operations.SetSubscription(workspaceId, typeId, true)));
        api.MapDelete("/subscriptions/{typeId:guid}", (Guid workspaceId, Guid typeId, AssignmentOperations operations) =>
            AssignmentModule.Respond(operations.SetSubscription(workspaceId, typeId, false)));
        api.MapGet("/inbox", (Guid workspaceId, AssignmentOperations operations) => Read(operations.Inbox(workspaceId)));
        api.MapGet("/{assignmentId:guid}/interest", (Guid workspaceId, Guid assignmentId, AssignmentOperations operations) =>
            Read(operations.ListInterested(workspaceId, assignmentId)));
        api.MapPost("/{assignmentId:guid}/interest", (Guid workspaceId, Guid assignmentId, AssignmentInterest interest,
            AssignmentOperations operations) => AssignmentModule.Respond(operations.ExpressInterest(workspaceId, assignmentId, interest)));
        api.MapPost("/{assignmentId:guid}/award", (Guid workspaceId, Guid assignmentId, AssignmentAward award,
            AssignmentOperations operations) => AssignmentModule.Respond(operations.Award(workspaceId, assignmentId, award)));
        api.MapDelete("/{assignmentId:guid}/resource-grants", (Guid workspaceId, Guid assignmentId,
            AssignmentOperations operations) => AssignmentModule.Respond(operations.RevokeResources(workspaceId, assignmentId)));
        routes.MapGet("/{assignmentId:guid}/handoff", (Guid workspaceId, Guid assignmentId, AssignmentOperations operations) =>
            Read(operations.Handoff(workspaceId, assignmentId)));
        routes.MapGet("/{assignmentId:guid}/resources/{resource}", OpenResource);
        routes.MapPost("/subscriptions/{typeId:guid}", AssignmentPages.Subscription);
        routes.MapPost("/{assignmentId:guid}/interest", AssignmentPages.Interest);
        routes.MapPost("/{assignmentId:guid}/award", AssignmentPages.Award);
        routes.MapPost("/{assignmentId:guid}/revoke-resources", AssignmentPages.RevokeResources);
    }

    private static IResult Read<T>(T? value) where T : class =>
        value is null ? Results.NotFound() : Results.Ok(value);

    private static async Task<IResult> OpenResource(Guid workspaceId, Guid assignmentId, AssignmentResource resource,
        AssignmentOperations operations, IEnumerable<IAssignmentResourceAccess> sources, HttpContext context)
    {
        if (operations.AuthorizeResource(workspaceId, assignmentId, resource) is not { } grant ||
            sources.SingleOrDefault(source => source.AssignmentTypeId == grant.AssignmentTypeId) is not { } adapter ||
            await adapter.OpenReadAsync(grant, context.RequestAborted) is not { } stream)
            return Results.NotFound();

        context.Response.Headers["X-Content-Type-Options"] = "nosniff";
        return Results.File(stream, "application/octet-stream", fileDownloadName: "assignment-resource");
    }
}
