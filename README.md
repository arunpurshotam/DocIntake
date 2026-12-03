# DocIntake

DocIntake is an ASP.NET Core API for document intake. You upload a document, a background worker extracts its fields and validates them, and the document is either auto-approved or sent to a review queue. If extraction keeps failing after retries, the document is marked failed and recorded as a dead letter.

## Architecture

```mermaid
flowchart LR
    Client -->|POST /documents| API[DocIntake.Api]
    API --> Store[(Document + content store)]
    API --> Queue[[Job queue]]
    Queue --> Worker[ProcessingWorker]
    Worker --> Processor[DocumentProcessor]
    Processor -->|retries via Polly| Extractor
    Processor --> Validator
    Processor --> Store
    Processor -->|retries exhausted| DLQ[(Dead letters)]
    Client -->|GET /review-queue, /dead-letters| API
```

| Project | Contents |
| --- | --- |
| `src/DocIntake.Core` | Domain model, abstractions, `DocumentProcessor`, validation rules |
| `src/DocIntake.Infrastructure` | In-memory stores, channel-based queue, Polly retry policy, fake extractor |
| `src/DocIntake.Api` | Controllers, background worker, DI setup |
| `tests/DocIntake.Tests` | Unit and API tests |

Storage is in-memory, so all data is lost when the app restarts.

## Run

Requires the .NET 11 SDK.

```sh
dotnet run --project src/DocIntake.Api
```

The API listens on `http://localhost:5161`. In Development, interactive API docs are at `/docs` and the OpenAPI spec is at `/openapi/v1.json`. `GET /health` is the health check.

| Endpoint | Purpose |
| --- | --- |
| `POST /documents` | Upload a document (idempotent) |
| `GET /documents/{id}` | Get a document's status |
| `GET /review-queue` | List documents that need review |
| `GET /dead-letters` | List documents that failed processing |

Retry settings are under `Processing:Retry` in `appsettings.json`.

## Test

```sh
dotnet test
```

## Pipeline statuses

| Status | Meaning |
| --- | --- |
| `Received` | Uploaded and queued |
| `Processing` | The worker is extracting it |
| `Approved` | Confidence is at least 0.90 and validation found no issues |
| `NeedsReview` | Document type unknown, confidence is below 0.90, or validation found issues; the reasons are attached |
| `Failed` | Classification or extraction failed after all retries; a dead letter was recorded |
| `Extracted` | Defined in the enum but not currently set by the pipeline |

```mermaid
stateDiagram-v2
    [*] --> Received
    Received --> Processing
    Processing --> Approved
    Processing --> NeedsReview
    Processing --> Failed
```
