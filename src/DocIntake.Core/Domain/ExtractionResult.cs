namespace DocIntake.Core.Domain;

/// <summary>The fields an extractor read from a document, and how sure it is about them.</summary>
public class ExtractionResult
{
    public ExtractionResult(
        IReadOnlyDictionary<string, string> fields,
        double confidence,
        IReadOnlyDictionary<string, double>? fieldConfidences = null)
    {
        ArgumentNullException.ThrowIfNull(fields);
        ThrowIfOutOfRange(confidence, nameof(confidence));

        fieldConfidences ??= new Dictionary<string, double>();
        foreach (var (name, fieldConfidence) in fieldConfidences)
        {
            if (!fields.ContainsKey(name))
            {
                throw new ArgumentException($"Confidence given for '{name}', which is not an extracted field.", nameof(fieldConfidences));
            }
            ThrowIfOutOfRange(fieldConfidence, nameof(fieldConfidences));
        }

        Fields = fields;
        Confidence = confidence;
        FieldConfidences = fieldConfidences;
    }

    /// <summary>Extracted values keyed by field name, e.g. "Wages" -> "52000.00".</summary>
    public IReadOnlyDictionary<string, string> Fields { get; }

    /// <summary>
    /// Overall extraction confidence from 0.0 to 1.0. Extractors report the lowest of the
    /// document's and the fields' confidences, so one doubtful value lowers it.
    /// </summary>
    public double Confidence { get; }

    /// <summary>Per-field confidence (0.0 to 1.0), for the fields the extractor reported one for.</summary>
    public IReadOnlyDictionary<string, double> FieldConfidences { get; }

    private static void ThrowIfOutOfRange(double value, string paramName)
    {
        if (double.IsNaN(value) || value < 0.0 || value > 1.0)
        {
            throw new ArgumentOutOfRangeException(paramName, value, "Confidence must be between 0.0 and 1.0.");
        }
    }
}
