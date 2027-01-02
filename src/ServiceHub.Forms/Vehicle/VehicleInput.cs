using System.Globalization;
using Microsoft.AspNetCore.Http;

namespace ServiceHub.Forms;

internal sealed record VehicleInput(
    string OwnerName, string OwnerIdentity, string OwnerAddress,
    string DriverName, string DriverIdentity, string Passport, string DriverAddress,
    string Make, string Model, string Category, string Colour, string Plate, string Vin,
    DateOnly FirstRegistration, string RegistrationDocument, string Destinations,
    DateOnly ValidFrom, DateOnly ValidThrough, string SignedAt, DateOnly SignedOn)
{
    public const int TextLimit = 120;
    public const string DateFormat = "yyyy-MM-dd";

    public static VehicleInput? Read(IFormCollection form)
    {
        string Get(string key) => form[key].Count == 1 ? form[key][0]!.Trim() : "";
        DateOnly? Date(string key) =>
            DateOnly.TryParseExact(Get(key), DateFormat, CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)
                ? date : null;

        var ownerName = Get("ownerName");
        var ownerIdentity = Get("ownerIdentity");
        var ownerAddress = Get("ownerAddress");
        var driverName = Get("driverName");
        var driverIdentity = Get("driverIdentity");
        var passport = Get("passport");
        var driverAddress = Get("driverAddress");
        var make = Get("make");
        var model = Get("model");
        var category = Get("category");
        var colour = Get("colour");
        var plate = Get("plate");
        var vin = Get("vin");
        var registrationDocument = Get("registrationDocument");
        var destinations = Get("destinations");
        var signedAt = Get("signedAt");
        string[] required = [ownerName, ownerIdentity, ownerAddress, driverName, driverIdentity, driverAddress,
            make, model, category, colour, plate, vin, registrationDocument, destinations, signedAt];

        if (!required.All(IsText) || form["passport"].Count > 1 ||
            (passport.Length != 0 && !IsText(passport)) ||
            Date("firstRegistration") is not { } registered || Date("validFrom") is not { } from ||
            Date("validThrough") is not { } through || through < from || Date("signedOn") is not { } signed)
            return null;

        return new(ownerName, ownerIdentity, ownerAddress, driverName, driverIdentity, passport, driverAddress,
            make, model, category, colour, plate, vin, registered, registrationDocument, destinations,
            from, through, signedAt, signed);
    }

    private static bool IsText(string value) => value.Length is > 0 and <= TextLimit &&
        value.EnumerateRunes().All(rune => System.Text.Rune.GetUnicodeCategory(rune) is not
            (UnicodeCategory.Control or UnicodeCategory.Format or UnicodeCategory.LineSeparator or
             UnicodeCategory.ParagraphSeparator or UnicodeCategory.OtherNotAssigned) && rune.Value != 0xfffd);
}

internal static class VehicleTemplate
{
    public static Guid Id => new("226a908c-10b8-4d07-afcd-8bb7506abf6c");
    public const int Version = 1;
    public const string Title = "وكالة خاصة بسياقة سيارة والسفر بها خارج المغرب";
    public static CatalogEntry Entry => new(Id, Title, "مسودة خاصة · Private draft",
        "وكالة تفويض سياقة سيارة السفر خارج المغرب vehicle authorization travel abroad volmacht auto buitenland procuration véhicule voyage étranger",
        true, Version, false);

    public static Stream Asset(string name) =>
        typeof(VehicleTemplate).Assembly.GetManifestResourceStream($"ServiceHub.Forms.Vehicle.{name}")
        ?? throw new InvalidOperationException("The vehicle template asset is unavailable.");
}
