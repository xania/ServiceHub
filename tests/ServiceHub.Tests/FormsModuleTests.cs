using System.Net;
using System.Security.Claims;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using ServiceHub.Forms;
using Xunit;

namespace ServiceHub.Tests;

public sealed class FormsModuleTests
{
    [Fact]
    public async Task MinimalHostEnforcesPrivateOwnershipAndPinsTheSavedVersion()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            await ExerciseHost(FormsModule.DatabasePath(directory.FullName));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task VehicleDraftIsOwnerOnlyAndRendersFromSavedValues()
    {
        const string template = "/forms/templates/226a908c-10b8-4d07-afcd-8bb7506abf6c";
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var path = FormsModule.DatabasePath(directory.FullName);
            var owner = Guid.NewGuid();
            var member = Guid.NewGuid();
            var admin = Guid.NewGuid();
            var access = new TestAccess(owner, member, admin);
            string instance;
            await using (var app = await Start(path, access))
            {
                using var client = app.GetTestClient();
                foreach (var term in new[] { "وكالة سيارة", "volmacht buitenland", "procuration véhicule" })
                    Assert.Contains(template, await Read(client, "/forms?q=" + Uri.EscapeDataString(term), owner));

                await AssertStatus(HttpStatusCode.Unauthorized, Send(client, template + "/blank", null));
                using var blank = await Send(client, template + "/blank", owner);
                Assert.Equal(VehiclePdf.Blank(), await blank.Content.ReadAsByteArrayAsync());
                Assert.True(blank.Headers.CacheControl?.NoStore);

                var ownerToken = await GetToken(client, template, owner);
                var adminToken = await GetToken(client, "/forms/admin", admin);
                var adminRoute = "/forms/admin/" + template.Split('/')[^1];
                await AssertStatus(HttpStatusCode.Forbidden, Send(client, adminRoute, owner, ownerToken, Metadata(1, true)));
                await AssertStatus(HttpStatusCode.Forbidden, Send(client, adminRoute, admin, adminToken, Metadata(1, true)));

                await AssertStatus(HttpStatusCode.BadRequest, Send(client, template, owner, ownerToken, VehicleFields(ownerName: "")));
                await AssertStatus(HttpStatusCode.BadRequest, Send(client, template, owner, ownerToken, VehicleFields(through: "2030-02-29")));
                await AssertStatus(HttpStatusCode.BadRequest, Send(client, template, owner, ownerToken, VehicleFields(through: "2030-01-01")));
                await AssertStatus(HttpStatusCode.BadRequest, Send(client, template, owner, ownerToken, VehicleFields(ownerName: "Data\u202E123")));
                using var created = await Send(client, template, owner, ownerToken, VehicleFields());
                Assert.Equal(HttpStatusCode.Redirect, created.StatusCode);
                instance = created.Headers.Location!.OriginalString;

                foreach (var actor in new[] { member, admin })
                {
                    var actorToken = await GetToken(client, template, actor);
                    Assert.DoesNotContain(instance, await Read(client, "/forms/instances", actor));
                    await AssertStatus(HttpStatusCode.NotFound, Send(client, instance, actor));
                    await AssertStatus(HttpStatusCode.NotFound, Send(client, instance, actor, actorToken, VehicleFields()));
                    await AssertStatus(HttpStatusCode.NotFound, Send(client, instance + "/pdf", actor, actorToken, []));
                    await AssertStatus(HttpStatusCode.NotFound, Send(client, instance + "/preview", actor, actorToken, []));
                }

                await AssertStatus(HttpStatusCode.Redirect, Send(client, instance, owner, ownerToken,
                    VehicleFields(ownerName: "مالك تجريبي Sample Owner", passport: "TEST-P-01")));
            }

            await using var restarted = await Start(path, access);
            using var afterRestart = restarted.GetTestClient();
            var page = await Read(afterRestart, instance, owner);
            Assert.Contains("dir=\"rtl\"", page);
            Assert.Contains("مالك تجريبي Sample Owner", WebUtility.HtmlDecode(page));
            Assert.Contains("TEST-P-01", page);
            Assert.Contains("TEST-42", page);
            var token = await GetToken(afterRestart, instance, owner);
            foreach (var action in new[] { "/preview", "/pdf" })
            {
                using var pdf = await Send(afterRestart, instance + action, owner, token, [new("ownerName", "Ignored")]);
                Assert.Equal(HttpStatusCode.OK, pdf.StatusCode);
                Assert.Equal("application/pdf", pdf.Content.Headers.ContentType?.MediaType);
                Assert.True(pdf.Headers.CacheControl?.NoStore);
                Assert.Equal(action == "/pdf" ? "attachment" : null, pdf.Content.Headers.ContentDisposition?.DispositionType);
                using var rendered = UglyToad.PdfPig.PdfDocument.Open(await pdf.Content.ReadAsByteArrayAsync());
                Assert.Equal(1, rendered.NumberOfPages);
            }

            Assert.Equal(path, Assert.Single(Directory.GetFiles(directory.FullName)));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    private static KeyValuePair<string, string>[] VehicleFields(string ownerName = "مالك تجريبي",
        string passport = "", string through = "2030-01-02") =>
    [
        new("version", "1"), new("ownerName", ownerName), new("ownerIdentity", "TEST-OWNER"),
        new("ownerAddress", "عنوان تجريبي"), new("driverName", "سائق تجريبي Sample Driver"),
        new("driverIdentity", "TEST-DRIVER"), new("passport", passport), new("driverAddress", "Synthetic Address"),
        new("make", "Test Make"), new("model", "Test Model"), new("category", "تجريبية"), new("colour", "أزرق"),
        new("plate", "TEST-42"), new("vin", "SYNTHETIC-VIN"), new("firstRegistration", "2020-01-01"),
        new("registrationDocument", "TEST-DOC"), new("destinations", "وجهة تجريبية Test Destination"),
        new("validFrom", "2030-01-02"), new("validThrough", through), new("signedAt", "مكان تجريبي"),
        new("signedOn", "2030-01-01")
    ];

    private static async Task ExerciseHost(string path)
    {
        var owner = Guid.NewGuid();
        var other = Guid.NewGuid();
        var member = Guid.NewGuid();
        var admin = Guid.NewGuid();
        var access = new TestAccess(owner, member, admin);
        string template;
        string instance;

        await using (var app = await Start(path, access))
        {
            using var client = app.GetTestClient();
            await AssertStatus(HttpStatusCode.Unauthorized, Send(client, "/forms", null));
            await AssertStatus(HttpStatusCode.Forbidden, Send(client, "/forms/admin", owner));

            var adminForm = await GetToken(client, "/forms/admin", admin);
            await AssertStatus(HttpStatusCode.Redirect, Send(client, "/forms/admin", admin, adminForm, Metadata(1, true)));
            template = Extract(await Read(client, "/forms?q=TRAINING+depot", owner),
                "href=\"(/forms/templates/[a-f0-9-]+)\"");
            Assert.DoesNotContain(template, await Read(client, "/forms?q=unrelated", owner));

            using var blank = await Send(client, template + "/blank", owner);
            Assert.Equal("application/pdf", blank.Content.Headers.ContentType?.MediaType);
            Assert.Contains("Sample record - version 1", await blank.Content.ReadAsStringAsync());
            var ownerForm = await GetToken(client, template, owner);
            await AssertStatus(HttpStatusCode.Forbidden, Send(client, "/forms/admin", owner, ownerForm, Metadata(1, true)));
            await AssertStatus(HttpStatusCode.BadRequest, Send(client, template, owner, default, Fields()));
            await AssertStatus(HttpStatusCode.BadRequest, Send(client, template, owner, ownerForm, Fields(label: "")));
            using var created = await Send(client, template, owner, ownerForm, Fields());
            Assert.Equal(HttpStatusCode.Redirect, created.StatusCode);
            instance = created.Headers.Location!.OriginalString;
            Assert.NotEqual(template.Split('/')[^1], instance.Split('/')[^1]);
            Assert.Contains("Synthetic depot", await Read(client, instance, owner));
            Assert.Contains(instance, await Read(client, "/forms/instances", owner));
            Assert.DoesNotContain("Synthetic depot", await Read(client, "/forms", owner));

            foreach (var actor in new[] { other, member, admin })
            {
                var actorForm = await GetToken(client, template, actor);
                Assert.DoesNotContain(instance, await Read(client, "/forms/instances", actor));
                await AssertStatus(HttpStatusCode.NotFound, Send(client, instance, actor));
                await AssertStatus(HttpStatusCode.NotFound, Send(client, instance, actor, actorForm, Fields()));
                await AssertStatus(HttpStatusCode.NotFound, Send(client, instance + "/pdf", actor, actorForm, []));
            }

            await AssertStatus(HttpStatusCode.Unauthorized, Send(client, instance, null));
            await AssertStatus(HttpStatusCode.Unauthorized, Send(client, instance + "/pdf", null, ownerForm, []));
            await AssertStatus(HttpStatusCode.MethodNotAllowed, Send(client, instance + "/pdf", owner));
            await AssertStatus(HttpStatusCode.NotFound, Send(client, "/forms/instances/%2e%2e%2fnot-a-guid", owner));
            await AssertStatus(HttpStatusCode.NotFound, Send(client, "/forms/instances/" + Guid.NewGuid(), owner));
            await AssertStatus(HttpStatusCode.Redirect, Send(client, instance, owner, ownerForm, Fields(label: "Edited (sample)")));

            var adminRoute = "/forms/admin/" + template.Split('/')[^1];
            await AssertStatus(HttpStatusCode.Redirect, Send(client, adminRoute, admin, adminForm, Metadata(2, true)));
            Assert.Contains(template, await Read(client, "/forms", admin));
            await AssertStatus(HttpStatusCode.NotFound, Send(client, template, owner, ownerForm, Fields()));
            await AssertStatus(HttpStatusCode.Redirect, Send(client, adminRoute, admin, adminForm, Metadata(2, false)));
            Assert.DoesNotContain(template, await Read(client, "/forms", owner));
            await AssertStatus(HttpStatusCode.NotFound, Send(client, template, owner, ownerForm, Fields(version: "2")));
            Assert.DoesNotContain("Edited", await Read(client, "/forms/admin", admin));
        }

        SimulatePreviousFormsSchema(path);
        await using var restarted = await Start(path, access);
        using var afterRestart = restarted.GetTestClient();
        Assert.Contains("/forms/templates/226a908c-10b8-4d07-afcd-8bb7506abf6c",
            await Read(afterRestart, "/forms?q=volmacht", owner));
        var html = await Read(afterRestart, instance, owner);
        Assert.Contains("Edited (sample)", html);
        Assert.Contains(template.Split('/')[^1], await Read(afterRestart, "/forms/admin", admin));
        var restartedToken = await GetToken(afterRestart, instance, owner);
        using var pdf = await Send(afterRestart, instance + "/pdf", owner, restartedToken, []);
        Assert.Equal(HttpStatusCode.OK, pdf.StatusCode);
        Assert.Equal("application/pdf", pdf.Content.Headers.ContentType?.MediaType);
        Assert.True(pdf.Headers.CacheControl?.NoStore);
        var data = await pdf.Content.ReadAsStringAsync();
        Assert.StartsWith("%PDF-", data);
        Assert.Contains("Sample record - version 1", data);
        Assert.Contains(@"Edited \(sample\)", data);
        Assert.Equal(path, Assert.Single(Directory.GetFiles(Path.GetDirectoryName(path)!)));

        var separateStore = FormsModule.DatabasePath(Path.Combine(Path.GetDirectoryName(path)!, "separate"));
        await using var isolated = await Start(separateStore, access);
        using var isolatedClient = isolated.GetTestClient();
        await AssertStatus(HttpStatusCode.NotFound, Send(isolatedClient, instance, owner));
        Assert.DoesNotContain(template.Split('/')[^1], await Read(isolatedClient, "/forms/admin", admin));
    }

    [Fact]
    public void VehicleMigrationPreservesExistingPublicationRevisionAndSourceEligibility()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var path = FormsModule.DatabasePath(directory.FullName);
            FormsModule.Initialize(path);
            FormsModule.SeedPublishableSample(path);
            var owner = new Owner(Guid.NewGuid(), Guid.NewGuid());
            var store = new FormsStore(path);
            var instance = store.Create(owner, FormsPublication.SyntheticTemplateId, 1,
                new(new("Synthetic sample", "TEST-01"), null))!.Value;
            var before = store.FindPublication(owner, instance)!.Value;

            // Emulate a pre-vehicle v52001 database already used by Forms offers.
            SimulatePreviousFormsSchema(path);
            FormsModule.Initialize(path);
            var after = store.FindPublication(owner, instance)!.Value;
            Assert.Equal(before.PublicationId, after.PublicationId);
            Assert.Equal(before.Revision, after.Revision);
            Assert.True(store.CanOffer(FormsPublication.SyntheticTemplateId, 1));
            Assert.False(store.CanOffer(VehicleTemplate.Id, VehicleTemplate.Version));
            Assert.False(store.Catalog(true, VehicleTemplate.Id).Single().AssignmentEligible);

            // The source-revision trigger must continue to invalidate edited offers.
            Assert.True(store.Save(owner, instance, new(new("Edited synthetic sample", "TEST-02"), null)));
            var edited = store.FindPublication(owner, instance)!.Value;
            Assert.Equal(before.PublicationId, edited.PublicationId);
            Assert.NotEqual(before.Revision, edited.Revision);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    private static void SimulatePreviousFormsSchema(string path)
    {
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path, Pooling = false
        }.ToString());
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            DELETE FROM templates WHERE id = '226a908c-10b8-4d07-afcd-8bb7506abf6c';
            ALTER TABLE instances DROP COLUMN vehicle_input;
            PRAGMA user_version = 52001;
            """;
        command.ExecuteNonQuery();
    }

    private static async Task<WebApplication> Start(string path, TestAccess access)
    {
        FormsModule.Initialize(path);
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            ContentRootPath = Path.GetDirectoryName(path)
        });
        builder.WebHost.UseTestServer();
        builder.Services.AddAuthentication("Synthetic").AddScheme<AuthenticationSchemeOptions, SyntheticAuthentication>(
            "Synthetic", _ => { });
        builder.Services.AddAuthorization();
        builder.Services.AddDataProtection().UseEphemeralDataProtectionProvider();
        builder.Services.AddSingleton<IFormsAccess>(access);
        builder.Services.AddForms(path);
        var app = builder.Build();
        app.MapForms();
        await app.StartAsync();
        return app;
    }

    private static KeyValuePair<string, string>[] Metadata(int version, bool active) =>
    [
        new("title", "Sample Registry"), new("description", "Example only"),
        new("terms", "training depot"), new("version", version.ToString()),
        new("active", active ? "on" : ""), new("eligible", "on")
    ];

    private static KeyValuePair<string, string>[] Fields(string label = "Synthetic depot", string version = "1") =>
        [new("label", label), new("reference", "Training-123"), new("version", version)];

    private static async Task<HttpResponseMessage> Send(HttpClient client, string url, Guid? actor,
        (string? Cookie, string? Token) credentials = default, KeyValuePair<string, string>[]? fields = null)
    {
        using var request = new HttpRequestMessage(fields is null ? HttpMethod.Get : HttpMethod.Post, url);
        if (actor is { } id)
            request.Headers.Add("X-Synthetic-User", id.ToString("D"));
        if (credentials.Cookie is { } cookie)
            request.Headers.Add("Cookie", cookie);
        if (fields is not null)
            request.Content = new FormUrlEncodedContent(fields.Append(new("__RequestVerificationToken", credentials.Token ?? "")));
        return await client.SendAsync(request);
    }

    private static async Task<string> Read(HttpClient client, string path, Guid actor)
    {
        using var response = await Send(client, path, actor);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadAsStringAsync();
    }

    private static async Task<(string Cookie, string Token)> GetToken(HttpClient client, string path, Guid actor)
    {
        using var response = await Send(client, path, actor);
        response.EnsureSuccessStatusCode();
        return (response.Headers.GetValues("Set-Cookie").Single().Split(';')[0],
            Extract(await response.Content.ReadAsStringAsync(), "name=\"__RequestVerificationToken\" value=\"([^\"]+)\""));
    }

    private static string Extract(string html, string pattern)
    {
        var match = Regex.Match(html, pattern);
        Assert.True(match.Success);
        return match.Groups[1].Value;
    }

    private static async Task AssertStatus(HttpStatusCode expected, Task<HttpResponseMessage> pending)
    {
        using var response = await pending;
        Assert.Equal(expected, response.StatusCode);
    }

    private sealed class TestAccess(Guid owner, Guid member, Guid admin) : IFormsAccess
    {
        public Guid? AuthenticatedUser(ClaimsPrincipal principal) =>
            Guid.TryParse(principal.FindFirstValue(ClaimTypes.NameIdentifier), out var id) ? id : null;

        // Exercise defense in depth by giving this member the same workspace key as the owner.
        public Guid? PersonalWorkspace(Guid userId) => userId == member ? owner : userId;
        public bool MayManageCatalog(ClaimsPrincipal principal, Guid userId) => userId == admin;
    }

    private sealed class SyntheticAuthentication(IOptionsMonitor<AuthenticationSchemeOptions> options,
        ILoggerFactory logger, System.Text.Encodings.Web.UrlEncoder encoder)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            if (!Guid.TryParse(Request.Headers["X-Synthetic-User"], out var id))
                return Task.FromResult(AuthenticateResult.NoResult());
            var identity = new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, id.ToString("D"))], Scheme.Name);
            return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new(identity), Scheme.Name)));
        }
    }
}
