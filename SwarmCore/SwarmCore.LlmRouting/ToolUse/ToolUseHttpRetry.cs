using System.Net;
using System.Net.Http;
using Microsoft.Extensions.Logging;
using SwarmCore.Abstractions.LlmRouting;

namespace SwarmCore.LlmRouting.ToolUse;

/// <summary>
/// Turn-depth-aware HTTP retry policy. Cold turn-1 calls fail over quickly
/// when no upstream prompt cache exists yet; warm follow-up turns retry more
/// patiently in place to preserve active prompt caches.
/// </summary>
public sealed record ToolUseHttpRetryPolicy(
    int MaxAttempts,
    TimeSpan TotalWaitBudget,
    TimeSpan MaxRetryAfter,
    bool IsFollowUpTurn)
{
    public static ToolUseHttpRetryPolicy SingleShot { get; } =
        new(1, TimeSpan.Zero, TimeSpan.Zero, IsFollowUpTurn: false);

    public static ToolUseHttpRetryPolicy ColdTurn { get; } =
        new(2, TimeSpan.FromSeconds(11), TimeSpan.FromSeconds(4), IsFollowUpTurn: false);

    public static ToolUseHttpRetryPolicy WarmFollowUp { get; } =
        new(4, TimeSpan.FromSeconds(20), TimeSpan.FromSeconds(15), IsFollowUpTurn: true);
}

/// <summary>
/// Bounded retry for provider HTTP calls. Rate limits (429), request timeouts (408), and
/// server errors (5xx, including Anthropic "overloaded") are retried a few times with
/// jittered exponential backoff, honouring <c>Retry-After</c> when the provider sends one,
/// within a total wait budget so a dead or throttled route still fails over to another lane
/// quickly. Everything else (4xx request errors, auth, content policy) is returned at once so
/// the caller can surface it. A refused connection or a DNS failure is not retried: the
/// route is down, and the orchestrator's lane hand-off is the right recovery.
/// </summary>
public static class ToolUseHttpRetry
{
    public const int DefaultMaxAttempts = 4;

    /// <summary>Upper bound on the time spent waiting between attempts for one call.</summary>
    public static readonly TimeSpan DefaultTotalWaitBudget = TimeSpan.FromSeconds(20);

    private static readonly TimeSpan MaxDelay = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Resolves prompt-cache-aware retry limits for <paramref name="request"/>.
    /// Bounded physical transports and inert-text calls remain strictly single-attempt.
    /// </summary>
    public static ToolUseHttpRetryPolicy ResolvePolicy(
        ChatToolUseRequest request,
        int? configuredMaxAttempts = null)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (LlmRouter.HasBoundedPhysicalTransport || request.RequireInertTextTransport)
            return ToolUseHttpRetryPolicy.SingleShot;

        var isFollowUp = !string.IsNullOrWhiteSpace(request.PreviousResponseId)
            || request.Messages.Any(m => m.Role is ChatRole.Assistant or ChatRole.Tool);
        var basePolicy = isFollowUp
            ? ToolUseHttpRetryPolicy.WarmFollowUp
            : ToolUseHttpRetryPolicy.ColdTurn;

        if (configuredMaxAttempts is { } configured)
        {
            var clampedAttempts = Math.Max(1, Math.Min(configured, basePolicy.MaxAttempts));
            if (clampedAttempts == 1)
                return ToolUseHttpRetryPolicy.SingleShot with { IsFollowUpTurn = isFollowUp };
            return basePolicy with { MaxAttempts = clampedAttempts };
        }

