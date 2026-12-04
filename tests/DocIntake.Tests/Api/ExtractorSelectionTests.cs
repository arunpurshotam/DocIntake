using DocIntake.Core.Abstractions;
using DocIntake.Infrastructure.Classification;
using DocIntake.Infrastructure.Extraction;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;

namespace DocIntake.Tests.Api;

/// <summary>Checks that "Extraction:Provider" picks the classifier and extractor the app actually uses.</summary>
public class ExtractorSelectionTests
{
    private static (IDocumentClassifier Classifier, IExtractor Extractor) Resolve(params (string Key, string Value)[] settings)
    {
        using var factory = new DocIntakeApiFactory();
        var configured = factory.WithWebHostBuilder(builder =>
        {
            foreach (var (key, value) in settings)
            {
                builder.UseSetting(key, value);
            }
        });
        return (configured.Services.GetRequiredService<IDocumentClassifier>(),
                configured.Services.GetRequiredService<IExtractor>());
    }

    private static readonly (string, string)[] DocumentIntelligenceSettings =
    [
        ("Extraction:Provider", "DocumentIntelligence"),
        ("Extraction:DocumentIntelligence:Endpoint", "https://fake-di.cognitiveservices.azure.com/"),
        ("Extraction:DocumentIntelligence:ApiKey", "test-key-not-a-secret"),
    ];

    [Fact]
    public void Default_IsFileNameClassifierAndFakeExtractor_SoNoAzureIsNeeded()
    {
        var (classifier, extractor) = Resolve();

        Assert.IsType<FileNameClassifier>(classifier);
        Assert.IsType<FakeExtractor>(extractor);
    }

    [Fact]
    public void DocumentIntelligenceProvider_UsesContentClassifierAndDocumentIntelligenceExtractor()
    {
        var (classifier, extractor) = Resolve(DocumentIntelligenceSettings);

        Assert.IsType<ContentClassifier>(classifier);
        Assert.IsType<DocumentIntelligenceExtractor>(extractor);
    }

    [Fact]
    public void DocumentIntelligenceProvider_WithoutKey_FailsWithClearMessage()
    {
        var ex = Assert.ThrowsAny<Exception>(() => Resolve(
            ("Extraction:Provider", "DocumentIntelligence"),
            ("Extraction:DocumentIntelligence:Endpoint", "https://fake-di.cognitiveservices.azure.com/")));

        Assert.Contains("Extraction:DocumentIntelligence:ApiKey", ex.ToString());
    }
}
