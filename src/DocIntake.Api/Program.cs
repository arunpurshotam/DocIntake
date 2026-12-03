using System.Text.Json.Serialization;
using DocIntake.Api.BackgroundServices;
using DocIntake.Api.Configuration;
using DocIntake.Core.Abstractions;
using DocIntake.Core.Services;
using DocIntake.Core.Validation;
using DocIntake.Infrastructure.Classification;
using DocIntake.Infrastructure.DocumentIntelligence;
using DocIntake.Infrastructure.Extraction;
using DocIntake.Infrastructure.Queue;
using DocIntake.Infrastructure.Resilience;
using DocIntake.Infrastructure.Storage;
using Scalar.AspNetCore;

var builder = WebApplication.CreateBuilder(args);

// Secrets (e.g. the Document Intelligence key) come from Azure Key Vault when that provider is used.
builder.Configuration.AddKeyVaultIfNeeded(builder.Environment);

// Add services to the container.

// Singletons so every request and the worker share the same in-memory data.
builder.Services.AddSingleton<IDocumentStore, InMemoryDocumentStore>();
builder.Services.AddSingleton<IDocumentContentStore, InMemoryDocumentContentStore>();
builder.Services.AddSingleton<IDeadLetterStore, InMemoryDeadLetterStore>();
builder.Services.AddSingleton<IJobQueue, ChannelJobQueue>();

// Pipeline services. All are thread-safe, so singletons are safe.
//
// "Extraction:Provider" picks the classifier and extractor together:
//   Fake (default; no Azure)  -> FileNameClassifier + FakeExtractor
//   DocumentIntelligence      -> ContentClassifier + DocumentIntelligenceExtractor (one shared analyzer/client)
// Read when first resolved (so test overrides apply). The worker resolves them at startup,
// so missing Azure settings stop the app with a clear message.
builder.Services.AddSingleton(sp => sp.GetRequiredService<IConfiguration>()
    .GetSection(ExtractionOptions.SectionName).Get<ExtractionOptions>() ?? new ExtractionOptions());
builder.Services.AddSingleton(sp => new DocumentIntelligenceAnalyzer(
    sp.GetRequiredService<ExtractionOptions>().DocumentIntelligence));
builder.Services.AddSingleton<IDocumentClassifier>(sp => sp.GetRequiredService<ExtractionOptions>().Provider switch
{
    ExtractorProvider.Fake => new FileNameClassifier(),
    ExtractorProvider.DocumentIntelligence => new ContentClassifier(sp.GetRequiredService<DocumentIntelligenceAnalyzer>()),
    var unknown => throw new InvalidOperationException($"Unknown Extraction:Provider '{unknown}'."),
});
builder.Services.AddSingleton<IExtractor>(sp => sp.GetRequiredService<ExtractionOptions>().Provider switch
{
    ExtractorProvider.Fake => new FakeExtractor(),
    ExtractorProvider.DocumentIntelligence => new DocumentIntelligenceExtractor(sp.GetRequiredService<DocumentIntelligenceAnalyzer>()),
    var unknown => throw new InvalidOperationException($"Unknown Extraction:Provider '{unknown}'."),
});
builder.Services.AddSingleton<IValidationRule, RequiredFieldsRule>();
builder.Services.AddSingleton<IValidationRule, WithholdingRule>();
builder.Services.AddSingleton<Validator>();
builder.Services.AddSingleton<DocumentProcessor>();

// Retry settings come from "Processing:Retry" (see appsettings.json). Read when first resolved,
// so configuration overrides (e.g. zero delays in tests) are already applied.
builder.Services.AddSingleton<IExtractionRetryPolicy>(sp => new PollyExtractionRetryPolicy(
    sp.GetRequiredService<IConfiguration>().GetSection(ExtractionRetryOptions.SectionName).Get<ExtractionRetryOptions>()
    ?? new ExtractionRetryOptions()));

// Background worker that drains the job queue.
builder.Services.AddHostedService<ProcessingWorker>();
builder.Services.AddControllers()
    .AddJsonOptions(o => o.JsonSerializerOptions.Converters.Add(new JsonStringEnumConverter()));
// Learn more about configuring OpenAPI at https://aka.ms/aspnet/openapi
builder.Services.AddOpenApi();

var app = builder.Build();

// Configure the HTTP request pipeline.
if (app.Environment.IsDevelopment())
{
    // OpenAPI JSON at /openapi/v1.json, and an interactive docs page (Scalar) at /docs.
    app.MapOpenApi();
    app.MapScalarApiReference("/docs", options => options.WithTitle("DocIntake API"));
}

app.UseHttpsRedirection();

app.UseAuthorization();

app.MapControllers();
app.MapGet("/health", () => Results.Ok(new { status = "Healthy" }));

app.Run();
