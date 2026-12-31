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
        ("M08-E01", "ExistingTripImportE2ETests", "Calendar_source_requires_owner_approval_and_replays_without_duplicate_records"),
        ("M08-P01", "PdfImportTests", "Upload_failures_are_redacted_and_azure_is_disabled_by_default"),
        ("M08-P01", "PdfImportPrivacyTests", "Local_processing_needs_no_external_approval_but_azure_requires_owner_and_approval")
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
        StringAssert.Contains(gates, "does not prove live provider access");
        StringAssert.Contains(gates, "does not duplicate");

        var local = Section(gates, "## What can pass locally", "## Live gates");
        foreach (var evidence in LocalEvidence)
        {
            StringAssert.Contains(local, "| " + evidence.CaseId + " |", evidence.CaseId);
            StringAssert.Contains(local, "`" + evidence.Type + "." + evidence.Method + "`", evidence.Method);
            var source = File.ReadAllText(Path.Combine(root, "tests", "Travel.Api.Tests", evidence.Type + ".cs"));
            StringAssert.Contains(source, "class " + evidence.Type);
            StringAssert.Contains(source, evidence.Method + "(");
        }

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
        StringAssert.Contains(Section(gates, "## Issue map", null), "does not authorize a live provider");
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
