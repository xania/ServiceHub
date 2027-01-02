# ServiceHub

ServiceHub is a .NET 10 application for freight route planning. The
application supports Google sign-in, a private profile dashboard, and isolated
workspaces.

## Local development

Install the .NET 10 SDK and PowerShell 7.4 or later. Trust the ASP.NET Core
development certificate once, then run the app on the documented local HTTPS URL.

    dotnet dev-certs https --trust
    dotnet run --project src/ServiceHub.Web -- --urls https://localhost:7043

Open https://localhost:7043. The home page and `/health` are available without
Google configuration. To enable sign-in, create a Google OAuth **Web application**
client with `https://localhost:7043/signin-google` as an authorized redirect URI.
Configure the Google consent screen for an external audience and make it available
to the intended accounts. Google's Testing publication status limits access to
its configured test users. ServiceHub applies no email or domain allowlist.

Set these environment variables in the process that runs the app. Supply the
client secret through a private environment or secret manager.

| Variable | Purpose |
| --- | --- |
| `Authentication__Google__ClientId` | Google OAuth web client ID |
| `Authentication__Google__ClientSecret` | Google OAuth web client secret |
| `Storage__Path` | Optional central SQLite file path. Defaults to `data/routecontrol.db` under the application content root. |
| `Storage__WorkspaceRoot` | Optional workspace storage root. Defaults to `data/workspaces` under the application content root. |
| `Marketplace__Directory` | Optional directory for the global `marketplace.db` file. Defaults to `data/marketplace` under the application content root. |
| `Forms__Directory` | Optional private directory for `forms.db`. Defaults to `data/forms` under the application content root. |
| `Forms__CatalogAdministrators` | Comma-separated internal profile GUIDs allowed to manage the Forms catalog. An empty setting grants nobody catalog access. |
| `Assignments__Directory` | Enables workspace Assignments and form offers. Must equal the existing shared Assignments directory (central database filename plus `.translation/assignments`); never redirects Translation storage. Omit it to keep the independent Forms workflow. |
| `Assignments__ProviderIds` | Comma-separated internal profile GUIDs eligible for the synthetic form type in their workspaces. An empty setting grants no provider eligibility. |

The default central database filename `routecontrol.db` is retained for compatibility.
If the `ServiceHub.Web` content root has a sibling `RouteControl.Web/data`
directory from an older checkout, the default central, workspace, and marketplace
stores use that directory. When default storage is needed, startup fails on
legacy directory access or I/O errors rather than creating a replacement database.
Explicit storage settings take precedence and resolve relative paths against the
current content root.

The app creates or upgrades the central database at startup. Reuse all
configured storage locations across runs to preserve profiles, membership,
workspace selections, and workspace data. Use a local writable disk.
Verify filesystem locking and durability before using SQLite on network-backed
storage, including in Azure App Service. Keep databases, private configuration,
and secrets out of Git.

The marketplace store opens when the marketplace service is first used. Keep its
directory on application-controlled storage outside workspace storage.

The Forms offer adapter supports an explicitly seeded synthetic template. The
Forms catalog administrator can disable its assignment offers. Other templates
remain private. An owner chooses a workspace, writes the public summary, and
selects the saved PDF before publishing. The offer uses the logical template's
GUID. Providers subscribe through their workspace's Assignments page.

Each saved form can back one offer. Repeated identical requests reuse it. A
Forms-owned transaction keeps the approved revision and template eligibility
stable while Assignments commits the offer and subscription notices. A later
edit or eligibility change invalidates the PDF reference. Owners can withdraw
the safe listing before award or revoke download access after award. An award
only opens the selected PDF when the owner also checks the attachment grant.

## Identity and access

The Google adapter uses the ASP.NET Core OAuth handler's authorization-code flow
with PKCE and correlation checks. It maps the issuer and stable subject from
Google's user-info response to an internal user ID. The session contains the
internal ID. SQLite stores the external identity mapping and the initial profile
name and email. Email is profile data and is never used to link accounts.

