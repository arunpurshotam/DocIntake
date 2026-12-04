namespace DocIntake.Core.Domain;

/// <summary>A document submitted for intake, plus its processing outcome.</summary>
public class Document
{
    /// <summary>Extraction confidence at or above this value is auto-approved.</summary>
    public const double AutoApproveThreshold = 0.90;

    public Document(string fileName, string? contentHash = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(fileName);

        Id = Guid.NewGuid();
        FileName = fileName;
        ContentHash = contentHash;
        Status = DocumentStatus.Received;
        CreatedAt = DateTimeOffset.UtcNow;
    }

    public Guid Id { get; }
    public string FileName { get; }

    /// <summary>SHA-256 of the uploaded bytes (lowercase hex), used to detect duplicate uploads.</summary>
    public string? ContentHash { get; }

    public DocumentStatus Status { get; private set; }

    /// <summary>The form type found by classification; null until the document has been classified.</summary>
    public DocumentType? Type { get; private set; }

    /// <summary>How sure classification was about <see cref="Type"/>; null until classified.</summary>
    public double? ClassificationConfidence { get; private set; }

    /// <summary>Classification below this confidence is sent to a human before any extraction.</summary>
    public const double MinClassificationConfidence = 0.90;

    /// <summary>Extraction confidence from 0.0 to 1.0; null until extraction has run.</summary>
    public double? Confidence { get; private set; }

    public DateTimeOffset CreatedAt { get; }

    private readonly List<string> _reviewReasons = [];

    /// <summary>Why a human needs to look at this document; empty unless Status is NeedsReview.</summary>
    public IReadOnlyList<string> ReviewReasons => _reviewReasons;

    private readonly Dictionary<string, ExtractedField> _extractedFields = new();

    /// <summary>
    /// The values extraction read, each with its confidence, so a reviewer can check them
    /// against the document. Empty until extraction has run (and after a failure).
    /// </summary>
    public IReadOnlyDictionary<string, ExtractedField> ExtractedFields => _extractedFields;

    /// <summary>Records that a worker has picked the document up and is extracting it.</summary>
    public void MarkProcessing()
    {
        _reviewReasons.Clear();
        _extractedFields.Clear();
        Status = DocumentStatus.Processing;
    }

    /// <summary>Records a classification that is certain (confidence 1.0).</summary>
    public void MarkClassified(DocumentType type) => MarkClassified(new ClassificationResult(type, 1.0));

    /// <summary>
    /// Records the classification. The document goes straight to NeedsReview, with a reason and
    /// without extraction, when the type is <see cref="DocumentType.Unknown"/> or the confidence is
    /// below <see cref="MinClassificationConfidence"/>. Otherwise its status is unchanged.
    /// </summary>
    public void MarkClassified(ClassificationResult classification)
    {
        ArgumentNullException.ThrowIfNull(classification);

        Type = classification.Type;
        ClassificationConfidence = classification.Confidence;

        string? reason = null;
        if (classification.Type == DocumentType.Unknown)
        {
            reason = classification.Reason is null
                ? "Document type could not be determined (expected a W-2 or 1099)."
                : $"Document type could not be determined: {classification.Reason}";
        }
        else if (classification.Confidence < MinClassificationConfidence)
        {
            reason = FormattableString.Invariant(
                $"Classified as {classification.Type} with confidence {Shown(classification.Confidence)}, below the {MinClassificationConfidence:0.00} threshold.");
        }

        if (reason is not null)
        {
            _reviewReasons.Clear();
            _reviewReasons.Add(reason);
            Status = DocumentStatus.NeedsReview;
        }
    }

    /// <summary>Records a successful extraction that had no validation issues (no field details).</summary>
    public void MarkExtracted(double confidence) => MarkExtracted(confidence, []);

    /// <summary>Records a successful extraction from just its overall confidence (no field details).</summary>
    public void MarkExtracted(double confidence, IEnumerable<string> validationIssues) =>
        ApplyExtraction(confidence, new Dictionary<string, ExtractedField>(), validationIssues);

    /// <summary>
    /// Records a successful extraction, keeping each extracted value and its confidence.
    /// The document is Approved only when confidence is at least <see cref="AutoApproveThreshold"/>
    /// and there are no validation issues; otherwise it goes to NeedsReview with a reason for each
    /// problem. A low-confidence reason names the fields below the threshold, weakest first.
    /// </summary>
    public void MarkExtracted(ExtractionResult result, IEnumerable<string> validationIssues)
    {
        ArgumentNullException.ThrowIfNull(result);

        var fields = result.Fields.ToDictionary(
            field => field.Key,
            field => new ExtractedField(
                field.Value,
                result.FieldConfidences.TryGetValue(field.Key, out var confidence) ? confidence : null));

        ApplyExtraction(result.Confidence, fields, validationIssues);
    }

    private void ApplyExtraction(double confidence, IReadOnlyDictionary<string, ExtractedField> fields, IEnumerable<string> validationIssues)
    {
        if (double.IsNaN(confidence) || confidence < 0.0 || confidence > 1.0)
        {
            throw new ArgumentOutOfRangeException(nameof(confidence), confidence, "Confidence must be between 0.0 and 1.0.");
        }
        ArgumentNullException.ThrowIfNull(validationIssues);

        Confidence = confidence;
        _reviewReasons.Clear();
        _extractedFields.Clear();
        foreach (var (name, field) in fields)
        {
            _extractedFields[name] = field;
        }

        if (confidence < AutoApproveThreshold)
        {
            _reviewReasons.Add(LowExtractionConfidenceReason(confidence, fields));
        }
        _reviewReasons.AddRange(validationIssues);

        Status = _reviewReasons.Count == 0
            ? DocumentStatus.Approved
            : DocumentStatus.NeedsReview;
    }

    /// <summary>
    /// e.g. "Extraction confidence 0.80 is below the 0.90 threshold. Low-confidence fields:
    /// Withholding 0.80, Income 0.80, RecipientName 0.88, PayerName 0.88."
    /// </summary>
    private static string LowExtractionConfidenceReason(double confidence, IReadOnlyDictionary<string, ExtractedField> fields)
    {
        var reason = FormattableString.Invariant(
            $"Extraction confidence {Shown(confidence)} is below the {AutoApproveThreshold:0.00} threshold.");

        if (!fields.Values.Any(f => f.Confidence is not null))
        {
            return reason; // the extractor gave no per-field detail
        }

        var weak = fields
            .Where(f => f.Value.Confidence < AutoApproveThreshold)
            .OrderBy(f => f.Value.Confidence)
            .ThenBy(f => f.Key, StringComparer.Ordinal)
            .Select(f => $"{f.Key} {Shown(f.Value.Confidence!.Value)}")
            .ToList();

        return weak.Count > 0
            ? $"{reason} Low-confidence fields: {string.Join(", ", weak)}."
            : $"{reason} Every field is at or above the threshold; the document as a whole was read with low confidence.";
    }

    /// <summary>
    /// Confidence for display, rounded DOWN to 2 decimals, so a value below a threshold never
    /// prints as the threshold itself (0.899 shows as "0.89", not "0.90").
    /// </summary>
    private static string Shown(double confidence) =>
        (Math.Floor(confidence * 100 + 1e-9) / 100).ToString("0.00", System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>Records that processing failed for this document.</summary>
    public void MarkFailed()
    {
        _reviewReasons.Clear();
        _extractedFields.Clear();
        Status = DocumentStatus.Failed;
    }
}
