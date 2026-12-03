namespace DocIntake.Core.Abstractions;

/// <summary>
/// Thrown by an <see cref="IExtractor"/> or <see cref="IDocumentClassifier"/> for a temporary
/// problem (timeout, throttling, service briefly down) where trying again may succeed.
/// Any other exception from them is treated as permanent and is not retried.
/// </summary>
public class TransientExtractionException : Exception
{
    public TransientExtractionException(string message, Exception? innerException = null, TimeSpan? retryAfter = null)
        : base(message, innerException)
    {
        RetryAfter = retryAfter;
    }

    /// <summary>
    /// How long the service asked us to wait before trying again (e.g. from an HTTP 429's
    /// Retry-After header), if it said. The retry policy prefers this over its own backoff.
    /// </summary>
    public TimeSpan? RetryAfter { get; }
}
