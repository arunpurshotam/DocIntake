using DocIntake.Core.Domain;

namespace DocIntake.Tests.Domain;

public class DocumentTests
{
    [Fact]
    public void NewDocument_StartsAsReceived_WithNoConfidence()
    {
        var document = new Document("invoice-001.pdf");

        Assert.Equal(DocumentStatus.Received, document.Status);
        Assert.Null(document.Confidence);
        Assert.NotEqual(Guid.Empty, document.Id);
    }

    [Fact]
    public void MarkExtracted_HighConfidence_IsApproved()
    {
        var document = new Document("invoice-001.pdf");

        document.MarkExtracted(0.95);

        Assert.Equal(DocumentStatus.Approved, document.Status);
        Assert.Equal(0.95, document.Confidence);
    }

    [Fact]
    public void MarkExtracted_LowConfidence_NeedsReview()
    {
        var document = new Document("invoice-001.pdf");

        document.MarkExtracted(0.60);

        Assert.Equal(DocumentStatus.NeedsReview, document.Status);
        Assert.Equal(0.60, document.Confidence);
    }

    [Fact]
    public void MarkExtracted_ExactlyAtThreshold_IsApproved()
    {
        var document = new Document("invoice-001.pdf");

        document.MarkExtracted(0.90);

        Assert.Equal(DocumentStatus.Approved, document.Status);
    }

    [Theory]
    [InlineData(-0.1)]
    [InlineData(1.1)]
    [InlineData(double.NaN)]
    public void MarkExtracted_OutOfRange_Throws(double confidence)
    {
        var document = new Document("invoice-001.pdf");

        Assert.Throws<ArgumentOutOfRangeException>(() => document.MarkExtracted(confidence));
    }

    [Fact]
    public void NewDocument_KeepsContentHash()
    {
        var document = new Document("invoice-001.pdf", contentHash: "abc123");

        Assert.Equal("abc123", document.ContentHash);
    }

    [Fact]
    public void MarkProcessing_SetsStatus_AndClearsOldReasons()
    {
        var document = new Document("invoice-001.pdf");
        document.MarkExtracted(0.50); // NeedsReview with a reason

        document.MarkProcessing();

        Assert.Equal(DocumentStatus.Processing, document.Status);
        Assert.Empty(document.ReviewReasons);
    }

    [Fact]
    public void NewDocument_IsNotClassifiedYet()
    {
        Assert.Null(new Document("invoice-001.pdf").Type);
    }

    [Theory]
    [InlineData(DocumentType.W2)]
    [InlineData(DocumentType.Form1099)]
    public void MarkClassified_KnownType_RecordsType_AndKeepsStatus(DocumentType type)
    {
        var document = new Document("form.pdf");
        document.MarkProcessing();

        document.MarkClassified(type);

        Assert.Equal(type, document.Type);
        Assert.Equal(DocumentStatus.Processing, document.Status);
        Assert.Empty(document.ReviewReasons);
    }

    [Fact]
    public void MarkClassified_Unknown_NeedsReview_WithReason()
    {
        var document = new Document("scan.pdf");
        document.MarkProcessing();

        document.MarkClassified(DocumentType.Unknown);

        Assert.Equal(DocumentType.Unknown, document.Type);
        Assert.Equal(DocumentStatus.NeedsReview, document.Status);
        Assert.Contains("type could not be determined", Assert.Single(document.ReviewReasons));
        Assert.Null(document.Confidence);
    }

    [Fact]
    public void MarkClassified_LowConfidence_NeedsReview_WithReason_AndKeepsTheGuessedType()
    {
        var document = new Document("form.pdf");
        document.MarkProcessing();

        document.MarkClassified(new ClassificationResult(DocumentType.W2, 0.75));

        Assert.Equal(DocumentStatus.NeedsReview, document.Status);
        Assert.Equal(DocumentType.W2, document.Type);
        Assert.Equal(0.75, document.ClassificationConfidence);
        Assert.Equal("Classified as W2 with confidence 0.75, below the 0.90 threshold.", Assert.Single(document.ReviewReasons));
    }

    [Fact]
    public void MarkClassified_AtThreshold_IsAccepted()
    {
        var document = new Document("form.pdf");
        document.MarkProcessing();

        document.MarkClassified(new ClassificationResult(DocumentType.Form1099, Document.MinClassificationConfidence));

        Assert.Equal(DocumentStatus.Processing, document.Status);
        Assert.Empty(document.ReviewReasons);
    }

    [Fact]
    public void MarkClassified_UnknownWithReason_IncludesIt()
    {
        var document = new Document("bundle.pdf");

        document.MarkClassified(ClassificationResult.Unknown("the file contains more than one kind of form."));

        Assert.Equal("Document type could not be determined: the file contains more than one kind of form.",
            Assert.Single(document.ReviewReasons));
    }