`/dashboard` and `/profile` require an authenticated session. Both resolve the
profile from that session. Sign-in grants no module permissions. Endpoints
without explicit authorization metadata are denied by default. Future module
endpoints must check their workspace membership before opening storage and
enforce any additional permissions their operations require.

## Workspaces and storage operations

The dashboard shows the workspaces the signed-in user belongs to. Creating a
workspace gives its creator administrator membership. Accounts start with an
empty list. Switching updates the user's saved selection. Workspace URLs check
membership directly, including when the requested workspace differs from the
saved selection. The central database stores identity, registry, membership, and
selection data.

Each workspace directory is named with an application-generated opaque ID and
contains its own SQLite database. Keep the root outside public file serving and
restrict filesystem write access to the application account and trusted
operators. The application rejects linked path components and SQLite sidecars.
It provisions the database before publishing the registry entry and creator
membership in one central transaction. A failed provisioning attempt can leave
an unregistered directory. Retrying uses a fresh ID and never adopts those files.

The workspace directory is the unit of storage export, backup, restore, and
deletion. For offline maintenance, stop the application before copying, replacing,
or removing workspace files so that SQLite sidecars remain consistent with the
database. Restore a backup to its original workspace ID. Back up central identity
and membership metadata separately. Removing a workspace directory takes that
workspace's data offline and leaves its registry and membership intact. These
operations are operator-managed and have no HTTP endpoints.

## Private route planning

Planning requires a signed-in member with an explicit planning entitlement for
the requested workspace. The built-in entitlement provider denies access by
default. Both endpoints accept JSON and require the dashboard's antiforgery
cookie and token, sent in the `RequestVerificationToken` header.

- `PUT /workspaces/{id}/planning/facts` replaces that workspace's planning facts.
  Send `loading` and `unloading` durations and a `legs` array with `from`, `to`,
  `duration`, and `kilometers` for each directed connection. Durations use
  strings such as `00:30:00`. Locations match catalogue text exactly.
- `POST /workspaces/{id}/planning/preview` takes `offerIds`, `startLocation`,
  `startsAt`, `horizonEndsAt`, `currency`, `costPerHour`, and
  `costPerKilometer`. Use ISO 8601 timestamps with offsets and select up to 12
  catalogue offers in the same currency. The hourly rate applies to travel,
  waiting, loading, and unloading. The preview includes route segments, gross
  return, costs, net return, and search coverage. Previewing leaves the
  catalogue and stored planning facts unchanged.

## Workspace invitations

Workspace administrators can create and revoke invitations from the dashboard.
For local testing, set the environment to Development and set
`Invitations__Origin=https://localhost:7043` to match the app's HTTPS URL. The
development transport displays a delivery preview for the supplied address so
you can copy the link into a separate browser session. It sends no email.
A production transport has not been configured.

The existing invitation cookie name and data protection purpose, __Host-RouteControlInvitation, are retained for compatibility across the internal rename.

Invitation links expire after 48 hours and should be handled like passwords.
The recipient signs in with their own account and confirms acceptance before
receiving member access to the named workspace.

## Forms

Open **Forms** from the dashboard to search published templates, save a private
form, or reopen a saved form. **Generate and download saved PDF** renders the
last saved values using the version recorded when the form was created.
PDFs are returned directly to the owner and are not kept on disk.

Catalog administrators publish and update sample templates at `/forms/admin`.
The administrator setting uses the internal ID available at `/profile`. Shared
workspace administrators have no catalog access by default. Disabling a template
prevents new instances while owners retain access to forms they already saved.
The sample input accepts up to 64 printable ASCII characters per field.

