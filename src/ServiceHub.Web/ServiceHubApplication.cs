using Microsoft.AspNetCore.DataProtection;
using System.Security.Claims;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Google;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.DependencyInjection.Extensions;
using ServiceHub.Assignments;
using ServiceHub.Authentication;
using ServiceHub.Translation;
using ServiceHub.Demo;
using ServiceHub.Domain;
using ServiceHub.Forms;
using ServiceHub.Storage;
using ServiceHub.TranslatorOnboarding;

namespace ServiceHub.Web;

public static class ServiceHubApplication
{
    internal static string DefaultStorageRoot(string contentRoot, Func<string, FileAttributes> getAttributes)
    {
        var root = contentRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (!string.Equals(Path.GetFileName(root), "ServiceHub.Web", comparison))
            return contentRoot;

        // Git leaves ignored data in the previous project directory across the rename.
        var legacyRoot = Path.GetFullPath("../RouteControl.Web", contentRoot);
        return ExistingDirectory(legacyRoot, getAttributes)
            && ExistingDirectory(Path.Combine(legacyRoot, "data"), getAttributes)
            ? legacyRoot : contentRoot;
    }

    private static bool ExistingDirectory(string path, Func<string, FileAttributes> getAttributes)
    {
        FileAttributes attributes;
        try
        {
            attributes = getAttributes(path);
        }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }

        // Unlike Directory.Exists, do not treat access or I/O failure as absence.
        // Do not create a new database when an existing legacy path is unusable.
        if ((attributes & FileAttributes.Directory) == 0 ||
            (attributes & FileAttributes.ReparsePoint) != 0)
            throw new IOException("Legacy storage path must be an ordinary directory.");

