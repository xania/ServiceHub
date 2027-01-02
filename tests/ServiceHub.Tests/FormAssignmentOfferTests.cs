using System.Net;
using System.Net.Http.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.TestHost;
using ServiceHub.Assignments;
using ServiceHub.Forms;
using ServiceHub.Translation;
using ServiceHub.Web;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace ServiceHub.Tests;

public sealed partial class SignInTests
{
    [Fact]
    public async Task FormOffersUseExactTypeAndReleaseOnlyTheApprovedPdfToTheWinner()
    {
        Guid winnerId;
        Guid otherId;
        Guid ownerId;
        var formsPath = FormsModule.DatabasePath(Path.Combine(directory.FullName, "data", "forms"));
        await using (var setup = await Start())
        {
            using var client = setup.GetTestClient();
            winnerId = (await GetProfile(client, await SignIn(client, "winner"))).Id.Value;
            otherId = (await GetProfile(client, await SignIn(client, "other"))).Id.Value;
            ownerId = (await GetProfile(client, await SignIn(client, "owner"))).Id.Value;
            FormsModule.SeedPublishableSample(formsPath);
            FormsModule.SeedSample(formsPath, new("Private sample", "Private practice", "", 1));
        }

        await using var app = await Start(assignmentProviders: [winnerId, otherId], formsAdministrator: ownerId);
        using var http = app.GetTestClient();
        var owner = await SignIn(http, "owner");
        var winner = await SignIn(http, "winner");
        var other = await SignIn(http, "other");
        var ordinary = await SignIn(http, "ordinary");
        var ownerForm = await FormCredentials(http, owner);
        await Expect(Post(http, "/workspaces", owner, ownerForm, "Publication workspace"), HttpStatusCode.Redirect);
        var workspace = Assert.Single(await Workspaces(http, owner)).Id;
        GrantMembership((await GetProfile(http, winner)).Id, workspace);
        GrantMembership((await GetProfile(http, other)).Id, workspace);
        GrantMembership((await GetProfile(http, ordinary)).Id, workspace);

        var types = Assert.Single(app.Services.GetServices<AssignmentTypes>());
        Assert.Contains(types.All, item => item.AssignmentTypeId == TranslationType.Id);
        Assert.Contains(types.All, item => item.AssignmentTypeId == FormsPublication.SyntheticTemplateId);
        var translationRoot = $"/workspaces/{TranslationHost.Marketplace:D}/assignments";
        var root = $"/workspaces/{workspace}/assignments";
        await Expect(AssignmentRequest(http, HttpMethod.Put,
            $"{root}/api/subscriptions/{TranslationType.Id:D}", winner), HttpStatusCode.NotFound);
        await Expect(AssignmentRequest(http, HttpMethod.Put,
            $"{translationRoot}/api/subscriptions/{FormsPublication.SyntheticTemplateId:D}", winner), HttpStatusCode.NotFound);
        var type = FormsPublication.SyntheticTemplateId;
        var subscription = $"{root}/api/subscriptions/{type:D}";
        await Expect(AssignmentRequest(http, HttpMethod.Put, subscription, winner), HttpStatusCode.OK);
        await Expect(AssignmentRequest(http, HttpMethod.Put, subscription, ordinary), HttpStatusCode.NotFound);
        await Expect(AssignmentRequest(http, HttpMethod.Post, root + "/api/drafts", owner,
            new CreateAssignmentDraft(type, "Direct draft", "Bypass attempt")), HttpStatusCode.BadRequest);

        using var catalog = await Get(http, "/forms?q=Private+practice", owner);
        var privateTemplate = OfferField(await catalog.Content.ReadAsStringAsync(), "href=\"(/forms/templates/[^\"]+)\"");
        await Expect(FormRequest(http, "/forms/admin/" + privateTemplate.Split('/')[^1], owner, ownerForm,
            OfferTemplateFields("Private sample", "1")), HttpStatusCode.Redirect);
        var privateInstance = await CreateSavedForm(http, privateTemplate, owner, ownerForm);
        using var privatePdf = await FormRequest(http, privateInstance + "/pdf", owner, ownerForm, []);
        Assert.Equal(HttpStatusCode.OK, privatePdf.StatusCode);
        using var privatePage = await Get(http, privateInstance, owner);
        Assert.DoesNotContain("Offer as assignment", await privatePage.Content.ReadAsStringAsync());
        var fields = new Dictionary<string, string>
        {
            ["workspace"] = workspace, ["pdf"] = "on", ["title"] = "Sample review", ["summary"] = "Review a sample record."
        };
        await Expect(FormRequest(http, privateInstance + "/offer", owner, ownerForm, fields), HttpStatusCode.NotFound);
        Assert.Empty(await ReadAssignments<OwnerAssignment[]>(http, root + "/api/owned", owner));
        Assert.Empty(await ReadAssignments<AssignmentNotice[]>(http, root + "/api/inbox", winner));

        var instance = await CreateSavedForm(http, $"/forms/templates/{type:D}", owner, ownerForm);
        using var edit = await Get(http, instance, owner);
        Assert.Contains("Offer as assignment", await edit.Content.ReadAsStringAsync());
        var offer = instance + "/offer";
        fields["revision"] = await OfferRevision(http, offer, owner);
        await Expect(FormRequest(http, offer, other, await FormCredentials(http, other), fields), HttpStatusCode.NotFound);
        await Expect(FormRequest(http, instance, owner, ownerForm, FormFields("Approved private label")),
            HttpStatusCode.Redirect);
        await Expect(FormRequest(http, offer, owner, ownerForm, fields), HttpStatusCode.Conflict);
        fields["revision"] = await OfferRevision(http, offer, owner);
        fields["workspace"] = TranslationHost.Marketplace.ToString("D");
        await Expect(FormRequest(http, offer, owner, ownerForm, fields), HttpStatusCode.NotFound);
        fields["workspace"] = workspace;
        var submissions = await Task.WhenAll(FormRequest(http, offer, owner, ownerForm, fields),
            FormRequest(http, offer, owner, ownerForm, fields));
        foreach (var response in submissions)
        {
            using (response)
                Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        }

        fields["summary"] = "A changed summary is not an identical retry.";
        await Expect(FormRequest(http, offer, owner, ownerForm, fields), HttpStatusCode.Conflict);
        fields["summary"] = "Review a sample record.";
        Assert.Empty(await ReadAssignments<OwnerAssignment[]>(http, translationRoot + "/api/owned", owner));
        var owned = Assert.Single(await ReadAssignments<OwnerAssignment[]>(http, root + "/api/owned", owner));
        Assert.Equal(type, owned.AssignmentTypeId);
        Assert.NotEqual(instance.Split('/')[^1], owned.AssignmentId.ToString("D"));
        var assignment = $"{root}/{owned.AssignmentId:D}";
        var apiAssignment = $"{root}/api/{owned.AssignmentId:D}";
        var pdf = assignment + "/resources/Attachment";
        var notice = Assert.Single(await ReadAssignments<AssignmentNotice[]>(http, root + "/api/inbox", winner));
        Assert.Equal(owned.AssignmentId, notice.AssignmentId);
        Assert.Equal(type, notice.AssignmentTypeId);
        Assert.Empty(await ReadAssignments<AssignmentNotice[]>(http, root + "/api/inbox", other));
        Assert.Empty(await ReadAssignments<AssignmentNotice[]>(http, root + "/api/inbox", ordinary));
        using var dashboard = await Get(http, "/dashboard", winner);
        Assert.Contains("Assignments for Publication workspace", await dashboard.Content.ReadAsStringAsync());
        using var listing = await Get(http, root + "/api/catalog", winner);
        var summary = await listing.Content.ReadAsStringAsync();
        Assert.Contains("Review a sample record.", summary);
        Assert.DoesNotContain("Approved private label", summary);
        Assert.DoesNotContain("resources", summary);
        Assert.DoesNotContain(instance, summary);
        using var providerPage = await Get(http, root, winner);
        Assert.DoesNotContain("/resources/", await providerPage.Content.ReadAsStringAsync());
        await Expect(Get(http, pdf, winner), HttpStatusCode.NotFound);
        await Expect(Get(http, instance, winner), HttpStatusCode.NotFound);

        await Expect(AssignmentRequest(http, HttpMethod.Put, subscription, other), HttpStatusCode.OK);
        foreach (var provider in new[] { winner, other })
            await Expect(AssignmentRequest(http, HttpMethod.Post, apiAssignment + "/interest", provider,
                new AssignmentInterest()), HttpStatusCode.OK);
        await Expect(AssignmentRequest(http, HttpMethod.Post, apiAssignment + "/award", owner,
            new AssignmentAward(winnerId, false, true)), HttpStatusCode.OK);
        await Expect(Get(http, pdf, other), HttpStatusCode.NotFound);
        await Expect(Get(http, pdf, ordinary), HttpStatusCode.NotFound);
        using var resource = await Get(http, pdf, winner);
        resource.EnsureSuccessStatusCode();
        Assert.Contains("Approved private label", await resource.Content.ReadAsStringAsync());
        await Expect(Get(http, assignment + "/resources/Source", winner), HttpStatusCode.NotFound);
        await Expect(AssignmentRequest(http, HttpMethod.Delete, apiAssignment + "/resource-grants", other),
            HttpStatusCode.NotFound);
        await Expect(AssignmentRequest(http, HttpMethod.Delete, apiAssignment + "/resource-grants", owner),
            HttpStatusCode.OK);
        await Expect(Get(http, pdf, winner), HttpStatusCode.NotFound);

        var second = await CreateSavedForm(http, $"/forms/templates/{type:D}", owner, ownerForm);
        fields["revision"] = await OfferRevision(http, second + "/offer", owner);
        var adminUrl = $"/forms/admin/{type:D}";
        await Expect(FormRequest(http, adminUrl, owner, ownerForm, OfferTemplateFields("Synthetic sample", "2")),
            HttpStatusCode.Redirect);
        await Expect(FormRequest(http, second + "/offer", owner, ownerForm, fields), HttpStatusCode.NotFound);
        await Expect(FormRequest(http, adminUrl, owner, ownerForm, OfferTemplateFields("Synthetic sample", "1")),
            HttpStatusCode.Redirect);
        await Expect(FormRequest(http, second + "/offer", owner, ownerForm, fields), HttpStatusCode.Conflict);
        fields["revision"] = await OfferRevision(http, second + "/offer", owner);
        await Expect(FormRequest(http, second + "/offer", owner, ownerForm, fields), HttpStatusCode.Redirect);
        var nextOffer = Assert.Single(await ReadAssignments<OwnerAssignment[]>(http, root + "/api/owned", owner),
            item => item.AssignmentId != owned.AssignmentId);
        var nextApi = $"{root}/api/{nextOffer.AssignmentId:D}";
        var nextPdf = $"{root}/{nextOffer.AssignmentId:D}/resources/Attachment";
        await Expect(AssignmentRequest(http, HttpMethod.Post, nextApi + "/interest", winner,
            new AssignmentInterest()), HttpStatusCode.OK);
        await Expect(AssignmentRequest(http, HttpMethod.Post, nextApi + "/award", owner,
            new AssignmentAward(winnerId, false, true)), HttpStatusCode.OK);
        await Expect(Get(http, nextPdf, winner), HttpStatusCode.OK);
        await Expect(FormRequest(http, second, owner, ownerForm, FormFields("New private revision")),
            HttpStatusCode.Redirect);
        await Expect(Get(http, nextPdf, winner), HttpStatusCode.NotFound);
        Assert.DoesNotContain(await ReadAssignments<AssignmentNotice[]>(http, root + "/api/inbox", winner),
            notice => notice.AssignmentId == nextOffer.AssignmentId);

        async Task<(string Instance, Guid Id)> PublishOpenForm()
        {
            var fresh = await CreateSavedForm(http, $"/forms/templates/{type:D}", owner, ownerForm);
            fields["revision"] = await OfferRevision(http, fresh + "/offer", owner);
            await Expect(FormRequest(http, fresh + "/offer", owner, ownerForm, fields), HttpStatusCode.Redirect);
            var offerId = Assert.Single(await ReadAssignments<OwnerAssignment[]>(http, root + "/api/owned", owner),
                item => item.State == AssignmentState.Published).AssignmentId;
            await Expect(AssignmentRequest(http, HttpMethod.Post, $"{root}/api/{offerId:D}/interest", winner,
                new AssignmentInterest()), HttpStatusCode.OK);
            return (fresh, offerId);
        }

        async Task AssertStale(Guid id)
        {
            var endpoint = $"{root}/api/{id:D}";
            Assert.DoesNotContain(await ReadAssignments<AssignmentListing[]>(http, root + "/api/catalog", winner),
                item => item.AssignmentId == id);
            Assert.DoesNotContain(await ReadAssignments<AssignmentNotice[]>(http, root + "/api/inbox", winner),
                item => item.AssignmentId == id);
            Assert.Empty(await ReadAssignments<Guid[]>(http, endpoint + "/interest", owner));
            await Expect(AssignmentRequest(http, HttpMethod.Post, endpoint + "/interest", other,
                new AssignmentInterest()), HttpStatusCode.NotFound);
            await Expect(AssignmentRequest(http, HttpMethod.Post, endpoint + "/award", owner,
                new AssignmentAward(winnerId, false, true)), HttpStatusCode.Conflict);
            await Expect(Get(http, $"{root}/{id:D}/resources/Attachment", winner), HttpStatusCode.NotFound);
        }

        var edited = await PublishOpenForm();
        await Expect(FormRequest(http, edited.Instance, owner, ownerForm, FormFields("Changed before award")),
            HttpStatusCode.Redirect);
        await AssertStale(edited.Id);
        await Expect(AssignmentRequest(http, HttpMethod.Delete, $"{root}/api/{edited.Id:D}/publication", owner),
            HttpStatusCode.OK);

        var toggled = await PublishOpenForm();
        var disabled = OfferTemplateFields("Synthetic sample", "1");
        disabled.Remove("eligible");
        await Expect(FormRequest(http, adminUrl, owner, ownerForm, disabled), HttpStatusCode.Redirect);
        await AssertStale(toggled.Id);
        await Expect(FormRequest(http, adminUrl, owner, ownerForm, OfferTemplateFields("Synthetic sample", "1")),
            HttpStatusCode.Redirect);
        await AssertStale(toggled.Id);
    }