The Forms database belongs on application-controlled storage outside the public
root, shared workspace storage, and the marketplace directory. Back it up
along with the central profile database so that owner IDs remain valid. Forms
receives authenticated identity, personal workspace binding and catalog
permissions through `IFormsAccess`. ServiceHub uses the verified internal
profile ID as the Forms personal workspace key. Another host can supply its own
binding, initialize a dedicated database, and compose the same UI and endpoints
with `AddForms` and `MapForms`.

The built-in Arabic vehicle authorization is a private draft with a versioned
blank PDF. The owner can preview or download the last saved values. Any final
legal wording requires separate product-owner approval.

The renderer overlays saved values onto the exact paired, approved synthetic
blank PDF and named field manifest from commit
`8b2732a574e373c907dd5f9245be9b3b4d79a0ea`. The original page and blank
manual signature are preserved; non-fitting values are rejected rather than
truncated. Unicode bidi shaping uses embedded OFL Noto Naskh Arabic and Noto Sans
fonts (Latin font source: Google Fonts commit
`2984c575fdce412ee02b2baaba67672b9a9434d8`). No browser, external rendering
service, temporary PDF or user data in source control is required.

## Translator onboarding

Signed-in users can submit an application from the dashboard with directional
language pairs such as `en>nl`, qualification details, and optional textual
evidence. Approval is manual and does not confer sworn or legal translator status.

Set `TranslatorOnboarding__ReviewerIds` to a comma-separated list of designated
reviewers' internal profile IDs, available from their own `/profile` responses.
An empty list leaves review disabled. Designated reviewers can approve, reject,
or revoke other users' applications at `/translator/review`. Only the applicant
and designated reviewers can view the applicant's qualifications and evidence.

The module owns its SQLite table. ServiceHub supplies its private profile database
path to keep onboarding data with the corresponding ordinary or demo profiles.
A host can supply a different private database and implement `ITranslatorIdentity`
with its own authenticated user IDs and reviewer policy.

`ITranslatorEligibility` reads the current approval on each call. Translation
adapters should call `IsEligible` with the directional pair at the point where
they authorize acceptance or access, including delivery through an existing
subscription. Keep that lookup in the adapter and pass the resulting decision
to assignment code. The same approval state supplies `isTranslator` in the
internal profile and requires no separate grant to synchronize or cache.

The application and reviewer detail URLs ending in `/application` return JSON.
Writes use authenticated URL-encoded form submissions with the antiforgery
token from the associated page. Adding `Accept: application/json` to a successful
review write returns the new status and the `TranslatorRoleChanged` event for an
approval or revocation.

## Verification

    pwsh -NoProfile -File ./verify.ps1

The script builds in Release, runs integration tests against a simulated Google
backchannel and temporary SQLite files, and checks the compiled application over
loopback HTTP. CI runs the same script. Verification requires no OAuth
credentials, external database, or live profile data.

NuGet audit remains enabled for all packages and severities. NU1900-NU1904 are
nonblocking diagnostics locally and in CI; IssuePilot records them as low-priority
follow-ups. Invalid audit sources (NU1905) and actual restore, build, test, or
smoke failures still fail verification. Full CI is still mandatory.

## Disposable demo releases

**Every new demo release discards all changes in the old demo databases from active use**, including profiles, memberships, invitations, workspace changes, marketplace data, and saved forms. A returning real account gets a fresh internal profile without workspace membership. Each release uses its own source and schema without incremental migration.

The exclusively claimed deployment task pins a new isolated source worktree to the release commit and allocates a private directory named `routecontrol-demo-data`. Create it with only a file named `.disposable` containing `RouteControl disposable demo data v1`. Keep it separate from the web root and the ordinary storage locations resolved from `Storage:Path`, `Storage:WorkspaceRoot`, `Marketplace:Directory` and `Forms:Directory`. On Linux no mount boundary may exist below the disposable root, including a bind-mounted generation from any earlier release. The root itself may reside on a mount. Pass its canonical absolute path. Supported modes are `Development`, `Test` and `Demo`. Use an isolated temporary root for tests. These commands assume an already built release DLL.

