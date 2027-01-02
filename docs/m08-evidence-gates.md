# M08 import evidence gates

This is the [#111](https://github.com/Jamula/Travel/issues/111) evidence index for
existing-trip import. It does not implement [#80](https://github.com/Jamula/Travel/issues/80)
through [#89](https://github.com/Jamula/Travel/issues/89) or
[#99](https://github.com/Jamula/Travel/issues/99), and it does not close those
issues. Synthetic fixtures only. No private trip data, booking references,
passenger details, passport details, tokens or recovery material belong here.

A local or fixture pass does not prove live provider access, sanitized TripIt
export compatibility, real PDF processing, or configured $0 eligibility.

## What can pass locally

These cases use checked-in synthetic fixtures and in-process tests. They are
sufficient for local completion of the named behavior. They are not live
evidence.

| Case | Required behavior | Existing tests |
| --- | --- | --- |
| M08-C01 | Valid and invalid iCalendar; timezone, all-day, cancellation and duplicate UID behavior | `TripItCalendarParserTests.Preserves_zoned_all_day_floating_and_unresolved_times`; `TripItCalendarParserTests.Preserves_recurrence_exceptions_cancellation_duplicate_uids_and_unknown_fields`; `TripItCalendarParserTests.Unfolds_text_and_rejects_malformed_documents_without_echoing_private_values`; `TripItCalendarFixtureTests.Cancellation_fixture_references_mixed_and_recurring_uids_without_start_or_end`; `TripImportTests.Calendar_preview_rejects_invalid_envelopes_and_non_utf8_without_echoing_content` |
| M08-C02 | PDF fixture ambiguity, page evidence and unsafe input | `PdfImportTests.Local_pdf_parses_flight_lodging_and_ambiguous_tables_with_page_evidence`; `PdfImportTests.Ambiguity_and_duplicate_fields_do_not_silently_choose_values`; `PdfImportTests.Local_pdf_rejects_corrupt_encrypted_and_oversized_files_visibly` |
| M08-I01 | Preview, confirm, commit, replay, conflict selection and rollback | `TripImportReviewTests.Preview_is_owner_only_and_commit_requires_exact_confirmation_and_conflict_selection`; `TripImportReviewTests.Rollback_is_atomic_and_preserves_membership_and_preexisting_imports`; `TripImportReviewTests.Data_failure_after_partial_inserts_rolls_back_the_entire_command`; `ExistingTripImportE2ETests.Persistence_failure_after_partial_writes_rolls_back_and_allows_retry` |
| M08-S01 | Denied editor, viewer and cross-trip access; redacted sentinels | `ExistingTripImportE2ETests.Calendar_preview_and_commit_never_cross_trip_boundaries`; `PdfImportTests.Owner_only_drafts_and_deletion_are_scoped_expiring_and_never_store_raw_pdf`; `PdfImportPrivacyTests.Only_the_trip_owner_can_read_or_delete_import_artifacts`; `PdfImportTests.Pdf_metrics_are_allowlisted_and_never_include_document_or_candidate_content` |
| M08-E01 | No-credential end-to-end import and replay | `ExistingTripImportE2ETests.Calendar_source_requires_owner_approval_and_replays_without_duplicate_records` |
| M08-P01 | Default calendar and PDF imports make no provider calls; enabling Azure without server-side approval still denies requests | `PdfImportTests.Calendar_and_pdf_defaults_and_unapproved_opt_in_make_no_provider_calls` |

The M08-P01 regression exercises both synthetic imports with transport spies.
It confirms visible denial before any provider traffic when Azure is configured
but server-side approval is absent, even if the request claims approval. It
does not check a configured resource's price or quotas. Configured Azure cost
remains the separate M08-P02 live gate; actual $0 eligibility is required
before settings may be approved for real import.

## Live gates

Every row below is **NOT RUN**. Do not mark one passed because a fixture, a
public document, or another live gate passed. @cyrusjamula owns each decision.
No TripIt, PDF, or Azure credential environment variables were present for this index, and none were requested. Other credential custody paths were not checked.

| Gate | Status | Exact owner action |
| --- | --- | --- |
| M08-L01 sanitized TripIt export | NOT RUN | @cyrusjamula provides a sanitized TripIt calendar export, or explicitly approves a protected sample path, with no booking reference, passenger detail, email or confirmation number. [#89](https://github.com/Jamula/Travel/issues/89) records the compatibility result. Fixture calendars do not satisfy this gate. |
| M08-L02 optional TripIt API | NOT RUN | @cyrusjamula approves [#99](https://github.com/Jamula/Travel/issues/99) only after [#83](https://github.com/Jamula/Travel/issues/83) and [#84](https://github.com/Jamula/Travel/issues/84): environment, revision, disposable synthetic account and trip, scopes, credential custody, retention and revocation. Do not paste secrets. If access is unavailable, record an explicit fallback. The [API runbook](m08-tripit-live-verification.md) stays NOT RUN until that approval. |
| M08-L03 real PDF processing | NOT RUN | @cyrusjamula explicitly approves real PDF processing, the processor allowance, provider retention and $0 eligibility before any real document is sent. Synthetic PDF fixtures do not satisfy this gate. Do not provision a paid Azure service. |
| M08-P02 configured cost | NOT RUN | @cyrusjamula records actual $0 eligibility, quotas and storage-cost controls for the selected resource before real import. Cosmos storage has no hard cap, and a budget alert is not a hard stop. Owner approval alone is not cost evidence. |

Approving one live gate does not approve the others. Calendar export, TripIt
API access and real PDF processing are separate decisions.

## Issue map

The case catalog in [test cases](test-cases.md) maps #80-#89, #95, #99, #111
and #197. #197 is a migration-version defect, not an import source,
confirmation, rollback or privacy acceptance case. Renumbering that migration
does not authorize a live provider or real trip data.
