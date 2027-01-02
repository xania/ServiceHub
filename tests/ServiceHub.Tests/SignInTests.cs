using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Authentication.Google;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.TestHost;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using ServiceHub.Authentication;
using ServiceHub.Demo;
using ServiceHub.Domain;
using ServiceHub.Storage;
using ServiceHub.Web;
using Xunit;

namespace ServiceHub.Tests;

public sealed partial class SignInTests : IDisposable
{
    private readonly DirectoryInfo directory = Directory.CreateTempSubdirectory("servicehub-tests-");

    [Fact]
    public async Task AnonymousRequestsAndUncorrelatedCallbacksAreDenied()
    {
        await using var app = await Start();
        using var client = app.GetTestClient();

        foreach (var path in new[] { "/dashboard", "/profile" })
        {
            using var response = await client.GetAsync(path);
            Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
            Assert.StartsWith("/login?", response.Headers.Location!.PathAndQuery);
        }

        using var callback = await client.GetAsync("/signin-google?code=alice");
        Assert.Equal(HttpStatusCode.Unauthorized, callback.StatusCode);
        Assert.False(callback.Headers.Contains("Set-Cookie"));
    }

    [Fact]
    public async Task SignInKeepsProfilesPrivateAndStableAcrossRestarts()
    {
        UserProfile alice;
        await using (var app = await Start())
        {
            using var client = app.GetTestClient();
            var aliceCookie = await SignIn(client, "alice");
            alice = await GetProfile(client, aliceCookie);

            var bobCookie = await SignIn(client, "bob");
            var bob = await GetProfile(client, bobCookie);
            Assert.NotEqual(alice.Id, bob.Id);
            Assert.Equal(alice.Email, bob.Email);
            Assert.Equal(alice, await GetProfile(client, aliceCookie, $"?id={bob.Id.Value}"));

            using var dashboard = await Get(client, "/dashboard", aliceCookie);
            dashboard.EnsureSuccessStatusCode();
            var page = await dashboard.Content.ReadAsStringAsync();
            Assert.Contains("Your profile", page);
            Assert.Contains("&lt;Alice&gt;", page);
            Assert.DoesNotContain("<Alice>", page);
            Assert.DoesNotContain("Bob", page);
            Assert.DoesNotContain("/modules/", page);

            using var module = await Get(client, "/modules/example", aliceCookie);
            Assert.Equal(HttpStatusCode.Forbidden, module.StatusCode);
            using var otherProfile = await Get(client, $"/profile/{bob.Id.Value}", aliceCookie);
            Assert.Equal(HttpStatusCode.Forbidden, otherProfile.StatusCode);

            var users = app.Services.GetRequiredService<IExternalSignIns>();
            var otherIssuer = users.GetOrCreate(new ExternalIdentity("https://example.test", "alice"),
                new ExternalProfile(alice.DisplayName, alice.Email));
            Assert.NotEqual(alice.Id, otherIssuer);
        }

        await using var restarted = await Start();
        using var restartedClient = restarted.GetTestClient();
        var newCookie = await SignIn(restartedClient, "alice");
        Assert.Equal(alice, await GetProfile(restartedClient, newCookie));
    }

