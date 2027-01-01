using System.Text.RegularExpressions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Travel.Api.Tests;

[TestClass]
public sealed class M08EvidenceGateTests
{
    private static readonly (string CaseId, string Type, string Method)[] LocalEvidence =
    [
        ("M08-C01", "TripItCalendarParserTests", "Preserves_zoned_all_day_floating_and_unresolved_times"),
        ("M08-C01", "TripItCalendarParserTests", "Preserves_recurrence_exceptions_cancellation_duplicate_uids_and_unknown_fields"),
        ("M08-C01", "TripItCalendarParserTests", "Unfolds_text_and_rejects_malformed_documents_without_echoing_private_values"),
        ("M08-C01", "TripItCalendarFixtureTests", "Cancellation_fixture_references_mixed_and_recurring_uids_without_start_or_end"),
        ("M08-C01", "TripImportTests", "Calendar_preview_rejects_invalid_envelopes_and_non_utf8_without_echoing_content"),
        ("M08-C02", "PdfImportTests", "Local_pdf_parses_flight_lodging_and_ambiguous_tables_with_page_evidence"),
        ("M08-C02", "PdfImportTests", "Ambiguity_and_duplicate_fields_do_not_silently_choose_values"),
        ("M08-C02", "PdfImportTests", "Local_pdf_rejects_corrupt_encrypted_and_oversized_files_visibly"),
        ("M08-I01", "TripImportReviewTests", "Preview_is_owner_only_and_commit_requires_exact_confirmation_and_conflict_selection"),
        ("M08-I01", "TripImportReviewTests", "Rollback_is_atomic_and_preserves_membership_and_preexisting_imports"),
        ("M08-I01", "TripImportReviewTests", "Data_failure_after_partial_inserts_rolls_back_the_entire_command"),
        ("M08-I01", "ExistingTripImportE2ETests", "Persistence_failure_after_partial_writes_rolls_back_and_allows_retry"),
        ("M08-S01", "ExistingTripImportE2ETests", "Calendar_preview_and_commit_never_cross_trip_boundaries"),
        ("M08-S01", "PdfImportTests", "Owner_only_drafts_and_deletion_are_scoped_expiring_and_never_store_raw_pdf"),
        ("M08-S01", "PdfImportPrivacyTests", "Only_the_trip_owner_can_read_or_delete_import_artifacts"),
        ("M08-S01", "PdfImportTests", "Pdf_metrics_are_allowlisted_and_never_include_document_or_candidate_content"),
        ("M08-E01", "ExistingTripImportE2ETests", "Calendar_source_requires_owner_approval_and_replays_without_duplicate_records")
    ];

    [TestMethod]
    public void Local_cases_name_existing_tests_and_live_gates_stay_owner_blocked()
    {
        var root = RepositoryRoot();
        var catalog = File.ReadAllText(Path.Combine(root, "docs", "test-cases.md"));
        var gates = File.ReadAllText(Path.Combine(root, "docs", "m08-evidence-gates.md"));

        foreach (var id in new[] { "M08-C01", "M08-C02", "M08-I01", "M08-S01", "M08-E01", "M08-L01", "M08-L02", "M08-L03", "M08-P01", "M08-P02" })
            StringAssert.Contains(catalog, "| " + id + " |", id);
        foreach (var issue in new[] { 80, 81, 82, 83, 84, 85, 86, 87, 88, 89, 95, 99, 111, 197 })
            StringAssert.Contains(catalog, "issues/" + issue + ")", issue.ToString());
        StringAssert.Contains(catalog, "m08-evidence-gates.md");
        StringAssert.Contains(catalog, "M08-P01 remains incomplete");
        Assert.IsFalse(catalog.Contains("M08 P00 local cases pass", StringComparison.Ordinal));
        StringAssert.Contains(gates, "does not prove live provider access");
        StringAssert.Contains(gates, "does not duplicate");

        var local = Section(gates, "## What can pass locally", "## Not locally complete");
        var rows = local.Split('\n').Select(line => line.TrimEnd('\r')).Where(line => line.StartsWith("| M08-", StringComparison.Ordinal)).ToArray();
        Assert.IsFalse(rows.Any(line => line.StartsWith("| M08-P01 ", StringComparison.Ordinal)), "M08-P01 must not be listed as locally complete.");
        foreach (var evidence in LocalEvidence)
        {
            var row = rows.Single(line => line.StartsWith("| " + evidence.CaseId + " ", StringComparison.Ordinal));
            StringAssert.Contains(row, "`" + evidence.Type + "." + evidence.Method + "`", evidence.CaseId);
            var source = File.ReadAllText(Path.Combine(root, "tests", "Travel.Api.Tests", evidence.Type + ".cs"));
            StringAssert.Contains(source, "class " + evidence.Type);
            StringAssert.Contains(source, evidence.Method + "(");
        }

        var incomplete = Section(gates, "## Not locally complete", "## Live gates");
        StringAssert.Contains(incomplete, "M08-P01 is not locally complete");
        StringAssert.Contains(incomplete, "not satisfy that combined spy");

        var live = Section(gates, "## Live gates", "## Issue map");
        foreach (var gate in new[] { "M08-L01", "M08-L02", "M08-L03", "M08-P02" })
        {
            var row = live.Split('\n').Select(line => line.TrimEnd('\r'))
                .Single(line => line.StartsWith("| " + gate + " ", StringComparison.Ordinal));
            StringAssert.Contains(row, "| NOT RUN |", gate);
            StringAssert.Contains(row, "@cyrusjamula", gate);
            Assert.IsFalse(row.Contains("PASS", StringComparison.Ordinal), gate);
        }

        Assert.IsFalse(Regex.IsMatch(live, @"\|\s*PASS\s*\|"), "A live gate must not be marked passed.");
        StringAssert.Contains(live, "do not satisfy this gate");
        StringAssert.Contains(live, "No TripIt, PDF, or Azure credential environment variables were present");
        StringAssert.Contains(live, "Other credential custody paths were not checked");
        StringAssert.Contains(Section(gates, "## Issue map", null), "does not authorize a live provider");
    }