```powershell
dotnet $dll --demo-build Demo $root snapshots/demo/v1.json
dotnet $dll --demo-invite Demo $root demo-logistics https://demo.example.invalid
dotnet $dll --demo-serve Demo $root --urls http://127.0.0.1:5000
```

Build requires a fresh marked root and a snapshot file with no links in its path. Demo commands reject roots that overlap the host's public files directory. Build stages the files, validates SQLite integrity and foreign keys, and publishes the whole `generation` directory in one rename. Startup and invitation generation verify the central schema and each seeded workspace's synthetic administrator. They also verify each database's binding to the release identity, complete manifest digest and store role. Ordinary startup has no reset step. An interrupted build can leave staging files. Use a fresh marked root for a new attempt.

Build before cutover. If generating invitations, do so while the new generation is offline under the same exclusive lifecycle. Quiesce and stop the old app and its writers before starting the verified new generation. Retain the previous worktree and generation until cutover succeeds so the deployment task can resume the previous release if needed. The existing guarded worktree cleanup owns eventual removal.

The optional invitation command delivers a bearer URL in an interactive local admin terminal. Keep the URL out of CI, transcripts, logs and source control. Send it privately. The token expires after two days and is single-use. The recipient signs in with a supported account and explicitly accepts to join the existing seeded workspace. A public seed key grants no access. Old tokens fail on the new generation. Demo sessions require sign-in again after an app restart.

See [the version 1 fixture format](snapshots/demo/README.md) for the data contract.

## ServiceHub test deployment

The CI workflow packages the existing Release build after both verification
steps pass on a push to `main` in `xania/ServiceHub`. The separate **Deploy
ServiceHub test site** job takes the immutable artifact from that build.
Deployments run one at a time and skip a queued revision if it is no longer
the tip of `main`. The job requires HTTPS `/health` to return both
`status: ok` and the packaged commit SHA after the restart.

### One-time setup, subject to owner approval

1. Obtain explicit approval from the issue owner for the Azure role assignment,
   activation, and first test release. Keep the repository variable
   `SERVICEHUB_TEST_DEPLOY_ENABLED` unset until setup is complete.
2. In the existing test app, confirm the F1 plan, the .NET 10 runtime and
   working startup command, HTTPS Only, and disabled SCM and FTP basic
   authentication. Keep the existing Google OAuth settings and redirect URI.
   The approved Windows app's existing persistent settings are
   `Storage__Path=D:\home\data\ServiceHub\profiles\routecontrol.db` and
   `Marketplace__Directory=D:\home\data\ServiceHub\marketplace`.
   The deployment pipeline uses Azure CLI to add only missing
   `Storage__WorkspaceRoot=D:\home\data\ServiceHub\workspaces` and
   `Forms__Directory=D:\home\data\ServiceHub\forms`, outside
   `site/wwwroot`; it does nothing when both values are already correct.
   It refuses a different or ambiguous existing workspace or Forms root
   or changed central, marketplace, or package settings and confirms both
   roots after an addition. It never migrates or resets a data store,
   overwrites OAuth settings, or prints app setting values. Verify persistent
   home storage and SQLite locking across restarts; if any live workspace
   or Forms data is still inside the deployed tree, separate backed-up
   migration and owner approval are required before enabling deployment.
