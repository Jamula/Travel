using System.Reflection;
using System.Text.Json;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Travel.Api.Tests;

[TestClass]
public sealed class PdfCoverageBranchTests
{
    private static readonly Type Provider = typeof(AzurePdfLayoutProvider);
    private static readonly Type CellType = Provider.GetNestedType("AzureCell", BindingFlags.NonPublic)!;
    private static readonly Type LineType = Provider.GetNestedType("PlacedLine", BindingFlags.NonPublic)!;
    private static readonly Type TableType = Provider.GetNestedType("AzureTable", BindingFlags.NonPublic)!;
    private static readonly Type ExclusionsType = Provider.GetNestedType("PdfExclusions", BindingFlags.NonPublic)!;

    [TestMethod]
    public void Private_layout_helpers_cover_unmapped_span_and_box_arms()
    {
        var source = Cell(1, 0, 0, "Origin", spans: [(0, 6)]);
        var value = Cell(2, 0, 1, "SIN", spans: [(100, 103)]);
        var between = Cell(2, 0, 0, "Category: ground", spans: [(50, 66)]);
        Assert.IsTrue(Call<bool>("CrossesPair", source, value, between, 2));
        Assert.IsFalse(Call<bool>("CrossesPair", source, value, Cell(2, 1, 0, "Category: ground"), 2));
        Assert.IsFalse(Call<bool>("CrossesPair", source, value, Cell(2, 0, 0, "Category: ground", spans: [(120, 130)]), 2));
        Assert.IsTrue(Call<bool>("CrossesPair", source, value, Cell(1, 0, 2, "Category: ground", spans: [(8, 20)]), 1));
        Assert.IsFalse(Call<bool>("CrossesPair", source, value, Cell(1, 0, 2, "Category: ground", spans: [(0, 2)]), 1));
        Assert.IsTrue(Call<bool>("CrossesPair", Cell(1, 0, 0, "Origin"), Cell(3, 0, 1, "SIN"), between, 2));

        var sourceBox = Cell(1, 0, 0, "Origin", box: (0, 0, 1, 4));
        var valueBox = Cell(2, 0, 1, "SIN", box: (0, 0, 1, 1));
        Assert.IsTrue(Call<bool>("CrossesPair", sourceBox, valueBox, Cell(2, 0, 0, "Category: ground", box: (0, 0, 1, 3)), 2));
        Assert.IsFalse(Call<bool>("CrossesPair", sourceBox, valueBox, Cell(2, 0, 0, "Category: ground", box: (0, 0, 1, 0.5)), 2));
        Assert.IsTrue(Call<bool>("CrossesPair", sourceBox, valueBox, Cell(1, 0, 2, "Category: ground", box: (0, 0, 1, 2)), 1));
        Assert.IsFalse(Call<bool>("CrossesPair", sourceBox, valueBox, Cell(1, 0, 2, "Category: ground", box: (0, 0, 1, 5)), 1));
        Assert.IsFalse(Call<bool>("CrossesPair", source, value, between, 4));

        Assert.IsFalse(Call<bool>("SeparateCells", Cell(0, 0, 0, "Ada"), Cell(0, 0, 1, "Ada")));
        Assert.IsTrue(Call<bool>("SeparateCells", Cell(0, 0, 0, "Ada", spans: [(0, 3)]), Cell(0, 0, 1, "Ada", spans: [(4, 7)])));
        Assert.IsFalse(Call<bool>("SeparateCells", Cell(0, 0, 0, "Ada", spans: [(0, 4)]), Cell(0, 0, 1, "Ada", spans: [(2, 6)])));
        Assert.IsTrue(Call<bool>("SeparateCells", Cell(1, 0, 0, "Ada"), Cell(2, 0, 1, "Ada", spans: [(0, 3)])));
        Assert.IsFalse(Call<bool>("SeparateCells", Cell(1, 0, 0, "Ada"), Cell(2, 0, 1, "Ada")));
        Assert.IsTrue(Call<bool>("SeparateCells", Cell(1, 0, 0, "Ada", box: (0, 0, 1, 1)), Cell(1, 0, 1, "Ada", box: (2, 0, 3, 1))));
        Assert.IsFalse(Call<bool>("SeparateCells", Cell(1, 0, 0, "Ada", box: (0, 0, 2, 2)), Cell(1, 0, 1, "Ada", box: (1, 0, 3, 2))));

        var left = new AzurePdfLayoutProvider.PdfPlacement(1, [(0, 3)], null);
        var right = new AzurePdfLayoutProvider.PdfPlacement(1, [(4, 7)], null);
        Assert.IsTrue(Call<bool>("SeparatePlacements", left, right));
        Assert.IsFalse(Call<bool>("SeparatePlacements", left, new AzurePdfLayoutProvider.PdfPlacement(1, [(2, 5)], null)));
        Assert.IsFalse(Call<bool>("SeparatePlacements", new AzurePdfLayoutProvider.PdfPlacement(0, [], null), right));
        Assert.IsTrue(Call<bool>("SeparatePlacements", new AzurePdfLayoutProvider.PdfPlacement(1, [], (0, 0, 1, 1)), new AzurePdfLayoutProvider.PdfPlacement(1, [], (2, 0, 3, 1))));
        Assert.IsTrue(Call<bool>("SeparatePlacements", left, new AzurePdfLayoutProvider.PdfPlacement(2, [(0, 1)], null)));

        Assert.IsTrue(Call<bool>("CellSeparates", Cell(1, 0, 0, "Origin", spans: [(0, 6)]), value, Cell(1, 0, 2, "Category", spans: [(40, 50)])));
        Assert.IsFalse(Call<bool>("CellSeparates", Cell(1, 0, 0, "Origin", spans: [(0, 6)]), value, Cell(1, 0, 2, "Category", spans: [(110, 120)])));
        Assert.IsTrue(Call<bool>("CellSeparates", sourceBox, valueBox, Cell(1, 0, 2, "Category", box: (0, 0, 1, 2))));
        Assert.IsFalse(Call<bool>("CellSeparates", sourceBox, valueBox, Cell(1, 0, 2, "Category")));
        Assert.IsTrue(Call<bool>("Separates", sourceBox, valueBox, Line("Category: ground", box: (0, 0, 1, 2))));
        Assert.IsFalse(Call<bool>("Separates", source, value, Line("Category: ground")));
    }

