using System.Globalization;

namespace ServiceHub.Forms;

internal static class VehiclePdf
{
    public const string BlankAsset = "vehicle-authorization-ar-blank.pdf";
    public const string FieldAsset = "vehicle-authorization-ar-fields.json";
    public const string PdfHash = "9924657FF890995E3B13DD96F0E2583DCEAB32EC312275744EB5C852A542BB34";
    public const string ManifestHash = "806FFB250D5844E91FC88F6A08DE38D5A6A0067C72C3924464F9A28CF4FCD1BF";

    public static byte[] ReadAsset(string file)
    {
        using var stream = VehicleTemplate.Asset(file);
        using var bytes = new MemoryStream();
        stream.CopyTo(bytes);
        return bytes.ToArray();
    }

    public static byte[] Blank()
    {
        var pdf = ReadAsset(BlankAsset);
        _ = PdfTemplateRenderer.ReadManifest(pdf, ReadAsset(FieldAsset), PdfHash, ManifestHash, BlankAsset);
        return pdf;
    }

    public static byte[] Render(VehicleInput input, int version, CancellationToken cancellationToken)
    {
        if (version != VehicleTemplate.Version)
            throw new InvalidDataException("Unknown vehicle template version.");
        static string Date(DateOnly date) => date.ToString(VehicleInput.DateFormat, CultureInfo.InvariantCulture);
        var values = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["owner.fullName"] = input.OwnerName, ["owner.nationalId"] = input.OwnerIdentity,
            ["owner.address"] = input.OwnerAddress, ["driver.fullName"] = input.DriverName,
            ["driver.nationalId"] = input.DriverIdentity, ["driver.passportNumber"] = input.Passport,
            ["driver.address"] = input.DriverAddress, ["vehicle.makeModel"] = input.Make + " " + input.Model,
            ["vehicle.category"] = input.Category, ["vehicle.color"] = input.Colour,
            ["vehicle.registrationPlate"] = input.Plate, ["vehicle.vin"] = input.Vin,
            ["vehicle.firstRegistrationDate"] = Date(input.FirstRegistration),
            ["vehicle.registrationDocumentNumber"] = input.RegistrationDocument,
            ["authorization.destinations"] = input.Destinations, ["authorization.validFrom"] = Date(input.ValidFrom),
            ["authorization.validUntil"] = Date(input.ValidThrough), ["authorization.signingPlace"] = input.SignedAt,
            ["authorization.signingDate"] = Date(input.SignedOn), ["owner.signaturePrintedName"] = input.OwnerName
        };
        return PdfTemplateRenderer.Render(ReadAsset(BlankAsset), ReadAsset(FieldAsset), PdfHash, ManifestHash,
            BlankAsset, values, ReadAsset("NotoNaskhArabic-Regular.ttf"), ReadAsset("NotoSans-Regular.ttf"), cancellationToken);
    }
}