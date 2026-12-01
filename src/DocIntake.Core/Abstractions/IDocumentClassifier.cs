using DocIntake.Core.Domain;

namespace DocIntake.Core.Abstractions;

/// <summary>Decides what kind of form a document is, before any fields are extracted.</summary>
public interface IDocumentClassifier
{
    /// <summary>Returns the form type, or <see cref="DocumentType.Unknown"/> if it can't tell.</summary>
    Task<DocumentType> ClassifyAsync(Document doc, Stream content);
}
