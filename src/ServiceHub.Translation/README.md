# Document translation

Open `/translation` from the dashboard to start a private request. Enter source
and target language codes and upload one to four PDF or UTF-8 text files, with a
2 MiB limit per file. A private edit replaces the draft and its uploads. Published
document versions are immutable.

Choose the documents that may be shared and confirm the discovery summary before
publishing. Assignment discovery contains the language pair and the optional
owner-confirmed summary. Use the shared Assignments page to subscribe, express
interest, compare interested providers and award the work. The award must
explicitly share the chosen documents. The selected translator can open the
request from the Translation page and deliver a batch of results privately.
The owner can download the results, accept delivery or end provider access once
an award exists. Before award, use the shared Withdraw action. Revocation of the
translator role also denies subsequent provider access.

The Translation project has its own SQLite store and references neither the web
host nor Assignments. The host supplies the authenticated user's personal
workspace, the shared marketplace scope, active translator role, publication
bridge and award-based access. The translation type ID is
`0b5fdcc6-e0ab-4ecd-8e22-f59e33725a1a`. The shared assignment ID is the request
ID, and the opaque attachment reference resolves to that request's frozen
selection. Assignment authorization checks the award and current eligibility before
the Translation module checks its own resource state and selected documents.
Personal workspace scope is separate from the marketplace scope used for type
subscriptions. The web host stores both databases alongside its central data,
outside public serving. Files are served as downloads with caching disabled.

Saving a draft never calls publication. Explicit publication freezes the selected
versions using the current draft generation. The host then creates and publishes
the assignment in a single Assignments transaction, including eligible subscriber
inbox entries. If the second step fails, retry with the same revision and
selection. The stable assignment ID makes that retry safe. Once awarded, owner
withdrawal and acceptance close access within Translation. The Assignment system
retains the original award. Closing or revoking access applies to future requests.

Authenticated clients can list owned request IDs at `GET /translation/api/requests`
and retrieve authorized metadata at `GET /translation/api/requests/{id}`.
Mutations use the same antiforgery-protected form endpoints as the UI. Send
`Accept: application/json` for a JSON success response. Upload requests must
include their content length. Draft revisions and delivery IDs identify retries.