    [TestMethod]
    public void TripIt_api_documents_keep_provider_owner_and_fallback_gates_distinct()
    {
        var root = RepositoryRoot();
        var qualification = File.ReadAllText(Path.Combine(root, "docs", "m08-tripit-api-qualification.md"));
        var runbook = File.ReadAllText(Path.Combine(root, "docs", "m08-tripit-live-verification.md"));
        var checklist = Section(qualification, "### Owner evidence and decision checklist", "## OAuth 1.0 and permission boundaries");
        var recheck = Section(qualification, "## 2027-01-01 anonymous recheck (UTC)", "## Handoff and verification gates");
        var gates = Section(runbook, "## 1. Gates and owner decisions", "## 2. Protected setup and operator boundaries");
        var cases = Section(runbook, "## 3. Verification sequence", "## 4. Sanitized evidence and release rules");

        StringAssert.Contains(qualification, "https://help.tripit.com/en/support/solutions/articles/103000391296-tripit-public-api");
        StringAssert.Contains(qualification, "https://www.tripit.com/developer/termsOfUse");
        StringAssert.Contains(qualification, "https://github.com/Jamula/Travel/pull/209");
        StringAssert.Contains(qualification, "https://github.com/Jamula/Travel/pull/222");
        StringAssert.Contains(qualification, "https://github.com/Jamula/Travel/issues/83#issuecomment-7996591217");
        StringAssert.Contains(qualification, "https://github.com/Jamula/Travel/issues/99");
        StringAssert.Contains(qualification, "m08-tripit-calendar.md");
        StringAssert.Contains(qualification, "m08-pdf-extraction.md");
        StringAssert.Contains(Normalize(qualification), "this gate is not an owner decision");
        StringAssert.Contains(Normalize(qualification), "existing connections continue");
        StringAssert.Contains(Normalize(checklist), "not permission to register an application that tripit says it no longer offers");
        StringAssert.Contains(Normalize(checklist), "without enforceable permission, keep live access blocked");
        StringAssert.Contains(Normalize(checklist), "#99 still needs a separate owner decision");
        StringAssert.Contains(Normalize(recheck), "modified on fri, sep 25, 2026 at 6:08 pm");
        StringAssert.Contains(Normalize(recheck), "no registration, price, current api terms or read-only grant was available anonymously");
        StringAssert.Contains(Normalize(recheck), "no sign-in, registration, credential, provider contact, real trip data or call to `api.tripit.com` was performed");
        StringAssert.Contains(Normalize(gates), "this is not a live go path or an owner no-go");
        StringAssert.Contains(Normalize(gates), "**owner-blocked; not approved**");
        StringAssert.Contains(Normalize(gates), "keep live access blocked; continue synthetic work");
        StringAssert.Contains(Normalize(gates), "2026-12-23 at 13:55:12 utc");
        StringAssert.Contains(Normalize(gates), "14:37:45 utc");
        StringAssert.Contains(Normalize(gates), "no owner `not planned` or closure decision for #99 is recorded");
        StringAssert.Contains(Normalize(gates), "no #83 owner no-go is recorded either");
        StringAssert.Contains(Normalize(gates), "it did not supersede #99's live block");
        StringAssert.Contains(gates, "https://github.com/Jamula/Travel/issues/99#issuecomment-7995214337");
        StringAssert.Contains(gates, "https://github.com/Jamula/Travel/issues/99#issuecomment-7996591225");
        StringAssert.Contains(runbook, "https://github.com/Jamula/Travel/issues/99#issuecomment-7995214337");
        StringAssert.Contains(runbook, "https://github.com/Jamula/Travel/issues/99#issuecomment-7996591225");
        StringAssert.Contains(Normalize(runbook), "an additional explicit owner decision is required to record `not planned`");
        StringAssert.Contains(gates, "https://github.com/Jamula/Travel/pull/143");
        StringAssert.Contains(gates, "https://github.com/Jamula/Travel/pull/218");
        StringAssert.Matches(gates, new Regex(@"pull/143\).*?merged at `[a-f0-9]{64}`"));
        foreach (var id in new[] { "L01", "L02", "L03", "L04", "L05", "L06", "L07" })
            StringAssert.Contains(cases, "| " + id + " - ", id);
        StringAssert.Contains(runbook, "`NOT RUN` for L01-L07");
        Assert.IsFalse(runbook.Contains("| PASS |", StringComparison.Ordinal));
    }

    private static string Section(string document, string start, string? end)
    {
        var from = document.IndexOf(start, StringComparison.Ordinal);
        Assert.IsTrue(from >= 0, start);
        var after = from + start.Length;
        var to = end is null ? document.Length : document.IndexOf(end, after, StringComparison.Ordinal);
        Assert.IsTrue(to > after, end);
        return document[after..to];
    }

    private static string Normalize(string document) =>
        string.Join(" ", document.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)).ToLowerInvariant();

    private static string RepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            if (File.Exists(Path.Combine(directory.FullName, "Travel.sln")) &&
                File.Exists(Path.Combine(directory.FullName, "docs", "test-cases.md")))
                return directory.FullName;
            directory = directory.Parent;
        }

        Assert.Fail("Repository root was not found from the test output directory.");
        return "";
    }
}
