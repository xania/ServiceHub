# Assignments

Reference the library from an ASP.NET Core host. Register the host's authentication
and authorization and its actor, workspace access and provider eligibility adapters.
Call `AddAssignments` with a dedicated private storage directory and the source-owned
type descriptors. Call `MapAssignments` to install the UI and JSON API under
`/workspaces/{workspaceId}/assignments`. Keep the SQLite directory outside public
file serving and reuse it across restarts. Existing draft databases migrate in place.

Each source registers an immutable GUID for a logical assignment type. Reuse that
GUID across source versions. A feature route can call `AssignmentOperations.CreateDraft`
with opaque source and attachment references. The generic draft API accepts private
text and a type ID. Sources supply opaque references through their trusted route.
The module requires workspace access and keeps reference values out of discovery,
notifications and contact handoff.

Types marked `RequiresSourceWorkflow` are excluded from generic drafts. A trusted source
route can use `PublishSource` to publish a safe summary and an approved opaque
attachment reference in one transaction with the usual subscription notices.
The source supplies a stable publication ID. The same request returns that ID
without a second event. For direct resource delivery, another summary, resource, workspace, or withdrawn offer
with the same ID conflicts.

Publication requires a separately entered discovery title and summary. The owner
approves these fields and must exclude sensitive information. Discovery requires
workspace access, current eligibility and a subscription with the exact type GUID.
Subscriptions identify the authenticated provider and the registered type across
workspaces. Eligibility is evaluated in the current workspace. Providers can remove
their subscriptions after losing eligibility.

The publication transaction records the safe projection and inserts inbox entries for
current eligible subscribers. The policy and workspace ports must support checking
candidate provider IDs independently of the current request actor. Use synchronous
policy checks that do not call back into Assignments writes, since publication holds
the module's write transaction while checking recipients. Restart or repeated
publication cannot duplicate an inbox entry or send a notice for a private draft.
The module rechecks visibility when serving its inbox. Optional
`IAssignmentPublishedHandler` integrations still receive the first publication's
safe projection after commit and remain best-effort. The built-in inbox is durable
independently of those handlers.

An interest entry gives the owner a provider ID to consider. Owners can choose a
currently eligible subscribed provider who expressed interest, and explicitly
select which source resources to share. The award row is unique per assignment
and records both the selected provider and resource choices. That same committed
row supplies the award notices to the owner and recipient. Awarded assignments
leave discovery and cannot be withdrawn. An optional contact value supplied
with interest or award is consent to share it with the opposite party if there
is an award. The handoff endpoint returns just the contact the other party opted
to share, and rechecks workspace access and provider eligibility.

To serve resources, register one `IAssignmentResourceAccess` per supported type.
The resource route checks the current actor, award, selected slot and provider
eligibility before calling that type's adapter with an `AssignmentResourceGrant`.
The adapter must validate the reference against the scope and current resource
visibility in its own source before opening a stream. It should return null when
access is unavailable. The adapter owns the underlying data and need not update
its own database when an award is made. Hosts composing another resource route
must use the same authorization contract before passing the grant to the adapter.

The JSON API includes `/api/subscription-types`, `/api/subscriptions`,
`/api/inbox`, `/api/{assignmentId}/interest` and `/api/{assignmentId}/award`.
The handoff and download routes are `/{assignmentId}/handoff` and
`/{assignmentId}/resources/{Source|Attachment}`. Hosts should keep request and
response bodies out of logs.

Owners can revoke an award's resource grants from the workspace page or with
`DELETE /api/{assignmentId}/resource-grants`. The award and optional contact
handoff remain recorded. Withdrawal closes an unawarded offer.
