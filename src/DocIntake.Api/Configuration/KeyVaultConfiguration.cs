using Azure.Identity;
using DocIntake.Infrastructure.Extraction;

namespace DocIntake.Api.Configuration;

/// <summary>
/// Adds Azure Key Vault secrets to configuration, signing in with <see cref="DefaultAzureCredential"/>
/// (Azure CLI / Visual Studio sign-in locally, managed identity in Azure; see <see cref="CreateCredential"/>). No keys or passwords
/// are stored for this: the vault URI is not a secret and lives in appsettings.json.
///
/// Secret names map onto configuration keys with "--" in place of ":", so the secret
/// "Extraction--DocumentIntelligence--ApiKey" becomes "Extraction:DocumentIntelligence:ApiKey".
/// </summary>
public static class KeyVaultConfiguration
{
    public const string VaultUriKey = "KeyVault:VaultUri";

    /// <summary>
    /// Loads Key Vault when it's needed: a vault URI is configured AND the Document Intelligence
    /// provider is selected (the vault currently only holds its settings). With the default Fake
    /// provider, local runs and tests never contact Azure.
    /// </summary>
    public static void AddKeyVaultIfNeeded(this ConfigurationManager configuration, IHostEnvironment environment)
    {
        var vaultUri = ResolveVaultUri(configuration);
        if (vaultUri is not null)
        {
            configuration.AddAzureKeyVault(vaultUri, CreateCredential(environment));
        }
    }

    /// <summary>
    /// DefaultAzureCredential. In Development, the managed-identity and workload-identity steps are
    /// skipped: they only work when running in Azure, and off Azure the managed-identity probe of the
    /// instance metadata endpoint can hang for a long time instead of failing fast. That leaves the
    /// developer sign-ins (Azure CLI, Visual Studio, VS Code, ...). Everywhere else the full chain
    /// is used, so the app's managed identity signs in when it runs in Azure.
    /// </summary>
    public static DefaultAzureCredential CreateCredential(IHostEnvironment environment) =>
        new(new DefaultAzureCredentialOptions
        {
            ExcludeManagedIdentityCredential = environment.IsDevelopment(),
            ExcludeWorkloadIdentityCredential = environment.IsDevelopment(),
        });

    /// <summary>The vault to load, or null if Key Vault isn't needed. Throws if the URI is invalid.</summary>
    public static Uri? ResolveVaultUri(IConfiguration configuration)
    {
        var value = configuration[VaultUriKey];
        var provider = configuration.GetValue<ExtractorProvider>(
            $"{ExtractionOptions.SectionName}:{nameof(ExtractionOptions.Provider)}");

        if (string.IsNullOrWhiteSpace(value) || provider != ExtractorProvider.DocumentIntelligence)
        {
            return null;
        }

        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps)
        {
            throw new InvalidOperationException(
                $"'{VaultUriKey}' must be an absolute https:// URL, e.g. https://<vault-name>.vault.azure.net/.");
        }

        return uri;
    }
}
