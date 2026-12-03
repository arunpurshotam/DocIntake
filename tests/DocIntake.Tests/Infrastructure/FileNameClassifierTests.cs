using DocIntake.Core.Domain;
using DocIntake.Infrastructure.Classification;

namespace DocIntake.Tests.Infrastructure;

public class FileNameClassifierTests
{
    private static Task<ClassificationResult> Classify(string fileName) =>
        new FileNameClassifier().ClassifyAsync(new Document(fileName), Stream.Null);

    [Theory]
    [InlineData("w2-good.pdf", DocumentType.W2)]
    [InlineData("2025_W2_Jane.PDF", DocumentType.W2)]
    [InlineData("employer-w-2.png", DocumentType.W2)]
    [InlineData("1099-nec.pdf", DocumentType.Form1099)]
    [InlineData("Form1099-INT.pdf", DocumentType.Form1099)]
    public async Task Match_IsClassified_WithFullConfidence(string fileName, DocumentType expected)
    {
        var result = await Classify(fileName);

        Assert.Equal(expected, result.Type);
        Assert.Equal(1.0, result.Confidence);
    }

    [Theory]
    [InlineData("scan-001.pdf")]
    [InlineData("invoice.pdf")]
    public async Task NoMatch_IsUnknown(string fileName)
    {
        Assert.Equal(DocumentType.Unknown, (await Classify(fileName)).Type);
    }

    [Fact]
    public async Task BothKeywords_IsUnknown_WithReason()
    {
        var result = await Classify("w2-and-1099-bundle.pdf");

        Assert.Equal(DocumentType.Unknown, result.Type);
        Assert.Contains("both a W-2 and a 1099", result.Reason);
    }
}
