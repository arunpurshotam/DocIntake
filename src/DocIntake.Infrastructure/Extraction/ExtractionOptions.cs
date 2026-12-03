namespace DocIntake.Infrastructure.Extraction;

/// <summary>Which <see cref="Core.Abstractions.IExtractor"/> the app uses.</summary>
public enum ExtractorProvider
{
    /// <summary>Synthetic results chosen by file name. No Azure needed; the default.</summary>
    Fake,

    /// <summary>
    /// Azure AI Document Intelligence: content-based classification and extraction with the
    /// unified US tax model (W-2 and 1099).
    /// </summary>
    DocumentIntelligence,
}

/// <summary>
/// Extraction settings, bound from the "Extraction" configuration section, e.g.
/// <code>
/// "Extraction": {
///   "Provider": "DocumentIntelligence",
///   "DocumentIntelligence": { "Endpoint": "https://&lt;resource&gt;.cognitiveservices.azure.com/" }
/// }
/// </code>
/// </summary>
public class ExtractionOptions
{
    public const string SectionName = "Extraction";

    public ExtractorProvider Provider { get; set; } = ExtractorProvider.Fake;

    public DocumentIntelligenceOptions DocumentIntelligence { get; set; } = new();
}

/// <summary>
/// Connection settings for Azure AI Document Intelligence ("Extraction:DocumentIntelligence").
/// Keep <see cref="ApiKey"/> out of appsettings.json. Supply it from a secret source instead;
/// each one maps onto the same configuration key:
///   local dev:    dotnet user-secrets set "Extraction:DocumentIntelligence:ApiKey" "&lt;key&gt;"
///   environment:  Extraction__DocumentIntelligence__ApiKey
///   Key Vault:    a secret named Extraction--DocumentIntelligence--ApiKey
///                 (the Key Vault configuration provider turns "--" into ":")
/// </summary>
public class DocumentIntelligenceOptions
{
    /// <summary>
    /// The unified US tax model: detects which tax form(s) a file contains (W-2, 1099 variants,
    /// 1098, ...) and extracts their fields, so one model serves classification and extraction.
    /// </summary>
    public const string UnifiedTaxModelId = "prebuilt-tax.us";

    /// <summary>Resource endpoint, e.g. https://my-resource.cognitiveservices.azure.com/</summary>
    public string? Endpoint { get; set; }

    /// <summary>Resource key. A secret: never log it or commit it.</summary>
    public string? ApiKey { get; set; }

    public string ModelId { get; set; } = UnifiedTaxModelId;

    /// <summary>
    /// Returns a description of each problem, naming the configuration key to fix.
    /// Never includes the key's value.
    /// </summary>
    public IReadOnlyList<string> Validate()
    {
        const string prefix = ExtractionOptions.SectionName + ":DocumentIntelligence:";
        var problems = new List<string>();

        if (string.IsNullOrWhiteSpace(Endpoint))
        {
            problems.Add($"'{prefix}Endpoint' is not set.");
        }
        else if (!Uri.TryCreate(Endpoint, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps)
        {
            problems.Add($"'{prefix}Endpoint' must be an absolute https:// URL.");
        }

        if (string.IsNullOrWhiteSpace(ApiKey))
        {
            problems.Add($"'{prefix}ApiKey' is not set (use user-secrets, an environment variable, or Key Vault).");
        }

        if (string.IsNullOrWhiteSpace(ModelId))
        {
            problems.Add($"'{prefix}ModelId' is empty.");
        }

        return problems;
    }
}
