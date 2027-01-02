using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Globalization;
using System.IO.Compression;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Azure.Core;
using Azure.Identity;
using Microsoft.Extensions.Options;
using Travel.Api.Data;
using UglyToad.PdfPig;
using UglyToad.PdfPig.Core;
using UglyToad.PdfPig.Exceptions;
using UglyToad.PdfPig.Filters;
using UglyToad.PdfPig.Tokens;

namespace Travel.Api;

public static class PdfImportPolicy
{
    public const int MaxBytes = 1_048_576;
    public const int MaxPages = 25;
    public const int MaxCandidates = 100;
    public const int RetentionMinutes = 15;
    public const int MaxConcurrentUploads = 2;
    public const int MaxQueuedUploads = 8;
    internal static Action<byte[]>? ObserveAllocated { get; set; }
    internal static Action<int>? ObserveQueue { get; set; }

    public static bool AllowsContentType(string? contentType) => contentType is not null &&
        MediaTypeHeaderValue.TryParse(contentType, out var value) && value.MediaType?.Equals("application/pdf", StringComparison.OrdinalIgnoreCase) == true;
    public static bool AllowsMode(string? mode) => mode is null or "local" or "azure";
    public static bool HasPdfHeader(ReadOnlySpan<byte> header) => header.StartsWith("%PDF-"u8);
    public static bool AllowsProvider(string? mode, bool approved, bool owner) => mode is null or "local" || mode == "azure" && owner && approved;
    public static bool CanRead(string? role) => role == "owner";
    public static bool CanDelete(string? role) => role == "owner";

    internal static MemoryStream CreateUploadBuffer(out byte[] storage)
    {
        storage = new byte[MaxBytes];
        try
        {
            ObserveAllocated?.Invoke(storage);
            var stream = new MemoryStream(storage, 0, storage.Length, writable: true, publiclyVisible: true);
            stream.SetLength(0);
            return stream;
        }
        catch
        {
            CryptographicOperations.ZeroMemory(storage);
            throw;
        }
    }
}

public sealed record PdfPage(int Page, string[] Lines)
{
    internal AzurePdfLayoutProvider.PdfPrivateValue[] PrivateValues { get; init; } = [];
    internal Dictionary<string, AzurePdfLayoutProvider.PdfPlacement> Placements { get; init; } = [];
    internal AzurePdfLayoutProvider.PdfPlacement[] LinePlacements { get; init; } = [];
    internal AzurePdfLayoutProvider.PdfPlacement PlacementAt(int index) =>
        (uint)index < (uint)LinePlacements.Length ? LinePlacements[index] :
        (uint)index < (uint)Lines.Length && Placements.TryGetValue(Lines[index], out var placed) ? placed :
        new(Page, [], null);
}
public sealed record PdfEvidence(int Page, string Text);
public sealed record PdfField(string Name, string? Value, double? Confidence, PdfEvidence? Evidence);
public sealed record PdfCandidate(string Key, string Type, string Status, PdfField[] Fields, string[] Unknowns);
public sealed record PdfDraft(string Id, string TripId, string SourceType, string SourceReference, DateTimeOffset CheckedAt,
    DateTimeOffset ExpiresAt, string State, PdfCandidate[] Candidates, string[] Warnings);
public sealed record PdfReceipt(string Id, string DraftId, string State, DateTimeOffset ExpiresAt);

public interface IPdfLayoutProvider
{
    Task<PdfPage[]> Read(byte[] bytes, CancellationToken token);
}

public static class PdfImport
{
    private static readonly Counter<long> Operations = Observability.Meter.CreateCounter<long>("travel.pdf_import.count");
    private static readonly Counter<long> AccessChecks = Observability.Meter.CreateCounter<long>("travel.pdf_import.access.count");
    internal static void CountCleanup(string outcome) =>
        AccessChecks.Add(1, new KeyValuePair<string, object?>("operation", "pdf_import.sweep"), new KeyValuePair<string, object?>("outcome", outcome));
    private static readonly Histogram<double> Duration = Observability.Meter.CreateHistogram<double>("travel.pdf_import.duration", "ms");
    private static readonly Regex DraftId = new(@"\A[0-9a-f]{32}\z", RegexOptions.CultureInvariant);
    private static readonly SemaphoreSlim Uploads = new(PdfImportPolicy.MaxConcurrentUploads, PdfImportPolicy.MaxConcurrentUploads);
    private static readonly SemaphoreSlim Queue = new(PdfImportPolicy.MaxQueuedUploads, PdfImportPolicy.MaxQueuedUploads);

    public static IServiceCollection AddPdfImport(this IServiceCollection services)
    {
        services.AddSingleton<PdfDraftStore>();
        services.AddSingleton<LocalPdfLayoutProvider>();
        services.AddSingleton<IPdfDraftSweep, PdfDraftStore>(provider => provider.GetRequiredService<PdfDraftStore>());
        services.AddSingleton<PdfDraftSweeper>();
        services.AddHostedService(provider => provider.GetRequiredService<PdfDraftSweeper>());
        services.AddHttpClient("pdf-azure", client => client.Timeout = TimeSpan.FromSeconds(20))
            .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });
        services.AddSingleton(provider => new AzurePdfLayoutProvider(provider.GetRequiredService<IHttpClientFactory>().CreateClient("pdf-azure"),
            provider.GetRequiredService<IOptions<TravelOptions>>()));
        return services;
    }

    public static RouteGroupBuilder MapPdfImport(this RouteGroupBuilder api)
    {
        api.MapPost("/trips/{tripId}/imports/pdf", (string tripId, HttpContext context, IWorkerGateway data,
            IOptions<TravelOptions> options, LocalPdfLayoutProvider local, AzurePdfLayoutProvider azure, PdfDraftStore drafts,
            TimeProvider clock, CancellationToken token) => Upload(tripId, context, data, options.Value.PdfImport, local, azure, drafts, clock, token))
            .WithMetadata(new OperationName("trip.pdf_import"));
        api.MapGet("/trips/{tripId}/imports/pdf/{draftId}", (string tripId, string draftId, HttpContext context, IWorkerGateway data,
            PdfDraftStore drafts, CancellationToken token) => Read(tripId, draftId, context, data, drafts, token))
            .WithMetadata(new OperationName("trip.pdf_import.read"));
        api.MapDelete("/trips/{tripId}/imports/pdf/{draftId}", (string tripId, string draftId, HttpContext context, IWorkerGateway data,
            PdfDraftStore drafts, CancellationToken token) => Delete(tripId, draftId, context, data, drafts, token))
            .WithMetadata(new OperationName("trip.pdf_import.delete"));
        return api;
    }

    private static async Task<IResult> Upload(string tripId, HttpContext context, IWorkerGateway data, PdfImportOptions options,
        LocalPdfLayoutProvider local, AzurePdfLayoutProvider azure, PdfDraftStore drafts, TimeProvider clock, CancellationToken token)
    {
        var timer = Stopwatch.StartNew();
        var outcome = "invalid";
        var operation = "local";
        var requested = context.Request.Query["mode"].ToString();
        if (requested is "local" or "azure") operation = requested;
        byte[]? storage = null;
        byte[]? chunk = null;
        byte[]? content = null;
        var slot = false;
        var queued = false;
        string? user = null;
        int? generation = null;
        try
        {
            if (!Queue.Wait(0)) { outcome = "pdf_capacity"; return Http.Error(new ApiError(503, outcome, "The PDF upload queue is temporarily full.")); }
            queued = true;
            PdfImportPolicy.ObserveQueue?.Invoke(PdfImportPolicy.MaxQueuedUploads - Queue.CurrentCount);
            if (Guid.TryParseExact(tripId, "D", out _) && context.Items.TryGetValue(typeof(Principal), out var principal) &&
                principal is Principal caller && !string.IsNullOrEmpty(caller.UserId) && !string.IsNullOrEmpty(caller.SessionId))
            {
                user = caller.UserId;
                generation = drafts.Pin(tripId, user, caller.SessionId);
            }
            var access = await Access(tripId, context, data, token);
            if (access is null) return NotFound();
            if (!PdfImportPolicy.CanRead(access)) return Denied();
            if (!PdfImportPolicy.AllowsContentType(context.Request.ContentType)) return Invalid("invalid_pdf_type", "Only application/pdf is supported.");
            var mode = context.Request.Query["mode"].ToString();
            if (string.IsNullOrEmpty(mode)) mode = "local";
            if (!PdfImportPolicy.AllowsMode(mode)) return Invalid("invalid_pdf_mode", "Only local and explicitly approved Azure modes are supported.");
            operation = mode;
            var approved = context.Request.Query["ownerApproved"].ToString();
            var classification = context.Request.Query["dataClassification"].ToString();
            if (mode == "azure" && (!PdfImportPolicy.AllowsProvider(mode, approved == "true", PdfImportPolicy.CanRead(access)) ||
                !options.AzureEnabled || !string.IsNullOrEmpty(classification) && classification is not ("synthetic" or "owner-approved") ||
                string.IsNullOrEmpty(classification) || !options.AllowOwnerApprovedRealDocuments))
                return Invalid("pdf_provider_disabled", "Azure processing is disabled or requires explicit owner approval and data classification.");
            if (mode == "azure" && !options.AzureRetentionApproved)
                return Invalid("pdf_provider_retention_unapproved", "Azure processing is disabled until provider retention is explicitly approved.");
            if (mode == "local" && (approved.Length != 0 || classification.Length != 0))
                return Invalid("invalid_pdf_mode", "Approval and data classification are only accepted in Azure mode.");
            if (context.Request.ContentLength is > PdfImportPolicy.MaxBytes) return Invalid("pdf_too_large", "The PDF exceeds the 1 MiB limit.");
            using var intake = user is null || generation is null
                ? CancellationTokenSource.CreateLinkedTokenSource(token)
                : CancellationTokenSource.CreateLinkedTokenSource(token, drafts.PinToken(tripId, user, generation));
            try { await Uploads.WaitAsync(intake.Token); }
            catch (OperationCanceledException) when (!token.IsCancellationRequested) { return Superseded(); }
            slot = true;
            Queue.Release();
            queued = false;
            if (!drafts.IsCurrent(tripId, user, generation)) return Superseded();
            using var buffer = PdfImportPolicy.CreateUploadBuffer(out var allocated);
            storage = allocated;
            chunk = new byte[8192];
            PdfImportPolicy.ObserveAllocated?.Invoke(chunk);
            int read;
            try
            {
                while ((read = await context.Request.Body.ReadAsync(chunk, intake.Token)) != 0)
                {
                    if (buffer.Length + read > PdfImportPolicy.MaxBytes) return Invalid("pdf_too_large", "The PDF exceeds the 1 MiB limit.");
                    buffer.Write(chunk, 0, read);
                }
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested) { return Superseded(); }
            content = buffer.ToArray();
            PdfImportPolicy.ObserveAllocated?.Invoke(content);
            if (content.Length == 0 || !PdfImportPolicy.HasPdfHeader(content))
                return Invalid("invalid_pdf", "A valid PDF header is required.");
            try
            {
                var localPages = await local.Read(content, token);
                if (mode == "azure")
                {
                    string? beforeProvider;
                    try { beforeProvider = await Access(tripId, context, data, token); }
                    catch (Exception) when (token.IsCancellationRequested) { throw; }
                    catch
                    {
                        drafts.PurgeIfCurrent(tripId, user, generation);
                        AccessChecks.Add(1, new KeyValuePair<string, object?>("operation", "pdf_import.access"), new KeyValuePair<string, object?>("outcome", "failed"));
                        throw;
                    }
                    if (beforeProvider is null || !PdfImportPolicy.CanRead(beforeProvider))
                    {
                        drafts.PurgeIfCurrent(tripId, user, generation);
                        return beforeProvider is null ? NotFound() : Denied();
                    }
                    if (!drafts.IsCurrent(tripId, user, generation)) return Superseded();
                }
                PdfPage[] pages;
                try
                {
                    if (mode == "azure")
                    {
                        using var providerToken = CancellationTokenSource.CreateLinkedTokenSource(token, drafts.PinToken(tripId, user, generation));
                        pages = await azure.Read(content, providerToken.Token, async check =>
                        {
                            if (!drafts.IsCurrent(tripId, user, generation)) throw new PdfImportException("conflict", "The PDF draft was superseded and can be retried.", 409);
                            string? role;
                            try { role = await Access(tripId, context, data, check); }
                            catch (Exception) when (check.IsCancellationRequested || token.IsCancellationRequested)
                            {
                                if (token.IsCancellationRequested || !drafts.IsCurrent(tripId, user, generation)) throw;
                                drafts.PurgeIfCurrent(tripId, user, generation);
                                AccessChecks.Add(1, new KeyValuePair<string, object?>("operation", "pdf_import.access"), new KeyValuePair<string, object?>("outcome", "failed"));
                                throw new PdfImportException("pdf_provider_unavailable", "The approved Azure layout service could not process this PDF.", 503);
                            }
                            catch (DataUnavailableException)
                            {
                                drafts.PurgeIfCurrent(tripId, user, generation);
                                AccessChecks.Add(1, new KeyValuePair<string, object?>("operation", "pdf_import.access"), new KeyValuePair<string, object?>("outcome", "failed"));
                                throw;
                            }
                            catch
                            {
                                AccessChecks.Add(1, new KeyValuePair<string, object?>("operation", "pdf_import.access"), new KeyValuePair<string, object?>("outcome", "failed"));
                                throw new PdfImportException("pdf_provider_unavailable", "The approved Azure layout service could not process this PDF.", 503);
                            }
                            if (!drafts.IsCurrent(tripId, user, generation)) throw new PdfImportException("conflict", "The PDF draft was superseded and can be retried.", 409);
                            if (role is null || !PdfImportPolicy.CanRead(role))
                                throw new PdfImportException(role is null ? "not_found" : "forbidden", role is null ? "The trip was not found." : "PDF import requires permission to read this trip.", role is null ? 404 : 403);
                        });
                    }
                    else pages = localPages;
                }
                catch (OperationCanceledException) when (!token.IsCancellationRequested) { return Superseded(); }
                catch (Exception) when (token.IsCancellationRequested) { throw; }
                catch (DataUnavailableException) { throw; }
                catch
                {
                    if (!drafts.IsCurrent(tripId, user, generation)) return Superseded();
                    await PurgeIfRevoked(tripId, context, data, drafts, user, generation);
                    throw;
                }
                if (!drafts.IsCurrent(tripId, user, generation)) return Superseded();
                if (mode == "azure" && !localPages.Select(page => page.Page).Order().SequenceEqual(pages.Select(page => page.Page).Order()))
                    throw new PdfImportException("pdf_provider_unavailable", "The approved Azure layout service returned mismatched pages.", 503);
                if (pages.Length == 0) return Invalid("pdf_no_pages", "The PDF contains no supported pages.");
                if (pages.Length > PdfImportPolicy.MaxPages) return Invalid("pdf_too_many_pages", "The PDF exceeds 25 pages.");
                var candidates = PdfCandidates.Extract(pages, token);
                if (candidates.Length > PdfImportPolicy.MaxCandidates) return Invalid("pdf_too_many_candidates", "The PDF exceeds 100 candidates.");
                if (candidates.Length == 0)
                {
                    outcome = "pdf_no_supported_fields";
                    return Http.Error(new ApiError(422, outcome, "No supported booking fields were found; scanned PDFs need an approved OCR path."));
                }
                string? currentAccess;
                try { currentAccess = await Access(tripId, context, data, token); }
                catch (Exception) when (token.IsCancellationRequested) { throw; }
                catch
                {
                    drafts.PurgeIfCurrent(tripId, user, generation);
                    AccessChecks.Add(1, new KeyValuePair<string, object?>("operation", "pdf_import.access"), new KeyValuePair<string, object?>("outcome", "failed"));
                    throw;
                }
                if (currentAccess is null || !PdfImportPolicy.CanRead(currentAccess))
                {
                    drafts.PurgeIfCurrent(tripId, user, generation);
                    return currentAccess is null ? NotFound() : Denied();
                }
                if (!drafts.IsCurrent(tripId, user, generation)) return Superseded();
                var warnings = Array.Empty<string>();
                if (generation is not int uploadToken) return NotFound();
                var admitted = drafts.Admit(tripId, candidates, warnings, clock.GetUtcNow(), uploadToken);
                if (admitted.Superseded)
                    return Superseded();
                var draft = admitted.Draft;
                if (draft is null)
                {
                    outcome = "pdf_capacity";
                    return Http.Error(new ApiError(503, outcome, "The PDF draft capacity is temporarily unavailable."));
                }
                outcome = "extracted";
                return Http.Json(draft, 201);
            }
            catch (PdfImportException exception) when (exception.Status == 409 && exception.Code == "conflict") { return Superseded(); }
            catch (PdfDocumentEncryptedException) { return Invalid("pdf_encrypted", "Encrypted PDFs are not supported."); }
            catch (PdfImportException exception) { outcome = exception.Code; return Http.Error(new ApiError(exception.Status, exception.Code, exception.Message)); }
            catch (Exception exception) when (exception is HttpRequestException or AuthenticationFailedException ||
                exception is TaskCanceledException && !token.IsCancellationRequested)
            {
                outcome = "pdf_provider_unavailable";
                return Http.Error(new ApiError(503, outcome, "The approved Azure layout service could not process this PDF."));
            }
            catch (JsonException) when (mode == "azure")
            {
                outcome = "pdf_provider_unavailable";
                return Http.Error(new ApiError(503, outcome, "The approved Azure layout service returned an invalid result."));
            }
            catch (Exception exception) when (exception is PdfDocumentFormatException or FormatException or InvalidOperationException or NotSupportedException or
                IOException or InvalidDataException or OverflowException or ArgumentException or IndexOutOfRangeException or JsonException)
            {
                return Invalid("invalid_pdf", "The PDF cannot be parsed safely.");
            }
        }
        catch (DataUnavailableException)
        {
            outcome = "unavailable";
            throw;
        }
        finally
        {
            if (user is not null && generation is int tokenId) drafts.Unpin(tripId, user, tokenId);
            if (storage is not null) CryptographicOperations.ZeroMemory(storage);
            if (chunk is not null) CryptographicOperations.ZeroMemory(chunk);
            if (content is not null) CryptographicOperations.ZeroMemory(content);
            if (slot) Uploads.Release();
            if (queued) Queue.Release();
            Operations.Add(1, new KeyValuePair<string, object?>("operation", operation), new KeyValuePair<string, object?>("outcome", outcome));
            Duration.Record(timer.Elapsed.TotalMilliseconds, new("operation", operation), new("outcome", outcome));
        }

        IResult NotFound() { outcome = "not_found"; return Http.Error(Http.NotFound); }
        IResult Denied() { outcome = "forbidden"; Observability.Denials.Add(1, new KeyValuePair<string, object?>("operation", "pdf_import")); return Http.Error(Http.Forbidden); }
        IResult Invalid(string code, string message) { outcome = code; return Http.Error(new ApiError(400, code, message)); }
        IResult Superseded() { outcome = "superseded"; return Http.Error(new ApiError(409, "conflict", "The PDF draft was superseded and can be retried.")); }
    }

    private static async Task<IResult> Read(string tripId, string draftId, HttpContext context, IWorkerGateway data, PdfDraftStore drafts, CancellationToken token)
    {
        var access = await Access(tripId, context, data, token);
        if (access is null) return Http.Error(Http.NotFound);
        if (!PdfImportPolicy.CanRead(access)) return Denied();
        if (!DraftId.IsMatch(draftId)) return Http.Error(Http.NotFound);
        return drafts.Get(tripId, draftId) is { } draft ? Http.Json(draft) : Http.Error(Http.NotFound);
    }

    private static async Task<IResult> Delete(string tripId, string draftId, HttpContext context, IWorkerGateway data, PdfDraftStore drafts, CancellationToken token)
    {
        var access = await Access(tripId, context, data, token);
        if (access is null) return Http.Error(Http.NotFound);
        if (!PdfImportPolicy.CanDelete(access)) return Denied();
        if (!DraftId.IsMatch(draftId)) return Http.Error(Http.NotFound);
        return drafts.Delete(tripId, draftId) is { } receipt ? Http.Json(receipt) : Http.Error(Http.NotFound);
    }

    private static async Task PurgeIfRevoked(string tripId, HttpContext context, IWorkerGateway data, PdfDraftStore drafts, string? user, int? generation)
    {
        using var bounded = CancellationTokenSource.CreateLinkedTokenSource(CancellationToken.None);
        bounded.CancelAfter(TimeSpan.FromSeconds(2));
        try
        {
            var access = await Access(tripId, context, data, bounded.Token);
            if (access is null || !PdfImportPolicy.CanRead(access)) drafts.PurgeIfCurrent(tripId, user, generation);
        }
        catch (Exception)
        {
            drafts.PurgeIfCurrent(tripId, user, generation);
            AccessChecks.Add(1, new KeyValuePair<string, object?>("operation", "pdf_import.access"), new KeyValuePair<string, object?>("outcome", "failed"));
        }
    }

    private static async Task<string?> Access(string tripId, HttpContext context, IWorkerGateway data, CancellationToken token)
    {
        if (!Guid.TryParseExact(tripId, "D", out _)) return null;
        var cookie = Http.Cookie(context, Http.SessionCookie);
        if (!TokenService.IsToken(cookie)) return null;
        var principal = Http.Principal(context);
        if (string.IsNullOrEmpty(principal.UserId) || string.IsNullOrEmpty(principal.SessionId)) return null;
        var clock = context.RequestServices.GetRequiredService<TimeProvider>();
        var role = (await data.Query(Sql.SessionMember, [TokenService.Hash(cookie!), Http.Stamp(clock.GetUtcNow()), principal.UserId, tripId, principal.SessionId], token)).First?.Text("role");
        if (role is not null) context.RequestServices.GetService<PdfDraftStore>()?.RecordAccess(tripId, principal.UserId, role);
        return role;
    }

    private static IResult Denied()
    {
        Observability.Denials.Add(1, new KeyValuePair<string, object?>("operation", "pdf_import"));
        return Http.Error(Http.Forbidden);
    }
}

public sealed class PdfImportException(string code, string message, int status = 400) : Exception(message)
{
    public string Code { get; } = code;
    public int Status { get; } = status;
}

public class LocalPdfLayoutProvider : IPdfLayoutProvider
{
    private static readonly SemaphoreSlim Parsing = new(2, 2);
    public virtual async Task<PdfPage[]> Read(byte[] bytes, CancellationToken token)
    {
        await Parsing.WaitAsync(token);
        try { return await ReadBounded(bytes, token); }
        finally { Parsing.Release(); }
    }

    private static Task<PdfPage[]> ReadBounded(byte[] bytes, CancellationToken token)
    {
        var options = ParsingOptions.LenientParsingOff;
        options.FilterProvider = new BoundedPdfFilters();
        using var document = PdfDocument.Open(bytes, options);
        if (document.IsEncrypted) throw new PdfDocumentEncryptedException("Encrypted PDFs are not supported.");
        if (document.NumberOfPages > PdfImportPolicy.MaxPages) throw new PdfImportException("pdf_too_many_pages", "The PDF exceeds 25 pages.");
        var pages = new List<PdfPage>();
        foreach (var page in document.GetPages())
        {
            token.ThrowIfCancellationRequested();
            if (pages.Count >= PdfImportPolicy.MaxPages) throw new PdfImportException("pdf_too_many_pages", "The PDF exceeds 25 pages.");
            var lines = new List<string>();
            var grouped = new List<(double Bottom, List<(double Left, double Right, string Text)> Words)>();
            var wordCount = 0;
            foreach (var word in page.GetWords())
            {
                if (++wordCount > 10_000) throw new PdfImportException("pdf_too_complex", "The PDF text exceeds the safe extraction limit.");
                if (grouped.Count >= 400 && grouped.All(group => Math.Abs(group.Bottom - word.BoundingBox.Bottom) >= 3))
                    throw new PdfImportException("pdf_too_complex", "The PDF text exceeds the safe extraction limit.");
                var row = grouped.FindIndex(group => Math.Abs(group.Bottom - word.BoundingBox.Bottom) < 3);
                if (row < 0)
                {
                    grouped.Add((word.BoundingBox.Bottom, [(word.BoundingBox.Left, word.BoundingBox.Right, word.Text)]));
                }
                else grouped[row].Words.Add((word.BoundingBox.Left, word.BoundingBox.Right, word.Text));
            }
            var text = grouped.Count == 0 ? page.Text.Split('\n', StringSplitOptions.RemoveEmptyEntries) :
                grouped.OrderByDescending(group => group.Bottom).Select(group => Row(group.Words)).ToArray();
            foreach (var line in text)
            {
                if (lines.Count >= 400) throw new PdfImportException("pdf_too_complex", "The PDF text exceeds the safe extraction limit.");
                var value = line.Trim();
                if (value.Length > 512) throw new PdfImportException("pdf_too_complex", "The PDF text exceeds the safe extraction limit.");
                if (value.Length != 0) lines.Add(value);
            }
            pages.Add(new(page.Number, lines.ToArray()));
        }
        return Task.FromResult(pages.ToArray());
    }

    private static string Row(List<(double Left, double Right, string Text)> words)
    {
        var sorted = words.OrderBy(word => word.Left).ToArray();
        var row = new StringBuilder(sorted[0].Text);
        for (var index = 1; index < sorted.Length; index++)
        {
            var previous = sorted[index - 1];
            var current = sorted[index];
            var gap = current.Left - previous.Right;
            var label = previous.Text.EndsWith(':') || row.ToString().TrimEnd().EndsWith(':') ||
                NormalizeTableLabel(row.ToString());
            row.Append(gap >= 15 && label ? "\t" : " ").Append(current.Text);
        }
        return row.ToString();
    }

    private static bool NormalizeTableLabel(string value) => value.Trim().ToLowerInvariant() is "category" or "type" or "origin" or "from" or "destination" or "to" or
        "flight number" or "flight" or "departure" or "arrival" or "time zone" or "property" or "hotel" or "check-in" or "check-out";
}

public sealed class BoundedPdfFilters : IFilterProvider
{
    public const int MaxDecodedBytes = 2_097_152;
    private readonly BoundedFlate filter = new();
    public IReadOnlyList<IFilter> GetFilters(DictionaryToken dictionary)
    {
        if (!dictionary.TryGet(NameToken.Filter, out var value)) return [];
        if (value is NameToken name) return [Named(name)];
        if (value is ArrayToken names) return names.Data.Select(item => item is NameToken token ? Named(token) : throw Unsupported()).ToArray();
        throw Unsupported();
    }
    public IReadOnlyList<IFilter> GetNamedFilters(IReadOnlyList<NameToken> names) => names.Select(Named).ToArray();
    public IReadOnlyList<IFilter> GetAllFilters() => [filter];
    private IFilter Named(NameToken name) => name.Data == "FlateDecode" || name.Data == "Fl" ? filter : throw Unsupported();
    private static PdfImportException Unsupported() => new("pdf_too_complex", "The PDF uses an unsupported compression filter.");

