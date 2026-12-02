# Investigation diagnostics

Investigation diagnostics distinguish execution failure from a valid incomplete assessment. Logging does not change advice readiness, draft readiness, validation rules, retries or model budgets.

## Run and request records

An authorized run can include `runRecord`. A null record indicates that a historical run has no stored record. Each lease attempt retains its evidence cutoff `asOf`, limits, tool trace, prompt and evidence policy versions, and a link to `previousAttempt` when that record is available.

`runRecord.requests` lists prepared model frames. Each records the effective provider, model, prompt, schema and evidence metadata, plus SHA-256 digests of the prompt, schema, offered tools, evidence ledger and serialized request. The active v3 request entries also include `toolBudget`.

| `toolBudget` field | Meaning |
| --- | --- |
| `decision` | `Offered` means the full advice frame offered read tools. `CompactReadDecision` offers the tools with a smaller decision schema. `AfterReadDecision` sends full advice without tools. `FinalRound`, `LowInputBudget`, `FinalAnswerReserve` and `ToolFrameTooLarge` record why the engine withheld them. |
| `offeredToolCount` | Number of tools listed in the final request frame. For the selected calls, check `toolTrace`. |
| `offeredToolNames` | Exact tool names in that prepared frame, including an empty array when withheld. Historical entries without this field retain unknown names; a count or digest alone does not identify a tool. |
| `remainingInputTokens` | Remaining input allowance when the frame was prepared. |
| `inputReservation` | Conservative estimate for the serialized request plus framing. |
| `finalAnswerReservation` | Size reserved for the current full answer when the compact decision is selected. Additional evidence is priced again in the final round. |
| `toolRequestReservation` | Estimate of the rejected frame with tools, when available. |

A completed document lookup from the built-in search service records a `document-search` diagnostic. Its `rankingVersion` (`asset-weighted-synonym-v2` for current built-in runs) identifies same-asset priority, title/section weighting, controlled Chinese/English synonym expansion, within-document chunk deduplication, and multi-document diversity before backfill across chunk text, section and title. Its `eligibleParserVersion` identifies the parser versions eligible for the search (for example `text-v1,pdf-v1`), including searches with no matches. The existing read-tool trace holds the outcome, arguments and evidence IDs. A cached read reuses an earlier lookup. Older runs and search implementations that supply no policy have no such entry.

For background PDF indexing (`DocumentIndexingService` / `PdfPigDocumentParser`):

- Transient `IOException` storage read failures keep the version in `Processing` with `IndexErrorCode = StorageUnavailable` and exponential backoff (`IndexLeaseUntil`) up to `Knowledge:Pdf:MaximumAttempts`; persistent storage failures finalize as terminal `Unavailable` (`StorageUnavailable`) rather than `LeaseExpired`.
- Known boundary: `PdfDocument.Open` and synchronous single-page `ContentOrderTextExtractor.GetText` do not accept a `CancellationToken`, so `MaximumParseDurationSeconds` timeout cancellation takes effect between pages.
- Historical PDF versions uploaded before P7.1 (`MediaType = 'application/pdf'`, `IndexStatus = 'NeedsText'`, `ParserVersion IS NULL`) are not automatically re-queued; trigger reindexing per version via `POST /api/v1/documents/{id}/reindex` (or run a deliberate one-time backfill against that predicate when upgrading an existing store).

A prepared frame or `reservedAttempts` records a local step. Use dispatch and response diagnostics when checking which attempts reached the transport. A digest verifies a matching capture when available. It cannot reproduce request contents.

New active-engine `tool-decision` events record `Selected` with allowlisted tool names, or `NoToolCalls`, after a parsed completion and before authorization, argument validation and execution. Unknown names become `unrecognized`; arguments, call IDs and answer text are excluded. Selection does not prove a successful read. `NoToolCalls` does not establish a valid final answer. These additive diagnostics do not change the v3.17 prompt or model request.

`usage.scope` is `lease-attempt`. Provider-reported counts and unknown reservations are tracked separately. `actualInputTokens` and `actualOutputTokens` are null until every reserved attempt in that lease has reported use. Consult `previousAttempt` and `previousAttemptUnknown` before aggregating an entire run. Simulated usage has its own source. A reported token count does not establish billing.

## Diagnostics and private responses

- Console logs correlate investigations by `RunId`, `LeaseId` and lease attempt. Worker console scopes are enabled. Lifecycle and validation messages also include the run ID explicitly.
- `AiRuns.RunRecordJson.diagnostics` retains a bounded timeline: execution start/end, evidence trust and coverage metadata, read-tool outcomes and cache hits, HTTP dispatch/status, retry decisions, budget rejection, response receipt, stream phase/counters, validation acceptance/rejection, cancellation and unexpected exception type. At most 128 events are retained per lease; `omittedDiagnosticCount` records overflow. Existing requests, tool traces, evidence hashes and reported/unknown usage remain available.
- Failed validation records `validationRule` and `validationDetails`: branch, JSON path/index and applicable evidence IDs/kinds/availability. Hypothesis IDs and unauthorized references are represented by SHA-256 hashes rather than rejected model text. `advice-hypothesis-basis` distinguishes `overlapping-support-opposition` from `no-observational-support`.
- Successfully parsed model completions are saved **before business validation and usage reconciliation** in a separate private response store. This includes answers that later fail contract validation or exceed reported usage limits, and model-selected tool calls. Custom gateways are captured by the engine fallback; duplicate captures from the HTTP gateway and engine are suppressed.
- Each private file contains its format version, run/lease IDs, round, cumulative attempt number, request hash, receive time and exact parsed completion (content, tool calls, model and usage). Match the request hash to the run's existing request snapshots and use the matching frozen evidence for offline validation. A capture is diagnostic evidence, not an accepted investigation result.