    [TestMethod]
    public void Unsupported_pair_and_header_rows_take_each_rejection_arm()
    {
        Assert.IsFalse(Call<bool>("IsUnsupportedPairRow", Cells(Cell(1, 0, 0, "Seat"))));
        Assert.IsFalse(Call<bool>("IsUnsupportedPairRow", Cells(Cell(1, 0, 0, "Seat"), Cell(1, 0, 1, "12A"), Cell(1, 0, 2, "Note"))));
        Assert.IsFalse(Call<bool>("IsUnsupportedPairRow", Cells(Cell(1, 0, 0, "Seat"), Cell(1, 0, 2, "12A"))));
        Assert.IsFalse(Call<bool>("IsUnsupportedPairRow", Cells(Cell(1, 0, 0, "Seat"), Cell(1, 0, 1, ""))));
        Assert.IsFalse(Call<bool>("IsUnsupportedPairRow", Cells(Cell(1, 0, 0, "Seat"), Cell(1, 0, 1, new string('A', 513)))));
        Assert.IsFalse(Call<bool>("IsUnsupportedPairRow", Cells(Cell(1, 0, 0, "Origin"), Cell(1, 0, 1, "SIN"))));
        Assert.IsTrue(Call<bool>("IsUnsupportedPairRow", Cells(Cell(1, 0, 0, "Seat"), Cell(1, 0, 1, "12A"))));
        Assert.IsTrue(Call<bool>("IsUnsupportedPairRow", Cells(Cell(1, 0, 0, "Guest"), Cell(1, 0, 1, "Synthetic Guest"))));
        Assert.IsFalse(Call<bool>("IsUnsupportedFieldLabel", "Origin"));
        Assert.IsFalse(Call<bool>("IsUnsupportedFieldLabel", "flight"));
        Assert.IsFalse(Call<bool>("IsUnsupportedFieldLabel", "A"));
        Assert.IsTrue(Call<bool>("IsUnsupportedFieldLabel", "Seat"));
        Assert.IsTrue(Call<bool>("IsUnsupportedFieldLabel", "Guest"));
        Assert.IsTrue(Call<bool>("IsUnsupportedFieldLabel", "Passport"));

        var header = Cells(Cell(1, 0, 0, "Category"), Cell(1, 0, 1, "Origin"), Cell(1, 0, 2, "Destination"));
        var data = Cells(Cell(1, 1, 0, "flight"), Cell(1, 1, 1, "SIN"), Cell(1, 1, 2, "JFK"));
        var rows = Rows(header, data);
        Assert.IsTrue(Call<bool>("IsHeader", header, rows, 1, false, new Dictionary<int, string>()));
        Assert.IsFalse(Call<bool>("IsHeader", Cells(Cell(1, 0, 0, "Category: flight")), rows, 1, false, new Dictionary<int, string>()));
        Assert.IsFalse(Call<bool>("IsHeader", Cells(Cell(1, 0, 0, "Guest"), Cell(1, 0, 1, "Synthetic Guest")), rows, 1, false, new Dictionary<int, string>()));
        Assert.IsFalse(Call<bool>("IsHeader", Cells(Cell(1, 0, 0, "Note")), rows, 1, false, new Dictionary<int, string>()));
        var active = new Dictionary<int, string> { [0] = "Passenger", [1] = "Origin", [2] = "Destination" };
        var odd = Cells(Cell(1, 2, 0, ""), Cell(1, 2, 1, "Origin"), Cell(1, 2, 2, "SIN"));
        Assert.IsFalse(Call<bool>("IsHeader", odd, Rows(header, data, odd), 3, true, active));
        Assert.IsTrue(Call<bool>("HasColumnarFollower", header, Rows(header, Cells(Cell(1, 1, 0, "Seat"), Cell(1, 1, 1, "12A")), data), 1, 3));
        Assert.IsFalse(Call<bool>("HasColumnarFollower", header, Rows(header), 1, 1));
        Assert.IsFalse(Call<bool>("IsLabelValueSection", Cells(Cell(1, 0, 0, ""), Cell(1, 0, 1, "Origin"), Cell(1, 0, 2, "SIN")), active));
        Assert.IsTrue(Call<bool>("IsLabelValueSection", Cells(Cell(1, 0, 0, "Origin"), Cell(1, 0, 1, "SIN")), new Dictionary<int, string> { [0] = "Origin" }));
        Assert.IsFalse(Call<bool>("IsLabelValueSection", Cells(Cell(1, 0, 0, "Origin"), Cell(1, 0, 2, "SIN")), active));
        Assert.IsFalse(Call<bool>("IsLabelValueSection", Cells(Cell(1, 0, 0, "Note")), active));
    }

