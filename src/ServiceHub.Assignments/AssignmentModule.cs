using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace ServiceHub.Assignments;

public static class AssignmentModule
{
    public static string DatabasePath(string storageDirectory) =>
        Path.Combine(Path.GetFullPath(storageDirectory), "assignments.db");

    public static IServiceCollection AddAssignments(this IServiceCollection services, string storageDirectory,
        params AssignmentType[] types)
    {
        services.AddSingleton(new AssignmentTypes(types));
        services.AddSingleton(_ => new AssignmentStore(storageDirectory));
        services.AddScoped(services => new AssignmentOperations(
            services.GetRequiredService<AssignmentStore>(),
            services.GetRequiredService<AssignmentTypes>(),
            services.GetRequiredService<IAssignmentActor>(),
            services.GetRequiredService<IAssignmentWorkspaceAccess>(),
            services.GetRequiredService<IAssignmentProviderEligibility>()));
        services.TryAddScoped<IAssignmentPublisher, InProcessAssignmentPublisher>();
        services.AddAntiforgery();
        return services;
    }

    public static void MapAssignments(this IEndpointRouteBuilder endpoints)
    {
        var routes = endpoints.MapGroup("/workspaces/{workspaceId:guid}/assignments").RequireAuthorization();
        routes.AddEndpointFilter(async (context, next) =>
        {
            context.HttpContext.Response.Headers.CacheControl = "no-store";
            return await next(context);
        });

        routes.MapGet("", AssignmentPages.Page);
        routes.MapPost("/draft", AssignmentPages.Create);
        routes.MapPost("/{assignmentId:guid}/publish", AssignmentPages.Publish);
        routes.MapPost("/{assignmentId:guid}/withdraw", AssignmentPages.Withdraw);

        var api = routes.MapGroup("/api");
        ProviderEndpoints.Map(routes, api);
        api.MapGet("/owned", (Guid workspaceId, AssignmentOperations operations) =>
            operations.ListOwned(workspaceId) is { } owned ? Results.Ok(owned) : Results.NotFound());
        api.MapGet("/catalog", (Guid workspaceId, AssignmentOperations operations) =>
            operations.Discover(workspaceId) is { } catalog ? Results.Ok(catalog) : Results.NotFound());
        api.MapPost("/drafts", (Guid workspaceId, CreateAssignmentDraft draft, AssignmentOperations operations) =>
            draft.SourceReference is not null || draft.AttachmentReference is not null
                ? Results.BadRequest()
                : Respond(operations.CreateDraft(workspaceId, draft), StatusCodes.Status201Created));
        api.MapPost("/{assignmentId:guid}/publish", async (Guid workspaceId, Guid assignmentId,
            DiscoverySummary summary, AssignmentOperations operations, IAssignmentPublisher publisher) =>
        {
            var result = operations.Publish(workspaceId, assignmentId, summary);
            if (result.Published is { } publication)
                await publisher.PublishAsync(publication);
            return Respond(result);
        });
        // Use DELETE so a cross-origin HTML form cannot invoke this API mutation.
        api.MapDelete("/{assignmentId:guid}/publication", (Guid workspaceId, Guid assignmentId,
            AssignmentOperations operations) => Respond(operations.Withdraw(workspaceId, assignmentId)));
    }

    internal static IResult Respond(AssignmentResult result, int status = StatusCodes.Status200OK) =>
        result.Outcome switch
        {
            AssignmentOutcome.Success => Results.Json(new { result.AssignmentId }, statusCode: status),
            AssignmentOutcome.Invalid => Results.BadRequest(),
            AssignmentOutcome.Conflict => Results.Conflict(),
            _ => Results.NotFound()
        };

    private sealed class InProcessAssignmentPublisher(IEnumerable<IAssignmentPublishedHandler> handlers)
        : IAssignmentPublisher
    {
        public async ValueTask PublishAsync(AssignmentPublished publication)
        {
            foreach (var handler in handlers)
                await handler.HandleAsync(publication);
        }
    }
}
