using System.Globalization;
using Azure;
using Azure.AI.DocumentIntelligence;
using DocIntake.Core.Abstractions;
using DocIntake.Core.Domain;

namespace DocIntake.Infrastructure.Extraction;

/// <summary>
/// Extracts W-2 fields with Azure AI Document Intelligence (prebuilt-tax.us.w2 by default).
///
/// Field mapping:
///   Employee.Name                 -> EmployeeName
///   Employer.IdNumber             -> EmployerId
///   WagesTipsAndOtherCompensation -> Wages        (box 1, formatted as 0.00)
///   FederalIncomeTaxWithheld      -> Withholding  (box 2, formatted as 0.00)
/// Fields the service doesn't return are left out, so the validation rules flag them.
///
/// Confidence is the LOWEST of the document's confidence and the confidences of the mapped
/// fields, so one uncertain wage figure is enough to send the document to review.
///
/// Errors: 408, 429, 5xx and network failures/timeouts become <see cref="TransientExtractionException"/>
/// (retried by our policy). Any other service error is permanent. The SDK's own retries are
/// turned off, so our retry policy is the only one: no retries stacked on top of retries.
/// </summary>
public class DocumentIntelligenceExtractor : IExtractor
{
    private readonly DocumentIntelligenceClient _client;
    private readonly string _modelId;

    /// <param name="options">Endpoint, key and model id. Validated here, so bad config fails at startup.</param>
    /// <param name="clientOptions">Optional SDK options; tests use this to plug in a fake HTTP transport.</param>
    public DocumentIntelligenceExtractor(DocumentIntelligenceOptions options, DocumentIntelligenceClientOptions? clientOptions = null)
    {
        ArgumentNullException.ThrowIfNull(options);

        var problems = options.Validate();
        if (problems.Count > 0)
        {
            throw new InvalidOperationException(
                "Document Intelligence extraction is misconfigured: " + string.Join(" ", problems));
        }

        clientOptions ??= new DocumentIntelligenceClientOptions();
        clientOptions.Retry.MaxRetries = 0; // retries belong to IExtractionRetryPolicy

        _client = new DocumentIntelligenceClient(new Uri(options.Endpoint!), new AzureKeyCredential(options.ApiKey!), clientOptions);
        _modelId = options.ModelId;
    }

    public async Task<ExtractionResult> ExtractAsync(Document doc, Stream content)
    {
        ArgumentNullException.ThrowIfNull(doc);
        ArgumentNullException.ThrowIfNull(content);

        // Only the W-2 model is wired up; sending another form to it would return nonsense.
        if (doc.Type is { } type && type != DocumentType.W2)
        {
            throw new NotSupportedException($"The Document Intelligence extractor only handles W-2s, not {type}.");
        }

        var bytes = await BinaryData.FromStreamAsync(content);

        AnalyzeResult result;
        try
        {
            var operation = await _client.AnalyzeDocumentAsync(WaitUntil.Completed, _modelId, bytes);
            result = operation.Value;
        }
        catch (RequestFailedException ex) when (IsTransient(ex.Status))
        {
            throw new TransientExtractionException(
                $"Document Intelligence is temporarily unavailable ({Describe(ex)}).", ex);
        }
        catch (RequestFailedException ex)
        {
            // e.g. 400 unsupported/corrupt file, 401 bad key, 404 unknown model: retrying won't help.
            throw new InvalidOperationException($"Document Intelligence rejected the document ({Describe(ex)}).", ex);
        }
        catch (OperationCanceledException ex)
        {
            // No caller token reaches the SDK, so a cancellation here is the SDK's network timeout.
            throw new TransientExtractionException("Document Intelligence request timed out.", ex);
        }

        return MapW2(result);
    }

    // 0 = no HTTP response at all (connection failure).
    private static bool IsTransient(int status) => status is 0 or 408 or 429 or >= 500;

    private static string Describe(RequestFailedException ex) =>
        ex.Status == 0
            ? "no response from the service"
            : string.IsNullOrEmpty(ex.ErrorCode) ? $"HTTP {ex.Status}" : $"HTTP {ex.Status}, {ex.ErrorCode}";

    private static ExtractionResult MapW2(AnalyzeResult result)
    {
        var w2 = result.Documents.FirstOrDefault();
        if (w2 is null)
        {
            // Nothing recognised as a W-2: not a system failure, so send it to a human (confidence 0).
            return new ExtractionResult(new Dictionary<string, string>(), 0.0);
        }

        var fields = new Dictionary<string, string>();
        var confidences = new List<double> { w2.Confidence };

        void Map(string ourName, DocumentField? field, Func<DocumentField, string?> read)
        {
            var value = field is null ? null : read(field);
            if (string.IsNullOrWhiteSpace(value))
            {
                return;
            }
            fields[ourName] = value.Trim();
            if (field!.Confidence is float confidence)
            {
                confidences.Add(confidence);
            }
        }

        Map("EmployeeName", Nested(w2.Fields, "Employee", "Name"), Text);
        Map("EmployerId", Nested(w2.Fields, "Employer", "IdNumber"), Text);
        Map("Wages", Field(w2.Fields, "WagesTipsAndOtherCompensation"), Amount);
        Map("Withholding", Field(w2.Fields, "FederalIncomeTaxWithheld"), Amount);

        return new ExtractionResult(fields, Math.Clamp(confidences.Min(), 0.0, 1.0));
    }

    private static DocumentField? Field(IReadOnlyDictionary<string, DocumentField>? fields, string name) =>
        fields is not null && fields.TryGetValue(name, out var field) ? field : null;

    private static DocumentField? Nested(IReadOnlyDictionary<string, DocumentField>? fields, string parent, string child) =>
        Field(Field(fields, parent)?.ValueDictionary, child);

    private static string? Text(DocumentField field) => field.ValueString ?? field.Content;

    // Prefer the parsed number; our validation rules expect plain amounts like "52000.00".
    private static string? Amount(DocumentField field) =>
        field.ValueDouble is double number ? number.ToString("0.00", CultureInfo.InvariantCulture)
        : field.ValueCurrency is { } currency ? currency.Amount.ToString("0.00", CultureInfo.InvariantCulture)
        : field.Content;
}
