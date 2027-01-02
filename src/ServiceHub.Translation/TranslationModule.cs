using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace ServiceHub.Translation;

public static class TranslationModule
{
    public static string DatabasePath(string privateDirectory) =>
        Path.Combine(Path.GetFullPath(privateDirectory), "translations.db");

    public static IServiceCollection AddTranslation(this IServiceCollection services, string privateDirectory)
    {
        services.AddSingleton(_ => new TranslationStore(privateDirectory));
        services.AddSingleton<ITranslationRequestLanguages>(provider => provider.GetRequiredService<TranslationStore>());
        services.AddScoped<TranslationOperations>();
        services.AddAntiforgery();
        return services;
    }

    public static void MapTranslation(this IEndpointRouteBuilder endpoints)
    {
        var routes = endpoints.MapGroup("/translation").RequireAuthorization();
        routes.AddEndpointFilter(async (context, next) =>
        {
            context.HttpContext.Response.Headers.CacheControl = "no-store";
            context.HttpContext.Response.Headers["X-Content-Type-Options"] = "nosniff";
            return await next(context);
        });
        routes.MapGet("", TranslationPages.Index);
        routes.MapGet("/{id:guid}", TranslationPages.Request);
        routes.MapGet("/{id:guid}/documents/{fileId:guid}", OpenSource);
        routes.MapGet("/{id:guid}/results/{fileId:guid}", OpenResult);
        routes.MapPost("/{id:guid}/draft", Save);
        routes.MapPost("/{id:guid}/publish", Publish);
        routes.MapPost("/{id:guid}/results", Deliver);
        routes.MapPost("/{id:guid}/accept", Accept);
        routes.MapPost("/{id:guid}/withdraw-access", WithdrawAccess);
        routes.MapGet("/api/requests", (TranslationOperations operations) =>
            operations.Owned() is { } ids ? Results.Ok(ids) : Results.NotFound());
        routes.MapGet("/api/requests/{id:guid}", RequestDetails);
    }

    private static async Task<IResult> Save(Guid id, TranslationOperations operations, ITranslationIdentity identity,
        HttpContext context, IAntiforgery antiforgery)
    {
        if (identity.PersonalWorkspace is null)
            return Results.NotFound();
        var form = await ReadForm(context, antiforgery, upload: true);
        if (form is null || id == Guid.Empty || !ReadId(form["revision"], out var revision) ||
            TranslationOperations.Language(form["source"].ToString()) is not { } source ||
            TranslationOperations.Language(form["target"].ToString()) is not { } target || source == target)
            return Results.BadRequest();

        var summary = form["summary"].ToString().Trim();
        if (summary.Length > 300 || summary.Any(char.IsControl))
            return Results.BadRequest();
        Guid? previous = null;
        if (form.ContainsKey("previous"))
        {
            if (!ReadId(form["previous"], out var prior) || prior == revision)
                return Results.BadRequest();
            if (operations.Owned(id) is null)
                return Results.NotFound();
            previous = prior;
        }

        var files = await TranslationUploads.Read(form.Files, context.RequestAborted);
        if (files.IsDefault)
            return Results.BadRequest();
        return operations.Save(id, previous, new(revision, source, target, summary.Length == 0 ? null : summary, files))
            ? Saved(context, id) : Results.Conflict();
    }

    private static async Task<IResult> Publish(Guid id, TranslationOperations operations,
        ITranslationAssignmentPublication assignments, ITranslationEvents events, HttpContext context, IAntiforgery antiforgery)
    {
        if (operations.Owned(id) is null)
            return Results.NotFound();
        var form = await ReadForm(context, antiforgery);
        if (form is null || !ReadId(form["revision"], out var revision) || form["confirm"] != "yes" ||
            form["share"].Count is < 1 or > TranslationUploads.MaxFiles)
            return Results.BadRequest();

        var shared = new SortedSet<Guid>();
        foreach (var value in form["share"])
        {
            if (!ReadId(value, out var file) || !shared.Add(file))
                return Results.BadRequest();
        }
        if (operations.PrepareOffer(id, revision, [.. shared]) is not { } offer)
            return Results.Conflict();
        var result = assignments.Publish(offer);
        if (result.Event is { } publication)
            await events.PublishedAsync(publication);
        return result.Status switch
        {
            TranslationPublishStatus.Published => Saved(context, id),
            TranslationPublishStatus.Conflict => Results.Conflict(),
            _ => Results.NotFound()
        };
    }