Raw content is **not** included in the public run record, exception messages or ordinary logs. There is no response-download API and no link through the document store. Request bodies, authorization headers, connection strings and upstream error bodies are not captured. Protocol failures before a parsed completion exists retain stage/counter/failure metadata, not a raw HTTP/SSE recording. Full SSE bytes and sensitive provider headers are deliberately excluded.

`model-response` events expose only content size/hash, tool-call count, reported usage, capture status and an opaque filename. Capture statuses include `Stored`, `Disabled`, `NotConfigured`, `SizeLimit` and `WriteFailed`. Fake-provider service runs do not write response files. Capture failure does not change the investigation's business outcome. A missing or expired capture cannot be reconstructed from hashes.

## Storage and retention

| Setting | Default | Bounds / behavior |
| --- | --- | --- |
| `AI:Diagnostics:CaptureResponses` | `true` | Set `false` to stop new private captures; old files are still pruned. |
| `AI:Diagnostics:StorageRoot` | User-local `PlantOps/investigation-diagnostics` | Absolute, dedicated, operator-only directory. Never use a public/static/document directory. |
| `AI:Diagnostics:RetentionDays` | `7` | Clamped to 1–30 days, using file last-write time. |
| `AI:Diagnostics:MaxCaptureBytes` | `262144` | Serialized file limit, clamped to 1 KiB–1 MiB; oversized captures are omitted explicitly. |
| `AI:Diagnostics:MaxTotalBytes` | `104857600` | Clamped to 1 MiB–1 GiB; oldest captures are evicted first. |
| `AI:Diagnostics:MaxFiles` | `1000` | Clamped to 10–10000; oldest captures are evicted first. |

The worker prunes on startup and hourly, and the store prunes after each successful write. Only direct `response-*.json` files in its dedicated root are managed; unrelated files and symbolic links are skipped. Age limits are enforced when the worker is running; stopped workers cannot run cleanup. Retention applies to private payloads, not existing business run records or the external Docker log driver's retention policy.

Root Docker Compose uses a dedicated `investigation-diagnostics` volume mounted **only into the worker** at `/var/lib/plantops/investigation-diagnostics`. The backend image provisions an application-owned private directory; Unix directories/files use owner-only permissions. Windows uses the service account's local profile permissions; operators must restrict ACLs on any custom root. Response files contain potentially sensitive business/model content and require the same access discipline as the frozen evidence. Do not commit or copy them into public artifacts.

Compose overrides: `AI_DIAGNOSTICS_CAPTURE_RESPONSES`, `AI_DIAGNOSTICS_RETENTION_DAYS`, `AI_DIAGNOSTICS_MAX_TOTAL_BYTES`. Other settings can be supplied through normal .NET configuration, using double underscores for environment variables. Alternative deployments must mount their own private persistent directory and set `AI__Diagnostics__StorageRoot`; otherwise the local filesystem may be ephemeral.

## Investigation workflow

1. Locate the failed run and lease by ID/time. Read `failureCode` and the diagnostic timeline, not the UI's generic message alone.
2. For transport, protocol or budget errors, examine the stage, HTTP status, retry decisions, stream phase and reported versus unknown usage. When an expected tool was never called, first check whether `toolBudget` shows it was offered, then inspect the tool trace.
3. For validation failures, read the specific rule, branch and item path. Find the private response capture using run/lease IDs and verify its request hash against the request snapshot. The content hash in the timeline verifies the exact answer text.
4. Replay the captured completion against the matching frozen evidence with the contract validator, without dispatching another model request. Keep accepted/rejected replay results separate from the original run.

Use a captured completion only where the matching run data is available. A container emits the diagnostics supported by its deployed version.

## Offline diagnostic summary

Use [Get-InvestigationDiagnostics.ps1](../deploy/Get-InvestigationDiagnostics.ps1) with one saved API run JSON or agent acceptance report:

```powershell
./deploy/Get-InvestigationDiagnostics.ps1 -Path ./saved-run.json -Tool search_documents | ConvertTo-Json -Depth 8
```

The reader uses local metadata only, makes no model/database requests and does not read private captures or write evidence. It lists each prepared round's tool availability and selection independently from dispatched HTTP attempts, status, time to headers and parsed completion. It reports whether the run has an answer available for review; semantic assessment always remains `NotPerformed`. An HTTP 200 or accepted structure does not prove advice quality.

For historical records, a matching read-start establishes selection. Absence is established only when an untruncated timeline accounts for every selected tool in a single parsed completion, including zero calls. Missing or malformed name lists, inconsistent name counts, partial batches and truncated timelines remain unknown. A prepared round with no recorded dispatch does not establish an external send. A 502 with no completion cannot establish the model's choice for that attempt. Earlier rounds can independently show that the model selected other reads. The summary covers the current lease only and flags the presence of a previous lease; it does not aggregate retries across leases or estimate false acceptance/rejection.

Run [Test-InvestigationDiagnostics.ps1](../tests/scripts/Test-InvestigationDiagnostics.ps1) for model-independent counterexamples covering failed transport, retries, selected but unavailable reads, rejected arguments, partial batches, missing historical metadata and previous-lease isolation. Existing exact request/completion captures remain necessary to investigate details omitted from older run records.
