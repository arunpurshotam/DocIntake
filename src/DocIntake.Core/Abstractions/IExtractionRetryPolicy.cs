namespace DocIntake.Core.Abstractions;

/// <summary>
/// Decides whether and when a failed call to the document service (classification or
/// extraction) is retried. Lets Core stay free of any particular resilience library
/// (the real one uses Polly).
/// </summary>
public interface IExtractionRetryPolicy
{
    /// <summary>
    /// Runs <paramref name="attempt"/>, retrying it as the policy allows. If the last attempt
    /// fails, its exception is rethrown.
    /// </summary>
    Task<T> ExecuteAsync<T>(Func<CancellationToken, Task<T>> attempt, CancellationToken cancellationToken);
}
