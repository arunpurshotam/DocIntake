using DocIntake.Core.Abstractions;
using DocIntake.Infrastructure.Extraction;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;

namespace DocIntake.Tests.Api;

/// <summary>Checks that "Extraction:Provider" picks the extractor the app actually uses.</summary>
public class ExtractorSelectionTests
{
    private static IExtractor ResolveExtractor(params (string Key, string Value)[] settings)
    {
        using var factory = new DocIntakeApiFactory();
        var configured = factory.WithWebHostBuilder(builder =>
        {
            foreach (var (key, value) in settings)
            {
                builder.UseSetting(key, value);
            }
        });
        return configured.Services.GetRequiredService<IExtractor>();
    }

    [Fact]
    public void Default_IsFakeExtractor_SoNoAzureIsNeeded()
    {
        Assert.IsType<FakeExtractor>(ResolveExtractor());
    }

    [Fact]
    public void DocumentIntelligenceProvider_WithSettings_UsesDocumentIntelligenceExtractor()
    {
        var extractor = ResolveExtractor(
            ("Extraction:Provider", "DocumentIntelligence"),
            ("Extraction:DocumentIntelligence:Endpoint", "https://fake-di.cognitiveservices.azure.com/"),
            ("Extraction:DocumentIntelligence:ApiKey", "test-key-not-a-secret"));

        Assert.IsType<DocumentIntelligenceExtractor>(extractor);
    }

    [Fact]
    public void DocumentIntelligenceProvider_WithoutKey_FailsWithClearMessage()
    {
        var ex = Assert.ThrowsAny<Exception>(() => ResolveExtractor(
            ("Extraction:Provider", "DocumentIntelligence"),
            ("Extraction:DocumentIntelligence:Endpoint", "https://fake-di.cognitiveservices.azure.com/")));

        Assert.Contains("Extraction:DocumentIntelligence:ApiKey", ex.ToString());
    }
}
