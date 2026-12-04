using DocIntake.Core.Abstractions;
using DocIntake.Core.Domain;
using DocIntake.Core.Services;
using DocIntake.Core.Validation;
using DocIntake.Infrastructure.Classification;
using DocIntake.Infrastructure.Extraction;
using DocIntake.Infrastructure.Resilience;
using DocIntake.Infrastructure.Storage;
using DocIntake.Tests.TestDoubles;

namespace DocIntake.Tests.Services;

public class DocumentProcessorTests
{
    // Production retry count (3), but no waiting between attempts.
    private static readonly ExtractionRetryOptions NoDelay = new() { MaxRetryAttempts = 3, BaseDelay = TimeSpan.Zero };

    private readonly InMemoryDocumentStore _store = new();
    private readonly InMemoryDocumentContentStore _content = new();
    private readonly InMemoryDeadLetterStore _deadLetters = new();

    private DocumentProcessor CreateProcessor(IExtractor extractor, IDocumentClassifier? classifier = null) => new(
        classifier ?? new FileNameClassifier(),
        extractor,
        new Validator([new RequiredFieldsRule(), new WithholdingRule()]),
        _store,
        _content,
        _deadLetters,
        new PollyExtractionRetryPolicy(NoDelay));

    // Stores the document and its content the way the upload endpoint does, then processes it.
    private async Task<Document> Process(
        string fileName, IExtractor? extractor = null, bool storeContent = true, IDocumentClassifier? classifier = null)
    {
        var document = new Document(fileName);
        if (storeContent)
        {
            await _content.SaveAsync(document.Id, [1, 2, 3]);
        }
        await _store.SaveAsync(document);

        await CreateProcessor(extractor ?? new FakeExtractor(), classifier).ProcessAsync(document);
        return document;
    }

    // --- Classification ---

    [Fact]
    public async Task W2_IsClassified_ThenExtracted()
    {
        var document = await Process("w2-good.pdf");

        Assert.Equal(DocumentType.W2, document.Type);
        Assert.Equal(DocumentStatus.Approved, document.Status);
    }

    [Fact]
    public async Task UnknownType_NeedsReview_WithReason_AndIsNotExtracted()
    {
        var extractor = new CountingExtractor(new FakeExtractor());

        var document = await Process("scan-001.pdf", extractor);

        Assert.Equal(DocumentType.Unknown, document.Type);
        Assert.Equal(DocumentStatus.NeedsReview, document.Status);
        Assert.Contains("type could not be determined", Assert.Single(document.ReviewReasons));
        Assert.Equal(0, extractor.Calls);
        Assert.Null(document.Confidence);
        Assert.Equal(DocumentStatus.NeedsReview, (await _store.GetAsync(document.Id))!.Status);
        Assert.Empty(await _deadLetters.ListAsync());
    }

    [Fact]
    public async Task Form1099_IsExtracted_AndValidatedWith1099Rules()
    {
        var document = await Process("1099-good.pdf");

        Assert.Equal(DocumentType.Form1099, document.Type);
        Assert.Equal(DocumentStatus.Approved, document.Status);
        Assert.Empty(document.ReviewReasons);
    }

    [Fact]
    public async Task Form1099_MissingPayerTin_NeedsReview()
    {
        var extractor = new StubExtractor(new ExtractionResult(
            new Dictionary<string, string>
            {
                ["PayerName"] = "Sample Payer LLC",
                ["RecipientName"] = "Jane Sample",
                ["Income"] = "12000.00",
            },
            confidence: 0.99));

        var document = await Process("1099-good.pdf", extractor);

        Assert.Equal(DocumentStatus.NeedsReview, document.Status);
        Assert.Contains("PayerTin", Assert.Single(document.ReviewReasons));
    }

    [Fact]
    public async Task PermanentClassifierError_IsNotRetried_AndIsDeadLettered_WithoutExtraction()
    {
        var extractor = new CountingExtractor(new FakeExtractor());
        var classifier = new ScriptedClassifier(new InvalidOperationException("Classifier unavailable."));

        var document = await Process("w2-good.pdf", extractor, classifier: classifier);

        Assert.Equal(DocumentStatus.Failed, document.Status);
        Assert.Equal(1, classifier.Calls);
        Assert.Equal(0, extractor.Calls);
        var deadLetter = Assert.Single(await _deadLetters.ListAsync());
        Assert.Equal(1, deadLetter.Attempts);
        Assert.Contains("Classifier unavailable", deadLetter.Error);
    }

    [Fact]
    public async Task TransientClassifierError_IsRetried_ThenSucceeds()
    {
        var classifier = new ScriptedClassifier(
            new TransientExtractionException("throttled"),
            new TransientExtractionException("throttled"),
            new ClassificationResult(DocumentType.W2, 0.97));

        var document = await Process("w2-good.pdf", classifier: classifier);

        Assert.Equal(3, classifier.Calls);
        Assert.Equal(DocumentStatus.Approved, document.Status);
        Assert.Equal(0.97, document.ClassificationConfidence);
    }

