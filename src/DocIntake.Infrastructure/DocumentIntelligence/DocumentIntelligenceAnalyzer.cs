using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using Azure;
using Azure.AI.DocumentIntelligence;
using DocIntake.Core.Abstractions;
using DocIntake.Core.Domain;
using DocIntake.Infrastructure.Extraction;

namespace DocIntake.Infrastructure.DocumentIntelligence;

/// <summary>
/// The one place that talks to Azure AI Document Intelligence. Shared by
/// <see cref="Classification.ContentClassifier"/> and <see cref="Extraction.DocumentIntelligenceExtractor"/>:
///   - builds the client from validated options (bad config fails at startup);
///   - turns off the SDK's own retries (IExtractionRetryPolicy is the only retry layer);
///   - maps errors: 408, 429, 5xx, network failures and timeouts become TransientExtractionException
///     (retried, waiting as long as the service's Retry-After asks); any other service error is
///     permanent (InvalidOperationException);
///   - reuses one analysis for classification and extraction (see <see cref="AnalyzeAsync"/>).
/// </summary>
public class DocumentIntelligenceAnalyzer
{
    private readonly DocumentIntelligenceClient _client;

    /// <param name="options">Endpoint, key and model id.</param>
    /// <param name="clientOptions">Optional SDK options; tests use this to plug in a fake HTTP transport.</param>
    public DocumentIntelligenceAnalyzer(DocumentIntelligenceOptions options, DocumentIntelligenceClientOptions? clientOptions = null)
    {
        ArgumentNullException.ThrowIfNull(options);

        var problems = options.Validate();
        if (problems.Count > 0)
        {
            throw new InvalidOperationException(
                "Document Intelligence extraction is misconfigured: " + string.Join(" ", problems));
        }

        clientOptions ??= new DocumentIntelligenceClientOptions();
        clientOptions.Retry.MaxRetries = 0;

        _client = new DocumentIntelligenceClient(new Uri(options.Endpoint!), new AzureKeyCredential(options.ApiKey!), clientOptions);
        ModelId = options.ModelId;
    }

    public string ModelId { get; }

    /// <summary>
    /// Analyzes the content with the configured model and returns the full result.
    ///
    /// Classification and extraction use the same model on the same bytes, so the result of one
    /// call is kept and handed to the next request for identical content, once. A document costs
    /// one analysis instead of two (half the price, and half the load on the service's rate limit).
    /// Only a few recent results are kept, so results that are never reused (e.g. a document sent
    /// to review after classification) don't pile up.
    /// </summary>
    public async Task<AnalyzeResult> AnalyzeAsync(Stream content)
    {
        ArgumentNullException.ThrowIfNull(content);

        var bytes = await BinaryData.FromStreamAsync(content);
        var key = Convert.ToHexString(SHA256.HashData(bytes.ToMemory().Span));
        if (_recentResults.TryRemove(key, out var reused))
        {
            return reused;
        }

        AnalyzeResult result;
        try
        {
            var operation = await _client.AnalyzeDocumentAsync(WaitUntil.Completed, ModelId, bytes);
            result = operation.Value;
        }
        catch (RequestFailedException ex) when (IsTransient(ex.Status))
        {
            throw new TransientExtractionException(
                $"Document Intelligence is temporarily unavailable ({Describe(ex)}).", ex, RetryAfter(ex));
        }
        catch (RequestFailedException ex)
        {
            // e.g. 400 unsupported/corrupt file, 401 bad key, 404 unknown model: retrying won't help.
            throw new InvalidOperationException($"Document Intelligence rejected the document ({Describe(ex)}).", ex);
        }
        catch (OperationCanceledException ex)
        {
            // No caller token reaches the SDK, so a cancellation here is the SDK's network timeout.
            throw new TransientExtractionException("Document Intelligence request timed out.", ex);
        }

        Remember(key, result);
        return result;
    }

    private const int MaxRecentResults = 32;
    private readonly ConcurrentDictionary<string, AnalyzeResult> _recentResults = new();
    private readonly ConcurrentQueue<string> _recentOrder = new();

    private void Remember(string key, AnalyzeResult result)
    {
        _recentResults[key] = result;
        _recentOrder.Enqueue(key);
        while (_recentOrder.Count > MaxRecentResults && _recentOrder.TryDequeue(out var oldest))
        {
            _recentResults.TryRemove(oldest, out _);
        }
    }

    /// <summary>The wait the service asked for in a Retry-After header (seconds or an HTTP date), if any.</summary>
    private static TimeSpan? RetryAfter(RequestFailedException ex)
    {
        var response = ex.GetRawResponse();
        if (response is null || !response.Headers.TryGetValue("Retry-After", out var value))
        {
            return null;
        }
        if (int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var seconds))
        {
            return TimeSpan.FromSeconds(seconds);
        }
        if (DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var when))
        {
            var wait = when - DateTimeOffset.UtcNow;
            return wait > TimeSpan.Zero ? wait : TimeSpan.Zero;
        }
        return null;
    }

    /// <summary>
    /// Maps a unified-tax-model document type to ours. Seen from the service:
    /// "tax.us.w2", "tax.us.1099INT.2022", "tax.us.1099DIV.2022", "tax.us.1098".
    /// Every 1099 variant is a Form1099; other forms (1098, 1040, W-4, ...) are Unknown.
    /// </summary>
    public static DocumentType MapDocType(string? docType)
    {
        if (docType is null)
        {
            return DocumentType.Unknown;
        }
        if (docType.Equals("tax.us.w2", StringComparison.OrdinalIgnoreCase)
            || docType.StartsWith("tax.us.w2.", StringComparison.OrdinalIgnoreCase))
        {
            return DocumentType.W2;
        }
        if (docType.StartsWith("tax.us.1099", StringComparison.OrdinalIgnoreCase))
        {
            return DocumentType.Form1099;
        }
        return DocumentType.Unknown;
    }

    // 0 = no HTTP response at all (connection failure).
    private static bool IsTransient(int status) => status is 0 or 408 or 429 or >= 500;

    private static string Describe(RequestFailedException ex) =>
        ex.Status == 0
            ? "no response from the service"
            : string.IsNullOrEmpty(ex.ErrorCode) ? $"HTTP {ex.Status}" : $"HTTP {ex.Status}, {ex.ErrorCode}";
}