        return basePolicy;
    }

    public static bool IsRetryable(HttpStatusCode status)
        => status is HttpStatusCode.TooManyRequests or HttpStatusCode.RequestTimeout
           || (int)status >= 500 && (int)status <= 599;

    /// <summary>Transport failures worth a retry: anything except "the route is not there".</summary>
    public static bool IsRetryableTransport(HttpRequestException ex)
        => ex.HttpRequestError is not (HttpRequestError.ConnectionError or HttpRequestError.NameResolutionError or HttpRequestError.SecureConnectionError);

    /// <summary>
    /// Sends the request built by <paramref name="createRequest"/> (a fresh message per attempt, since
    /// a sent <see cref="HttpRequestMessage"/> cannot be reused). Returns the first non-retryable
    /// response, a successful response, or the last failing response once attempts or the wait
    /// budget are exhausted. Non-retryable transport exceptions propagate.
    /// </summary>
    public static Task<HttpResponseMessage> SendAsync(
        HttpClient http,
        Func<HttpRequestMessage> createRequest,
        HttpCompletionOption completion,
        ILogger logger,
        string providerName,
        CancellationToken ct,
        int maxAttempts = DefaultMaxAttempts,
        Func<TimeSpan, CancellationToken, Task>? delay = null,
        TimeSpan? totalWaitBudget = null,
        TimeSpan? maxRetryAfter = null)
        => SendAsync(http, createRequest, completion, logger, providerName, ct,
            new ToolUseHttpRetryBudget(Math.Max(1, maxAttempts)), delay, totalWaitBudget, maxRetryAfter);

    // A caller with a distinct request repair (for example an affordable output
    // cap) shares this invocation-owned budget instead of starting a new retry loop.
    internal static async Task<HttpResponseMessage> SendAsync(
        HttpClient http,
        Func<HttpRequestMessage> createRequest,
        HttpCompletionOption completion,
        ILogger logger,
        string providerName,
        CancellationToken ct,
        ToolUseHttpRetryBudget attempts,
        Func<TimeSpan, CancellationToken, Task>? delay = null,
        TimeSpan? totalWaitBudget = null,
        TimeSpan? maxRetryAfter = null)
    {
        delay ??= Task.Delay;
        var budget = totalWaitBudget ?? DefaultTotalWaitBudget;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            HttpResponseMessage response;
            try
            {
                using var request = createRequest();
                // Charge immediately before dispatch. Failed/uncertain sends are
                // never refunded, and cancellation cannot replenish the budget.
                attempts.StartAttempt();
                response = await http.SendAsync(request, completion, ct).ConfigureAwait(false);
            }
            catch (HttpRequestException ex) when (attempts.CanAttempt && IsRetryableTransport(ex) && Fits(attempts.Waited, Backoff(attempts.BackoffAttempt, null), budget, out var wait))
            {
                logger.LogWarning(ex, "{Provider} call failed to send (attempt {Attempt}/{Max}); retrying in {Delay:0.0}s.", providerName, attempts.Attempts, attempts.MaximumAttempts, wait.TotalSeconds);
                attempts.Waited += wait;
                await delay(wait, ct).ConfigureAwait(false);
                continue;
            }
            catch (TaskCanceledException) when (!ct.IsCancellationRequested && attempts.CanAttempt && Fits(attempts.Waited, Backoff(attempts.BackoffAttempt, null), budget, out var wait))
            {
                logger.LogWarning("{Provider} call timed out (attempt {Attempt}/{Max}); retrying in {Delay:0.0}s.", providerName, attempts.Attempts, attempts.MaximumAttempts, wait.TotalSeconds);
                attempts.Waited += wait;
                await delay(wait, ct).ConfigureAwait(false);
                continue;
            }

            if (response.IsSuccessStatusCode || !IsRetryable(response.StatusCode) || !attempts.CanAttempt)
            {
                return response;
            }

            var retryAfter = ReadRetryAfter(response);
            if (maxRetryAfter is { } retryCap && retryAfter is { } ra && ra > retryCap)
            {
                // Provider asked us to wait longer than this turn's failover
                // threshold; return immediately so the router can cool and fail over.
                return response;
            }

            var pause = Backoff(attempts.BackoffAttempt, retryAfter);
            if (!Fits(attempts.Waited, pause, budget, out pause))
            {
                // Waiting longer than the budget would stall the lane; hand the failing response back so the caller fails over.
                return response;
            }
            var status = response.StatusCode;
            // No caller can consume a response selected for retry. Release it
            // before waiting so cancellation/transport failure cannot leak it.
            response.Dispose();
            logger.LogWarning("{Provider} returned {Status} (attempt {Attempt}/{Max}); retrying in {Delay:0.0}s.", providerName, (int)status, attempts.Attempts, attempts.MaximumAttempts, pause.TotalSeconds);
            attempts.Waited += pause;
            await delay(pause, ct).ConfigureAwait(false);
        }
    }

    private static bool Fits(TimeSpan waited, TimeSpan proposed, TimeSpan budget, out TimeSpan wait)
    {
        wait = proposed;
        return waited + proposed <= budget;
    }

    /// <summary>Exponential backoff with jitter: 1-2s, 2-4s, 4-8s..., capped, or the provider's Retry-After when longer.</summary>
    internal static TimeSpan Backoff(int attempt, TimeSpan? retryAfter)
    {
        var baseSeconds = Math.Min(MaxDelay.TotalSeconds, Math.Pow(2, Math.Max(0, attempt - 1)));
        var jittered = TimeSpan.FromSeconds(baseSeconds * (1 + Random.Shared.NextDouble()));
        if (jittered > MaxDelay) jittered = MaxDelay;
        if (retryAfter is { } ra && ra > TimeSpan.Zero)
            return ra > MaxDelay ? MaxDelay : ra > jittered ? ra : jittered;
        return jittered;
    }

    internal static TimeSpan? ReadRetryAfter(HttpResponseMessage response)
    {
        var header = response.Headers.RetryAfter;
        if (header is null)
        {
            // Some providers send a milliseconds value in a custom header.
            if (response.Headers.TryGetValues("retry-after-ms", out var ms) && double.TryParse(ms.FirstOrDefault(), out var millis) && millis > 0)
                return TimeSpan.FromMilliseconds(millis);
            return null;
        }
        if (header.Delta is { } delta) return delta;
        if (header.Date is { } date)
        {
            var until = date - DateTimeOffset.UtcNow;
            return until > TimeSpan.Zero ? until : null;
        }
        return null;
    }
}

/// <summary>Sequential, per-logical-call state; never shared between provider calls.</summary>
internal sealed class ToolUseHttpRetryBudget(long maximumAttempts)
{
    public long MaximumAttempts { get; } = Math.Max(1, maximumAttempts);
    public long Attempts { get; private set; }
    public TimeSpan Waited { get; set; }
    public bool CanAttempt => Attempts < MaximumAttempts;
    public int BackoffAttempt => (int)Math.Min(Attempts, int.MaxValue);

    public void StartAttempt()
    {
        if (!CanAttempt) throw new InvalidOperationException("The provider retry allowance is exhausted.");
        Attempts++;
    }
}
