using System.Net;
using Azure.AI.DocumentIntelligence;
using Azure.Core.Pipeline;
using DocIntake.Core.Abstractions;
using DocIntake.Infrastructure.DocumentIntelligence;
using DocIntake.Infrastructure.Extraction;
using DocIntake.Infrastructure.Resilience;
using DocIntake.Tests.TestDoubles;
using static DocIntake.Tests.TestDoubles.FakeDocumentIntelligenceHandler;

namespace DocIntake.Tests.Infrastructure;

/// <summary>The shared Azure client wrapper: reusing an analysis, and the service's Retry-After hint.</summary>
public class DocumentIntelligenceAnalyzerTests
{
    private readonly FakeDocumentIntelligenceHandler _http = new();

    private DocumentIntelligenceAnalyzer CreateAnalyzer() => new(
        new DocumentIntelligenceOptions { Endpoint = Endpoint, ApiKey = "test-key-not-a-secret" },
        new DocumentIntelligenceClientOptions { Transport = new HttpClientTransport(new HttpClient(_http)) });

    private static MemoryStream Content(params byte[] bytes) => new(bytes);

    private int AnalyzeCalls => _http.Requests.Count(r => r.Method == HttpMethod.Post);

    // --- One analysis for classification + extraction ---

    [Fact]
    public async Task SameContentTwice_CallsTheServiceOnce()
    {
        _http.Succeeds([TaxDocument("tax.us.w2", 0.97)]);
        var analyzer = CreateAnalyzer();

        var first = await analyzer.AnalyzeAsync(Content(1, 2, 3));  // classification
        var second = await analyzer.AnalyzeAsync(Content(1, 2, 3)); // extraction

        Assert.Same(first, second);
        Assert.Equal(1, AnalyzeCalls);
    }

    [Fact]
    public async Task AResultIsReusedOnlyOnce()
    {
        _http.Succeeds([TaxDocument("tax.us.w2", 0.97)]).Succeeds([TaxDocument("tax.us.w2", 0.97)]);
        var analyzer = CreateAnalyzer();

        await analyzer.AnalyzeAsync(Content(1, 2, 3));
        await analyzer.AnalyzeAsync(Content(1, 2, 3)); // reused
        await analyzer.AnalyzeAsync(Content(1, 2, 3)); // a third request analyzes again

        Assert.Equal(2, AnalyzeCalls);
    }

    [Fact]
    public async Task DifferentContent_IsAnalyzedSeparately()
    {
        _http.Succeeds([TaxDocument("tax.us.w2", 0.97)]).Succeeds([TaxDocument("tax.us.1099NEC", 0.96)]);
        var analyzer = CreateAnalyzer();

        var w2 = await analyzer.AnalyzeAsync(Content(1, 2, 3));
        var form1099 = await analyzer.AnalyzeAsync(Content(4, 5, 6));

        Assert.Equal("tax.us.w2", w2.Documents[0].DocumentType);
        Assert.Equal("tax.us.1099NEC", form1099.Documents[0].DocumentType);
        Assert.Equal(2, AnalyzeCalls);
    }

    [Fact]
    public async Task FailedAnalysis_IsNotRemembered()
    {
        _http.FailsWith(HttpStatusCode.TooManyRequests).Succeeds([TaxDocument("tax.us.w2", 0.97)]);
        var analyzer = CreateAnalyzer();

        await Assert.ThrowsAsync<TransientExtractionException>(() => analyzer.AnalyzeAsync(Content(1, 2, 3)));
        var retried = await analyzer.AnalyzeAsync(Content(1, 2, 3));

        Assert.Equal("tax.us.w2", retried.Documents[0].DocumentType);
        Assert.Equal(2, AnalyzeCalls);
    }

    // --- Retry-After ---

    [Fact]
    public async Task Throttled_WithRetryAfterSeconds_PassesTheHintOn()
    {
        _http.FailsWith(HttpStatusCode.TooManyRequests, retryAfter: "7");

        var ex = await Assert.ThrowsAsync<TransientExtractionException>(() => CreateAnalyzer().AnalyzeAsync(Content(1)));

        Assert.Equal(TimeSpan.FromSeconds(7), ex.RetryAfter);
    }

    [Fact]
    public async Task Throttled_WithoutRetryAfter_HasNoHint()
    {
        _http.FailsWith(HttpStatusCode.ServiceUnavailable);

        var ex = await Assert.ThrowsAsync<TransientExtractionException>(() => CreateAnalyzer().AnalyzeAsync(Content(1)));

        Assert.Null(ex.RetryAfter);
    }

    [Fact]
    public void RetryPolicy_UsesTheServersHint_CappedAtTheMaximum()
    {
        var max = TimeSpan.FromSeconds(60);
        TimeSpan? Delay(Exception? ex) => PollyExtractionRetryPolicy.ServerRequestedDelay(ex, max);

        Assert.Equal(TimeSpan.FromSeconds(7), Delay(new TransientExtractionException("429", retryAfter: TimeSpan.FromSeconds(7))));
        Assert.Equal(max, Delay(new TransientExtractionException("429", retryAfter: TimeSpan.FromMinutes(10))));
        Assert.Null(Delay(new TransientExtractionException("503")));    // no hint: exponential backoff
        Assert.Null(Delay(new InvalidOperationException("permanent")));
        Assert.Null(Delay(null));
    }
}
