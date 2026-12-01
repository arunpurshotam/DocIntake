using DocIntake.Core.Domain;

namespace DocIntake.Core.Validation;

/// <summary>One business check on extracted fields.</summary>
public interface IValidationRule
{
    /// <summary>
    /// Returns a message for each problem found; an empty list means the rule passed
    /// (or doesn't apply to this <paramref name="type"/>).
    /// </summary>
    IReadOnlyList<string> Validate(DocumentType type, ExtractionResult result);
}