    private async Task<WebApplication> Start(string? externalStorageDirectory = null, bool invitations = false,
        DemoRoot? demo = null, TimeProvider? clock = null, IPlanningEntitlement? planning = null,
        Guid[]? assignmentProviders = null, Guid? formsAdministrator = null)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            ContentRootPath = directory.FullName,
            EnvironmentName = demo is null ? "Production" : "Test"
        });
        if (externalStorageDirectory is not null)
        {
            builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Storage:WorkspaceRoot"] = Path.Combine(externalStorageDirectory, "workspaces"),
                ["Marketplace:Directory"] = Path.Combine(externalStorageDirectory, "marketplace")
            });
        }
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Storage:Path"] = "local.db",
            ["Storage:WorkspaceRoot"] = WorkspaceRoot,
            ["Marketplace:Directory"] = Path.Combine(directory.FullName, "data", "marketplace"),
            ["Authentication:Google:ClientId"] = "simulated-client",
            ["Authentication:Google:ClientSecret"] = "simulated-secret"
        });
        if (invitations)
        {
            builder.Configuration["Invitations:Origin"] = "https://localhost";
            builder.Services.AddTransient<IInvitationEmailTransport, PreviewInvitationEmailTransport>();
        }
        if (assignmentProviders is not null)
        {
            builder.Configuration["Assignments:Directory"] = "local.db.translation/assignments";
            builder.Configuration["Assignments:ProviderIds"] = string.Join(",", assignmentProviders);
        }
        if (formsAdministrator is { } administrator)
            builder.Configuration["Forms:CatalogAdministrators"] = administrator.ToString("D");
        builder.WebHost.UseTestServer();
        if (planning is not null)
        {
            builder.Services.AddSingleton(planning);
        }
        if (clock is not null)
        {
            builder.Services.AddSingleton(clock);
        }
        builder.Services.AddDataProtection().UseEphemeralDataProtectionProvider();
        builder.Services.PostConfigure<GoogleOptions>(GoogleDefaults.AuthenticationScheme, options =>
        {
            options.Backchannel = new HttpClient(new SimulatedGoogle());
        });
        var app = ServiceHubApplication.Build(builder, demo);
        app.MapGet("/modules/example", () => "protected module");
        MapSyntheticRecords(app);
        await app.StartAsync();
        return app;
    }

    private static async Task<string> SignIn(HttpClient client, string code, string? pendingInvitation = null, bool stalePendingInvitation = false)
    {
        using var challenge = await Get(client, "/login/google", pendingInvitation ?? "");
        Assert.Equal(HttpStatusCode.Redirect, challenge.StatusCode);
        var destination = challenge.Headers.Location!;
        Assert.Equal("accounts.google.com", destination.Host);
        var query = QueryHelpers.ParseQuery(destination.Query);
        Assert.Equal("S256", query["code_challenge_method"].ToString());
        var state = Uri.EscapeDataString(query["state"].ToString());
        var cookies = challenge.Headers.GetValues("Set-Cookie").ToArray();
        var correlation = cookies.Single(cookie => cookie.StartsWith(".AspNetCore.Correlation.", StringComparison.Ordinal)).Split(';')[0];
        if (stalePendingInvitation)
        {
            Assert.Contains(cookies, cookie => cookie.StartsWith("__Host-RouteControlInvitation=;", StringComparison.Ordinal) &&
                cookie.Contains("expires=", StringComparison.OrdinalIgnoreCase));
        }

        using var callback = await Get(client, $"/signin-google?code={code}&state={state}", correlation);
        Assert.Equal(HttpStatusCode.Redirect, callback.StatusCode);
        Assert.Equal(pendingInvitation is null || stalePendingInvitation ? "/dashboard" : "/invitations/accept", callback.Headers.Location!.OriginalString);
        return callback.Headers.GetValues("Set-Cookie")
            .Single(cookie => cookie.StartsWith(".AspNetCore.Cookies=", StringComparison.Ordinal))
            .Split(';')[0];
    }

    private static async Task<UserProfile> GetProfile(HttpClient client, string cookie, string query = "")
    {
        using var response = await Get(client, "/profile" + query, cookie);
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<UserProfile>())!;
    }

    private static async Task<HttpResponseMessage> Get(HttpClient client, string path, string cookie)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "https://localhost" + path);
        if (!string.IsNullOrEmpty(cookie))
        {
            request.Headers.Add("Cookie", cookie);
        }
        return await client.SendAsync(request);
    }

    public void Dispose() => directory.Delete(recursive: true);

    private sealed class SimulatedGoogle : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            if (request.Method == HttpMethod.Post && request.RequestUri!.Host == "oauth2.googleapis.com")
            {
                var form = QueryHelpers.ParseQuery(await request.Content!.ReadAsStringAsync(cancellationToken));
                Assert.False(string.IsNullOrWhiteSpace(form["code_verifier"].ToString()));
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = JsonContent.Create(new { access_token = form["code"].ToString(), token_type = "Bearer" })
                };
            }

            Assert.Equal("www.googleapis.com", request.RequestUri!.Host);
            var subject = request.Headers.Authorization!.Parameter;
            Assert.Contains(subject, new[] { "alice", "bob", "winner", "other", "owner", "ordinary" });
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new
                {
                    sub = subject,
                    name = subject == "alice" ? "<Alice>" : "Bob",
                    email = "shared@example.test"
                })
            };
        }
    }
}