    [TestMethod]
    public void Label_prefixes_and_store_pins_cover_null_and_delimiter_arms()
    {
        Assert.AreEqual("Passport", AzurePdfLayoutProvider.KnownLabelPrefix("Passport: AB123"));
        Assert.AreEqual("Passport", AzurePdfLayoutProvider.KnownLabelPrefix("Passport|AB123"));
        Assert.AreEqual("Passport", AzurePdfLayoutProvider.KnownLabelPrefix("Passport\tAB123"));
        Assert.AreEqual("Booking number", AzurePdfLayoutProvider.KnownLabelPrefix("Booking number: XY1"));
        Assert.IsNull(AzurePdfLayoutProvider.KnownLabelPrefix("Guest House"));
        Assert.AreEqual("Passenger 1", AzurePdfLayoutProvider.KnownLabelPrefix("Passenger 1 Ada"));
        Assert.AreEqual("Passenger-1", AzurePdfLayoutProvider.KnownLabelPrefix("Passenger-1: Synthetic"));
        Assert.AreEqual("Guest name", AzurePdfLayoutProvider.KnownLabelPrefix("Guest name\tSynthetic"));
        Assert.IsNull(AzurePdfLayoutProvider.ValueAfter("Origin SIN", "Passport"));
        Assert.IsNull(AzurePdfLayoutProvider.ValueAfter("Passport", "Passport"));
        Assert.AreEqual("AB123", AzurePdfLayoutProvider.ValueAfter("Passport: AB123", "Passport"));

        var store = new PdfDraftStore(TimeProvider.System);
        Assert.IsFalse(store.IsCurrent("trip", null, 1));
        Assert.IsFalse(store.IsCurrent("trip", "user", null));
        Assert.IsTrue(store.PinToken("trip", null, 1).IsCancellationRequested);
        Assert.IsTrue(store.PinToken("missing", "user", 4).IsCancellationRequested);
        store.PurgeIfCurrent("trip", null, 1);
        store.PurgeIfCurrent("missing", "user", 9);
        var token = store.Pin("trip", "user");
        Assert.IsFalse(store.PinToken("trip", "user", token).IsCancellationRequested);
        store.PurgeIfCurrent("trip", "user", token);
        Assert.IsTrue(store.PinToken("trip", "user", token).IsCancellationRequested);
    }

