using DocIntake.Core.Abstractions;
using Polly;
using Polly.Retry;

namespace DocIntake.Infrastructure.Resilience;

/// <summary>
/// Retries calls to the document service (classification and extraction) with a Polly v8
/// resilience pipeline: exponential backoff, and ONLY for <see cref="TransientExtractionException"/>.
/// Any other exception passes straight through.
/// </summary>
public class PollyExtractionRetryPolicy : IExtractionRetryPolicy
{
    private readonly ResiliencePipeline _pipeline;

    public PollyExtractionRetryPolicy(ExtractionRetryOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentOutOfRangeException.ThrowIfNegative(options.MaxRetryAttempts);
        ArgumentOutOfRangeException.ThrowIfLessThan(options.BaseDelay, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfLessThan(options.MaxRetryAfter, TimeSpan.Zero);

        var builder = new ResiliencePipelineBuilder();
        if (options.MaxRetryAttempts > 0) // Polly requires at least 1; 0 means "no retries".
        {
            builder.AddRetry(new RetryStrategyOptions
            {
                ShouldHandle = new PredicateBuilder().Handle<TransientExtractionException>(),
                MaxRetryAttempts = options.MaxRetryAttempts,
                Delay = options.BaseDelay,
                BackoffType = DelayBackoffType.Exponential,
                UseJitter = false, // predictable delays; add jitter when many workers share a dependency
                // Honor the service's Retry-After when it sends one; otherwise use the backoff above.
                DelayGenerator = args => ValueTask.FromResult(
                    ServerRequestedDelay(args.Outcome.Exception, options.MaxRetryAfter)),
            });
        }
        _pipeline = builder.Build();
    }

    /// <summary>
    /// The wait the service asked for (Retry-After), capped at <paramref name="max"/>;
    /// null when it didn't ask, which tells Polly to use the configured exponential backoff.
    /// </summary>
    public static TimeSpan? ServerRequestedDelay(Exception? exception, TimeSpan max) =>
        exception is TransientExtractionException { RetryAfter: { } retryAfter }
            ? TimeSpan.FromTicks(Math.Clamp(retryAfter.Ticks, 0, max.Ticks))
            : null;

    public Task<T> ExecuteAsync<T>(Func<CancellationToken, Task<T>> attempt, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(attempt);

        return _pipeline.ExecuteAsync(
            static async (attempt, token) => await attempt(token),
            attempt,
            cancellationToken).AsTask();
    }
}