3. Configure the existing app once for local Run From Package
   (`WEBSITE_RUN_FROM_PACKAGE=1`) and prebuilt ZIPs
   (`SCM_DO_BUILD_DURING_DEPLOYMENT=false`). Confirm the app's first release
   is ready before switching package mode. Releases upload application files
   and restart the site. Setup and infrastructure changes are separate.
   [Azure Run From Package setup](https://learn.microsoft.com/en-us/azure/app-service/deploy-run-package)
4. Create the GitHub environment `servicehub-test` with deployment branches
   restricted to the branch `main`. Set its `AZURE_WEBAPP_HOSTNAME` variable
   to the existing app's default `azurewebsites.net` hostname, without a scheme
   or path. An Entra administrator sets up a dedicated application and service
   principal with issuer `https://token.actions.githubusercontent.com`,
   audience `api://AzureADTokenExchange`, and subject
   `repo:xania/ServiceHub:environment:servicehub-test`. The environment's
   branch rule supplies the branch restriction for this subject. Keep client
   and tenant IDs in the environment secrets `AZURE_CLIENT_ID` and
   `AZURE_TENANT_ID`. Also configure `AZURE_SUBSCRIPTION_ID` and the complete
   existing web app resource ID (`AZURE_WEBAPP_RESOURCE_ID`) as environment secrets.
   Use federation without a client secret or publish profile. The Azure CLI
   step verifies the resource ID matches the configured HTTPS Windows hostname.
   [Azure OIDC setup](https://learn.microsoft.com/en-us/azure/app-service/deploy-github-actions)
5. An Entra/Azure administrator creates the dedicated federated identity
   and assigns a custom role at the existing web app resource scope only.
   The deployment needs `Microsoft.Web/sites/read`,
   `Microsoft.Web/sites/config/list/Action`, `Microsoft.Web/sites/config/Write`
   and `Microsoft.Web/sites/publish/Action`. App Service authorizes settings
   writes at app scope, not per setting; the versioned deployment script
   restricts its writes to the two approved missing workspace/Forms keys. The site identity read uses the exact site REST endpoint, not the higher-level site show command that also requests configuration. The settings read uses the
   exact App Service appsettings/list endpoint via Azure CLI rather than the
   higher-level list command, which also reads slot configuration names.
   The CLI setting update preserves existing values by reading and merging the
   settings collection before writing it; do not change settings concurrently
   as an administrator during deployment. Do not grant broad
   built-in roles, resource-group/subscription assignments, application
   creation, or role-assignment permissions to GitHub. Use that existing app
   scope even if the role definition must be available at a parent scope.
   [Kudu role requirements](https://learn.microsoft.com/en-us/azure/app-service/resources-kudu#rbac-permissions-required-to-access-kudu)
6. Once approved and configured, set the repository variable
   `SERVICEHUB_TEST_DEPLOY_ENABLED=true`. Use the next verified main push for
   the authorized release. Compare OAuth, HTTPS and storage settings before
   and after, confirm the expected SHA from `/health`, and use approved test
   access to confirm existing profiles, workspaces and marketplace records
   survive an app restart. Keep settings values and records out of CI logs.
   Demo snapshot and reset operations remain separately initiated.

### Failure recovery and rollback

CI identifies packaging, Azure sign-in, ZIP deployment and post-deployment
health failures by step. If a ZIP request timed out or was interrupted, check
the existing app's deployment history and current `/health` first, since the
server may still be finishing the upload. Retry a transient failure by rerunning
the full CI run if its revision is still main. A superseded run skips release.

For rollback, remove the enable variable and wait for active or queued releases
to finish or cancel them, then confirm any server-side deployment has finished.
Revert the faulty changes on main while deployment remains disabled. Let full
CI verify and package the revert revision. Confirm it is still the exact tip
of main and all required checks are green. When the owner approves deployment
of that revert, re-enable the existing test deployment variable and rerun the
full verified CI workflow for that exact main revision; a run completed while
the variable was disabled does not itself deploy. Check HTTPS health returns
the expected revert SHA and confirm persistent stores and OAuth settings
remain intact. If an immediate rollback is approved, an authorized operator
can instead deploy a retained known-good verified ZIP to the same app using
`scripts/Deploy-ServiceHub.ps1` with its original revision and confirm that
revision at `/health`. Retain known-good CI artifacts for the site's recovery
window. Check database compatibility before reverting application code.
Application rollback leaves the persistent stores in place. Re-enable
automation only after the current main revision is ready for release.