        return true;
    }

    public static WebApplication Build(WebApplicationBuilder builder) => Build(builder, null);

    internal static WebApplication Build(WebApplicationBuilder builder, DemoRoot? demo)
    {
        if (demo is not null && demo.Mode != builder.Environment.EnvironmentName)
        {
            throw new InvalidOperationException("Demo mode must match the web host environment.");
        }
        var configuration = builder.Configuration;
        var generation = demo?.Published;
        var ordinary = OrdinaryStorage(builder);
        var path = generation?.Central ?? ordinary.Central;
        var workspaceRoot = generation?.Workspaces ?? ordinary.Workspaces;
        var webRoot = PublicRoot(builder.Environment);
        demo?.RequireSeparateFromApplicationStorage(webRoot, ordinary.ProtectedPaths);
        var marketplaceDirectory = generation?.Marketplace ?? ordinary.Marketplace;
        var marketplacePath = SqliteFreightOffers.DatabasePath(marketplaceDirectory);
        var formsPath = generation?.Forms ?? ordinary.Forms;
        SqliteStoragePaths.RequireSeparate(path, marketplacePath);
        if (SqliteStoragePaths.DatabaseFiles(path).Any(file => SqliteStoragePaths.OverlapsDirectory(webRoot, file)))
            throw new InvalidOperationException("Profile and translator storage must be separate from public files.");
        if (SqliteStoragePaths.IsWithin(webRoot, workspaceRoot) || SqliteStoragePaths.IsWithin(workspaceRoot, webRoot) ||
            SqliteStoragePaths.IsWithin(workspaceRoot, marketplaceDirectory) || SqliteStoragePaths.IsWithin(marketplaceDirectory, workspaceRoot) ||
            new[] { path, path + "-journal", path + "-wal", path + "-shm" }.Any(file => SqliteStoragePaths.IsWithin(workspaceRoot, file)))
        {
            throw new InvalidOperationException("Workspace storage must be separate from public files, the central database and the marketplace.");
        }
        generation?.ReadReady();
        SqliteStoragePaths.RequireSeparate(path, formsPath);
        SqliteStoragePaths.RequireSeparate(marketplacePath, formsPath);
        if (SqliteStoragePaths.OverlapsDirectory(webRoot, formsPath) ||
            SqliteStoragePaths.OverlapsDirectory(workspaceRoot, formsPath) ||
            SqliteStoragePaths.OverlapsDirectory(marketplaceDirectory, formsPath))
            throw new InvalidOperationException("Forms requires separate, private storage.");
        var assignmentDirectory = generation is null ? ordinary.Assignments : null;
        if (ordinary.Assignments is not null && !string.Equals(ordinary.Assignments,
            Path.Combine(ordinary.Central + ".translation", "assignments"),
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            throw new InvalidOperationException("Forms offers must use the existing shared Assignments directory.");
        builder.Services.AddTranslationWorkflow(path + ".translation", path, formsPath,
            assignmentDirectory is not null, configuration["Assignments:ProviderIds"], webRoot, workspaceRoot, marketplaceDirectory);
        if (generation is null)
            FormsModule.Initialize(formsPath);
        builder.Services.AddForms(formsPath);
        var users = new SqliteUsers(path);
        users.Initialize();
        builder.Services.AddTranslatorOnboarding(path);

        builder.Services.AddSingleton<IUserProfiles, ProfessionalProfiles>();
        builder.Services.AddSingleton<ITranslatorIdentity>(
            new TranslatorIdentity(users, configuration["TranslatorOnboarding:ReviewerIds"]));
        builder.Services.AddSingleton<IExternalSignIns>(users);
        builder.Services.AddSingleton(users);
        builder.Services.AddSingleton<IFormsAccess>(new ServiceHubFormsAccess(users,
            configuration["Forms:CatalogAdministrators"]));

        builder.Services.AddSingleton<IWorkspaceStorage>(new SqliteWorkspaceStorage(workspaceRoot, path, marketplacePath));
        builder.Services.AddSingleton<WorkspaceAccess>();
        builder.Services.TryAddSingleton<IPlanningEntitlement, DenyPlanningEntitlement>();
        builder.Services.AddAntiforgery();
        if (builder.Environment.IsDevelopment())
        {
            builder.Services.AddTransient<IInvitationEmailTransport, PreviewInvitationEmailTransport>();
        }

        if (generation is not null)
        {
            builder.Services.AddSingleton<IFreightOfferRepository>(new SqliteFreightOffers(marketplaceDirectory));
            builder.Services.AddDataProtection().UseEphemeralDataProtectionProvider();
        }
        else
        {
            builder.Services.AddSingleton<IFreightOfferRepository>(_ => new SqliteFreightOffers(marketplaceDirectory));
        }
        builder.Services.AddSingleton<FreightMarketplace>();
        if (generation is not null || builder.Environment.IsDevelopment() || builder.Environment.IsEnvironment("Test"))
        {
            builder.Services.AddSingleton<ILocationLookup, FictionalLocationLookup>();
        }

        var authentication = builder.Services.AddAuthentication(ExternalAuthentication.SessionScheme);
        ExternalAuthentication.AddSession(authentication);
        var clientId = configuration["Authentication:Google:ClientId"];
        var secret = configuration["Authentication:Google:ClientSecret"];
        var googleEnabled = !string.IsNullOrWhiteSpace(clientId) && !string.IsNullOrWhiteSpace(secret);
        if (googleEnabled)
        {
            ExternalAuthentication.AddGoogle(authentication, clientId!, secret!);
        }

        builder.Services.AddAuthorizationBuilder().SetFallbackPolicy(
            new AuthorizationPolicyBuilder().RequireAssertion(_ => false).Build());

        var app = builder.Build();
        app.UseAuthentication();
        app.UseAuthorization();
        var revisionPath = Path.Combine(AppContext.BaseDirectory, "deployment-revision.txt");
        var revision = File.Exists(revisionPath) ? File.ReadAllText(revisionPath) : null;
        app.MapGet("/health", (HttpResponse response) =>
        {
            response.Headers.CacheControl = "no-store";
            return revision is null
                ? Results.Ok(new { status = "ok" })
                : Results.Ok(new { status = "ok", revision });
        }).AllowAnonymous();
        app.MapGet("/", () => Page("ServiceHub", """<a href="/dashboard">Dashboard</a>"""))
            .AllowAnonymous();
        app.MapGet("/login", () => googleEnabled
            ? Page("Sign in", """<a href="/login/google">Sign in with Google</a>""")
            : Page("Sign in", "<p>Google sign-in is not configured.</p>")).AllowAnonymous();
        app.MapGet("/login/google", (HttpContext context, SqliteUsers signInUsers, IDataProtectionProvider protection) => googleEnabled
            ? Results.Challenge(new AuthenticationProperties { RedirectUri = InvitationEndpoints.SignInDestination(context, signInUsers, protection) },
                [GoogleDefaults.AuthenticationScheme])
            : Results.StatusCode(StatusCodes.Status503ServiceUnavailable)).AllowAnonymous();
        app.MapGet("/dashboard", (HttpContext context, SqliteUsers registry, IAntiforgery antiforgery) =>
            Dashboard(context, registry, antiforgery, assignmentDirectory is not null)).RequireAuthorization();
        app.MapGet("/profile", Profile).RequireAuthorization();
        MarketplaceEndpoints.Map(app);
        WorkspaceEndpoints.Map(app);
        PlanningEndpoints.Map(app);
        InvitationEndpoints.Map(app);
        app.MapForms(offerEnabled: assignmentDirectory is not null);
        if (assignmentDirectory is not null)
            FormAssignmentOffers.Map(app);
        app.MapTranslatorOnboarding();
        app.MapAssignments();
        app.MapTranslation();
        return app;
    }

    private static IResult Dashboard(HttpContext context, SqliteUsers users, IAntiforgery antiforgery, bool showAssignments)
    {
        context.Response.Headers.CacheControl = "no-store";
        var profile = CurrentProfile(context.User, users);
        if (profile is null)
        {
            return Results.NotFound();
        }

        var name = HtmlEncoder.Default.Encode(profile.DisplayName ?? "");
        var email = HtmlEncoder.Default.Encode(profile.Email ?? "");
        var workspaces = WorkspaceEndpoints.Controls(users.ListWorkspaces(profile.Id),
            antiforgery.GetAndStoreTokens(context), showAssignments);
        return Page("ServiceHub dashboard", $"""
            <h2>Your profile</h2>
            <dl><dt>Name</dt><dd>{name}</dd><dt>Email</dt><dd>{email}</dd></dl>
            <p><a href="/marketplace">Freight marketplace</a></p>
            <p><a href="/translation">Document translation</a></p>
            <p><a href="/forms">Forms</a></p>
            <p><a href="/translator">Translator application</a></p>
            {workspaces}
            """);
    }

    private static IResult Profile(ClaimsPrincipal principal, IUserProfiles users, HttpResponse response)
    {
        response.Headers.CacheControl = "no-store";
        var profile = CurrentProfile(principal, users);
        return profile is null ? Results.NotFound() : Results.Ok(profile);
    }

    internal static UserId? CurrentUser(ClaimsPrincipal principal) =>
        Guid.TryParse(principal.FindFirstValue(ClaimTypes.NameIdentifier), out var id) ? new UserId(id) : null;

    private static UserProfile? CurrentProfile(ClaimsPrincipal principal, IUserProfiles users) =>
        CurrentUser(principal) is { } id ? users.Find(id) : null;

    internal static string PublicRoot(IWebHostEnvironment environment) =>
        environment.WebRootPath ?? Path.Combine(environment.ContentRootPath, "wwwroot");

    internal static ApplicationStorage OrdinaryStorage(WebApplicationBuilder builder)
    {
        var contentRoot = builder.Environment.ContentRootPath;
        var configuration = builder.Configuration;
        var defaultStorageRoot = configuration["Storage:Path"] is null ||
            configuration["Marketplace:Directory"] is null || configuration["Storage:WorkspaceRoot"] is null ||
            configuration["Forms:Directory"] is null
            ? DefaultStorageRoot(contentRoot, File.GetAttributes) : contentRoot;
        return new(
            Path.GetFullPath(configuration["Storage:Path"] ?? Path.Combine(defaultStorageRoot, "data/routecontrol.db"), contentRoot),
            Path.GetFullPath(configuration["Storage:WorkspaceRoot"] ?? Path.Combine(defaultStorageRoot, "data/workspaces"), contentRoot),
            Path.GetFullPath(configuration["Marketplace:Directory"] ?? Path.Combine(defaultStorageRoot, "data/marketplace"), contentRoot),
            FormsModule.DatabasePath(Path.GetFullPath(configuration["Forms:Directory"] ??
                Path.Combine(defaultStorageRoot, "data/forms"), contentRoot)),
            configuration["Assignments:Directory"] is { Length: > 0 } assignments
                ? Path.GetFullPath(assignments, contentRoot) : null);
    }

    internal sealed record ApplicationStorage(string Central, string Workspaces, string Marketplace, string Forms,
        string? Assignments)
    {
        private string[] PrivateFormsAndWorkspacePaths => [Workspaces, Marketplace, Central + ".translation", .. SqliteStoragePaths.DatabaseFiles(Central),
            .. SqliteStoragePaths.DatabaseFiles(Forms)];

        public string[] ProtectedPaths =>
            Assignments is null ? PrivateFormsAndWorkspacePaths : [.. PrivateFormsAndWorkspacePaths, Assignments];
    }

    internal static IResult Page(string heading, string body) =>
        Results.Content($"""
            <!doctype html>
            <html lang="en">
            <head><meta charset="utf-8"><meta name="viewport" content="width=device-width, initial-scale=1">
            <title>{heading}</title></head>
            <body><main><h1>{heading}</h1>{body}</main></body>
            </html>
            """, "text/html; charset=utf-8");
}
