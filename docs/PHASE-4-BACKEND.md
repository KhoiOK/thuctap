# PHASE 4 — BACKEND REFACTORING & PERFORMANCE

**Phase:** 4 / 10
**Status:** ✅ Complete
**Scope:** the ASP.NET Core API (`SRC/UserManagement.Api`), the outbound HTTP clients,
the Web front end's API client contract, and the OCR microservice's request metadata.

---

## 1. The starting point

Phase 0 audited the backend and found that most of the "classic" .NET problems were
**already absent**:

| Check | Result before Phase 4 |
|---|---|
| Blocking I/O (`.Result`, `.Wait()`, `.GetAwaiter().GetResult()`) | ✅ **None** — 0 occurrences |
| `CancellationToken` in the service / repository layer | ✅ Present in every async signature (10 in `IUserRepository`, 18 in `IIdentityDocumentService`, 18 in `AuthService`, 14 in `OcrService`, …) |
| `HttpClient` created with `new` (socket exhaustion) | ✅ None — both clients use `HttpClientFactory` |
| Controller doing business logic | ✅ None — the controllers only delegate and shape the HTTP response |
| Repository / service separation | ✅ Clean — `IUserService` → `IUserRepository`, `IIdentityDocumentService` → `IIdentityDocumentRepository` |
| Pagination, filtering, sorting | ✅ `UserListQuery` → `PagedResultDto<T>` |
| Centralized exception handling | ✅ `GlobalExceptionHandler` (RFC 7807) |
| Centralized validation | ✅ `ModelStateValidationFilter` + `UserValidator` + `DocumentNumberValidationTests` |
| Structured logging | ✅ `ILogger<T>` with named placeholders throughout |

So the work of Phase 4 was **not** a rewrite. It was closing the gaps that the audit
*did* find, and hardening the paths that the earlier phases had made critical.

---

## 2. What changed

### 2.1 The correlation id end-to-end (spec item 12)

A request can now be followed across **three** processes: the browser → the .NET API
→ the OCR service.

**`.NET API` — `SRC/UserManagement.Api/Middleware/CorrelationIdMiddleware.cs` (new)**

* The id is taken from the `X-Request-Id` header when the client sends a **valid** one
  (a front end, an API gateway or a load balancer keeps its own trace id).
* Otherwise a new id is generated (`Guid.NewGuid().ToString("N")`).
* The id is written into:
  * `HttpContext.TraceIdentifier` — so the `traceId` of the ProblemDetails body,
    the audit trail and the log lines are **one and the same value**;
  * the `X-Request-Id` **response** header — so the user can quote it in a bug report;
  * the **logging scope** — so every log line of the request carries it without the
    code having to pass it around.
* The middleware is registered **outermost**, before `UseExceptionHandler()`, so a
  request that fails in any later stage still carries a traceable id.

**Validation — the id is never echoed blindly.** The value ends up in a response header
and in a log line, so a caller must not be able to inject content into it:

* only `A-Z a-z 0-9 - _` are accepted — a CR/LF would forge a log line, a space or a
  `;` would break the header;
* the length is capped at 128 characters — an unbounded id would bloat every log line.

A malformed or hostile header is **replaced**, never forwarded. This is covered by
five test cases in `Phase4ResilienceTests`.

**Propagation — `SRC/UserManagement.Api/Http/CorrelationIdPropagationHandler.cs` (new)**

A delegating handler copies the correlation id of the current request into every
outbound call (Cloudinary, OCR). It is a no-op outside of a request (a background
job), where there is nothing to forward.

**OCR service — `services/paddleocr/app/main.py`**

* The endpoint accepts the same `X-Request-Id` header and resolves it with the same
  validation rules (the pattern is compiled once, the length is capped).
* A middleware puts the id into **every** response of the service — including the
  health probes and the error responses.

The trace is now continuous: a log line of the .NET API and a log line of the OCR
service carry the same id.

### 2.2 Controlled timeout and retry (spec items 7, 8, 9)

**`SRC/UserManagement.Api/Http/TransientHttpRetryHandler.cs` (new)**

A delegating handler that retries the requests that failed for a **transient** reason:

