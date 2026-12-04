using System.Collections.Concurrent;
using DocIntake.Core.Abstractions;
using DocIntake.Core.Domain;

namespace DocIntake.Infrastructure.Extraction;

/// <summary>
/// Stand-in extractor that returns fixed, synthetic fields for the document's classified type:
///   W2       -> EmployeeName, EmployerId, Wages, Withholding
///   Form1099 -> PayerName, PayerTin, RecipientName, Income, Withholding
/// (A document that hasn't been classified is treated as a W-2.)
/// The file name picks the scenario, so each pipeline path can be tried by hand:
///   contains "broken" -> permanent error (no retries; Failed + dead letter)
///   contains "flaky"  -> transient error on the first 2 attempts for that document, then succeeds
///   contains "blurry" -> confidence 0.60 (NeedsReview)
///   contains "good"   -> confidence 0.95 (Approved)
///   anything else     -> confidence 0.80 (NeedsReview; unknown quality goes to a human)
/// "flaky" combines with the confidence keywords, e.g. "w2-flaky-good.pdf" ends up Approved.
/// Matching ignores case. The content stream is not read.
/// </summary>
public class FakeExtractor : IExtractor
{
    public const double GoodConfidence = 0.95;
    public const double BlurryConfidence = 0.60;
    public const double DefaultConfidence = 0.80;
    public const int FlakyFailuresBeforeSuccess = 2;

    // Attempts seen per document, so "flaky" fails a fixed number of times per document.
    private readonly ConcurrentDictionary<Guid, int> _attempts = new();

    public Task<ExtractionResult> ExtractAsync(Document doc, Stream content)
    {
        ArgumentNullException.ThrowIfNull(doc);

        var attempt = _attempts.AddOrUpdate(doc.Id, 1, (_, previous) => previous + 1);

        if (NameContains(doc, "broken"))
        {
            throw new InvalidOperationException($"Simulated permanent extraction failure for '{doc.FileName}'.");
        }

        if (NameContains(doc, "flaky") && attempt <= FlakyFailuresBeforeSuccess)
        {
            throw new TransientExtractionException(
                $"Simulated temporary extraction failure for '{doc.FileName}' (attempt {attempt}).");
        }

        var confidence = NameContains(doc, "blurry") ? BlurryConfidence
            : NameContains(doc, "good") ? GoodConfidence
            : DefaultConfidence;

        var fields = doc.Type switch
        {
            DocumentType.Form1099 => Form1099Fields(),
            null or DocumentType.W2 => W2Fields(),
            _ => throw new InvalidOperationException($"FakeExtractor can't extract a document of type {doc.Type}."),
        };

        // Every field gets the scenario's confidence, so "blurry" files show which fields are doubtful.
        var fieldConfidences = fields.Keys.ToDictionary(name => name, _ => confidence);
        return Task.FromResult(new ExtractionResult(fields, confidence, fieldConfidences));
    }

    // Synthetic sample values only; no real personal data.
    private static Dictionary<string, string> W2Fields() => new()
    {
        ["EmployeeName"] = "Jane Sample",
        ["EmployerId"] = "00-0000000",
        ["Wages"] = "52000.00",
        ["Withholding"] = "7800.00",
    };

    private static Dictionary<string, string> Form1099Fields() => new()
    {
        ["PayerName"] = "Sample Payer LLC",
        ["PayerTin"] = "00-0000000",
        ["RecipientName"] = "Jane Sample",
        ["Income"] = "12000.00",
        ["Withholding"] = "1800.00",
    };

    private static bool NameContains(Document doc, string keyword) =>
        doc.FileName.Contains(keyword, StringComparison.OrdinalIgnoreCase);
}
