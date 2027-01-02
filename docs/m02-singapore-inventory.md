# M02: Singapore source inventory and owner approval

Status: public checklist template only. No real source inventory, owner approval, transfer, import or recovery was performed or verified here. The owner must supply and approve the real inventory outside Git. This document is not permission to transfer or import data, and does not close [#55](https://github.com/Jamula/Travel/issues/55).

## 1. Privacy and approval boundaries

- Owner: `@cyrusjamula`. The trip owner supplies the sources and makes the approval decisions; an operator may prepare an inventory but cannot approve on the owner's behalf. Use the owner-approved protected location and an access-controlled record outside Git for the complete checklist and evidence. Do not create a GitHub attachment, issue comment, PR comment or chat message containing source data.
- Keep real trip records, booking or confirmation references, passenger and passport details, private documents and their bytes, source URLs that identify a trip or contain tokens, and private messages out of Git, logs, PRs and chat. Do not paste redacted originals, screenshots or attachments into GitHub; a visibly masked image can still contain recoverable information.
- GitHub may contain only this template and owner-approved, non-identifying evidence: issue/PR links, safe aggregate counts if explicitly approved for publication, generic conflict categories/decisions, and an approval statement that identifies the owner and checklist version without private data. Use `withheld` when a count or decision is not approved for publication; never treat a missing value as zero or a synthetic count as real.
- Inventory approval, data-transfer authorization and import authorization are separate owner decisions. The checklist does not authorize provider access, bookings, seat changes, payments or consequential actions. No real source is to be fetched or imported by an agent without a separately recorded owner authorization for that action, destination and scope.

## 2. Protected inventory checklist

Complete one copy outside Git for the owner-approved scope. Use non-identifying source IDs such as `S01` in that private copy only; they are not published unless separately owner-approved and non-identifying. For each source, record type, owner-approved inclusion, expected item counts by category, document treatment, access/expiry, provenance and freshness, and any conflict or exception. The public template below contains no real counts or sources.

| Source type | Private inventory fields | Expected counts and inclusion |
| --- | --- | --- |
| Flight / airline confirmations | Carrier and booking source; itinerary legs, status and revision; related tickets, baggage, seats or schedule changes | Count distinct flight reservations and transportation legs in their own categories; count a linked itinerary entry separately and record the overlap as a relationship, not a duplicate. Decide whether supporting documents are included. |
| Hotel / accommodation confirmations | Provider and property source; stay, status and revision; linked changes or cancellations | Count distinct stays and applicable changes; distinguish replacements from additional stays. Record document inclusion separately. |
| Ground transportation / transfers | Provider; origin/destination legs, transport mode, status and revision; connection to a flight, hotel or activity | Count distinct legs and related bookings in their own categories; record shared or optional legs explicitly and link related itinerary entries without double-counting within a category. |
| Activities / dining / other reservations | Provider; reservation/optional activity, status and revision; related bookings or cancellations | Count confirmed reservations separately from optional or unverified entries; do not convert suggestions to confirmations. |
| Itinerary / planning records | Authoritative revision, itinerary items and date/time zone or date-only semantics; overlaps and travel buffers | Count distinct itinerary items and mark confirmed, optional, unverified or conflicted. Do not invent dates or statuses. |
| Travel documents / readiness | Document type and purpose, metadata-only vs full file decision, visibility, revision and freshness; entry/visa/arrival requirements and official source if available | Count distinct documents and metadata records separately; do not infer entry eligibility when evidence is absent. Keep private documents out of Git even when metadata is approved. |
| Collaboration / supplemental sources | Owner-approved messages, notes or other material; what it supports and whether it is authoritative | Count included records and explicitly excluded records; do not import private messages as trip facts without owner selection and provenance. |

Use the following fields in the protected copy (field names are safe; their real values are not):

| Field | Required owner/operator entry |
| --- | --- |
| Inventory version / scope | Protected inventory version, owner, intended trip and environment; approved source set and explicit exclusions; define a stable source ID and revision for each item. |
| Source record | Source type, source ID, origin/holder, access method, revision or observed timestamp, item-level relationships, and whether it is authoritative, supplemental or superseded. |
| Counts | Expected distinct counts for trip, itinerary entries, reservations, transportation legs, source records and document metadata/full files; counts for explicitly excluded or unresolved items separately. Record the counting unit and exclusions so duplicates cannot inflate any category; record cross-category overlaps separately as relationships. |
| Documents | Per document: include full file, metadata only, or exclude; owner-approved purpose, trip-member access policy, approved storage, retention/deletion policy, and any explicit prohibition. |
| Conflicts / absences | List each conflict or missing source with a private reference; record status, candidate sources and owner decision. Mark absent sources explicitly; do not assume missing = zero. |
| Approval | Owner approval of source selection, expected counts, document inclusion, conflict policy, protected transfer and recovery procedure; record date, approval method and inventory version in the protected record. Transfer/import scope and destination require separate explicit decisions. |

For each included source, record provenance and freshness privately: source ID, type, revision or checked-at timestamp (with offset when applicable), what it supports, and whether later revisions supersede it. Keep a stable relationship reference to the itinerary or reservation, but do not copy that reference into public evidence. Report an absent, inaccessible or stale source as unresolved; the owner must explicitly exclude it or approve a safe alternative before it is counted as resolved.

## 3. Conflict policy and counting rules

1. Keep `confirmed`, `optional`, `unverified` and `conflicted` distinct. A suggestion or stale source never implies confirmation; a conflict is not silently resolved.
2. For a single fact, prefer a current authoritative provider confirmation over an older copy or a planning note; a current explicit cancellation/change supersedes its earlier confirmation only for the affected fact. Prefer an owner-approved, current itinerary revision over an unsourced planning note, not over a conflicting provider confirmation. If two authoritative sources disagree, remain `conflicted` until the owner resolves it or explicitly excludes the item.
3. Record competing source IDs, the affected record, the proposed winner and rationale in the protected inventory; include the owner decision and version if resolved. An owner override must be explicit and must not claim external booking confirmation that is not verified. Unresolved items are excluded from a confirmed import or block import if in-scope and material; the owner decides and records that scope. No automatic overwrite.
4. Deduplicate by stable source/record identity and relationships, not by private booking values in Git. Count a distinct reservation once across attachments or revisions. Count itinerary entries and transportation legs separately when the same event appears in both; deduplicate only within each category and record the overlap as a relationship. A flight leg can therefore appear in both category counts but only once in either. Count full documents separately from metadata-only records; a full document may have metadata but is not two documents. Count trip records separately. Reconcile all counts before approval and handoff.

## 4. Protected transfer and recovery procedure

1. **Before transfer:** The owner approves the exact source scope, destination environment, authorized operator, protected transfer channel and retention/deletion policy. Use an owner-approved encrypted channel or restricted protected storage, with authenticated access and least privilege; never use Git, public issues/PRs, chat, email attachments or ordinary shared links as the transfer mechanism. Obtain separate owner approval before moving any real material.
2. **Receive and verify:** The authorized operator privately verifies sender identity, inventory version, expected source set/counts and an owner-approved manifest or checksum; quarantine missing, extra or mismatched items. No raw source values or documents in command arguments, shell history, test outputs, CI artifacts, logs or telemetry. Use only disposable synthetic fixtures for implementation and verification; never upload real material to GitHub or a test environment not explicitly approved by the owner.
3. **Protect and baseline:** The operator verifies target access and trip membership, confirms the latest approved protected recovery baseline and destination, and records a safe, non-identifying backup/run reference privately. Recovery material (including tokens/keys) stays under operator/owner control, never in Git, chat or public evidence. If recovery cannot be demonstrated or a required baseline is unavailable, hold transfer/import and report the blocker without private data.
4. **Execute only after separate approval:** Verify the approved source version and conflict decisions; use a trip owner and an owner-authorized, protected import capability, not a synthetic fixture or release account. The current import endpoint accepts only `SG-TEST`; it is not a real import capability. Do not improvise an import through SQL, Git, general-purpose admin tools or unreviewed scripts. Stop on failed validation, access denial, mismatch or unresolved material conflict.
5. **Recover safely:** For an ambiguous or failed import, stop and preserve safe diagnostic references; do not retry blindly, overwrite or delete existing trip data. Confirm what committed by protected owner/operator review, then follow the approved rollback/restore procedure for the target environment, using a disposable restore rehearsal before relying on it. If rollback cannot be confirmed, keep the gate blocked and escalate to the owner with non-sensitive status only. Retention/deletion of the private transfer copy follows the owner-approved policy; do not delete the only recoverable copy.
6. **Verify and close the loop:** The owner confirms that the result matches the approved inventory and conflict decisions; member/document access remains least-privilege. Repeatability, atomic rollback and result verification are separate [#72](https://github.com/Jamula/Travel/issues/72) work, not claimed by this checklist. If real material has been exposed outside the protected boundary, stop, notify the owner through a protected channel, revoke access where appropriate and follow the owner-approved incident procedure; do not repost the material while reporting.

## 5. Owner sign-off and handoff

The owner records these decisions in the protected checklist and separately confirms the items below; an operator must not mark them on the owner's behalf. In GitHub, publish only a redacted approval reference and owner-approved aggregates, not the protected checklist or its location/links.

| Gate | Required owner decision / evidence |
| --- | --- |
| Inventory | Source selection, explicit exclusions and absence decisions, counting rules and expected counts are approved; each included source has provenance and freshness. |
| Documents | Per-document inclusion (full file, metadata only, or exclude), member access and retention are approved; no private document is published. |
| Conflicts | Conflict policy and each material conflict or exclusion are approved; unresolved in-scope material conflicts block handoff. |
| Transfer / recovery | The protected transfer channel, authorized operator, destination and data retention are approved; the protected baseline and recovery procedure are approved and availability is evidenced. No real transfer is authorized by this document. |
| #50 dependency | [#50](https://github.com/Jamula/Travel/issues/50) must have owner/operator evidence for dedicated synthetic release accounts and protected credentials in each intended release environment, plus restricted trip access and no global-owner privilege. Verify its current evidence separately; this is not approval to use a release account for real import, nor a substitute for M01 recovery evidence. Inventory preparation can proceed while #50 is open; do not claim release readiness or proceed with a real import on that basis. |
| #39 handoff | Once inventory and owner approvals are complete, hand off the approved private inventory version, scope, counting definitions and conflict policy to [#39](https://github.com/Jamula/Travel/issues/39). In GitHub record only a safe approval reference and redacted decisions/counts if approved; #39 owns itinerary/reservation/transportation/document reconciliation and hands approved reconciliation to #72. |

The public approval record may use this shape; all values must be non-identifying and owner-approved. `withheld` is not a count of zero and `pending` is not approval.

| Public field | Allowed value |
| --- | --- |
| Owner / protected inventory version | Owner handle and a non-identifying approval reference or version; no private location or link |
| Source types / document inclusion | Generic approved types and include/metadata-only/exclude decisions; no private filenames or document identifiers |
| Expected counts | Owner-approved safe aggregates only, otherwise `withheld`; distinguish real data from synthetic fixtures |
| Conflict policy / material conflicts | Generic policy and non-identifying outcome; `pending` or `withheld` where appropriate |
| Transfer / recovery / handoff | Separate `pending` or `approved` decisions, with safe evidence links if available; `#50` and `#39` remain separately tracked |

Related: [M02 design requirements](design.md#m02-first-trip-migration-and-reconciliation), [M02 test cases and manual gate](test-cases.md#m02-singapore-migration-and-reconciliation), [traveler access and protected documents](traveler-setup.md), [M01 Azure persistence and recovery boundaries](azure-persistence.md), and [M02 real-trip tracker #20](https://github.com/Jamula/Travel/issues/20).

## 6. Completion evidence and owner handoff

The [merged checklist PR #117](https://github.com/Jamula/Travel/pull/117) published this template; it did not establish real inventory, owner approval or protected recovery. The [reconciliation procedure PR #116](https://github.com/Jamula/Travel/pull/116) and [synthetic verification PR #120](https://github.com/Jamula/Travel/pull/120) are separate evidence, not substitutes for this gate. No real-source evidence was available in this worktree or in the GitHub issue/comments reviewed for this update.

Use this sequence to close the remaining #55 gate without publishing private data:

1. The owner provides the real source inventory in an owner-approved protected location outside Git. The owner or a designated operator may prepare it, but only the owner can approve it. If a source is missing, inaccessible or stale, record it as unresolved; an explicit owner exclusion is different from absence or zero.
2. The owner approves the source set and exclusions, expected counts and counting rules, each document's inclusion/access/retention decision, and material conflict decisions or exclusions. The owner also approves the protected transfer and recovery procedure before transfer; identify the protected inventory version and owner approval reference outside Git. A generic policy is not approval of each material conflict.
3. The owner supplies a separate, non-identifying public approval reference for #55, including which decisions are approved and which safe aggregates may be published. Keep the complete checklist, raw evidence, protected location and approval channel outside Git. `pending` is not approval, and `withheld` is not zero. Do not mark #55 satisfied on the strength of a merged documentation PR or synthetic result.
4. After #55 approval, give #39 the protected inventory version and decision reference through an owner-approved channel. Do not transfer real data simply because the checklist is approved: transfer scope/channel and subsequent import authorization are separate owner decisions. #72 must independently obtain approval for protected execution and its own blocker evidence; #50 is not a #55 sign-off.

Public status for this update (not an owner approval):

| Evidence | Status |
| --- | --- |
| Public checklist and procedure | Published in #117; this document is a template, not the real inventory. |
| Real sources, expected counts and document decisions | Not provided or verified here; use `withheld` for counts not approved for publication. |
| Owner inventory/conflict approval and protected recovery approval | Pending; no owner approval evidence was provided or verified here. |
| Transfer/import authorization and #39/#72 handoff | Not authorized here; #39 and #72 remain separate owner-gated work. |

If the owner revises sources, scope, expected counts, document decisions or a material conflict after approval, record a new protected version and obtain renewed approval before handoff. Keep a safe reference to the prior public decision, not its private contents. If a recovery baseline cannot be demonstrated, leave protected transfer/import blocked and report only non-sensitive status.
