using System.Globalization;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace ServiceHub.Forms;

internal static class FormsEndpoints
{
    public static void Map(RouteGroupBuilder group, bool offerEnabled)
    {
        group.MapGet("", Catalog);
        group.MapGet("/templates/{id:guid}", NewForm);
        group.MapGet("/templates/{id:guid}/blank", Blank);
        group.MapPost("/templates/{id:guid}", Create);
        group.MapGet("/instances", Instances);
        group.MapGet("/instances/{id:guid}", (HttpContext http, IFormsAccess access, FormsStore store,
            IAntiforgery antiforgery, Guid id) => Reopen(http, access, store, antiforgery, id, offerEnabled));
        group.MapPost("/instances/{id:guid}", Save);
        group.MapPost("/instances/{id:guid}/pdf", (HttpContext http, IFormsAccess access, FormsStore store, Guid id) =>
            Render(http, access, store, id, preview: false));
        group.MapPost("/instances/{id:guid}/preview", (HttpContext http, IFormsAccess access, FormsStore store, Guid id) =>
            Render(http, access, store, id, preview: true));
        group.MapGet("/admin", Admin);
        group.MapPost("/admin", (HttpContext http, IFormsAccess access, FormsStore store) =>
            WriteTemplate(http, access, store, null));
        group.MapPost("/admin/{id:guid}", (HttpContext http, IFormsAccess access, FormsStore store, Guid id) =>
            WriteTemplate(http, access, store, id));
    }