    private sealed class BoundedFlate : IFilter
    {
        private int total;
        public bool IsSupported => true;
        public Memory<byte> Decode(Memory<byte> input, DictionaryToken streamDictionary, IFilterProvider filterProvider, int filterIndex)
        {
            using var source = new MemoryStream(input.ToArray());
            using var decompressor = new ZLibStream(source, CompressionMode.Decompress);
            using var output = new MemoryStream();
            var chunk = new byte[8192];
            int read;
            while ((read = decompressor.Read(chunk)) != 0)
            {
                if (output.Length + read > MaxDecodedBytes || Interlocked.Add(ref total, read) > MaxDecodedBytes)
                    throw new PdfImportException("pdf_too_complex", "The decoded PDF exceeds the safe extraction limit.");
                output.Write(chunk, 0, read);
            }
            return output.ToArray();
        }
    }
}

public sealed class AzurePdfLayoutProvider(HttpClient client, IOptions<TravelOptions> options, TokenCredential? credential = null, TimeSpan? timeout = null) : IPdfLayoutProvider
{
    private static readonly TokenCredential Credential = new DefaultAzureCredential();
    private static readonly AsyncLocal<Func<CancellationToken, Task>?> PendingAuthorization = new();
    private readonly TokenCredential identity = credential ?? Credential;

    public Task<PdfPage[]> Read(byte[] bytes, CancellationToken token) => Read(bytes, token, null);

    public async Task<PdfPage[]> Read(byte[] bytes, CancellationToken token, Func<CancellationToken, Task>? authorize)
    {
        var prior = PendingAuthorization.Value;
        PendingAuthorization.Value = authorize;
        try { return await ReadCore(bytes, token); }
        finally { PendingAuthorization.Value = prior; }
    }

    private async Task<PdfPage[]> ReadCore(byte[] bytes, CancellationToken token)
    {
        var endpoint = options.Value.PdfImport.AzureEndpoint;
        if (!options.Value.PdfImport.AzureEnabled || endpoint is null)
            throw new PdfImportException("pdf_provider_disabled", "Azure PDF processing is disabled.");
        if (!options.Value.PdfImport.AzureRetentionApproved)
            throw new PdfImportException("pdf_provider_retention_unapproved", "Azure PDF processing requires explicit provider retention approval.");
        var uri = new Uri(new Uri(endpoint), "/documentintelligence/documentModels/prebuilt-layout:analyze?api-version=2024-11-30");
        var limit = timeout ?? TimeSpan.FromSeconds(15);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(limit + TimeSpan.FromSeconds(1));
        try { return await ReadOperation(bytes, uri, deadline.Token, limit); }
        catch (Exception exception) when (exception is FormatException or InvalidOperationException or JsonException ||
            exception is OperationCanceledException && !token.IsCancellationRequested)
        {
            throw new PdfImportException("pdf_provider_unavailable", "The approved Azure layout service returned an invalid result or timed out.", 503);
        }
    }

    private async Task<PdfPage[]> ReadOperation(byte[] bytes, Uri uri, CancellationToken token, TimeSpan limit)
    {
        token.ThrowIfCancellationRequested();
        using var request = new HttpRequestMessage(HttpMethod.Post, uri) { Content = new ByteArrayContent(bytes) };
        request.Content.Headers.ContentType = new("application/pdf");
        request.Headers.Authorization = new("Bearer", (await identity.GetTokenAsync(new TokenRequestContext(["https://cognitiveservices.azure.com/.default"]), token)).Token);
        if (PendingAuthorization.Value is { } authorize) await authorize(token);
        token.ThrowIfCancellationRequested();
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
        if ((int)response.StatusCode is >= 300 and < 400 || !response.IsSuccessStatusCode)
            throw new PdfImportException("pdf_provider_unavailable", "The approved Azure layout service could not process this PDF.", 503);
        if (response.Headers.Location is null && !response.Headers.TryGetValues("Operation-Location", out _))
            throw new PdfImportException("pdf_provider_unavailable", "The approved Azure layout service did not return an operation.", 503);
        if (response.Headers.TryGetValues("Operation-Location", out var operations) && operations.Count() != 1)
            throw new PdfImportException("pdf_provider_unavailable", "The approved Azure layout service returned an invalid operation.", 503);
        var operation = response.Headers.Location ?? new Uri(response.Headers.GetValues("Operation-Location").Single(), UriKind.Absolute);
        if (operation.Scheme != uri.Scheme || operation.Host != uri.Host || operation.Port != uri.Port || operation.UserInfo.Length != 0)
            throw new PdfImportException("pdf_provider_unavailable", "The approved Azure layout service returned an unsafe operation.", 503);
        var started = Stopwatch.StartNew();
        while (started.Elapsed < limit)
        {
            await Task.Delay(250, token);
            using var poll = new HttpRequestMessage(HttpMethod.Get, operation);
            poll.Headers.Authorization = new("Bearer", (await identity.GetTokenAsync(new TokenRequestContext(["https://cognitiveservices.azure.com/.default"]), token)).Token);
            using var result = await client.SendAsync(poll, HttpCompletionOption.ResponseHeadersRead, token);
            if ((int)result.StatusCode is >= 300 and < 400 || !result.IsSuccessStatusCode) throw new PdfImportException("pdf_provider_unavailable", "The approved Azure layout service could not return a result.", 503);
            if (result.Content.Headers.ContentLength > 2_097_152)
                throw new PdfImportException("pdf_provider_unavailable", "The approved Azure layout service returned an oversized result.", 503);
            await using var stream = await result.Content.ReadAsStreamAsync(token);
            using var buffer = new MemoryStream();
            var chunk = new byte[8192];
            int read;
            while ((read = await stream.ReadAsync(chunk, token)) != 0)
            {
                if (buffer.Length + read > 2_097_152)
                    throw new PdfImportException("pdf_provider_unavailable", "The approved Azure layout service returned an oversized result.", 503);
                buffer.Write(chunk, 0, read);
            }
            buffer.Position = 0;
            using var json = await JsonDocument.ParseAsync(buffer, cancellationToken: token);
            if (!json.RootElement.TryGetProperty("status", out var state) || state.ValueKind != JsonValueKind.String) throw new PdfImportException("pdf_provider_unavailable", "The approved Azure layout service returned an invalid result.", 503);
            if (state.GetString() == "succeeded")
            {
                if (!json.RootElement.TryGetProperty("analyzeResult", out var analysis) || !analysis.TryGetProperty("pages", out var pageList) || pageList.ValueKind != JsonValueKind.Array)
                    throw new PdfImportException("pdf_provider_unavailable", "The approved Azure layout service returned an invalid result.", 503);
                var tables = ReadTables(analysis);
                var layouts = new Dictionary<int, PlacedLine[]>();
                var pageSpans = new Dictionary<int, (int Start, int End)[]>();
                var work = new PdfLayoutWork(token);
                foreach (var page in pageList.EnumerateArray())
                {
                    if (!page.TryGetProperty("pageNumber", out var number) || !number.TryGetInt32(out var pageNumber) || pageNumber < 1 || pageNumber > PdfImportPolicy.MaxPages || layouts.ContainsKey(pageNumber))
                        throw new PdfImportException("pdf_provider_unavailable", "The approved Azure layout service returned an invalid page.", 503);
                    pageSpans[pageNumber] = ReadPageSpans(page);
                    layouts.Add(pageNumber, ReadLayout(page, pageNumber, tables.Count != 0));
                }
                ResolveTablePages(tables, layouts, pageSpans, work);
                ValidateSplitBookings(tables, layouts, work);
                var exclusions = UnsupportedValues(tables, work);
                CollectRawPrivate(layouts, exclusions, work);
                var embedded = exclusions.Embedded.ToArray();
                return layouts.OrderBy(page => page.Key).Select(page =>
                {
                    var lines = ReadPage(page.Value, page.Key, tables, exclusions, work, out var positions, out var linePlacements);
                    return new PdfPage(page.Key, lines) { PrivateValues = embedded, Placements = positions, LinePlacements = linePlacements };
                }).ToArray();
            }
            if (state.GetString() is "failed" or "canceled") throw new PdfImportException("pdf_provider_unavailable", "The approved Azure layout service could not process this PDF.", 503);
            if (state.GetString() is not ("running" or "notStarted")) throw new PdfImportException("pdf_provider_unavailable", "The approved Azure layout service returned an invalid status.", 503);
        }
        throw new PdfImportException("pdf_provider_unavailable", "The approved Azure layout service timed out.", 503);
    }

    private sealed record AzureCell(int Page, int Row, int Column, int RowSpan, string Text, (int Start, int End)[] Spans, (double Left, double Bottom, double Right, double Top)? Box, string? Kind, int ColumnSpan);
    private sealed record PlacedLine(string Text, (int Start, int End)[] Spans, (double Left, double Bottom, double Right, double Top)? Box);
    internal sealed record PdfPlacement(int Page, (int Start, int End)[] Spans, (double Left, double Bottom, double Right, double Top)? Box);
    internal sealed record PdfPrivateValue(string Label, string Value, PdfPlacement Placement);

    internal static bool SeparatePlacements(PdfPlacement left, PdfPlacement right)
    {
        var positioned = right.Spans.Length != 0 || right.Box is not null;
        if (left.Page != 0 && left.Page != right.Page) return positioned;
        if (left.Page == 0 && left.Spans.Length == 0 && left.Box is null) return false;
        if (left.Spans.Length != 0 && right.Spans.Length != 0) return !RangesOverlap(left.Spans, right.Spans);
        if (left.Box is { } box && right.Box is { } field)
            return box.Left >= field.Right || field.Left >= box.Right || box.Bottom >= field.Top || field.Bottom >= box.Top;
        return false;
    }

    internal sealed class PdfLayoutWork(CancellationToken token)
    {
        private int remaining = 1_000_000;
        public void Charge(int amount)
        {
            token.ThrowIfCancellationRequested();
            if (Interlocked.Add(ref remaining, -amount) < 0)
                throw new PdfImportException("pdf_too_complex", "The PDF layout exceeds the safe extraction work limit.");
        }
    }

    private sealed class AzureTable
    {
        public List<AzureCell> Cells { get; } = [];
        public HashSet<int> ContinuedRows { get; } = [];
        private int seen;
        private readonly Dictionary<(int Row, int Column, int Page), int> occurrenceSeen = [];
        private readonly Dictionary<int, int> rowSourceSeen = [];
        private int? firstCategory;
        private int? lastField;
        private bool indexed;

        public bool BareCategoryBetween(int row, PdfLayoutWork work)
        {
            if (!indexed)
            {
                foreach (var cell in Cells)
                {
                    work.Charge(1);
                    if (IsCategoryValue(cell.Text) || InlineCategory(cell) is not null)
                        if (firstCategory is null || cell.Row < firstCategory) firstCategory = cell.Row;
                    if (PdfCandidates.TableLabel(cell.Text) is { Length: > 0 } and not "category")
                        if (lastField is null || cell.Row > lastField) lastField = cell.Row;
                }
                indexed = true;
            }
            return firstCategory < row && lastField > row;
        }

        public void NoteSource(int row, AzureCell category)
        {
            ContinuedRows.Add(row);
            if (!rowSourceSeen.ContainsKey(row)) rowSourceSeen[row] = Occurrence(category);
        }

        public int Occurrence(AzureCell category)
        {
            var key = (category.Row, category.Column, category.Page);
            if (occurrenceSeen.TryGetValue(key, out var existing)) return existing;
            var id = ++seen;
            occurrenceSeen[key] = id;
            return id;
        }

        public bool HasInterveningOccurrence(int row) =>
            rowSourceSeen.TryGetValue(row, out var source) && occurrenceSeen.Values.Any(id => id > source);
    }

    private static PlacedLine[] ReadLayout(JsonElement page, int pageNumber, bool hasTables)
    {
        var hasLines = page.TryGetProperty("lines", out var lines);
        if (!hasLines && !hasTables || hasLines && lines.ValueKind != JsonValueKind.Array)
            throw new PdfImportException("pdf_provider_unavailable", "The approved Azure layout service returned an invalid page.", 503);
        var layout = hasLines ? lines.EnumerateArray().ToArray() : [];
        if (layout.Length > 400) throw new PdfImportException("pdf_provider_unavailable", "The approved Azure layout service returned invalid text.", 503);
        var placed = new PlacedLine[layout.Length];
        for (var index = 0; index < layout.Length; index++)
        {
            if (!layout[index].TryGetProperty("content", out var value) || value.ValueKind != JsonValueKind.String ||
                value.GetString() is not { Length: > 0 and <= 512 } text)
                throw new PdfImportException("pdf_provider_unavailable", "The approved Azure layout service returned invalid text.", 503);
            placed[index] = new(text, ReadSpans(layout[index]), ReadBox(layout[index], pageNumber));
        }
        return placed;
    }

    private sealed class PdfExclusions(PdfLayoutWork work)
    {
        public Dictionary<string, List<AzureCell>> Values { get; } = new(StringComparer.OrdinalIgnoreCase);
        public List<PdfPrivateValue> Embedded { get; } = [];
        private readonly Dictionary<int, List<AzureCell>> byPage = [];
        private readonly Dictionary<int, List<AzureCell>> privateByPage = [];
        private readonly HashSet<AzureCell> seen = [];
        public void Add(AzureCell cell, bool knownPrivate = false)
        {
            var value = NormalizeSpace(cell.Text);
            if (value.Length is 0 or > 512) return;
            if (!Values.TryGetValue(value, out var cells)) Values[value] = cells = [];
            if (seen.Add(cell))
            {
                cells.Add(cell);
                if (!byPage.TryGetValue(cell.Page, out var page)) byPage[cell.Page] = page = [];
                page.Add(cell);
            }
            if (knownPrivate)
            {
                if (!privateByPage.TryGetValue(cell.Page, out var privateCells)) privateByPage[cell.Page] = privateCells = [];
                if (!privateCells.Contains(cell)) privateCells.Add(cell);
            }
        }
        public bool Matches(string value, AzureCell field, bool exact)
        {
            if (exact && Values.TryGetValue(value, out var cells))
            {
                foreach (var cell in cells)
                {
                    work.Charge(1);
                    if (cell.Page == 0 || cell.Page == field.Page)
                        if (!SeparateCells(cell, field)) return true;
                }
            }
            if (!exact && byPage.TryGetValue(field.Page, out var page))
                foreach (var cell in page)
                {
                    work.Charge(1);
                    if (OverlapsCells(cell, field) && (value.Length == 0 || NormalizeSpace(cell.Text).Contains(value, StringComparison.OrdinalIgnoreCase) ||
                        value.Contains(NormalizeSpace(cell.Text), StringComparison.OrdinalIgnoreCase))) return true;
                }
            return false;
        }
        public bool Overlaps(AzureCell field)
        {
            if (!byPage.TryGetValue(field.Page, out var page)) return false;
            foreach (var cell in page)
            {
                work.Charge(1);
                if (OverlapsCells(cell, field)) return true;
            }
            return false;
        }
        public bool PrivateFragment(string label, string value, AzureCell field)
        {
            var tokens = PdfCandidates.PrivateTokens(value);
            if (tokens.Length == 0) return false;
            foreach (var page in field.Page == 0 ? new[] { 0 } : new[] { field.Page, 0 })
                if (privateByPage.TryGetValue(page, out var cells))
                    foreach (var cell in cells)
                    {
                        work.Charge(1);
                        if (SeparateCells(cell, field)) continue;
                        var privateTokens = PdfCandidates.PrivateTokens(cell.Text);
                        if (privateTokens.Length != 0 && (label == "property" && (tokens.Length == 1 && privateTokens.Any(token =>
                            token.Equals(tokens[0], StringComparison.OrdinalIgnoreCase)) || tokens.Length > 1 && tokens.Any(token => token.Length >= 2 &&
                            privateTokens.Skip(privateTokens.Length > 1 ? 1 : 0).Any(privateToken => privateToken.Equals(token, StringComparison.OrdinalIgnoreCase)))) ||
                            privateTokens.Any(token => token.Equals(tokens[0], StringComparison.OrdinalIgnoreCase)) &&
                            (tokens.Length == 1 || privateTokens.Length >= tokens.Length && privateTokens.Where((token, index) =>
                                index < privateTokens.Length - tokens.Length + 1 && tokens.Where((part, offset) =>
                                    !part.Equals(privateTokens[index + offset], StringComparison.OrdinalIgnoreCase)).Any() == false).Any())))
                            return true;
                    }
            return false;
        }
    }

    private static string[] ReadPage(PlacedLine[] placed, int pageNumber, List<AzureTable> tables, PdfExclusions exclusions, PdfLayoutWork work,
        out Dictionary<string, PdfPlacement> positions, out PdfPlacement[] linePlacements)
    {
        var indexed = new Dictionary<string, PdfPlacement>(StringComparer.Ordinal);
        var emitted = new List<PdfPlacement>();
        void AddLine(List<string> values, string text, PdfPlacement placement)
        {
            AddLimited(values, text);
            emitted.Add(placement);
            if (placement.Spans.Length != 0 || placement.Box is not null) indexed.TryAdd(text, placement);
        }
        if (tables.Count == 0)
        {
            var raw = new List<string>();
            foreach (var line in placed) AddLine(raw, line.Text, new(pageNumber, line.Spans, line.Box));
            positions = indexed;
            linePlacements = emitted.ToArray();
            return raw.ToArray();
        }
        var suppressed = new bool[placed.Length];
        var claimed = new bool[placed.Length];
        var inserted = new List<(int Anchor, int Span, double Top, int Order, string Text, PdfPlacement Placement)>();
        var order = 0;
        foreach (var cells in exclusions.Values.Values)
        {
            var own = cells.Where(cell => cell.Page == pageNumber).ToArray();
            foreach (var cell in own)
            {
                work.Charge(placed.Length * Math.Max(1, NormalizeSpace(cell.Text).Split(' ').Length));
                SuppressUnsupportedText("", cell, placed, suppressed);
            }
            if (cells.Any(cell => cell.Page != pageNumber))
            {
                var foreign = cells.First(cell => cell.Page != pageNumber);
                work.Charge(placed.Length * Math.Max(1, NormalizeSpace(foreign.Text).Split(' ').Length));
                SuppressUnsupportedText("", foreign, placed, suppressed, foreign: foreign.Page != 0);
            }
        }
        foreach (var table in tables)
        {
            work.Charge(placed.Length);
            MapTable(table, pageNumber, placed, suppressed, claimed, inserted, ref order, exclusions, work);
        }
        ValidateInsertionOrder(inserted, placed.Length);
        var values = new List<string>();
        for (var index = 0; index < placed.Length; index++)
        {
            foreach (var row in inserted.Where(item => item.Anchor == index).OrderBy(item => item.Span).ThenByDescending(item => item.Top).ThenBy(item => item.Order))
                AddLine(values, row.Text, row.Placement);
            if (!suppressed[index]) AddLine(values, placed[index].Text, new(pageNumber, placed[index].Spans, placed[index].Box));
            else if (values.Count != 0 && DanglingField(values[^1])) AddLine(values,
                PdfCandidates.TableLabel(values[^1].Trim().TrimEnd(':').Split([':', '|', '\t'])[0]) == "category" ? "Category: [unknown]" : "",
                new(pageNumber, [], null));
        }
        foreach (var row in inserted.Where(item => item.Anchor < 0 || item.Anchor >= placed.Length).OrderBy(item => item.Span).ThenByDescending(item => item.Top).ThenBy(item => item.Order))
            AddLine(values, row.Text, row.Placement);
        positions = indexed;
        linePlacements = emitted.ToArray();
        return values.ToArray();
    }

    private static bool DanglingField(string raw)
    {
        var separator = raw.IndexOfAny([':', '|', '\t']);
        return separator >= 0 ? PdfCandidates.TableLabel(raw[..separator]).Length != 0 && raw[(separator + 1)..].Trim().Length == 0 :
            PdfCandidates.TableLabel(raw).Length != 0;
    }

    private static void CollectRawPrivate(Dictionary<int, PlacedLine[]> layouts, PdfExclusions exclusions, PdfLayoutWork work)
    {
        foreach (var (page, lines) in layouts)
            for (var index = 0; index < lines.Length; index++)
            {
                work.Charge(1);
                var raw = lines[index].Text;
                if (raw.Length is 0 or > 512) continue;
                var embedded = EmbeddedPrivatePairs(raw).ToArray();
                string? label = embedded.FirstOrDefault().Label;
                string? value = embedded.FirstOrDefault().Value;
                if (embedded.Length == 0)
                {
                    var separator = raw.IndexOfAny([':', '|', '\t']);
                    if (separator > 0 && IsUnsupportedPairLabel(raw[..separator]))
                    {
                        label = raw[..separator].Trim();
                        value = raw[(separator + 1)..].Trim() is { Length: > 0 } inline ? inline : null;
                    }
                    else if (IsKnownFormLabel(raw)) label = raw.Trim();
                }
                if (label is null) continue;
                if (embedded.Length > 1)
                {
                    foreach (var (privateLabel, privateValue) in embedded)
                    {
                        if (privateValue.Length == 0) continue;
                        var current = lines[index];
                        exclusions.Embedded.Add(new(privateLabel, privateValue, new(page, current.Spans, current.Box)));
                        exclusions.Add(new(page, index, 0, 1, privateValue, current.Spans, current.Box, null, 1), knownPrivate: true);
                    }
                    continue;
                }
                if (string.IsNullOrEmpty(value) && (IsKnownFormLabel(label) || IsUnsupportedPairLabel(label)) &&
                    index + 1 < lines.Length && lines[index + 1].Text.Trim() is { Length: > 0 } split &&
                    ContinuesPrivate(split, 0, lines[index], lines[index + 1]))
                {
                    value = split;
                    index++;
                }
                if (string.IsNullOrEmpty(value)) continue;
                var line = lines[index];
                var placement = new PdfPlacement(page, line.Spans, line.Box);
                exclusions.Embedded.Add(new(label, value, placement));
                exclusions.Add(new(page, index, 0, 1, value, line.Spans, line.Box, null, 1), knownPrivate: true);
                var joined = value;
                var length = value.Length;
                for (var nextIndex = index + 1; nextIndex < lines.Length; nextIndex++)
                {
                    work.Charge(1);
                    var nextLine = lines[nextIndex];
                    var next = nextLine.Text.Trim();
                    if (!ContinuesPrivate(next, length, line, nextLine)) break;
                    length += next.Length + 1;
                    joined = string.IsNullOrEmpty(joined) ? next : joined + " " + next;
                    exclusions.Embedded.Add(new(label, next, new(page, nextLine.Spans, nextLine.Box)));
                    exclusions.Add(new(page, nextIndex, 0, 1, next, nextLine.Spans, nextLine.Box, null, 1), knownPrivate: true);
                }
                if (!joined.Equals(value, StringComparison.Ordinal)) exclusions.Embedded.Add(new(label, joined, placement));
            }
    }

    private static bool ContinuesPrivate(string next, int length, PlacedLine label, PlacedLine nextLine)
    {
        if (next.Length is 0 or > 180 || next.IndexOfAny([':', '|', '\t']) >= 0 || PdfCandidates.TableLabel(next).Length != 0 ||
            IsKnownFormLabel(next) || KnownLabelPrefix(next) is not null || IsCategoryBoundary(next)) return false;
        if (length + next.Length + 1 > 180) return false;
        return SharesPrivatePlacement(label, nextLine);
    }

    private static bool SharesPrivatePlacement(PlacedLine label, PlacedLine next)
    {
        var labelPlaced = label.Spans.Length != 0 || label.Box is not null;
        var nextPlaced = next.Spans.Length != 0 || next.Box is not null;
        if (!labelPlaced && !nextPlaced) return true;
        if (!labelPlaced || !nextPlaced) return false;
        if (label.Spans.Length != 0 && next.Spans.Length != 0)
            return RangesOverlap(label.Spans, next.Spans) || label.Spans.Any(left => next.Spans.Any(right => right.Start >= left.End && right.Start - left.End <= 1));
        if (label.Box is { } box && next.Box is { } other)
            return box.Left < other.Right && other.Left < box.Right && box.Bottom < other.Top && other.Bottom < box.Top;
        return false;
    }

    private static bool BareCategoryHeader(string text)
    {
        var trimmed = text.Trim();
        return PdfCandidates.TableLabel(trimmed) == "category" && trimmed.IndexOfAny([':', '|', '\t']) < 0;
    }

    private static PdfExclusions UnsupportedValues(List<AzureTable> tables, PdfLayoutWork work)
    {
        var exclusions = new PdfExclusions(work);
        foreach (var table in tables)
        {
            var rows = table.Cells.GroupBy(cell => cell.Row).OrderBy(group => group.Key)
                .Select(group => group.OrderBy(cell => cell.Column).ToArray()).ToArray();
            var headers = new Dictionary<int, string>();
            var headerActive = false;
            for (var index = 0; index < rows.Length; index++)
            {
                var cells = rows[index];
                foreach (var cell in cells)
                    if (EmbeddedPrivateLabel(cell.Text) is { } privateLabel && EmbeddedPrivateValue(cell.Text) is { } privateValue)
                    {
                        exclusions.Add(cell with { Text = privateValue });
                        exclusions.Embedded.Add(new(privateLabel, privateValue, new(cell.Page, cell.Spans, cell.Box)));
                    }
                if (IsHeader(cells, rows, index + 1, headerActive, headers) && !cells.Any(cell => InlineCategory(cell) is not null))
                {
                    headers = cells.ToDictionary(cell => cell.Column, cell => cell.Text);
                    headerActive = true;
                    continue;
                }
                if (headerActive && (IsKnownFormPair(cells) || IsFormSection(cells) && !HeadersAgree(cells, headers) && !FitsActiveHeader(cells, headers)))
                {
                    headerActive = false;
                    headers = [];
                }
                if (!headerActive || IsLabelValueSection(cells, headers) || IsKnownFormPair(cells) || IsFormSection(cells))
                    foreach (var (source, value) in AdjacentPairs(cells))
                        if (PdfCandidates.TableLabel(source.Text).Length == 0 && (IsUnsupportedPairLabel(source.Text) || IsKnownFormLabel(source.Text)))
                        {
                            var known = IsKnownFormLabel(source.Text);
                            exclusions.Add(value, known);
                            if (known) exclusions.Embedded.Add(new(source.Text, value.Text, new(value.Page, value.Spans, value.Box)));
                        }
                if (headerActive)
                    foreach (var cell in cells)
                        if (!headers.TryGetValue(cell.Column, out var header) || PdfCandidates.TableLabel(header).Length == 0)
                        {
                            var known = header is not null && IsKnownFormLabel(header);
                            exclusions.Add(cell, known);
                            if (known) exclusions.Embedded.Add(new(header!, cell.Text, new(cell.Page, cell.Spans, cell.Box)));
                        }
            }
        }
        return exclusions;
    }

    private static bool ExcludedField((string Label, string Source, string Value, AzureCell Cell) field, PdfExclusions exclusions)
    {
        if (field.Label == "category") return false;
        if (exclusions.Matches(NormalizeSpace(field.Value), field.Cell, exact: true)) return true;
        if (exclusions.PrivateFragment(field.Label, field.Value, field.Cell)) return true;
        var embedded = EmbeddedPrivateValue(field.Value);
        if (embedded is not null && exclusions.Matches(embedded, field.Cell, exact: true)) return true;
        if (KnownPrivateFragment(field.Value, null))
        {
            var suffix = EmbeddedPrivateValue(field.Value);
            if (suffix is not null && exclusions.Matches(suffix, field.Cell, exact: true)) return true;
            if (field.Label == "property" && (field.Cell.Spans.Length == 0 && field.Cell.Box is null ||
                exclusions.Overlaps(field.Cell)))
                return true;
        }
        return exclusions.Matches(NormalizeSpace(field.Value), field.Cell, exact: false);
    }