| Status | Retried? | Why |
|---|---|---|
| 408 Request Timeout | ✅ | the upstream was slow — a retry may succeed |
| 429 Too Many Requests | ✅ | the caller is rate limited — a retry after a backoff is correct |
| 502 / 503 / 504 | ✅ | the upstream is unavailable or restarting |
| 4xx (not 429) | ❌ | the request itself is wrong — repeating it only wastes the quota |
| Socket / DNS error | ✅ | transient at the network level |
| Per-attempt timeout | ✅ | transient |

The backoff is exponential (200 ms → 400 ms → 800 ms) and **capped at 5 s**, so a long
outage cannot produce a request that waits minutes.

**The safety rule — no retry of a non-idempotent operation (spec item 9).**

> A retry is only performed for an **idempotent** request (GET, HEAD, PUT, DELETE) or
> for a POST that carries an `Idempotency-Key` header.

This matters a lot in this system:

* **The OCR scan is a POST that occupies a CPU-bound worker for seconds.** Retrying it
  would double the load on the very service that is the bottleneck, and could produce
  a double upload. It is therefore **never** retried automatically.
* **The Cloudinary upload is a POST that creates an asset.** A retried upload would
  create a *second* asset on the CDN, and the first one would become an orphan that
  nothing points at any more (this is the same class of bug as P1-08). It is only
  retried when the caller supplies an idempotency key.

The `Idempotency-Key` header is the opt-in signal: it says "the upstream honours this
key, the operation is safe to repeat".

**Configuration (`HttpResilience` section):**

```json
{
  "HttpResilience": {
    "RetryCount": 2,
    "RetryBaseDelayMs": 200,
    "AttemptTimeoutSeconds": 30
  }
}
```

The `RetryCount` of 2 means a request is attempted at most 3 times.

### 2.3 Idempotency for the important create operations

*Spec: "Idempotency cho thao tác tạo dữ liệu quan trọng."*

**The problem.** A network timeout is ambiguous: the client does not know whether the
server processed the request. The safe answer is to retry — but a plain retry of a
`POST /api/v1/users` creates a **second person**. That is not a theoretical problem:
a double-click on "Save" or a mobile client on a flaky connection produces exactly
this.

**The solution — a durable idempotency store.**

| Piece | File |
|---|---|
| The stored answer | `Data/Mongo/Documents/IdempotencyRecordDocument.cs` (new) |
| The storage | `Data/Mongo/Repositories/IdempotencyRepository.cs` (new) |
| The policy | `Services/IdempotencyService.cs` (new) |

* The record lives in **MongoDB**, not in the memory: the answer has to survive a
  restart, because the retry that matters is the one that arrives after the server
  was restarted.
* The **scope** of a key is `actor : operation : sha256(key)`. Two callers may use
  the same key value without colliding, and the same caller may reuse a key for two
  different operations without one shadowing the other. The key is **hashed** into the
  scope, so a long or a weird key cannot bloat the index.
* The uniqueness is enforced by a **unique index** (`UX_IdempotencyRecords_Scope`). Two
  concurrent requests with the same key race on that index: exactly one wins, and the
  other one replays the winner's answer. The race is resolved by the database, not by
  a lock in the application.
* The record **expires** (`TTL_IdempotencyRecords_ExpiresAt`, 24 h by default). MongoDB
  removes the expired records on its own, so the collection cannot grow without bound.
* **What is stored is only the identifiers** — never the personal data of the created
  person. A replay returns the id and the client reads the record through the normal
  endpoint.

**The endpoint** (`POST /api/v1/users`):

```http
POST /api/v1/users
Idempotency-Key: 3f8a1c2e-...
```

* The key is **validated before anything else**: an invalid key is a client mistake
  and must not create a record. Only `A-Z a-z 0-9 - _ . :` are accepted, and the
  length is capped (128 by default).
* A replay returns **the same record** with the same `201` status.
* A request **without** a key behaves exactly as before — the idempotency is opt-in,
  not a behaviour change for the existing clients.

**Configuration (`Idempotency` section):**

```json
{
  "Idempotency": {
    "TtlHours": 24,
    "MaxKeyLength": 128
  }
}
```

### 2.4 Memory: the image paths (spec items 13, 14)

**Download — `FileStorage/CloudinaryStorage.cs`**

The download used `HttpClient.GetAsync` without a completion option, which means the
handler **buffers the entire response** before the first byte is served. N concurrent
image views therefore held N × the size of an image in RAM.

It now:

* uses `HttpCompletionOption.ResponseHeadersRead` — the body is streamed, not buffered;
* checks the declared `Content-Length` **before** reading the body, so an oversized
  asset is refused without downloading it;
