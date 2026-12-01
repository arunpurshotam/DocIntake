using DocIntake.Core.Abstractions;
using DocIntake.Core.Domain;

namespace DocIntake.Infrastructure.Classification;

/// <summary>
/// Classifies by file name (case-insensitive):
///   contains "w2" or "w-2" -> W2
///   contains "1099"        -> Form1099
///   neither, or both       -> Unknown (a human decides)
/// A simple, predictable heuristic for local runs and tests. A content-based classifier
/// (e.g. Azure Document Intelligence's tax classification model) would replace it in production.
/// </summary>
public class FileNameClassifier : IDocumentClassifier
{
    public Task<DocumentType> ClassifyAsync(Document doc, Stream content)
    {
        ArgumentNullException.ThrowIfNull(doc);

        var name = doc.FileName;
        var isW2 = Contains(name, "w2") || Contains(name, "w-2");
        var is1099 = Contains(name, "1099");

        var type = (isW2, is1099) switch
        {
            (true, false) => DocumentType.W2,
            (false, true) => DocumentType.Form1099,
            _ => DocumentType.Unknown, // no match, or ambiguous
        };
        return Task.FromResult(type);
    }

    private static bool Contains(string fileName, string keyword) =>
        fileName.Contains(keyword, StringComparison.OrdinalIgnoreCase);
}
