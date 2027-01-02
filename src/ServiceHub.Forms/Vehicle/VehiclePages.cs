using System.Globalization;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Http;

namespace ServiceHub.Forms;

internal static class VehiclePages
{
    public static IResult Edit(AntiforgeryTokenSet tokens, VehicleInput? input, Guid? instance)
    {
        var action = instance is { } id ? $"/forms/instances/{id:D}" : $"/forms/templates/{VehicleTemplate.Id:D}";
        var token = $"""<input type="hidden" name="{E(tokens.FormFieldName)}" value="{E(tokens.RequestToken)}">""";
        var output = instance is null ? "" : $"""
            <form method="post" action="{action}/pdf">
                {token}<button formaction="{action}/preview">معاينة PDF</button>
                <button>تنزيل PDF</button>
            </form>
            """;
        return Html($"""
            <nav><a href="/forms">النماذج</a> · <a href="/forms/instances">نماذجي الخاصة</a></nav>
            <h1>{E(VehicleTemplate.Title)}</h1>
            <p>{Draft}</p>
            <form method="post" action="{action}">
                {token}<input type="hidden" name="version" value="{VehicleTemplate.Version}">
                {Sections(input, edit: true)}
                <button>حفظ النموذج الخاص</button>
            </form>
            {output}
            """, """
            body { max-width: 52rem; margin: 2rem auto; padding: 0 1rem; line-height: 1.6; font: 1.05rem system-ui; }
            fieldset { margin-block: 1rem; }
            label { display: block; margin-block: .45rem; }
            input { display: block; width: min(100%, 32rem); font: inherit; }
            button { margin-block: .5rem; font: inherit; }
            """);
    }

    public static string Document(VehicleInput? input, string fontBase64) => Markup($"""
        <h1>{E(VehicleTemplate.Title)}</h1>
        <p class="draft">{Draft}</p>
        {Sections(input, edit: false)}
        <p>اسم المالك وتوقيعه: <span class="signature"></span></p>
        """, $$"""
        @font-face { font-family: FormArabic; src: url(data:font/ttf;base64,{{fontBase64}}) format('truetype'); }
        @page { size: A4; margin: 14mm 17mm; }
        body { margin: 0; font: 12pt/1.35 FormArabic, Arial, sans-serif; color: #182333; }
        h1 { text-align: center; font-size: 20pt; margin: 0 0 4pt; }
        h2 { font-size: 14pt; padding: 2pt 0; margin: 8pt 0 2pt; border-bottom: 1px solid #778297; }
        p { margin: 3pt 0; }
        .draft { text-align: center; margin-bottom: 10pt; }
        dl { display: grid; grid-template-columns: repeat(2, minmax(0, 1fr)); margin: 0; gap: 2pt 14pt; }
        dl > div { display: grid; grid-template-columns: max-content minmax(0, 1fr); gap: 5pt; break-inside: avoid; }
        dl > .wide { grid-column: 1 / -1; }
        dd { margin: 0; border-bottom: 1px dotted #778297; overflow-wrap: anywhere; min-height: 16pt; }
        .signature { display: inline-block; width: 45%; border-bottom: 1px solid #778297; }
        """, print: true);

    private const string Draft = "مسودة خاصة يعدّها المستخدم بصياغة أولية.";

    private static string Sections(VehicleInput? input, bool edit) =>
        Section("الموكّل (مالك السيارة)", edit,
            new("ownerName", "الاسم الكامل", input?.OwnerName),
            new("ownerIdentity", "رقم الهوية الوطنية", input?.OwnerIdentity),
            new("ownerAddress", "العنوان", input?.OwnerAddress, Wide: true)) +
        Section("الموكّل له (السائق)", edit,
            new("driverName", "الاسم الكامل", input?.DriverName),
            new("driverIdentity", "رقم الهوية الوطنية", input?.DriverIdentity),
            new("passport", "رقم جواز السفر (اختياري)", input?.Passport, Optional: true),
            new("driverAddress", "العنوان", input?.DriverAddress, Wide: true)) +
        "<h2>الغرض من الوكالة</h2><p>يأذن مالك السيارة للسائق بقيادتها والسفر بها خارج المغرب والعودة بها، " +
        "والقيام بالإجراءات المرتبطة بالحدود والجمارك والتأمين عند الاقتضاء.</p>" +
        Section("مواصفات السيارة", edit,
            new("make", "الماركة", input?.Make),
            new("model", "الطراز", input?.Model),
            new("category", "الفئة", input?.Category),
            new("colour", "اللون", input?.Colour),
            new("plate", "رقم التسجيل", input?.Plate),
            new("vin", "رقم الهيكل", input?.Vin),
            new("firstRegistration", "تاريخ أول تسجيل", Date(input?.FirstRegistration), IsDate: true),
            new("registrationDocument", "معرّف وثيقة التسجيل", input?.RegistrationDocument)) +
        Section("الوجهات والمدة", edit,
            new("destinations", "البلدان أو الوجهات المسموح بها", input?.Destinations, Wide: true),
            new("validFrom", "بداية الصلاحية (شاملة)", Date(input?.ValidFrom), IsDate: true),
            new("validThrough", "نهاية الصلاحية (شاملة)", Date(input?.ValidThrough), IsDate: true)) +
        "<p>تقتصر الوكالة على الغرض والوجهات والمدة المحددة أعلاه، ولا تشمل نقل ملكية السيارة.</p>" +
        Section("التوقيع", edit,
            new("signedAt", "مكان التوقيع", input?.SignedAt),
            new("signedOn", "تاريخ التوقيع", Date(input?.SignedOn), IsDate: true));

    private static string Section(string title, bool edit, params Field[] fields) => edit
        ? $"<fieldset><legend>{E(title)}</legend>{string.Concat(fields.Select(EditField))}</fieldset>"
        : $"<h2>{E(title)}</h2><dl>{string.Concat(fields.Select(PrintField))}</dl>";

    private static string EditField(Field field)
    {
        var attributes = field.IsDate ? "type=\"date\" dir=\"ltr\""
            : $"""dir="auto" maxlength="{VehicleInput.TextLimit}" """;
        return $"""
            <label>{E(field.Label)}<input name="{field.Key}" {attributes} value="{E(field.Value)}" {(field.Optional ? "" : "required")}></label>
            """;
    }

    private static string PrintField(Field field) =>
        $"""<div class="{(field.Wide ? "wide" : "")}"><dt>{E(field.Label)}</dt><dd><bdi dir="{(field.IsDate ? "ltr" : "auto")}">{E(field.Value)}</bdi></dd></div>""";

    private static string? Date(DateOnly? date) =>
        date?.ToString(VehicleInput.DateFormat, CultureInfo.InvariantCulture);

    private static string E(string? value) => HtmlEncoder.Default.Encode(value ?? "");

    private static IResult Html(string body, string css) => Results.Content(Markup(body, css), "text/html; charset=utf-8");

    private static string Markup(string body, string css, bool print = false) => $"""
        <!doctype html>
        <html lang="ar" dir="rtl">
        <head><meta charset="utf-8"><meta name="viewport" content="width=device-width, initial-scale=1">
        {(print ? """<meta http-equiv="Content-Security-Policy" content="default-src 'none'; style-src 'unsafe-inline'; font-src data:">""" : "")}
        <title>{E(VehicleTemplate.Title)}</title><style>{css}</style></head>
        <body><main>{body}</main></body></html>
        """;

    private sealed record Field(string Key, string Label, string? Value, bool Optional = false, bool IsDate = false, bool Wide = false);
}