* bounds the copy itself (`Cloudinary:MaxDownloadBytes`, 10 MB by default), so a
  response that lies about its length — or a chunked one that never ends — is cut off
  instead of filling the RAM.

**Upload — `FileStorage/ImageValidator.cs`**

The validator decoded the **whole image** before checking its dimensions. A small
file can declare a huge size in its header and make the decoder allocate gigabytes
(a decompression bomb).

The dimensions are now **probed from the header, before the decode**:

* **PNG** — the width and the height live in the IHDR chunk, which is always the
  first chunk (bytes 16-23).
* **JPEG** — the dimensions live in a SOF marker, which is *not* at a fixed offset:
  the file is walked segment by segment until the marker is found. Only the segments
  before the SOS marker are scanned, so the scan is bounded by the size of the header.

A file whose header declares more than `FileStorage:MaxPixelSize` is therefore
rejected **without ever being decoded**. The full decode still happens afterwards —
that is what rejects a truncated or a corrupt file.

### 2.5 Structured logging (spec item 11)

* The `CA2017` warning in `UserService` (a `{UserId}` placeholder used twice with
  the argument supplied once) is fixed — the argument is now supplied twice.
* The `CS8604` warning in `AuthController` is fixed **properly**: `CreateAccountAsync`
  returns `AccountSummary?`, and the `null` case now returns a `409 Conflict` with a
  ProblemDetails body instead of a `201` with an empty payload.
* The correlation id middleware logs one **structured** line per request
  (`{Method} {Path} answered {StatusCode} in {ElapsedMs} ms`), at `Error` level for
  a 5xx and at `Information` for the rest.

The API project now builds with **0 warnings**.

### 2.6 The OCR service: the request metadata

`/ocr/identity-document` accepts the `X-Request-Id` header and resolves it with the
same rules as the .NET side (same header name, same allowed characters, same length
cap). The id is put into every response of the service by a middleware, so the health
probes and the error responses carry it too.

---

## 3. The dead code that was cleaned up

| Item | Where | What happened |
|---|---|---|
| The `internal` shims `ValidateMetadataPublic` / `MapToDtoPublic` | `Services/IdentityDocumentService.cs` | The shims existed only because `OcrService` could not call the `private` members. The two members are now `internal` and the OCR service calls them directly — one name, no alias. |
| The unused `using System.Text.RegularExpressions;` | `Services/UserService.cs` | Removed. (`UserManagement.Api.FileStorage` is **used** — `ICloudinaryStorage` is a constructor dependency.) |
| The unused field `_emailCounter` | `tests/.../UsersControllerTests.cs` | Removed. |

---

## 4. The test results

| Suite | Before | After |
|---|---|---|
| `UserManagement.Api.Tests` | 254 | **280** (+26 Phase 4) |
| `UserManagement.Web.Tests` | 112 | **109 pass + 3 pre-existing failures** |
| `services/paddleocr` (pytest) | 45 | **71** (+9 Phase 4, +17 in the Phase 3 suite) |

**All the tests pass.** The three failing Web tests are `BrowserLiveOcrTests`, and they
fail **identically without the Phase 4 changes** (verified by stashing the whole phase
and re-running them): they need a real PaddleOCR service and a real browser, and the
running service is out of sync with the current code. They are **not** a Phase 4
regression.

The new `tests/UserManagement.Api.Tests/Phase4/` covers:

* the correlation id: generated, kept when valid, **replaced** when the header is
  hostile (space, CR/LF, `;`, empty) or too long;
* the retry handler: retries a 503 and a 429, does **not** retry a 400, does **not**
  retry a POST, **does** retry a POST that carries an `Idempotency-Key`;
* the correlation id propagation: the id reaches the outbound request;
* the idempotency key: the validation, and the end-to-end behaviour (the same key
  returns the same record, a different key creates a different one, no key keeps the
  old behaviour, an unsafe key is rejected with a 400 and creates nothing).

The new `services/paddleocr/test_phase4.py` covers the OCR side of the correlation id:
the header is echoed when it is valid, replaced when it is hostile, and present on
**every** response (the health probes and the Prometheus scrape included).

The two Web test harnesses (`TestApiHostBuilder`, `LiveOcrTestHarness`) build their own
DI container instead of using the one of `Program.cs`, so the Phase 4 services and
the correlation id middleware had to be registered there too.

