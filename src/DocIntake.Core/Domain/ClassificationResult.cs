namespace DocIntake.Core.Domain;

/// <summary>
/// What a classifier decided: the form type, how sure it is, and (for Unknown) an optional
/// explanation such as "found more than one kind of form".
/// </summary>
public record ClassificationResult
{
    public ClassificationResult(DocumentType type, double confidence, string? reason = null)
    {
        if (double.IsNaN(confidence) || confidence < 0.0 || confidence > 1.0)
        {
            throw new ArgumentOutOfRangeException(nameof(confidence), confidence, "Confidence must be between 0.0 and 1.0.");
        }

        Type = type;
        Confidence = confidence;
        Reason = reason;
    }

    public DocumentType Type { get; }

    /// <summary>Classification confidence from 0.0 to 1.0.</summary>
    public double Confidence { get; }

    /// <summary>Why the type is Unknown, when the classifier can say more than "not recognized".</summary>
    public string? Reason { get; }

    public static ClassificationResult Unknown(string? reason = null) => new(DocumentType.Unknown, 0.0, reason);
}