    [TestMethod]
    public void Split_booking_and_table_edges_reject_or_keep_safe_layouts()
    {
        Expect("ValidateSplitBookings", null, Tables(), Layouts(), new AzurePdfLayoutProvider.PdfLayoutWork(CancellationToken.None));
        var safe = Table(
            Cell(1, 0, 0, "Category", spans: [(0, 8)]), Cell(1, 0, 1, "flight", spans: [(9, 15)]),
            Cell(1, 1, 0, "Origin", spans: [(20, 26)]), Cell(1, 1, 1, "SIN", spans: [(27, 30)]));
        Expect("ValidateSplitBookings", null, Tables(safe), Layouts((1, new[] { Line("Category: flight", [(0, 16)]), Line("Origin: SIN", [(20, 30)]) })), new AzurePdfLayoutProvider.PdfLayoutWork(CancellationToken.None));

        var crossed = Table(
            Cell(1, 0, 0, "Category", spans: [(0, 8)]), Cell(1, 0, 1, "flight", spans: [(9, 15)]),
            Cell(1, 1, 0, "Origin", spans: [(20, 26)]), Cell(2, 1, 1, "SIN", spans: [(100, 103)]),
            Cell(2, 2, 0, "Category", spans: [(50, 58)]), Cell(2, 2, 1, "ground", spans: [(59, 65)]));
        Expect("ValidateSplitBookings", "pdf_unsupported_layout", Tables(crossed), Layouts(
            (1, new[] { Line("Category: flight", [(0, 16)]), Line("Origin", [(20, 26)]) }),
            (2, new[] { Line("Category: ground", [(50, 66)]), Line("SIN", [(100, 103)]) })), new AzurePdfLayoutProvider.PdfLayoutWork(CancellationToken.None));

        var boxed = Table(
            Cell(1, 0, 0, "Category", box: (0, 0, 1, 5)), Cell(1, 0, 1, "flight", box: (1, 0, 2, 5)),
            Cell(1, 1, 0, "Origin", box: (0, 0, 1, 4)), Cell(2, 1, 1, "SIN", box: (0, 0, 1, 1)),
            Cell(2, 0, 0, "Category", box: (0, 0, 1, 3)), Cell(2, 0, 1, "ground", box: (1, 0, 2, 3)));
        Expect("ValidateSplitBookings", "pdf_unsupported_layout", Tables(boxed), Layouts(
            (1, new[] { Line("Category: flight", box: (0, 0, 2, 5)), Line("Origin", box: (0, 0, 1, 4)) }),
            (2, new[] { Line("Category: ground", box: (0, 0, 2, 3)), Line("SIN", box: (0, 0, 1, 1)) })), new AzurePdfLayoutProvider.PdfLayoutWork(CancellationToken.None));

        var continued = Table(
            Cell(1, 0, 0, "Category"), Cell(1, 0, 1, "Origin"),
            Cell(1, 1, 0, "flight"), Cell(2, 1, 1, "SIN", spans: [(80, 83)]),
            Cell(1, 2, 0, "Category"));
        Expect("ValidateSplitBookings", "pdf_unsupported_layout", Tables(continued), Layouts(
            (1, new[] { Line("Category"), Line("Origin"), Line("flight") }),
            (2, new[] { Line("SIN", [(80, 83)]) })), new AzurePdfLayoutProvider.PdfLayoutWork(CancellationToken.None));
        var laterPair = Table(
            Cell(1, 0, 0, "Category", spans: [(0, 8)]), Cell(1, 0, 1, "flight", spans: [(9, 15)]),
            Cell(1, 0, 2, "Origin", spans: [(20, 26)]), Cell(3, 0, 3, "SIN", spans: [(100, 103)]),
            Cell(1, 1, 0, "Category", spans: [(40, 48)]), Cell(1, 1, 1, "flight", spans: [(49, 55)]));
        Expect("ValidateSplitBookings", "pdf_unsupported_layout", Tables(laterPair, Table(Cell(2, 0, 0, "Category: ground", spans: [(50, 66)]))), Layouts(
            (1, new[] { Line("Category: flight", [(0, 16)]), Line("Origin", [(20, 26)]) }),
            (2, new[] { Line("Category: ground", [(50, 66)]) }),
            (3, new[] { Line("SIN", [(100, 103)]) })), new AzurePdfLayoutProvider.PdfLayoutWork(CancellationToken.None));

        Expect("ReadTables", "pdf_provider_unavailable", JsonDocument.Parse("""{"tables":"bad"}""").RootElement);
        Expect("ReadTables", "pdf_provider_unavailable", JsonDocument.Parse("""{"tables":[{"rowCount":1}]}""").RootElement);
        Expect("ReadTables", "pdf_provider_unavailable", JsonDocument.Parse("""{"tables":[{"cells":[{"content":"Origin"}]}]}""").RootElement);
        Expect("ReadTables", "pdf_provider_unavailable", JsonDocument.Parse("""{"tables":[{"cells":[{"rowIndex":0,"columnIndex":0,"content":"Origin","rowSpan":0}]}]}""").RootElement);
        Expect("ReadTables", null, JsonDocument.Parse("""{"pages":[{"pageNumber":1}],"tables":[{"cells":[{"rowIndex":0,"columnIndex":0,"content":"Origin"}]}]}""").RootElement);
        var exclusions = Activator.CreateInstance(ExclusionsType, new AzurePdfLayoutProvider.PdfLayoutWork(CancellationToken.None))!;
        ExclusionsType.GetMethod("Add")!.Invoke(exclusions, [Cell(1, 0, 0, "AB123", spans: [(0, 5)]), true]);
        var field = Activator.CreateInstance(typeof(ValueTuple<string, string, string, object>).Assembly.GetType("System.ValueTuple`4")!
            .MakeGenericType(typeof(string), typeof(string), typeof(string), CellType)!, "property", "Property", "AB123", Cell(1, 1, 1, "AB123", spans: [(0, 5)]))!;
        Assert.IsTrue(Call<bool>("ExcludedField", field, exclusions));
        var dated = Activator.CreateInstance(field.GetType(), "checkInDate", "Check-in", "2027-01-05", Cell(1, 2, 1, "2027-01-05"))!;
        Assert.IsFalse(Call<bool>("ExcludedField", dated, exclusions));
        var guest = Activator.CreateInstance(field.GetType(), "property", "Property", "Guest", Cell(1, 3, 1, "Guest"))!;
        Assert.IsTrue(Call<bool>("ExcludedField", guest, exclusions));
        var embedded = Activator.CreateInstance(field.GetType(), "property", "Property", "Passport: AB999", Cell(1, 4, 1, "Passport: AB999"))!;
        Assert.IsTrue(Call<bool>("ExcludedField", embedded, exclusions));
        var category = Activator.CreateInstance(field.GetType(), "category", "Category", "flight", Cell(1, 5, 1, "flight"))!;
        Assert.IsFalse(Call<bool>("ExcludedField", category, exclusions));
        var work = new AzurePdfLayoutProvider.PdfLayoutWork(CancellationToken.None);
        var origin = Activator.CreateInstance(field.GetType(), "origin", "Origin", "SIN", Cell(1, 6, 1, "SIN"))!;
        var claimed = new[] { false, false, false };
        Assert.IsTrue(Call<bool>("ClaimEarlier", origin, Lines(Line("Origin"), Line("SIN"), Line("note")), claimed, -1, work));
        Assert.IsTrue(claimed[0] && claimed[1]);
        var raw = new[] { false };
        Assert.IsTrue(Call<bool>("ClaimEarlier", origin, Lines(Line("Origin: SIN")), raw, 1, work));
        Assert.IsFalse(Call<bool>("ClaimEarlier", origin, Lines(Line("Destination: JFK")), new[] { false }, 1, work));
        var multi = Table(
            Cell(1, 0, 0, "Category", spans: [(0, 8)]), Cell(1, 0, 1, "flight", spans: [(9, 15)]),
            Cell(1, 0, 2, "Origin", spans: [(20, 26)]), Cell(1, 0, 3, "SIN", spans: [(27, 30)]),
            Cell(1, 0, 4, "Category", spans: [(40, 48)]), Cell(1, 0, 5, "ground", spans: [(49, 55)]));
        Expect("ValidateSplitBookings", "pdf_unsupported_layout", Tables(multi, Table(Cell(1, 1, 0, "Category: lodging", spans: [(12, 28)]))), Layouts((1, new[]
        {
            Line("Category: flight", [(0, 16)]), Line("Category: lodging", [(12, 28)]), Line("Origin: SIN", [(20, 30)]), Line("Category: ground", [(40, 56)])
        })), work);
        var samePage = Table(
            Cell(1, 0, 0, "Category"), Cell(1, 0, 1, "flight"),
            Cell(1, 0, 2, "Origin"), Cell(1, 0, 3, "SIN"));
        Expect("ValidateSplitBookings", "pdf_unsupported_layout", Tables(samePage), Layouts((1, new[]
        {
            Line("Category: flight"), Line("Category: ground"), Line("Origin: SIN")
        })), work);
    }