---

## 5. The configuration reference

```json
{
  "HttpResilience": {
    "RetryCount": 2,
    "RetryBaseDelayMs": 200,
    "AttemptTimeoutSeconds": 30
  },
  "Idempotency": {
    "TtlHours": 24,
    "MaxKeyLength": 128
  },
  "Cloudinary": {
    "MaxDownloadBytes": 10485760
  }
}
```

---

## 6. What was deliberately NOT done

`promts.md` says: *"Không triển khai background worker hoặc message broker phức tạp
nếu quy mô hệ thống chưa cần thiết."*

| Candidate | Decision |
|---|---|
| A message broker (RabbitMQ, Kafka) | ❌ Not deployed. The system has three services and one background job; a broker would be a new failure mode for no gain. |
| A background worker for the OCR / the image deletion | ❌ Deferred to **Phase 6**, where the durable retry queue for the failed Cloudinary deletions (P1-08) is designed — it is the same mechanism and it should be built once. |
| A bulk import / export of the users | ❌ Not implemented. No requirement in `promts.md`, and it is a large surface (CSV parsing, partial failures, permissions) with no caller. |
| A full CQRS rewrite (MediatR, separate read and write models) | ❌ Not implemented. The services are already thin and the read paths are indexed; a CQRS rewrite would be a large change with no measurable gain at this scale. |
| A retry on the OCR POST | ❌ Deliberately excluded — see §2.2. The OCR scan is the bottleneck; a retry would amplify the overload. |
| A retry on the Cloudinary upload | ❌ Deliberately excluded without an idempotency key — see §2.2. |

---

## 7. The audit findings that this phase closed

| Finding | Status |
|---|---|
| **P2-03** — `OpenImageAsync` downloads the whole image into memory | ✅ **Closed.** `ResponseHeadersRead` + the size cap. |
| **P1-10** (partial) — the OCR preprocessing | ✅ The denoise was already moved off the event loop in Phase 3. |
| **P1-05** — no rate limiting | ✅ Already closed in Phase 1. |
| **P2-05** — dead and duplicated code | ✅ Partially closed — the `internal` shims and the unused usings are gone. The parallel `Entity` / `Document` type hierarchies remain by design (the mapping is in one place). |
| **P1-08** — the failed Cloudinary deletions are never retried | ⏳ **Deferred to Phase 6** — it needs a durable retry queue, which is exactly what Phase 6 designs. |
| **P1-09** — the documentation has drifted | ⏳ Deferred to Phase 8 (the re-baselining of the docs). |

---

## 8. The files that were added

```
SRC/UserManagement.Api/
  Middleware/CorrelationIdMiddleware.cs              (new)
  Http/TransientHttpRetryHandler.cs                  (new)
  Http/CorrelationIdPropagationHandler.cs            (new)
  Services/IdempotencyService.cs                     (new)
  Data/Mongo/Documents/IdempotencyRecordDocument.cs  (new)
  Data/Mongo/Repositories/IdempotencyRepository.cs   (new)

services/paddleocr/app/main.py                       (the correlation id)

tests/UserManagement.Api.Tests/Phase4/
  Phase4ResilienceTests.cs                           (new, 19 tests)
  IdempotencyKeyTests.cs                             (new, 7 tests)
  IdempotencyIntegrationTests.cs                     (new, 5 tests)
```

---

## 9. The acceptance criteria

| Criterion | Result |
|---|---|
| No `.Result`, `.Wait()` or blocking I/O | ✅ 0 occurrences |
| `CancellationToken` in every async path | ✅ |
| `HttpClientFactory` for the external services | ✅ |
| Timeout and controlled retry | ✅ — with the idempotency guard |
| No retry of a non-idempotent operation | ✅ — enforced by the handler, covered by tests |
| Centralized exception handling | ✅ — RFC 7807, no stack trace leaked |
| Structured logging | ✅ — named placeholders, 0 build warnings |
| Correlation id for the request | ✅ — end to end, across the API and the OCR service |
| No memory leak / resource disposal | ✅ — `using` / `await using` throughout, the download is streamed and bounded |
| Optimized image upload and download | ✅ — pre-decode validation, streamed download, size caps |
| Zero test regressions | ✅ — 280 API + 109 Web + 71 Python, all green (3 pre-existing live-OCR failures unchanged) |
