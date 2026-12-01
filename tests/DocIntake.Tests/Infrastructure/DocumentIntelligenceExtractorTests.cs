using System.Net;
using System.Text.Json.Nodes;
using Azure.AI.DocumentIntelligence;
using Azure.Core.Pipeline;
using DocIntake.Core.Abstractions;
using DocIntake.Core.Domain;
using DocIntake.Core.Services;
using DocIntake.Core.Validation;
using DocIntake.Infrastructure.Classification;
using DocIntake.Infrastructure.Extraction;
using DocIntake.Infrastructure.Resilience;
using DocIntake.Infrastructure.Storage;
using DocIntake.Tests.TestDoubles;
using static DocIntake.Tests.TestDoubles.FakeDocumentIntelligenceHandler;

namespace DocIntake.Tests.Infrastructure;

/// <summary>
/// Runs the real Azure SDK against a fake HTTP handler, so the mapping, JSON parsing and
/// error handling are all tested without an Azure resource. Synthetic data only.
/// </summary>
public class DocumentIntelligenceExtractorTests
{
    private const string FakeKey = "test-key-not-a-secret";
    private readonly FakeDocumentIntelligenceHandler _http = new();

    private DocumentIntelligenceExtractor CreateExtractor() => new(
        new DocumentIntelligenceOptions { Endpoint = Endpoint, ApiKey = FakeKey },
        new DocumentIntelligenceClientOptions { Transport = new HttpClientTransport(new HttpClient(_http)) });

    private static Task<ExtractionResult> Extract(IExtractor extractor) =>
        extractor.ExtractAsync(new Document("w2.pdf"), new MemoryStream([0x25, 0x50, 0x44, 0x46]));

    private static JsonArray FullW2(double docConfidence = 0.99) =>
    [
        W2Document(docConfidence, new JsonObject
        {
            ["Employee"] = Object(new JsonObject { ["Name"] = Text("Jane Sample", 0.97) }),
            ["Employer"] = Object(new JsonObject { ["IdNumber"] = Text("00-0000000", 0.96) }),
            ["WagesTipsAndOtherCompensation"] = Number(52000, "52,000.00", 0.95),
            ["FederalIncomeTaxWithheld"] = Number(7800.5, "7,800.50", 0.94),
        }),
    ];

    // --- Mapping ---

    [Fact]
    public async Task MapsW2Fields_ToOurFieldNames()
    {
        _http.Succeeds(FullW2());

        var result = await Extract(CreateExtractor());

        Assert.Equal(new Dictionary<string, string>
        {
            ["EmployeeName"] = "Jane Sample",
            ["EmployerId"] = "00-0000000",
            ["Wages"] = "52000.00",
            ["Withholding"] = "7800.50",
        }, result.Fields);
    }

    [Fact]
    public async Task Confidence_IsTheLowestOfDocumentAndMappedFields()
    {
        _http.Succeeds(FullW2(docConfidence: 0.99));

        var result = await Extract(CreateExtractor());

        Assert.Equal(0.94, result.Confidence, precision: 6); // Withholding's field confidence
    }

    [Fact]
    public async Task LowDocumentConfidence_WinsOverHighFieldConfidence()
    {
        _http.Succeeds(FullW2(docConfidence: 0.40));

        var result = await Extract(CreateExtractor());

        Assert.Equal(0.40, result.Confidence, precision: 6);
    }

    [Fact]
    public async Task MissingField_IsLeftOut_SoValidationCanFlagIt()
    {
        _http.Succeeds([
            W2Document(0.99, new JsonObject
            {
                ["Employee"] = Object(new JsonObject { ["Name"] = Text("Jane Sample", 0.97) }),
                ["WagesTipsAndOtherCompensation"] = Number(52000, "52000", 0.95),
            }),
        ]);

        var result = await Extract(CreateExtractor());

        Assert.Equal(["EmployeeName", "Wages"], result.Fields.Keys.Order());
        Assert.Contains("EmployerId", Assert.Single(new RequiredFieldsRule().Validate(DocumentType.W2, result)));
    }

    [Fact]
    public async Task NoW2Found_ReturnsEmptyResult_WithZeroConfidence()
    {
        _http.Succeeds([]);

        var result = await Extract(CreateExtractor());

        Assert.Empty(result.Fields);
        Assert.Equal(0.0, result.Confidence);
    }

    // --- Request ---

    [Fact]
    public async Task SendsDocumentToConfiguredModel_WithApiKeyHeader()
    {
        _http.Succeeds(FullW2());

        await Extract(CreateExtractor());

        var (method, uri, apiKey) = _http.Requests[0];
        Assert.Equal(HttpMethod.Post, method);
        Assert.Contains("documentModels/prebuilt-tax.us.w2:analyze", uri.ToString());
        Assert.Equal(FakeKey, apiKey);
    }

