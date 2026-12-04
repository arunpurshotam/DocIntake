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
    public async Task ReportsEachMappedFieldsConfidence()
    {
        _http.Succeeds(FullW2());

        var result = await Extract(CreateExtractor());

        Assert.Equal(4, result.FieldConfidences.Count);
        Assert.Equal(0.97, result.FieldConfidences["EmployeeName"], precision: 6);
        Assert.Equal(0.96, result.FieldConfidences["EmployerId"], precision: 6);
        Assert.Equal(0.95, result.FieldConfidences["Wages"], precision: 6);
        Assert.Equal(0.94, result.FieldConfidences["Withholding"], precision: 6);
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
        Assert.Contains("documentModels/prebuilt-tax.us:analyze", uri.ToString()); // the unified tax model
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

    // --- 1099s (same unified model; boxes are top-level on NEC/MISC, under Transactions[0] on INT/DIV) ---

    private Task<ExtractionResult> Extract1099() =>
        CreateExtractor().ExtractAsync(Classified("1099.pdf", DocumentType.Form1099), new MemoryStream([1]));

    private static Document Classified(string fileName, DocumentType type)
    {
        var document = new Document(fileName);
        document.MarkClassified(type);
        return document;
    }

    private static JsonObject PayerAndRecipient() => new()
    {
        ["Payer"] = Object(new JsonObject { ["Name"] = Text("Sample Payer LLC", 0.96), ["TIN"] = Text("00-0000000", 0.95) }),
        ["Recipient"] = Object(new JsonObject { ["Name"] = Text("Jane Sample", 0.97), ["TIN"] = Text("000-00-0000", 0.97) }),
    };

    [Fact]
    public async Task Form1099NEC_MapsTopLevelBoxes()
    {
        var fields = PayerAndRecipient();
        fields["Box1"] = Number(12000, "12,000.00", 0.93);
        fields["Box4"] = Number(1800, "1,800.00", 0.92);
        _http.Succeeds([TaxDocument("tax.us.1099NEC", 0.98, fields)]);

        var result = await Extract1099();

        Assert.Equal(new Dictionary<string, string>
        {
            ["PayerName"] = "Sample Payer LLC",
            ["PayerTin"] = "00-0000000",
            ["RecipientName"] = "Jane Sample",
            ["Income"] = "12000.00",
            ["Withholding"] = "1800.00",
        }, result.Fields);
        Assert.Equal(0.92, result.Confidence, precision: 6);
    }

    [Fact]
    public async Task Form1099INT_MapsBoxesFromTransactions()
    {
        // Shape as returned by the real service for the 1099-INT sample (docType has a year suffix).
        var fields = PayerAndRecipient();
        fields["Transactions"] = List(Object(new JsonObject
        {
            ["Box1"] = Number(350.25, "350.25", 0.91),
            ["Box4"] = Number(35, "35.00", 0.9),
        }));
        _http.Succeeds([TaxDocument("tax.us.1099INT.2022", 0.95, fields)]);

        var result = await Extract1099();

        Assert.Equal("350.25", result.Fields["Income"]);
        Assert.Equal("35.00", result.Fields["Withholding"]);
        Assert.Equal(0.9, result.Confidence, precision: 6);
    }

    [Fact]
    public async Task Form1099DIV_UsesBox1aForIncome()
    {
        var fields = PayerAndRecipient();
        fields["Transactions"] = List(Object(new JsonObject { ["Box1a"] = Number(800, "800.00", 0.95) }));
        _http.Succeeds([TaxDocument("tax.us.1099DIV.2022", 0.95, fields)]);

        var result = await Extract1099();

        Assert.Equal("800.00", result.Fields["Income"]);
        Assert.False(result.Fields.ContainsKey("Withholding"));
    }

    [Fact]
    public async Task Form1099WithoutASingleIncomeBox_LeavesIncomeOut_SoItGoesToReview()
    {
        var fields = PayerAndRecipient();
        fields["Box3"] = Number(500, "500.00", 0.95); // 1099-MISC "other income": one of several income boxes
        _http.Succeeds([TaxDocument("tax.us.1099MISC", 0.97, fields)]);

        var result = await Extract1099();

        Assert.False(result.Fields.ContainsKey("Income"));
        Assert.Contains("Income", Assert.Single(new RequiredFieldsRule().Validate(DocumentType.Form1099, result)));
    }

    [Fact]
    public async Task UsesTheMostConfidentDocumentOfTheClassifiedType()
    {
        JsonObject W2Named(string name) => new()
        {
            ["Employee"] = Object(new JsonObject { ["Name"] = Text(name, 0.99) }),
        };
        _http.Succeeds([
            TaxDocument("tax.us.1098", 0.99),
            TaxDocument("tax.us.w2", 0.80, W2Named("Copy with lower confidence")),
            TaxDocument("tax.us.w2", 0.97, W2Named("Best copy")),
        ]);

        var result = await CreateExtractor().ExtractAsync(Classified("w2.pdf", DocumentType.W2), new MemoryStream([1]));

        Assert.Equal("Best copy", result.Fields["EmployeeName"]);
    }

    [Fact]
    public async Task ClassifiedTypeNotInResult_ReturnsEmptyResult_WithZeroConfidence()
    {
        _http.Succeeds([TaxDocument("tax.us.w2", 0.99)]);

        var result = await Extract1099();

        Assert.Empty(result.Fields);
        Assert.Equal(0.0, result.Confidence);
    }

    [Fact]
    public async Task UnknownType_IsRejected_WithoutCallingTheService()
    {
        await Assert.ThrowsAsync<NotSupportedException>(() =>
            CreateExtractor().ExtractAsync(Classified("scan.pdf", DocumentType.Unknown), new MemoryStream([1])));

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

    [Fact]
    public async Task ContentClassification_ThenExtraction_UsesTheSameModel_EndToEnd()
    {
        // The file is named "scan.pdf": only its content can say it's a 1099.
        var fields = PayerAndRecipient();
        fields["Box1"] = Number(12000, "12,000.00", 0.93);
        fields["Box4"] = Number(1800, "1,800.00", 0.92);
        _http.FailsWith(HttpStatusCode.TooManyRequests)  // classification is retried too
             .Succeeds([TaxDocument("tax.us.1099NEC", 0.98, fields)]); // ONE analysis serves both steps

        var analyzer = new DocIntake.Infrastructure.DocumentIntelligence.DocumentIntelligenceAnalyzer(
            new DocumentIntelligenceOptions { Endpoint = Endpoint, ApiKey = FakeKey },
            new DocumentIntelligenceClientOptions { Transport = new HttpClientTransport(new HttpClient(_http)) });
        var content = new InMemoryDocumentContentStore();
        var processor = new DocumentProcessor(
            new ContentClassifier(analyzer),
            new DocumentIntelligenceExtractor(analyzer),
            new Validator([new RequiredFieldsRule(), new WithholdingRule()]),
            new InMemoryDocumentStore(), content, new InMemoryDeadLetterStore(),
            new PollyExtractionRetryPolicy(new ExtractionRetryOptions { BaseDelay = TimeSpan.Zero }));
        var document = new Document("scan.pdf");
        await content.SaveAsync(document.Id, [0x25, 0x50, 0x44, 0x46]);

        await processor.ProcessAsync(document);

        Assert.Equal(DocumentType.Form1099, document.Type);
        Assert.Equal(0.98, document.ClassificationConfidence!.Value, precision: 6);
        Assert.Equal(DocumentStatus.Approved, document.Status);
        // 429, then one analysis (submit + poll): extraction reused the classification's result.
        Assert.Equal(3, _http.Requests.Count);
        Assert.All(_http.Requests.Where(r => r.Method == HttpMethod.Post),
            r => Assert.Contains("prebuilt-tax.us:analyze", r.Uri.ToString()));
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
