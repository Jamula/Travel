using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using System.Threading.RateLimiting;
using Microsoft.Extensions.Options;

namespace Travel.Api;

public sealed record FeedbackRequest(string? Kind, string? Title, string? Details, string? Token);
public sealed record FeedbackSubmission(int Status, string? IssueUrl = null, string? Error = null);

public sealed class FeedbackService(IHttpClientFactory clients, IOptions<TravelOptions> options)
{
    private const int MaxBytes = 32 * 1024;
    private const string IssueEndpoint = "https://api.github.com/repos/Jamula/Travel/issues";
    private const string TurnstileEndpoint = "https://challenges.cloudflare.com/turnstile/v0/siteverify";
    private static readonly Regex IssueUrl = new(@"^https://github\.com/Jamula/Travel/issues/[0-9]+$", RegexOptions.CultureInvariant);
    private static readonly Regex ChallengeToken = new(@"^[A-Za-z0-9_.=-]{10,4096}$", RegexOptions.CultureInvariant);
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private static readonly PartitionedRateLimiter<string> McpLimiter = PartitionedRateLimiter.Create<string, string>(actor =>
        RateLimitPartition.GetFixedWindowLimiter(actor, _ => new FixedWindowRateLimiterOptions
        {
            PermitLimit = 5, Window = TimeSpan.FromMinutes(1), QueueLimit = 0, AutoReplenishment = true
        }));

    public IResult Availability() => Http.Json(new
    {
        enabled = Configured,
        siteKey = Configured ? options.Value.FeedbackTurnstileSiteKey : null
    });

    public async Task<IResult> Submit(HttpContext context, CancellationToken cancellationToken)
    {
        if (!Configured) return Failure(503, "Feedback is unavailable.");
        var origin = context.Request.Headers.Origin.ToString();
        if (context.Request.Headers.Origin.Count != 1 || !options.Value.AllowedOrigins.Contains(origin, StringComparer.Ordinal) ||
            options.Value.FeedbackOrigin is { } expectedOrigin && origin != expectedOrigin)
            return Failure(403, "Origin not allowed.");
        if (!context.Request.ContentType?.StartsWith("application/json", StringComparison.OrdinalIgnoreCase) ?? true)
            return Failure(415, "JSON is required.");

        FeedbackRequest? request;
        try
        {
            if (context.Request.ContentLength > MaxBytes) return Failure(413, "Feedback is too large.");
            using var buffer = new MemoryStream();
            var chunk = new byte[4096];
            while (true)
            {
                var read = await context.Request.Body.ReadAsync(chunk, cancellationToken);
                if (read == 0) break;
                if (buffer.Length + read > MaxBytes) return Failure(413, "Feedback is too large.");
                buffer.Write(chunk, 0, read);
            }
            request = JsonSerializer.Deserialize<FeedbackRequest>(buffer.ToArray(), JsonOptions);
        }
        catch (JsonException) { return Failure(400, "Invalid feedback."); }
        catch (BadHttpRequestException) { return Failure(400, "Invalid feedback."); }

        if (request is null || request.Kind is not ("Bug" or "Feature" or "General") ||
            request.Title?.Trim() is not { Length: >= 3 and <= 120 } title ||
            request.Details?.Trim() is not { Length: >= 10 and <= 4000 } details ||
            request.Token is null || !ChallengeToken.IsMatch(request.Token))
            return Failure(400, "Check the feedback fields and verification.");

        var client = clients.CreateClient("feedback");
        try
        {
            var fields = new Dictionary<string, string> { ["response"] = request.Token };
            if (options.Value.FeedbackGatewayUrl is null) fields["secret"] = options.Value.FeedbackTurnstileSecret!;
            using var verification = await client.PostAsync(FeedbackUrl("turnstile", TurnstileEndpoint), new FormUrlEncodedContent(fields), cancellationToken);
            if (!verification.IsSuccessStatusCode) return Failure(503, "Verification is unavailable.");
            var check = await verification.Content.ReadFromJsonAsync<TurnstileResult>(cancellationToken);
            if (check?.Success != true || check.Action != "travel_feedback" || check.Hostname != new Uri(origin).Host)
                return Failure(403, "Verification failed. Please try again.");
        }
        catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException or JsonException)
        {
            return Failure(503, "Verification is unavailable.");
        }

