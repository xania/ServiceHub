using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Http;

namespace ServiceHub.Forms;

internal static class FormsPages
{
    public static IResult Catalog(string query, IEnumerable<CatalogEntry> entries, bool isAdmin)
    {
        var published = string.Concat(entries.Select(entry =>
            $"""<li><a href="/forms/templates/{entry.Id:D}">{Encode(entry.Title)}</a> <a href="/forms/templates/{entry.Id:D}/blank">Blank PDF</a><p>{Encode(entry.Description)}</p></li>"""));
        var admin = isAdmin ? """<p><a href="/forms/admin">Manage templates</a></p>""" : "";
        return Page("Forms", $"""
            <form method="get" action="/forms">
              <label>Search templates <input name="q" maxlength="200" value="{Encode(query)}"></label>
              <button>Search</button>
            </form>
            <p><a href="/forms/instances">Your private forms</a></p>
            {admin}
            <h2>Published templates</h2>
            {(published.Length == 0 ? "<p>No matching templates.</p>" : $"<ul>{published}</ul>")}
            """);
    }

    public static IResult Instances(IEnumerable<FormSummary> owned)
    {
        var instances = string.Concat(owned.Select(form =>
            $"""<li><a href="/forms/instances/{form.Id:D}">{Encode(form.Title)}{(form.Label.Length == 0 ? "" : $" · {Encode(form.Label)}")}</a></li>"""));
        return Page("Your private forms",
            instances.Length == 0 ? "<p>No saved forms.</p>" : $"<ul>{instances}</ul>");
    }

    public static IResult Edit(AntiforgeryTokenSet tokens, string title, Guid template, int version,
        SampleInput input, Guid? instance, bool canOffer = false)
    {
        var action = instance is { } id ? $"/forms/instances/{id:D}" : $"/forms/templates/{template:D}";
        var download = instance is null ? "" : $"""
            <form method="post" action="{action}/pdf">{Token(tokens)}<button>Generate and download saved PDF</button></form>
            """;
        return Page(title, $"""
            <p>Template version {version}</p>
            <form method="post" action="{action}">
              {Token(tokens)}
              <input type="hidden" name="version" value="{version}">
              <p>Use printable ASCII characters.</p>
              <p><label>Label <input name="label" value="{Encode(input.Label)}" required maxlength="64"></label></p>
              <p><label>Reference <input name="reference" value="{Encode(input.Reference)}" required maxlength="64"></label></p>
              <button>Save private form</button>
            </form>
            {download}
            {(canOffer ? $"""<p><a href="{action}/offer">Offer as assignment</a></p>""" : "")}
            """);
    }

    public static IResult Manage(AntiforgeryTokenSet tokens, IEnumerable<CatalogEntry> entries) =>
        Page("Manage form templates", TemplateEditor(tokens, null) +
            string.Concat(entries.Select(entry => TemplateEditor(tokens, entry))));

    private static string TemplateEditor(AntiforgeryTokenSet tokens, CatalogEntry? entry)
    {
        var action = entry is null ? "/forms/admin" : $"/forms/admin/{entry.Id:D}";
        return $"""
            <section>
            <h2>{Encode(entry?.Title ?? "New sample template")}</h2>
            <form method="post" action="{action}">
              {Token(tokens)}
              <p><label>Title <input name="title" value="{Encode(entry?.Title)}" maxlength="100" required></label></p>
              <p><label>Description <input name="description" value="{Encode(entry?.Description)}" maxlength="500"></label></p>
              <p><label>Search terms <input name="terms" value="{Encode(entry?.Terms)}" maxlength="300"></label></p>
              <p><label>Sample template version <select name="version">
                <option value="1">1</option>
                <option value="2" {(entry?.Version == 2 ? "selected" : "")}>2</option>
              </select></label></p>
              <p><label><input type="checkbox" name="active" {(entry?.Active == true ? "checked" : "")}> Published</label></p>
              {(entry?.Id == FormsPublication.SyntheticTemplateId ? Eligibility(entry) : "")}
              <button>Save template</button>
            </form>
            </section>
            """;
    }

    private static string Eligibility(CatalogEntry entry) =>
        $"""<p><label><input type="checkbox" name="eligible" {(entry.AssignmentEligible ? "checked" : "")}> Allow assignment offers</label></p>""";

    private static string Token(AntiforgeryTokenSet tokens) =>
        $"""<input type="hidden" name="{Encode(tokens.FormFieldName)}" value="{Encode(tokens.RequestToken)}">""";

    private static string Encode(string? value) => HtmlEncoder.Default.Encode(value ?? "");

    private static IResult Page(string title, string body) => Results.Content($"""
        <!doctype html>
        <html lang="en">
        <head><meta charset="utf-8"><meta name="viewport" content="width=device-width, initial-scale=1">
        <title>{Encode(title)}</title></head>
        <body><nav><a href="/forms">Forms</a></nav><main><h1>{Encode(title)}</h1>{body}</main></body>
        </html>
        """, "text/html; charset=utf-8");
}
