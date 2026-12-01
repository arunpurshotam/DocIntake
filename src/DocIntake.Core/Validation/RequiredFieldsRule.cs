using DocIntake.Core.Domain;

namespace DocIntake.Core.Validation;

/// <summary>Fails when a field every form of that type must have is missing or blank.</summary>
public class RequiredFieldsRule : IValidationRule
{
    private static readonly Dictionary<DocumentType, string[]> RequiredFields = new()
    {
        [DocumentType.W2] = ["EmployeeName", "EmployerId", "Wages"],
        [DocumentType.Form1099] = ["PayerName", "PayerTin", "RecipientName", "Income"],
    };

    public IReadOnlyList<string> Validate(DocumentType type, ExtractionResult result)
    {
        var issues = new List<string>();
        if (!RequiredFields.TryGetValue(type, out var required))
        {
            return issues; // Unknown documents are never extracted, so there's nothing to check.
        }

        foreach (var field in required)
        {
            if (!result.Fields.TryGetValue(field, out var value) || string.IsNullOrWhiteSpace(value))
            {
                issues.Add($"Required field '{field}' is missing or empty.");
            }
        }

        return issues;
    }
}
