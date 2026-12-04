using DocIntake.Core.Abstractions;
using DocIntake.Core.Domain;

namespace DocIntake.Infrastructure.Classification;

/// <summary>
/// Classifies by file name (case-insensitive), with full confidence when it matches:
///   contains "w2" or "w-2" -> W2
///   contains "1099"        -> Form1099
///   neither, or both       -> Unknown (a human decides)
/// Used for local runs and tests (the Fake provider). With Document Intelligence enabled,
/// <see cref="ContentClassifier"/> classifies by content instead.
/// </summary>
public class FileNameClassifier : IDocumentClassifier
{
    public Task<ClassificationResult> ClassifyAsync(Document doc, Stream content)
    {
        ArgumentNullException.ThrowIfNull(doc);

        var name = doc.FileName;
        var isW2 = Contains(name, "w2") || Contains(name, "w-2");
        var is1099 = Contains(name, "1099");

        var result = (isW2, is1099) switch
        {
            (true, false) => new ClassificationResult(DocumentType.W2, 1.0),
            (false, true) => new ClassificationResult(DocumentType.Form1099, 1.0),
            (true, true) => ClassificationResult.Unknown("the file name mentions both a W-2 and a 1099."),
            _ => ClassificationResult.Unknown(),
        };
        return Task.FromResult(result);
    }

    private static bool Contains(string fileName, string keyword) =>
        fileName.Contains(keyword, StringComparison.OrdinalIgnoreCase);
}