    // --- Errors: transient vs permanent ---

    [Theory]
    [InlineData(HttpStatusCode.TooManyRequests)]
    [InlineData(HttpStatusCode.RequestTimeout)]
    [InlineData(HttpStatusCode.InternalServerError)]
    [InlineData(HttpStatusCode.BadGateway)]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    public async Task ThrottlingOrServerError_IsTransient_AndSdkDoesNotRetryOnItsOwn(HttpStatusCode status)
    {
        _http.FailsWith(status);

        var ex = await Assert.ThrowsAsync<TransientExtractionException>(() => Extract(CreateExtractor()));

        Assert.Contains($"HTTP {(int)status}", ex.Message);
        Assert.Single(_http.Requests); // SDK retries are off; our policy owns retrying
    }

    [Fact]
    public async Task ConnectionFailure_IsTransient()
    {
        _http.FailsToConnect();

        await Assert.ThrowsAsync<TransientExtractionException>(() => Extract(CreateExtractor()));
    }

    [Theory]
    [InlineData(HttpStatusCode.BadRequest, "InvalidContent")]
    [InlineData(HttpStatusCode.Unauthorized, "401")]
    [InlineData(HttpStatusCode.NotFound, "ModelNotFound")]
    public async Task ClientError_IsPermanent(HttpStatusCode status, string code)
    {
        _http.FailsWith(status, code);

        var ex = await Assert.ThrowsAnyAsync<Exception>(() => Extract(CreateExtractor()));

        Assert.IsNotType<TransientExtractionException>(ex);
        Assert.IsType<InvalidOperationException>(ex);
        Assert.Contains($"HTTP {(int)status}", ex.Message);
    }

    [Fact]
    public async Task Non_W2_IsRejectedPermanently_WithoutCallingTheService()
    {
        var form1099 = new Document("1099.pdf");
        form1099.MarkClassified(DocumentType.Form1099);

        var ex = await Assert.ThrowsAsync<NotSupportedException>(
            () => CreateExtractor().ExtractAsync(form1099, new MemoryStream([1])));

        Assert.Contains("only handles W-2s", ex.Message);
        Assert.Empty(_http.Requests);
    }

    // --- Works with our retry policy end to end ---

    [Fact]
    public async Task Throttled_ThenSucceeds_IsRetriedByOurPolicy_AndApproved()
    {
        _http.FailsWith(HttpStatusCode.TooManyRequests)
             .FailsWith(HttpStatusCode.ServiceUnavailable)
             .Succeeds(FullW2());

        var store = new InMemoryDocumentStore();
        var content = new InMemoryDocumentContentStore();
        var deadLetters = new InMemoryDeadLetterStore();
        var processor = new DocumentProcessor(
            new FileNameClassifier(),
            CreateExtractor(),
            new Validator([new RequiredFieldsRule(), new WithholdingRule()]),
            store, content, deadLetters,
            new PollyExtractionRetryPolicy(new ExtractionRetryOptions { BaseDelay = TimeSpan.Zero }));
        var document = new Document("w2.pdf");
        await content.SaveAsync(document.Id, [0x25, 0x50, 0x44, 0x46]);

        await processor.ProcessAsync(document);

        Assert.Equal(DocumentStatus.Approved, document.Status);
        Assert.Equal(0.94, document.Confidence!.Value, precision: 6);
        Assert.Empty(await deadLetters.ListAsync());
        Assert.Equal(4, _http.Requests.Count); // 429, 503, then submit + poll
    }

    // --- Configuration ---

    [Theory]
    [InlineData(null, FakeKey, "Endpoint' is not set")]
    [InlineData("http://not-https.example.com/", FakeKey, "must be an absolute https:// URL")]
    [InlineData("not a url", FakeKey, "must be an absolute https:// URL")]
    [InlineData(Endpoint, null, "ApiKey' is not set")]
    [InlineData(Endpoint, "  ", "ApiKey' is not set")]
    public void MissingOrInvalidSettings_FailFast_NamingTheSetting(string? endpoint, string? apiKey, string expected)
    {
        var ex = Assert.Throws<InvalidOperationException>(() =>
            new DocumentIntelligenceExtractor(new DocumentIntelligenceOptions { Endpoint = endpoint, ApiKey = apiKey }));

        Assert.Contains(expected, ex.Message);
        Assert.Contains("Extraction:DocumentIntelligence:", ex.Message);
    }

    [Fact]
    public void ErrorMessages_NeverContainTheKey()
    {
        var ex = Assert.Throws<InvalidOperationException>(() =>
            new DocumentIntelligenceExtractor(new DocumentIntelligenceOptions { Endpoint = "bad", ApiKey = "super-secret-value" }));

        Assert.DoesNotContain("super-secret-value", ex.Message);
    }
}
