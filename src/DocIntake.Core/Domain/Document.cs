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

    /// <summary>Records that a worker has picked the document up and is extracting it.</summary>
    public void MarkProcessing()
    {
        _reviewReasons.Clear();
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
                $"Classified as {classification.Type} with confidence {classification.Confidence:0.00}, below the {MinClassificationConfidence:0.00} threshold.");
        }

        if (reason is not null)
        {
            _reviewReasons.Clear();
            _reviewReasons.Add(reason);
            Status = DocumentStatus.NeedsReview;
        }
    }

    /// <summary>Records a successful extraction that had no validation issues.</summary>
    public void MarkExtracted(double confidence) => MarkExtracted(confidence, []);

    /// <summary>
    /// Records a successful extraction. The document is Approved only when confidence
    /// is at least <see cref="AutoApproveThreshold"/> and there are no validation issues;
    /// otherwise it goes to NeedsReview with a reason for each problem.
    /// </summary>
    public void MarkExtracted(double confidence, IEnumerable<string> validationIssues)
    {
        if (double.IsNaN(confidence) || confidence < 0.0 || confidence > 1.0)
        {
            throw new ArgumentOutOfRangeException(nameof(confidence), confidence, "Confidence must be between 0.0 and 1.0.");
        }
        ArgumentNullException.ThrowIfNull(validationIssues);

        Confidence = confidence;
        _reviewReasons.Clear();

        if (confidence < AutoApproveThreshold)
        {
            _reviewReasons.Add(FormattableString.Invariant(
                $"Extraction confidence {confidence:0.00} is below the {AutoApproveThreshold:0.00} threshold."));
        }
        _reviewReasons.AddRange(validationIssues);

        Status = _reviewReasons.Count == 0
            ? DocumentStatus.Approved
            : DocumentStatus.NeedsReview;
    }

    /// <summary>Records that processing failed for this document.</summary>
    public void MarkFailed()
    {
        _reviewReasons.Clear();
        Status = DocumentStatus.Failed;
    }
}
