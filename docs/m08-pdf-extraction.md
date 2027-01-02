# M08 booking PDF extraction

[#80](https://github.com/Jamula/Travel/issues/80) implements owner-only PDF
candidate extraction. [#85](m08-import-privacy.md) defines access, retention
and deletion. [#87](https://github.com/Jamula/Travel/issues/87) owns the
provider-neutral import contract; this route is PDF-specific, not a commit
path. [#81](https://github.com/Jamula/Travel/issues/81) and
[#82](https://github.com/Jamula/Travel/issues/82) own preview/confirmation
and durable commit/rollback respectively.

## API and wire shape

`POST /api/v1/trips/{tripId}/imports/pdf` accepts a raw `application/pdf`
body (maximum 1 MiB) and returns `201` with an owner-only, uncommitted draft:

```json
{
  "id": "opaque-draft-id",
  "tripId": "trip-id",
  "sourceType": "pdf",
  "sourceReference": "pdf:opaque-draft-id",
  "checkedAt": "2027-04-02T09:30:00+00:00",
  "expiresAt": "2027-04-02T09:45:00+00:00",
  "state": "draft",
  "candidates": [{
    "key": "opaque-normalized-key",
    "type": "flight",
    "status": "unverified",
    "fields": [{
      "name": "origin",
      "value": "SIN",
      "confidence": 0.9,
      "evidence": { "page": 1, "text": "Origin: SIN" }
    }],
    "unknowns": ["destination", "flightNumber", "startsAtUtc"]
  }],
  "warnings": []
}
```

`GET` and `DELETE /api/v1/trips/{tripId}/imports/pdf/{draftId}` are also
owner-only; delete returns a receipt (`id`, `draftId`, `state: deleted`,
`expiresAt`). `expiresAt` on the deletion receipt is the purge time. Drafts
expire 15 minutes after creation, not after each read. The process-local
cache is not durable or shared between instances. The source reference is an
opaque draft ID, not a filename or a booking reference. No raw PDF or raw
text is persisted, and no trip record is changed. The upload buffer is a
fixed 1 MiB array allocated after the access and size checks and only after
one of two upload slots is free, so growth and concurrent small uploads
cannot leave an uncleared copy or reserve a buffer while waiting. That
buffer, the read chunk, and the parsed copy are cleared on rejection,
failure, and cancellation as well as success. At most eight uploads wait for
an active slot; additional requests return `503 pdf_capacity` without allocating
a buffer or keeping a queued pin.

Types are `flight`, `lodging` and `ground`. `category`, `origin`,
`destination`, `flightNumber`, `startsAtUtc`, `endsAtUtc`, `timeZone`,
`property`, `checkInDate` and `checkOutDate` are supported. `origin` and
`destination` are three-letter codes; flight numbers must match the bounded
pattern; dates must be ISO dates; timestamps require an explicit offset; IANA
time zones are checked. Unsupported fields are ignored, and unparseable
supported fields are represented as null with explicit unknowns and
redacted evidence. No booking confirmation, passenger, passport, filename
or booking-reference field is copied. Candidate status is always `unverified`.
The confidence is a local heuristic for recognized fields, not AI confidence
or confirmation. Page numbers are 1-based; evidence is limited to 180
characters of the recognized field's value. Ambiguous repeated fields are
null, not silently chosen; matching normalized candidates are deduplicated.

## Local and Azure paths

The default local path uses the pinned .NET PdfPig package for text/PDF layout
and row positions, including supported field/value tables. It is no-network,
requires no paid Azure service and is not OCR. Scanned/unsupported input
returns `422 pdf_no_supported_fields`; encrypted, malformed, oversized and
over-limit PDFs return explicit safe errors. No fallback to Azure occurs.
The synthetic fixture generator `PdfFixtures.Document` produces real
in-memory PDF objects and cross-reference tables for flight, lodging and
ambiguous fields; tests exercise parsing, page evidence and role boundaries.
A recognized label is never used as the previous field's value, so a following
flight number cannot be invented from the label itself. A category value on
the next line, such as `flight` or `lodging`, is still accepted.

Azure is optional and disabled by default. The adapter calls the
[Document Intelligence prebuilt layout API](https://learn.microsoft.com/en-us/azure/ai-services/document-intelligence/prebuilt/layout?view=doc-intel-4.0.0)
(`2024-11-30`) via managed/default Azure identity, not an API key. The
owner must explicitly request Azure mode and approve the specific transfer;
synthetic data is the only enabled classification by default. Arbitrary uploads
require the explicit runtime real-document gate even when labeled synthetic;
client classification alone is not trusted. Every Azure request additionally
requires `Travel:PdfImport:AzureRetentionApproved=true`, disabled by default.
The provider can retain submitted data, and this adapter does not delete
provider-side data. Set the flag only after separate owner approval of that
retention exception; it is not a substitute for owner approval of the transfer.
If the owner role is lost while the local extractor is reading, Azure is not
called. If it is lost during the provider call, including a provider failure,
timeout, or cancellation, the original error is preserved and any draft for
that trip's outstanding pins for the same caller are invalidated; existing trip drafts are not deleted by this per-upload check. If that ownership check times out or throws, including
after a successful provider response, that failure invalidates the caller's outstanding pins for the trip and is
counted on the access counter as `pdf_import.access` / `failed` even if a
later check would succeed. It is not added to the upload counter. Draft creation uses the generation
observed before that check, so a concurrent purge cannot be followed by a new
draft from the earlier check. The upload is pinned before its initial access
check or slot wait, without allocating a buffer; it is unpinned on every
exit path. A superseded pin cannot purge newer work or transfer to Azure. That
generation is released once the trip has no drafts and no in-flight admission. A failed ownership check before the
provider call also invalidates those pins and is counted. Each ownership check reads the caller's session and trip role in one query, so a revocation cannot authorize the upload between those facts. A successful Cosmos ownership check makes four uncached Strong point reads: session and membership, then both again; it fails closed if either fact changed or Strong consistency is unavailable. A data-store failure, including the initial ownership query, is recorded as
`unavailable`, not `invalid`. A generation change after that check returns retryable `409` with outcome `superseded`, not an authorization denial. A successful role change, removal, owner demotion, targeted redemption, or trip-scoped session revocation on this instance purges that trip's drafts. Logout revokes the session before bounded point reads, without enumerating memberships. It checks only local trips with drafts or pins, at most eight in the foreground; an unresolved owner-only cleanup stays queued for the local sweeper until the same strong point read succeeds. A failed or timed-out foreground read is counted as `pdf_import.sweep` / `failed` or `timeout` and does not clear a cutoff owner snapshot. Ordinary trip authorization does not require that separate strong command. A co-owner's pre-logout pin keeps its ordering if it admits a draft before retry, and a targeted session revocation invalidates that session's pins across trips. A form row with one category emits that category before its fields, so a value is not attached to the previous booking. An allowlisted mode is recorded before the initial ownership query. Drafts remain process-local, so another instance cannot return them. A cell
whose regions span more than one page is rejected as non-retryable
`pdf_unsupported_layout` (422) rather than attributed to the first page. A
page above 25, malformed provider JSON, and transport failures remain
`pdf_provider_unavailable`. Cells from every table share the
400-cell page budget. The Functions host starts and stops the draft sweeper. Cleanup
failures are logged as `pdf_import.sweep` with a fixed outcome, and that
operation remains after log redaction. They are retried without reviving
expired drafts. Each retry batch is limited to eight point reads and two
seconds; a timed-out user's next retry is backed off and other users can
continue. Expiration sweeping continues independently while cleanup is running.
Structured table cells keep their row, column, and page. Headers, including a
column the field allowlist does not recognize, are distinguished from data by
provider header metadata, the active columns, and a following data row. They
carry to later pages, are removed from the raw line stream, and apply before
the pair heuristic. A category cell with `rowSpan` opens one later row on its
original page. A span that would open more than one later row before those
values appear is rejected as `pdf_unsupported_layout` by comparing existing rows, not by walking every
integer in the span. A supported category value under a category column
confirms a header, including a replacement header, before an active-column
shortcut can reject it. A form row is not confirmed by a later form label such
as `Flight` or `Hotel`. Provider `columnHeader` and `stubHead` cells are
headers. Header lines are matched by span or region first; text is used only
when that line is unique and the cell has no placement. An unsupported cell is
removed from the raw stream even when the row has no supported value. Every
unplaced copy of an unsupported value is removed, including a copy that remains after a placed match, a repeated name, a raw label/value form, a colon, pipe, or tab copy under a different label, and a wrapped copy that overlaps the cell. A category header is removed only when placement ties it to that line. Rows that share an insertion point are ordered by span or region, using upward page coordinates. An unanchored row is rejected as `pdf_unsupported_layout` when existing lines are present but its position cannot be established. A claim never crosses a category boundary. A category that follows its supported fields, including a later page, span, or region while same-row columns stay valid, or a page-only carried boundary that cannot be placed, is rejected as `pdf_unsupported_layout`. A continuation that would cross another category is rejected as `pdf_unsupported_layout`. Identity is the source row, not the category text, so a later booking with the same text still intervenes. A category on the value page that precedes or overlaps the continued value intervenes, including a category cell on an earlier row of that page. An unplaceable source category does not skip that check. A span is rejected when more than one covered row has a cell on another page, even if that row also has a source-page cell. An appended row is rejected when more than one category precedes it and one is unpositioned; a single trailing unpositioned category stays valid. A header row may emit its category before the other fields. A non-header form row is rejected when a supported field precedes its category, instead of reordering the row. Wrapped fragments are removed only when they reconstruct the unsupported value; a leftover fragment of that value is rejected, and an unrelated word is left in place. A known label, including the multiword label `Booking reference`, is matched in full after collapsing whitespace. Its value is removed even when it passes a supported-field check, unless spans or regions prove a separate supported field. A page-only supported row that cannot be placed suppresses its confirmed headers before the raw-text fallback. Unsupported copies are matched with normalized whitespace and known alternate labels, but a separately placed supported field is kept. Headers are removed on their source page when a later page reconstructs the row. A single-word property remains a
value, not a new header, unless a later non-pair row places data under it. A row of
alternating labels and values keeps pair order. An unsupported category value
still ends the active booking. A recognized label, including `Hotel`, is not
consumed as another field's value. Placement is parsed once per line. Only a
cell on the current page can anchor a reconstructed line. A row with only a
page number is not reconstructed over existing lines. An absent `spans`
property remains optional; a present span that is not an array or is invalid
is rejected even when the cell has no usable page and is otherwise skipped. Repeated bookings
stay separate and an unrelated line is not dropped or reused. Azure processing is **not guaranteed $0**: see
[current Azure pricing](https://azure.microsoft.com/en-us/pricing/details/document-intelligence/).
No Azure resource is provisioned by this work, no paid usage is authorized,
and no live service call or real document processing is claimed. The adapter
has fake-provider tests only; it never falls back to local processing after
an Azure failure. No generative model/LLM normalization is wired; any future
normalization remains bounded to supported fields and must never invent facts.

Split table rows are checked across pages: a later raw or table booking
boundary, including a second occurrence of the same category, rejects an
ambiguous continuation. An unpositioned boundary at the end of positioned raw
lines is not silently crossed. A single same-row category is emitted before
its fields; multiple category pairs in a row retain their individual order.
Wrapped fragments of an unsupported passenger value are suppressed together,
and an unpositioned copy of a booking reference cannot become a flight number.
The exclusion set includes full bounded cell values and confirmed unsupported
headers; independently positioned supported fields on another page are
preserved, including split label/value lines. Embedded booking references in
property text are excluded; inline category cells and raw same-page boundaries
are checked even when the source category has no raw anchor. Sparse rows
cannot leak confirmed headers; unsupported pairs consume their own values,
including across blank cells, without consuming a following private label.
Merged unsupported headers also exclude cells without an exact column match.
Category-free rows validate their entire reconstructed interval, and region
placement remains available when raw lines have no spans. A table cell with
spans but no page must overlap exactly one page's lines or be rejected. An
ambiguous non-header row that could consume a private label is rejected;
unsupported source labels suppress only their own page. Successful owner
recovery invalidates that user's pending uploads across trips without deleting
existing drafts. Logout cleanup emits only fixed failed/timeout outcomes and a
coarse trip-count measurement; known owner activity is retained at the logout
cutoff when later point reads disagree. Inline private labels and numeric
passenger suffixes are excluded, and provider span/page disagreements are
rejected before mapping.
Duplicate column
indexes fail as invalid provider data. Logout also invalidates pinned uploads
when no draft has yet been inserted.