    [Fact]
    public async Task TransientClassifierErrorEveryTime_GoesToDeadLetter_WithClassificationAttempts()
    {
        var extractor = new CountingExtractor(new FakeExtractor());
        var classifier = new ScriptedClassifier(Enumerable.Repeat<object>(new TransientExtractionException("down"), 4).ToArray());

        var document = await Process("w2-good.pdf", extractor, classifier: classifier);

        Assert.Equal(DocumentStatus.Failed, document.Status);
        Assert.Equal(0, extractor.Calls);
        Assert.Equal(4, Assert.Single(await _deadLetters.ListAsync()).Attempts); // 1 + 3 retries
    }

    [Fact]
    public async Task LowConfidenceClassification_NeedsReview_WithReason_AndIsNotExtracted()
    {
        var extractor = new CountingExtractor(new FakeExtractor());
        var classifier = new ScriptedClassifier(new ClassificationResult(DocumentType.Form1099, 0.89));

        var document = await Process("1099-good.pdf", extractor, classifier: classifier);

        Assert.Equal(DocumentStatus.NeedsReview, document.Status);
        Assert.Equal(DocumentType.Form1099, document.Type);
        Assert.Equal(0.89, document.ClassificationConfidence);
        Assert.Contains("Classified as Form1099 with confidence 0.89", Assert.Single(document.ReviewReasons));
        Assert.Equal(0, extractor.Calls);
        Assert.Empty(await _deadLetters.ListAsync());
    }

    [Fact]
    public async Task ExtractionAttempts_AreCountedSeparatelyFromClassification()
    {
        var classifier = new ScriptedClassifier(
            new TransientExtractionException("throttled"),
            new ClassificationResult(DocumentType.W2, 0.99));
        var extractor = new CountingExtractor(new AlwaysTransientExtractor());

        await Process("w2-good.pdf", extractor, classifier: classifier);

        Assert.Equal(4, Assert.Single(await _deadLetters.ListAsync()).Attempts); // extraction only, not 2 + 4
    }

    // --- Decisions (unchanged from Milestone 2) ---

    [Fact]
    public async Task GoodFile_IsApproved_AndSaved()
    {
        var document = await Process("w2-good.pdf");

        Assert.Equal(DocumentStatus.Approved, document.Status);
        Assert.Equal(0.95, document.Confidence);
        Assert.Empty(document.ReviewReasons);
        Assert.Same(document, await _store.GetAsync(document.Id));
        Assert.Empty(await _deadLetters.ListAsync());
    }

    [Fact]
    public async Task BlurryFile_NeedsReview_WithConfidenceReason()
    {
        var document = await Process("w2-blurry.pdf");

        Assert.Equal(DocumentStatus.NeedsReview, document.Status);
        Assert.Equal(
            "Extraction confidence 0.60 is below the 0.90 threshold. " +
            "Low-confidence fields: EmployeeName 0.60, EmployerId 0.60, Wages 0.60, Withholding 0.60.",
            Assert.Single(document.ReviewReasons));
    }

    [Fact]
    public async Task ExtractedValues_AreStoredOnTheDocument_WithConfidence()
    {
        var document = await Process("w2-good.pdf");

        Assert.Equal(DocumentStatus.Approved, document.Status);
        Assert.Equal(new ExtractedField("52000.00", 0.95), document.ExtractedFields["Wages"]);
        Assert.Equal(["EmployeeName", "EmployerId", "Wages", "Withholding"], document.ExtractedFields.Keys.Order());
        Assert.Same(document, await _store.GetAsync(document.Id)); // saved with the values
    }

    [Fact]
    public async Task ValidationIssue_KeepsTheExtractedValues_ForTheReviewer()
    {
        var extractor = new StubExtractor(new ExtractionResult(
            new Dictionary<string, string> { ["EmployeeName"] = "Jane Sample", ["Wages"] = "1000.00" },
            0.99,
            new Dictionary<string, double> { ["EmployeeName"] = 0.99, ["Wages"] = 0.99 }));

        var document = await Process("w2-good.pdf", extractor);

        Assert.Equal(DocumentStatus.NeedsReview, document.Status);
        Assert.Contains("EmployerId", Assert.Single(document.ReviewReasons));
        Assert.Equal("1000.00", document.ExtractedFields["Wages"].Value);
    }

    [Fact]
    public async Task HighConfidence_WithValidationIssue_NeedsReview()
    {
        var extractor = new StubExtractor(new ExtractionResult(
            new Dictionary<string, string>
            {
                ["EmployeeName"] = "Jane Sample",
                ["EmployerId"] = "00-0000000",
                ["Wages"] = "1000.00",
                ["Withholding"] = "2000.00",
            },
            confidence: 0.99));

        var document = await Process("w2-good.pdf", extractor);

        Assert.Equal(DocumentStatus.NeedsReview, document.Status);
        Assert.Contains("greater than Wages", Assert.Single(document.ReviewReasons));
    }