    [TestMethod]
    public void Placement_order_and_header_kinds_cover_remaining_comparison_arms()
    {
        var early = Cell(1, 0, 0, "Origin", spans: [(0, 6)]);
        var late = Cell(1, 2, 1, "SIN", spans: [(20, 23)]);
        Assert.IsTrue(Call<bool>("Before", early, late));
        Assert.IsFalse(Call<bool>("Before", late, early));
        Assert.IsFalse(Call<bool>("Before", early, Cell(1, 0, 1, "SIN", spans: [(8, 11)])));
        Assert.IsTrue(Call<bool>("Before", Cell(1, 0, 0, "Origin"), Cell(2, 0, 1, "SIN")));
        Assert.IsTrue(Call<bool>("Before", Cell(1, 1, 0, "Origin", box: (0, 0, 1, 4)), Cell(1, 2, 1, "SIN", box: (0, 0, 1, 1))));
        Assert.IsFalse(Call<bool>("Before", Cell(1, 2, 0, "Origin", box: (0, 0, 1, 1)), Cell(1, 1, 1, "SIN", box: (0, 0, 1, 4))));
        Assert.IsTrue(Call<bool>("PlacedBefore", early, late));
        Assert.IsFalse(Call<bool>("PlacedBefore", late, early));
        Assert.IsTrue(Call<bool>("PlacedBefore", Cell(1, 0, 0, "Origin", box: (0, 0, 1, 4)), Cell(1, 1, 1, "SIN", box: (0, 0, 1, 1))));
        Assert.IsFalse(Call<bool>("PlacedBefore", early, Cell(1, 1, 1, "SIN")));
        var line = Line("Category: ground", [(10, 20)]);
        Assert.IsTrue(Call<bool>("PlacedBefore", early, line));
        Assert.IsFalse(Call<bool>("PlacedBefore", line, early));
        Assert.IsTrue(Call<bool>("PlacedBefore", Line("Category", box: (0, 0, 1, 4)), Cell(1, 1, 1, "SIN", box: (0, 0, 1, 1))));

        var header = Cells(Kind(1, 0, 0, "Origin", "columnHeader"), Kind(1, 0, 1, "Destination", "columnHeader"));
        var mixed = Cells(Kind(1, 0, 0, "Origin", "columnHeader"), Kind(1, 0, 1, "SIN", "content"));
        Assert.IsTrue(Call<bool>("IsHeader", header, Rows(header), 1, false, new Dictionary<int, string>()));
        Assert.IsFalse(Call<bool>("IsHeader", mixed, Rows(mixed), 1, false, new Dictionary<int, string>()));
        var titles = Cells(Cell(1, 0, 0, "Origin"), Cell(1, 0, 1, "Destination"));
        var follower = Cells(Cell(1, 1, 0, "Seat"), Cell(1, 1, 1, "12A"));
        Assert.IsTrue(Call<bool>("HasColumnarFollower", titles, Rows(titles, follower), 1, 2));
        Assert.IsFalse(Call<bool>("HasColumnarFollower", titles, Rows(titles, Cells(Cell(1, 1, 0, "Guest"), Cell(1, 1, 1, "Synthetic Guest"))), 1, 2));

        var pages = new Dictionary<int, object>
        {
            [1] = Lines(Line("Origin", [(0, 6)])),
            [2] = Lines(Line("Category: ground", [(40, 56)]), Line("SIN", [(80, 83)]))
        };
        Expect("RejectCrossPagePairBoundaries", "pdf_unsupported_layout",
            Cells(Cell(1, 0, 0, "Origin", spans: [(0, 6)]), Cell(2, 0, 1, "SIN", spans: [(80, 83)])),
            LayoutDictionary(pages),
            BoundaryDictionary(2, Cell(2, 0, 0, "Category: ground", spans: [(40, 56)])),
            new AzurePdfLayoutProvider.PdfLayoutWork(CancellationToken.None));
    }

    [TestMethod]
    public void Candidate_page_boundaries_finish_open_categories_without_leaking_aliases()
    {
        var continued = PdfCandidates.Extract([
            new(1, ["Category: flight", "Origin: SIN", "Destination: JFK", "Category"]),
            new(2, ["Category: lodging", "Property: Page Two Hotel"])
        ]);
        Assert.HasCount(2, continued);
        Assert.AreEqual("Page Two Hotel", continued[1].Fields.Single(field => field.Name == "property").Value);

        var closed = PdfCandidates.Extract([new(1, ["Category: flight", "Origin: SIN", "Category:"])]);
        Assert.AreEqual("flight", closed[0].Type);
        var blank = PdfCandidates.Extract([new(1, ["Category: lodging", "Property: Synthetic Hotel", "Category:", ""])]);
        Assert.AreEqual("lodging", blank[0].Type);
        var embedded = PdfCandidates.Extract([new(1, ["Category: lodging", "Passport: AB123", "continued", "Property: Synthetic Hotel", "Check-in: 2027-01-05"])]);
        Assert.IsFalse(JsonSerializer.Serialize(embedded).Contains("AB123", StringComparison.Ordinal));
        Assert.AreEqual("2027-01-05", embedded[0].Fields.Single(field => field.Name == "checkInDate").Value);
    }

    [TestMethod]
    public void Columnar_followers_and_header_kinds_distinguish_repeated_and_foreign_rows()
    {
        var headers = Cells(Cell(1, 0, 0, "Origin"), Cell(1, 0, 1, "Destination"));
        var headersDict = new Dictionary<int, string> { [0] = "Origin", [1] = "Destination" };
        var kinds = Cells(Kind(1, 0, 0, "Origin", "columnHeader"), Kind(1, 0, 1, "Destination", null));
        Assert.IsTrue(Call<bool>("IsHeader", kinds, Rows(kinds), 1, false, new Dictionary<int, string>()));
        Assert.IsFalse(Call<bool>("IsHeader", headers, Rows(headers), 1, false, headersDict));
        var repeated = Cells(Cell(1, 1, 0, "Origin"), Cell(1, 1, 1, "Destination"));
        Assert.IsFalse(Call<bool>("IsHeader", headers, Rows(headers, repeated), 1, true, headersDict));
        var foreign = Cells(Cell(1, 1, 0, "SIN"), Cell(1, 1, 2, "Other"));
        Assert.IsTrue(Call<bool>("HasColumnarFollower", headers, Rows(headers, foreign), 1, 2));
        var foreignRow = Cells(Cell(1, 1, 0, "SIN"), Cell(1, 1, 2, "Other"));
        Assert.IsTrue(Call<bool>("IsHeader", headers, Rows(headers, foreignRow), 1, false, headersDict));
        var unknown = Cells(Cell(1, 1, 2, "SIN"), Cell(1, 1, 3, "JFK"));
        Assert.IsFalse(Call<bool>("HasColumnarFollower", headers, Rows(headers, unknown), 1, 2));
        Assert.IsFalse(Call<bool>("IsHeader", headers, Rows(headers, unknown), 1, false, headersDict));
        var knownColumn = Cells(Cell(1, 1, 0, "Origin"), Cell(1, 1, 2, "JFK"));
        Assert.IsFalse(Call<bool>("HasColumnarFollower", headers, Rows(headers, knownColumn), 1, 2));
        var form = Cells(Cell(1, 1, 0, "Seat"), Cell(1, 1, 1, "12A"));
        Assert.IsTrue(Call<bool>("HasColumnarFollower", headers, Rows(headers, form), 1, 2));
        var known = Cells(Cell(1, 1, 0, "Guest"), Cell(1, 1, 1, "Synthetic"));
        Assert.IsFalse(Call<bool>("HasColumnarFollower", headers, Rows(headers, known), 1, 2));
        Assert.IsFalse(Call<bool>("IsHeader", headers, Rows(headers, known), 1, false, headersDict));
    }

