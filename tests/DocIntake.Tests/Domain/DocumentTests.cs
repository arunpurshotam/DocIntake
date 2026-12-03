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

    [Fact]
    public void MarkFailed_SetsStatusToFailed()
    {
        var document = new Document("invoice-001.pdf");

        document.MarkFailed();

        Assert.Equal(DocumentStatus.Failed, document.Status);
    }
}
