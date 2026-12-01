using DocIntake.Core.Domain;
using DocIntake.Infrastructure.Classification;

namespace DocIntake.Tests.Infrastructure;

public class FileNameClassifierTests
{
    [Theory]
    [InlineData("w2-good.pdf", DocumentType.W2)]
    [InlineData("2025_W2_Jane.PDF", DocumentType.W2)]
    [InlineData("employer-w-2.png", DocumentType.W2)]
    [InlineData("1099-nec.pdf", DocumentType.Form1099)]
    [InlineData("Form1099-INT.pdf", DocumentType.Form1099)]
    [InlineData("scan-001.pdf", DocumentType.Unknown)]
    [InlineData("invoice.pdf", DocumentType.Unknown)]
    [InlineData("w2-and-1099-bundle.pdf", DocumentType.Unknown)] // ambiguous: let a human decide
    public async Task ClassifiesByFileName(string fileName, DocumentType expected)
    {
        var type = await new FileNameClassifier().ClassifyAsync(new Document(fileName), Stream.Null);

        Assert.Equal(expected, type);
    }
}