    [Theory]
    [InlineData(-0.1)]
    [InlineData(1.1)]
    [InlineData(double.NaN)]
    public void ClassificationResult_RejectsConfidenceOutOfRange(double confidence)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new ClassificationResult(DocumentType.W2, confidence));
    }

    // --- Extracted values and weak-field reasons (AB#4) ---

    private static ExtractionResult W2Result(double documentConfidence, params (string Field, string Value, double? Confidence)[] fields) =>
        new(fields.ToDictionary(f => f.Field, f => f.Value),
            Math.Min(documentConfidence, fields.Where(f => f.Confidence is not null).Select(f => f.Confidence!.Value).DefaultIfEmpty(1.0).Min()),
            fields.Where(f => f.Confidence is not null).ToDictionary(f => f.Field, f => f.Confidence!.Value));

    [Fact]
    public void MarkExtracted_KeepsEachValueWithItsConfidence()
    {
        var document = new Document("w2.pdf");

        document.MarkExtracted(W2Result(0.99, ("EmployeeName", "Jane Sample", 0.97), ("Wages", "52000.00", 0.95)), []);

        Assert.Equal(DocumentStatus.Approved, document.Status);
        Assert.Equal(new ExtractedField("Jane Sample", 0.97), document.ExtractedFields["EmployeeName"]);
        Assert.Equal(new ExtractedField("52000.00", 0.95), document.ExtractedFields["Wages"]);
    }

    [Fact]
    public void LowConfidenceReason_NamesTheWeakFields_WeakestFirst()
    {
        var document = new Document("1099.pdf");

        document.MarkExtracted(W2Result(0.908,
            ("PayerName", "Sample Payer LLC", 0.888),
            ("PayerTin", "00-0000000", 0.912),
            ("RecipientName", "Jane Sample", 0.887),
            ("Income", "350.25", 0.806),
            ("Withholding", "35.00", 0.803)), []);

        Assert.Equal(
            "Extraction confidence 0.80 is below the 0.90 threshold. " +
            "Low-confidence fields: Withholding 0.80, Income 0.80, RecipientName 0.88, PayerName 0.88.",
            Assert.Single(document.ReviewReasons));
    }

    [Fact]
    public void LowDocumentConfidence_WithEveryFieldStrong_SaysSo()
    {
        var document = new Document("w2.pdf");

        document.MarkExtracted(W2Result(0.40, ("EmployeeName", "Jane Sample", 0.97), ("Wages", "52000.00", 0.95)), []);

        Assert.Equal(
            "Extraction confidence 0.40 is below the 0.90 threshold. " +
            "Every field is at or above the threshold; the document as a whole was read with low confidence.",
            Assert.Single(document.ReviewReasons));
    }

    [Fact]
    public void WithoutPerFieldConfidence_ReasonStaysGeneral_AndValuesAreStillKept()
    {
        var document = new Document("w2.pdf");

        document.MarkExtracted(new ExtractionResult(new Dictionary<string, string> { ["Wages"] = "52000.00" }, 0.60), []);

        Assert.Equal("Extraction confidence 0.60 is below the 0.90 threshold.", Assert.Single(document.ReviewReasons));
        Assert.Equal(new ExtractedField("52000.00", null), document.ExtractedFields["Wages"]);
    }

    [Fact]
    public void ConfidenceJustBelowThreshold_IsShownRoundedDown_NotAsTheThreshold()
    {
        var document = new Document("w2.pdf");

        document.MarkExtracted(W2Result(0.99, ("Wages", "52000.00", 0.899)), []);

        Assert.Equal(
            "Extraction confidence 0.89 is below the 0.90 threshold. Low-confidence fields: Wages 0.89.",
            Assert.Single(document.ReviewReasons));
    }

    [Fact]
    public void ReviewReason_AndValidationIssues_AreBothListed()
    {
        var document = new Document("w2.pdf");

        document.MarkExtracted(W2Result(0.99, ("Wages", "52000.00", 0.85)), ["Required field 'EmployerId' is missing or empty."]);

        Assert.Equal(2, document.ReviewReasons.Count);
        Assert.Contains("Wages 0.85", document.ReviewReasons[0]);
        Assert.Contains("EmployerId", document.ReviewReasons[1]);
    }

    [Fact]
    public void Reprocessing_OrFailing_ClearsOldExtractedValues()
    {
        var document = new Document("w2.pdf");
        document.MarkExtracted(W2Result(0.99, ("Wages", "52000.00", 0.95)), []);

        document.MarkProcessing();
        Assert.Empty(document.ExtractedFields);

        document.MarkExtracted(W2Result(0.99, ("Wages", "52000.00", 0.95)), []);
        document.MarkFailed();
        Assert.Empty(document.ExtractedFields);
    }

    [Fact]
    public void ExtractionResult_RejectsBadFieldConfidences()
    {
        var fields = new Dictionary<string, string> { ["Wages"] = "52000.00" };

        Assert.Throws<ArgumentException>(() =>
            new ExtractionResult(fields, 0.9, new Dictionary<string, double> { ["NotAField"] = 0.9 }));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new ExtractionResult(fields, 0.9, new Dictionary<string, double> { ["Wages"] = 1.5 }));
    }

    [Fact]
    public void MarkFailed_SetsStatusToFailed()
    {
        var document = new Document("invoice-001.pdf");

        document.MarkFailed();

        Assert.Equal(DocumentStatus.Failed, document.Status);
    }
}