        var submission = await CreateIssue(request.Kind!, title, details, "Submitted through the Jamula Travel public feedback form.", cancellationToken);
        return submission.IssueUrl is { } issueUrl ? Http.Json(new { issueUrl }, submission.Status) : Failure(submission.Status, submission.Error!);
    }

    public async Task<FeedbackSubmission> SubmitMcp(string? kind, string? title, string? details, bool publish, string actor, CancellationToken token)
    {
        if (!publish) return new(400, Error: "Explicit publish=true consent is required for a public GitHub issue.");
        if (kind is not ("Bug" or "Feature" or "General") || title?.Trim() is not { Length: >= 3 and <= 120 } cleanTitle ||
            details?.Trim() is not { Length: >= 10 and <= 4000 } cleanDetails)
            return new(400, Error: "Check the feedback fields.");
        using var lease = await McpLimiter.AcquireAsync(actor, cancellationToken: token);
        if (!lease.IsAcquired) return new(429, Error: "Feedback is temporarily limited. Try again shortly.");
        if (!GitHubConfigured) return new(503, Error: "Feedback is unavailable. Open https://github.com/Jamula/Travel/issues/new to submit directly.");
        return await CreateIssue(kind, cleanTitle, cleanDetails, "Submitted through authenticated Jamula Travel MCP feedback.", token);
    }

    private async Task<FeedbackSubmission> CreateIssue(string kind, string title, string details, string source, CancellationToken cancellationToken)
    {
        var issueBody = $"## Type\n{kind}\n\n## Feedback\n{details}\n\n---\n{source}\n";
        try
        {
            var client = clients.CreateClient("feedback");
            using var issue = new HttpRequestMessage(HttpMethod.Post, FeedbackUrl("issues", IssueEndpoint));
            if (options.Value.FeedbackGatewayUrl is null)
                issue.Headers.Authorization = new AuthenticationHeaderValue("Bearer", options.Value.FeedbackGitHubToken);
            issue.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
            issue.Headers.UserAgent.ParseAdd("Jamula-Travel-Feedback");
            issue.Headers.Add("X-GitHub-Api-Version", "2022-11-28");
            issue.Content = JsonContent.Create(new { title = $"[User feedback] [{kind}] {title}", body = issueBody });
            using var created = await client.SendAsync(issue, cancellationToken);
            if (created.StatusCode != HttpStatusCode.Created) return new(502, Error: "Issue creation is unavailable. Your text is still here; try again.");
            var result = await created.Content.ReadFromJsonAsync<GitHubIssue>(cancellationToken);
            if (result?.HtmlUrl is not { } url || !IssueUrl.IsMatch(url))
                return new(502, Error: "Issue creation could not be confirmed. Your text is still here; check GitHub before retrying.");
            return new(201, url);
        }
        catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException or JsonException)
        {
            return new(502, Error: "Issue creation could not be confirmed. Your text is still here; check GitHub before retrying.");
        }
    }

    private bool Configured => !string.IsNullOrWhiteSpace(options.Value.FeedbackTurnstileSiteKey) &&
        (options.Value.FeedbackGatewayUrl is not null ? options.Value.FeedbackConfigured :
            !string.IsNullOrWhiteSpace(options.Value.FeedbackTurnstileSecret) && !string.IsNullOrWhiteSpace(options.Value.FeedbackGitHubToken));
    private bool GitHubConfigured => options.Value.FeedbackGatewayUrl is not null
        ? options.Value.FeedbackGitHubConfigured || options.Value.FeedbackConfigured
        : !string.IsNullOrWhiteSpace(options.Value.FeedbackGitHubToken);

    private string FeedbackUrl(string path, string direct) => options.Value.FeedbackGatewayUrl is { } gateway
        ? $"{gateway.TrimEnd('/')}/{path}" : direct;

    private static IResult Failure(int status, string message) => Http.Json(new { error = message }, status);
    private sealed record TurnstileResult(bool Success, string? Action, string? Hostname);
    private sealed record GitHubIssue([property: JsonPropertyName("html_url")] string? HtmlUrl);
}
