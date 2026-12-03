using System.Net;
using Azure.AI.DocumentIntelligence;
using Azure.Core.Pipeline;
using DocIntake.Core.Abstractions;
using DocIntake.Core.Domain;
using DocIntake.Infrastructure.Classification;
using DocIntake.Infrastructure.DocumentIntelligence;
using DocIntake.Infrastructure.Extraction;
using DocIntake.Tests.TestDoubles;
using static DocIntake.Tests.TestDoubles.FakeDocumentIntelligenceHandler;

namespace DocIntake.Tests.Infrastructure;

/// <summary>
/// Content-based classification with the unified US tax model, against a fake HTTP handler.
/// The docType values are the ones the real service returned for Microsoft's sample forms.
/// </summary>
public class ContentClassifierTests
{
    private readonly FakeDocumentIntelligenceHandler _http = new();

    private ContentClassifier CreateClassifier() => new(new DocumentIntelligenceAnalyzer(
        new DocumentIntelligenceOptions { Endpoint = Endpoint, ApiKey = "test-key-not-a-secret" },
        new DocumentIntelligenceClientOptions { Transport = new HttpClientTransport(new HttpClient(_http)) }));

    // The name says nothing: classification must come from content.
    private Task<ClassificationResult> Classify() =>
        CreateClassifier().ClassifyAsync(new Document("scan-001.pdf"), new MemoryStream([0x25, 0x50, 0x44, 0x46]));

    [Theory]
    [InlineData("tax.us.w2", DocumentType.W2)]
    [InlineData("tax.us.1099NEC", DocumentType.Form1099)]
    [InlineData("tax.us.1099INT.2022", DocumentType.Form1099)]
    [InlineData("tax.us.1099DIV.2022", DocumentType.Form1099)]
    public async Task RecognizedForm_IsClassified_WithItsConfidence(string docType, DocumentType expected)
    {
        _http.Succeeds([TaxDocument(docType, 0.95)]);

        var result = await Classify();

        Assert.Equal(expected, result.Type);
        Assert.Equal(0.95, result.Confidence, precision: 6);
    }

    [Fact]
    public async Task LowConfidence_IsReportedAsIs_SoTheDocumentGoesToReview()
    {
        _http.Succeeds([TaxDocument("tax.us.1099DIV.2022", 0.891)]); // what the real service gave the DIV sample

        var result = await Classify();
        var document = new Document("scan-001.pdf");
        document.MarkClassified(result);

        Assert.Equal(DocumentType.Form1099, result.Type);
        Assert.Equal(DocumentStatus.NeedsReview, document.Status);
    }

    [Fact]
    public async Task FormWeDontProcess_IsUnknown_NamingTheForm()
    {
        _http.Succeeds([TaxDocument("tax.us.1098", 0.82)]);

        var result = await Classify();

        Assert.Equal(DocumentType.Unknown, result.Type);
        Assert.Contains("tax.us.1098", result.Reason);
    }

    [Fact]
    public async Task NoFormRecognized_IsUnknown()
    {
        _http.Succeeds([]);

        var result = await Classify();

        Assert.Equal(DocumentType.Unknown, result.Type);
        Assert.Contains("no tax form", result.Reason);
    }

    [Fact]
    public async Task SeveralCopiesOfOneForm_IsThatForm_AtTheBestConfidence()
    {
        _http.Succeeds([TaxDocument("tax.us.w2", 0.81), TaxDocument("tax.us.w2", 0.96)]);

        var result = await Classify();

        Assert.Equal(DocumentType.W2, result.Type);
        Assert.Equal(0.96, result.Confidence, precision: 6);
    }

    [Fact]
    public async Task DifferentKindsOfForm_IsUnknown_OneFormPerUpload()
    {
        _http.Succeeds([TaxDocument("tax.us.w2", 0.97), TaxDocument("tax.us.1099NEC", 0.96)]);

        var result = await Classify();

        Assert.Equal(DocumentType.Unknown, result.Type);
        Assert.Contains("more than one kind of form", result.Reason);
    }

    [Theory]
    [InlineData(HttpStatusCode.TooManyRequests)]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    public async Task ThrottlingOrServerError_IsTransient(HttpStatusCode status)
    {
        _http.FailsWith(status);

        await Assert.ThrowsAsync<TransientExtractionException>(Classify);
    }

    [Fact]
    public async Task UsesTheUnifiedTaxModel()
    {
        _http.Succeeds([TaxDocument("tax.us.w2", 0.97)]);

        await Classify();

        Assert.Contains("documentModels/prebuilt-tax.us:analyze", _http.Requests[0].Uri.ToString());
    }

    [Theory]
    [InlineData("tax.us.w2", DocumentType.W2)]
    [InlineData("TAX.US.W2", DocumentType.W2)]
    [InlineData("tax.us.w2.2024", DocumentType.W2)]
    [InlineData("tax.us.w4", DocumentType.Unknown)]       // not a W-2
    [InlineData("tax.us.w2c", DocumentType.Unknown)]      // corrected W-2 isn't handled; let a human decide
    [InlineData("tax.us.1099SSA", DocumentType.Form1099)]
    [InlineData("tax.us.1098", DocumentType.Unknown)]
    [InlineData("tax.us.1040", DocumentType.Unknown)]
    [InlineData(null, DocumentType.Unknown)]
    public void MapDocType(string? docType, DocumentType expected)
    {
        Assert.Equal(expected, DocumentIntelligenceAnalyzer.MapDocType(docType));
    }
}
