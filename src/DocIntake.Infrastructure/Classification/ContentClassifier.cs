using DocIntake.Core.Abstractions;
using DocIntake.Core.Domain;
using DocIntake.Infrastructure.DocumentIntelligence;

namespace DocIntake.Infrastructure.Classification;

/// <summary>
/// Classifies by CONTENT with Azure AI Document Intelligence's unified US tax model
/// (prebuilt-tax.us), which detects which tax form(s) a file contains:
///   - no tax form found                           -> Unknown
///   - forms of one kind (e.g. several W-2 copies) -> that kind, at the best document's confidence
///   - more than one kind (e.g. a W-2 and a 1099)  -> Unknown (one form per upload)
///   - a form we don't process (1098, 1040, ...)   -> Unknown, naming the form
/// Low confidence is not decided here: the Document sends it to review (see MarkClassified).
/// Transient service errors surface as TransientExtractionException and are retried by the processor.
/// </summary>
public class ContentClassifier(DocumentIntelligenceAnalyzer analyzer) : IDocumentClassifier
{
    public async Task<ClassificationResult> ClassifyAsync(Document doc, Stream content)
    {
        ArgumentNullException.ThrowIfNull(doc);

        var result = await analyzer.AnalyzeAsync(content);
        var documents = result.Documents;
        if (documents.Count == 0)
        {
            return ClassificationResult.Unknown("no tax form was recognized.");
        }

        var kinds = documents.Select(d => DocumentIntelligenceAnalyzer.MapDocType(d.DocumentType)).Distinct().ToList();
        if (kinds.Count > 1)
        {
            var found = string.Join(", ", documents.Select(d => d.DocumentType).Distinct());
            return ClassificationResult.Unknown($"the file contains more than one kind of form ({found}); upload one form per document.");
        }

        if (kinds[0] == DocumentType.Unknown)
        {
            return ClassificationResult.Unknown($"recognized '{documents[0].DocumentType}', which this pipeline doesn't process.");
        }

        var best = documents.Max(d => d.Confidence);
        return new ClassificationResult(kinds[0], Math.Clamp(best, 0.0, 1.0));
    }
}
