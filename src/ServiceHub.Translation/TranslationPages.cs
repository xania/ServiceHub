using System.Text;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Http;

namespace ServiceHub.Translation;

internal static class TranslationPages
{
    public static IResult Index(HttpContext context, IAntiforgery antiforgery, TranslationOperations operations,
        ITranslationAssignmentAccess assignments)
    {
        if (operations.Owned() is not { } owned)
            return Results.NotFound();

        var token = Token(context, antiforgery);
        var html = new StringBuilder($"""
            <p><a href="{Encode(assignments.WorkflowPath)}">Subscriptions, assignments and awards</a></p>
            <h2>Create a private request</h2>
            {DraftForm(TranslationModule.PathFor(context, Guid.NewGuid()), token, null)}
            <h2>Your requests</h2><ul>
            """);
        foreach (var id in owned)
            Link(html, TranslationModule.PathFor(context, id), $"Request {id:D}");
        html.Append("</ul><h2>Translation work awarded to you</h2><ul>");
        foreach (var id in assignments.AwardedRequests())
            Link(html, TranslationModule.PathFor(context, id), $"Assignment {id:D}");
        html.Append("</ul>");
        return Page(html);
    }

    public static IResult Request(Guid id, HttpContext context, IAntiforgery antiforgery, TranslationOperations operations,
        ITranslationAssignmentAccess assignments)
    {
        var owned = operations.Owned(id);
        var request = owned ?? operations.Granted(id);
        if (request is null)
            return Results.NotFound();

        var path = TranslationModule.PathFor(context, id);
        var token = Token(context, antiforgery);
        var draft = request.Draft;
        var html = new StringBuilder($"""
            <p><a href="{Encode(context.Request.PathBase + "/translation")}">Translation requests</a></p>
            <h2>{Encode(draft.SourceLanguage)} to {Encode(draft.TargetLanguage)}</h2>
            <h3>Source documents</h3><ul>
            """);
        foreach (var file in draft.Files.Where(file => owned is not null || request.Shared.Contains(file.Id)))
            Link(html, $"{path}/documents/{file.Id:D}", file.Name);
        html.Append("</ul>");

        if (owned is not null)
            RenderOwner(html, path, token, request, assignments.WorkflowPath, assignments.HasConfirmedAward(id));
        else if (request.Delivery is null)
            html.Append($"""
                <h3>Deliver translations</h3>
                <form method="post" enctype="multipart/form-data" action="{Encode(path)}/results">{token}
                <input type="hidden" name="delivery" value="{Guid.NewGuid():D}">
                {FileInput}<button>Deliver privately</button></form>
                """);
        else
            html.Append("<p>Results delivered privately.</p>");
        return Page(html);
    }

    private static void RenderOwner(StringBuilder html, string path, string token, TranslationRequest request,
        string workflowPath, bool awarded)
    {
        var draft = request.Draft;
        if (!request.Frozen)
            html.Append(DraftForm(path, token, draft));
        if (!request.Closed && awarded)
            html.Append($"""
                <form method="post" action="{Encode(path)}/withdraw-access">{token}
                <button>End translator access</button></form>
                """);
        if (!request.Closed && !awarded)
        {
            html.Append($"""
                <h3>Offer to approved translators</h3>
                <form method="post" action="{Encode(path)}/publish">{token}
                <input type="hidden" name="revision" value="{draft.Revision:D}">
                <p>Choose which files the selected translator may download if you award the assignment.
                Publication locks these document versions.</p>
                """);
            foreach (var file in draft.Files)
            {
                var selected = request.Shared.Contains(file.Id);
                html.Append($"""
                    <label><input type="checkbox" name="share" value="{file.Id:D}" {(selected ? "checked" : "")}>
                    {Encode(file.Name)}</label>
                    """);
            }
            html.Append($"""
                <p>Discovery summary: {Encode(draft.Summary ?? "Language pair only")}</p>
                <label><input type="checkbox" name="confirm" value="yes" required>
                I confirm the discovery summary contains no personal or document information.</label>
                <button>{(request.Frozen ? "Retry publication" : "Publish")}</button></form>
                <p><a href="{Encode(workflowPath)}">Review interested translators and award</a></p>
                """);
        }
        if (request.Closed && !request.Accepted)
            html.Append("<p>Translator access ended.</p>");
        if (request.Delivery is not { } delivery)
            return;

        html.Append("<h3>Translated results</h3><ul>");
        foreach (var file in delivery.Files)
            Link(html, $"{path}/results/{file.Id:D}", file.Name);
        html.Append("</ul>");
        if (request.Accepted)
            html.Append("<p>Results accepted. Translator access has ended.</p>");
        else
            html.Append($"""
            <form method="post" action="{Encode(path)}/accept">{token}
            <button>Accept results and end translator access</button></form>
            """);
    }

    private const string FileInput = """
        <label>PDF or UTF-8 text files, up to 4 files of 2 MiB each
        <input type="file" name="files" accept=".pdf,.txt" multiple required></label>
        """;

    private static string DraftForm(string path, string token, TranslationDraft? draft)
    {
        var previous = draft is null ? "" : $"""<input type="hidden" name="previous" value="{draft.Revision:D}">""";
        return $"""
            <form method="post" enctype="multipart/form-data" action="{Encode(path)}/draft">{token}{previous}
            <input type="hidden" name="revision" value="{Guid.NewGuid():D}">
            <label>Source language code <input name="source" placeholder="en" value="{Encode(draft?.SourceLanguage ?? "")}" required></label>
            <label>Target language code <input name="target" placeholder="nl" value="{Encode(draft?.TargetLanguage ?? "")}" required></label>
            <label>Optional discovery summary <input name="summary" maxlength="300" value="{Encode(draft?.Summary ?? "")}"></label>
            {FileInput}<button>{(draft is null ? "Save private draft" : "Replace private draft")}</button></form>
            """;
    }

    private static void Link(StringBuilder html, string path, string name) =>
        html.Append($"""<li><a href="{Encode(path)}">{Encode(name)}</a></li>""");

    private static string Token(HttpContext context, IAntiforgery antiforgery)
    {
        var token = antiforgery.GetAndStoreTokens(context);
        return $"""<input type="hidden" name="{Encode(token.FormFieldName)}" value="{Encode(token.RequestToken!)}">""";
    }

    private static IResult Page(StringBuilder html) => Results.Content($"""
        <!doctype html><html lang="en"><meta charset="utf-8"><meta name="viewport" content="width=device-width">
        <title>Document translation</title><main><h1>Document translation</h1>{html}</main></html>
        """, "text/html; charset=utf-8");

    private static string Encode(string value) => HtmlEncoder.Default.Encode(value);
}