    private static async Task<IResult> Deliver(Guid id, TranslationOperations operations, HttpContext context,
        IAntiforgery antiforgery)
    {
        if (operations.Granted(id) is null)
            return Results.NotFound();
        var form = await ReadForm(context, antiforgery, upload: true);
        if (form is null || !ReadId(form["delivery"], out var delivery))
            return Results.BadRequest();
        var files = await TranslationUploads.Read(form.Files, context.RequestAborted);
        if (files.IsDefault)
            return Results.BadRequest();
        return operations.Deliver(id, new(delivery, files)) ? Saved(context, id) : Results.Conflict();
    }

    private static async Task<IResult> Accept(Guid id, TranslationOperations operations, HttpContext context,
        IAntiforgery antiforgery)
    {
        if (operations.Owned(id) is null)
            return Results.NotFound();
        if (await ReadForm(context, antiforgery) is null)
            return Results.BadRequest();
        return operations.Accept(id) ? Saved(context, id) : Results.Conflict();
    }

    private static async Task<IResult> WithdrawAccess(Guid id, TranslationOperations operations, HttpContext context,
        IAntiforgery antiforgery)
    {
        if (operations.Owned(id) is null)
            return Results.NotFound();
        if (await ReadForm(context, antiforgery) is null)
            return Results.BadRequest();
        return operations.WithdrawAccess(id) ? Saved(context, id) : Results.Conflict();
    }

    private static IResult RequestDetails(Guid id, TranslationOperations operations)
    {
        var owned = operations.Owned(id);
        if ((owned ?? operations.Granted(id)) is not { } request)
            return Results.NotFound();

        return Results.Ok(new
        {
            RequestId = id,
            request.Draft.SourceLanguage,
            request.Draft.TargetLanguage,
            request.Draft.Summary,
            Revision = owned?.Draft.Revision,
            request.Closed,
            request.Accepted,
            Documents = request.Draft.Files.Where(file => owned is not null || request.Shared.Contains(file.Id))
                .Select(file => new { file.Id, file.Name }),
            Results = owned?.Delivery?.Files.Select(file => new { file.Id, file.Name })
        });
    }

    private static IResult OpenSource(Guid id, Guid fileId, TranslationOperations operations)
    {
        if (operations.Owned(id) is { } owned)
            return Download(owned.Draft.Files.FirstOrDefault(file => file.Id == fileId));
        var granted = operations.Granted(id);
        return Download(granted is not null && granted.Shared.Contains(fileId)
            ? granted.Draft.Files.FirstOrDefault(file => file.Id == fileId) : null);
    }

    private static IResult OpenResult(Guid id, Guid fileId, TranslationOperations operations) =>
        Download(operations.Owned(id)?.Delivery?.Files.FirstOrDefault(file => file.Id == fileId));

    private static IResult Download(TranslationFile? file) => file is null ? Results.NotFound() :
        Results.File(file.Content.ToArray(), "application/octet-stream", fileDownloadName: file.Name);

    internal static string PathFor(HttpContext context, Guid id) => $"{context.Request.PathBase}/translation/{id:D}";

    private static IResult Saved(HttpContext context, Guid id) =>
        context.Request.Headers.Accept == "application/json"
            ? Results.Ok(new { RequestId = id })
            : Results.LocalRedirect(PathFor(context, id));

    private static bool ReadId(string? value, out Guid id) => Guid.TryParse(value, out id) && id != Guid.Empty;

    private static async Task<IFormCollection?> ReadForm(HttpContext context, IAntiforgery antiforgery, bool upload = false)
    {
        var limit = upload ? TranslationUploads.MaxRequestBytes : 8192;
        var request = context.Request;
        if (!request.HasFormContentType || request.ContentLength is null or <= 0 ||
            request.ContentLength > limit || upload && !request.ContentType!.StartsWith("multipart/form-data", StringComparison.OrdinalIgnoreCase))
            return null;
        context.Features.Set<IFormFeature>(new FormFeature(request, new FormOptions
        {
            MemoryBufferThreshold = limit,
            MultipartBodyLengthLimit = upload ? TranslationUploads.MaxFileBytes : 8192,
            ValueCountLimit = 24,
            ValueLengthLimit = 1024
        }));
        try
        {
            var form = await request.ReadFormAsync(context.RequestAborted);
            return await antiforgery.IsRequestValidAsync(context) ? form : null;
        }
        catch (InvalidDataException)
        {
            return null;
        }
        catch (BadHttpRequestException)
        {
            return null;
        }
    }
}