    internal static string? EmbeddedPrivateValue(string text)
    {
        var pairs = EmbeddedPrivatePairs(text).ToArray();
        if (pairs.Length != 0) return pairs[0].Value.Length == 0 ? null : pairs[0].Value;
        var normalized = NormalizeSpace(text);
        var separator = normalized.IndexOfAny([':', '|', '\t']);
        if (separator > 0 && (IsKnownFormLabel(normalized[..separator]) || KnownLabelPrefix(normalized[..separator]) is not null))
            return normalized[(separator + 1)..].Trim() is { Length: > 0 } value ? value : null;
        var words = normalized.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        for (var index = 0; index < words.Length; index++)
        {
            var label = KnownLabelPrefix(string.Join(' ', words.Skip(index)));
            if (label is null || label.Equals("Guest", StringComparison.OrdinalIgnoreCase) &&
                index + 1 < words.Length && words[index + 1].Equals("House", StringComparison.OrdinalIgnoreCase)) continue;
            if (ValueAfter(string.Join(' ', words.Skip(index)), label) is { Length: > 0 } embeddedValue) return embeddedValue;
        }
        return null;
    }

    internal static string? EmbeddedPrivateLabel(string text)
    {
        var pairs = EmbeddedPrivatePairs(text).ToArray();
        if (pairs.Length != 0) return pairs[0].Label;
        var normalized = NormalizeSpace(text);
        if (IsKnownFormLabel(normalized)) return normalized;
        var separator = normalized.IndexOfAny([':', '|', '\t']);
        if (separator > 0 && (IsKnownFormLabel(normalized[..separator]) || KnownLabelPrefix(normalized[..separator]) is not null))
            return normalized[..separator];
        var words = normalized.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        for (var index = 0; index < words.Length; index++)
        {
            var label = KnownLabelPrefix(string.Join(' ', words.Skip(index)));
            if (label is not null && !(label.Equals("Guest", StringComparison.OrdinalIgnoreCase) &&
                index + 1 < words.Length && words[index + 1].Equals("House", StringComparison.OrdinalIgnoreCase)))
                return label;
        }
        return null;
    }

