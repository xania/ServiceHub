using System.Security.Claims;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace ServiceHub.Forms;

// A personal workspace belongs to exactly one user. The host resolves it independently
// of the selected workspace and returns null when the user has no personal workspace.
public interface IFormsAccess
{
    Guid? AuthenticatedUser(ClaimsPrincipal principal);
    Guid? PersonalWorkspace(Guid userId);
    bool MayManageCatalog(ClaimsPrincipal principal, Guid userId);
}

public static class FormsModule
{
    public static string DatabasePath(string directory) => Path.Combine(Path.GetFullPath(directory), "forms.db");

    public static void Initialize(string databasePath) => new FormsStore(databasePath).Initialize();

    public static void RequireSchema(string databasePath) => new FormsStore(databasePath).RequireSchema();

    public static void SeedSample(string databasePath, SampleCatalogFixture fixture)
    {
        if (string.IsNullOrWhiteSpace(fixture.Title) || fixture.Title.Length > 100 ||
            fixture.Description.Length > 500 || fixture.Terms.Length > 300 || !SampleDefinition.Supports(fixture.Version))
            throw new InvalidDataException("Invalid synthetic Forms template.");

        new FormsStore(databasePath).WriteTemplate(new(Guid.NewGuid(), fixture.Title, fixture.Description,
            fixture.Terms, true, fixture.Version, false), create: true);
    }

    public static void SeedPublishableSample(string databasePath) =>
        new FormsStore(databasePath).WriteTemplate(new(FormsPublication.SyntheticTemplateId,
            FormsPublication.SyntheticTemplateName, "Fictional data for testing publication.", "", true, 1, true),
            create: true);

    public static IServiceCollection AddForms(this IServiceCollection services, string databasePath)
    {
        services.AddAntiforgery();
        return services.AddSingleton(new FormsStore(databasePath))
            .AddScoped(provider => new FormsPublication(provider.GetRequiredService<FormsStore>(),
                provider.GetRequiredService<IFormsAccess>()));
    }

    public static void MapForms(this IEndpointRouteBuilder routes, bool offerEnabled = false)
    {
        var group = routes.MapGroup("/forms").RequireAuthorization();
        group.AddEndpointFilter(async (context, next) =>
        {
            var http = context.HttpContext;
            http.Response.Headers.CacheControl = "no-store";
            http.Response.Headers["Referrer-Policy"] = "no-referrer";
            if (HttpMethods.IsPost(http.Request.Method))
            {
                if (!http.Request.HasFormContentType)
                    return Results.StatusCode(StatusCodes.Status415UnsupportedMediaType);
                var antiforgery = http.RequestServices.GetRequiredService<IAntiforgery>();
                try { await antiforgery.ValidateRequestAsync(http); }
                catch (AntiforgeryValidationException) { return Results.BadRequest(); }
            }

            return await next(context);
        });
        FormsEndpoints.Map(group, offerEnabled);
    }
}

public sealed record SampleCatalogFixture(string Title, string Description, string Terms, int Version);

internal sealed record CatalogEntry(Guid Id, string Title, string Description, string Terms,
    bool Active, int Version, bool AssignmentEligible);

internal readonly record struct Owner(Guid UserId, Guid WorkspaceId);
internal sealed record FormSummary(Guid Id, string Title, string Label);
internal sealed record PrivateForm(Guid Id, Guid TemplateId, int Version, string Title, PrivateInput Input);
internal sealed record PrivateInput(SampleInput? Sample, VehicleInput? Vehicle);
