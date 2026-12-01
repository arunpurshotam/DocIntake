using System.Net;
using System.Text;
using System.Text.Json.Nodes;

namespace DocIntake.Tests.TestDoubles;

/// <summary>
/// Plays back scripted HTTP responses in order, imitating the Document Intelligence REST API:
/// analyze = POST (202 + Operation-Location), then GET on that URL (200 with the result).
/// Records every request so tests can check what the SDK sent.
/// </summary>
public sealed class FakeDocumentIntelligenceHandler : HttpMessageHandler
{
    public const string Endpoint = "https://fake-di.cognitiveservices.azure.com/";
    private const string OperationUrl =
        Endpoint + "documentintelligence/documentModels/prebuilt-tax.us.w2/analyzeResults/op-1?api-version=2024-11-30";

    private readonly Queue<Func<HttpResponseMessage>> _responses = new();
    public List<(HttpMethod Method, Uri Uri, string? ApiKey)> Requests { get; } = [];

    /// <summary>Queues a successful analyze: the 202 submit, then the 200 poll result.</summary>
    public FakeDocumentIntelligenceHandler Succeeds(JsonArray documents)
    {
        _responses.Enqueue(() =>
        {
            // Like the real service: 202 with an empty body and the polling URL in Operation-Location.
            var accepted = new HttpResponseMessage(HttpStatusCode.Accepted) { Content = new ByteArrayContent([]) };
            accepted.Headers.Add("Operation-Location", OperationUrl);
            accepted.Headers.Add("Retry-After", "0");
            return accepted;
        });
        _responses.Enqueue(() => Json(HttpStatusCode.OK, new JsonObject
        {
            ["status"] = "succeeded",
            ["createdDateTime"] = "2026-01-01T00:00:00Z",
            ["lastUpdatedDateTime"] = "2026-01-01T00:00:01Z",
            ["analyzeResult"] = new JsonObject
            {
                ["apiVersion"] = "2024-11-30",
                ["modelId"] = "prebuilt-tax.us.w2",
                ["content"] = "",
                ["pages"] = new JsonArray(),
                ["documents"] = documents,
            },
        }));
        return this;
    }

    /// <summary>Queues an error response to the analyze request.</summary>
    public FakeDocumentIntelligenceHandler FailsWith(HttpStatusCode status, string code = "Error") =>
        Enqueue(() => Json(status, new JsonObject
        {
            ["error"] = new JsonObject { ["code"] = code, ["message"] = $"Simulated {(int)status}." },
        }));

    /// <summary>Queues a connection failure (no HTTP response at all).</summary>
    public FakeDocumentIntelligenceHandler FailsToConnect() =>
        Enqueue(() => throw new HttpRequestException("Simulated connection failure."));

    private FakeDocumentIntelligenceHandler Enqueue(Func<HttpResponseMessage> response)
    {
        _responses.Enqueue(response);
        return this;
    }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var key = request.Headers.TryGetValues("Ocp-Apim-Subscription-Key", out var values) ? values.Single() : null;
        Requests.Add((request.Method, request.RequestUri!, key));

        if (_responses.Count == 0)
        {
            throw new InvalidOperationException($"Unexpected request: {request.Method} {request.RequestUri}");
        }
        return Task.FromResult(_responses.Dequeue()());
    }

    private static HttpResponseMessage Json(HttpStatusCode status, JsonObject body)
    {
        // A non-seekable body, like a real network stream. With a seekable in-memory body
        // (e.g. StringContent) the SDK treats it as already buffered, keeps a reference to it,
        // and it is closed once the SDK disposes the HTTP message: a fake-only failure.
        var content = new StreamContent(new NetworkLikeStream(Encoding.UTF8.GetBytes(body.ToJsonString())));
        content.Headers.ContentType = new("application/json") { CharSet = "utf-8" };
        return new HttpResponseMessage(status) { Content = content };
    }

    /// <summary>A read-only, forward-only stream over a byte array.</summary>
    private sealed class NetworkLikeStream(byte[] bytes) : Stream
    {
        private readonly MemoryStream _inner = new(bytes, writable: false);
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count) => _inner.Read(buffer, offset, count);
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    // --- Builders for the W-2 result JSON (REST names: valueObject -> SDK ValueDictionary, valueNumber -> ValueDouble) ---

    public static JsonObject W2Document(double confidence, JsonObject fields) => new()
    {
        ["docType"] = "tax.us.w2",
        ["confidence"] = confidence,
        ["spans"] = new JsonArray(),
        ["fields"] = fields,
    };

    public static JsonObject Text(string value, double confidence) => new()
    {
        ["type"] = "string", ["valueString"] = value, ["content"] = value, ["confidence"] = confidence,
    };

    public static JsonObject Number(double value, string content, double confidence) => new()
    {
        ["type"] = "number", ["valueNumber"] = value, ["content"] = content, ["confidence"] = confidence,
    };

    public static JsonObject Object(JsonObject members) => new() { ["type"] = "object", ["valueObject"] = members };
}
