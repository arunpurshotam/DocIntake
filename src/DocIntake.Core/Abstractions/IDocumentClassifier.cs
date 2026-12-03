using DocIntake.Core.Domain;

namespace DocIntake.Core.Abstractions;

/// <summary>
/// Decides what kind of form a document is, before any fields are extracted.
/// May throw <see cref="TransientExtractionException"/> for temporary failures (these are retried).
/// </summary>
public interface IDocumentClassifier
{
    /// <summary>Returns the form type and confidence; <see cref="DocumentType.Unknown"/> if it can't tell.</summary>
    Task<ClassificationResult> ClassifyAsync(Document doc, Stream content);
}