    internal static IEnumerable<(string Label, string Value)> EmbeddedPrivatePairs(string text)
    {
        var normalized = text;
        var parts = normalized.Split(['|', '\t'], StringSplitOptions.RemoveEmptyEntries);
        var trailing = "";
        if (normalized.IndexOfAny(['|', '\t']) is var initialSplit && initialSplit > 0)
        {
            var prefix = normalized[..initialSplit].Trim();
            var value = normalized[(initialSplit + 1)..].Trim();
            if (value.Length > 0 && prefix.EndsWith("Booking reference", StringComparison.OrdinalIgnoreCase))
                yield return ("Booking reference", value);
            if (value.Length > 0 && prefix.EndsWith("Guest", StringComparison.OrdinalIgnoreCase))
                yield return ("Guest", value);
        }
        foreach (var part in parts)
        {
            var words = part.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
            for (var index = 0; index < words.Length; index++)
            {
                var remaining = string.Join(' ', words.Skip(index));
                var separator = remaining.IndexOf(':');
                var rawLabel = separator > 0 ? remaining[..separator].Trim() : remaining;
                if (separator < 0 && remaining.IndexOfAny(['|', '\t']) is var delimiter && delimiter > 0 &&
                    IsKnownFormLabel(remaining[..delimiter].Trim()))
                {
                    yield return (remaining[..delimiter].Trim(), remaining[(delimiter + 1)..].Trim());
                    break;
                }
                if (remaining.StartsWith("Booking reference ", StringComparison.OrdinalIgnoreCase) &&
                    remaining["Booking reference ".Length..].All(char.IsDigit))
                {
                    yield return ("Booking reference", remaining["Booking reference ".Length..]);
                    break;
                }
                if (remaining.StartsWith("Passport number ", StringComparison.OrdinalIgnoreCase) &&
                    remaining["Passport number ".Length..].All(char.IsDigit))
                {
                    yield return ("Passport number", remaining["Passport number ".Length..]);
                    break;
                }
                if (remaining.IndexOf('-') is var dash && dash > 0 && IsReferenceLabel(remaining[..dash]) &&
                    remaining[(dash + 1)..].All(char.IsDigit))
                {
                    yield return (remaining[..dash], remaining[(dash + 1)..]);
                    break;
                }
                var label = IsKnownFormLabel(rawLabel) ? rawLabel : KnownLabelPrefix(remaining);
                if (label is null || label.Equals("Guest", StringComparison.OrdinalIgnoreCase) &&
                    index + 1 < words.Length && words[index + 1].Equals("House", StringComparison.OrdinalIgnoreCase)) continue;
                if (IsKnownFormLabel(remaining) && trailing.Length != 0)
                {
                    yield return (label, trailing);
                    trailing = "";
                }
                if (IsReferenceLabel(label) && remaining.Length > label.Length &&
                    remaining[label.Length] == '-' && remaining[(label.Length + 1)..].All(char.IsDigit))
                {
                    yield return (label, remaining[(label.Length + 1)..]);
                    break;
                }
                if (separator > 0 && rawLabel.Equals(label, StringComparison.OrdinalIgnoreCase))
                {
                    var suffix = remaining[(separator + 1)..].Trim();
                    var next = Regex.Match(suffix, @"(?:Booking reference|Booking ref|Confirmation code|Passport number|Passport|Passenger|Guest|Name|PNR)(?:\s|:)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
                    if (next.Success && next.Index > 0) suffix = suffix[..next.Index].Trim();
                    yield return (label, suffix);
                }
                else if (ValueAfter(remaining, label) is { Length: > 0 } value)
                    yield return (label, value);
                else if (IsKnownFormLabel(remaining))
                {
                    trailing = label;
                    yield return (label, "");
                }
                if (separator > 0 && remaining[(separator + 1)..].IndexOfAny([':', '|']) >= 0)
                {
                    foreach (var nested in EmbeddedPrivatePairs(remaining[(separator + 1)..]))
                        yield return nested;
                }
                break;
            }
            if (trailing.Length != 0 && !part.Trim().Equals(trailing, StringComparison.OrdinalIgnoreCase))
            {
                var value = part.Trim();
                if (value.IndexOf(':') is var colon && colon >= 0 && IsKnownFormLabel(value[..colon].Trim()))
                    value = value[(colon + 1)..].Trim();
                yield return (trailing, value);
                trailing = "";
            }
        }
    }

    private static bool OverlapsCells(AzureCell left, AzureCell right)
    {
        if (left.Spans.Length != 0 && right.Spans.Length != 0) return RangesOverlap(left.Spans, right.Spans);
        return left.Box is { } box && right.Box is { } fieldBox &&
            box.Left < fieldBox.Right && fieldBox.Left < box.Right && box.Bottom < fieldBox.Top && fieldBox.Bottom < box.Top;
    }

    private static bool SeparateCells(AzureCell left, AzureCell right)
    {
        if (left.Page == 0) return left.Spans.Length != 0 && right.Spans.Length != 0 && !RangesOverlap(left.Spans, right.Spans);
        if (left.Page != right.Page) return right.Spans.Length != 0 || right.Box is not null;
        if (left.Spans.Length != 0 && right.Spans.Length != 0) return !RangesOverlap(left.Spans, right.Spans);
        if (left.Box is { } box && right.Box is { } fieldBox)
            return box.Left >= fieldBox.Right || fieldBox.Left >= box.Right || box.Bottom >= fieldBox.Top || fieldBox.Bottom >= box.Top;
        return false;
    }

    private static void ValidateInsertionOrder(List<(int Anchor, int Span, double Top, int Order, string Text, PdfPlacement Placement)> inserted, int length)
    {
        foreach (var group in inserted.GroupBy(item => item.Anchor < 0 || item.Anchor >= length ? -1 : item.Anchor))
            if (group.Any(item => item.Span != int.MaxValue) &&
                group.Any(item => item.Span == int.MaxValue && item.Top != double.MinValue) ||
                group.Any(item => item.Span != int.MaxValue || item.Top != double.MinValue) &&
                group.Any(item => item.Span == int.MaxValue && item.Top == double.MinValue))
                throw UnsupportedLayout();
    }

    private static void ValidateSplitBookings(List<AzureTable> tables, Dictionary<int, PlacedLine[]> layouts, PdfLayoutWork work)
    {
        var boundaries = TableCategories(tables);
        var byPage = boundaries.GroupBy(item => item.Cell.Page).ToDictionary(group => group.Key, group => group.ToArray());
        var effective = new Dictionary<AzureCell, AzureCell>();
        var predecessors = new Dictionary<AzureTable, Dictionary<(int Page, int Row, int Column), AzureCell>>();
        foreach (var table in tables)
            predecessors[table] = table.Cells.Where(cell => PdfCandidates.TableLabel(cell.Text) == "category")
                .GroupBy(cell => (cell.Page, cell.Row, cell.Column + cell.ColumnSpan))
                .ToDictionary(group => group.Key, group => group.First());
        foreach (var item in boundaries)
        {
            work.Charge(1);
            effective[item.Cell] = EffectiveBoundary(predecessors[tables[item.Table]], item.Cell);
        }
        var tableIndex = -1;
        foreach (var table in tables)
        {
            tableIndex++;
            var rows = table.Cells.Where(cell => cell.Page > 0).GroupBy(cell => cell.Row).OrderBy(group => group.Key)
                .Select(group => group.OrderBy(cell => cell.Column).ToArray()).ToArray();
            var headers = new Dictionary<int, string>();
            var headerActive = false;
            var carried = new Dictionary<int, AzureCell>();
            for (var index = 0; index < rows.Length; index++)
            {
                work.Charge(1);
                var cells = rows[index];
                foreach (var expired in carried.Where(item => !CoversRow(item.Value, cells[0].Row)).Select(item => item.Key).ToArray())
                    carried.Remove(expired);
                var visible = carried.Values.Concat(cells).GroupBy(cell => cell.Column).Select(column => column.Last()).OrderBy(cell => cell.Column).ToArray();
                if (IsHeader(cells, rows, index + 1, headerActive, headers) && !cells.Any(cell => InlineCategory(cell) is not null))
                {
                    headers = cells.ToDictionary(cell => cell.Column, cell => cell.Text);
                    headerActive = true;
                    continue;
                }
                foreach (var cell in cells)
                    if (cell.RowSpan > 1) carried[cell.Column] = cell;
                if (headerActive && (IsKnownFormPair(cells) || IsFormSection(cells) && !HeadersAgree(cells, headers) && !FitsActiveHeader(cells, headers)))
                {
                    headerActive = false;
                    headers = [];
                }
                var labelValues = IsLabelValueSection(cells, headerActive ? headers : []);
                var mapped = headerActive && !labelValues;
                RejectOverlongCategory(LabeledCells(mapped ? visible : cells, headers, mapped));
                var fields = LabeledCells(mapped ? visible : cells, headers, mapped)
                    .Where(field => field.Label.Length != 0 && field.Cell.Text.Length is > 0 and <= 180).ToArray();
                var categories = fields.Where(field => field.Label == "category").Select(field => field.Cell).ToArray();
                var values = fields.Where(field => field.Label != "category").Select(field => field.Cell).ToArray();
                if (categories.Length == 0)
                {
                    foreach (var page in values.GroupBy(value => value.Page))
                    {
                        var pageValues = page.ToArray();
                        if (pageValues.Length > 1 && layouts.TryGetValue(page.Key, out var layout))
                            RejectRowBoundaries(fields.Where(field => field.Cell.Page == page.Key)
                                .Select(field => (field.Label, "", field.Cell.Text, field.Cell)).ToList(), cells, layout, page.Key, work);
                        foreach (var (_, boundary) in byPage.GetValueOrDefault(page.Key, []).Where(item => !pageValues.Contains(item.Cell)))
                        {
                            work.Charge(1 + pageValues.Length);
                            if (pageValues.Any(value => OverlapsCells(boundary, value))) throw UnsupportedLayout();
                            for (var left = 0; left < pageValues.Length; left++)
                                for (var right = left + 1; right < pageValues.Length; right++)
                                {
                                    work.Charge(1);
                                    if (CellSeparates(pageValues[left], pageValues[right], boundary)) throw UnsupportedLayout();
                                }
                        }
                    }
                    RejectTableRowBoundaries(tableIndex, cells, values, byPage, effective, work);
                    RejectCrossPagePairBoundaries(cells, layouts, byPage, work);
                    continue;
                }
                if (values.Length == 0) continue;
                if (categories.Length != 1)
                {
                    if (categories.Select(cell => cell.Page).Concat(values.Select(cell => cell.Page)).Distinct().Count() != 1)
                        throw UnsupportedLayout();
                    var segmentPage = categories[0].Page;
                    var all = fields.Where(field => field.Cell.Page == segmentPage).OrderBy(field => field.Cell.Column).ToArray();
                    var currentCategory = 0;
                    layouts.TryGetValue(segmentPage, out var segmentLayout);
                    for (var segment = 0; segment < all.Length; segment++)
                    {
                        if (all[segment].Label == "category") { currentCategory = segment; continue; }
                        if (currentCategory == 0 && all[0].Label != "category") throw UnsupportedLayout();
                        var segmentCategory = all[currentCategory].Cell;
                        var segmentValue = all[segment].Cell;
                        foreach (var (_, boundary) in byPage.GetValueOrDefault(segmentPage, []).Where(item =>
                            item.Table != tableIndex || !ReferenceEquals(item.Cell, segmentCategory)))
                        {
                            work.Charge(1);
                            if (OverlapsCells(boundary, segmentValue)) throw UnsupportedLayout();
                            if (Comparable(segmentCategory, segmentValue) && Comparable(effective[boundary], segmentValue) &&
                                (PlacedBefore(segmentCategory, effective[boundary]) && PlacedBefore(effective[boundary], segmentValue) ||
                                 PlacedBefore(segmentValue, effective[boundary]) && PlacedBefore(effective[boundary], segmentCategory)))
                                throw UnsupportedLayout();
                        }
                        if (segmentLayout is not null && Comparable(segmentCategory, segmentValue))
                            foreach (var line in segmentLayout)
                                if (IsCategoryBoundary(line.Text) && Separates(segmentCategory, segmentValue, line)) throw UnsupportedLayout();
                    }
                    continue;
                }
                var category = categories[0];
                if (values.Any(value => value.Page < category.Page)) throw UnsupportedLayout();
                if (!values.Any(value => value.Page > category.Page))
                {
                    if (layouts.TryGetValue(category.Page, out var samePage))
                    {
                        var categoryAnchor = CategoryAnchor(category, samePage);
                        foreach (var value in values.Where(value => value.Page == category.Page))
                        {
                            var valueAnchor = ValueAnchor(value, samePage);
                            if (categoryAnchor >= 0 && valueAnchor >= 0)
                            {
                                var start = Math.Min(categoryAnchor, valueAnchor);
                                var end = Math.Max(categoryAnchor, valueAnchor);
                                if (CategoryLines(samePage).Any(line => line.Index > start && line.Index < end))
                                    throw UnsupportedLayout();
                            }
                            if (categoryAnchor < 0 && CategoryLines(samePage).Any(line =>
                                (PlacedBefore(category, samePage[line.Index]) && PlacedBefore(samePage[line.Index], value) ||
                                 PlacedBefore(value, samePage[line.Index]) && PlacedBefore(samePage[line.Index], category))))
                                throw UnsupportedLayout();
                        }
                        foreach (var (otherTable, boundary) in byPage.GetValueOrDefault(category.Page, []).Where(item => item.Table != tableIndex || !ReferenceEquals(item.Cell, category)))
                            foreach (var value in values.Where(value => value.Page == category.Page))
                            {
                                if (OverlapsCells(boundary, value)) throw UnsupportedLayout();
                                work.Charge(1);
                                var effectiveCell = effective[boundary];
                                if (Comparable(effectiveCell, value) && Comparable(category, value) &&
                                    (PlacedBefore(category, effectiveCell) && PlacedBefore(effectiveCell, value) || PlacedBefore(value, effectiveCell) && PlacedBefore(effectiveCell, category)))
                                    throw UnsupportedLayout();
                            }
                    }
                    continue;
                }
                for (var later = index + 1; later < rows.Length; later++)
                {
                    work.Charge(rows[later].Length);
                    if (rows[later].Any(cell => cell.Page == category.Page &&
                        headerActive && headers.TryGetValue(cell.Column, out var header) && PdfCandidates.TableLabel(header) == "category"))
                        throw UnsupportedLayout();
                    if (AdjacentPairs(rows[later]).Any(pair => PdfCandidates.TableLabel(pair.Source.Text) == "category" &&
                        pair.Value.Page == category.Page && ReferenceEquals(pair.Value, category)))
                        throw UnsupportedLayout();
                }
                var source = layouts.GetValueOrDefault(category.Page);
                var sourceAnchor = source is null ? -1 : CategoryAnchor(category, source);
                if (source is not null && sourceAnchor < 0 && CategoryLines(source).Any(line => SameCategory(line.Value, category.Text)))
                    throw UnsupportedLayout();
                foreach (var value in values.Where(value => value.Page > category.Page))
                {
                    for (var page = category.Page; page <= value.Page; page++)
                    {
                        if (!layouts.TryGetValue(page, out var lines)) continue;
                        var start = page == category.Page ? sourceAnchor + 1 : 0;
                        var target = page == value.Page ? ValueAnchor(value, lines) : -1;
                        var end = target >= 0 ? target : lines.Length;
                        foreach (var boundary in CategoryLines(lines))
                        {
                            if (boundary.Index < start || boundary.Index > end) continue;
                            if (page == category.Page && boundary.Index == sourceAnchor) continue;
                            if (BareCategoryHeader(lines[boundary.Index].Text) && !PdfCandidates.IsCategoryValue(boundary.Value) &&
                                headers.Values.Any(header => header.Trim().Equals(lines[boundary.Index].Text.Trim(), StringComparison.OrdinalIgnoreCase)))
                                continue;
                            throw UnsupportedLayout();
                        }
                        foreach (var (otherTable, boundary) in byPage.GetValueOrDefault(page, []).Where(item => item.Table != tableIndex || !ReferenceEquals(item.Cell, category)))
                        {
                            work.Charge(1);
                            if (page == value.Page && OverlapsCells(boundary, value)) throw UnsupportedLayout();
                            var position = CategoryAnchor(boundary, lines);
                            work.Charge(1);
                            var effectiveCell = effective[boundary];
                            var labelAnchor = AnchorOf(effectiveCell, lines, page);
                            if (effectiveCell != boundary && labelAnchor >= 0 && (position < 0 || labelAnchor < position)) position = labelAnchor;
                            if (position >= 0)
                            {
                                if (page == category.Page && position >= start || page == value.Page && position <= end ||
                                    page > category.Page && page < value.Page)
                                    throw UnsupportedLayout();
                            }
                            else if (page == category.Page && (otherTable > tableIndex || otherTable == tableIndex && boundary.Row > category.Row) ||
                                page > category.Page && page < value.Page)
                                throw UnsupportedLayout();
                            else if (page == value.Page &&
                                (!Comparable(boundary, value) || PlacedBefore(effective[boundary], value)))
                                throw UnsupportedLayout();
                        }
                    }
                }
            }
        }
    }

    private static List<(int Table, AzureCell Cell)> TableCategories(List<AzureTable> tables)
    {
        var result = new List<(int Table, AzureCell Cell)>();
        for (var index = 0; index < tables.Count; index++)
        {
            var rows = tables[index].Cells.Where(cell => cell.Page > 0).GroupBy(cell => cell.Row).OrderBy(group => group.Key)
                .Select(group => group.OrderBy(cell => cell.Column).ToArray()).ToArray();
            var headers = new Dictionary<int, string>();
            var active = false;
            for (var row = 0; row < rows.Length; row++)
            {
                var cells = rows[row];
                if (IsHeader(cells, rows, row + 1, active, headers) && !cells.Any(cell => InlineCategory(cell) is not null))
                {
                    headers = cells.ToDictionary(cell => cell.Column, cell => cell.Text);
                    active = true;
                    continue;
                }
                if (active && (IsKnownFormPair(cells) || IsFormSection(cells) && !HeadersAgree(cells, headers) && !FitsActiveHeader(cells, headers)))
                {
                    active = false;
                    headers = [];
                }
                var form = IsLabelValueSection(cells, active ? headers : []);
                foreach (var cell in cells)
                    if (InlineCategory(cell) is not null || ClosingCategory(cell) &&
                        (cell.Text.IndexOfAny([':', '|', '\t']) >= 0 || UnpairedCategory(cell, cells))) result.Add((index, cell));
                if (active && !form)
                {
                    foreach (var cell in cells)
                        if (headers.TryGetValue(cell.Column, out var header) && PdfCandidates.TableLabel(header) == "category" && cell.Text.Length <= 180)
                            result.Add((index, cell));
                }
                else
                    foreach (var (source, value) in AdjacentPairs(cells))
                        if (PdfCandidates.TableLabel(source.Text) == "category" && value.Text.Length <= 180)
                            result.Add((index, value));
            }
        }
        return result;
    }

    private static int CategoryAnchor(AzureCell category, PlacedLine[] layout)
    {
        var positioned = AnchorOf(category, layout, category.Page);
        if (positioned >= 0) return positioned;
        var matches = CategoryLines(layout).Where(line => SameCategory(line.Value, category.Text)).ToArray();
        if (matches.Length == 1 && category.Spans.Length == 0 && category.Box is null) return matches[0].Index;
        return -1;
    }

    private static string? InlineCategory(AzureCell cell)
    {
        if (!IsCategoryBoundary(cell.Text)) return null;
        var value = LineValue(cell.Text);
        if (value is { Length: > 180 }) throw UnsupportedLayout();
        return value is { Length: > 0 } ? value : null;
    }

    private static bool ClosingCategory(AzureCell cell) => PdfCandidates.TableLabel(cell.Text) == "category" ||
        IsCategoryBoundary(cell.Text) && LineValue(cell.Text) is null;

    private static bool UnpairedCategory(AzureCell cell, AzureCell[] cells)
    {
        if (PdfCandidates.TableLabel(cell.Text) != "category" || cell.Text.IndexOfAny([':', '|', '\t']) >= 0) return false;
        var adjacent = cells.FirstOrDefault(item => item.Column == cell.Column + cell.ColumnSpan);
        return adjacent is null || adjacent.Text.Length != 0 && (PdfCandidates.TableLabel(adjacent.Text).Length != 0 ||
            IsKnownFormLabel(adjacent.Text)) && !IsCategoryValue(adjacent.Text);
    }

    private static void RejectTableRowBoundaries(int tableIndex, AzureCell[] cells, AzureCell[] values, Dictionary<int, (int Table, AzureCell Cell)[]> boundaries,
        Dictionary<AzureCell, AzureCell> effective, PdfLayoutWork work)
    {
        var precedingLabels = cells.Where(cell => PdfCandidates.TableLabel(cell.Text).Length != 0 || IsKnownFormLabel(cell.Text))
            .GroupBy(cell => (cell.Page, cell.Column + cell.ColumnSpan)).ToDictionary(group => group.Key, group => group.ToArray());
        foreach (var value in values)
        {
            work.Charge(1);
            var preceding = precedingLabels.GetValueOrDefault((value.Page, value.Column), []);
            foreach (var start in preceding.Concat([value]))
                foreach (var other in values.Where(item => item.Page == value.Page))
                    foreach (var (table, boundary) in boundaries.GetValueOrDefault(value.Page, []).Where(item => !ReferenceEquals(item.Cell, value) && !ReferenceEquals(item.Cell, start)))
                    {
                        work.Charge(1);
                        var effectiveCell = effective[boundary];
                        if (Comparable(start, other) && Comparable(effectiveCell, other) &&
                            (PlacedBefore(start, effectiveCell) && PlacedBefore(effectiveCell, other) || PlacedBefore(other, effectiveCell) && PlacedBefore(effectiveCell, start)))
                            throw UnsupportedLayout();
                    }
        }
    }

    private static void RejectCrossPagePairBoundaries(AzureCell[] cells, Dictionary<int, PlacedLine[]> layouts, Dictionary<int, (int Table, AzureCell Cell)[]> boundaries, PdfLayoutWork work)
    {
        foreach (var (source, value) in AdjacentPairs(cells))
        {
            if (PdfCandidates.TableLabel(source.Text) is "" or "category" || source.Page == 0 || value.Page == 0 || source.Page >= value.Page) continue;
            for (var page = source.Page; page <= value.Page; page++)
            {
                work.Charge(1);
                if (layouts.TryGetValue(page, out var lines))
                {
                    var start = page == source.Page ? AnchorOf(source, lines, page) : -1;
                    var end = page == value.Page ? ValueAnchor(value, lines) : -1;
                    if (page == source.Page && start < 0) start = ValueAnchor(source, lines);
                    if (page == source.Page && start < 0 && (source.Spans.Length != 0 || source.Box is not null)) start = 0;
                    for (var index = 0; index < lines.Length; index++)
                    {
                        work.Charge(1);
                        if (IsCategoryBoundary(lines[index].Text) && (start < 0 || index > start) && (end < 0 || index < end))
                            throw UnsupportedLayout();
                    }
                }
                foreach (var (_, boundary) in boundaries.GetValueOrDefault(page, []))
                {
                    work.Charge(1);
                    if (ReferenceEquals(boundary, source) || ReferenceEquals(boundary, value)) continue;
                    if (CrossesPair(source, value, boundary, page)) throw UnsupportedLayout();
                }
            }
        }
    }

    private static bool CrossesPair(AzureCell source, AzureCell value, AzureCell boundary, int page)
    {
        if (page > source.Page && page < value.Page) return true;
        if (boundary.Spans.Length == 0 && boundary.Box is null)
            return page == value.Page && value.Spans.Length == 0 && value.Box is null;
        if (page == value.Page)
        {
            if (value.Spans.Length != 0 && boundary.Spans.Length != 0) return boundary.Spans[0].Start < value.Spans[0].Start;
            if (value.Box is { } valueBox && boundary.Box is { } box) return box.Top > valueBox.Top;
        }
        if (page == source.Page)
        {
            if (source.Spans.Length != 0 && boundary.Spans.Length != 0) return boundary.Spans[0].Start > source.Spans[0].Start;
            if (source.Box is { } sourceBox && boundary.Box is { } box) return sourceBox.Top > box.Top;
        }
        return false;
    }

    private static bool PlacedBefore(AzureCell cell, PlacedLine line)
    {
        if (cell.Spans.Length != 0 && line.Spans.Length != 0) return cell.Spans[0].Start < line.Spans[0].Start;
        if (cell.Box is { } box && line.Box is { } lineBox) return box.Top > lineBox.Top;
        return false;
    }

    private static bool PlacedBefore(PlacedLine line, AzureCell cell)
    {
        if (line.Spans.Length != 0 && cell.Spans.Length != 0) return line.Spans[0].Start < cell.Spans[0].Start;
        if (line.Box is { } box && cell.Box is { } cellBox) return box.Top > cellBox.Top;
        return false;
    }

    private static IEnumerable<(int Index, string Value)> CategoryLines(PlacedLine[] layout)
    {
        for (var index = 0; index < layout.Length; index++)
        {
            var text = layout[index].Text.Trim();
            var separator = text.IndexOfAny([':', '|', '\t']);
            if (separator > 0 && PdfCandidates.TableLabel(text[..separator]) == "category")
            {
                var value = text[(separator + 1)..].Trim();
                if (value.Length == 0 && index + 1 < layout.Length) value = layout[index + 1].Text.Trim();
                yield return (index, value);
            }
            else if (PdfCandidates.TableLabel(text) == "category" && index + 1 < layout.Length)
            {
                var value = layout[index + 1].Text.Trim();
                if (value.Length is > 0 and <= 180 && (PdfCandidates.TableLabel(value).Length == 0 || IsCategoryValue(value)))
                    yield return (index, value);
                else if (value.Length == 0 || PdfCandidates.TableLabel(value).Length != 0 || IsKnownFormLabel(value))
                    yield return (index, "");
            }
            else if (PdfCandidates.TableLabel(text) == "category") yield return (index, "");
        }
    }

    private static int ValueAnchor(AzureCell value, PlacedLine[] layout, PdfLayoutWork? work = null)
    {
        var positioned = AnchorOf(value, layout, value.Page, work);
        if (positioned >= 0) return positioned;
        if (value.Spans.Length == 0 && value.Box is null)
        {
            work?.Charge(layout.Length);
            var matches = layout.Select((line, index) => (line, index))
                .Where(item => item.line.Text.Trim().Equals(value.Text, StringComparison.OrdinalIgnoreCase) ||
                    LineValue(item.line.Text) is { } raw && raw.Equals(value.Text, StringComparison.OrdinalIgnoreCase) &&
                    PdfCandidates.TableLabel(LineLabel(item.line.Text)).Length != 0).ToArray();
            if (matches.Length == 1) return matches[0].index;
        }
        if (value.Spans.Length != 0 && layout.Any(line => line.Spans.Length != 0))
        {
            var following = FirstAt(layout, line => line.Spans.Length != 0 && line.Spans[0].Start >= value.Spans[0].Start, work);
            return following >= 0 ? following : layout.Length;
        }
        if (value.Box is { } box && layout.Any(line => line.Box is not null))
        {
            var following = FirstAt(layout, line => line.Box is { } lineBox && lineBox.Top <= box.Top, work);
            return following >= 0 ? following : layout.Length;
        }
        return -1;
    }

    private static void AddLimited(List<string> values, string text)
    {
        if (values.Count >= 400) throw new PdfImportException("pdf_too_complex", "The PDF text exceeds the safe extraction limit.");
        values.Add(text);
    }

    private static List<AzureTable> ReadTables(JsonElement analysis)
    {
        var result = new List<AzureTable>();
        if (!analysis.TryGetProperty("tables", out var tables)) return result;
        if (tables.ValueKind != JsonValueKind.Array) throw InvalidTable();
        if (tables.GetArrayLength() > PdfImportPolicy.MaxCandidates) throw new PdfImportException("pdf_too_complex", "The PDF text exceeds the safe extraction limit.");
        var preliminary = new Dictionary<int, int>();
        var preliminaryCells = 0;
        if (analysis.TryGetProperty("pages", out var pageList) && pageList.ValueKind == JsonValueKind.Array)
            foreach (var page in pageList.EnumerateArray())
                if (page.ValueKind == JsonValueKind.Object && page.TryGetProperty("pageNumber", out var number) &&
                    number.TryGetInt32(out var pageNumber) && pageNumber is >= 1 and <= PdfImportPolicy.MaxPages)
                    preliminary.TryAdd(pageNumber, 0);
        foreach (var table in tables.EnumerateArray())
        {
            if (!table.TryGetProperty("cells", out var cells) || cells.ValueKind != JsonValueKind.Array) throw InvalidTable();
            var tablePages = Regions(table);
            foreach (var cell in cells.EnumerateArray())
            {
                if (++preliminaryCells > 10_000) throw new PdfImportException("pdf_too_complex", "The PDF text exceeds the safe extraction limit.");
                var cellPages = Regions(cell);
                var pages = cellPages.Length == 0 ? tablePages.Length == 1 ? tablePages : [] : cellPages;
                if (pages.Length == 0) continue;
                preliminary[pages[0]] = preliminary.GetValueOrDefault(pages[0]) + 1;
            }
        }
        if (preliminary.Values.Any(count => count > 400) || preliminaryCells > 400 * Math.Max(1, preliminary.Count))
            throw new PdfImportException("pdf_too_complex", "The PDF text exceeds the safe extraction limit.");
        var cellCount = 0;
        var onPage = new Dictionary<int, int>();
        foreach (var table in tables.EnumerateArray())
        {
            if (!table.TryGetProperty("cells", out var cells) || cells.ValueKind != JsonValueKind.Array) throw InvalidTable();
            var parsed = new AzureTable();
            var tablePages = Regions(table);
            foreach (var cell in cells.EnumerateArray())
            {
                if (++cellCount > 10_000) throw new PdfImportException("pdf_too_complex", "The PDF text exceeds the safe extraction limit.");
                if (!cell.TryGetProperty("rowIndex", out var row) || !row.TryGetInt32(out var rowIndex) || rowIndex < 0 ||
                    !cell.TryGetProperty("columnIndex", out var column) || !column.TryGetInt32(out var columnIndex) || columnIndex < 0 ||
                    !cell.TryGetProperty("content", out var content) || content.ValueKind != JsonValueKind.String ||
                    content.GetString() is not { } text || text.Length > 512) throw InvalidTable();
                var spans = ReadSpans(cell);
                var cellPages = Regions(cell);
                if (cellPages.Length > 1) throw UnsupportedLayout();
                var pages = cellPages.Length == 0 ? tablePages.Length == 1 ? tablePages : [] : cellPages;
                var rowSpan = 1;
                if (cell.TryGetProperty("rowSpan", out var spanned) && (!spanned.TryGetInt32(out rowSpan) || rowSpan < 1)) throw InvalidTable();
                var columnSpan = 1;
                if (cell.TryGetProperty("columnSpan", out var wide) && (!wide.TryGetInt32(out columnSpan) || columnSpan < 1 || columnIndex > int.MaxValue - columnSpan)) throw InvalidTable();
                var kind = cell.TryGetProperty("kind", out var kindValue) && kindValue.ValueKind == JsonValueKind.String ? kindValue.GetString() : null;
                if (pages.Length != 0)
                {
                    onPage[pages[0]] = onPage.GetValueOrDefault(pages[0]) + 1;
                    if (onPage[pages[0]] > 400) throw new PdfImportException("pdf_too_complex", "The PDF text exceeds the safe extraction limit.");
                }
                parsed.Cells.Add(new(pages.Length == 0 ? 0 : pages[0], rowIndex, columnIndex, rowSpan, text.Trim(), spans, ReadBox(cell, pages.Length == 0 ? 0 : pages[0]), kind, columnSpan));
            }
            foreach (var row in parsed.Cells.GroupBy(cell => cell.Row))
                RejectColumnOverlap(row.OrderBy(cell => cell.Column).ToArray());
            RejectUnrepresentableSpans(parsed);
            result.Add(parsed);
        }
        return result;
    }

    private static void ResolveTablePages(List<AzureTable> tables, Dictionary<int, PlacedLine[]> layouts, Dictionary<int, (int Start, int End)[]> pageSpans, PdfLayoutWork work)
    {
        var onPage = new Dictionary<int, int>();
        var spanIndex = new Dictionary<int, List<(int Start, int End, int Page, int PrefixEnd)>>();
        foreach (var layout in layouts)
        {
            var spans = new List<(int Start, int End, int Page)>();
            if (pageSpans.TryGetValue(layout.Key, out var ranges))
                foreach (var span in ranges) spans.Add((span.Start, span.End, layout.Key));
            foreach (var line in layout.Value)
                foreach (var span in line.Spans) spans.Add((span.Start, span.End, layout.Key));
            work.Charge(spans.Count);
            var merged = new List<(int Start, int End, int Page, int PrefixEnd)>();
            var prefixEnd = -1;
            foreach (var span in spans.OrderBy(span => span.Start))
            {
                work.Charge(1);
                if (merged.Count != 0 && span.Start < merged[^1].End)
                {
                    if (span.End > merged[^1].End) merged[^1] = (merged[^1].Start, span.End, layout.Key, merged[^1].PrefixEnd);
                }
                else merged.Add((span.Start, span.End, layout.Key, -1));
                if (merged[^1].End > prefixEnd) prefixEnd = merged[^1].End;
                merged[^1] = (merged[^1].Start, merged[^1].End, layout.Key, prefixEnd);
            }
            spanIndex[layout.Key] = merged;
        }
        foreach (var table in tables)
        {
            var rows = table.Cells.GroupBy(cell => cell.Row).OrderBy(group => group.Key)
                .Select(group => group.OrderBy(cell => cell.Column).ToArray()).ToArray();
            var headers = new Dictionary<int, string>();
            var headerActive = false;
            var categoryColumns = new HashSet<int>();
            for (var row = 0; row < rows.Length; row++)
            {
                var cells = rows[row];
                if (IsHeader(cells, rows, row + 1, headerActive, headers) && !cells.Any(cell => InlineCategory(cell) is not null))
                {
                    headers = cells.ToDictionary(cell => cell.Column, cell => cell.Text);
                    headerActive = true;
                }
                if (headerActive)
                    foreach (var header in headers.Where(header => PdfCandidates.TableLabel(header.Value) == "category"))
                        categoryColumns.Add(header.Key);
            }
            for (var index = 0; index < table.Cells.Count; index++)
            {
                var cell = table.Cells[index];
                if (cell.Page != 0 && !layouts.ContainsKey(cell.Page)) throw InvalidTable();
                if (cell.Page == 0 && (ClosingCategory(cell) || IsCategoryBoundary(cell.Text)) && cell.Spans.Length == 0) throw UnsupportedLayout();
                if (cell.Spans.Length != 0)
                {
                    var matches = new List<int>();
                    foreach (var layout in spanIndex)
                    {
                        work.Charge(1);
                        var spans = layout.Value;
                        var match = false;
                        foreach (var cellSpan in cell.Spans)
                        {
                            var low = 0;
                            var high = spans.Count;
                            while (low < high)
                            {
                                var middle = (low + high) / 2;
                                if (spans[middle].Start < cellSpan.Start) low = middle + 1;
                                else high = middle;
                            }
                            if (low > 0 && spans[low - 1].PrefixEnd > cellSpan.Start) { match = true; break; }
                            if (low < spans.Count && spans[low].Start < cellSpan.End) { match = true; break; }
                        }
                        if (match) matches.Add(layout.Key);
                    }
                    if (matches.Count != 0 && (matches.Count != 1 || cell.Page != 0 && matches[0] != cell.Page)) throw UnsupportedLayout();
                    if (cell.Page == 0)
                    {
                        if (matches.Count != 1) throw UnsupportedLayout();
                        cell = cell with { Page = matches[0] };
                        table.Cells[index] = cell;
                    }
                }
                if (cell.Page == 0 && (ClosingCategory(cell) || IsCategoryBoundary(cell.Text))) throw UnsupportedLayout();
                if (cell.Page == 0 && categoryColumns.Contains(cell.Column) &&
                    !IsColumnHeader(cell.Kind) && PdfCandidates.TableLabel(cell.Text) != "category") throw UnsupportedLayout();
                if (cell.Page == 0) continue;
                onPage[cell.Page] = onPage.GetValueOrDefault(cell.Page) + 1;
                if (onPage[cell.Page] > 400) throw new PdfImportException("pdf_too_complex", "The PDF text exceeds the safe extraction limit.");
            }
            RejectUnrepresentableSpans(table);
        }
    }

    private static void MapTable(AzureTable table, int pageNumber, PlacedLine[] layout, bool[] suppressed, bool[] claimed, List<(int Anchor, int Span, double Top, int Order, string Text, PdfPlacement Placement)> inserted, ref int order, PdfExclusions exclusions, PdfLayoutWork work)
    {
        var onPage = 0;
        foreach (var cell in table.Cells)
            if (cell.Page == pageNumber && ++onPage > 400) throw new PdfImportException("pdf_too_complex", "The PDF text exceeds the safe extraction limit.");
        var headers = new Dictionary<int, string>();
        var headerActive = false;
        AzureCell[]? pendingHeaders = null;
        var carried = new Dictionary<int, AzureCell>();
        var rows = table.Cells.Where(cell => cell.Page > 0).GroupBy(cell => cell.Row).OrderBy(group => group.Key).Select(group => group.OrderBy(cell => cell.Column).ToArray()).ToArray();
        for (var rowIndex = 0; rowIndex < rows.Length; rowIndex++)
        {
            var cells = rows[rowIndex];
            work.Charge(1 + cells.Length);
            RejectColumnOverlap(cells);
            foreach (var expired in carried.Where(item => !CoversRow(item.Value, cells[0].Row)).Select(item => item.Key).ToArray())
                carried.Remove(expired);
            var visible = carried.Values.Concat(cells).GroupBy(cell => cell.Column).Select(column => column.Last()).OrderBy(cell => cell.Column).ToArray();
            if (IsHeader(cells, rows, rowIndex + 1, headerActive, headers) && !cells.Any(cell => InlineCategory(cell) is not null))
            {
                headers = cells.ToDictionary(cell => cell.Column, cell => cell.Text);
                headerActive = true;
                pendingHeaders = pendingHeaders is null ? cells : [.. pendingHeaders, .. cells];
                SuppressHeaderLines(cells, pageNumber, layout, suppressed);
                continue;
            }
            if (cells.Length == 1 && ClosingCategory(cells[0]) && InlineCategory(cells[0]) is null &&
                cells[0].Text.IndexOfAny([':', '|', '\t']) < 0 &&
                table.BareCategoryBetween(cells[0].Row, work))
                throw UnsupportedLayout();
            foreach (var cell in cells)
                if (cell.RowSpan > 1) carried[cell.Column] = cell;
            var own = cells.Where(cell => cell.Page == pageNumber).ToArray();
            if (headerActive) RejectCategoryAfterValue(visible, headers);
            if (headerActive && (IsKnownFormPair(cells) || IsFormSection(cells) && !HeadersAgree(cells, headers) && !FitsActiveHeader(cells, headers)))
            {
                if (pendingHeaders is not null) SuppressHeaderLines(pendingHeaders, pageNumber, layout, suppressed);
                headerActive = false;
                headers = [];
                pendingHeaders = null;
            }
            if (own.Length == 0)
            {
                if (headerActive) RejectReversedCategory(LabeledCells(visible, headers, headerMapped: true));
                if (headerActive && pendingHeaders is not null && cells.Any(cell => cell.Page > pageNumber) && HasSupportedValue(cells, headers))
                {
                    SuppressHeaderLines(pendingHeaders, pageNumber, layout, suppressed);
                    pendingHeaders = null;
                }
                if (headerActive && CategoryBoundary(visible, headers, pageNumber) is { } boundary && HasSupportedValue(cells, headers))
                {
                    if (layout.Length != 0 && boundary.Cell.Spans.Length == 0 && boundary.Cell.Box is null) throw UnsupportedLayout();
                    var boundaryAnchor = PlaceAnchor([boundary], visible, layout, pageNumber, work);
                    NoteContinuation(table, cells, visible, headers, headerMapped: true);
                    RejectSplitInterval(visible, headers, true, layout, suppressed, boundaryAnchor, pageNumber);
                    RejectContinuedRow(table, cells, visible, headers, true, [boundary], layout, suppressed, boundaryAnchor, pageNumber);
                    if (pendingHeaders is not null) { SuppressHeaderLines(pendingHeaders, pageNumber, layout, suppressed); pendingHeaders = null; }
                    NoteCategories(table, [boundary]);
                    EmitFields([boundary], visible, layout, inserted, ref order, pageNumber, categoryFirst: true, work);
                }
                continue;
            }
            var labelValues = IsLabelValueSection(cells, headerActive ? headers : []);
            if (headerActive && cells.Length % 2 != 0 && AdjacentPairs(cells).Any(pair =>
                headers.Values.Any(header => header.Equals(pair.Source.Text, StringComparison.OrdinalIgnoreCase)) &&
                PdfCandidates.TableLabel(pair.Source.Text) is { Length: > 0 } label && label != "category" &&
                PdfCandidates.Supported(label, pair.Value.Text)))
                throw UnsupportedLayout();
            var headerMapped = headerActive && !labelValues;
            RejectOverlongCategory(LabeledCells(headerMapped ? visible : cells, headers, headerMapped));
            RejectReversedCategory(LabeledCells(headerMapped ? visible : cells, headers, headerMapped));
            var fields = headerMapped ? HeaderFields(own, visible, headers, pageNumber) :
                labelValues ? PairFields(cells, pageNumber) : AdjacentFields(cells, pageNumber);
            foreach (var cell in own)
                if (ClosingCategory(cell) && cell.Text.IndexOfAny([':', '|', '\t']) >= 0 && !fields.Any(field => field.Cell == cell))
                    fields.Add(("category", "Category", "[unknown]", cell));
                else if (InlineCategory(cell) is { } category)
                {
                    fields.RemoveAll(field => field.Cell == cell);
                    fields.Add(("category", "Category", category, cell));
                }
                else if (UnpairedCategory(cell, cells) && !fields.Any(field => field.Cell == cell))
                    fields.Add(("category", "Category", "[unknown]", cell));
            if (!headerMapped) RejectCategoryColumnOrder(fields, rows, rowIndex);
            fields.RemoveAll(field => ExcludedField(field, exclusions));
            if (labelValues || IsFormSection(cells) || !headerActive && HasUnsupportedPair(cells))
                SuppressUnsupportedPairs(cells, pageNumber, layout, suppressed);
            if (IsKnownFormPair(cells))
            {
                if (fields.Any(field => field.Label == "category")) throw UnsupportedLayout();
                SuppressUnsupportedPairs(cells, pageNumber, layout, suppressed);
                continue;
            }
            if (headerMapped) SuppressUnsupported(own, headers, pageNumber, layout, suppressed);
            var anchor = RowAnchor(fields, cells, layout, pageNumber, work);
            RejectPairBoundary(cells, layout, pageNumber, suppressed);
            NoteContinuation(table, cells, visible, headers, headerMapped);
            if (anchor < 0 && fields.Count != 0) anchor = PlaceAnchor(fields, cells, layout, pageNumber, work);
            if (!ShouldEmit(fields, layout, pageNumber, anchor, work))
            {
                if (headerMapped && fields.Count == 0 && pendingHeaders is not null)
                {
                    SuppressHeaderLines(pendingHeaders, pageNumber, layout, suppressed);
                    pendingHeaders = null;
                }
                if (visible.Any(cell => cell.Page != pageNumber) || table.ContinuedRows.Contains(cells[0].Row))
                {
                    RejectSplitInterval(visible, headers, headerMapped, layout, suppressed, anchor, pageNumber, work);
                    RejectContinuedRow(table, cells, visible, headers, headerMapped, fields, layout, suppressed, anchor, pageNumber, work);
                }
                if (layout.Length != 0 && anchor < 0 && fields.Any(field => field.Cell.Page == pageNumber && field.Cell.Spans.Length == 0 && field.Cell.Box is null))
                {
                    if (fields.Any(field => field.Label == "category" && field.Cell.Page == pageNumber) &&
                        (fields.All(field => field.Label == "category") ||
                         fields.Any(field => field.Label != "category" && field.Cell.Page == pageNumber && !RawAlreadyHas(field, layout)) &&
                         layout.Any(line => IsCategoryBoundary(line.Text))) &&
                        !fields.Any(field => field.Label == "category" && CategoryLines(layout).Any(line => SameCategory(line.Value, field.Value))))
                        throw UnsupportedLayout();
                    if (pendingHeaders is not null)
                    {
                        SuppressHeaderLines(pendingHeaders, pageNumber, layout, suppressed);
                        pendingHeaders = null;
                    }
                }
                continue;
            }
            var fresh = fields.Where(field => field.Cell.Page != pageNumber || AnchorOf(field.Cell, layout, pageNumber, work) >= 0 ||
                !ClaimEarlier(field, layout, claimed, anchor, work)).ToList();
            if (fresh.Count == 0) continue;
            RejectRowBoundaries(fresh, cells, layout, pageNumber, work);
            RejectSplitInterval(visible, headers, headerMapped, layout, suppressed, anchor, pageNumber, work);
            RejectContinuedRow(table, cells, visible, headers, headerMapped, fresh, layout, suppressed, anchor, pageNumber, work);
            if (pendingHeaders is not null) { SuppressHeaderLines(pendingHeaders, pageNumber, layout, suppressed); pendingHeaders = null; }
            SuppressMapped(fresh, pageNumber, layout, suppressed, work);
            if (labelValues || IsFormSection(cells)) SuppressPairSources(cells, fresh, pageNumber, layout, suppressed);
            NoteCategories(table, fresh);
            EmitFields(fresh, cells, layout, inserted, ref order, pageNumber, headerActive && !labelValues, work);
        }
    }

    private static bool ShouldEmit(List<(string Label, string Source, string Value, AzureCell Cell)> fields, PlacedLine[] layout, int pageNumber, int anchor, PdfLayoutWork? work = null)
    {
        var pageFields = fields.Where(field => field.Cell.Page == pageNumber).ToArray();
        if (pageFields.Length == 0) return false;
        if (layout.Length == 0 || anchor >= 0) return true;
        if (pageFields.Any(field => AnchorOf(field.Cell, layout, pageNumber, work) >= 0)) return true;
        var placed = pageFields.Where(field => field.Cell.Spans.Length != 0 || field.Cell.Box is not null).ToArray();
        if (placed.Length == 0) return false;
        if (layout.Any(line => line.Spans.Length != 0 || line.Box is not null)) return true;
        return placed.Any(field => !RawAlreadyHas(field, layout, work));
    }

    private static int PlaceAnchor(List<(string Label, string Source, string Value, AzureCell Cell)> fields, AzureCell[] cells, PlacedLine[] layout, int pageNumber, PdfLayoutWork? work = null)
    {
        var anchor = RowAnchor(fields, cells, layout, pageNumber, work);
        if (anchor >= 0 || layout.Length == 0) return anchor;
        var span = EarliestSpan(fields, cells, pageNumber);
        if (span is int spanStart && layout.Any(line => line.Spans.Length != 0))
        {
            var placed = FirstAt(layout, line => line.Spans.Length != 0 && line.Spans[0].Start >= spanStart, work);
            if (placed >= 0) return PlacedAnchor(layout, placed, span: true);
            return PlacedAnchor(layout, layout.Length, span: true, eof: true);
        }
        var top = EarliestTop(fields, cells, pageNumber);
        if (top is double fieldTop)
        {
            var placed = FirstAt(layout, line => line.Box is { } box && box.Top <= fieldTop, work);
            if (placed >= 0) return PlacedAnchor(layout, placed, span: false);
            return layout.Any(line => line.Box is not null) ? PlacedAnchor(layout, layout.Length, span: false, eof: true) : -1;
        }
        return -1;
    }

    private static int FirstAt(PlacedLine[] layout, Func<PlacedLine, bool> match, PdfLayoutWork? work = null)
    {
        for (var index = 0; index < layout.Length; index++)
        {
            work?.Charge(1);
            if (match(layout[index])) return index;
        }
        return -1;
    }

    private static int PlacedAnchor(PlacedLine[] layout, int anchor, bool span, bool eof = false)
    {
        var categories = 0;
        var unpositioned = 0;
        for (var index = 0; index < anchor; index++)
        {
            if (!IsCategoryBoundary(layout[index].Text)) continue;
            categories++;
            var positioned = span ? layout[index].Spans.Length != 0 : layout[index].Box is not null;
            if (positioned) continue;
            unpositioned++;
            if (!eof) throw UnsupportedLayout();
        }
        if (eof && unpositioned > 0 && categories > 1) throw UnsupportedLayout();
        return anchor;
    }

    private static void NoteContinuation(AzureTable table, AzureCell[] cells, AzureCell[] visible, Dictionary<int, string> headers, bool headerMapped)
    {
        var source = SourceCategory(cells, visible, headers, headerMapped);
        if (source is null || !cells.Concat(visible).Any(cell => cell.Page > source.Page)) return;
        table.NoteSource(cells[0].Row, source);
    }

    private static void NoteCategories(AzureTable table, IEnumerable<(string Label, string Source, string Value, AzureCell Cell)> fields)
    {
        foreach (var field in fields)
            if (field.Label == "category" && field.Value.Length != 0) table.Occurrence(field.Cell);
    }

    private static AzureCell? SourceCategory(AzureCell[] cells, AzureCell[] visible, Dictionary<int, string> headers, bool headerMapped)
    {
        var scope = headerMapped ? visible : cells;
        var listed = LabeledCells(scope, headers, headerMapped)
            .Where(field => field.Label == "category" && field.Cell.Text.Length != 0)
            .Select(field => field.Cell)
            .ToArray();
        return listed.LastOrDefault();
    }

    private static void RejectContinuedRow(AzureTable table, AzureCell[] cells, AzureCell[] visible, Dictionary<int, string> headers, bool headerMapped, List<(string Label, string Source, string Value, AzureCell Cell)> fields, PlacedLine[] layout, bool[] suppressed, int anchor, int pageNumber, PdfLayoutWork? work = null)
    {
        var earlier = cells.Any(cell => cell.Page < pageNumber) || visible.Any(cell => cell.Page < pageNumber);
        if (!earlier || !cells.Any(cell => cell.Page == pageNumber)) return;
        if (table.HasInterveningOccurrence(cells[0].Row)) throw UnsupportedLayout();
        var placement = fields.Count == 0 ? anchor : PlaceAnchor(fields, cells, layout, pageNumber, work);
        RejectValueInterval(layout, suppressed, placement, cells.Where(cell => cell.Page == pageNumber).ToArray(), SourceCategory(cells, visible, headers, headerMapped), pageNumber);
    }

    private static void RejectValueInterval(PlacedLine[] layout, bool[] suppressed, int placement, AzureCell[] valueCells, AzureCell? source, int pageNumber)
    {
        if (layout.Length == 0) return;
        for (var index = 0; index < layout.Length; index++)
        {
            if (suppressed[index] || !IsCategoryBoundary(layout[index].Text)) continue;
            if (source is not null && source.Page == pageNumber && Overlaps(source, layout[index])) continue;
            var overlapsValue = valueCells.Any(cell => Overlaps(cell, layout[index]));
            var beforeValue = placement < 0 || placement >= layout.Length || index <= placement;
            if (overlapsValue || beforeValue) throw UnsupportedLayout();
        }
    }

    private static void RejectSplitInterval(AzureCell[] visible, Dictionary<int, string> headers, bool headerMapped, PlacedLine[] layout, bool[] suppressed, int anchor, int pageNumber, PdfLayoutWork? work = null)
    {
        if (!visible.Any(cell => cell.Page != pageNumber)) return;
        var categories = LabeledCells(visible, headers, headerMapped).Where(field => field.Label == "category" && field.Cell.Text.Length != 0).ToArray();
        if (categories.Any(field => field.Cell.Page != pageNumber))
            RejectValueInterval(layout, suppressed, anchor, visible.Where(cell => cell.Page == pageNumber).ToArray(), categories.FirstOrDefault(field => field.Cell.Page == pageNumber).Cell, pageNumber);
        foreach (var category in categories)
        {
            if (category.Cell.Page != pageNumber || visible.All(cell => cell.Page <= pageNumber)) continue;
            var categoryAnchor = AnchorOf(category.Cell, layout, pageNumber, work);
            if (layout.Length != 0 && categoryAnchor < 0 && category.Cell.Spans.Length == 0 && category.Cell.Box is null) throw UnsupportedLayout();
            var start = categoryAnchor < 0 ? 0 : categoryAnchor + 1;
            for (var index = start; index < layout.Length; index++)
                if (!suppressed[index] && IsCategoryBoundary(layout[index].Text)) throw UnsupportedLayout();
        }
    }

    private static int? EarliestSpan(List<(string Label, string Source, string Value, AzureCell Cell)> fields, AzureCell[] cells, int pageNumber)
    {
        int? start = null;
        void Consider(AzureCell cell)
        {
            if (cell.Page != pageNumber || cell.Spans.Length == 0) return;
            if (start is null || cell.Spans[0].Start < start) start = cell.Spans[0].Start;
        }
        foreach (var field in fields)
        {
            Consider(field.Cell);
            foreach (var cell in cells)
                if (cell.Column + cell.ColumnSpan == field.Cell.Column && PdfCandidates.TableLabel(cell.Text) == field.Label) Consider(cell);
        }
        return start;
    }

    private static double? EarliestTop(List<(string Label, string Source, string Value, AzureCell Cell)> fields, AzureCell[] cells, int pageNumber)
    {
        double? top = null;
        void Consider(AzureCell cell)
        {
            if (cell.Page != pageNumber || cell.Box is not { } box) return;
            if (top is null || box.Top > top) top = box.Top;
        }
        foreach (var field in fields)
        {
            Consider(field.Cell);
            foreach (var cell in cells)
                if (cell.Column + cell.ColumnSpan == field.Cell.Column && PdfCandidates.TableLabel(cell.Text) == field.Label) Consider(cell);
        }
        return top;
    }

    private static void RejectCategoryAfterValue(AzureCell[] visible, Dictionary<int, string> headers) =>
        RejectReversedCategory(LabeledCells(visible, headers, headerMapped: true));

    private static void RejectReversedCategory(IEnumerable<(string Label, AzureCell Cell)> fields)
    {
        var listed = fields.Where(field => field.Label.Length != 0 && field.Cell.Text.Length != 0).ToArray();
        var categories = listed.Where(field => field.Label == "category").ToArray();
        if (categories.Length == 0) return;
        foreach (var field in listed)
        {
            if (field.Label == "category") continue;
            if (categories.Any(category => Before(field.Cell, category.Cell))) throw UnsupportedLayout();
        }
    }

    private static void RejectOverlongCategory(IEnumerable<(string Label, AzureCell Cell)> fields)
    {
        if (fields.Any(field => field.Label == "category" && field.Cell.Text.Length > 180)) throw UnsupportedLayout();
    }

    private static bool Before(AzureCell value, AzureCell category)
    {
        if (value.Page != category.Page) return value.Page < category.Page;
        if (value.Row == category.Row) return false;
        if (value.Spans.Length != 0 && category.Spans.Length != 0) return value.Spans[0].Start < category.Spans[0].Start;
        if (value.Box is { } left && category.Box is { } right && left.Top != right.Top) return left.Top > right.Top;
        return value.Row < category.Row;
    }

    private static bool PlacedBefore(AzureCell left, AzureCell right)
    {
        if (left.Spans.Length != 0 && right.Spans.Length != 0) return left.Spans[0].Start < right.Spans[0].Start;
        if (left.Box is { } leftBox && right.Box is { } rightBox) return leftBox.Top > rightBox.Top;
        return false;
    }

    private static AzureCell EffectiveBoundary(Dictionary<(int Page, int Row, int Column), AzureCell> predecessors, AzureCell boundary)
    {
        predecessors.TryGetValue((boundary.Page, boundary.Row, boundary.Column), out var label);
        return label is not null && (label.Spans.Length != 0 || label.Box is not null) && PlacedBefore(label, boundary) ? label : boundary;
    }

    private static bool Comparable(AzureCell left, AzureCell right) =>
        left.Spans.Length != 0 && right.Spans.Length != 0 || left.Box is not null && right.Box is not null;

    private static IEnumerable<(string Label, AzureCell Cell)> LabeledCells(AzureCell[] cells, Dictionary<int, string> headers, bool headerMapped)
    {
        foreach (var cell in cells)
            if (InlineCategory(cell) is not null)
                yield return ("category", cell);
        if (headerMapped)
        {
            foreach (var cell in cells)
            if (InlineCategory(cell) is null && headers.TryGetValue(cell.Column, out var source) && PdfCandidates.TableLabel(source) is { Length: > 0 } label)
                    yield return (label, cell);
            yield break;
        }
        foreach (var (source, value) in AdjacentPairs(cells))
        {
            var label = PdfCandidates.TableLabel(source.Text);
            if (label.Length != 0 && value.Text.Length != 0 && InlineCategory(value) is null) yield return (label, value);
        }
    }

    private static bool SameCategory(string left, string right)
    {
        string Normalize(string value) => value.Trim().ToLowerInvariant() switch { "hotel" => "lodging", "ground transport" => "ground", var category => category };
        return Normalize(left) == Normalize(right);
    }

    private static int RowAnchor(List<(string Label, string Source, string Value, AzureCell Cell)> fields, AzureCell[] cells, PlacedLine[] layout, int pageNumber, PdfLayoutWork? work = null)
    {
        var anchor = -1;
        foreach (var field in fields)
        {
            var index = AnchorOf(field.Cell, layout, pageNumber, work);
            if (index >= 0 && (anchor < 0 || index < anchor)) anchor = index;
            foreach (var cell in cells)
            {
                work?.Charge(1);
                if (cell.Page != pageNumber || cell.Column + cell.ColumnSpan != field.Cell.Column ||
                    PdfCandidates.TableLabel(cell.Text) != field.Label && !IsKnownFormLabel(cell.Text)) continue;
                var label = AnchorOf(cell, layout, pageNumber, work);
                if (label >= 0 && (anchor < 0 || label < anchor)) anchor = label;
            }
        }
        return anchor;
    }

    private static void RejectRowBoundaries(List<(string Label, string Source, string Value, AzureCell Cell)> fields, AzureCell[] cells, PlacedLine[] layout, int page, PdfLayoutWork? work = null)
    {
        if (fields.Count == 0 || fields.Any(field => field.Label == "category")) return;
        var anchors = new List<int>();
        foreach (var field in fields.Where(field => field.Cell.Page == page))
        {
            var anchor = RowAnchor([field], cells, layout, page, work);
            if (anchor >= 0) anchors.Add(anchor);
            var value = ValueAnchor(field.Cell, layout, work);
            if (value >= 0) anchors.Add(value);
        }
        if (anchors.Count >= 2)
        {
            var start = anchors.Min();
            var end = anchors.Max();
            for (var index = start + 1; index < end && index < layout.Length; index++)
                if (IsCategoryBoundary(layout[index].Text)) throw UnsupportedLayout();
        }
        var placed = fields.Where(field => field.Cell.Page == page && field.Label != "category").Select(field => field.Cell).ToList();
        foreach (var cell in cells)
            if (cell.Page == page && cell.Text.Length != 0 &&
                (fields.Count == 1 && placed.Any(field => cell.Column + cell.ColumnSpan == field.Column) ||
                 placed.Any(field => cell.Column + cell.ColumnSpan == field.Column &&
                     fields.Any(item => item.Cell == field && PdfCandidates.TableLabel(cell.Text) == item.Label))))
                placed.Add(cell);
        if (placed.Count < 2) return;
        var minSpan = placed.Where(cell => cell.Spans.Length != 0).Select(cell => cell.Spans[0].Start).DefaultIfEmpty(int.MaxValue).Min();
        var maxSpan = placed.Where(cell => cell.Spans.Length != 0).Select(cell => cell.Spans[0].Start).DefaultIfEmpty(int.MinValue).Max();
        var minTop = placed.Where(cell => cell.Box is not null).Select(cell => cell.Box!.Value.Top).DefaultIfEmpty(double.MaxValue).Min();
        var maxTop = placed.Where(cell => cell.Box is not null).Select(cell => cell.Box!.Value.Top).DefaultIfEmpty(double.MinValue).Max();
        foreach (var line in layout)
        {
            if (!IsCategoryBoundary(line.Text)) continue;
            if (line.Spans.Length != 0 && minSpan < line.Spans[0].Start && line.Spans[0].Start < maxSpan ||
                line.Box is { } box && minTop < box.Top && box.Top < maxTop) throw UnsupportedLayout();
        }
    }

    private static bool Separates(AzureCell left, AzureCell right, PlacedLine line)
    {
        if (left.Spans.Length != 0 && right.Spans.Length != 0 && line.Spans.Length != 0)
        {
            var first = Math.Min(left.Spans[0].Start, right.Spans[0].Start);
            var last = Math.Max(left.Spans[0].Start, right.Spans[0].Start);
            return line.Spans[0].Start > first && line.Spans[0].Start < last;
        }
        if (left.Box is { } leftBox && right.Box is { } rightBox && line.Box is { } lineBox)
        {
            var high = Math.Max(leftBox.Top, rightBox.Top);
            var low = Math.Min(leftBox.Top, rightBox.Top);
            return lineBox.Top < high && lineBox.Top > low;
        }
        return false;
    }

    private static bool CellSeparates(AzureCell left, AzureCell right, AzureCell boundary)
    {
        if (left.Spans.Length != 0 && right.Spans.Length != 0 && boundary.Spans.Length != 0)
        {
            var first = Math.Min(left.Spans[0].Start, right.Spans[0].Start);
            var last = Math.Max(left.Spans[0].Start, right.Spans[0].Start);
            return boundary.Spans[0].Start > first && boundary.Spans[0].Start < last;
        }
        if (left.Box is { } leftBox && right.Box is { } rightBox && boundary.Box is { } boundaryBox)
        {
            var high = Math.Max(leftBox.Top, rightBox.Top);
            var low = Math.Min(leftBox.Top, rightBox.Top);
            return boundaryBox.Top < high && boundaryBox.Top > low;
        }
        return false;
    }

    private static void RejectPairBoundary(AzureCell[] cells, PlacedLine[] layout, int page, bool[] suppressed)
    {
        foreach (var (source, value) in AdjacentPairs(cells))
        {
            if (PdfCandidates.TableLabel(source.Text).Length == 0 || source.Page != page || value.Page != page) continue;
            var label = AnchorOf(source, layout, page);
            var field = AnchorOf(value, layout, page);
            if (label >= 0 && field > label)
                for (var index = label + 1; index <= field && index < layout.Length; index++)
                    if (!suppressed[index] && IsCategoryBoundary(layout[index].Text)) throw UnsupportedLayout();
            for (var index = 0; index < layout.Length; index++)
                if (!suppressed[index] && IsCategoryBoundary(layout[index].Text) && Separates(source, value, layout[index])) throw UnsupportedLayout();
        }
    }

    private static bool ClaimEarlier((string Label, string Source, string Value, AzureCell Cell) field, PlacedLine[] layout, bool[] claimed, int anchor, PdfLayoutWork? work = null)
    {
        var limit = anchor >= 0 ? anchor : layout.Length;
        var start = 0;
        for (var index = 0; index < limit; index++)
        {
            work?.Charge(1);
            if (IsCategoryBoundary(layout[index].Text)) start = index;
        }
        for (var index = start; index < limit; index++)
        {
            work?.Charge(1);
            if (claimed[index] || layout[index].Spans.Length != 0 || layout[index].Box is not null) continue;
            if (index + 1 < limit && PdfCandidates.TableLabel(layout[index].Text.Trim().TrimEnd(':')) == field.Label &&
                LineValue(layout[index].Text) is null && !claimed[index + 1] && layout[index + 1].Spans.Length == 0 &&
                layout[index + 1].Box is null && NormalizeSpace(layout[index + 1].Text).Equals(NormalizeSpace(field.Value), StringComparison.OrdinalIgnoreCase))
            {
                claimed[index] = claimed[index + 1] = true;
                return true;
            }
            if (!RawMatches(field, layout[index].Text)) continue;
            claimed[index] = true;
            return true;
        }
        return false;
    }

    private static bool IsCategoryBoundary(string text)
    {
        var trimmed = text.Trim();
        if (PdfCandidates.TableLabel(trimmed) == "category") return true;
        var separator = trimmed.IndexOfAny([':', '|', '\t']);
        return separator > 0 && PdfCandidates.TableLabel(trimmed[..separator]) == "category";
    }

    private static bool RawMatches((string Label, string Source, string Value, AzureCell Cell) field, string text)
    {
        var trimmed = text.Trim();
        var separator = trimmed.IndexOfAny([':', '|', '\t']);
        return separator > 0 && PdfCandidates.TableLabel(trimmed[..separator]) == field.Label &&
            NormalizeSpace(trimmed[(separator + 1)..]).Equals(NormalizeSpace(field.Value), StringComparison.OrdinalIgnoreCase);
    }

    private static bool RawAlreadyHas((string Label, string Source, string Value, AzureCell Cell) field, PlacedLine[] layout, PdfLayoutWork? work = null)
    {
        for (var index = 0; index < layout.Length; index++)
        {
            work?.Charge(1);
            if (RawMatches(field, layout[index].Text)) return true;
            if (index + 1 < layout.Length && PdfCandidates.TableLabel(layout[index].Text.Trim().TrimEnd(':')) == field.Label &&
                LineValue(layout[index].Text) is null && NormalizeSpace(layout[index + 1].Text).Equals(NormalizeSpace(field.Value), StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private static void SuppressPairSources(AzureCell[] cells, List<(string Label, string Source, string Value, AzureCell Cell)> fields, int pageNumber, PlacedLine[] layout, bool[] suppressed)
    {
        foreach (var field in fields)
            foreach (var cell in cells)
                if (cell.Page == pageNumber && cell.Column + cell.ColumnSpan == field.Cell.Column)
                {
                    SuppressCell(cell, layout, suppressed);
                    if (field.Label == "category" && PdfCandidates.TableLabel(cell.Text) == "category")
                        for (var index = 0; index + 1 < layout.Length; index++)
                            if (PdfCandidates.TableLabel(layout[index].Text.Trim()) == "category" && SameCategory(layout[index + 1].Text, field.Value) &&
                                Overlaps(cell, layout[index])) suppressed[index] = true;
                }
    }

    private static bool CoversRow(AzureCell cell, int row) =>
        row >= cell.Row && (long)row - cell.Row < cell.RowSpan;

    private static void RejectColumnOverlap(AzureCell[] cells)
    {
        var end = -1;
        foreach (var cell in cells)
        {
            if (cell.Column < end) throw InvalidTable();
            end = cell.Column + cell.ColumnSpan;
        }
    }

    private static void RejectUnrepresentableSpans(AzureTable table)
    {
        var byRow = new Dictionary<int, AzureCell[]>();
        foreach (var group in table.Cells.Where(cell => cell.Page > 0).GroupBy(cell => cell.Row)) byRow[group.Key] = group.ToArray();
        var rows = byRow.Keys.OrderBy(row => row).ToArray();
        foreach (var cell in table.Cells)
        {
            if (cell.Page == 0 || cell.RowSpan <= 1) continue;
            var start = Array.BinarySearch(rows, cell.Row);
            start = start < 0 ? ~start : start + 1;
            var otherRows = OtherPage(cell.Row) ? 1 : 0;
            for (var index = start; index < rows.Length && CoversRow(cell, rows[index]); index++)
                if (OtherPage(rows[index]) && ++otherRows > 1) throw UnsupportedLayout();
            bool OtherPage(int row)
            {
                foreach (var item in byRow[row])
                    if (item.Page != cell.Page) return true;
                return false;
            }
        }
    }

    private static List<(string Label, string Source, string Value, AzureCell Cell)> PairFields(AzureCell[] cells, int pageNumber)
    {
        var fields = new List<(string Label, string Source, string Value, AzureCell Cell)>();
        foreach (var (source, value) in AdjacentPairs(cells))
        {
            if (value.Column != source.Column + source.ColumnSpan) continue;
            var label = PdfCandidates.TableLabel(source.Text);
            if (label.Length == 0 || value.Text.Length > 180 || !AllowedValue(label, source.Text, value.Text)) continue;
            if (value.Text.Length == 0 && label != "category") continue;
            if (value.Page == pageNumber) fields.Add((label, source.Text, value.Text.Length == 0 ? "[unknown]" : value.Text, value));
        }
        return fields;
    }

    private static List<(string Label, string Source, string Value, AzureCell Cell)> HeaderFields(AzureCell[] own, AzureCell[] visible, Dictionary<int, string> headers, int pageNumber)
    {
        var fields = new List<(string Label, string Source, string Value, AzureCell Cell)>();
        var included = new HashSet<int>();
        foreach (var cell in own.Where(cell => cell.Page == pageNumber))
            Add(cell);
        foreach (var cell in visible)
            if (cell.Page == pageNumber && headers.TryGetValue(cell.Column, out var source) && PdfCandidates.TableLabel(source) == "category")
                Add(cell);
        return fields;

        void Add(AzureCell cell)
        {
            if (!included.Add(cell.Column) || !headers.TryGetValue(cell.Column, out var source)) return;
            var label = PdfCandidates.TableLabel(source);
            if (InlineCategory(cell) is { } inline) { fields.Add(("category", "Category", inline, cell)); return; }
            if (label.Length == 0 || cell.Text.Length > 180) return;
            if (cell.Text.Length == 0 && label != "category") return;
            fields.Add((label, source, cell.Text.Length == 0 ? "[unknown]" : cell.Text, cell));
        }
    }

    private static bool HasSupportedValue(AzureCell[] cells, Dictionary<int, string> headers) =>
        cells.Any(cell => headers.TryGetValue(cell.Column, out var source) && PdfCandidates.TableLabel(source) is { Length: > 0 } label && label != "category");

    private static (string Label, string Source, string Value, AzureCell Cell)? CategoryBoundary(AzureCell[] visible, Dictionary<int, string> headers, int pageNumber)
    {
        foreach (var cell in visible)
        {
            if (cell.Page != pageNumber || !headers.TryGetValue(cell.Column, out var source) || PdfCandidates.TableLabel(source) != "category" || cell.Text.Length is 0 or > 180)
                continue;
            return ("category", source, cell.Text, cell);
        }
        return null;
    }

    private static List<(string Label, string Source, string Value, AzureCell Cell)> AdjacentFields(AzureCell[] cells, int pageNumber)
    {
        var fields = new List<(string Label, string Source, string Value, AzureCell Cell)>();
        var consumed = new HashSet<int>();
        var byColumn = new Dictionary<int, AzureCell>();
        foreach (var cell in cells) byColumn[cell.Column] = cell;
        foreach (var (source, value) in AdjacentPairs(cells))
            if (IsUnsupportedPairLabel(source.Text) && PdfCandidates.TableLabel(source.Text).Length == 0)
                consumed.Add(value.Column);
        foreach (var cell in cells)
        {
            if (consumed.Contains(cell.Column)) continue;
            var label = PdfCandidates.TableLabel(cell.Text);
            byColumn.TryGetValue(cell.Column + cell.ColumnSpan, out var value);
            if (label.Length == 0 || value is null || value.Text.Length > 180 || !AllowedValue(label, cell.Text, value.Text)) continue;
            if (value.Text.Length == 0 && label != "category") continue;
            consumed.Add(value.Column);
            if (value.Page == pageNumber) fields.Add((label, cell.Text, value.Text.Length == 0 ? "[unknown]" : value.Text, value));
        }
        return fields;
    }

    private static void EmitFields(List<(string Label, string Source, string Value, AzureCell Cell)> fields, AzureCell[] cells, PlacedLine[] layout, List<(int Anchor, int Span, double Top, int Order, string Text, PdfPlacement Placement)> inserted, ref int order, int pageNumber, bool categoryFirst, PdfLayoutWork? work = null)
    {
        var anchor = PlaceAnchor(fields, cells, layout, pageNumber, work);
        if (layout.Length != 0 && anchor < 0)
        {
            if (fields.Any(field => field.Cell.Page == pageNumber && (field.Cell.Spans.Length != 0 || field.Cell.Box is not null))) throw UnsupportedLayout();
            return;
        }
        var span = EarliestSpan(fields, cells, pageNumber) ?? int.MaxValue;
        var top = EarliestTop(fields, cells, pageNumber) ?? double.MinValue;
        if (fields.Count(field => field.Label == "category") == 1) categoryFirst = true;
        if (fields.Count(field => field.Label == "category") > 1) categoryFirst = false;
        var ordered = categoryFirst ? fields.OrderBy(field => field.Label == "category" ? 0 : 1).ThenBy(field => field.Cell.Column) : fields.OrderBy(field => field.Cell.Column);
        foreach (var field in ordered)
        {
            if (field.Cell.Page != pageNumber) continue;
            if (field.Label == "category" && InlineCategory(field.Cell) is { } inline)
            {
                if (inline.Length > 0) inserted.Add((anchor, span, top, order++, $"Category: {inline}", new(field.Cell.Page, field.Cell.Spans, field.Cell.Box)));
                continue;
            }
            var line = $"{field.Source.TrimEnd(':')}: {field.Value}";
            if (line.Length is > 0 and <= 512) inserted.Add((anchor, span, top, order++, line, new(field.Cell.Page, field.Cell.Spans, field.Cell.Box)));
        }
    }

    private static void SuppressMapped(IEnumerable<(string Label, string Source, string Value, AzureCell Cell)> fields, int pageNumber, PlacedLine[] layout, bool[] suppressed, PdfLayoutWork? work = null)
    {
        foreach (var field in fields)
            if (field.Cell.Page == pageNumber)
                for (var index = 0; index < layout.Length; index++)
                {
                    work?.Charge(1);
                    if (!Overlaps(field.Cell, layout[index])) continue;
                    if (IsCategoryBoundary(layout[index].Text))
                    {
                        var rawValue = LineValue(layout[index].Text);
                        if (rawValue is not null)
                        {
                            var matches = fields.Count(category => category.Label == "category" && Overlaps(category.Cell, layout[index]) &&
                                SameCategory(category.Value, rawValue));
                            if (matches != 1) throw UnsupportedLayout();
                        }
                        else if (field.Label != "category" && !fields.Any(category => category.Label == "category" && Overlaps(category.Cell, layout[index])))
                            throw UnsupportedLayout();
                        if (field.Label != "category") continue;
                    }
                    suppressed[index] = true;
                }
    }

    private static void SuppressUnsupported(AzureCell[] cells, Dictionary<int, string> headers, int pageNumber, PlacedLine[] layout, bool[] suppressed)
    {
        foreach (var cell in cells)
        {
            headers.TryGetValue(cell.Column, out var source);
            if (cell.Page != pageNumber || source is not null && PdfCandidates.TableLabel(source).Length != 0) continue;
            if (cell.Spans.Length != 0 || cell.Box is not null)
                for (var index = 0; index < layout.Length; index++)
                    if (Overlaps(cell, layout[index]) && !IsCategoryBoundary(layout[index].Text)) suppressed[index] = true;
            SuppressUnsupportedText(source ?? "", cell, layout, suppressed);
        }
    }

    private static void SuppressHeaderLines(AzureCell[] cells, int pageNumber, PlacedLine[] layout, bool[] suppressed)
    {
        foreach (var cell in cells)
        {
            if (cell.Page != pageNumber) continue;
            if (BareCategoryHeader(cell.Text))
            {
                if (cell.Spans.Length == 0 && cell.Box is null) continue;
                for (var index = 0; index < layout.Length; index++)
                {
                    if (!BareCategoryHeader(layout[index].Text)) continue;
                    var next = index + 1 < layout.Length ? layout[index + 1].Text.Trim() : "";
                    if (PdfCandidates.IsCategoryValue(next)) continue;
                    if (Overlaps(cell, layout[index])) suppressed[index] = true;
                }
                continue;
            }
            if (cell.Spans.Length != 0 || cell.Box is not null)
            {
                for (var index = 0; index < layout.Length; index++)
                    if (Overlaps(cell, layout[index]) && !IsCategoryBoundary(layout[index].Text)) suppressed[index] = true;
                continue;
            }
            if (PdfCandidates.TableLabel(cell.Text) == "category") continue;
            SuppressUniqueText(cell, layout, suppressed);
        }
    }

    private static void SuppressUniqueText(AzureCell cell, PlacedLine[] layout, bool[] suppressed)
    {
        var match = -1;
        for (var index = 0; index < layout.Length; index++)
        {
            if (layout[index].Spans.Length != 0 || layout[index].Box is not null) continue;
            if (!layout[index].Text.Trim().Equals(cell.Text.Trim(), StringComparison.OrdinalIgnoreCase)) continue;
            if (match >= 0) return;
            match = index;
        }
        if (match >= 0) suppressed[match] = true;
    }

    private static void SuppressUnsupportedPairs(AzureCell[] cells, int pageNumber, PlacedLine[] layout, bool[] suppressed)
    {
        foreach (var (source, value) in AdjacentPairs(cells))
        {
            var label = PdfCandidates.TableLabel(source.Text);
            if (label.Length == 0)
            {
                if (IsUnsupportedPairLabel(source.Text))
                {
                    if (source.Page == pageNumber || source.Page == 0)
                    {
                        SuppressCell(source, layout, suppressed);
                        SuppressUnsupportedText("", source, layout, suppressed);
                    }
                    if (value.Page == pageNumber)
                    {
                        SuppressCell(value, layout, suppressed);
                        SuppressUnsupportedText(source.Text, value, layout, suppressed);
                        SuppressWrapped(value, layout, suppressed);
                    }
                }
                continue;
            }
            if (value.Page != pageNumber) continue;
            if (value.Text.Length is > 0 and <= 180 && AllowedValue(label, source.Text, value.Text)) continue;
            SuppressCell(value, layout, suppressed);
        }
    }

    private static void SuppressCell(AzureCell cell, PlacedLine[] layout, bool[] suppressed)
    {
        if (cell.Spans.Length != 0 || cell.Box is not null)
            for (var index = 0; index < layout.Length; index++)
                if (Overlaps(cell, layout[index]) && !IsCategoryBoundary(layout[index].Text)) suppressed[index] = true;
        SuppressUnplaced(cell, layout, suppressed);
    }

    private static void SuppressUnsupportedText(string label, AzureCell cell, PlacedLine[] layout, bool[] suppressed, bool foreign = false)
    {
        var text = NormalizeSpace(cell.Text);
        if (text.Length == 0) return;
        var source = NormalizeSpace(label.Trim().TrimEnd(':'));
        for (var index = 0; index < layout.Length; index++)
        {
            if (IsCategoryBoundary(layout[index].Text)) continue;
            if ((foreign && (layout[index].Spans.Length != 0 || layout[index].Box is not null) ||
                !foreign && PlacedApart(cell, layout[index])) &&
                (StructuredCopy(layout[index].Text) || StructuredSplit(layout, index))) continue;
            if (UnsupportedCopy(source, text, layout[index].Text, PlacedApart(cell, layout[index]))) suppressed[index] = true;
        }
        SuppressWrapped(cell, layout, suppressed, foreign);
    }

    private static void SuppressWrapped(AzureCell cell, PlacedLine[] layout, bool[] suppressed, bool foreign = false)
    {
        var words = NormalizeSpace(cell.Text).Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (words.Length < 2) return;
        for (var index = 0; index < layout.Length; index++)
        {
            var matched = 0;
            for (var end = index; end < layout.Length && matched < words.Length; end++)
            {
                var line = layout[end];
                var raw = line.Text;
                if (IsCategoryBoundary(raw) || end == index && (foreign && (line.Spans.Length != 0 || line.Box is not null) ||
                    !foreign && PlacedApart(cell, line)) && (StructuredCopy(raw) || StructuredSplit(layout, end))) break;
                if (end == index && LineValue(raw) is { } parsed && PdfCandidates.TableLabel(LineLabel(raw)).Length != 0)
                    raw = parsed;
                else if (PdfCandidates.TableLabel(raw).Length != 0 || IsKnownFormLabel(raw) || KnownLabelPrefix(raw) is not null ||
                    raw.IndexOfAny([':', '|', '\t']) >= 0) break;
                if (!foreign && (line.Spans.Length != 0 && cell.Spans.Length != 0 && !Overlaps(cell, line) ||
                    line.Box is not null && cell.Box is not null && !Overlaps(cell, line))) break;
                var parts = NormalizeSpace(raw).Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length == 0 || matched + parts.Length > words.Length) break;
                if (parts.Where((part, offset) => !part.Equals(words[matched + offset], StringComparison.OrdinalIgnoreCase)).Any()) break;
                matched += parts.Length;
                if (matched == words.Length)
                {
                    for (var part = index; part <= end; part++) suppressed[part] = true;
                    break;
                }
            }
        }
        SuppressFragments(cell.Text, layout, suppressed);
    }

    private static bool StructuredCopy(string raw)
    {
        if (LineValue(raw) is not { } parsed) return false;
        var field = PdfCandidates.TableLabel(LineLabel(raw));
        return field is "origin" or "destination" or "flightNumber" or "startsAtUtc" or "endsAtUtc" or "checkInDate" or "checkOutDate" or "timeZone" or "property" &&
            PdfCandidates.Supported(field, NormalizeSpace(parsed));
    }

    private static bool StructuredSplit(PlacedLine[] layout, int index)
    {
        if (index == 0 || layout[index].Spans.Length == 0 && layout[index].Box is null) return false;
        var previous = layout[index - 1];
        if (previous.Spans.Length == 0 && previous.Box is null || LineValue(previous.Text) is not null) return false;
        var field = PdfCandidates.TableLabel(previous.Text.Trim().TrimEnd(':'));
        return field is "origin" or "destination" or "flightNumber" or "startsAtUtc" or "endsAtUtc" or "checkInDate" or "checkOutDate" or "timeZone" or "property" &&
            PdfCandidates.Supported(field, NormalizeSpace(layout[index].Text));
    }

    private static bool PlacedApart(AzureCell cell, PlacedLine line)
    {
        var comparable = cell.Spans.Length != 0 && line.Spans.Length != 0 || cell.Box is not null && line.Box is not null;
        return comparable && !Overlaps(cell, line);
    }

    private static bool UnsupportedCopy(string source, string text, string raw, bool separate)
    {
        var line = raw.Trim();
        if (NormalizeSpace(line).Equals(text, StringComparison.OrdinalIgnoreCase)) return true;
        if (source.Length != 0 && LabeledCopy(source, text, line)) return true;
        if (LineValue(line) is not { } parsed) return false;
        if (KnownPrivateFragment(parsed, text)) return !separate;
        if (KnownLabelPrefix(parsed) is not null && LineValue(parsed) is { } embedded &&
            NormalizeSpace(embedded).Equals(text, StringComparison.OrdinalIgnoreCase)) return !separate;
        if (!NormalizeSpace(parsed).Equals(text, StringComparison.OrdinalIgnoreCase)) return false;
        var label = LineLabel(line);
        var field = PdfCandidates.TableLabel(label);
        if (field.Length == 0 || field == "property") return true;
        if (IsKnownFormLabel(source) || IsKnownFormLabel(label)) return !separate;
        return !separate || !PdfCandidates.Supported(field, NormalizeSpace(parsed));
    }

    private static bool LabeledCopy(string source, string text, string line)
    {
        var normalized = NormalizeSpace(line);
        foreach (var separator in new[] { " ", ": ", ":", " | ", "|", "\t" })
            if (normalized.Equals(NormalizeSpace(source + separator + text), StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    internal static bool KnownPrivateFragment(string parsed, string? text)
    {
        if (IsKnownFormLabel(parsed)) return text is null || parsed.Equals(text, StringComparison.OrdinalIgnoreCase);
        var words = NormalizeSpace(parsed).Split(' ', StringSplitOptions.RemoveEmptyEntries);
        for (var index = 0; index < words.Length; index++)
        {
            var label = KnownLabelPrefix(string.Join(' ', words.Skip(index)));
            if (label is null) continue;
            if (label.Equals("Guest", StringComparison.OrdinalIgnoreCase) &&
                index + 1 < words.Length && words[index + 1].Equals("House", StringComparison.OrdinalIgnoreCase)) continue;
            var suffix = ValueAfter(string.Join(' ', words.Skip(index)), label);
            if (suffix is null) continue;
            if (text is null || suffix.Equals(text, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    private static bool IsPassengerOccurrence(string label)
    {
        var words = label.Replace('-', ' ').Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (words.Length > 1 && words[^1].All(char.IsDigit)) label = string.Join(' ', words[..^1]);
        else label = string.Join(' ', words);
        return label.Equals("Passenger", StringComparison.OrdinalIgnoreCase) || label.Equals("Guest", StringComparison.OrdinalIgnoreCase) ||
        label.Equals("Passenger name", StringComparison.OrdinalIgnoreCase) || label.Equals("Guest name", StringComparison.OrdinalIgnoreCase) ||
        label.Equals("Passenger-name", StringComparison.OrdinalIgnoreCase) || label.Equals("Guest-name", StringComparison.OrdinalIgnoreCase);
    }

    private static string LineLabel(string line)
    {
        var separator = line.IndexOfAny([':', '|', '\t']);
        if (separator > 0) return line[..separator].Trim();
        return KnownLabelPrefix(line) ?? (NormalizeSpace(line).IndexOf(' ') is var space && space > 0 ? NormalizeSpace(line)[..space] : "");
    }

    private static string? LineValue(string line)
    {
        var separator = line.IndexOfAny([':', '|', '\t']);
        if (separator > 0)
        {
            var parsed = NormalizeSpace(line[(separator + 1)..]);
            return parsed.Length == 0 ? null : parsed;
        }
        var label = KnownLabelPrefix(NormalizeSpace(line));
        return label is null ? null : ValueAfter(line, label);
    }

    internal static string? ValueAfter(string text, string label)
    {
        var normalized = NormalizeSpace(text);
        if (label.Length > normalized.Length || !normalized.StartsWith(label, StringComparison.OrdinalIgnoreCase)) return null;
        var rest = normalized[label.Length..].TrimStart(' ', ':', '|', '\t');
        return rest.Length == 0 ? null : rest;
    }

    internal static string? KnownLabelPrefix(string line)
    {
        var normalized = NormalizeSpace(line);
        foreach (var label in new[] { "Booking reference", "Booking ref", "Booking number", "Confirmation number", "Confirmation code", "Passport number", "Passport", "Passenger name", "Guest name", "Passenger", "Guest", "Name", "PNR" })
        {
            var words = label.Split(' ');
            if (words.Length == 1)
            {
                if (label == "Guest" && (normalized.Equals("Guest House", StringComparison.OrdinalIgnoreCase) ||
                    normalized.StartsWith("Guest House ", StringComparison.OrdinalIgnoreCase) ||
                    normalized.StartsWith("Guest House:", StringComparison.OrdinalIgnoreCase) ||
                    normalized.StartsWith("Guest House|", StringComparison.OrdinalIgnoreCase) ||
                    normalized.StartsWith("Guest House\t", StringComparison.OrdinalIgnoreCase))) continue;
                if (normalized.StartsWith(words[0] + " ", StringComparison.OrdinalIgnoreCase))
                    return OccurrencePrefix(normalized, words[0], IsPassengerOccurrence(label) || IsReferenceLabel(label));
                if (normalized.StartsWith(words[0] + "-", StringComparison.OrdinalIgnoreCase) && (IsPassengerOccurrence(label) || IsReferenceLabel(label)))
                    return OccurrencePrefix(normalized, words[0], true);
                if (normalized.Length > words[0].Length && normalized.StartsWith(words[0], StringComparison.OrdinalIgnoreCase) &&
                    normalized[words[0].Length] is ':' or '|' or '\t')
                    return words[0];
                continue;
            }
            var position = words[0].Length;
            if (!normalized.StartsWith(words[0], StringComparison.OrdinalIgnoreCase) || position >= normalized.Length) continue;
            if (normalized[position] == ' ') position++;
            if (position < normalized.Length && normalized[position] == '-') position++;
            if (position < normalized.Length && normalized[position] == ' ') position++;
            if (position == words[0].Length || !normalized.AsSpan(position).StartsWith(words[1], StringComparison.OrdinalIgnoreCase)) continue;
            position += words[1].Length;
            if (position < normalized.Length && normalized[position] is ' ' or '-' && (IsPassengerOccurrence(label) || IsReferenceLabel(label)))
                return OccurrencePrefix(normalized, normalized[..position], true);
            if (position < normalized.Length && normalized[position] is ' ' or ':' or '|' or '\t') return normalized[..position];
        }
        return null;

        static string? OccurrencePrefix(string normalized, string label, bool passenger)
        {
            if (!passenger || normalized.Length <= label.Length) return label;
            var position = label.Length;
            if (normalized[position] == ' ') position++;
            if (position < normalized.Length && normalized[position] == '-') position++;
            if (position < normalized.Length && normalized[position] == ' ') position++;
            if (position < normalized.Length && normalized[position] == '#')
            {
                position++;
                if (position < normalized.Length && normalized[position] == ' ') position++;
            }
            var start = position;
            while (position < normalized.Length && char.IsDigit(normalized[position])) position++;
            if (position > start && position < normalized.Length && normalized[position] is ' ' or ':' or '|' or '\t')
            {
                if (IsReferenceLabel(label) && normalized[label.Length] == ' ' && normalized[position] == ' ' &&
                    position + 1 < normalized.Length && normalized[(position + 1)..].Any(char.IsLetterOrDigit))
                    return label;
                return normalized[..position];
            }
            if (position == normalized.Length && position > start && IsReferenceLabel(label)) return label;
            return normalized.Length > label.Length && normalized[label.Length] == ' ' ? label : null;
        }
    }

    private static void SuppressFragments(string text, PlacedLine[] layout, bool[] suppressed)
    {
        var words = NormalizeSpace(text).Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (words.Length < 2) return;
        for (var start = 0; start < layout.Length; start++)
        {
            if (layout[start].Spans.Length != 0 || layout[start].Box is not null || suppressed[start] || IsCategoryBoundary(layout[start].Text)) continue;
            var matched = new List<int>();
            var word = 0;
            for (var index = start; index < layout.Length && word < words.Length; index++)
            {
                if (layout[index].Spans.Length != 0 || layout[index].Box is not null || suppressed[index] || IsCategoryBoundary(layout[index].Text)) break;
                if (!NormalizeSpace(layout[index].Text).Equals(words[word], StringComparison.OrdinalIgnoreCase)) break;
                matched.Add(index);
                word++;
            }
            if (word != words.Length) continue;
            foreach (var index in matched) suppressed[index] = true;
        }
        for (var index = 0; index < layout.Length; index++)
        {
            if (suppressed[index] || IsCategoryBoundary(layout[index].Text) || layout[index].Spans.Length != 0 || layout[index].Box is not null) continue;
            var line = NormalizeSpace(LineValue(layout[index].Text) ?? layout[index].Text);
            var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 0) continue;
            for (var start = 0; start + parts.Length <= words.Length; start++)
                if (parts.Where((part, offset) => !part.Equals(words[start + offset], StringComparison.OrdinalIgnoreCase)).Any() == false)
                    throw UnsupportedLayout();
        }
    }

    internal static string NormalizeSpace(string value) =>
        string.Join(' ', value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    private static void SuppressUnplaced(AzureCell cell, PlacedLine[] layout, bool[] suppressed)
    {
        for (var index = 0; index < layout.Length; index++)
        {
            if (layout[index].Spans.Length != 0 || layout[index].Box is not null || IsCategoryBoundary(layout[index].Text)) continue;
            if (layout[index].Text.Trim().Equals(cell.Text.Trim(), StringComparison.OrdinalIgnoreCase)) suppressed[index] = true;
        }
    }

    private static int AnchorOf(AzureCell cell, PlacedLine[] layout, int pageNumber, PdfLayoutWork? work = null)
    {
        if (cell.Page != pageNumber || cell.Spans.Length == 0 && cell.Box is null) return -1;
        for (var index = 0; index < layout.Length; index++)
        {
            work?.Charge(1);
            if (Overlaps(cell, layout[index])) return index;
        }
        return -1;
    }

    private static bool Overlaps(AzureCell cell, PlacedLine line)
    {
        if (cell.Spans.Length != 0 && line.Spans.Length != 0) return RangesOverlap(cell.Spans, line.Spans);
        if (cell.Box is { } box && line.Box is { } lineBox)
            return box.Left < lineBox.Right && lineBox.Left < box.Right && box.Bottom < lineBox.Top && lineBox.Bottom < box.Top;
        return false;
    }

    private static bool RangesOverlap((int Start, int End)[] left, (int Start, int End)[] right)
    {
        var leftIndex = 0;
        var rightIndex = 0;
        while (leftIndex < left.Length && rightIndex < right.Length)
        {
            if (left[leftIndex].Start < right[rightIndex].End && right[rightIndex].Start < left[leftIndex].End) return true;
            if (left[leftIndex].End <= right[rightIndex].End) leftIndex++;
            else rightIndex++;
        }
        return false;
    }

    private static bool IsLabelValueSection(AzureCell[] cells, Dictionary<int, string> headers)
    {
        if (cells.Length < 2 || cells.Length % 2 != 0) return false;
        var found = false;
        for (var index = 0; index < cells.Length; index += 2)
        {
            var source = cells[index];
            var value = cells[index + 1];
            var label = PdfCandidates.TableLabel(source.Text);
            if (value.Column != source.Column + source.ColumnSpan) return AdjacentPairs(cells).Any(pair =>
                PdfCandidates.TableLabel(pair.Source.Text).Length != 0 && IsFieldValue(PdfCandidates.TableLabel(pair.Source.Text), pair.Source.Text, pair.Value.Text));
            if (label.Length == 0) continue;
            if (!IsFieldValue(label, source.Text, value.Text)) return false;
            if (headers.TryGetValue(source.Column, out var header) && !header.Equals(source.Text, StringComparison.OrdinalIgnoreCase)) return false;
            found = true;
        }
        if (!found && cells.Any(cell => cell.Text.Length == 0))
            found = AdjacentPairs(cells).Any(pair => PdfCandidates.TableLabel(pair.Source.Text).Length != 0 &&
                IsFieldValue(PdfCandidates.TableLabel(pair.Source.Text), pair.Source.Text, pair.Value.Text));
        return found;
    }

    private static bool IsGenuinePair(AzureCell[] cells)
    {
        if (cells.Length < 2 || cells.Length % 2 != 0) return false;
        for (var index = 0; index < cells.Length; index += 2)
        {
            var source = cells[index];
            var value = cells[index + 1];
            var label = PdfCandidates.TableLabel(source.Text);
            if (value.Column != source.Column + source.ColumnSpan || label.Length == 0 || !IsFieldValue(label, source.Text, value.Text)) return false;
        }
        return true;
    }

    private static bool IsHeader(AzureCell[] cells, AzureCell[][] rows, int next, bool headerActive, Dictionary<int, string> headers)
    {
        if (cells.Any(cell => InlineCategory(cell) is not null || ClosingCategory(cell) && cell.Text.IndexOfAny([':', '|', '\t']) >= 0)) return false;
        if (cells.Any(cell => IsColumnHeader(cell.Kind)))
            return cells.All(cell => string.IsNullOrEmpty(cell.Kind) || IsColumnHeader(cell.Kind));
        if (IsKnownFormPair(cells)) return false;
        if (cells.Length < 2 || !cells.Any(cell => IsColumnTitle(cell.Text))) return false;
        var end = Math.Min(rows.Length, next + 8);
        if (ConfirmsHeader(cells, rows, next, end)) return true;
        if (headerActive && cells.All(cell => headers.ContainsKey(cell.Column)) && !IsRepeatedHeader(cells, headers)) return false;
        if (!cells.All(cell => IsColumnTitle(cell.Text)) || cells.All(cell => PdfCandidates.TableLabel(cell.Text).Length == 0))
            return false;
        if (IsFormRow(cells) && !cells.Any(cell => IsKnownFormLabel(cell.Text))) return false;
        if (HasColumnarFollower(cells, rows, next, end)) return true;
        if (IsFormRow(cells)) return false;
        for (var index = next; index < end; index++)
        {
            if (IsFormRow(rows[index]) || IsKnownFormPair(rows[index])) continue;
            if (rows[index].Any(cell => !IsColumnTitle(cell.Text) && cells.Any(header => header.Column == cell.Column))) return true;
        }
        return false;
    }

    private static bool IsFormSection(AzureCell[] cells)
    {
        if (cells.Length < 2 || cells.Length % 2 != 0) return false;
        var found = false;
        for (var index = 0; index < cells.Length; index += 2)
        {
            var source = cells[index];
            var value = cells[index + 1];
            if (value.Column != source.Column + source.ColumnSpan || value.Text.Length is 0 or > 180) return false;
            var label = PdfCandidates.TableLabel(source.Text);
            if (label.Length == 0)
            {
                if (!IsUnsupportedPairLabel(source.Text)) return false;
                continue;
            }
            if (!IsFieldValue(label, source.Text, value.Text)) return false;
            found = true;
        }
        return found;
    }

    private static bool HeadersAgree(AzureCell[] cells, Dictionary<int, string> headers) =>
        cells.Where((_, index) => index % 2 == 0).All(cell => !headers.TryGetValue(cell.Column, out var header) || header.Equals(cell.Text, StringComparison.OrdinalIgnoreCase));

    private static bool HasCategoryValue(AzureCell[] headers, AzureCell[] row) =>
        row.Any(cell => headers.Any(header => header.Column == cell.Column &&
            PdfCandidates.TableLabel(header.Text) == "category" && IsCategoryValue(cell.Text)));

    private static bool ConfirmsHeader(AzureCell[] candidate, AzureCell[][] rows, int next, int end)
    {
        if (!candidate.Any(cell => PdfCandidates.TableLabel(cell.Text) == "category")) return false;
        var hits = 0;
        for (var index = next; index < end; index++)
            if (HasCategoryValue(candidate, rows[index])) hits++;
        if (hits == 0 || IsFormRow(candidate) && (hits < 2 || HasNonCategoryPair(rows, next, end))) return false;
        return true;
    }

    private static bool HasNonCategoryPair(AzureCell[][] rows, int next, int end)
    {
        for (var index = next; index < end; index++)
        {
            var row = rows[index];
            if (row.Length < 2 || row[1].Column != row[0].Column + row[0].ColumnSpan) continue;
            var label = PdfCandidates.TableLabel(row[0].Text);
            if (label.Length == 0 || label == "category" || IsCategoryValue(row[0].Text)) continue;
            if (IsFieldValue(label, row[0].Text, row[1].Text)) return true;
        }
        return false;
    }

    private static bool HasColumnarFollower(AzureCell[] headers, AzureCell[][] rows, int next, int end)
    {
        var columns = headers.ToDictionary(header => header.Column, header => header.Text);
        for (var index = next; index < end; index++)
        {
            var row = rows[index];
            if (IsKnownFormPair(row)) continue;
            if (!IsFormRow(row) && row.All(cell => columns.ContainsKey(cell.Column)) &&
                row.Any(cell => PdfCandidates.TableLabel(cell.Text).Length == 0 &&
                    columns.TryGetValue(cell.Column, out var header) && !header.Equals(cell.Text, StringComparison.OrdinalIgnoreCase)))
                return true;
            if (IsFormRow(row) || IsUnsupportedPairRow(row)) continue;
            if (rows[index].Any(cell => !IsColumnTitle(cell.Text) && columns.ContainsKey(cell.Column)))
                return true;
        }
        return false;
    }

    private static bool IsKnownFormPair(AzureCell[] cells)
    {
        var pairs = DisjointPairs(cells).ToArray();
        return pairs.Length != 0 && pairs.Length * 2 == cells.Length &&
            pairs.All(pair => IsKnownFormLabel(pair.Source.Text) && pair.Value.Text.Length is > 0 and <= 512);
    }

    internal static bool IsKnownFormLabel(string text)
    {
        var value = NormalizeSpace(NormalizeSpace(text.Trim().TrimEnd(':')).Replace('-', ' '));
        value = Regex.Replace(value, @"\s+#\s+(?=\d)", " #", RegexOptions.CultureInvariant);
        var suffix = value.LastIndexOf(' ');
        if (suffix > 0 && suffix + 1 < value.Length && value[(suffix + 1)..].TrimStart('#').All(char.IsDigit) &&
            (IsPassengerOccurrence(value[..suffix]) || IsReferenceLabel(value[..suffix])))
            value = value[..suffix];
        else if (suffix > 0 && value[(suffix + 1)..].Equals("#", StringComparison.Ordinal) &&
            (IsPassengerOccurrence(value[..suffix]) || IsReferenceLabel(value[..suffix])))
            value = value[..suffix];
        return value.Equals("Passenger", StringComparison.OrdinalIgnoreCase) ||
            value.Equals("Guest", StringComparison.OrdinalIgnoreCase) ||
            value.Equals("Name", StringComparison.OrdinalIgnoreCase) ||
            value.Equals("Passenger name", StringComparison.OrdinalIgnoreCase) ||
            value.Equals("Guest name", StringComparison.OrdinalIgnoreCase) ||
            IsReferenceLabel(value);
    }

    private static bool IsReferenceLabel(string label)
    {
        var value = NormalizeSpace(label.Replace('-', ' '));
        return value.Equals("Booking reference", StringComparison.OrdinalIgnoreCase) ||
            value.Equals("Booking ref", StringComparison.OrdinalIgnoreCase) ||
            value.Equals("Booking number", StringComparison.OrdinalIgnoreCase) ||
            value.Equals("Confirmation number", StringComparison.OrdinalIgnoreCase) ||
            value.Equals("Confirmation code", StringComparison.OrdinalIgnoreCase) ||
            value.Equals("Passport number", StringComparison.OrdinalIgnoreCase) ||
            value.Equals("Passport", StringComparison.OrdinalIgnoreCase) ||
            value.Equals("PNR", StringComparison.OrdinalIgnoreCase);
    }

    private static void RejectCategoryColumnOrder(List<(string Label, string Source, string Value, AzureCell Cell)> fields, AzureCell[][] rows, int rowIndex)
    {
        var categories = fields.Where(field => field.Label == "category").ToArray();
        if (categories.Length != 1) return;
        var category = categories[0].Cell;
        var categoryColumn = category.Column;
        if (!fields.Any(field => field.Label != "category" && field.Cell.Column < categoryColumn)) return;
        if (rows[rowIndex].Any(cell => cell.Column < categoryColumn && cell.Column + cell.ColumnSpan == categoryColumn &&
            PdfCandidates.TableLabel(cell.Text) == "category" && InlineCategory(cell) is null))
            throw UnsupportedLayout();
        for (var index = 0; index < rowIndex; index++)
            if (rows[index].Any(cell => InlineCategory(cell) is not null || ClosingCategory(cell)))
                throw UnsupportedLayout();
        foreach (var field in fields.Where(field => field.Label != "category" && field.Cell.Column < categoryColumn))
            if (field.Cell.Spans.Length != 0 && category.Spans.Length != 0 && field.Cell.Spans[0].Start < category.Spans[0].Start ||
                field.Cell.Box is { } fieldBox && category.Box is { } categoryBox && fieldBox.Top > categoryBox.Top)
                throw UnsupportedLayout();
    }

    private static bool IsUnsupportedPairRow(AzureCell[] cells)
    {
        if (cells.Length < 2 || cells.Length % 2 != 0) return false;
        for (var index = 0; index < cells.Length; index += 2)
        {
            var source = cells[index];
            var value = cells[index + 1];
            if (value.Column != source.Column + source.ColumnSpan || value.Text.Length is 0 or > 512 || !IsUnsupportedFieldLabel(source.Text))
                return false;
        }
        return true;
    }

    private static bool HasUnsupportedPair(AzureCell[] cells) =>
        AdjacentPairs(cells).Any(pair => IsUnsupportedPairLabel(pair.Source.Text) && pair.Value.Text.Length is > 0 and <= 512);

    private static IEnumerable<(AzureCell Source, AzureCell Value)> AdjacentPairs(AzureCell[] cells)
    {
        var byColumn = new Dictionary<int, AzureCell>();
        foreach (var cell in cells) byColumn[cell.Column] = cell;
        var consumed = new HashSet<int>();
        foreach (var source in cells.OrderBy(cell => cell.Column))
        {
            if (consumed.Contains(source.Column) || PdfCandidates.TableLabel(source.Text).Length == 0 && !IsUnsupportedPairLabel(source.Text)) continue;
            if (!byColumn.TryGetValue(source.Column + source.ColumnSpan, out var value) || value.Column == source.Column) continue;
            if (PdfCandidates.TableLabel(source.Text).Length == 0 && !IsKnownFormLabel(source.Text) &&
                (IsKnownFormLabel(value.Text) || PdfCandidates.TableLabel(value.Text).Length != 0)) continue;
            if (PdfCandidates.TableLabel(source.Text).Length != 0 && IsKnownFormLabel(value.Text) &&
                byColumn.TryGetValue(value.Column + value.ColumnSpan, out var following) && following.Text.Length != 0 &&
                !(cells.Any(cell => IsColumnHeader(cell.Kind)) && cells.All(cell => string.IsNullOrEmpty(cell.Kind) || IsColumnHeader(cell.Kind))))
                throw UnsupportedLayout();
            if (PdfCandidates.TableLabel(source.Text) == "category" && value.Text.Length == 0)
            {
                consumed.Add(value.Column);
                yield return (source, value);
                continue;
            }
            var skippedBlank = false;
            while (value.Text.Length == 0 && byColumn.TryGetValue(value.Column + value.ColumnSpan, out var next))
            {
                if (IsKnownFormLabel(next.Text) || PdfCandidates.TableLabel(next.Text).Length != 0 && !IsKnownFormLabel(source.Text)) break;
                skippedBlank = true;
                consumed.Add(value.Column);
                value = next;
            }
            if (value.Text.Length == 0) continue;
            if (skippedBlank && PdfCandidates.TableLabel(source.Text).Length == 0 &&
                byColumn.TryGetValue(value.Column + value.ColumnSpan, out var extra) && extra.Text.Length != 0)
                throw UnsupportedLayout();
            consumed.Add(value.Column);
            yield return (source, value);
        }
    }

    private static IEnumerable<(AzureCell Source, AzureCell Value)> DisjointPairs(AzureCell[] cells)
    {
        for (var index = 0; index + 1 < cells.Length; index++)
        {
            var source = cells[index];
            var value = cells[index + 1];
            if (source.Text.Length == 0) continue;
            if (value.Column != source.Column + source.ColumnSpan) continue;
            yield return (source, value);
            index++;
        }
    }

    private static bool FitsActiveHeader(AzureCell[] cells, Dictionary<int, string> headers)
    {
        var matched = false;
        foreach (var cell in cells)
        {
            if (!headers.TryGetValue(cell.Column, out var header)) return false;
            var label = PdfCandidates.TableLabel(header);
            if (label.Length == 0) continue;
            if (label == "category" && !IsCategoryValue(cell.Text) || label != "category" && !PdfCandidates.Supported(label, cell.Text))
                return false;
            matched = true;
        }
        return matched;
    }

    private static bool IsFormRow(AzureCell[] cells)
    {
        if (!IsGenuinePair(cells)) return false;
        for (var index = 0; index < cells.Length; index += 2)
        {
            var label = PdfCandidates.TableLabel(cells[index].Text);
            var value = cells[index + 1].Text;
            if (label != "property" && IsUnsupportedHeaderName(value)) return false;
            if (label != "category" && !PdfCandidates.Supported(label, value)) return false;
        }
        return true;
    }

    private static bool IsRepeatedHeader(AzureCell[] cells, Dictionary<int, string> headers) =>
        cells.All(cell => headers.TryGetValue(cell.Column, out var header) && header.Equals(cell.Text, StringComparison.OrdinalIgnoreCase));

    private static bool IsColumnTitle(string text) => PdfCandidates.TableLabel(text).Length != 0 || IsKnownFormLabel(text) || IsUnsupportedHeaderName(text);

    private static bool IsFieldValue(string label, string source, string value)
    {
        if (value.Length > 180 || !AllowedValue(label, source, value)) return false;
        if (value.Length == 0) return label == "category";
        if (label == "property") return true;
        return label == "category" && IsCategoryValue(value) || !IsUnsupportedHeaderName(value);
    }

    private static bool IsColumnHeader(string? kind) =>
        kind is not null && (kind.Equals("columnHeader", StringComparison.OrdinalIgnoreCase) || kind.Equals("stubHead", StringComparison.OrdinalIgnoreCase));

    private static bool IsUnsupportedHeaderName(string text)
    {
        var value = text.Trim();
        if (value.Length is < 4 or > 40 || IsCategoryValue(value) || value.Any(character => char.IsDigit(character) || char.IsWhiteSpace(character))) return false;
        return Regex.IsMatch(value, @"^[A-Za-z][A-Za-z /-]{3,39}$");
    }

    private static bool IsUnsupportedFieldLabel(string text)
    {
        var value = text.Trim().TrimEnd(':');
        if (PdfCandidates.TableLabel(value).Length != 0 || IsCategoryValue(value)) return false;
        if (IsUnsupportedHeaderName(value)) return true;
        return IsKnownFormLabel(value);
    }

    internal static bool IsUnsupportedPairLabel(string text)
    {
        var value = text.Trim().TrimEnd(':');
        if (PdfCandidates.TableLabel(value).Length != 0 || IsCategoryValue(value)) return false;
        if (IsKnownFormLabel(value)) return true;
        if (value.Length is < 4 or > 40) return false;
        return IsKnownFormLabel(value) || Regex.IsMatch(value, @"^[A-Za-z][A-Za-z /.-]{3,39}$");
    }

    private static bool AllowedValue(string label, string source, string value) =>
        PdfCandidates.TableLabel(value).Length == 0 || label == "category" && IsCategoryValue(value) || IsPropertyValue(source, value);

    private static bool IsCategoryValue(string value) => PdfCandidates.IsCategoryValue(value);
    private static bool IsPropertyValue(string label, string value) => PdfCandidates.TableLabel(label) == "property" && value.Equals("Hotel", StringComparison.OrdinalIgnoreCase);

    private static int[] Regions(JsonElement element)
    {
        if (!element.TryGetProperty("boundingRegions", out var regions)) return [];
        if (regions.ValueKind != JsonValueKind.Array) throw InvalidTable();
        var pages = new List<int>();
        foreach (var region in regions.EnumerateArray())
        {
            if (!region.TryGetProperty("pageNumber", out var number) || !number.TryGetInt32(out var page) || page < 1 || page > PdfImportPolicy.MaxPages) throw InvalidTable();
            if (!pages.Contains(page)) pages.Add(page);
        }
        return pages.ToArray();
    }

    private static (int Start, int End)[] ReadPageSpans(JsonElement page) =>
        page.TryGetProperty("spans", out var spans) ? ReadSpanList(spans) : [];

    private static (int Start, int End)[] ReadSpans(JsonElement cell) =>
        cell.TryGetProperty("spans", out var spans) ? ReadSpanList(spans) : [];

    private static (int Start, int End)[] ReadSpanList(JsonElement spans)
    {
        if (spans.ValueKind != JsonValueKind.Array || spans.GetArrayLength() > 32) throw InvalidTable();
        var ranges = new List<(int Start, int End)>();
        foreach (var span in spans.EnumerateArray()) ranges.Add(RequiredSpan(span));
        return ranges.OrderBy(range => range.Start).ToArray();
    }

    private static (double Left, double Bottom, double Right, double Top)? ReadBox(JsonElement cell, int page)
    {
        if (cell.TryGetProperty("polygon", out var direct) && Box(direct) is { } directBox) return directBox;
        if (!cell.TryGetProperty("boundingRegions", out var regions) || regions.ValueKind != JsonValueKind.Array) return null;
        foreach (var region in regions.EnumerateArray())
        {
            if (!region.TryGetProperty("pageNumber", out var number) || !number.TryGetInt32(out var regionPage) || regionPage != page) continue;
            if (region.TryGetProperty("polygon", out var polygon) && Box(polygon) is { } box) return box;
        }
        return null;
    }

    private static (int Start, int End) RequiredSpan(JsonElement span)
    {
        if (span.ValueKind != JsonValueKind.Object || !span.TryGetProperty("offset", out var offset) || !offset.TryGetInt32(out var start) || start < 0 ||
            !span.TryGetProperty("length", out var length) || !length.TryGetInt32(out var size) || size <= 0 || size > int.MaxValue - start)
            throw InvalidTable();
        return (start, start + size);
    }

    private static (double Left, double Bottom, double Right, double Top)? Box(JsonElement polygon)
    {
        if (polygon.ValueKind != JsonValueKind.Array || polygon.GetArrayLength() < 8 || polygon.GetArrayLength() % 2 != 0) return null;
        double left = double.MaxValue, bottom = double.MaxValue, right = double.MinValue, top = double.MinValue;
        var count = polygon.GetArrayLength();
        for (var index = 0; index < count; index++)
        {
            var point = polygon[index];
            if (point.ValueKind != JsonValueKind.Number || !point.TryGetDouble(out var value)) return null;
            if (index % 2 == 0) { left = Math.Min(left, value); right = Math.Max(right, value); }
            else { bottom = Math.Min(bottom, value); top = Math.Max(top, value); }
        }
        if (right <= left || top <= bottom) return null;
        return (left, -top, right, -bottom);
    }

    private static PdfImportException UnsupportedLayout() => new("pdf_unsupported_layout", "The PDF layout cannot be mapped safely.", 422);
    private static PdfImportException InvalidTable() => new("pdf_provider_unavailable", "The approved Azure layout service returned an invalid table.", 503);
}

public interface IPdfDraftSweep
{
    int Sweep();
    Task RetryCleanup(CancellationToken token) => Task.CompletedTask;
}

public sealed class PdfDraftStore(TimeProvider clock, IWorkerGateway? data = null, ILogger<PdfDraftStore>? logger = null) : IPdfDraftSweep
{
    public const int Capacity = 1000;
    internal const int LogoutCheckLimit = 8;
    internal const int RetryCheckLimit = 8;
    internal static readonly TimeSpan RetryBudget = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan MaxRetryDelay = TimeSpan.FromSeconds(30);
    private readonly Dictionary<string, DraftEntry> entries = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> generations = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Dictionary<int, UploadPin>> pins = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Dictionary<string, bool>> ownership = new(StringComparer.Ordinal);
    private readonly Dictionary<string, LogoutRequest> logoutCleanup = new(StringComparer.Ordinal);
    private readonly Dictionary<string, RetryState> retries = new(StringComparer.Ordinal);
    private static readonly Histogram<double> LogoutCleanupTrips = Observability.Meter.CreateHistogram<double>("travel.pdf_import.logout_cleanup.trips");
    private readonly SemaphoreSlim cleanupGate = new(1, 1);
    private readonly object gate = new();
    // Drafts and pins share an ordering so a logout cutoff is unambiguous even when the clock is unchanged.
    private long sequence;
    private int nextPin;
    private string? lastRetryUser;
    internal Action<string>? BeforeAdmit { get; set; }
    internal int TrackedTrips { get { lock (gate) return generations.Count; } }
    internal int ActivePins(string tripId) { lock (gate) return pins.TryGetValue(tripId, out var tripPins) ? tripPins.Count : 0; }

    internal int Pin(string tripId, string user, string? session = null)
    {
        lock (gate)
        {
            var token = ++nextPin;
            if (!pins.TryGetValue(tripId, out var tripPins)) pins[tripId] = tripPins = [];
            tripPins[token] = new(user, ++sequence, session);
            if (!generations.ContainsKey(tripId)) generations[tripId] = 0;
            return token;
        }
    }

    internal bool IsCurrent(string tripId, string? user, int? token)
    {
        if (user is null || token is null) return false;
        lock (gate) return pins.TryGetValue(tripId, out var tripPins) && tripPins.TryGetValue(token.Value, out var pin) &&
            pin.User == user && !pin.Invalidated;
    }

    internal CancellationToken PinToken(string tripId, string? user, int? token)
    {
        if (user is null || token is null) return new(true);
        lock (gate)
            return pins.TryGetValue(tripId, out var tripPins) && tripPins.TryGetValue(token.Value, out var pin) &&
                pin.User == user && !pin.Invalidated ? pin.Cancellation.Token : new(true);
    }

    internal void PurgeIfCurrent(string tripId, string? user, int? token)
    {
        if (user is null || token is null) return;
        lock (gate)
        {
            if (pins.TryGetValue(tripId, out var tripPins) && tripPins.TryGetValue(token.Value, out var pin) &&
                pin.User == user && !pin.Invalidated)
                foreach (var pending in tripPins.Values)
                    if (pending.User == user) pending.Invalidate();
        }
    }

    internal void Unpin(string tripId, string user)
    {
        lock (gate)
        {
            if (pins.TryGetValue(tripId, out var tripPins))
            {
                var token = tripPins.FirstOrDefault(pin => pin.Value.User == user).Key;
                if (token != 0 && tripPins.Remove(token, out var pin)) pin.Invalidate();
                if (tripPins.Count == 0) pins.Remove(tripId);
            }
            if (pins.ContainsKey(tripId)) return;
            if (entries.Values.Any(entry => entry.Draft.TripId == tripId)) return;
            generations.Remove(tripId);
            ownership.Remove(tripId);
        }
    }

    internal void Unpin(string tripId, string user, int token)
    {
        lock (gate)
        {
            if (pins.TryGetValue(tripId, out var tripPins))
            {
                if (tripPins.TryGetValue(token, out var pin) && pin.User == user && tripPins.Remove(token)) pin.Invalidate();
                if (tripPins.Count == 0) pins.Remove(tripId);
            }
            if (pins.ContainsKey(tripId) || entries.Values.Any(entry => entry.Draft.TripId == tripId)) return;
            generations.Remove(tripId);
            ownership.Remove(tripId);
        }
    }

    internal void RecordAccess(string tripId, string user, string role)
    {
        lock (gate) RecordAccessUnlocked(tripId, user, role);
    }

    private void RecordAccessUnlocked(string tripId, string user, string role)
    {
        if (!ownership.TryGetValue(tripId, out var users)) ownership[tripId] = users = new(StringComparer.Ordinal);
        users[user] = role == "owner";
    }

    public PdfDraft? Create(string tripId, PdfCandidate[] candidates, string[] warnings, DateTimeOffset now)
    {
        lock (gate) return Insert(tripId, candidates, warnings, now);
    }

    internal (PdfDraft? Draft, bool Superseded) Admit(string tripId, PdfCandidate[] candidates, string[] warnings, DateTimeOffset now, int generation)
    {
        BeforeAdmit?.Invoke(tripId);
        lock (gate)
        {
            if (!pins.TryGetValue(tripId, out var tripPins) || !tripPins.TryGetValue(generation, out var pin) || pin.Invalidated)
                return (null, true);
            return (Insert(tripId, candidates, warnings, now, pin.Sequence), false);
        }
    }

    private PdfDraft? Insert(string tripId, PdfCandidate[] candidates, string[] warnings, DateTimeOffset now, long? ordering = null)
    {
        SweepUnlocked();
        if (entries.Count >= Capacity) return null;
        var id = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
        var expires = now.AddMinutes(PdfImportPolicy.RetentionMinutes);
        var draft = new PdfDraft(id, tripId, "pdf", $"pdf:{id}", now, expires, "draft", candidates, warnings);
        var key = Key(tripId, id);
        if (entries.ContainsKey(key)) return null;
        entries.Add(key, new(draft, ordering ?? ++sequence));
        if (!generations.ContainsKey(tripId)) generations[tripId] = 0;
        return draft;
    }

    public PdfDraft? Get(string tripId, string id)
    {
        lock (gate)
        {
            var key = Key(tripId, id);
            if (!entries.TryGetValue(key, out var entry)) return null;
            if (entry.Draft.ExpiresAt <= clock.GetUtcNow())
            {
                entries.Remove(key);
                return null;
            }
            return entry.Draft;
        }
    }

    public PdfReceipt? Delete(string tripId, string id)
    {
        lock (gate)
        {
            var key = Key(tripId, id);
            if (Get(tripId, id) is not { } draft) return null;
            entries.Remove(key);
            return new(draft.Id, draft.Id, "deleted", clock.GetUtcNow());
        }
    }

    public int Count { get { lock (gate) return entries.Count; } }

    public string[] ActiveTrips()
    {
        lock (gate)
        {
            var now = clock.GetUtcNow();
            return entries.Values.Where(entry => entry.Draft.ExpiresAt > now).Select(entry => entry.Draft.TripId)
                .Concat(pins.Keys).Distinct(StringComparer.Ordinal).ToArray();
        }
    }

    internal LogoutScope BeginLogout(string user)
    {
        lock (gate)
        {
            var scope = new LogoutScope(sequence);
            CaptureLogoutUnlocked(scope, user);
            return scope;
        }
    }

    internal LogoutScope StartLogout()
    {
        lock (gate) return new(sequence);
    }

    internal void MarkLogout(LogoutScope scope, string user)
    {
        lock (gate)
        {
            scope.Cutoff = sequence;
            foreach (var trip in ownership)
                if (trip.Value.TryGetValue(user, out var owner)) scope.CutoffOwners[trip.Key] = owner;
            InvalidatePendingUnlocked(user, scope.Cutoff);
        }
    }

    internal string[] LogoutTrips(LogoutScope scope)
    {
        lock (gate)
        {
            var trips = scope.Trips.Keys.ToArray();
            LogoutCleanupTrips.Record(trips.Length, new KeyValuePair<string, object?>("operation", "pdf_import.logout_cleanup"));
            return trips;
        }
    }

    internal void ExtendLogout(LogoutScope scope, string user)
    {
        lock (gate)
        {
            CaptureLogoutUnlocked(scope, user);
        }
    }

    private void CaptureLogoutUnlocked(LogoutScope scope, string user)
    {
        var now = clock.GetUtcNow();
        var trips = entries.Values.Where(entry => entry.Draft.ExpiresAt > now).Select(entry => entry.Draft.TripId)
            .Concat(pins.Keys).Distinct(StringComparer.Ordinal);
        foreach (var trip in trips)
        {
            if (!scope.Trips.ContainsKey(trip))
            {
                scope.Trips.Add(trip, null);
                scope.TripOrder.Add(trip);
            }
        }
    }

    internal void NoteLogoutReadFailed(LogoutScope scope, string trip)
    {
        lock (gate)
        {
            scope.FailedReads.Add(trip);
            if (scope.Trips.ContainsKey(trip)) scope.Trips[trip] = null;
        }
    }

    internal void NoteLogoutUnresolved(LogoutScope scope, HashSet<string> resolved)
    {
        lock (gate)
            foreach (var trip in scope.Trips.Keys)
                if (!resolved.Contains(trip))
                {
                    scope.FailedReads.Add(trip);
                    scope.Trips[trip] = null;
                }
    }

    internal void CompleteLogout(LogoutScope scope, string user)
    {
        lock (gate)
        {
            foreach (var trip in scope.Trips.Keys.ToArray())
                if (scope.Trips[trip] is null && !scope.FailedReads.Contains(trip) && scope.CutoffOwners.TryGetValue(trip, out var owner) && owner)
                    scope.Trips[trip] = true;
            QueueLogoutCleanup(user, scope);
        }
    }

    internal void SetLogoutOwnership(LogoutScope scope, string trip, string? role)
    {
        lock (gate)
        {
            if (scope.Trips.ContainsKey(trip)) scope.Trips[trip] = role == "owner";
        }
    }

    internal void QueueLogoutCleanup(string user) => QueueLogoutCleanup(user, BeginLogout(user));

    internal void QueueLogoutVerification(string user, string session, LogoutScope scope)
    {
        lock (gate)
        {
            scope.VerificationSession = session;
            QueueLogoutCleanup(user, scope);
        }
    }

    internal void QueueLogoutCleanup(string user, LogoutScope scope)
    {
        lock (gate)
        {
            var previous = logoutCleanup.GetValueOrDefault(user);
            if (previous is null) logoutCleanup[user] = new([scope]);
            else
            {
                var scopes = previous.Scopes.Where(item => item.Trips.Count != 0).ToList();
                foreach (var existing in scopes)
                    foreach (var trip in scope.Trips.Keys.ToArray())
                        if (existing.Trips.ContainsKey(trip) && existing.Trips[trip] is null &&
                            scope.Trips[trip] is null && scope.Cutoff >= existing.Cutoff)
                        {
                            existing.Trips.Remove(trip);
                            existing.TripOrder.Remove(trip);
                        }
                scopes.RemoveAll(item => item.Trips.Count == 0);
                if (scope.Trips.Count != 0) scopes.Add(scope);
                if (scopes.Count != 0) logoutCleanup[user] = new(scopes.ToArray()) { LastScope = previous.LastScope };
                else logoutCleanup.Remove(user);
            }
        }
    }

    internal void InvalidatePending(string user) => InvalidatePending(user, long.MaxValue);

    internal void InvalidatePending(string user, long cutoff)
    {
        lock (gate) InvalidatePendingUnlocked(user, cutoff);
    }

    private void InvalidatePendingUnlocked(string user, long cutoff)
    {
        foreach (var trip in pins.Values)
            foreach (var pin in trip.Values)
                if (pin.User == user && pin.Sequence <= cutoff) pin.Invalidate();
    }

    internal void InvalidateSession(string session)
    {
        lock (gate)
            foreach (var trip in pins.Values)
                foreach (var pin in trip.Values)
                    if (pin.Session == session) pin.Invalidate();
    }

    internal void PurgeLogout(string trip, long cutoff)
    {
        lock (gate)
        {
            foreach (var entry in entries.Where(entry => entry.Value.Draft.TripId == trip && entry.Value.Sequence <= cutoff).ToArray())
                entries.Remove(entry.Key);
            if (pins.TryGetValue(trip, out var tripPins))
                foreach (var pin in tripPins.Values)
                    if (pin.Sequence <= cutoff) pin.Invalidate();
            if (tripPins is null && !entries.Values.Any(entry => entry.Draft.TripId == trip))
            {
                generations.Remove(trip);
                ownership.Remove(trip);
            }
        }
    }

    public Task RetryCleanup(CancellationToken token) => RetryCleanup(token, true);

    // The hosted sweeper honors per-user backoff; explicit callers can request an immediate retry.
    Task IPdfDraftSweep.RetryCleanup(CancellationToken token) => RetryCleanup(token, false);

    private async Task RetryCleanup(CancellationToken token, bool force)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
        budget.CancelAfter(RetryBudget);
        await cleanupGate.WaitAsync(budget.Token);
        try
        {
            var started = Stopwatch.StartNew();
            var reads = 0;
            var exhausted = false;
            bool BudgetExhausted() => exhausted || reads >= RetryCheckLimit || budget.IsCancellationRequested || started.Elapsed >= RetryBudget;
            KeyValuePair<string, LogoutRequest>[] requests;
            lock (gate)
            {
                requests = logoutCleanup.Where(item => force || !retries.TryGetValue(item.Key, out var retry) || retry.Next <= clock.GetUtcNow()).ToArray();
                var index = Array.FindIndex(requests, item => item.Key == lastRetryUser);
                if (index >= 0) requests = [.. requests.Skip(index + 1), .. requests.Take(index + 1)];
            }
            if (data is null) return;
            Exception? failure = null;
            var succeeded = false;
            foreach (var (user, request) in requests)
            {
                if (BudgetExhausted()) break;
                Exception? userFailure = null;
                LogoutScope[] scopes;
                lock (gate)
                {
                    var index = request.LastScope is null ? -1 : Array.IndexOf(request.Scopes, request.LastScope);
                    scopes = index < 0 ? request.Scopes : [.. request.Scopes.Skip(index + 1), .. request.Scopes.Take(index + 1)];
                }
                foreach (var scope in scopes)
                {
                    lock (gate) request.LastScope = scope;
                    if (scope.VerificationSession is { } verificationSession)
                    {
                        try
                        {
                            var session = (await data.Query(Sql.PdfLogoutSession, [verificationSession, user], budget.Token)).First;
                            if (session?.OptionalText("revoked_at") is null) continue;
                            lock (gate) scope.VerificationSession = null;
                        }
                        catch (OperationCanceledException) when (token.IsCancellationRequested) { RecordRetryFailure(user, "cancelled"); throw; }
                        catch (Exception exception)
                        {
                            userFailure ??= exception;
                            continue;
                        }
                    }
                    string[] trips;
                    lock (gate)
                    {
                        var index = scope.LastTrip is null ? -1 : scope.TripOrder.IndexOf(scope.LastTrip);
                        trips = index < 0 ? scope.TripOrder.Where(scope.Trips.ContainsKey).ToArray() :
                            scope.TripOrder.Skip(index + 1).Concat(scope.TripOrder.Take(index + 1)).Where(scope.Trips.ContainsKey).ToArray();
                    }
                    foreach (var trip in trips)
                    {
                        bool? owner;
                        lock (gate)
                        {
                            if (!HasBeforeUnlocked(trip, scope.Cutoff)) { scope.Trips.Remove(trip); continue; }
                            owner = scope.Trips[trip];
                        }
                        if (owner is null)
                        {
                            if (BudgetExhausted()) break;
                            reads++;
                            lock (gate) scope.LastTrip = trip;
                            try
                            {
                                var current = (await data.Query(Sql.PdfMember, [trip, user], budget.Token)).First?.Text("role") == "owner";
                                lock (gate)
                                {
                                    scope.FailedReads.Remove(trip);
                                    scope.Trips[trip] = owner = current;
                                }
                            }
                            catch (OperationCanceledException) when (token.IsCancellationRequested) { RecordRetryFailure(user, "cancelled"); throw; }
                            catch (OperationCanceledException exception) when (budget.IsCancellationRequested) { exhausted = true; userFailure ??= exception; lock (gate) scope.FailedReads.Add(trip); break; }
                            catch (Exception exception)
                            {
                                if (token.IsCancellationRequested)
                                {
                                    RecordRetryFailure(user, "cancelled");
                                    throw new OperationCanceledException(token);
                                }
                                if (budget.IsCancellationRequested && !token.IsCancellationRequested)
                                {
                                    exhausted = true;
                                    userFailure ??= new TaskCanceledException("PDF cleanup ownership timed out.", exception);
                                    lock (gate) scope.FailedReads.Add(trip);
                                    break;
                                }
                                userFailure ??= exception;
                                lock (gate) scope.FailedReads.Add(trip);
                                continue;
                            }
                        }
                        if (owner == true) PurgeLogout(trip, scope.Cutoff);
                        lock (gate) scope.Trips.Remove(trip);
                    }
                    if (BudgetExhausted()) break;
                }
                lock (gate)
                {
                    lastRetryUser = user;
                    if (userFailure is not null)
                    {
                        failure ??= userFailure;
                        RecordRetryFailureUnlocked(user, userFailure is OperationCanceledException ? "timeout" : "failed");
                    }
                    else if (!request.Scopes.Any(scope => scope.Trips.Count != 0))
                    {
                        succeeded = true;
                        if (logoutCleanup.TryGetValue(user, out var current) && ReferenceEquals(current, request))
                        {
                            logoutCleanup.Remove(user);
                            retries.Remove(user);
                        }
                    }
                    else if (logoutCleanup.TryGetValue(user, out var active) && ReferenceEquals(active, request))
                    {
                        var remaining = request.Scopes.Where(scope => scope.Trips.Count != 0).ToArray();
                        if (remaining.Length != request.Scopes.Length)
                            logoutCleanup[user] = new(remaining) { LastScope = remaining.Contains(request.LastScope) ? request.LastScope : null };
                    }
                }
                if (BudgetExhausted()) break;
            }
            if (failure is not null)
            {
                if (!succeeded) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
                logger?.LogWarning("PDF draft cleanup {Operation} {Outcome}", "pdf_import.sweep", "failed");
            }
        }
        finally { cleanupGate.Release(); }
    }

    private void RecordRetryFailure(string user, string outcome)
    {
        lock (gate) { lastRetryUser = user; RecordRetryFailureUnlocked(user, outcome); }
    }

    private void RecordRetryFailureUnlocked(string user, string outcome)
    {
        PdfImport.CountCleanup(outcome);
        var previous = retries.GetValueOrDefault(user)?.Failures ?? 0;
        var failures = Math.Min(previous + 1, 5);
        var seconds = failures == 5 ? MaxRetryDelay.TotalSeconds : Math.Pow(2, failures);
        retries[user] = new(failures, clock.GetUtcNow().AddSeconds(seconds));
    }

    public int DeleteTrip(string tripId)
    {
        lock (gate) return DeleteTripUnlocked(tripId);
    }

    private int DeleteTripUnlocked(string tripId)
    {
        generations[tripId] = generations.GetValueOrDefault(tripId) + 1;
        var removed = 0;
        foreach (var entry in entries.Where(entry => entry.Value.Draft.TripId == tripId).ToArray())
            if (entries.Remove(entry.Key)) removed++;
        if (pins.TryGetValue(tripId, out var tripPins))
            foreach (var pin in tripPins.Values) pin.Invalidate();
        else
        {
            generations.Remove(tripId);
            ownership.Remove(tripId);
        }
        return removed;
    }

    public int Sweep()
    {
        lock (gate) return SweepUnlocked();
    }

    private int SweepUnlocked()
    {
        var now = clock.GetUtcNow();
        var removed = 0;
        foreach (var entry in entries.ToArray())
            if (entry.Value.Draft.ExpiresAt <= now && entries.Remove(entry.Key)) removed++;
        var live = new HashSet<string>(pins.Keys, StringComparer.Ordinal);
        foreach (var entry in entries.Values) live.Add(entry.Draft.TripId);
        foreach (var trip in generations.Keys.ToArray())
            if (!live.Contains(trip)) generations.Remove(trip);
        foreach (var trip in ownership.Keys.ToArray())
            if (!live.Contains(trip)) ownership.Remove(trip);
        return removed;
    }

    private bool HasBeforeUnlocked(string trip, long cutoff) =>
        entries.Values.Any(entry => entry.Draft.TripId == trip && entry.Sequence <= cutoff && entry.Draft.ExpiresAt > clock.GetUtcNow()) ||
        pins.TryGetValue(trip, out var tripPins) && tripPins.Values.Any(pin => pin.Sequence <= cutoff && !pin.Invalidated);

    private static string Key(string tripId, string id) => $"pdf-draft:{tripId}:{id}";

    private sealed record DraftEntry(PdfDraft Draft, long Sequence);
    private sealed class UploadPin(string user, long sequence, string? session)
    {
        public string User { get; } = user;
        public long Sequence { get; } = sequence;
        public string? Session { get; } = session;
        public bool Invalidated { get; set; }
        public CancellationTokenSource Cancellation { get; } = new();
        public void Invalidate()
        {
            if (Invalidated) return;
            Invalidated = true;
            _ = Cancellation.CancelAsync();
        }
    }
    internal sealed class LogoutScope(long cutoff)
    {
        public long Cutoff { get; set; } = cutoff;
        public Dictionary<string, bool?> Trips { get; } = new(StringComparer.Ordinal);
        public List<string> TripOrder { get; } = [];
        public string? LastTrip { get; set; }
        public Dictionary<string, bool> CutoffOwners { get; } = new(StringComparer.Ordinal);
        public HashSet<string> FailedReads { get; } = new(StringComparer.Ordinal);
        public string? VerificationSession { get; set; }
    }
    private sealed class LogoutRequest(LogoutScope[] scopes)
    {
        public LogoutScope[] Scopes { get; } = scopes;
        public LogoutScope? LastScope { get; set; }
    }
    private sealed record RetryState(int Failures, DateTimeOffset Next);
}

public sealed class PdfDraftSweeper(IPdfDraftSweep store, TimeProvider? clock = null, ILogger<PdfDraftSweeper>? logger = null) : BackgroundService
{
    public PdfDraftSweeper(IPdfDraftSweep store, ILogger<PdfDraftSweeper> logger) : this(store, null, logger) { }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1), clock ?? TimeProvider.System);
        Task? retry = null;
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                try
                {
                    store.Sweep();
                    if (retry is not null && retry.IsCompleted) { await retry; retry = null; }
                    retry ??= Retry(stoppingToken);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { throw; }
                catch (Exception) { logger?.LogWarning("PDF draft cleanup {Operation} {Outcome}", "pdf_import.sweep", "failed"); }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
        finally { if (retry is not null) await retry; }

        async Task Retry(CancellationToken token)
        {
            try { await store.RetryCleanup(token); }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception) { logger?.LogWarning("PDF draft cleanup {Operation} {Outcome}", "pdf_import.sweep", "failed"); }
        }
    }
}

public static class PdfCandidates
{
    private const int MaxEvidence = 180;
    private static readonly Regex Separator = new(@"^\s*(?<key>.+?)\s*(?::|\||\t)\s*(?<value>.*)$", RegexOptions.CultureInvariant);
    private static readonly Regex Offset = new(@"^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}(?::\d{2})?(?:Z|[+-]\d{2}:\d{2})$", RegexOptions.CultureInvariant);
    private static readonly Regex Code = new(@"^[A-Z]{3}$", RegexOptions.CultureInvariant);
    private static readonly Regex Number = new(@"^[A-Z0-9]{2,3}\s?\d{1,4}[A-Z]?$", RegexOptions.CultureInvariant);
    private static readonly string[] Fields = ["category", "origin", "destination", "flightNumber", "startsAtUtc", "endsAtUtc", "timeZone", "property", "checkInDate", "checkOutDate"];

    public static PdfCandidate[] Extract(PdfPage[] pages, CancellationToken token = default)
    {
        var work = new AzurePdfLayoutProvider.PdfLayoutWork(token);
        var candidates = new List<PdfCandidate>();
        var current = new List<PdfField>();
        var currentType = "";
        var currentPage = 0;
        var occurrence = 0;
        var pending = "";
        var privateValues = new PrivateValues(work);
        var seenPrivate = new HashSet<AzurePdfLayoutProvider.PdfPrivateValue>();
        foreach (var page in pages)
            foreach (var privateValue in page.PrivateValues)
                if (seenPrivate.Add(privateValue)) privateValues.AddEmbedded(privateValue);
        foreach (var page in pages)
        {
            for (var index = 0; index < page.Lines.Length; index++)
            {
                work.Charge(1);
                var raw = page.Lines[index];
                if (raw.Length > 512) continue;
                var match = Separator.Match(raw);
                var label = match.Success ? match.Groups["key"].Value : raw;
                var placement = page.PlacementAt(index);
                var embeddedText = match.Success ? match.Groups["value"].Value : raw;
                foreach (var (privateLabel, privateValue) in AzurePdfLayoutProvider.EmbeddedPrivatePairs(raw))
                    if (privateValue.Length != 0) privateValues.Add(privateValue, privateLabel, placement);
                if (AzurePdfLayoutProvider.EmbeddedPrivateLabel(embeddedText) is { } embedded)
                {
                    var embeddedValue = AzurePdfLayoutProvider.EmbeddedPrivateValue(embeddedText);
                    if (embeddedValue is not null) privateValues.AddEmbedded(new(embedded, embeddedValue, placement));
                    var parts = new List<string>();
                    if (embeddedValue is not null) parts.Add(embeddedValue);
                    var length = embeddedValue?.Length ?? 0;
                    for (var nextIndex = index + 1; nextIndex < page.Lines.Length; nextIndex++)
                    {
                        work.Charge(1);
                        var next = page.Lines[nextIndex].Trim();
                        if (next.Length is 0 or > 180 || Separator.IsMatch(next) || Normalize(next).Length != 0 ||
                            AzurePdfLayoutProvider.IsKnownFormLabel(next) || AzurePdfLayoutProvider.KnownLabelPrefix(next) is not null)
                            break;
                        if (length + next.Length + (length == 0 ? 0 : 1) > 180) break;
                        length += next.Length + (length == 0 ? 0 : 1);
                        parts.Add(next);
                        privateValues.Add(next, embedded, page.PlacementAt(nextIndex));
                    }
                    if (parts.Count != 0) privateValues.Add(string.Join(' ', parts), embedded, placement);
                }
                var privatePrefix = AzurePdfLayoutProvider.KnownLabelPrefix(raw);
                if (AzurePdfLayoutProvider.IsKnownFormLabel(label) || privatePrefix is not null ||
                    match.Success && AzurePdfLayoutProvider.IsUnsupportedPairLabel(label) && Normalize(label).Length == 0)
                {
                    var parts = new List<string>();
                    if (match.Success && match.Groups["value"].Value.Trim() is { Length: > 0 } inline)
                        parts.Add(inline);
                    else if (!match.Success && !AzurePdfLayoutProvider.IsKnownFormLabel(raw) &&
                        privatePrefix is { } prefix && raw.Trim().Length > prefix.Length)
                    {
                        var suffix = AzurePdfLayoutProvider.ValueAfter(raw, prefix);
                        if (suffix is not null) parts.Add(suffix);
                    }
                    var privateLabel = match.Success ? label : privatePrefix ?? label;
                    if (parts.Count != 0) privateValues.Add(string.Join(' ', parts), privateLabel, placement);
                    var length = parts.Sum(part => part.Length) + Math.Max(0, parts.Count - 1);
                    for (var nextIndex = index + 1; nextIndex < page.Lines.Length; nextIndex++)
                    {
                        work.Charge(1);
                        var next = page.Lines[nextIndex].Trim();
                        if (next.Length is 0 or > 180 || Separator.IsMatch(next) || Normalize(next).Length != 0 ||
                            AzurePdfLayoutProvider.IsKnownFormLabel(next) || AzurePdfLayoutProvider.KnownLabelPrefix(next) is not null)
                            break;
                        if (length + next.Length + (length == 0 ? 0 : 1) > 180) break;
                        length += next.Length + (length == 0 ? 0 : 1);
                        parts.Add(next);
                        privateValues.Add(next, privateLabel, page.PlacementAt(nextIndex));
                    }
                    if (parts.Count != 0) privateValues.Add(string.Join(' ', parts), privateLabel, placement);
                }
            }
        }
        foreach (var page in pages)
        {
            if (pending == "category")
            {
                if (current.Count != 0) Finish();
                currentType = "";
            }
            pending = "";
            if (page.Page < 1 || page.Lines.Length > 400) throw new PdfImportException("pdf_too_complex", "The PDF text exceeds the safe extraction limit.");
            for (var line = 0; line < page.Lines.Length; line++)
            {
                var raw = page.Lines[line];
                work.Charge(1);
                if (raw.Length > 512) throw new PdfImportException("pdf_too_complex", "The PDF text exceeds the safe extraction limit.");
                var match = Separator.Match(raw);
                var rawLabel = match.Success ? Normalize(match.Groups["key"].Value) : Normalize(raw);
                var categoryValue = pending == "category" && IsCategoryValue(raw);
                if (pending.Length != 0 && AzurePdfLayoutProvider.IsKnownFormLabel(match.Success ? match.Groups["key"].Value : raw))
                {
                    if (pending == "category")
                    {
                        if (current.Count != 0) Finish();
                        currentType = "";
                    }
                    pending = "";
                    continue;
                }
                if (pending == "category" && raw.Trim().Length == 0)
                {
                    if (current.Count != 0) Finish();
                    currentType = "";
                    pending = "";
                    continue;
                }
                if (pending == "category" && !(raw.Length <= 180 && (rawLabel.Length == 0 || categoryValue)))
                {
                    if (current.Count != 0) Finish();
                    currentType = "";
                    pending = "";
                }
                if (pending.Length != 0 && raw.Length > 180 && rawLabel.Length == 0) { pending = ""; continue; }
                if (pending.Length != 0 && raw.Length <= 180 && (rawLabel.Length == 0 || categoryValue))
                {
                    Add(pending, raw.Trim(), page, line, $"{pending}: {raw.Trim()}");
                    pending = "";
                    continue;
                }
                if (!match.Success)
                {
                    var label = Normalize(raw);
                    if (label.Length != 0) pending = label;
                    continue;
                }
                var key = Normalize(match.Groups["key"].Value);
                var value = match.Groups["value"].Value.Trim();
                if (key.Length != 0 && value.Length == 0) { pending = key; continue; }
                pending = "";
                if (key == "category" && value.Length > 0)
                {
                    Category(value, page.Page, raw);
                    continue;
                }
                Add(key, value, page, line, raw);
            }
        }
        if (pending == "category")
        {
            if (current.Count != 0) Finish();
            currentType = "";
        }
        if (current.Count != 0) Finish();
        return candidates.ToArray();

        void Add(string key, string value, PdfPage page, int line, string raw)
        {
            if (key == "category") { if (value.Length != 0) Category(value, page.Page, raw); return; }
            if (currentType.Length == 0 || !Fields.Contains(key) || value.Length == 0) return;
            if (AzurePdfLayoutProvider.KnownPrivateFragment(value, null)) return;
            if (privateValues.Excludes(key, value, page, line)) return;
            if (Supported(key, value) && key is "startsAtUtc" or "endsAtUtc") value = TripImport.UtcText(TripImport.ToUtc(value));
            var field = current.FindIndex(item => item.Name == key);
            if (field >= 0)
            {
                if (current[field].Value != value && current[field].Value is not null) current[field] = current[field] with { Value = null, Confidence = null };
                return;
            }
            if (Supported(key, value))
                current.Add(new(key, value, key == "property" ? 0.75 : 0.9, Evidence(page.Page, raw)));
            else if (value.Length > 0)
                current.Add(new(key, null, null, new(page.Page, $"{key}: [unparsed]")));
        }

        void Category(string value, int page, string raw)
        {
            var type = value.ToLowerInvariant() switch { "flight" => "flight", "lodging" or "hotel" => "lodging", "ground" or "ground transport" => "ground", _ => "" };
            if (current.Count != 0) Finish();
            currentType = type;
            currentPage = page;
            occurrence++;
            if (type.Length == 0) return;
            current.Add(new("category", type, 0.95, Evidence(page, raw)));
        }

        void Finish()
        {
            if (currentType.Length != 0)
            {
                var required = currentType switch
                {
                    "flight" => new[] { "origin", "destination", "flightNumber", "startsAtUtc" },
                    "lodging" => ["property", "checkInDate", "checkOutDate"],
                    _ => ["origin", "destination", "startsAtUtc"]
                };
                var unknowns = required.Where(field => current.All(item => item.Name != field || item.Value is null))
                    .Concat(current.Where(field => field.Value is null).Select(field => field.Name)).Distinct(StringComparer.Ordinal).ToArray();
                var identityFields = currentType switch
                {
                    "flight" => new[] { "flightNumber", "startsAtUtc", "origin", "destination" },
                    "lodging" => ["property", "checkInDate", "checkOutDate"],
                    _ => ["origin", "destination", "startsAtUtc"]
                };
                var identity = identityFields.Select(field => current.FirstOrDefault(item => item.Name == field)?.Value).ToArray();
                var valueKey = identity.All(value => value is not null) ? string.Join("|", identity) : $"{currentPage}:{occurrence}";
                var id = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(currentType + ":" + valueKey)).AsSpan(0, 8)).ToLowerInvariant();
                if (candidates.FindIndex(item => item.Key == id) is var existing && existing >= 0)
                {
                    var prior = candidates[existing];
                    if (prior.Fields.Length != current.Count || prior.Fields.Any(field => current.All(item => item.Name != field.Name || item.Value != field.Value)))
                    {
                        var merged = prior.Fields.Select(field => current.FirstOrDefault(item => item.Name == field.Name) is { } next && next.Value != field.Value ?
                            field with { Value = null, Confidence = null } : field).ToList();
                        merged.AddRange(current.Where(field => merged.All(item => item.Name != field.Name)));
                        var conflicts = required.Where(field => merged.All(item => item.Name != field || item.Value is null))
                            .Concat(merged.Where(field => field.Value is null).Select(field => field.Name)).Distinct(StringComparer.Ordinal).ToArray();
                        candidates[existing] = prior with { Fields = merged.ToArray(), Unknowns = conflicts };
                    }
                }
                else
                {
                    if (candidates.Count >= PdfImportPolicy.MaxCandidates) throw new PdfImportException("pdf_too_many_candidates", "The PDF exceeds 100 candidates.");
                    candidates.Add(new(id, currentType, "unverified", current.ToArray(), unknowns));
                }
            }
            current.Clear();
        }
    }

    private static PdfEvidence Evidence(int page, string raw)
    {
        var separator = raw.IndexOfAny([':', '|', '\t']);
        var key = separator >= 0 ? raw[..separator].Trim() : "";
        var value = separator >= 0 ? raw[(separator + 1)..].Trim() : raw.Trim();
        if (value.Length > MaxEvidence) value = value[..MaxEvidence];
        return new(page, $"{key}: {value}".Trim());
    }

    private sealed class PrivateValues(AzurePdfLayoutProvider.PdfLayoutWork work)
    {
        private readonly Dictionary<string, HashSet<AzurePdfLayoutProvider.PdfPlacement>> exact = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, HashSet<AzurePdfLayoutProvider.PdfPlacement>> referenceValues = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, HashSet<AzurePdfLayoutProvider.PdfPlacement>> nameValues = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, HashSet<AzurePdfLayoutProvider.PdfPlacement>> fragments = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, HashSet<AzurePdfLayoutProvider.PdfPlacement>> suffixFragments = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, HashSet<string>> names = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, HashSet<string>> references = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, HashSet<AzurePdfLayoutProvider.PdfPrivateValue>> embeddedReferences = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, HashSet<AzurePdfLayoutProvider.PdfPrivateValue>> embeddedNames = new(StringComparer.OrdinalIgnoreCase);
        public void Add(string value, string label, AzurePdfLayoutProvider.PdfPlacement placement)
        {
            var normalized = AzurePdfLayoutProvider.NormalizeSpace(value);
            if (normalized.Length is 0 or > 512) return;
            AddPlacement(exact, normalized, placement);
            var reference = IsReference(label);
            var tokens = Tokens(normalized);
            if (reference)
            {
                var canonical = Canonical(normalized);
                if (canonical.Length == 0) return;
                var first = !referenceValues.ContainsKey(canonical);
                AddPlacement(referenceValues, canonical, placement);
                if (!first) return;
                for (var width = 1; width <= Math.Min(3, canonical.Length); width++)
                    for (var index = 0; index + width <= canonical.Length; index++)
                    {
                        work.Charge(1);
                        Index(references, canonical.Substring(index, width), canonical);
                    }
            }
            else
            {
                AddPlacement(nameValues, normalized, placement);
                if (tokens.Length != 0) Index(names, tokens[0], normalized);
                foreach (var token in tokens)
                {
                    work.Charge(1);
                    if (token.Length >= 2) AddPlacement(fragments, token, placement);
                }
                foreach (var token in tokens.Skip(tokens.Length > 1 ? 1 : 0))
                    if (token.Length >= 2) AddPlacement(suffixFragments, token, placement);
            }
        }
        public void AddEmbedded(AzurePdfLayoutProvider.PdfPrivateValue value)
        {
            var normalized = AzurePdfLayoutProvider.NormalizeSpace(value.Value);
            if (normalized.Length is 0 or > 512) return;
            if (IsReference(value.Label))
            {
                var canonical = Canonical(normalized);
                if (canonical.Length == 0) return;
                for (var width = 1; width <= Math.Min(3, canonical.Length); width++)
                    for (var index = 0; index + width <= canonical.Length; index++)
                    {
                        work.Charge(1);
                        IndexEmbedded(embeddedReferences, canonical.Substring(index, width), value);
                    }
            }
            else foreach (var token in Tokens(normalized))
            {
                work.Charge(1);
                IndexEmbedded(embeddedNames, token, value);
            }
        }
        public bool Excludes(string field, string value, PdfPage page, int line)
        {
            value = AzurePdfLayoutProvider.NormalizeSpace(value);
            var placement = page.PlacementAt(line);
            var temporal = (field is "startsAtUtc" or "endsAtUtc" or "checkInDate" or "checkOutDate") && Supported(field, value);
            if (exact.TryGetValue(value, out var exactPlacements) && OverlapsPlacement(exactPlacements, placement)) return true;
            if (EmbeddedExcludes(field, value, placement)) return true;
            var tokens = Tokens(value);
            if (tokens.Length == 1 && tokens[0].Length >= 2 && fragments.TryGetValue(tokens[0], out var fragmentPlacements) &&
                OverlapsPlacement(fragmentPlacements, placement)) return true;
            if (field == "property" && tokens.Length > 1 && tokens.Any(token => token.Length >= 2 &&
                suffixFragments.TryGetValue(token, out var suffixPlacements) &&
                OverlapsPlacement(suffixPlacements, placement))) return true;
            for (var index = 0; index < tokens.Length; index++)
            {
                if (names.TryGetValue(tokens[index], out var matching))
                    foreach (var name in matching)
                    {
                        work.Charge(1);
                        var nameTokens = Tokens(name);
                        if (index + nameTokens.Length <= tokens.Length && nameTokens.Where((token, offset) =>
                            !token.Equals(tokens[index + offset], StringComparison.OrdinalIgnoreCase)).Any() == false &&
                            nameValues.TryGetValue(name, out var namePlacements) &&
                            OverlapsPlacement(namePlacements, placement)) return true;
                    }
            }
            var canonical = Canonical(value);
            for (var width = 1; width <= Math.Min(3, canonical.Length); width++)
                for (var index = 0; index + width <= canonical.Length; index++)
            {
                work.Charge(1);
                if (!references.TryGetValue(canonical.Substring(index, width), out var matching)) continue;
                foreach (var reference in matching)
                {
                    work.Charge(1);
                    if ((reference.Contains(canonical, StringComparison.OrdinalIgnoreCase) || canonical.Contains(reference, StringComparison.OrdinalIgnoreCase) ||
                        !temporal && TokenBoundedReference(value, reference)) &&
                        referenceValues.TryGetValue(reference, out var referencePlacements) &&
                        OverlapsPlacement(referencePlacements, placement)) return true;
                }
            }
            return false;
        }
        private bool EmbeddedExcludes(string field, string value, AzurePdfLayoutProvider.PdfPlacement placement)
        {
            var canonical = Canonical(value);
            for (var width = 1; width <= Math.Min(3, canonical.Length); width++)
                for (var index = 0; index + width <= canonical.Length; index++)
            {
                work.Charge(1);
                if (!embeddedReferences.TryGetValue(canonical.Substring(index, width), out var values)) continue;
                foreach (var privateValue in values)
                {
                    work.Charge(1);
                    if (AzurePdfLayoutProvider.SeparatePlacements(privateValue.Placement, placement)) continue;
                    var temporal = (field is "startsAtUtc" or "endsAtUtc" or "checkInDate" or "checkOutDate") && Supported(field, value);
                    if (AzurePdfLayoutProvider.NormalizeSpace(privateValue.Value).Equals(value, StringComparison.OrdinalIgnoreCase) ||
                        Canonical(privateValue.Value).Contains(canonical, StringComparison.OrdinalIgnoreCase) ||
                        canonical.Contains(Canonical(privateValue.Value), StringComparison.OrdinalIgnoreCase) ||
                        !temporal && TokenBoundedReference(value, Canonical(privateValue.Value)))
                        return true;
                }
            }
            var tokens = Tokens(value);
            for (var index = 0; index < tokens.Length; index++)
            {
                if (!embeddedNames.TryGetValue(tokens[index], out var values)) continue;
                foreach (var privateValue in values)
                {
                    work.Charge(1);
                    work.Charge(1);
                    if (AzurePdfLayoutProvider.SeparatePlacements(privateValue.Placement, placement)) continue;
                    var privateTokens = Tokens(privateValue.Value);
                    if (tokens.Length == 1 && privateTokens.Any(token => token.Equals(tokens[0], StringComparison.OrdinalIgnoreCase)) ||
                        field == "property" && (
                        tokens.Length > 1 && tokens.Any(token => token.Length >= 2 && privateTokens.Skip(privateTokens.Length > 1 ? 1 : 0)
                            .Any(privateToken => privateToken.Equals(token, StringComparison.OrdinalIgnoreCase)))) ||
                        index + privateTokens.Length <= tokens.Length && privateTokens.Where((token, offset) =>
                            !token.Equals(tokens[index + offset], StringComparison.OrdinalIgnoreCase)).Any() == false)
                        return true;
                }
            }
            return false;
        }
        private bool OverlapsPlacement(HashSet<AzurePdfLayoutProvider.PdfPlacement> placements, AzurePdfLayoutProvider.PdfPlacement placement)
        {
            foreach (var privatePlacement in placements)
            {
                work.Charge(1);
                if (!AzurePdfLayoutProvider.SeparatePlacements(privatePlacement, placement)) return true;
            }
            return false;
        }
        private static bool TokenBoundedReference(string value, string referenceCanonical)
        {
            if (referenceCanonical.Length < 2) return false;
            foreach (var token in Tokens(value))
            {
                var canonical = Canonical(token);
                if (canonical.Length >= 2 && (referenceCanonical.StartsWith(canonical, StringComparison.Ordinal) ||
                    canonical.StartsWith(referenceCanonical, StringComparison.Ordinal)))
                    return true;
            }
            return false;
        }
        private static bool IsReference(string label)
        {
            var value = AzurePdfLayoutProvider.NormalizeSpace(label.Trim().TrimEnd(':').Replace('-', ' '));
            var suffix = value.LastIndexOf(' ');
            if (suffix > 0 && suffix + 1 < value.Length && value[(suffix + 1)..].TrimStart('#').All(char.IsDigit)) value = value[..suffix];
            return value.ToLowerInvariant() is "booking reference" or "booking ref" or "booking number" or "confirmation number" or "confirmation code" or "passport number" or "passport" or "pnr";
        }
        private static string Canonical(string value) => string.Concat(value.Where(char.IsLetterOrDigit)).ToUpperInvariant();
        private static string[] Tokens(string value) => PrivateTokens(value);
        private static void AddPlacement(Dictionary<string, HashSet<AzurePdfLayoutProvider.PdfPlacement>> index, string key, AzurePdfLayoutProvider.PdfPlacement placement)
        {
            if (!index.TryGetValue(key, out var values)) index[key] = values = [];
            values.Add(placement);
        }
        private static void IndexEmbedded(Dictionary<string, HashSet<AzurePdfLayoutProvider.PdfPrivateValue>> index, string key, AzurePdfLayoutProvider.PdfPrivateValue value)
        {
            if (!index.TryGetValue(key, out var values)) index[key] = values = [];
            values.Add(value);
        }
        private static void Index(Dictionary<string, HashSet<string>> index, string key, string value)
        {
            if (!index.TryGetValue(key, out var values)) index[key] = values = new(StringComparer.OrdinalIgnoreCase);
            values.Add(value);
        }
    }

    internal static string[] PrivateTokens(string value) => Regex.Matches(value, @"[\p{L}\p{N}]+").Select(match => match.Value).ToArray();

    private static string Normalize(string value) => value.Trim().ToLowerInvariant().Replace(" ", "").Replace("-", "") switch
    {
        "category" or "type" => "category",
        "origin" or "from" => "origin",
        "destination" or "to" => "destination",
        "flightnumber" or "flight" => "flightNumber",
        "startsatutc" or "departure" => "startsAtUtc",
        "endsatutc" or "arrival" => "endsAtUtc",
        "timezone" => "timeZone",
        "property" or "hotel" => "property",
        "checkindate" or "checkin" => "checkInDate",
        "checkoutdate" or "checkout" => "checkOutDate",
        _ => ""
    };

    internal static string TableLabel(string value) => Normalize(value.TrimEnd().TrimEnd(':'));
    internal static bool IsCategoryValue(string value) => value.Trim().ToLowerInvariant() is "flight" or "lodging" or "hotel" or "ground" or "ground transport";

    internal static bool Supported(string key, string value)
    {
        if (value.Length is 0 or > 180) return false;
        if (key is "startsAtUtc" or "endsAtUtc") return Offset.IsMatch(value) && DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.None, out _);
        if (key is "checkInDate" or "checkOutDate") return DateOnly.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _);
        if (key is "origin" or "destination") return Code.IsMatch(value);
        if (key == "flightNumber") return Number.IsMatch(value);
        if (key == "timeZone")
        {
            try { _ = TimeZoneInfo.FindSystemTimeZoneById(value); return true; } catch (Exception exception) when (exception is TimeZoneNotFoundException or InvalidTimeZoneException) { return false; }
        }
        return key == "property" && value.All(character => char.IsLetterOrDigit(character) || char.IsWhiteSpace(character) || character is '-' or '.' or '\'');
    }
}
