using System.Security.Cryptography;
using ServiceHub.Forms;
using UglyToad.PdfPig;
using UglyToad.PdfPig.Content;
using Xunit;

namespace ServiceHub.Tests;

public sealed class PdfTemplateRendererTests
{
    private static readonly byte[] Blank = VehiclePdf.ReadAsset(VehiclePdf.BlankAsset);
    private static readonly byte[] Manifest = VehiclePdf.ReadAsset(VehiclePdf.FieldAsset);
    private static readonly byte[] Arabic = VehiclePdf.ReadAsset("NotoNaskhArabic-Regular.ttf");
    private static readonly byte[] Latin = VehiclePdf.ReadAsset("NotoSans-Regular.ttf");

    [Fact]
    public void ExactBlankAndManifestStayImmutableAndManualSignatureIsReserved()
    {
        Assert.Equal(VehiclePdf.PdfHash, Convert.ToHexString(SHA256.HashData(Blank)));
        Assert.Equal(VehiclePdf.ManifestHash, Convert.ToHexString(SHA256.HashData(Manifest)));
        var template = Describe();
        Assert.Equal(21, template.Fields.Length);
        Assert.Single(template.Fields, field => field.Name == "signature.manual" && !field.RenderValue);
        Assert.Equal(Blank, Render(new Dictionary<string, string>()));
        Assert.Equal(Blank, Render(new Dictionary<string, string> { ["driver.passportNumber"] = "" }));
        using var pdf = PdfDocument.Open(Blank);
        Assert.Equal(1, pdf.NumberOfPages);
        Assert.Equal(594.96, pdf.GetPage(1).Width, 2);
        Assert.Equal(841.92, pdf.GetPage(1).Height, 2);
    }

    [Theory]
    [InlineData("owner.fullName", "\u0627\u0644\u0639\u0631\u0628\u064a\u0629")]
    [InlineData("vehicle.registrationPlate", "TEST-42")]
    [InlineData("driver.fullName", "\u0633\u0627\u0626\u0642 TEST-42")]
    public void RenderedGlyphsAreAddedOnlyWithinTheNamedBorderlessRectangle(string name, string text)
    {
        var template = Describe();
        var field = Assert.Single(template.Fields, field => field.Name == name);
        var signature = Assert.Single(template.Fields, field => field.Name == "signature.manual");
        var rendered = Render(new Dictionary<string, string> { [name] = text });
        using var before = PdfDocument.Open(Blank);
        using var after = PdfDocument.Open(rendered);
        Assert.Equal(before.NumberOfPages, after.NumberOfPages);
        var oldPage = before.GetPage(1);
        var newPage = after.GetPage(1);
        Assert.Equal(oldPage.Width, newPage.Width, 2);
        Assert.Equal(oldPage.Height, newPage.Height, 2);
        var oldLetters = oldPage.Letters.ToLookup(Key);
        var newLetters = newPage.Letters.ToLookup(Key);
        // Independent PDF parser: original glyphs retain their coordinates and
        // newly introduced glyphs (including Arabic shaping) are in one field.
        foreach (var group in oldLetters)
            Assert.True(newLetters[group.Key].Count() >= group.Count());
        var additions = newLetters.SelectMany(group => group.Skip(oldLetters[group.Key].Count()))
            .Where(letter => !string.IsNullOrWhiteSpace(letter.Value)).ToArray();
        Assert.NotEmpty(additions);
        foreach (var letter in additions)
        {
            Assert.True(InRectangle(letter, field.Rect, newPage.Height), name);
            Assert.False(InRectangle(letter, signature.Rect, newPage.Height));
        }
        if (text.Contains("TEST-42", StringComparison.Ordinal))
        {
            // Read physical order of the Latin run, rather than assuming Arabic
            // text extraction order matches the display direction.
            var latin = additions.Where(letter => letter.Value.All(c => c is >= 'A' and <= 'Z' or >= '0' and <= '9' or '-'))
                .OrderBy(letter => letter.GlyphRectangle.BottomLeft.X);
            Assert.Equal("TEST-42", string.Concat(latin.Select(letter => letter.Value)));
        }
    }

    [Fact]
    public void RejectsUnknownFieldsManualSignatureOverflowAndInvalidDates()
    {
        foreach (var entry in new Dictionary<string, string>
        {
            ["surprise"] = "synthetic",
            ["signature.manual"] = "synthetic",
            ["owner.fullName"] = new string('W', 512),
            ["authorization.validFrom"] = "2030-02-30"
        })
            Assert.Throws<TemplateValueException>(() => Render(new Dictionary<string, string> { [entry.Key] = entry.Value }));
    }

    [Fact]
    public void RejectsTamperedAssetsAndInvalidVersionOrGeometryEvenWithMatchingHashes()
    {
        var altered = Manifest.ToArray();
        altered[0] ^= 1;
        Assert.Throws<InvalidDataException>(() => PdfTemplateRenderer.ReadManifest(Blank, altered,
            VehiclePdf.PdfHash, VehiclePdf.ManifestHash, VehiclePdf.BlankAsset));
        var alteredPdf = Blank.ToArray();
        alteredPdf[0] ^= 1;
        Assert.Throws<InvalidDataException>(() => PdfTemplateRenderer.ReadManifest(alteredPdf, Manifest,
            VehiclePdf.PdfHash, VehiclePdf.ManifestHash, VehiclePdf.BlankAsset));
        var raw = System.Text.Encoding.UTF8.GetString(Manifest);
        foreach (var invalid in new[]
        {
            raw.Replace("\"schemaVersion\": 1", "\"schemaVersion\": 2", StringComparison.Ordinal),
            raw.Replace("\"x\": 50.95", "\"x\": 999", StringComparison.Ordinal),
            raw.Replace("\"owner.address\"", "\"owner.fullName\"", StringComparison.Ordinal)
        })
        {
            Assert.NotEqual(raw, invalid);
            var bytes = System.Text.Encoding.UTF8.GetBytes(invalid);
            Assert.Throws<InvalidDataException>(() => PdfTemplateRenderer.ReadManifest(Blank, bytes,
                VehiclePdf.PdfHash, Convert.ToHexString(SHA256.HashData(bytes)), VehiclePdf.BlankAsset));
        }
    }

    private static TemplateManifest Describe() => PdfTemplateRenderer.ReadManifest(Blank, Manifest,
        VehiclePdf.PdfHash, VehiclePdf.ManifestHash, VehiclePdf.BlankAsset);

    private static byte[] Render(IReadOnlyDictionary<string, string> values) => PdfTemplateRenderer.Render(
        Blank, Manifest, VehiclePdf.PdfHash, VehiclePdf.ManifestHash, VehiclePdf.BlankAsset, values, Arabic, Latin);

    private static (string, double, double) Key(Letter letter) =>
        (letter.Value, Math.Round(letter.GlyphRectangle.BottomLeft.X, 1), Math.Round(letter.GlyphRectangle.BottomLeft.Y, 1));

    private static bool InRectangle(Letter letter, TemplateRectangle rect, double pageHeight)
    {
        var box = letter.GlyphRectangle;
        const double tolerance = .75;
        return box.Left >= rect.X - tolerance && box.Right <= rect.X + rect.Width + tolerance &&
            pageHeight - box.Top >= rect.Y - tolerance && pageHeight - box.Bottom <= rect.Y + rect.Height + tolerance;
    }
}