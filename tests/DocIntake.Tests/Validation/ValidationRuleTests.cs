using DocIntake.Core.Domain;
using DocIntake.Core.Validation;

namespace DocIntake.Tests.Validation;

public class ValidationRuleTests
{
    private static ExtractionResult ValidFields(Action<Dictionary<string, string>>? change = null)
    {
        var fields = new Dictionary<string, string>
        {
            ["EmployeeName"] = "Jane Sample",
            ["EmployerId"] = "00-0000000",
            ["Wages"] = "52000.00",
            ["Withholding"] = "7800.00",
        };
        change?.Invoke(fields);
        return new ExtractionResult(fields, 0.95);
    }

    // --- RequiredFieldsRule ---

    [Fact]
    public void RequiredFields_AllPresent_NoIssues()
    {
        Assert.Empty(new RequiredFieldsRule().Validate(DocumentType.W2, ValidFields()));
    }

    [Theory]
    [InlineData("EmployeeName")]
    [InlineData("EmployerId")]
    [InlineData("Wages")]
    public void RequiredFields_Missing_ReportsThatField(string field)
    {
        var issues = new RequiredFieldsRule().Validate(DocumentType.W2, ValidFields(f => f.Remove(field)));

        var issue = Assert.Single(issues);
        Assert.Contains(field, issue);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void RequiredFields_Blank_IsReported(string blank)
    {
        var issues = new RequiredFieldsRule().Validate(DocumentType.W2, ValidFields(f => f["EmployeeName"] = blank));

        Assert.Contains("EmployeeName", Assert.Single(issues));
    }

    [Fact]
    public void RequiredFields_WithholdingIsOptional()
    {
        Assert.Empty(new RequiredFieldsRule().Validate(DocumentType.W2, ValidFields(f => f.Remove("Withholding"))));
    }

    // --- WithholdingRule ---

    [Fact]
    public void Withholding_LessThanWages_NoIssues()
    {
        Assert.Empty(new WithholdingRule().Validate(DocumentType.W2, ValidFields()));
    }

    [Fact]
    public void Withholding_EqualToWages_NoIssues()
    {
        Assert.Empty(new WithholdingRule().Validate(DocumentType.W2, ValidFields(f => f["Withholding"] = "52000.00")));
    }

    [Fact]
    public void Withholding_GreaterThanWages_IsReported()
    {
        var issues = new WithholdingRule().Validate(DocumentType.W2, ValidFields(f => f["Withholding"] = "60000.00"));

        Assert.Contains("greater than Wages", Assert.Single(issues));
    }

    [Fact]
    public void Withholding_ComparesNumbersNotText()
    {
        // As text "9000" > "10000"; as numbers it is not.
        var issues = new WithholdingRule().Validate(DocumentType.W2, ValidFields(f =>
        {
            f["Wages"] = "10,000.00";
            f["Withholding"] = "9000";
        }));

        Assert.Empty(issues);
    }

    [Fact]
    public void Withholding_NotANumber_IsReported()
    {
        var issues = new WithholdingRule().Validate(DocumentType.W2, ValidFields(f => f["Withholding"] = "abc"));

        Assert.Contains("not a valid amount", Assert.Single(issues));
    }

    [Fact]
    public void Withholding_MissingValues_AreLeftToRequiredFieldsRule()
    {
        Assert.Empty(new WithholdingRule().Validate(DocumentType.W2, ValidFields(f => f.Remove("Withholding"))));
        Assert.Empty(new WithholdingRule().Validate(DocumentType.W2, ValidFields(f => f.Remove("Wages"))));
    }

    // --- Form 1099 ---

    private static ExtractionResult Valid1099(Action<Dictionary<string, string>>? change = null)
    {
        var fields = new Dictionary<string, string>
        {
            ["PayerName"] = "Sample Payer LLC",
            ["PayerTin"] = "00-0000000",
            ["RecipientName"] = "Jane Sample",
            ["Income"] = "12000.00",
            ["Withholding"] = "1800.00",
        };
        change?.Invoke(fields);
        return new ExtractionResult(fields, 0.95);
    }

    [Fact]
    public void Form1099_AllFieldsPresent_NoIssues()
    {
        var validator = new Validator([new RequiredFieldsRule(), new WithholdingRule()]);

        Assert.Empty(validator.Validate(DocumentType.Form1099, Valid1099()));
    }

    [Theory]
    [InlineData("PayerName")]
    [InlineData("PayerTin")]
    [InlineData("RecipientName")]
    [InlineData("Income")]
    public void Form1099_MissingRequiredField_IsReported(string field)
    {
        var issues = new RequiredFieldsRule().Validate(DocumentType.Form1099, Valid1099(f => f.Remove(field)));

        Assert.Contains(field, Assert.Single(issues));
    }

    [Fact]
    public void Form1099_WithholdingGreaterThanIncome_IsReported()
    {
        var issues = new WithholdingRule().Validate(DocumentType.Form1099, Valid1099(f => f["Withholding"] = "20000.00"));

        Assert.Contains("greater than Income", Assert.Single(issues));
    }

    [Fact]
    public void RulesCheckTheFieldsOfTheGivenType_NotTheOtherType()
    {
        // A valid W-2 lacks every 1099 field, and vice versa.
        Assert.Equal(4, new RequiredFieldsRule().Validate(DocumentType.Form1099, ValidFields()).Count);
        Assert.Equal(3, new RequiredFieldsRule().Validate(DocumentType.W2, Valid1099()).Count);
    }

    [Fact]
    public void UnknownType_HasNoRules()
    {
        var validator = new Validator([new RequiredFieldsRule(), new WithholdingRule()]);

        Assert.Empty(validator.Validate(DocumentType.Unknown, new ExtractionResult(new Dictionary<string, string>(), 0.5)));
    }

    // --- Validator ---

    [Fact]
    public void Validator_CollectsIssuesFromAllRules()
    {
        var validator = new Validator([new RequiredFieldsRule(), new WithholdingRule()]);

        var issues = validator.Validate(DocumentType.W2, ValidFields(f =>
        {
            f.Remove("EmployerId");
            f["Withholding"] = "99999.00";
        }));

        Assert.Equal(2, issues.Count);
    }
}
