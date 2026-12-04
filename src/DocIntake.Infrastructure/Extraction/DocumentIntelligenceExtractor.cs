using System.Globalization;
using Azure.AI.DocumentIntelligence;
using DocIntake.Core.Abstractions;
using DocIntake.Core.Domain;
using DocIntake.Infrastructure.DocumentIntelligence;

namespace DocIntake.Infrastructure.Extraction;

/// <summary>
/// Extracts fields with Azure AI Document Intelligence's unified US tax model (prebuilt-tax.us),
/// for W-2s and 1099s. Uses the analyzed document that matches the document's classified type
/// (the most confident one if there are several, e.g. multiple W-2 copies).
///
/// W-2:
///   Employee.Name -> EmployeeName, Employer.IdNumber -> EmployerId,
///   WagesTipsAndOtherCompensation (box 1) -> Wages, FederalIncomeTaxWithheld (box 2) -> Withholding
/// 1099 (all variants share Payer/Recipient; boxes are top-level or under Transactions[0]):
///   Payer.Name -> PayerName, Payer.TIN -> PayerTin, Recipient.Name -> RecipientName,
///   income box -> Income (NEC: Box1 nonemployee compensation, INT: Box1 interest, DIV: Box1a dividends;
///   other variants have no single income box, so Income is left out and validation sends it to review),
///   Box4 (federal income tax withheld) -> Withholding
/// Amounts are formatted as 0.00. Fields the service doesn't return are left out.
///
/// Confidence is the LOWEST of the document's confidence and the mapped fields' confidences,
/// so one uncertain amount is enough to send the document to review.
/// Errors are mapped by <see cref="DocumentIntelligenceAnalyzer"/> (transient vs permanent).
/// </summary>
public class DocumentIntelligenceExtractor(DocumentIntelligenceAnalyzer analyzer) : IExtractor
{
    private static readonly Dictionary<string, string> IncomeBoxBy1099Variant = new(StringComparer.OrdinalIgnoreCase)
    {
        ["NEC"] = "Box1",
        ["INT"] = "Box1",
        ["DIV"] = "Box1a",
    };

    /// <summary>Convenience constructor: builds its own analyzer from options (validated here).</summary>
    public DocumentIntelligenceExtractor(DocumentIntelligenceOptions options, DocumentIntelligenceClientOptions? clientOptions = null)
        : this(new DocumentIntelligenceAnalyzer(options, clientOptions))
    {
    }

    public async Task<ExtractionResult> ExtractAsync(Document doc, Stream content)
    {
        ArgumentNullException.ThrowIfNull(doc);
        ArgumentNullException.ThrowIfNull(content);

        if (doc.Type == DocumentType.Unknown)
        {
            throw new NotSupportedException("Can't extract a document whose type is Unknown.");
        }

        var result = await analyzer.AnalyzeAsync(content);

        // Unclassified documents (e.g. used directly) take the type of the first form found.
        var wanted = doc.Type ?? DocumentIntelligenceAnalyzer.MapDocType(result.Documents.FirstOrDefault()?.DocumentType);
        var match = result.Documents
            .Where(d => DocumentIntelligenceAnalyzer.MapDocType(d.DocumentType) == wanted)
            .MaxBy(d => d.Confidence);

        if (match is null)
        {
            // The expected form wasn't found: not a system failure, so send it to a human (confidence 0).
            return new ExtractionResult(new Dictionary<string, string>(), 0.0);
        }

        var mapper = new FieldMapper(match.Confidence);
        if (wanted == DocumentType.W2)
        {
            mapper.Map("EmployeeName", Nested(match.Fields, "Employee", "Name"), Text);
            mapper.Map("EmployerId", Nested(match.Fields, "Employer", "IdNumber"), Text);
            mapper.Map("Wages", Field(match.Fields, "WagesTipsAndOtherCompensation"), Amount);
            mapper.Map("Withholding", Field(match.Fields, "FederalIncomeTaxWithheld"), Amount);
        }
        else
        {
            mapper.Map("PayerName", Nested(match.Fields, "Payer", "Name"), Text);
            mapper.Map("PayerTin", Nested(match.Fields, "Payer", "TIN"), Text);
            mapper.Map("RecipientName", Nested(match.Fields, "Recipient", "Name"), Text);
            if (IncomeBoxBy1099Variant.TryGetValue(Variant1099(match.DocumentType), out var incomeBox))
            {
                mapper.Map("Income", Box(match.Fields, incomeBox), Amount);
            }
            mapper.Map("Withholding", Box(match.Fields, "Box4"), Amount);
        }

        return mapper.ToResult();
    }

    /// <summary>"tax.us.1099INT.2022" -> "INT".</summary>
    private static string Variant1099(string docType)
    {
        var rest = docType["tax.us.1099".Length..];
        var dot = rest.IndexOf('.');
        return dot < 0 ? rest : rest[..dot];
    }

    /// <summary>Collects mapped fields, each field's confidence, and the lowest confidence seen.</summary>
    private sealed class FieldMapper(double documentConfidence)
    {
        private readonly Dictionary<string, string> _fields = new();
        private readonly Dictionary<string, double> _fieldConfidences = new();

        public void Map(string ourName, DocumentField? field, Func<DocumentField, string?> read)
        {
            var value = field is null ? null : read(field);
            if (string.IsNullOrWhiteSpace(value))
            {
                return;
            }
            _fields[ourName] = value.Trim();
            if (field!.Confidence is float confidence)
            {
                _fieldConfidences[ourName] = Math.Clamp(confidence, 0.0, 1.0);
            }
        }

        public ExtractionResult ToResult() => new(
            _fields,
            Math.Clamp(_fieldConfidences.Values.Append(documentConfidence).Min(), 0.0, 1.0),
            _fieldConfidences);
    }

    private static DocumentField? Field(IReadOnlyDictionary<string, DocumentField>? fields, string name) =>
        fields is not null && fields.TryGetValue(name, out var field) ? field : null;

    private static DocumentField? Nested(IReadOnlyDictionary<string, DocumentField>? fields, string parent, string child) =>
        Field(Field(fields, parent)?.ValueDictionary, child);

    /// <summary>A 1099 box: top-level on some variants (NEC, MISC), under Transactions[0] on others (INT, DIV).</summary>
    private static DocumentField? Box(IReadOnlyDictionary<string, DocumentField>? fields, string box) =>
        Field(fields, box) ?? Field(Field(fields, "Transactions")?.ValueList?.FirstOrDefault()?.ValueDictionary, box);

    private static string? Text(DocumentField field) => field.ValueString ?? field.Content;

    // Prefer the parsed number; our validation rules expect plain amounts like "52000.00".
    private static string? Amount(DocumentField field) =>
        field.ValueDouble is double number ? number.ToString("0.00", CultureInfo.InvariantCulture)
        : field.ValueCurrency is { } currency ? currency.Amount.ToString("0.00", CultureInfo.InvariantCulture)
        : field.Content;
}