    private static async Task<string> CreateSavedForm(HttpClient client, string template, string session,
        (string Cookie, string Token) credentials)
    {
        using var response = await FormRequest(client, template, session, credentials, FormFields("Private sample label"));
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        return response.Headers.Location!.OriginalString;
    }

    private static Dictionary<string, string> FormFields(string label) =>
        new() { ["version"] = "1", ["label"] = label, ["reference"] = "Private reference" };

    private static Dictionary<string, string> OfferTemplateFields(string title, string version) =>
        new() { ["title"] = title, ["version"] = version, ["active"] = "on", ["eligible"] = "on" };

    private static async Task<string> OfferRevision(HttpClient client, string offer, string session)
    {
        using var response = await Get(client, offer, session);
        response.EnsureSuccessStatusCode();
        return OfferField(await response.Content.ReadAsStringAsync(), "name=\"revision\" value=\"([^\"]+)\"");
    }

    private static string OfferField(string html, string pattern)
    {
        var match = Regex.Match(html, pattern);
        Assert.True(match.Success);
        return WebUtility.HtmlDecode(match.Groups[1].Value);
    }

    private static async Task<T> ReadAssignments<T>(HttpClient client, string path, string session)
    {
        using var response = await Get(client, path, session);
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<T>())!;
    }

    private static async Task<HttpResponseMessage> FormRequest(HttpClient client, string path, string session,
        (string Cookie, string Token) credentials, IEnumerable<KeyValuePair<string, string>> fields)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "https://localhost" + path);
        request.Headers.Add("Cookie", session + "; " + credentials.Cookie);
        request.Content = new FormUrlEncodedContent(fields.Append(new("__RequestVerificationToken", credentials.Token)));
        return await client.SendAsync(request);
    }

    private static async Task<HttpResponseMessage> AssignmentRequest(HttpClient client, HttpMethod method,
        string path, string session, object? value = null)
    {
        using var request = new HttpRequestMessage(method, "https://localhost" + path);
        request.Headers.Add("Cookie", session);
        if (value is not null)
            request.Content = JsonContent.Create(value);
        return await client.SendAsync(request);
    }
}
