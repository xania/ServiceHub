using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using PdfSharp.Drawing;
using PdfSharp.Pdf.IO;
using SkiaSharp;
using Topten.RichTextKit;

namespace ServiceHub.Forms;

internal sealed record TemplateCoordinates(string Unit, string Origin, int PageIndexBase, float PageWidth, float PageHeight);
internal sealed record TemplateDefaults(float FontSizePt, float MinFontSizePt, string TextDirection,
    string HorizontalAlignment, string VerticalAlignment, string Overflow, string Border, string BlankValue);
internal sealed record TemplateRectangle(float X, float Y, float Width, float Height);
internal sealed record TemplateField(string Name, int Page, TemplateRectangle Rect, string InputMode,
    bool RenderValue, string? ValueFormat = null);
internal sealed record TemplateManifest(int SchemaVersion, string TemplateAsset, string TemplatePdfSha256,
    TemplateCoordinates CoordinateSystem, TemplateDefaults Defaults, TemplateField[] Fields);

internal sealed class TemplateValueException() : Exception("A supplied value does not fit the template field.");

/// <summary>Overlay values onto immutable, verified PDF assets. No browser, filesystem output, dynamic resources or network.</summary>
internal static class PdfTemplateRenderer
{
    private const float Padding = .25f;

    public static TemplateManifest ReadManifest(byte[] pdf, byte[] json, string expectedPdfHash,
        string expectedManifestHash, string assetName)
    {
        if (!string.Equals(Convert.ToHexString(SHA256.HashData(pdf)), expectedPdfHash, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(Convert.ToHexString(SHA256.HashData(json)), expectedManifestHash, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("PDF template identity mismatch.");
        var manifest = JsonSerializer.Deserialize<TemplateManifest>(json, new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
        }) ?? throw new InvalidDataException("Missing PDF template manifest.");
        var coords = manifest.CoordinateSystem;
        var defaults = manifest.Defaults;
        if (manifest.SchemaVersion != 1 || manifest.TemplateAsset != assetName ||
            !string.Equals(manifest.TemplatePdfSha256, expectedPdfHash, StringComparison.OrdinalIgnoreCase) ||
            coords is not { Unit: "point", Origin: "top-left", PageIndexBase: 1 } ||
            !Positive(coords.PageWidth) || !Positive(coords.PageHeight) ||
            defaults is not { TextDirection: "auto", HorizontalAlignment: "right", VerticalAlignment: "center",
                Overflow: "fit-or-validation-error", Border: "none", BlankValue: "leave-empty" } ||
            !Positive(defaults.FontSizePt) || !Positive(defaults.MinFontSizePt) ||
            defaults.MinFontSizePt > defaults.FontSizePt || defaults.FontSizePt > 72 ||
            manifest.Fields is not { Length: > 0 and <= 1000 })
            throw new InvalidDataException("Unsupported PDF template manifest.");
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var field in manifest.Fields)
        {
            if (field is null || string.IsNullOrWhiteSpace(field.Name) || !names.Add(field.Name) ||
                field.Page < 1 || field.Rect is not { } rect || !float.IsFinite(rect.X) ||
                !float.IsFinite(rect.Y) || rect.X < 0 || rect.Y < 0 ||
                !Positive(rect.Width) || !Positive(rect.Height) ||
                rect.X + rect.Width > coords.PageWidth || rect.Y + rect.Height > coords.PageHeight ||
                (field.RenderValue ? field.InputMode != "text" || field.ValueFormat is not (null or "date")
                    : field.InputMode != "manual-signature-reserved" || field.ValueFormat is not null))
                throw new InvalidDataException("Invalid PDF template field.");
        }
        return manifest;
    }

    public static byte[] Render(byte[] pdf, byte[] json, string expectedPdfHash, string expectedManifestHash,
        string assetName, IReadOnlyDictionary<string, string> values, byte[] arabicFont, byte[] latinFont,
        CancellationToken cancellationToken = default)
    {
        var manifest = ReadManifest(pdf, json, expectedPdfHash, expectedManifestHash, assetName);
        var fields = manifest.Fields.ToDictionary(field => field.Name, StringComparer.Ordinal);
        foreach (var (key, value) in values)
        {
            if (!fields.TryGetValue(key, out var field) || !field.RenderValue || value is null ||
                value.Length > 512 || value.Any(char.IsControl) ||
                (field.ValueFormat == "date" && value.Length != 0 &&
                    !DateOnly.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _)))
                throw new TemplateValueException();
        }
        cancellationToken.ThrowIfCancellationRequested();
        using var inputStream = new MemoryStream(pdf, writable: false);
        using var input = PdfReader.Open(inputStream, PdfDocumentOpenMode.Import);
        var coords = manifest.CoordinateSystem;
        if (input.PageCount == 0 || manifest.Fields.Any(field => field.Page > input.PageCount) ||
            input.Pages.Cast<PdfSharp.Pdf.PdfPage>().Any(page => page.Rotate != 0 ||
                Math.Abs(page.Width.Point - coords.PageWidth) > .02 || Math.Abs(page.Height.Point - coords.PageHeight) > .02))
            throw new InvalidDataException("PDF page geometry does not match its manifest.");
        if (values.Values.All(string.IsNullOrWhiteSpace))
            return pdf.ToArray();

        using var arabicData = SKData.CreateCopy(arabicFont);
        using var latinData = SKData.CreateCopy(latinFont);
        using var arabic = SKTypeface.FromData(arabicData) ?? throw new InvalidDataException("Missing embedded Arabic font.");
        using var latin = SKTypeface.FromData(latinData) ?? throw new InvalidDataException("Missing embedded Latin font.");
        var mapper = new EmbeddedMapper(arabic, latin);
        using var output = new PdfSharp.Pdf.PdfDocument();
        for (var pageIndex = 0; pageIndex < input.PageCount; pageIndex++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var page = output.AddPage(input.Pages[pageIndex]);
            var populated = manifest.Fields.Where(field => field.Page == pageIndex + 1 && field.RenderValue &&
                values.TryGetValue(field.Name, out var value) && !string.IsNullOrWhiteSpace(value)).ToArray();
            if (populated.Length == 0)
                continue;
            using var overlay = new MemoryStream();
            using (var document = SKDocument.CreatePdf(overlay))
            {
                var canvas = document.BeginPage(coords.PageWidth, coords.PageHeight);
                foreach (var field in populated)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    Paint(canvas, field.Rect, values[field.Name], manifest.Defaults, mapper, arabic, latin);
                }
                document.EndPage();
                document.Close();
            }
            overlay.Position = 0;
            using var form = XPdfForm.FromStream(overlay);
            using var graphics = XGraphics.FromPdfPage(page, XGraphicsPdfPageOptions.Append);
            graphics.DrawImage(form, 0, 0, page.Width.Point, page.Height.Point);
        }
        cancellationToken.ThrowIfCancellationRequested();
        using var result = new MemoryStream();
        output.Save(result, closeStream: false);
        return result.ToArray();
    }

    private static void Paint(SKCanvas canvas, TemplateRectangle rect, string value, TemplateDefaults defaults,
        EmbeddedMapper mapper, SKTypeface arabic, SKTypeface latin)
    {
        using var arabicCoverage = new SKFont(arabic, 12);
        using var latinCoverage = new SKFont(latin, 12);
        var elements = StringInfo.GetTextElementEnumerator(value);
        var runs = new List<(string Family, string Text)>();
        while (elements.MoveNext())
        {
            var text = elements.GetTextElement();
            string family;
            if (latinCoverage.GetGlyphs(text).All(glyph => glyph != 0))
                family = "latin";
            else if (arabicCoverage.GetGlyphs(text).All(glyph => glyph != 0))
                family = "arabic";
            else
                throw new TemplateValueException();
            if (runs.Count > 0 && runs[^1].Family == family)
                runs[^1] = (family, runs[^1].Text + text);
            else
                runs.Add((family, text));
        }

        for (var size = defaults.FontSizePt; size >= defaults.MinFontSizePt; size -= .25f)
        {
            var block = new TextBlock { FontMapper = mapper, BaseDirection = TextDirection.Auto,
                Alignment = TextAlignment.Left, EllipsisEnabled = false };
            try
            {
                foreach (var (family, text) in runs)
                    block.AddText(text, new Style { FontFamily = family, FontSize = size, TextColor = SKColors.Black });
                var width = block.MeasuredWidth;
                var height = block.MeasuredHeight;
                var ink = block.MeasuredOverhang;
                var left = Math.Max(0, ink.Left);
                var right = Math.Max(0, ink.Right);
                var top = Math.Max(0, ink.Top);
                var bottom = Math.Max(0, ink.Bottom);
                if (block.FontRuns.Any(run => !ReferenceEquals(run.Typeface, arabic) && !ReferenceEquals(run.Typeface, latin)) ||
                    block.FontRuns.Any(run => run.Glyphs.Any(glyph => glyph == 0)))
                    throw new TemplateValueException();
                if (block.Lines.Count != 1 || width + left + right + 2 * Padding > rect.Width ||
                    height + top + bottom + 2 * Padding > rect.Height)
                    continue;
                var x = rect.X + rect.Width - Padding - right - width;
                var y = rect.Y + (rect.Height - height - top - bottom) / 2 + top;
                // Fit is measured before drawing. Clip is an additional boundary,
                // not a fallback which would silently hide overflowing content.
                canvas.Save();
                canvas.ClipRect(new SKRect(rect.X, rect.Y, rect.X + rect.Width, rect.Y + rect.Height));
                block.Paint(canvas, new SKPoint(x, y));
                canvas.Restore();
                return;
            }
            finally { block.Clear(); }
        }
        throw new TemplateValueException();
    }

    private static bool Positive(float value) => float.IsFinite(value) && value > 0;

    private sealed class EmbeddedMapper(SKTypeface arabic, SKTypeface latin) : FontMapper
    {
        public override SKTypeface TypefaceFromStyle(IStyle style, bool ignoreFontVariants) =>
            style.FontFamily == "arabic" ? arabic : latin;
    }
}