using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Encodings.Web;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using ServiceHub.Assignments;
using ServiceHub.Translation;
using ServiceHub.Web;
using Xunit;

namespace ServiceHub.Tests;

public sealed class TranslationModuleTests : IDisposable
{
    private static readonly Guid Owner = Guid.Parse("089db846-c2ac-4782-9d67-8bf92bb87f85");
    private static readonly Guid First = Guid.Parse("c919fe2a-1498-4b05-b751-668084e4f139");
    private static readonly Guid Second = Guid.Parse("750e62d7-193b-40d8-8e62-3dd0c648e106");
    private static readonly Guid Other = Guid.Parse("91af3a2e-cd92-4a72-b0b5-5251264635cf");
    private static readonly Guid Unsubscribed = Guid.Parse("c1572823-10f6-4a63-ba3a-6b474efda038");
    private static readonly Guid WrongType = Guid.Parse("767aefc6-b2d7-41c1-b645-2e780a009aeb");
    private static string Api => $"/workspaces/{TranslationHost.Marketplace:D}/assignments/api";
    private readonly string directory = Path.Combine(Path.GetTempPath(), $"translation-tests-{Guid.NewGuid():N}");

    [Fact]
    public async Task PrivateDraftToAwardedTranslationAndAcceptance()
    {
        await using var host = await Start();
        using var owner = Client(host, Owner);
        using var first = Client(host, First);
        using var second = Client(host, Second);
        using var other = Client(host, Other);
        using var unsubscribed = Client(host, Unsubscribed);
        using var anonymous = host.GetTestClient();

        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync("/translation")).StatusCode);
        var types = await first.GetFromJsonAsync<AssignmentType[]>($"{Api}/subscription-types");
        Assert.Contains(types!, type => type.AssignmentTypeId == TranslationType.Id);
        await Subscribe(first, TranslationType.Id);
        await Subscribe(second, TranslationType.Id);
        await Subscribe(unsubscribed, WrongType);
        Assert.Equal(HttpStatusCode.NotFound,
            (await other.PutAsync($"{Api}/subscriptions/{TranslationType.Id:D}", null)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await owner.PostAsJsonAsync($"{Api}/drafts",
            new CreateAssignmentDraft(TranslationType.Id, "Synthetic", "Synthetic"))).StatusCode);

        var id = Guid.NewGuid();
        var revision = Guid.NewGuid();
        var path = $"/translation/{id:D}";
        var token = await Token(owner);
        await Save(owner, path, token, revision, [("source.txt", "synthetic source"), ("private.txt", "synthetic private")]);
        await Save(owner, path, token, revision, [("source.txt", "synthetic source"), ("private.txt", "synthetic private")]);
        var sources = FileIds(await owner.GetStringAsync(path), "documents");
        Assert.Equal(2, sources.Length);
        Assert.Empty(await Inbox(first));
        Assert.Empty(await first.GetFromJsonAsync<AssignmentListing[]>($"{Api}/catalog") ?? []);
        await Denied(first, path, $"{path}/documents/{sources[0]:D}");
        await Denied(other, path, $"{path}/documents/{sources[1]:D}");

        var fields = new[] { ("revision", revision.ToString("D")), ("confirm", "yes"), ("share", sources[0].ToString("D")) };
        Assert.Equal(HttpStatusCode.OK, (await Form(owner, $"{path}/publish", token, fields)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Form(owner, $"{path}/publish", token, fields)).StatusCode);
        Assert.Equal(new AssignmentNotice(id, TranslationType.Id, AssignmentNoticeKind.Published), Assert.Single(await Inbox(first)));
        Assert.Single(await Inbox(second));
        Assert.Empty(await Inbox(other));
        Assert.Empty(await Inbox(unsubscribed));
        var catalog = await first.GetStringAsync($"{Api}/catalog");
        Assert.Contains(TranslationType.Id.ToString("D"), catalog);
        Assert.DoesNotContain("source.txt", catalog);
        Assert.DoesNotContain("synthetic source", catalog);
        Assert.DoesNotContain(Owner.ToString("D"), catalog);

        Assert.Equal(HttpStatusCode.Conflict, (await Interest(unsubscribed, id)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Interest(first, id)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Interest(second, id)).StatusCode);
        await Denied(first, path, $"{path}/documents/{sources[0]:D}");
        Assert.Equal(HttpStatusCode.NotFound, (await Form(first, $"{path}/publish", await Token(first), fields)).StatusCode);
        var interested = await owner.GetFromJsonAsync<Guid[]>($"{Api}/{id:D}/interest");
        Assert.Equal(new[] { First, Second }.Order(), interested!.Order());

        var awards = await Task.WhenAll(Award(owner, id, First), Award(owner, id, Second));
        var winner = awards[0].StatusCode == HttpStatusCode.OK ? first : second;
        var loser = winner == first ? second : first;
        Assert.Single(awards, response => response.StatusCode == HttpStatusCode.OK);
        Assert.Contains(awards.Single(response => response.StatusCode != HttpStatusCode.OK).StatusCode,
            new[] { HttpStatusCode.Conflict, HttpStatusCode.NotFound });

        Assert.Equal("synthetic source", await winner.GetStringAsync($"{path}/documents/{sources[0]:D}"));
        await Denied(winner, $"{path}/documents/{sources[1]:D}");
        var details = await winner.GetStringAsync($"/translation/api/requests/{id:D}");
        Assert.Contains("source.txt", details);
        Assert.DoesNotContain("private.txt", details);
        Assert.DoesNotContain("synthetic source", details);
        await Denied(loser, path, $"{path}/documents/{sources[0]:D}");
        var delivery = Guid.NewGuid();
        var winnerToken = await Token(winner);
        Assert.Equal(HttpStatusCode.NotFound, (await Deliver(loser, path, await Token(loser), delivery)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Deliver(winner, path, winnerToken, delivery)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Deliver(winner, path, winnerToken, delivery)).StatusCode);
        var output = Assert.Single(FileIds(await owner.GetStringAsync(path), "results"));
        var resultUrl = $"{path}/results/{output:D}";
        await Denied(winner, resultUrl);
        await Denied(other, resultUrl);
        var download = await owner.GetAsync(resultUrl);
        Assert.Equal("attachment", download.Content.Headers.ContentDisposition?.DispositionType);
        Assert.Equal("application/octet-stream", download.Content.Headers.ContentType?.MediaType);
        Assert.True(download.Headers.CacheControl?.NoStore);
        Assert.Equal("synthetic output", await download.Content.ReadAsStringAsync());

        Assert.Equal(HttpStatusCode.OK, (await Form(owner, $"{path}/accept", token, [])).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Form(owner, $"{path}/accept", token, [])).StatusCode);
        await Denied(winner, $"{path}/documents/{sources[0]:D}");
        Assert.Equal("synthetic output", await owner.GetStringAsync(resultUrl));
    }

    [Fact]
    public async Task EditsAndBadUploadsStayPrivateAndRevocationRemovesAccess()
    {
        var id = Guid.NewGuid();
        var path = $"/translation/{id:D}";
        var revision = Guid.NewGuid();
        Guid selected;
        await using (var host = await Start())
        {
            using var owner = Client(host, Owner);
            using var provider = Client(host, First);
            var token = await Token(owner);
            foreach (var invalid in new[] { ("source.exe", "synthetic"), ("../source.txt", "synthetic"),
                         ("source.pdf", "not a PDF"), ("source.txt", "\0") })
            {
                await Save(owner, path, token, revision, [invalid], expected: HttpStatusCode.BadRequest);
                await Denied(owner, path);
            }
            await Save(owner, path, token, revision, [("large.txt", new string('x', 2 * 1024 * 1024 + 1))],
                expected: HttpStatusCode.BadRequest);
            await Save(owner, path, token, revision, [("old.txt", "old synthetic version")]);
            var old = Assert.Single(FileIds(await owner.GetStringAsync(path), "documents"));
            var edited = Guid.NewGuid();
            await Save(owner, path, token, edited, [("new.txt", "new synthetic version")], revision);
            selected = Assert.Single(FileIds(await owner.GetStringAsync(path), "documents"));
            await Denied(owner, $"{path}/documents/{old:D}");
            Assert.Equal(HttpStatusCode.Conflict, (await Publish(owner, path, token, revision, old)).StatusCode);
            await Subscribe(provider, TranslationType.Id);
            Assert.Equal(HttpStatusCode.OK, (await Publish(owner, path, token, edited, selected)).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await Interest(provider, id)).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await Award(owner, id, First)).StatusCode);
            Assert.Equal("new synthetic version", await provider.GetStringAsync($"{path}/documents/{selected:D}"));
        }

        await using (var revokedHost = await Start(revoked: First))
        {
            using var revoked = Client(revokedHost, First);
            using var owner = Client(revokedHost, Owner);
            await Denied(revoked, path, $"{path}/documents/{selected:D}");
            Assert.Empty(await Inbox(revoked));
            Assert.Equal(HttpStatusCode.NotFound, (await Deliver(revoked, path, await Token(revoked), Guid.NewGuid())).StatusCode);
            var token = await Token(owner);
            Assert.Equal(HttpStatusCode.OK, (await Form(owner, $"{path}/withdraw-access", token, [])).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await Form(owner, $"{path}/withdraw-access", token, [])).StatusCode);
        }
        await using var restoredHost = await Start();
        using var restored = Client(restoredHost, First);
        await Denied(restored, path, $"{path}/documents/{selected:D}");
    }

    private static Task<HttpResponseMessage> Publish(HttpClient owner, string path, string token, Guid revision, Guid file) =>
        Form(owner, $"{path}/publish", token, [("revision", revision.ToString("D")), ("confirm", "yes"), ("share", file.ToString("D"))]);

    private static async Task Save(HttpClient owner, string path, string token, Guid revision,
        (string Name, string Text)[] files, Guid? previous = null, HttpStatusCode expected = HttpStatusCode.OK)
    {
        (string, string)[] values = [("revision", revision.ToString("D")), ("source", "en"), ("target", "nl")];
        if (previous is Guid prior)
            values = [.. values, ("previous", prior.ToString("D"))];
        using var response = await Form(owner, $"{path}/draft", token, values, files);
        Assert.Equal(expected, response.StatusCode);
    }

    private static Task<HttpResponseMessage> Deliver(HttpClient provider, string path, string token, Guid delivery) =>
        Form(provider, $"{path}/results", token, [("delivery", delivery.ToString("D"))], [("result.txt", "synthetic output")]);

    private static async Task<HttpResponseMessage> Form(HttpClient client, string path, string token,
        (string Name, string Value)[] fields, (string Name, string Text)[]? files = null)
    {
        using var form = new MultipartFormDataContent();
        form.Add(new StringContent(token), "__RequestVerificationToken");
        foreach (var (name, value) in fields)
            form.Add(new StringContent(value), name);
        foreach (var (name, value) in files ?? [])
            form.Add(new StringContent(value), "files", name);
        _ = form.Headers.ContentLength;
        return await client.PostAsync(path, form);
    }

    private static async Task<string> Token(HttpClient client)
    {
        client.DefaultRequestHeaders.Remove("Cookie");
        using var response = await client.GetAsync("/translation");
        response.EnsureSuccessStatusCode();
        var cookie = response.Headers.GetValues("Set-Cookie").Single().Split(';')[0];
        client.DefaultRequestHeaders.Add("Cookie", cookie);
        return Regex.Match(await response.Content.ReadAsStringAsync(),
            """name="__RequestVerificationToken" value="([^"]+)" """.TrimEnd()).Groups[1].Value;
    }

    private static Guid[] FileIds(string html, string kind) =>
        Regex.Matches(html, $"/{kind}/([a-f0-9-]{{36}})").Select(match => Guid.Parse(match.Groups[1].Value)).ToArray();

    private static async Task Denied(HttpClient client, params string[] paths)
    {
        foreach (var path in paths)
            Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync(path)).StatusCode);
    }

    private static async Task Subscribe(HttpClient client, Guid type) =>
        Assert.Equal(HttpStatusCode.OK, (await client.PutAsync($"{Api}/subscriptions/{type:D}", null)).StatusCode);

    private static async Task<AssignmentNotice[]> Inbox(HttpClient client) =>
        await client.GetFromJsonAsync<AssignmentNotice[]>($"{Api}/inbox") ?? [];

    private static Task<HttpResponseMessage> Interest(HttpClient client, Guid id) =>
        client.PostAsJsonAsync($"{Api}/{id:D}/interest", new AssignmentInterest());

    private static Task<HttpResponseMessage> Award(HttpClient client, Guid id, Guid provider) =>
        client.PostAsJsonAsync($"{Api}/{id:D}/award", new AssignmentAward(provider, false, true));

    private async Task<WebApplication> Start(Guid? revoked = null)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Services.AddDataProtection().UseEphemeralDataProtectionProvider();
        builder.Services.AddAuthentication("test").AddScheme<AuthenticationSchemeOptions, TestAuthentication>("test", null);
        builder.Services.AddAuthorization();
        builder.Services.AddHttpContextAccessor();
        builder.Services.AddScoped<TestActor>();
        builder.Services.AddScoped<IAssignmentActor>(services => services.GetRequiredService<TestActor>());
        builder.Services.AddScoped<ITranslationIdentity>(services => services.GetRequiredService<TestActor>());
        builder.Services.AddSingleton<IAssignmentWorkspaceAccess, TestAccess>();
        builder.Services.AddSingleton<IAssignmentProviderEligibility>(new TestAccess(revoked));
        builder.Services.AddScoped<ITranslationAssignmentAccess, TranslationAssignmentAccess>();
        builder.Services.AddScoped<ITranslationAssignmentPublication, TranslationAssignmentPublication>();
        builder.Services.AddScoped<ITranslationEvents, TranslationEvents>();
        builder.Services.AddAssignments(Path.Combine(directory, "assignments"),
            new AssignmentType(TranslationType.Id, TranslationType.Name, RequiresSourceWorkflow: true),
            new AssignmentType(WrongType, "Synthetic unrelated service"));
        builder.Services.AddTranslation(Path.Combine(directory, "translation"));
        var host = builder.Build();
        host.MapAssignments();
        host.MapTranslation();
        await host.StartAsync();
        return host;
    }

    private static HttpClient Client(WebApplication host, Guid user)
    {
        var client = host.GetTestClient();
        client.DefaultRequestHeaders.Add("Test-User", user.ToString("D"));
        client.DefaultRequestHeaders.Accept.ParseAdd("application/json");
        return client;
    }

    public void Dispose()
    {
        if (Directory.Exists(directory))
            Directory.Delete(directory, recursive: true);
    }

    private sealed class TestActor(IHttpContextAccessor context) : IAssignmentActor, ITranslationIdentity
    {
        public Guid? UserId => Guid.TryParse(context.HttpContext?.User.FindFirstValue(ClaimTypes.NameIdentifier),
            out var id) ? id : null;
        public TranslationOwner? PersonalWorkspace => UserId is Guid id ? new(id, id) : null;
    }

    private sealed class TestAccess(Guid? revoked = null) : IAssignmentWorkspaceAccess, IAssignmentProviderEligibility
    {
        public bool CanAccess(Guid userId, Guid workspaceId) => workspaceId == TranslationHost.Marketplace;

        public bool IsEligible(Guid userId, Guid workspaceId, Guid assignmentTypeId) =>
            userId != revoked && (userId == First || userId == Second || userId == Unsubscribed);
    }

    private sealed class TestAuthentication(IOptionsMonitor<AuthenticationSchemeOptions> options,
        ILoggerFactory logger, UrlEncoder encoder) : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            if (!Guid.TryParse(Request.Headers["Test-User"], out var id))
                return Task.FromResult(AuthenticateResult.NoResult());
            var identity = new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, id.ToString("D"))], Scheme.Name);
            return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), Scheme.Name)));
        }
    }
}
