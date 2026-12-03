using Azure.Extensions.AspNetCore.Configuration.Secrets;
using DocIntake.Api.Configuration;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace DocIntake.Tests.Api;

public class KeyVaultConfigurationTests
{
    private const string VaultUri = "https://example-vault.vault.azure.net/";

    private static IConfiguration Config(params (string Key, string? Value)[] values) =>
        new ConfigurationBuilder().AddInMemoryCollection(values.ToDictionary(v => v.Key, v => v.Value)).Build();

    // --- When Key Vault is loaded ---

    [Fact]
    public void VaultUri_AndDocumentIntelligenceProvider_LoadsVault()
    {
        var uri = KeyVaultConfiguration.ResolveVaultUri(Config(
            ("KeyVault:VaultUri", VaultUri), ("Extraction:Provider", "DocumentIntelligence")));

        Assert.Equal(new Uri(VaultUri), uri);
    }

    [Fact]
    public void FakeProvider_DoesNotLoadVault_EvenWithVaultUri()
    {
        Assert.Null(KeyVaultConfiguration.ResolveVaultUri(Config(
            ("KeyVault:VaultUri", VaultUri), ("Extraction:Provider", "Fake"))));
        Assert.Null(KeyVaultConfiguration.ResolveVaultUri(Config(("KeyVault:VaultUri", VaultUri)))); // Fake is the default
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void NoVaultUri_DoesNotLoadVault(string? vaultUri)
    {
        Assert.Null(KeyVaultConfiguration.ResolveVaultUri(Config(
            ("KeyVault:VaultUri", vaultUri), ("Extraction:Provider", "DocumentIntelligence"))));
    }

    [Theory]
    [InlineData("not a url")]
    [InlineData("http://example-vault.vault.azure.net/")]
    public void InvalidVaultUri_FailsWithClearMessage(string vaultUri)
    {
        var ex = Assert.Throws<InvalidOperationException>(() => KeyVaultConfiguration.ResolveVaultUri(Config(
            ("KeyVault:VaultUri", vaultUri), ("Extraction:Provider", "DocumentIntelligence"))));

        Assert.Contains("KeyVault:VaultUri", ex.Message);
    }

    // --- Tests never touch Azure ---

    [Fact]
    public void AppUnderTest_HasNoKeyVaultSource_EvenWithDocumentIntelligenceSelected()
    {
        using var factory = new DocIntakeApiFactory();
        var app = factory.WithWebHostBuilder(b => b
            .UseSetting("Extraction:Provider", "DocumentIntelligence")
            .UseSetting("Extraction:DocumentIntelligence:Endpoint", "https://fake-di.cognitiveservices.azure.com/")
            .UseSetting("Extraction:DocumentIntelligence:ApiKey", "test-key-not-a-secret"));

        var configuration = (IConfigurationRoot)app.Services.GetRequiredService<IConfiguration>();

        Assert.DoesNotContain(configuration.Providers, p => p is AzureKeyVaultConfigurationProvider);
        Assert.Equal("", configuration[KeyVaultConfiguration.VaultUriKey]);
    }
}