    private static IResult Catalog(HttpContext http, IFormsAccess access, FormsStore store, string? q)
    {
        if (access.AuthenticatedUser(http.User) is not { } user)
            return Results.Forbid();
        if (q?.Length > 200)
            return Results.BadRequest();

        var words = (q ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        var entries = store.Catalog(false).Where(entry => words.All(word =>
            entry.Title.Contains(word, StringComparison.OrdinalIgnoreCase) ||
            entry.Description.Contains(word, StringComparison.OrdinalIgnoreCase) ||
            entry.Terms.Contains(word, StringComparison.OrdinalIgnoreCase)));
        return FormsPages.Catalog(q ?? "", entries, access.MayManageCatalog(http.User, user));
    }

    private static IResult NewForm(HttpContext http, IFormsAccess access, FormsStore store, IAntiforgery antiforgery, Guid id)
    {
        if (PersonalOwner(http, access) is null)
            return Results.Forbid();
        var entry = FindPublished(store, id);
        if (entry is null)
            return Results.NotFound();
        var tokens = antiforgery.GetAndStoreTokens(http);
        return id == VehicleTemplate.Id ? VehiclePages.Edit(tokens, null, null) :
            FormsPages.Edit(tokens, entry.Title, id, entry.Version, SampleInput.Empty, null);
    }

    private static IResult Blank(HttpContext http, IFormsAccess access, FormsStore store, Guid id)
    {
        if (access.AuthenticatedUser(http.User) is null)
            return Results.Forbid();
        var entry = FindPublished(store, id);
        return entry is null ? Results.NotFound()
            : Results.File(id == VehicleTemplate.Id ? new MemoryStream(VehiclePdf.Blank(), writable: false) :
                SampleDefinition.Blank(entry.Version), "application/pdf", "blank-form.pdf");
    }

    private static async Task<IResult> Create(HttpContext http, IFormsAccess access, FormsStore store, Guid id)
    {
        if (PersonalOwner(http, access) is not { } owner)
            return Results.Forbid();
        var form = await http.Request.ReadFormAsync(http.RequestAborted);
        if (ReadInput(form, id) is not { } input || !TryVersion(form, out var version))
            return InvalidInput(id);
        return store.Create(owner, id, version, input) is { } instance
            ? Results.Redirect($"/forms/instances/{instance:D}") : Results.NotFound();
    }

    private static IResult Reopen(HttpContext http, IFormsAccess access, FormsStore store, IAntiforgery antiforgery,
        Guid id, bool offerEnabled)
    {
        if (PersonalOwner(http, access) is not { } owner)
            return Results.Forbid();
        var instance = store.FindOwned(owner, id);
        if (instance is null)
            return Results.NotFound();
        var tokens = antiforgery.GetAndStoreTokens(http);
        return instance.TemplateId == VehicleTemplate.Id ? VehiclePages.Edit(tokens, instance.Input.Vehicle, instance.Id) :
            FormsPages.Edit(tokens, instance.Title, instance.TemplateId, instance.Version, instance.Input.Sample!, instance.Id,
                offerEnabled && store.CanOffer(instance.TemplateId, instance.Version));
    }

    private static IResult Instances(HttpContext http, IFormsAccess access, FormsStore store) =>
        PersonalOwner(http, access) is { } owner ? FormsPages.Instances(store.ListOwned(owner)) : Results.Forbid();

    private static async Task<IResult> Save(HttpContext http, IFormsAccess access, FormsStore store, Guid id)
    {
        if (PersonalOwner(http, access) is not { } owner)
            return Results.Forbid();
        var instance = store.FindOwned(owner, id);
        if (instance is null)
            return Results.NotFound();
        var form = await http.Request.ReadFormAsync(http.RequestAborted);
        if (ReadInput(form, instance.TemplateId) is not { } input)
            return InvalidInput(instance.TemplateId);
        return store.Save(owner, id, input)
            ? Results.Redirect($"/forms/instances/{id:D}") : Results.NotFound();
    }

    private static IResult Render(HttpContext http, IFormsAccess access, FormsStore store, Guid id, bool preview)
    {
        if (PersonalOwner(http, access) is not { } owner)
            return Results.Forbid();
        var instance = store.FindOwned(owner, id);
        if (instance is null)
            return Results.NotFound();
        if (instance.TemplateId == VehicleTemplate.Id && instance.Input.Vehicle is { } vehicle)
        {
            try
            {
                var bytes = VehiclePdf.Render(vehicle, instance.Version, http.RequestAborted);
                return Results.File(bytes, "application/pdf", preview ? null : "vehicle-authorization-v1.pdf");
            }
            catch (TemplateValueException)
            {
                return Results.BadRequest("One or more saved values do not fit the template.");
            }
        }

        if (preview || instance.Input.Sample is not { } sample)
            return Results.NotFound();
        var page = SampleDefinition.PageContent(instance.Version, sample);
        var pdf = PdfDocument.SinglePage(page);
        return Results.File(pdf, "application/pdf", "completed-form.pdf");
    }

    private static IResult Admin(HttpContext http, IFormsAccess access, FormsStore store, IAntiforgery antiforgery) =>
        IsAdmin(http, access)
            ? FormsPages.Manage(antiforgery.GetAndStoreTokens(http), store.Catalog(true).Where(entry => entry.Id != VehicleTemplate.Id)) : Results.Forbid();

    private static async Task<IResult> WriteTemplate(HttpContext http, IFormsAccess access, FormsStore store, Guid? id)
    {
        if (!IsAdmin(http, access))
            return Results.Forbid();
        var form = await http.Request.ReadFormAsync(http.RequestAborted);
        if (id == VehicleTemplate.Id)
            return Results.Forbid();
        var title = form["title"].ToString().Trim();
        var description = form["description"].ToString().Trim();
        var terms = form["terms"].ToString().Trim();
        if (title.Length is < 1 or > 100 || description.Length > 500 || terms.Length > 300 ||
            !TryVersion(form, out var version))
            return Results.BadRequest("Enter a title and a supported version within the field limits.");

        var entry = new CatalogEntry(id ?? Guid.NewGuid(), title, description, terms,
            form["active"] == "on", version,
            id == FormsPublication.SyntheticTemplateId && form["eligible"] == "on");
        return store.WriteTemplate(entry, id is null) ? Results.Redirect("/forms/admin") : Results.NotFound();
    }

    private static CatalogEntry? FindPublished(FormsStore store, Guid id) =>
        store.Catalog(false, id).SingleOrDefault();

    private static bool TryVersion(IFormCollection form, out int version) =>
        int.TryParse(form["version"], NumberStyles.None, CultureInfo.InvariantCulture, out version)
        && SampleDefinition.Supports(version);

    private static PrivateInput? ReadInput(IFormCollection form, Guid template) =>
        template == VehicleTemplate.Id
            ? VehicleInput.Read(form) is { } vehicle ? new(null, vehicle) : null
            : SampleInput.Read(form) is { } sample ? new(sample, null) : null;

    private static IResult InvalidInput(Guid template) => template == VehicleTemplate.Id
        ? Results.BadRequest("أكمل الحقول المطلوبة، وتحقق من التواريخ وترتيب بداية الصلاحية ونهايتها.")
        : Results.BadRequest("Enter 1 to 64 printable ASCII characters in each field and use the published template version.");

    private static bool IsAdmin(HttpContext http, IFormsAccess access) =>
        access.AuthenticatedUser(http.User) is { } user && access.MayManageCatalog(http.User, user);

    private static Owner? PersonalOwner(HttpContext http, IFormsAccess access) =>
        access.AuthenticatedUser(http.User) is { } user && access.PersonalWorkspace(user) is { } workspace
            ? new Owner(user, workspace) : null;
}
