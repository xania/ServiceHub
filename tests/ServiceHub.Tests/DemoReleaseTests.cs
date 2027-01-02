using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using ServiceHub.Demo;
using ServiceHub.Domain;
using ServiceHub.Storage;
using ServiceHub.Web;
using Xunit;

namespace ServiceHub.Tests;

public sealed partial class SignInTests
{
    private static string DemoFixture => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "demo-v1.json"));
    private string DemoPublicRoot => Path.Combine(directory.FullName, "wwwroot");

    [Fact]
    public async Task DemoCutoverUsesOnlyTheNewGenerationAndExistingInvitationFlow()
    {
        var first = MarkDemoRoot("first");
        var second = MarkDemoRoot("second");
        var outside = Path.Combine(directory.FullName, "outside.txt");
        File.WriteAllText(outside, "keep");
        BuildDemo(first, DemoFixture);
        var seeds = first.Published.ReadReady();
        var target = seeds.Single(seed => seed.Key == "demo-logistics");
        var other = seeds.Single(seed => seed.Key == "demo-freight");
        var firstCentral = first.Published.Central;
        var origin = new Uri("https://localhost");
        Assert.Throws<InvalidOperationException>(() => DemoInvitations.Create(first, "../unknown", origin));
        Assert.Throws<InvalidOperationException>(() => DemoInvitations.Create(first, "unknown", origin));
        var token = DemoInvitations.Create(first, target.Key, origin).Fragment[1..];
        var oldToken = DemoInvitations.Create(first, target.Key, origin).Fragment[1..];
        var expired = DemoInvitations.Create(first, other.Key, origin).Fragment[1..];
        Assert.Equal(64, token.Length);
        Assert.Equal(InvitationToken.Digest(token), DemoScalar(firstCentral,
            "SELECT token_hash FROM workspace_invitations ORDER BY rowid LIMIT 1"));
        DemoScalar(firstCentral, "UPDATE workspace_invitations SET expires_at = 0 WHERE rowid = 3");
        Assert.Equal(2L, DemoScalar(firstCentral, "SELECT count(*) FROM users"));
        Assert.Equal(2L, DemoScalar(firstCentral, "SELECT count(*) FROM memberships"));
        Assert.Equal("Training dispatch for fictional Alder depot.", DemoNote(first, target));
        Assert.Equal("Training dispatch for fictional Fern depot.", DemoNote(first, other));
        Assert.Equal(0L, DemoScalar(firstCentral, "SELECT count(*) FROM sqlite_schema WHERE name = 'demo_note'"));
        Assert.Equal(2L, DemoScalar(first.Published.Forms, "SELECT count(*) FROM templates"));
        Assert.Equal("Sample depot record", DemoScalar(first.Published.Forms,
            "SELECT title FROM templates WHERE id <> '226a908c-10b8-4d07-afcd-8bb7506abf6c'"));
        Assert.Equal(0L, DemoScalar(first.Published.Forms,
            "SELECT assignment_eligible FROM templates WHERE id = '226a908c-10b8-4d07-afcd-8bb7506abf6c'"));
        Assert.Equal(0L, DemoScalar(first.Published.Forms, "SELECT count(*) FROM instances"));

        UserProfile oldProfile;
        await using (var app = await Start(demo: first))
        {
            using var client = app.GetTestClient();
            await Expect(Get(client, $"/workspaces/{target.WorkspaceId:N}", ""), HttpStatusCode.Redirect);
            await Expect(StageInvitation(client, target.Key), HttpStatusCode.NotFound);
            await Expect(StageInvitation(client, expired), HttpStatusCode.NotFound);
            var tampered = (token[0] == 'A' ? "B" : "A") + token[1..];
            await Expect(StageInvitation(client, tampered), HttpStatusCode.NotFound);
            using var staged = await StageInvitation(client, token);
            Assert.Equal(HttpStatusCode.Redirect, staged.StatusCode);
            var pending = Cookie(staged);
            using var guest = await Get(client, "/invitations/accept", pending);
            Assert.Equal("/login", guest.Headers.Location!.OriginalString);
            var session = await SignIn(client, "bob", pending);
            using var catalog = await Get(client, "/forms?q=training", session);
            catalog.EnsureSuccessStatusCode();
            Assert.Contains("Sample depot record", await catalog.Content.ReadAsStringAsync());
            oldProfile = await GetProfile(client, session);
            Assert.Empty(await Workspaces(client, session));

            var offerStore = app.Services.GetRequiredService<IFreightOfferRepository>();
            var offer = Assert.Single(offerStore.List(), offer => offer.Details.Origin == "Alder depot");
            Assert.Equal(target.AdministratorId, offer.Owner.Value);
            offerStore.Add(FreightOffer.Create(new(Guid.NewGuid()), oldProfile.Id, offer.Details, offer.PublishedAt));

            var acceptingSession = session + "; " + pending;
            using var confirm = await Get(client, "/invitations/accept", acceptingSession);
            confirm.EnsureSuccessStatusCode();
            var html = await confirm.Content.ReadAsStringAsync();
            var form = (Cookie(confirm), Field(html, "__RequestVerificationToken"));
            var id = Field(html, "invitation");
            await Expect(InvitationPost(client, "/invitations/accept", acceptingSession, form, "invitation", id),
                HttpStatusCode.Redirect);
            await Expect(StageInvitation(client, token), HttpStatusCode.NotFound);
            var membership = Assert.Single(await Workspaces(client, session));
            Assert.Equal(target.WorkspaceId.ToString("N"), membership.Id);
            Assert.Equal("member", membership.Role);
            await Expect(Get(client, $"/workspaces/{target.WorkspaceId:N}", session), HttpStatusCode.OK);
            await Expect(Get(client, $"/workspaces/{other.WorkspaceId:N}", session), HttpStatusCode.NotFound);
        }

        BuildDemo(second, DemoFixture.Replace("Alder depot", "Alder annex", StringComparison.Ordinal));
        Assert.Equal(3L, DemoScalar(firstCentral, "SELECT count(*) FROM users"));
        Assert.Equal(2L, DemoScalar(second.Published.Central, "SELECT count(*) FROM users"));
        Assert.Equal(2L, DemoScalar(second.Published.Central, "SELECT count(*) FROM memberships"));
        Assert.Equal(0L, DemoScalar(second.Published.Central, "SELECT count(*) FROM workspace_invitations"));
        Assert.Equal("keep", File.ReadAllText(outside));
        Assert.Equal("Training dispatch for fictional Alder annex.", DemoNote(second, target));
        var fresh = DemoInvitations.Create(second, target.Key, origin).Fragment[1..];
        await using var replacement = await Start(demo: second);
        using var replacementClient = replacement.GetTestClient();
        var replacementOffers = replacement.Services.GetRequiredService<IFreightOfferRepository>().List();
        Assert.Equal(5, replacementOffers.Count);
        Assert.Equal(DateTimeOffset.Parse("2030-01-01T08:01:00Z", System.Globalization.CultureInfo.InvariantCulture),
            Assert.Single(replacementOffers, offer => offer.Details.Origin == "Alder annex").PublishedAt);
        Assert.Contains(replacementOffers, offer => offer.Details.Origin == "Alder annex");
        await Expect(StageInvitation(replacementClient, oldToken), HttpStatusCode.NotFound);
        using var freshStage = await StageInvitation(replacementClient, fresh);
        Assert.Equal(HttpStatusCode.Redirect, freshStage.StatusCode);
        var signedInAgain = await SignIn(replacementClient, "bob");
        Assert.NotEqual(oldProfile.Id, (await GetProfile(replacementClient, signedInAgain)).Id);
        Assert.Empty(await Workspaces(replacementClient, signedInAgain));
    }

    [Fact]
    public void DemoRejectsUnsafeRootsInvalidSnapshotsAndUnpublishedStages()
    {
        var active = MarkDemoRoot("active");
        BuildDemo(active, DemoFixture);
        Assert.Throws<IOException>(() => BuildDemo(active, DemoFixture));
        var previous = File.ReadAllBytes(active.Published.Central);
        var empty = MarkDemoRoot("next");
        Assert.Throws<System.Text.Json.JsonException>(() => BuildDemo(empty, "{"));
        Assert.Throws<System.Text.Json.JsonException>(() => BuildDemo(empty,
            DemoFixture.Replace("\"publishedAt\": \"2030-01-01T08:01:00Z\",", "", StringComparison.Ordinal)));
        Assert.Throws<System.Text.Json.JsonException>(() => BuildDemo(empty,
            DemoFixture.Replace("2030-01-01T08:01:00Z", "2030-01-01T08:01:00", StringComparison.Ordinal)));
        Assert.Throws<System.Text.Json.JsonException>(() => BuildDemo(empty,
            DemoFixture.Replace("2030-01-02T09:00:00Z", "2030-01-02T09:00:00", StringComparison.Ordinal)));
        Assert.Throws<InvalidDataException>(() => BuildDemo(empty,
            DemoFixture.Replace("demo-freight", "demo-logistics", StringComparison.Ordinal)));
        Assert.Throws<InvalidDataException>(() => BuildDemo(empty,
            DemoFixture.Replace("10000000-0000-4000-8000-000000000001", "00000000-0000-0000-0000-000000000000",
                StringComparison.Ordinal)));
        Assert.Single(Directory.GetFileSystemEntries(Path.GetDirectoryName(empty.Published.DirectoryPath)!));

        // Model a process interrupted after creating an incomplete staging directory.
        Directory.CreateDirectory(empty.CreateStage().DirectoryPath);
        Assert.ThrowsAny<IOException>(() => empty.Published.ReadReady());
        Assert.Equal(previous, File.ReadAllBytes(active.Published.Central));

        var unmarked = Directory.CreateDirectory(Path.Combine(directory.FullName, DemoRoot.DirectoryName)).FullName;
        var sentinel = Path.Combine(unmarked, "unrelated.db");
        File.WriteAllText(sentinel, "keep");
        Assert.ThrowsAny<IOException>(() => DemoRoot.Open("Test", unmarked, DemoPublicRoot));
        Assert.Throws<InvalidOperationException>(() => DemoRoot.Open("Production", unmarked, DemoPublicRoot));
        Assert.Throws<InvalidOperationException>(() => DemoRoot.Open("Unknown", unmarked, DemoPublicRoot));
        Assert.Throws<IOException>(() => DemoRoot.Open("Demo", DemoRoot.DirectoryName, DemoPublicRoot));
        var nested = Directory.CreateDirectory(Path.Combine(active.Published.Workspaces, DemoRoot.DirectoryName));
        File.WriteAllText(Path.Combine(nested.FullName, DemoRoot.MarkerName), DemoRoot.MarkerContents);
        Assert.Throws<IOException>(() => DemoRoot.Open("Test", nested.FullName, DemoPublicRoot));
        if (OperatingSystem.IsLinux())
        {
            var aliasParent = Path.Combine(directory.FullName, "alias");
            Directory.CreateSymbolicLink(aliasParent, Path.Combine(directory.FullName, "active"));
            Assert.Throws<IOException>(() => DemoRoot.Open("Test", Path.Combine(aliasParent, DemoRoot.DirectoryName), DemoPublicRoot));
            Directory.Delete(aliasParent);
        }
        Assert.Equal("keep", File.ReadAllText(sentinel));
    }

    [Fact]
    public void DemoRejectsRootsWithinRenamedProjectsLegacyDefaultStorage()
    {
        var legacy = Directory.CreateDirectory(Path.Combine(directory.FullName, "RouteControl.Web", "data"));
        var newRoot = Directory.CreateDirectory(Path.Combine(directory.FullName, "ServiceHub.Web"));
        var workspaceRoot = Directory.CreateDirectory(Path.Combine(legacy.FullName, "workspaces"));
        var demoPath = Directory.CreateDirectory(Path.Combine(workspaceRoot.FullName, DemoRoot.DirectoryName));
        File.WriteAllText(Path.Combine(demoPath.FullName, DemoRoot.MarkerName), DemoRoot.MarkerContents);
        var sentinel = Path.Combine(workspaceRoot.FullName, "existing.txt");
        File.WriteAllText(sentinel, "keep");
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            ContentRootPath = newRoot.FullName,
            EnvironmentName = "Test",
            Args = []
        });
        builder.Configuration["Storage:Path"] = null;
        builder.Configuration["Storage:WorkspaceRoot"] = null;
        builder.Configuration["Marketplace:Directory"] = null;

        var ordinary = ServiceHubApplication.OrdinaryStorage(builder);
        Assert.Equal(Path.Combine(legacy.FullName, "routecontrol.db"), ordinary.Central);
        Assert.Equal(workspaceRoot.FullName, ordinary.Workspaces);
        Assert.Equal(Path.Combine(legacy.FullName, "marketplace"), ordinary.Marketplace);
        Assert.Throws<IOException>(() => DemoRoot.Open("Test", demoPath.FullName,
            ServiceHubApplication.PublicRoot(builder.Environment), ordinary.ProtectedPaths));
        Assert.False(Directory.Exists(Path.Combine(demoPath.FullName, "generation")));
        Assert.Equal("keep", File.ReadAllText(sentinel));
    }

    [Theory]
    [InlineData("DROP TABLE workspace_invitations")]
    [InlineData("DELETE FROM memberships")]
    [InlineData("UPDATE users SET subject = 'replacement-' || subject")]
    public async Task DemoRejectsIncompleteCentralRegistryBeforeStartupOrInvitation(string mutation)
    {
        var root = MarkDemoRoot("registry");
        BuildDemo(root, DemoFixture);
        DemoScalar(root.Published.Central, mutation);

        await Assert.ThrowsAsync<InvalidDataException>(() => Start(demo: root));
        Assert.Throws<InvalidDataException>(() =>
            DemoInvitations.Create(root, "demo-logistics", new Uri("https://localhost")));
    }

    [Fact]
    public async Task DemoBuildCliRejectsPublicRootWithoutWritingFiles()
    {
        var root = MarkDemoPath(Path.Combine("wwwroot", "assets"));
        var fixture = Path.Combine(directory.FullName, "snapshot.json");
        File.WriteAllText(fixture, DemoFixture);

        await AssertDemoCliRefused(["--demo-build", "Test", root, fixture]);
        Assert.Equal(Path.Combine(root, DemoRoot.MarkerName), Assert.Single(Directory.GetFileSystemEntries(root)));
    }

    [Fact]
    public void DemoOverlapDetectsPhysicalAliasesThroughExistingAncestors()
    {
        var publicRoot = Path.Combine(directory.FullName, "public");
        var alias = Path.Combine(directory.FullName, "alias");
        var demoRoot = Path.Combine(alias, "assets", DemoRoot.DirectoryName);

        // Model a bind mount without requiring elevated mount privileges in CI.
        string? Identity(string path) => path == publicRoot || path == alias ? "public-directory" : null;

        Assert.True(SqliteStoragePaths.OverlapsDirectory(demoRoot, publicRoot, Identity));
        Assert.True(SqliteStoragePaths.OverlapsDirectory(publicRoot, demoRoot, Identity));
        Assert.True(SqliteStoragePaths.OverlapsDirectory(demoRoot, Path.Combine(publicRoot, "assets"), Identity));
        Assert.False(SqliteStoragePaths.OverlapsDirectory(demoRoot, Path.Combine(publicRoot, "other"), Identity));
    }

    [Fact]
    public void LinuxMountOverlapDetectsBindSourceBelowProtectedDirectory()
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        string[] mounts =
        [
            "1 0 8:1 / / rw - ext4 /dev/example rw",
            "2 1 8:1 /site/public/assets /release rw - ext4 /dev/example rw"
        ];
        const string demoRoot = "/release/routecontrol-demo-data";

        Assert.True(LinuxMountPaths.Overlap(demoRoot, "/site/public", mounts));
        Assert.True(LinuxMountPaths.Overlap("/site/public", demoRoot, mounts));
        Assert.False(LinuxMountPaths.Overlap(demoRoot, "/site/private", mounts));
    }

    [Theory]
    [InlineData("generation")]
    [InlineData("generation/workspaces")]
    [InlineData("generation/routecontrol.db")]
    public void LinuxDemoRootRejectsDescendantMountFromPreviousRelease(string descendant)
    {
        const string root = "/release/current/routecontrol-demo-data";
        string[] mounts =
        [
            "1 0 8:1 / / rw - ext4 /dev/example rw",
            $"2 1 8:1 /release/previous/routecontrol-demo-data/{descendant} {root}/{descendant} rw - ext4 /dev/example rw"
        ];

        var error = Assert.Throws<IOException>(() => LinuxMountPaths.RejectDescendantMounts(root, mounts));
        Assert.Contains("beneath the disposable demo root", error.Message);
    }

    [Fact]
    public void LinuxDemoRootAllowsItsOwnMountAndUnrelatedPrefixSibling()
    {
        const string root = "/release/current demo/routecontrol-demo-data";
        string[] mounts =
        [
            "1 0 8:1 / / rw - ext4 /dev/example rw",
            @"2 1 8:1 /release /release/current\040demo rw - ext4 /dev/example rw",
            @"3 2 8:1 /isolated /release/current\040demo/routecontrol-demo-data rw - ext4 /dev/example rw",
            @"4 2 8:1 /previous /release/current\040demo/routecontrol-demo-data-old/generation rw - ext4 /dev/example rw"
        ];

        LinuxMountPaths.RejectDescendantMounts(root, mounts);

        string[] redirected = [.. mounts,
            @"5 3 8:1 /previous/generation /release/current\040demo/routecontrol-demo-data/generation rw - ext4 /dev/example rw"];
        Assert.Throws<IOException>(() => LinuxMountPaths.RejectDescendantMounts(root, redirected));
    }

    [Fact]
    public void LinuxDemoRootFailsClosedWithoutContainingMountInformation()
    {
        string[] mounts = ["1 0 8:1 / /other rw - ext4 /dev/example rw"];
        Assert.Throws<IOException>(() => LinuxMountPaths.RejectDescendantMounts("/release/current/routecontrol-demo-data", mounts));
    }

    [Theory]
    [InlineData("Storage__WorkspaceRoot", true)]
    [InlineData("Marketplace__Directory", false)]
    [InlineData("Storage__Path", false)]
    public async Task DemoBuildCliRejectsOrdinaryStorageOverlap(string setting, bool useParent)
    {
        var root = MarkDemoPath("shared");
        var existing = Path.Combine(Path.GetDirectoryName(root)!, "existing.db");
        File.WriteAllText(existing, "ordinary storage");
        var fixture = Path.Combine(directory.FullName, "snapshot.json");
        File.WriteAllText(fixture, DemoFixture);
        var protectedPath = setting == "Storage__Path" ? Path.Combine(root, "central.db")
            : useParent ? Path.GetDirectoryName(root)! : root;

        await AssertDemoCliRefused(["--demo-build", "Test", root, fixture],
            storageSetting: new(setting, protectedPath));

        Assert.Equal(Path.Combine(root, DemoRoot.MarkerName), Assert.Single(Directory.GetFileSystemEntries(root)));
        Assert.Equal("ordinary storage", File.ReadAllText(existing));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DemoBuildCliRejectsLinkedSnapshotsWithoutWritingFiles(bool linkAncestor)
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        var fixtures = Directory.CreateDirectory(Path.Combine(directory.FullName, "fixtures")).FullName;
        var fixture = Path.Combine(fixtures, "snapshot.json");
        File.WriteAllText(fixture, DemoFixture);
        var alias = Path.Combine(directory.FullName, "fixture-alias");
        if (linkAncestor)
        {
            Directory.CreateSymbolicLink(alias, fixtures);
        }
        else
        {
            File.CreateSymbolicLink(alias, fixture);
        }
        var root = MarkDemoPath("linked-snapshot");
        try
        {
            await AssertDemoCliRefused(["--demo-build", "Test", root,
                linkAncestor ? Path.Combine(alias, "snapshot.json") : alias]);
            Assert.Equal(Path.Combine(root, DemoRoot.MarkerName), Assert.Single(Directory.GetFileSystemEntries(root)));
        }
        finally
        {
            if (linkAncestor)
            {
                Directory.Delete(alias);
            }
            else
            {
                File.Delete(alias);
            }
        }
    }

    [Theory]
    [InlineData("central")]
    [InlineData("marketplace")]
    [InlineData("workspace")]
    [InlineData("manifest")]
    public void DemoRejectsStoresOrManifestFromAnotherGeneration(string store)
    {
        var previous = MarkDemoRoot("previous");
        var next = MarkDemoRoot("next");
        BuildDemo(previous, DemoFixture);
        BuildDemo(next, DemoFixture);
        var target = previous.Published.ReadReady().Single(seed => seed.Key == "demo-logistics");

        // Old central data has an unexpired invitation even though both
        // generations have identical fixture IDs and schema versions.
        DemoInvitations.Create(previous, target.Key, new Uri("https://localhost"));
        Assert.Equal(1L, DemoScalar(previous.Published.Central, "SELECT count(*) FROM workspace_invitations"));
        Assert.Equal(0L, DemoScalar(next.Published.Central, "SELECT count(*) FROM workspace_invitations"));

        string StorePath(DemoGeneration generation) => store switch
        {
            "central" => generation.Central,
            "marketplace" => SqliteFreightOffers.DatabasePath(generation.Marketplace),
            "workspace" => new SqliteWorkspaceStorage(generation.Workspaces, generation.Central,
                SqliteFreightOffers.DatabasePath(generation.Marketplace)).DatabasePath(new(target.WorkspaceId)),
            "manifest" => generation.Manifest,
            _ => throw new ArgumentException("Invalid test store.")
        };

        File.Copy(StorePath(previous.Published), StorePath(next.Published), overwrite: true);
        Assert.Throws<InvalidDataException>(() => next.Published.ReadReady());
        Assert.Throws<InvalidDataException>(() => DemoInvitations.Create(next, target.Key, new Uri("https://localhost")));
    }

    [Fact]
    public void DemoRejectsChangedOrIncompleteManifest()
    {
        var root = MarkDemoRoot("manifest");
        BuildDemo(root, DemoFixture);
        var path = root.Published.Manifest;
        var original = File.ReadAllBytes(path);
        var manifest = JsonSerializer.Deserialize<DemoManifest>(original)!;
        var different = manifest.Seeds[0] with { Key = "different-key" };
        File.WriteAllBytes(path, JsonSerializer.SerializeToUtf8Bytes(manifest with
        {
            Seeds = manifest.Seeds.SetItem(0, different)
        }));
        Assert.Throws<InvalidDataException>(() => root.Published.ReadReady());

        File.WriteAllBytes(path, JsonSerializer.SerializeToUtf8Bytes(manifest with
        {
            Seeds = manifest.Seeds.RemoveAt(0)
        }));
        Assert.Throws<InvalidDataException>(() => root.Published.ReadReady());

        File.WriteAllBytes(path, original);
        Assert.Equal(manifest.Seeds.Length, root.Published.ReadReady().Length);
    }

    [Theory]
    [InlineData(true, false, null, null)]
    [InlineData(false, true, null, null)]
    [InlineData(false, false, "true", null)]
    [InlineData(false, false, null, "true")]
    [InlineData(false, false, "", null)]
    public void DemoInvitationDeliveryRejectsEachRestrictedContext(bool inputRedirected, bool outputRedirected,
        string? ci, string? githubActions) =>
        Assert.Throws<InvalidOperationException>(() =>
            DemoInvitations.RequireInteractiveDelivery(inputRedirected, outputRedirected, ci, githubActions));

    [Theory]
    [InlineData(null)]
    [InlineData("CI")]
    [InlineData("GITHUB_ACTIONS")]
    public async Task DemoInvitationCliRefusesRedirectedOrCiDeliveryWithoutCreatingInvitation(string? environmentFlag)
    {
        var root = MarkDemoRoot("cli");
        BuildDemo(root, DemoFixture);
        var central = root.Published.Central;
        Assert.Equal(0L, DemoScalar(central, "SELECT count(*) FROM workspace_invitations"));

        await AssertDemoCliRefused(["--demo-invite", "Test", Path.GetDirectoryName(root.Published.DirectoryPath)!,
            "demo-logistics", "https://localhost"], environmentFlag);
        Assert.Equal(0L, DemoScalar(central, "SELECT count(*) FROM workspace_invitations"));
    }

    private async Task AssertDemoCliRefused(string[] arguments, string? environmentFlag = null,
        KeyValuePair<string, string>? storageSetting = null)
    {
        var start = new ProcessStartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            WorkingDirectory = directory.FullName
        };
        start.ArgumentList.Add(typeof(ServiceHubApplication).Assembly.Location);
        foreach (var argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }
        start.Environment.Remove("CI");
        start.Environment.Remove("GITHUB_ACTIONS");
        if (environmentFlag is not null)
        {
            start.Environment[environmentFlag] = "true";
        }
        if (storageSetting is { } setting)
        {
            start.Environment[setting.Key] = setting.Value;
        }

        using var process = Process.Start(start) ?? throw new InvalidOperationException("Could not start demo CLI.");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var output = process.StandardOutput.ReadToEndAsync(timeout.Token);
        var errors = process.StandardError.ReadToEndAsync(timeout.Token);
        try
        {
            await process.WaitForExitAsync(timeout.Token);
            Assert.Equal(1, process.ExitCode);
            Assert.Empty(await output);
            Assert.Equal("Demo command failed. Verify mode, root, snapshot and command arguments.", (await errors).Trim());
        }
        finally
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync();
            }
        }
    }

    private DemoRoot MarkDemoRoot(string release) => DemoRoot.Open("Test", MarkDemoPath(release), DemoPublicRoot);

    private string MarkDemoPath(string release)
    {
        var path = Directory.CreateDirectory(Path.Combine(directory.FullName, release, DemoRoot.DirectoryName)).FullName;
        File.WriteAllText(Path.Combine(path, DemoRoot.MarkerName), DemoRoot.MarkerContents);
        return path;
    }

    private static void BuildDemo(DemoRoot root, string fixture)
    {
        using var source = new MemoryStream(Encoding.UTF8.GetBytes(fixture));
        DemoRelease.Build(root, source);
    }

    private static object? DemoNote(DemoRoot root, SeedWorkspace seed)
    {
        var generation = root.Published;
        var storage = new SqliteWorkspaceStorage(generation.Workspaces, generation.Central,
            SqliteFreightOffers.DatabasePath(generation.Marketplace));
        return storage.ReadFixtureNote(new(seed.WorkspaceId));
    }

    private static object? DemoScalar(string path, string sql)
    {
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path, Mode = SqliteOpenMode.ReadWrite, Pooling = false
        }.ToString());
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return command.ExecuteScalar();
    }
}