    [TestMethod]
    public void Private_placements_reject_overlapping_and_unplaced_fields_without_masking_other_pages()
    {
        var exclusions = Activator.CreateInstance(ExclusionsType, new AzurePdfLayoutProvider.PdfLayoutWork(CancellationToken.None))!;
        var add = ExclusionsType.GetMethod("Add")!;
        var known = Cell(0, 0, 0, "Alice Smith", spans: [(0, 11)]);
        add.Invoke(exclusions, [known, true]);
        var overlaps = ExclusionsType.GetMethod("Overlaps")!;
        var fragment = ExclusionsType.GetMethod("PrivateFragment")!;
        Assert.IsTrue((bool)overlaps.Invoke(exclusions, [Cell(0, 1, 0, "Smith", spans: [(6, 11)])])!);
        Assert.IsFalse((bool)overlaps.Invoke(exclusions, [Cell(1, 1, 0, "Smith", spans: [(6, 11)])])!);
        Assert.IsTrue((bool)fragment.Invoke(exclusions, ["property", "Smith", Cell(0, 1, 0, "Smith", spans: [(6, 11)])])!);
        Assert.IsFalse((bool)fragment.Invoke(exclusions, ["property", "   ", Cell(0, 1, 0, "")])!);
        var matches = ExclusionsType.GetMethod("Matches")!;
        Assert.IsTrue((bool)matches.Invoke(exclusions, ["Alice", Cell(0, 1, 0, "Alice", spans: [(0, 5)]), false])!);
        Assert.IsTrue((bool)matches.Invoke(exclusions, ["Alice Smith House", Cell(0, 1, 0, "Alice Smith House", spans: [(6, 11)]), false])!);
        Assert.IsFalse((bool)matches.Invoke(exclusions, ["", Cell(1, 1, 0, "", spans: [(6, 11)]), false])!);
        var fieldType = typeof(ValueTuple<string, string, string, object>).Assembly.GetType("System.ValueTuple`4")!
            .MakeGenericType(typeof(string), typeof(string), typeof(string), CellType);
        object Field(string label, string value, object cell) => Activator.CreateInstance(fieldType, label, label, value, cell)!;
        Assert.IsTrue(Call<bool>("ExcludedField", Field("property", "Guest", Cell(1, 1, 0, "Guest")), exclusions));
        Assert.IsFalse(Call<bool>("ExcludedField", Field("property", "Guest", Cell(1, 1, 0, "Guest", spans: [(90, 94)])), exclusions));
        Assert.IsTrue(Call<bool>("ExcludedField", Field("property", "Passport: Alice Smith", Cell(0, 1, 0, "Passport: Alice Smith", spans: [(0, 11)])), exclusions));
        var box = (0d, 0d, 2d, 2d);
        var boxes = new (double, double, double, double)[] { (2, 0, 3, 2), (-2, 0, 0, 2), (0, 2, 2, 3), (0, -2, 2, 0) };
        foreach (var other in boxes)
        {
            Assert.IsTrue(Call<bool>("SeparatePlacements", new AzurePdfLayoutProvider.PdfPlacement(1, [], box), new AzurePdfLayoutProvider.PdfPlacement(1, [], other)));
            Assert.IsFalse(Call<bool>("OverlapsCells", Cell(1, 0, 0, "left", box: box), Cell(1, 0, 1, "right", box: other)));
        }
        Assert.IsFalse(Call<bool>("PlacedBefore", Line("left", box: box), Cell(1, 0, 0, "right")));
        Assert.IsFalse(Call<bool>("PlacedBefore", Line("left"), Cell(1, 0, 0, "right", box: box)));
    }

    [TestMethod]
    public void Table_inputs_reject_invalid_regions_boxes_and_unrepresentable_boundaries()
    {
        Expect("ReadTables", "pdf_too_complex", JsonDocument.Parse("""{"tables":[""" + string.Join(",", Enumerable.Repeat("""{"cells":[]}""", 101)) + "]}").RootElement);
        Expect("ReadTables", "pdf_provider_unavailable", JsonDocument.Parse("""{"tables":[{"boundingRegions":"bad","cells":[]}]}""").RootElement);
        Expect("ReadTables", null, JsonDocument.Parse("""{"tables":[{"cells":[{"rowIndex":0,"columnIndex":0,"content":"Origin","polygon":[0,0,1]}]}]}""").RootElement);
        Expect("ReadTables", "pdf_unsupported_layout", JsonDocument.Parse("""{"tables":[{"cells":[{"rowIndex":0,"columnIndex":0,"content":"Origin","boundingRegions":[{"pageNumber":1},{"pageNumber":2}]}]}]}""").RootElement);
        Expect("ReadTables", null, JsonDocument.Parse("""{"tables":[{"boundingRegions":[{"pageNumber":1}],"cells":[{"rowIndex":0,"columnIndex":0,"content":"Origin","columnSpan":2}]}]}""").RootElement);
        Expect("ReadTables", null, JsonDocument.Parse("""{"tables":[{"boundingRegions":[{"pageNumber":1},{"pageNumber":2}],"cells":[{"rowIndex":0,"columnIndex":0,"content":"Origin"}]}]}""").RootElement);
        Expect("ReadTables", null, JsonDocument.Parse("""{"tables":[{"cells":[{"rowIndex":0,"columnIndex":0,"content":"Origin","spans":[{"offset":0,"length":6}]}]}]}""").RootElement);
        Expect("ReadTables", "pdf_too_complex", JsonDocument.Parse("""{"pages":[{"pageNumber":1}],"tables":[{"boundingRegions":[{"pageNumber":1}],"cells":[""" +
            string.Join(",", Enumerable.Range(0, 401).Select(index => $$"""{"rowIndex":{{index}},"columnIndex":0,"content":"Origin"}""")) + "]}]}").RootElement);
    }

