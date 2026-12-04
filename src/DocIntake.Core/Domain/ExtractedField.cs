namespace DocIntake.Core.Domain;

/// <summary>
/// One value read from a document, with the extractor's confidence in it (0.0 to 1.0),
/// or null when the extractor didn't report one. Shown to reviewers next to the review reasons.
/// </summary>
public record ExtractedField(string Value, double? Confidence);
