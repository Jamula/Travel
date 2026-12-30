# M08 import privacy, retention and deletion

This is the owner-safe contract for [#85](https://github.com/Jamula/Travel/issues/85):
booking PDF import must not expose private trip data or silently keep it. It
is a boundary for [#80 PDF extraction](https://github.com/Jamula/Travel/issues/80)
and [#87 normalization](https://github.com/Jamula/Travel/issues/87), not a claim
that live Azure processing has been verified.
M01 trip membership and M02 owner-only import remain separate from the PDF
draft lifecycle. Real documents and provider credentials are not development
fixtures; use synthetic sentinels only.

## Access and provider selection

| Operation | Access and boundary |
| --- | --- |
| Upload a PDF, inspect an upload, read a draft or extraction, read an import receipt | Trip owner only; editor, viewer, anonymous and cross-trip requests are denied. An owner of another trip is not authorized here. |
| Select or change processing mode; delete an upload, extraction, draft or receipt | Trip owner only. A separate approval is required for Azure processing; owner role alone is not approval. |
| Read or delete an import's generated trip documents | Owner only for import-generated documents and metadata; do not grant editor/viewer access just because M02 has separate member-readable document routes. |
| Committed itinerary/reservation data and existing M02 documents | Follow the existing trip authorization and source/provenance rules; import deletion is not a blanket trip deletion or a way to mutate committed records. |

Unknown or inaccessible trips return the same not-found response; known trips
with insufficient membership return forbidden. Revocation, member removal and
loss of owner role immediately remove access to all import artifacts. Reusing
an ID must not bypass trip membership or an owner check. Drafts are not shared
through MCP or collaboration by default; adding such access needs an explicit
owner decision and a separate privacy review.

The default `local` mode is a bounded, in-process, no-network fallback. It
does not use Azure, AI, a third-party service or an external URL to fetch data.
Only explicitly supported local fields may become candidates; unsupported or
ambiguous content must remain unverified or be reported as unsupported, never
invented or silently treated as confirmed. If local extraction cannot handle a
scanned document, surface that limitation and stop; do not fall back to Azure.
The policy allows local mode without external approval or an owner flag; actual
upload and artifact access still require trip ownership as described above.
The explicit `azure` mode is disabled by default. An owner must separately
approve Azure processing and the particular real-document transfer; that
approval is not inherited from trip ownership, a local import, or the presence
of a credential. Without approval or a configured, owner-approved provider,
Azure requests are denied or explicitly unavailable; no upload or extracted
text is sent and no automatic local retry occurs for an Azure request.
Membership is rechecked after extraction before creating or returning a draft;
ownership lost during processing discards the result.

Azure AI is **not** a guaranteed $0 service. No paid Azure service may be
provisioned and no cost-bearing request may be sent under this contract: the
owner must first explicitly approve the service and allowance, and the
provider's pricing, limits and processing/retention settings must be verified.
Azure Document Intelligence can [retain submitted input and analysis results
for 24 hours without provider-side deletion](https://learn.microsoft.com/en-us/azure/foundry/responsible-ai/document-intelligence/data-privacy-security); this adapter does not call Delete
Analyze Result. Azure requests remain disabled without the separate server-side
`Travel:PdfImport:AzureRetentionApproved=true` exception, which must only be
set after owner approval of that retention and sanitized configuration
verification. The flag is not an approval in itself and is not set by this
work. The local 15-minute draft policy does not shorten provider retention.
The local fallback uses existing application resources and has no external
provider charge; it is not equivalent to Azure OCR or AI quality. No provider
credentials belong in a PDF, client input, Git, URL, response, log or telemetry.
Provider-token lifecycle is tracked separately in
[#84](https://github.com/Jamula/Travel/issues/84); if a credential is used,
it must be server-side, owner-approved, revocable and subject to that issue's
retention/deletion contract.

## Retention and deletion

The policy values are `MaxBytes = 1_048_576` (1 MiB), `MaxPages = 25`,
`MaxCandidates = 100` and `RetentionMinutes = 15`. Reject oversized uploads
and page/candidate counts visibly with fixed safe errors, before processing or
persisting unsafe input; do not silently truncate a file or discard overflow
candidates. Only a declared `application/pdf` media type (case-insensitive, with
optional MIME parameters) and a PDF header are acceptable; neither is proof of
a safe file, so malformed or unsupported PDFs are rejected with a safe error.
The MIME declaration and header checks do not authorize outbound access.

| Data | Retention and deletion boundary |
| --- | --- |
| Uploaded file bytes | No durable storage by default. Keep only in bounded memory for an active request; clear buffered bytes at completion, failure, cancellation, rejection or explicit deletion. Do not write raw bytes to a disk temp file, database, logs, cache, or an external service in local mode. |
| Extracted text and page evidence | Treat as private draft data, not a durable source. Retain at most 15 minutes from draft creation for owner-only review, if retained at all; never beyond its draft. Delete on explicit draft deletion, expiry, commit or discard. Do not send to Azure unless separately approved. |
| Draft and candidates | Ephemeral, trip-scoped and owner-only; expire 15 minutes after creation, not 15 minutes after each read. Explicit deletion removes the draft and its candidates, upload, extracted text and associated receipt. Expiry must make them unreadable and purge their data; a failed cleanup must surface safely and retry without reviving content. |
| Import receipt | Owner-only metadata for that import, with at most the same 15-minute lifetime as its draft; no PDF bytes, extracted text, candidate text, booking reference, filename or token. A receipt is not an independent durable archive. Explicit deletion and expiry remove it with the draft; do not leave a content-bearing copy after purge. |
| Committed import data and source provenance | Only explicitly owner-confirmed, supported fields may be committed. Keep only the contract's minimal safe provenance/IDs and source type, reference and checked time; never copy raw PDF text or secrets. Existing committed trip records are governed by their own access and deletion policy and are not silently erased by draft deletion. Any future durable generated document needs a separate owner-approved scope and deletion policy. |
| Provider credentials | Not import data. No token may be stored or echoed by PDF import; revoke/delete through the separate owner-only #84 credential boundary. Removing a draft or trip membership does not revoke an external provider credential by itself. |

Deletion is idempotent: an owner receives an explicit success on a first
deletion, and an already deleted or expired artifact is not returned as an
accessible draft or receipt. Do not return raw content in deletion responses.
If a request fails after upload, the upload and partial extraction are still
discarded. Rejected/oversized files must not create drafts or receipts. The
owner must be able to request deletion before expiry; expiry is not a substitute
for that action. Trip archive/restore must not silently resurrect import data:
the import draft and receipt are not archive payloads. If a trip is deleted,
its import artifacts are deleted too; committed trip records are subject to
their separate lifecycle. No backup, export or provider-side copy is an
exception to this boundary without a separately recorded owner decision.

## Azure and evidence gates

Before a real Azure request, the owner must approve the specific document
transfer and the service/allowance and confirm applicable processing and
retention settings (including provider-side logs, diagnostics, storage and
deletion/expiry). Verify those settings and capture sanitized evidence, not
document content. No Azure calls, paid resources or real PDF processing are
authorized by this document. A provider failure must surface as a fixed safe
category; never retry automatically with an external provider or silently
substitute local parsing after a failed Azure call.

OpenTelemetry is required for import operations, but emit only allowlisted
operation, outcome and coarse timing data. Do not emit filenames, uploaded
bytes, extracted text, page text, candidate values, booking references,
passenger/passport details, document URLs, provider tokens, trip/user IDs or
arbitrary exception messages to logs, traces, metrics or error responses.
Use fixed safe error categories; do not serialize requests, responses or
provider payloads for diagnostics. No raw content in Git, chat, CI artifacts
or issue comments; sanitized operational evidence is sufficient.

`PdfImportPrivacyTests` covers public policy constants, media type and header
rejection, mode allowlist, Azure owner/approval gating, and owner-only
read/delete decisions. `PdfImportTests` adds synthetic HTTP owner/editor/viewer
and known cross-trip denial, membership removal, explicit deletion, fixed-clock
expiry, retry after a failed hosted purge, raw storage non-persistence, redacted
failures, a fake Azure provider, loss of ownership during processing and
allowlisted OTel metrics. `TravelPdfImportTests` covers expiry through the
Azure Functions host without an HTTP request. Local results do not establish
live provider deletion/retention or owner-approved Azure configuration
evidence; those gates remain open.

The implemented routes are `POST /api/v1/trips/{tripId}/imports/pdf`,
`GET /api/v1/trips/{tripId}/imports/pdf/{draftId}` and
`DELETE /api/v1/trips/{tripId}/imports/pdf/{draftId}`. They are trip-owner only
and require origin/CSRF for mutations. `POST` takes an `application/pdf` body;
it defaults to local mode. Azure mode requires `?mode=azure&ownerApproved=true&dataClassification=synthetic`
or `dataClassification=owner-approved`, plus runtime `Travel:PdfImport:AzureEnabled=true`
and an explicit HTTPS origin. `Travel:PdfImport:AzureRetentionApproved=true`
is also required for every Azure request, including synthetic classifications;
it defaults to false. Because arbitrary uploads cannot be trusted as
synthetic based on client metadata, both classifications require runtime
`Travel:PdfImport:AllowOwnerApprovedRealDocuments=true`, disabled by default.
This is the server-side approval gate; the service/allowance and document
approval are separate owner gates.
The Azure SDK uses `DefaultAzureCredential`; no key is configured here.

Drafts live in an instance-local bounded in-memory store (maximum 1,000 entries)
with a periodic purge independent of cache activity; they are not persisted
across restarts or available across other instances. A failed sweep emits only
the fixed operation and failure outcome and retries on the next tick; it does
not revive expired drafts or stop the hosted sweep.
Only supported fields and bounded page evidence are kept; the raw upload and
full text are not stored. `DELETE` returns only a receipt with opaque IDs,
state and time. It does not delete committed trip records. The application does
not issue trip deletion or write import-specific generated documents. Durable
drafts, import receipts, or generated documents require the separate #81/#82
scope and another owner-approved retention design before being introduced.