    [TestMethod]
    public void Split_table_boundaries_reject_overlaps_and_positioned_predecessors()
    {
        var work = new AzurePdfLayoutProvider.PdfLayoutWork(CancellationToken.None);
        var carried = Table(
            Cell(1, 0, 0, "Origin", rowSpan: 2), Cell(1, 0, 1, "SIN"),
            Cell(1, 3, 0, "Destination"), Cell(1, 3, 1, "JFK"));
        Expect("ValidateSplitBookings", null, Tables(carried), Layouts(), work);
        var overlap = Table(Cell(1, 0, 0, "Origin", spans: [(0, 6)]), Cell(1, 0, 1, "SIN", spans: [(0, 3)]));
        var category = Table(Cell(1, 0, 0, "Category: flight", spans: [(0, 16)]));
        Expect("ValidateSplitBookings", "pdf_unsupported_layout", Tables(overlap, category), Layouts(), work);
        var split = Table(
            Cell(1, 0, 0, "Category", spans: [(0, 8)]), Cell(1, 0, 1, "flight", spans: [(9, 15)]),
            Cell(1, 0, 2, "Origin", spans: [(20, 26)]), Cell(2, 0, 3, "SIN", spans: [(120, 123)]));
        var predecessor = Table(
            Cell(2, 0, 0, "Category", spans: [(40, 48)]), Cell(2, 0, 1, "ground", spans: [(90, 96)]));
        Expect("ValidateSplitBookings", "pdf_unsupported_layout", Tables(split, predecessor), Layouts(
            (1, [Line("Category: flight", [(0, 16)]), Line("Origin", [(20, 26)])]),
            (2, [Line("Label", [(40, 48)]), Line("SIN", [(120, 123)])])), work);
        var positioned = Table(
            Cell(2, 0, 0, "Category", spans: [(40, 48)]), Cell(2, 0, 1, "ground", spans: [(60, 66)]));
        Expect("ValidateSplitBookings", "pdf_unsupported_layout", Tables(split, positioned), Layouts(
            (1, [Line("Category: flight", [(0, 16)]), Line("Origin", [(20, 26)])]),
            (2, [Line("Label", [(40, 48)]), Line("ground", [(60, 66)]), Line("SIN", [(120, 123)])])), work);
        var unplaced = Table(Cell(2, 0, 0, "Category: ground"));
        Expect("ValidateSplitBookings", "pdf_unsupported_layout", Tables(split, unplaced), Layouts(
            (1, [Line("Category: flight", [(0, 16)]), Line("Origin", [(20, 26)])]),
            (2, [Line("SIN", [(120, 123)])])), work);
        var ambiguous = Table(
            Cell(1, 0, 0, "Category"), Cell(1, 0, 1, "flight"),
            Cell(1, 0, 2, "Origin"), Cell(2, 0, 3, "SIN"));
        var after = Table(Cell(2, 0, 0, "Category: ground"));
        Expect("ValidateSplitBookings", "pdf_unsupported_layout", Tables(ambiguous, after), Layouts(
            (1, [Line("Category: flight"), Line("Origin")]), (2, [Line("SIN")])), work);
    }

    [TestMethod]
    public void Embedded_private_references_compare_exact_substrings_tokens_and_separate_placements()
    {
        var type = typeof(PdfCandidates).GetNestedType("PrivateValues", BindingFlags.NonPublic)!;
        var privateValues = Activator.CreateInstance(type, new AzurePdfLayoutProvider.PdfLayoutWork(CancellationToken.None))!;
        var embedded = type.GetMethod("AddEmbedded")!;
        var excludes = type.GetMethod("Excludes")!;
        var placement = new AzurePdfLayoutProvider.PdfPlacement(1, [(0, 8)], null);
        embedded.Invoke(privateValues, [new AzurePdfLayoutProvider.PdfPrivateValue("Booking reference", "AB-12345", placement)]);
        bool Matches(string field, string value, int page = 1) => (bool)excludes.Invoke(privateValues,
            [field, value, new PdfPage(page, []) { LinePlacements = [new(page, [(0, 8)], null)] }, 0])!;
        Assert.IsTrue(Matches("flightNumber", "AB-12345"));
        Assert.IsTrue(Matches("flightNumber", "AB12"));
        Assert.IsTrue(Matches("flightNumber", "XYZAB12345"));
        Assert.IsTrue(Matches("flightNumber", "ABC AB-12345"));
        Assert.IsFalse(Matches("flightNumber", "12345", 2));
        Assert.IsFalse(Matches("checkInDate", "2027-01-05"));
        embedded.Invoke(privateValues, [new AzurePdfLayoutProvider.PdfPrivateValue("Guest", "Alice Smith", placement)]);
        Assert.IsTrue(Matches("property", "Synthetic Smith Hotel"));
        Assert.IsFalse(Matches("property", "Synthetic Alice Hotel"));
        var evidence = typeof(PdfCandidates).GetMethod("Evidence", BindingFlags.NonPublic | BindingFlags.Static)!;
        var bounded = (PdfEvidence)evidence.Invoke(null, [1, "Property: " + new string('A', 200)])!;
        Assert.AreEqual(1, bounded.Page);
        Assert.IsTrue(bounded.Text.Length < 200);
    }

