using System.Globalization;
using DocIntake.Core.Domain;

namespace DocIntake.Core.Validation;

/// <summary>
/// Fails when tax withheld is more than the income it was withheld from:
/// Wages on a W-2, Income on a 1099.
/// </summary>
public class WithholdingRule : IValidationRule
{
    private static readonly Dictionary<DocumentType, string> IncomeField = new()
    {
        [DocumentType.W2] = "Wages",
        [DocumentType.Form1099] = "Income",
    };

    public IReadOnlyList<string> Validate(DocumentType type, ExtractionResult result)
    {
        var issues = new List<string>();
        if (!IncomeField.TryGetValue(type, out var incomeField))
        {
            return issues;
        }

        // Missing values are RequiredFieldsRule's job (Withholding itself is optional).
        if (!TryGetValue(result, incomeField, out var incomeText) || !TryGetValue(result, "Withholding", out var withholdingText))
        {
            return issues;
        }

        // A value that isn't a number can't be compared, so flag it rather than silently pass.
        var incomeOk = TryParseAmount(incomeText, out var income);
        var withholdingOk = TryParseAmount(withholdingText, out var withholding);
        if (!incomeOk)
        {
            issues.Add($"{incomeField} '{incomeText}' is not a valid amount.");
        }
        if (!withholdingOk)
        {
            issues.Add($"Withholding '{withholdingText}' is not a valid amount.");
        }

        if (incomeOk && withholdingOk && withholding > income)
        {
            issues.Add($"Withholding ({withholdingText}) is greater than {incomeField} ({incomeText}).");
        }

        return issues;
    }

    private static bool TryGetValue(ExtractionResult result, string field, out string value)
    {
        if (result.Fields.TryGetValue(field, out var raw) && !string.IsNullOrWhiteSpace(raw))
        {
            value = raw;
            return true;
        }

        value = "";
        return false;
    }

    // Accepts plain amounts like "52000.00" or "52,000.00"; culture-independent.
    private static bool TryParseAmount(string text, out decimal amount) =>
        decimal.TryParse(text, NumberStyles.Number, CultureInfo.InvariantCulture, out amount);
}