    [Fact]
    public async Task LowConfidence_AndValidationIssue_ListsBothReasons()
    {
        var extractor = new StubExtractor(new ExtractionResult(
            new Dictionary<string, string> { ["EmployerId"] = "00-0000000", ["Wages"] = "1000.00" },
            confidence: 0.50));

        var document = await Process("w2.pdf", extractor);

        Assert.Equal(DocumentStatus.NeedsReview, document.Status);
        Assert.Equal(2, document.ReviewReasons.Count);
    }

    // --- Processing status ---

    [Fact]
    public async Task StatusIsProcessing_WhileExtracting()
    {
        DocumentStatus? statusSeenByExtractor = null;
        DocumentStatus? statusSavedInStore = null;
        var extractor = new CallbackExtractor(async doc =>
        {
            statusSeenByExtractor = doc.Status;
            statusSavedInStore = (await _store.GetAsync(doc.Id))?.Status;
        });

        var document = await Process("w2-good.pdf", extractor);

        Assert.Equal(DocumentStatus.Processing, statusSeenByExtractor);
        Assert.Equal(DocumentStatus.Processing, statusSavedInStore);
        Assert.Equal(DocumentStatus.Approved, document.Status);
    }

    // --- Retries and dead letters ---

    [Fact]
    public async Task Flaky_IsRetried_ThenSucceeds()
    {
        var extractor = new CountingExtractor(new FakeExtractor());

        var document = await Process("w2-flaky-good.pdf", extractor);

        Assert.Equal(DocumentStatus.Approved, document.Status);
        Assert.Equal(FakeExtractor.FlakyFailuresBeforeSuccess + 1, extractor.Calls); // 2 failures + 1 success
        Assert.Empty(await _deadLetters.ListAsync());
    }

    [Fact]
    public async Task TransientEveryTime_RetriesExhausted_GoesToDeadLetter()
    {
        var extractor = new CountingExtractor(new AlwaysTransientExtractor());

        var document = await Process("w2.pdf", extractor);

        Assert.Equal(DocumentStatus.Failed, document.Status);
        Assert.Equal(4, extractor.Calls); // 1 attempt + 3 retries
        var deadLetter = Assert.Single(await _deadLetters.ListAsync());
        Assert.Equal(document.Id, deadLetter.DocumentId);
        Assert.Equal(4, deadLetter.Attempts);
        Assert.StartsWith(nameof(TransientExtractionException), deadLetter.Error);
    }

    [Fact]
    public async Task PermanentError_IsNotRetried_AndGoesToDeadLetter()
    {
        var extractor = new CountingExtractor(new FakeExtractor());

        var document = await Process("w2-broken.pdf", extractor);

        Assert.Equal(DocumentStatus.Failed, document.Status);
        Assert.Null(document.Confidence);
        Assert.Equal(1, extractor.Calls);
        var deadLetter = Assert.Single(await _deadLetters.ListAsync());
        Assert.Equal(1, deadLetter.Attempts);
        Assert.StartsWith(nameof(InvalidOperationException), deadLetter.Error);
    }

    [Fact]
    public async Task MissingContent_IsAPermanentFailure()
    {
        var extractor = new CountingExtractor(new FakeExtractor());

        var document = await Process("w2-good.pdf", extractor, storeContent: false);

        Assert.Equal(DocumentStatus.Failed, document.Status);
        Assert.Equal(0, extractor.Calls);
        Assert.Contains("No stored content", Assert.Single(await _deadLetters.ListAsync()).Error);
    }

    [Fact]
    public async Task ShutdownDuringProcessing_IsNotDeadLettered()
    {
        using var cts = new CancellationTokenSource();
        var extractor = new CallbackExtractor(_ =>
        {
            cts.Cancel(); // simulate the host stopping mid-extraction
            cts.Token.ThrowIfCancellationRequested();
            return Task.CompletedTask;
        });
        var document = new Document("w2.pdf");
        await _content.SaveAsync(document.Id, [1]);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => CreateProcessor(extractor).ProcessAsync(document, cts.Token));

        Assert.Empty(await _deadLetters.ListAsync());
    }

    /// <summary>Plays back results in order: a ClassificationResult is returned, an Exception is thrown.</summary>
    private sealed class ScriptedClassifier(params object[] outcomes) : IDocumentClassifier
    {
        public int Calls { get; private set; }

        public Task<ClassificationResult> ClassifyAsync(Document doc, Stream content) =>
            outcomes[Calls++] switch
            {
                ClassificationResult result => Task.FromResult(result),
                Exception ex => throw ex,
                var other => throw new InvalidOperationException($"Bad script entry {other}"),
            };
    }

    /// <summary>Runs a callback, then returns a high-confidence valid result.</summary>
    private sealed class CallbackExtractor(Func<Document, Task> onExtract) : IExtractor
    {
        public async Task<ExtractionResult> ExtractAsync(Document doc, Stream content)
        {
            await onExtract(doc);
            return await new FakeExtractor().ExtractAsync(doc, content);
        }
    }
}