    [TestMethod]
    public void Embedded_private_pair_parser_covers_delimiters_and_aliases()
    {
        var cases = new (string Raw, string Label, string Value)[]
        {
            ("Notes: Passenger: Alice Smith\tBooking reference: AB12345", "Booking reference", "AB12345"),
            ("Notes: Passenger: Alice Smith Booking reference: AB12345", "Booking reference", "AB12345"),
            ("Property: Guest | Alice Smith", "Guest", "Alice Smith"),
            ("Name Alice Smith", "Name", "Alice Smith"),
            ("Booking reference 123456", "Booking reference", "123456"),
            ("Passport number 654321", "Passport number", "654321"),
            ("Passport-123456", "Passport", "123456"),
            ("Guest House", "", ""),
            ("Booking reference|XY123", "Booking reference", "XY123")
        };
        foreach (var (raw, label, value) in cases)
        {
            var found = AzurePdfLayoutProvider.EmbeddedPrivatePairs(raw).ToArray();
            if (label.Length == 0) Assert.IsEmpty(found);
            else Assert.IsTrue(found.Any(pair => pair.Label.Equals(label, StringComparison.OrdinalIgnoreCase) && pair.Value == value), raw);
        }
    }

    private static void Expect(string name, string? code, params object?[] args)
    {
        try
        {
            Invoke(name, args);
            Assert.IsNull(code, name);
        }
        catch (PdfImportException exception)
        {
            Assert.AreEqual(code, exception.Code, name);
        }
    }

    private static T Call<T>(string name, params object?[] args) => (T)Invoke(name, args)!;

    private static object? Invoke(string name, object?[] args)
    {
        var methods = Provider.GetMethods(BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Static)
            .Where(method => method.Name == name && method.GetParameters().Length == args.Length)
            .Where(method => method.GetParameters().Select((parameter, index) => args[index] is null || parameter.ParameterType.IsInstanceOfType(args[index]) || parameter.ParameterType.IsAssignableFrom(args[index]!.GetType())).All(match => match))
            .ToArray();
        Assert.IsNotEmpty(methods, name);
        try { return methods[0].Invoke(null, args); }
        catch (TargetInvocationException exception) when (exception.InnerException is not null) { throw exception.InnerException; }
    }

    private static object Cell(int page, int row, int column, string text, (int Start, int End)[]? spans = null, (double Left, double Bottom, double Right, double Top)? box = null, int columnSpan = 1, int rowSpan = 1) =>
        Kind(page, row, column, text, null, spans, box, columnSpan, rowSpan);

    private static object Kind(int page, int row, int column, string text, string? kind, (int Start, int End)[]? spans = null, (double Left, double Bottom, double Right, double Top)? box = null, int columnSpan = 1, int rowSpan = 1) =>
        Activator.CreateInstance(CellType, page, row, column, rowSpan, text, spans ?? [], box, kind, columnSpan)!;

    private static Array Cells(params object[] cells)
    {
        var array = Array.CreateInstance(CellType, cells.Length);
        for (var index = 0; index < cells.Length; index++) array.SetValue(cells[index], index);
        return array;
    }

    private static Array Rows(params Array[] rows)
    {
        var array = Array.CreateInstance(CellType.MakeArrayType(), rows.Length);
        for (var index = 0; index < rows.Length; index++) array.SetValue(rows[index], index);
        return array;
    }

    private static Array Lines(params object[] lines)
    {
        var array = Array.CreateInstance(LineType, lines.Length);
        for (var index = 0; index < lines.Length; index++) array.SetValue(lines[index], index);
        return array;
    }

    private static object Line(string text, (int Start, int End)[]? spans = null, (double Left, double Bottom, double Right, double Top)? box = null) =>
        Activator.CreateInstance(LineType, text, spans ?? [], box)!;

    private static object Table(params object[] cells)
    {
        var table = Activator.CreateInstance(TableType)!;
        var list = TableType.GetProperty("Cells")!.GetValue(table)!;
        foreach (var cell in cells) list.GetType().GetMethod("Add")!.Invoke(list, [cell]);
        return table;
    }

    private static object Tables(params object[] tables)
    {
        var list = Activator.CreateInstance(typeof(List<>).MakeGenericType(TableType))!;
        foreach (var table in tables) list.GetType().GetMethod("Add")!.Invoke(list, [table]);
        return list;
    }

    private static object LayoutDictionary(Dictionary<int, object> pages) => AddPages(pages);

    private static object BoundaryDictionary(int page, object boundary)
    {
        var cellArray = Cells(boundary);
        var pairType = typeof(ValueTuple<,>).MakeGenericType(typeof(int), CellType);
        var pair = Activator.CreateInstance(pairType, 0, boundary)!;
        var array = Array.CreateInstance(pairType, 1);
        array.SetValue(pair, 0);
        var dictionary = Activator.CreateInstance(typeof(Dictionary<,>).MakeGenericType(typeof(int), array.GetType()))!;
        dictionary.GetType().GetMethod("Add")!.Invoke(dictionary, [page, array]);
        return dictionary;
    }

    private static object AddPages(Dictionary<int, object> pages)
    {
        var dictionary = Activator.CreateInstance(typeof(Dictionary<,>).MakeGenericType(typeof(int), LineType.MakeArrayType()))!;
        foreach (var (page, lines) in pages)
            dictionary.GetType().GetMethod("Add")!.Invoke(dictionary, [page, lines]);
        return dictionary;
    }

    private static object Layouts(params (int Page, object[] Lines)[] pages)
    {
        var dictionary = Activator.CreateInstance(typeof(Dictionary<,>).MakeGenericType(typeof(int), LineType.MakeArrayType()))!;
        foreach (var (page, lines) in pages)
        {
            var array = Array.CreateInstance(LineType, lines.Length);
            for (var index = 0; index < lines.Length; index++) array.SetValue(lines[index], index);
            dictionary.GetType().GetMethod("Add")!.Invoke(dictionary, [page, array]);
        }
        return dictionary;
    }
}
