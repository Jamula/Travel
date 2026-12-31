using System.Security.Cryptography;
using System.Text;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Travel.Api;

namespace Travel.Api.Tests;

[TestClass]
public sealed class PdfImportPrivacyTests
{
    [TestMethod]
    public void Limits_are_explicit_for_uploads_candidates_and_retention()
    {
        CollectionAssert.AreEqual(new[] { 1_048_576, 25, 100, 15 },
            new[] { PdfImportPolicy.MaxBytes, PdfImportPolicy.MaxPages, PdfImportPolicy.MaxCandidates, PdfImportPolicy.RetentionMinutes });
    }

    [TestMethod]
    public void Only_pdf_content_type_is_allowed()
    {
        Assert.IsTrue(PdfImportPolicy.AllowsContentType("application/pdf"));
        Assert.IsTrue(PdfImportPolicy.AllowsContentType("APPLICATION/PDF"));
        Assert.IsTrue(PdfImportPolicy.AllowsContentType("application/pdf; charset=binary"));
        foreach (var contentType in new string?[]
        {
            null, "", " ", "application/octet-stream", "text/plain", "image/png",
            "application/json", "application/pdfx", "application/pdf-extra; charset=binary",
            "text/plain; type=application/pdf", "synthetic-content-type-sentinel"
        })
            Assert.IsFalse(PdfImportPolicy.AllowsContentType(contentType), contentType);
    }

    [TestMethod]
    public void Pdf_header_is_required_at_the_start_and_rejects_partial_or_misleading_headers()
    {
        Assert.IsTrue(PdfImportPolicy.HasPdfHeader(Encoding.ASCII.GetBytes("%PDF-")));
        Assert.IsTrue(PdfImportPolicy.HasPdfHeader(Encoding.ASCII.GetBytes("%PDF-1.7\nsynthetic")));
        Assert.IsTrue(PdfImportPolicy.HasPdfHeader(Encoding.ASCII.GetBytes("%PDF-2.0")));
        Assert.IsFalse(PdfImportPolicy.HasPdfHeader(ReadOnlySpan<byte>.Empty));
        foreach (var header in new[] { "%", "%PDF", "PDF-", " %PDF-", "not-%PDF-", "synthetic-header-sentinel" })
            Assert.IsFalse(PdfImportPolicy.HasPdfHeader(Encoding.ASCII.GetBytes(header)), header);
    }

    [TestMethod]
    public void Only_local_and_azure_modes_are_known()
    {
        Assert.IsTrue(PdfImportPolicy.AllowsMode("local"));
        Assert.IsTrue(PdfImportPolicy.AllowsMode("azure"));
        foreach (var mode in new[] { "", " ", "external", "auto", "synthetic-provider-token" })
            Assert.IsFalse(PdfImportPolicy.AllowsMode(mode), mode);
    }

    [TestMethod]
    public void Local_processing_needs_no_external_approval_but_azure_requires_owner_and_approval()
    {
        Assert.IsTrue(PdfImportPolicy.AllowsProvider("local", approved: false, owner: false));
        Assert.IsTrue(PdfImportPolicy.AllowsProvider("local", approved: true, owner: false));
        Assert.IsTrue(PdfImportPolicy.AllowsProvider("local", approved: false, owner: true));
        Assert.IsTrue(PdfImportPolicy.AllowsProvider("local", approved: true, owner: true));
        Assert.IsFalse(PdfImportPolicy.AllowsProvider("azure", approved: false, owner: true));
        Assert.IsFalse(PdfImportPolicy.AllowsProvider("azure", approved: true, owner: false));
        Assert.IsFalse(PdfImportPolicy.AllowsProvider("azure", approved: false, owner: false));
        Assert.IsTrue(PdfImportPolicy.AllowsProvider("azure", approved: true, owner: true));
        Assert.IsFalse(PdfImportPolicy.AllowsProvider("external", approved: true, owner: true));
        Assert.IsFalse(PdfImportPolicy.AllowsProvider("synthetic-provider-token", approved: true, owner: true));
    }

    [TestMethod]
    public void Upload_buffer_is_fixed_capacity_and_does_not_reallocate()
    {
        using var buffer = PdfImportPolicy.CreateUploadBuffer(out var storage);
        Assert.AreEqual(PdfImportPolicy.MaxBytes, storage.Length);
        Assert.AreEqual(0, buffer.Length);
        Assert.AreEqual(PdfImportPolicy.MaxBytes, buffer.Capacity);
        Assert.IsTrue(buffer.TryGetBuffer(out var exposed));
        Assert.AreSame(storage, exposed.Array);
        buffer.Write("%PDF-"u8);
        var same = exposed.Array;
        buffer.Write(new byte[PdfImportPolicy.MaxBytes - (int)buffer.Length]);
        Assert.AreEqual(PdfImportPolicy.MaxBytes, buffer.Length);
        Assert.ThrowsExactly<NotSupportedException>(() => buffer.WriteByte(1));
        Assert.IsTrue(buffer.TryGetBuffer(out var after));
        Assert.AreSame(same, after.Array);
        Assert.AreEqual(PdfImportPolicy.MaxBytes, buffer.Capacity);
        CryptographicOperations.ZeroMemory(storage);
        Assert.IsFalse(storage.Any(value => value != 0));
    }

    [TestMethod]
    [DoNotParallelize]
    public void Observer_failure_clears_the_allocated_upload_buffer()
    {
        byte[]? retained = null;
        PdfImportPolicy.ObserveAllocated = buffer =>
        {
            retained = buffer;
            buffer[0] = 1;
            throw new InvalidOperationException("observer failed");
        };
        try
        {
            var error = Assert.ThrowsExactly<InvalidOperationException>(() => PdfImportPolicy.CreateUploadBuffer(out _));
            Assert.AreEqual("observer failed", error.Message);
            Assert.IsNotNull(retained);
            Assert.IsFalse(retained.Any(value => value != 0));
        }
        finally
        {
            PdfImportPolicy.ObserveAllocated = null;
        }
    }

    [TestMethod]
    public void Only_the_trip_owner_can_read_or_delete_import_artifacts()
    {
        Assert.IsTrue(PdfImportPolicy.CanRead("owner"));
        Assert.IsTrue(PdfImportPolicy.CanDelete("owner"));
        foreach (var role in new string?[] { "editor", "viewer", null, "", " ", "admin", "OWNER", "synthetic-role-sentinel" })
        {
            Assert.IsFalse(PdfImportPolicy.CanRead(role), role);
            Assert.IsFalse(PdfImportPolicy.CanDelete(role), role);
        }
    }
}
