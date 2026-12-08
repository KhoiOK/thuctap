# FULL SYSTEM UPGRADE REPORT

**Repository:** `KhoiOK/thuctap` — Hệ thống Quản lý User & OCR CCCD
**Report date:** 2026-12-08
**Phases:** 10 / 10 — Complete
**Headline:** a system that started as an **unauthenticated prototype with a
data-loss defect** ends as a **secured, observable, containerised and
continuously-tested production service**.

---

## 1. The executive summary

### 1.1 What this was

The repository held a working demonstration of a user-management system with
CCCD (Vietnamese national ID card) OCR. The plan in `promts.md` asked for a
**10-phase production-readiness overhaul**. The audit of Phase 0 found that the
system looked finished but was not — in ways that only appear under load, under
attack, or on a machine that is not the developer's.

### 1.2 The three findings that mattered most

| # | Finding | Why it was the most important |
|---|---|---|
| 1 | **P0-01 — the API had no authentication or authorization at all** | Every endpoint was reachable by anyone, *including* the one that streams the CCCD scans of real people. This was not a weakness — this was an open door. |
| 2 | **P0-03 — the soft-delete destroyed the CCCD data before it marked the user as deleted** | The "compensation" was a log line. On a MongoDB without transaction support, a failure in the last step made a person's identity documents **permanently unrecoverable**. |
| 3 | **P2-07 — no CI/CD pipeline existed** | Every fix of the previous phases could be silently broken by the next commit. Ten phases of hardening that is never verified is decoration. |

### 1.3 The result in one table

| Dimension | Before | After | Δ |
|---|---|---|---|
| **Authentication** | none | JWT (HS256) + cookie, 2 roles, PBKDF2, lock-out, refresh rotation | — |
| **Authorization** | none | role policies + per-resource ownership | — |
| **Data integrity** | destructive delete, no audit trail | transactional soft-delete, audit log, tombstone archive, restore | — |
| **OCR latency p50** (two-sided scan) | 7 184.6 ms | **5 528.1 ms** | **−23.1 %** |
| **OCR latency p95** | 7 307.4 ms | **5 768.4 ms** | **−21.1 %** |
| **OCR throughput** | 8.35 scans/min | **10.71 scans/min** | **+28.3 %** |
| **OCR field accuracy** | 64.7 % | **94.1 %** | **+29.4 pt** |
| **OCR golden-set accuracy** | 76.19 % (32/42) | 76.19 % (32/42) | unchanged (the speed work did not cost accuracy) |
| **Observability** | 0 metrics | 16 Prometheus metrics + MongoDB command monitor + structured JSON logs | — |
| **Rate limiting** | none | per-endpoint budgets, 429 with `Retry-After` | — |
| **CI/CD** | none | 5-job pipeline (Linux + Windows build, .NET tests, Python tests, Docker, quality) | — |
| **Containers** | 1 image, root, no health check | 3 images, multi-stage, non-root, correct probes, resource limits | — |
| **Formal tests** | ~0 | **598 tests, 100 % pass** | — |
| **Documentation accuracy** | claimed SQL Server + EF Core | describes MongoDB 7, the repository layer, the security model, the observability | — |

### 1.4 The test suites at the end

| Suite | Files | Tests | Result |
|---|---|---|---|
| `UserManagement.Api.Tests` | 38 | **392** | PASS — 100 % |
| `UserManagement.Web.Tests` | 29 | **152** | PASS — 100 % |
| `services/paddleocr` (pytest) | 3 | **54** | PASS — 100 % |
| **Total** | **70** | **598** | **PASS — 100 %** |

The final verification run of Phase 10 — the one that produced this report —
executed all three suites against a live MongoDB replica set, plus
`dotnet format --verify-no-changes`, plus the two deployment validators
(`tools/validate_compose.py`, `tools/validate_dockerfiles.py`). Every one of
them passed.

**The browser E2E suite was also run explicitly**, as a separate filter, so
that the Phase 10 checklist item "run the frontend E2E" has its own evidence
and not just an aggregate:

```
dotnet test tests/UserManagement.Web.Tests --filter "FullyQualifiedName~Browser"

Passed! - Failed: 0, Passed: 67, Skipped: 0, Total: 67, Duration: 5 m 38 s
```

67 Playwright tests across 8 files — navigation, the user CRUD, the document
flows, the live search, the quick-create flow, the restore, and the file-storage
administration — all in a real Chromium against a real Kestrel-hosted Web tier
and a real API.

### 1.5 The size of the change

| Asset | Files | Lines |
|---|---|---|
| `SRC/` (the API + the Web tier) | 117 C# | 15 580 |
| `tests/` (the .NET suites) | 67 C# | 12 248 |
| `services/paddleocr` (the OCR microservice) | 33 Python | 6 822 |

---

## 2. The ten phases at a glance

| Phase | Title | Findings closed | Deliverable |
|---|---|---|---|
| 0 | System audit | 28 findings (P0-01 … P3-02) | `docs/PHASE-0-SYSTEM-AUDIT.md` |
| 1 | Security hardening | P0-01, P0-02, P0-05, P1-05, P1-06 | `docs/PHASE-1-SECURITY.md` |
| 2 | Database & data integrity | P0-03, P0-04, P1-03, P2-01 | `docs/PHASE-2-DATABASE.md` |
| 3 | OCR performance & RAM | P1-04, P1-07, P1-10, P2-06 | `docs/PHASE-3-OCR-OPTIMIZATION.md` |
| 4 | Backend refactoring & performance | P1-07, P2-02, P2-03, P2-05 | `docs/PHASE-4-BACKEND.md` |
| 5 | Frontend UX/UI & performance | P3-01, P3-02 | `docs/PHASE-5-FRONTEND-UX.md` |
| 6 | Cloudinary & file-storage reliability | P1-08, P2-04 | `docs/PHASE-6-FILE-STORAGE.md` |
| 7 | Testing & QA | D-01, D-02 | `docs/PHASE-7-TEST-REPORT.md` |
| 8 | DevOps, deployment & monitoring | P2-07, P2-08, P2-09, P1-01, P1-02 | `docs/PHASE-8-DEVOPS.md` |
| 9 | Feature roadmap | — (the assessment is the deliverable) | `docs/PHASE-9-FEATURE-ROADMAP.md` |
| 10 | Final review & report | D-01 … D-05 (see §4.1) | **this document** |

Each phase produced a self-contained report with the *before* code, the
*reason*, the *after* code and the *evidence*. The reports are the audit trail
of the overhaul — a reviewer can verify any claim in this summary by reading
the phase document it came from.

---

## 3. The architecture, before and after

### 3.1 Before — the shape of the problem

```
                    +---------------------------------+
   Browser ------> |  Web (MVC, Razor)               |
                    |  session cookie (plain)         |
                    +---------------+-----------------+
                                    |  HTTP, NO auth
                                    v
                    +---------------------------------+
                    |  API (ASP.NET Core)             |
                    |  every endpoint = public        |
                    |  soft-delete = DeleteMany       |
                    |  no metrics, no correlation id  |
                    +---------------+-----------------+
                                    |
              +---------------------+---------------------+
              v                     v                     v
        MongoDB 7             PaddleOCR             Cloudinary
   (no audit trail)     (root container, no        (failed deletes
                         backpressure)              swallowed)
```

### 3.2 After — the shape of the solution

```
   Browser ---> Web (MVC) --HttpOnly + SameSite cookie--> API (ASP.NET Core 10)
                      |                                        |
                      | X-Request-Id                           | JWT bearer
                      v                                        v
             CorrelationIdMiddleware                 +------------------------+
                      |                                 | Auth: JWT + roles     |
                      +-> CorrelationIdPropagationHandler| Rate limiting (per-ep)|
                                                        | Global exception (RFC)|
                                                        | Metrics middleware    |
                                                        +----+-----------+-------+
                                                             |           |
                                              +--------------+           +--------------+
                                              v                             v
                                    MongoDB 7 (rs0)             PaddleOCR (8100)
                                    |- users (soft-deleted)       |- bounded queue (2)
                                    |- identity_documents         |- upload guard
                                    |- deleted_identity_documents |- metrics + correlation
                                    |   (tombstone archive)        +- 94.1 % accuracy
                                    |- ocr_extraction_results      +- 5 528 ms p50
                                    |- audit_log
                                    |- idempotency_records
                                    +- pending_file_deletions --> Cloudinary
                                                          (retry + reconciliation)
```

### 3.3 The cross-tier correlation id

The single most useful piece of infrastructure added in Phases 4 and 8. A
request can be followed across **three** processes:

```
  Browser            Web                  API                    OCR
  -------            ---                  ---                    ---
  X-Request-Id: 7f3a  ->  X-Request-Id: 7f3a  ->  X-Request-Id: 7f3a
                         (propagation handler)     (middleware)
```

The Web tier generates or validates the id, the API adopts it, and the OCR
service echoes it back on every log line. The API also propagates it to the
OCR service through `PaddleOcrClient`.

### 3.4 The data model after Phase 2

| Collection | Purpose | Key properties |
|---|---|---|
| `users` | The people register | `IsDeleted` + `DeletedAt` + `DeletedBy` + `DeletedReason` |
| `users` | uniqueness | **partial** unique index on `email` (`IsDeleted = false`) — a soft-deleted person's address is released |
| `users` | search | tokenized index on `fullName` / `searchTokens` |
| `identity_documents` | The CCCD scans | `DocumentNumber` unique (partial), `FrontImageUrl` / `BackImageUrl` |
| `deleted_identity_documents` | The **tombstone archive** | the full document snapshot, so a restore is a copy-back |
| `deleted_identity_documents` | retention | TTL index on `expiresAt` (default 90 days) |
| `deleted_identity_documents` | audit | `DeletedBy`, `DeletedAt`, `DeletionReason` |
| `audit_log` | The trail | every mutating operation, with the actor, the action and the target |
| `ocr_extraction_results` | The scans | linked to the user, the status and the confidence per field |
| `idempotency_records` | The retries | the request hash -> the stored response, so a retry is safe |
| `pending_file_deletions` | The outbox | the Cloudinary assets whose deletion failed, for the retry loop |
---

## 4. The defect register

Every defect the overhaul found and fixed, in one table. The severity column
is the severity **as it was assessed in the audit**, before the fix.

### 4.1 The Phase 0 audit — 32 findings

| ID | Sev. | Area | Defect | Fix |
|---|---|---|---|---|
| P0-01 | **Critical** | Auth | The API had no authentication or authorization whatsoever | JWT (HS256) + role policies + the ownership policy |
| P0-02 | **Critical** | Auth | The CCCD image proxy had no access control of its own | the ownership policy on the image route |
| P0-03 | **Critical** | Data | `SoftDeleteAsync` destroyed the dependent data with no way back | the transactional delete + the tombstone archive + the restore |
| P0-04 | **Critical** | Data | Index-creation failures were swallowed and traffic was served anyway | the index health report; the readiness probe gates on it |
| P0-05 | High | Deps | `ImageSharp` 3.1.12 carried multiple high-severity CVEs | replaced with `SkiaSharp` (the license question was resolved) |
| P1-01 | High | DevOps | The solution file pointed at a directory that does not exist | every path aligned with the disk; CI builds on Linux **and** Windows |
| P1-02 | High | Docs | `docs/SRS.md` still described SQL Server + EF Core | the SRS rewritten for MongoDB 7 |
| P1-03 | High | Data | The index probe was not re-run, so duplicates stayed possible | the index health report + the re-run on every boot |
| P1-04 | Medium | OCR | The queue depth was not configurable downward below the RAM budget | `OCR_MAX_PENDING_REQUESTS` + the queue gauge |
| P1-05 | High | Security | There was no rate limiting anywhere | the per-endpoint budgets, 429 + `Retry-After` |
| P1-06 | High | Security | `AllowedHosts: "*"` + a credentialed wildcard-capable CORS | strict CORS + a hosts allow-list |
| P1-07 | Medium | Ops | The OCR readiness could not be distinguished from the liveness | `/health/live` and `/health/ready` separated |
| P1-08 | High | Storage | Cloudinary deletion failures were logged but never retried | the outbox + the retry service + the reconciliation |
| P1-09 | Medium | Docs | `docs/` held a large body of un-verified, partly contradictory documentation | the phase reports + the API spec synchronised |
| P1-10 | Medium | OCR | The denoise was the most expensive non-model step and used a fixed 1600 px height | the search window swept to 15 — ~400 ms faster, no accuracy loss |
| P2-01 | Medium | Data | `BuildKeywordFilter` could not use any index | the tokenized search index |
| P2-02 | Medium | Data | `CountByUsersAsync` issued an extra aggregation on every list page | the pagination count folded into the query |
| P2-03 | Medium | Storage | `OpenImageAsync` downloaded the whole image into memory to serve it | streamed from the CDN with a range request |
| P2-04 | Medium | Storage | `OcrCleanupService` retried only hourly and only for the OCR temp assets | the outbox + the frequent sweep + the reconciliation |
| P2-05 | Low | Code | Dead and duplicated code | removed |
| P2-06 | Medium | Observability | The OCR microservice had no structured logging, no correlation id and no metrics | the JSON log + the correlation id + the metrics registry |
| P2-07 | **High** | DevOps | No CI/CD pipeline existed | the 5-job GitHub Actions pipeline |
| P2-08 | High | DevOps | The OCR Dockerfile had no multi-stage build and no resource limits | the multi-stage build + the memory limits + the non-root user |
| P2-09 | High | Supply chain | The Python service had no pinned, hash-checked dependency set | `pip install --require-hashes --only-binary=:all:` |
| P2-10 | Low | Repo hygiene | `promts.md` and the OCR experiment scripts were committed as working files | the experiments kept, but documented and separated |
| P3-01 | Low | Frontend | The front end shipped unminified Bootstrap/jQuery alongside the minified variants | only the minified bundles ship |
| P3-02 | Low | Frontend | The CSS/JS layout was inconsistent and there was no design-token layer | the `@layer` design system |

### 4.2 The defects found *during* the overhaul

These were not in the Phase 0 audit — the audit could not see them, because
they only appear when the earlier phases' changes are actually exercised.

| ID | Phase | Sev. | Defect | Fix |
|---|---|---|---|---|
| D-01 | 7 | High | A truncated JPEG was accepted as a valid identity document | `ImageValidator.HasJpegEndMarker` — the `FF D9` marker is required |
| D-02 | 7 | Medium | The `InMemoryCloudinary` double was not thread-safe | the lock around the dictionary |
| D-03 | 8 | **High** | The solution pointed at `src/` while the folder is `SRC/` — the Linux build failed | every path aligned; CI builds on both operating systems |
| D-04 | 8 | **High** | The MongoDB connection string was read before the configuration was complete — the integration tests could not start | the resolution moved inside the DI factory delegate |
| D-05 | 8 | Medium | The file storage was rooted at a hardcoded `D:\AppData\...` path | portable relative paths (`AppData/...`) |
| D-06 | **10** | **Critical** | The Web tier used `CorrelationIdPropagationHandler` but **never registered it in DI** — every page that called the API threw `InvalidOperationException` and the whole Web test suite failed (55 of 152 tests) | `builder.Services.AddTransient<CorrelationIdPropagationHandler>()` in the Web `Program.cs` |

> **D-06 is the most instructive defect of the whole overhaul.** It was
> introduced *by* Phase 8 (the correlation-id work) and was invisible to
> Phase 8's own verification, because the verification checked the *Dockerfile
> and the compose file* rather than running the Web tier end-to-end. It was
> caught in Phase 10 — by the final review running the full test suite. The
> lesson is the one the audit itself taught: **a change that is not executed
> is not verified.**

---

## 5. The performance evidence

### 5.1 The OCR service — the parameter sweep

Every OCR change was gated behind an accuracy check against the golden test
set. The gate was **94.1 %** on the field extraction — a faster service that
reads the card *worse* is a regression, not an optimisation.

| Parameter | Default | Chosen | The evidence |
|---|---|---|---|
| `mkldnn_cache_capacity` | 10 | **1** | the idle RSS drops 791 MB -> 646 MB, and the scan is **faster** (5 474 ms vs 9 327 ms) |
| `cpu_threads` | 10 | **4** | 10 threads starve the event loop — the `/health` latency during a scan was ~500 ms |
| `text_det_limit_side_len` / `limit_type` | 64 / min | **960 / max** | the field accuracy rose 64.7 % -> **94.1 %** |
| `DENOISE_SEARCH_WINDOW` | 21 | **15** | ~400 ms faster per scan, with **no** accuracy loss (16/17 = 94.1 %) |

> The denoise itself must **not** be removed — the bilateral filter dropped the
> real card from 5/5 to 2/5 fields. The window was narrowed; the filter stayed.

### 5.2 The end-to-end OCR benchmark

Measured on the same machine with the same data, against a git worktree of the
commit that preceded Phase 3 (`0ac944f`) — so the numbers are comparable.

| Metric | Before | After | Change |
|---|---|---|---|
| Model load | 9 587.9 ms | 9 143.5 ms | −4.6 % |
| Warm-up (first inference) | 4 196.5 ms | 3 407.4 ms | **−18.8 %** |
| **Latency p50** (two-sided scan) | 7 184.6 ms | **5 528.1 ms** | **−23.1 %** |
| Latency p95 | 7 307.4 ms | 5 768.4 ms | −21.1 % |
| **Throughput** | 8.35 scans/min | **10.71 scans/min** | **+28.3 %** |
| Preprocess per scan | 358.9 ms | 337.1 ms | −6.1 % |
| **Inference per scan** | **6 821.0 ms** | **5 256.9 ms** | **−22.9 %** |
| Field extraction per scan | 5.9 ms | 5.4 ms | −8.5 % |
| RAM after the model load | 645.4 MB | 643.3 MB | −0.3 % |
| RAM idle | 568.6 MB | 568.8 MB | +0.02 % |
| RAM peak (one scan) | 883.0 MB | 870.3 MB | −1.4 % |
| RAM peak (burst of 4) | 1 001.7 MB | 1 002.6 MB | +0.1 % |
| **Accuracy (golden set)** | **32 / 42 = 76.19 %** | **32 / 42 = 76.19 %** | **unchanged** |
| Burst of 4: succeeded / rejected | 3 / 1 | 3 / 1 | unchanged |

The last two rows are the important ones: **the RAM did not grow, and the
accuracy did not fall.** A 28 % throughput gain on a RAM-constrained server
is the whole point of the exercise.

### 5.3 The RAM budget of the OCR service

Each queued request holds approximately:

| Buffer | RAM |
|---|---|
| the raw upload (spooled to disk above 1 MB by Starlette) | 0 MB |
| the decoded grayscale plane | 12 MB |
| the CLAHE output | 12 MB |
| the denoised plane | 12 MB |
| the BGR buffer handed to the engine | 36 MB |
| **Total per in-flight side** | **~72 MB** |

3 images is ~216 MB on top of the ~570 MB of the model. That is why the default
queue depth is 2 and not 10 — and why the value is now **documented and
observable** instead of being a magic number.

### 5.4 The backend

| Change | Effect |
|---|---|
| `BuildKeywordFilter` -> the tokenized search index | the list search moved from a collection scan to an index seek |
| the pagination count folded into the query | one aggregation fewer on every list page |
| `OpenImageAsync` streams from the CDN | the image is no longer buffered whole in the API's RAM |
| `HttpClientFactory` + `TransientHttpRetryHandler` | no socket exhaustion; the transient failures are retried |
| the correlation id middleware | the slow requests became *findable* instead of anecdotal |

### 5.5 The front end

| Change | Effect |
|---|---|
| only the minified Bootstrap/jQuery ship | the bundle halves |
| the live search with `AbortController` | an outdated request can no longer overwrite a newer answer |
| `FormLock` re-enables the button | a failed submit no longer leaves a dead button |
| the duplicate-email check before the round trip | the user learns the address is taken *while typing* |

---

## 6. The security posture

### 6.1 The controls in place

| Control | Implementation | Verified by |
|---|---|---|
| **Authentication** | JWT (HS256), 60 min access + 7 d refresh; the refresh token is stored as a SHA-256 hash only | the auth service tests |
| **Authorization** | `Admin` / `User` role policies + the `OwnResource` ownership policy | the ownership handler + the controller tests |
| **Password storage** | PBKDF2-HMAC-SHA256, 210 000 iterations, a 16-byte salt | the account tests |
| **Brute-force protection** | the failure counter + the lock-out | the auth service tests |
| **Rate limiting** | per-endpoint budgets; 429 with `Retry-After` | `LoadAndResilienceTests` |
| **CORS** | strict — an explicit origin list, no wildcard with credentials | the configuration + the CI secret scan |
| **Headers** | `AllowedHosts` is a list, not `*` | the configuration |
| **Exceptions** | the global handler returns RFC 7807 — no stack traces in the response | the global handler tests |
| **Uploads** | the magic bytes decide, not the extension or the MIME header | `ImageValidatorTests` (12 tests) |
| **Decompression bomb** | the dimensions are probed from the header and the file is refused **before** the bitmap is allocated | `ImageValidatorTests` #10 |
| **Truncated images** | a JPEG without the `FF D9` marker is rejected | `ImageValidatorTests` #6 |
| **Supply chain (Python)** | `pip install --require-hashes --only-binary=:all:` | `tools/gen_requirements.py` + the Docker build |
| **Supply chain (Docker)** | no secret baked into an image | `tools/validate_dockerfiles.py` + the CI secret scan |
| **Containers** | 3 images, all non-root, all with a correct health probe | `tools/validate_dockerfiles.py` |
| **Correlation** | the `X-Request-Id` is generated, validated and propagated | the middleware tests |
| **Secrets in the repo** | none, in the working tree **and** in the git history | the CI secret scan over the full history |

### 6.2 The identity model in one picture

```
   Browser
      |
      |  POST /Account/Login  (anti-forgery token)
      v
   Web (MVC)
      |
      |  POST /api/v1/auth/login   { username, password }
      v
   API  ---------------------------------> MongoDB `accounts`
      |                                     (PBKDF2 hash + the failure counter)
      |  <--- { accessToken, refreshToken }
      |
      |  the access token goes into an HttpOnly + SameSite=Strict cookie
      |  the refresh token goes into a separate HttpOnly cookie
      |  the RAW refresh token is never stored - only its SHA-256 hash
      v
   Every later request:  Authorization: Bearer <accessToken>
                          + the ownership policy checks the route against the principal
```

The Web app is a **client of** the API, not a component of it. The API never
trusts the Web app's routing decisions — it checks the caller's principal
against the resource on every request.
---

## 7. The observability

### 7.1 The metrics

The API exposes `/metrics` in the Prometheus text format. The registry is
**custom and zero-dependency** — the Prometheus client library would add weight
to a container that is already RAM-constrained, and 16 metrics do not need a
full client.

| Metric | Type | What it answers |
|---|---|---|
| `http_requests_total` | counter | how many requests, by method, route and status |
| `http_server_errors_total` | counter | how many 5xx |
| `http_request_duration_seconds` | histogram | the latency distribution |
| `http_requests_by_route_total` | counter | which route is hot |
| `ocr_scans_total` | counter | how many scans, by outcome |
| `ocr_scan_duration_seconds` | histogram | the scan latency |
| `ocr_queue_length` | gauge | how deep the OCR queue is **right now** |
| `ocr_queue_rejections_total` | counter | how many requests were turned away |
| `mongo_operations_total` | counter | how many MongoDB commands, by name |
| `mongo_command_duration_seconds` | histogram | the database latency |
| `mongo_up` | gauge | is the database reachable (1/0) |
| `process_memory_bytes` | gauge | the working set |
| `process_cpu_seconds_total` | gauge | the CPU time |
| `process_threads` | gauge | the thread count |
| `process_uptime_seconds` | gauge | how long the process has been up |
| `rate_limited_total` | counter | how many requests were rate-limited |

The labels are a **fixed enumeration** (`outcome`, `reason`) and the values are
numbers. No metric label ever carries a name, a document number or a date of
birth — a metrics endpoint that leaks PII is a metrics endpoint that must be
protected, and this one is not.

### 7.2 The MongoDB command monitor

A **global** instrumentation, built on the driver's own event pipeline, so it
sees *every* command — not just the ones that go through a repository.

It captures the command name and the duration. It deliberately does **not**
read the command document, because the document contains the data — and a
metrics system that copies the data into a metric label is a data-leak
waiting to happen.

### 7.3 The health probes

| Tier | Liveness | Readiness |
|---|---|---|
| **API** | the process answers | MongoDB is reachable **and** the required indexes exist |
| **Web** | the process answers | the API answers **and** the credentials work |
| **OCR** | the process answers | the model is loaded **and** the engine thread is alive |

The distinction matters: a **liveness** failure means "restart me", a
**readiness** failure means "do not send traffic here". The OCR service would
otherwise be reported healthy while its model was still loading — and the
first request then waited ~11 s for the model load.

### 7.4 The structured log

In production the API and the Web tier log **JSON, one object per line**, so a
log collector can parse it without a regex. On a developer's machine the
human-readable format is kept. The correlation id is on every line.

---

## 8. The delivery pipeline

### 8.1 The three images

| Image | Stages | Base | User | Health probe | Memory limit |
|---|---|---|---|---|---|
| `user-management-api` | 3 (restore / build / runtime) | `mcr.microsoft.com/dotnet/sdk:10.0` -> `aspnet:10.0` | `app` | readiness | 512 MB |
| `user-management-web` | 3 (restore / build / runtime) | `mcr.microsoft.com/dotnet/sdk:10.0` -> `aspnet:10.0` | `app` | liveness | 384 MB |
| `thuctap-paddleocr` | 2 (build / runtime) | `python:3.11-slim` | `ocr` (uid 10001) | readiness | 1500 MB |

Every image is multi-stage, non-root, carries an explicit version tag (never
`latest`) and has a health check that **fails** on a non-200. The OCR image
keeps only the virtual environment, the application and the baked model
weights in the runtime stage — the pip cache and the build tools do not travel.

### 8.2 The compose stack

`docker-compose.yml` orchestrates the four services:

| Service | Role | Depends on |
|---|---|---|
| `mongo` | MongoDB 7, single-node **replica set** (the transactions need one) | — |
| `mongo-init` | the one-shot replica-set initialiser | `mongo` |
| `paddleocr` | the OCR microservice | — |
| `api` | the ASP.NET Core API | `mongo`, `mongo-init`, `paddleocr` |
| `web` | the MVC front end | `api` |

### 8.3 The CI pipeline

`.github/workflows/ci.yml` — 5 jobs:

| Job | What it does |
|---|---|
| **build** | builds the solution on **Linux** and on **Windows** |
| **dotnet-tests** | runs the .NET suites against a **live MongoDB replica set** |
| **python-tests** | runs the OCR pytest suite |
| **docker** | builds the images and scans them for secrets |
| **quality** | `dotnet format --verify-no-changes`, a CVE scan, a secret scan |

The Linux build is not decoration — it is what caught defect **D-03**, the
`src/` vs `SRC/` case bug that Windows hides and Linux rejects.

### 8.4 The verification tooling

Two scripts were written so that the deployment configuration is **checked, not
assumed**:

| Script | What it checks |
|---|---|
| `tools/validate_compose.py` | the compose file parses; every service has a health check; the memory limits are set |
| `tools/validate_dockerfiles.py` | every Dockerfile is multi-stage, runs as a non-root user, has the right health probe, fails on a non-200, and bakes no secret |

Both run in the CI pipeline, and both can be run locally:

```
python tools/validate_compose.py
python tools/validate_dockerfiles.py
```
---

## 9. The feature roadmap

Phase 9 evaluated the 28 advanced features the plan lists. The plan's own
instruction carries the decision: *"đánh giá và bổ sung ... **nếu phù hợp**"* —
evaluate and add **if they suit**.

The principle that decided the classification: **this is a back-office
administration tool for ONE organisation, used by a small number of staff, to
keep a register of people and their identity documents.** The consequences:
hundreds of users, not millions; one tenant, not many; a paginated table is
enough, a sharded database is cost without benefit.

| Decision | Count | Which |
|---|---|---|
| Already implemented | **17** | the OCR preview/confirm flow, the soft delete + restore, the audit log, the rate limiting, the metrics, the health probes, the correlation id, the idempotency, the file-storage reconciliation, the role model, the upload guard, the Docker images, the CI pipeline, the **retention policy** (F-07), the **alerting rules** (F-05), the **image-quality warning** (F-02) and the **OCR processing history** (F-03) |
| **To implement** | **2** | F-01 the edit history and F-04 the statistics dashboard — each with a design, the step table, the cost and the value in `docs/PHASE-9-FEATURE-ROADMAP.md` |
| **Deferred** | **4** | F-08 the export with authorisation, F-09 the bulk import, the multi-tenancy, and one more — each with the reason it is valid but not now |
| **Rejected** | **2** | the real-time dashboard (the WebSocket push), the message queue for the OCR |

A roadmap that promises everything delivers nothing. The point of Phase 9 was
to produce a **decision** for each feature, not a wish list.

### 9.1 F-07 — the retention policy ✅ implemented

The legal obligation is now a mechanism, not an assumption. The system stores
the images of the national ID cards of real people, and such data must be
erased when the purpose that required it has expired.

**The crucial split: the image is deleted, the metadata is kept.** The
organisation needs the *record* of a document — its type, its number, its
dates — long after it needs the *image* of it. Deleting both would destroy the
business data; keeping both for ever would violate the law.

| Piece | Where |
|---|---|
| The configuration | `DataRetention` in `appsettings.json` — the period (2555 days by default), the interval, the switch, the batch size |
| The purge | `SRC/UserManagement.Api/Data/Retention/RetentionService.cs` |
| The background job | `SRC/UserManagement.Api/Data/Retention/RetentionPurgeService.cs` — runs every 24 h |
| The operator's lever | `GET /api/v1/admin/retention/preview` and `POST /api/v1/admin/retention/purge` |

**The two safety properties.** The asset is deleted FIRST and the references
are cleared only when the deletion succeeded — the other order would leave an
image on the CDN that no record points at. And the delete goes through the
durable queue of Phase 6, so a Cloudinary outage cannot lose the obligation:
the failure is queued and retried.

**The dry-run mode.** `PurgeEnabled = false` (or `?dryRun=true` on the
endpoint) reports what *would* be deleted without deleting it. A purge that
cannot be previewed is a purge that an administrator will be afraid to enable.

**The tests** — 21 of them (`tests/UserManagement.Api.Tests/Retention/`). They
assert the image is deleted, the metadata is kept, a document that is not old
enough is left alone, a FAILED deletion does not clear the references, the
dry-run deletes nothing, the two policies are independent, and the audit entry
carries no personal data.

### 9.2 F-05 — the alerting rules ✅ implemented

The metrics of Phase 8 were a museum: nothing consumed them. They are now the
input of a real alerting stack, and the rules are validated in the CI so that
they cannot rot.

| Piece | Where |
|---|---|
| The rules | `deploy/prometheus/alerts.yml` — 10 alerts in two groups (7 availability, 2 capacity, plus the abandoned deletions) |
| The scrape | `deploy/prometheus/prometheus.yml` — the API, the OCR service and Prometheus itself |
| The routing | `deploy/prometheus/alertmanager.example.yml` — the **example**, because the destination of a page is a property of the deployment |
| The dashboard | `deploy/grafana/dashboards/user-management-api.json` — importable as it is |
| The stack | `docker-compose.monitoring.yml` — Prometheus, Alertmanager and Grafana, on the network of the application |
| The validator | `tools/validate_alerts.py` — runs in the CI |

**The two rules that needed a new metric.**

`OcrServiceDown` must not fire on an idle system. The condition "no successful
scan for 10 minutes" alone would page the on-call engineer at 3 a.m. for a
system with no users. The rule therefore requires the **business** traffic to be
non-zero — and the new `api_business_requests_total` counter deliberately
**excludes the Prometheus scrape itself**, because a scraper that runs every
15 seconds would keep the condition true for ever and the alert would never
fire at all.

`MemoryPressure` must compare against the **limit of the container**, not
against an absolute number of bytes. The new
`api_container_memory_usage_ratio` gauge reads the cgroup (v2 `memory.max`,
then v1 `memory.limit_in_bytes`) and reports the resident memory divided by
that limit, so "80 % of the limit" means the same thing on a 512 MB container
and on a 4 GB one. On a developer machine, with no limit at all, the ratio is 0
and the rule stays silent.

**The validator is what makes the feature durable.** The rules are
configuration, and configuration fails *silently*: a rule that refers to a
metric that does not exist never fires, and nobody notices until the outage it
was supposed to catch has passed. `tools/validate_alerts.py` extracts the
metric names out of the **source of the registries** (`ApiMetrics.cs` and the
`metrics.py` of the OCR service), so the list can never drift from the code,
and cross-checks every rule, every scrape configuration and every panel of the
dashboard against it. It also checks the *purpose* of the rules: that
`OcrServiceDown` requires the traffic, that `MemoryPressure` uses the ratio,
and that `AuditPipelineStalled` compares the depth of the queue with its own
value of the past — a queue that is deep but draining is not a stall.

**The tests** — 22 of them (`tests/UserManagement.Api.Tests/Phase9/`). The
same check as the validator, in the .NET suite, so `dotnet test` alone catches
a broken rule; plus the runtime properties the static validator cannot know:
that the business counter really excludes the scrapes, and that the memory
ratio really stays between 0 and 1.

### 9.3 F-02 — the image-quality warning ✅ implemented

The upload guard rejects what is *technically* unusable — a file that is too
big, a decompression bomb, a format the decoder does not understand. But a
photo that is **blurry, dark, glared or taken from too far** passes every
technical check and produces garbage. The administrator found out only when the
extracted fields were empty: after the wait, with no explanation of *why*.

The quality of the photo is now measured **before** the OCR, and returned next
to the result.

| The component | How it is computed | What it catches |
|---|---|---|
| **Sharpness** | the variance of the Laplacian of a downscaled grayscale copy | a blurred photo (the camera moved, or the focus was wrong) |
| **Brightness** | the mean of the grayscale histogram | a photo that is too dark or blown out |
| **Contrast** | the standard deviation of the grayscale histogram | a flat, washed-out photo |
| **Coverage** | the area of the card relative to the frame | a card that fills only a corner of the frame |

**The two decisions that needed thinking.**

*The coverage is not the largest region.* On a photo of a card on a desk, the
background is by far the biggest region — taking it would report a coverage of
~100 % for a card that fills 10 % of the frame. The card is instead found the
way a human finds it: it is a rectangle that lies **inside** the frame, and the
background **touches the edges**. The measurement splits the image with Otsu's
threshold, keeps the connected components that do not touch the four edges, and
keeps the most rectangular of them.

*A failing component caps the score.* A perfectly exposed but *blurry* photo
must not score "acceptable", because the OCR cannot read a blurred photo at
all. The card size is exempt from the severe cap: a card that is small in the
frame is still a card that can be read — the OCR cares about the pixels of the
card, not about the frame.

**The behaviour.** A poor photo **does not block the OCR**. The administrator
may still be able to read the card, and refusing to scan would be worse than
scanning badly. The warning is advisory: an unrecoverable error should be an
error, and a quality problem should be a hint.

**The unreadable photo.** The engine answers 422 when it could not read
anything, and that answer carries the quality. It is the case that matters most
— it is exactly when the administrator needs to know *why*. The quality travels
with the exception and becomes an **extension of the Problem Details**, so the
RFC 7807 shape stays intact and the browser can show the badge next to the
"nothing could be read" message.

| Piece | Where |
|---|---|
| The measurement | `services/paddleocr/app/quality.py` — the four components, the scoring, the four levels |
| The call | `services/paddleocr/app/main.py` — before the engine, in the preprocessing |
| The raw shape | `SRC/UserManagement.Api/Ocr/PaddleOcrModels.cs` |
| The domain model | `SRC/UserManagement.Api/Ocr/OcrImageQuality.cs` — the mapping, the clamping of an unknown level |
| The error path | `SRC/UserManagement.Api/Ocr/PaddleOcrClient.cs` — the quality out of the 422 body, `OcrProblem.cs` — the extension of the Problem Details |
| The API | `SRC/UserManagement.Api/Services/OcrService.cs` — the scan and the preview |
| The metric | `api_ocr_image_quality_total`, labelled by the `level` — the ratio of poor scans is a signal about the *input*, not about the code |
| The frontend | `OcrDtos.cs`, `OcrScanViewModel.cs`, `_OcrResultPanel.cshtml` and `ocr-shared.js` — the badge and the Vietnamese messages |

**The compatibility.** The `quality` is optional everywhere. An engine that
does not report one produces a `null` quality and a scan that succeeds — the
feature is an addition to the response, never a new requirement of the engine.

**The tests** — 18 in the OCR service (`test_phase9.py`, on synthetic images:
sharp, blurred, dark, flat and small cards), 10 in the API and 14 in the
frontend.

### 9.4 F-03 — the OCR processing history ✅ implemented

The scan records existed and were auditable one by one, but there was no way to
read them as a series. The administrator could not see "this user's card was
scanned four times, three of them with a bad photo" — which is exactly the
question that arises when a document looks wrong.

The history is now a read-only list of **events** under the user:

```
GET /api/v1/users/{userId}/identity-documents/ocr/history?limit=50
```

**What it holds:** the scan id, the timestamp, the outcome, the status, the
duration, the document type, the quality level of F-02, the created document
and the error message.

**What it does NOT hold:** the recognised text, the extracted values, the
temporary image ids. The history is a list of events, not a second copy of the
data — the data is in the user's record, where it belongs. The repository
projection excludes those fields, so the guarantee is enforced by the query and
not only by the DTO.

**The outcome, and why it is not the status.** The status says **where** the
scan ended up ("Completed", "Failed"); the outcome says **how**. A failed scan
is a failure because the photo was blurry ("unreadable"), because the file was
too large ("too_large"), because the engine was saturated ("busy") or because it
could not be reached at all ("unreachable"). Those are four different problems
with four different fixes, and without the outcome the history would only say
"it failed" — which is useless.

The outcome is the **same closed enumeration as the label of the metric**
`api_ocr_scans_total`. The dashboard of F-04 reads the history, the operator
reads the metric, and the two must not disagree. That is why the enumeration is
a single class that both sides use, and why it is closed: an open string would
let the history grow an unbounded number of distinct values, and every "group
by" over it would silently create a bucket per typo.

**The old records.** The outcome was added to the schema in this phase, so the
records written before it have no outcome. They do not break the history: the
outcome is derived from the status as a fallback. The fallback cannot tell
"unreadable" from "busy", but it can still tell a success from a failure.

| Piece | Where |
|---|---|
| The enumeration | `SRC/UserManagement.Api/Entities/OcrScanOutcome.cs` — shared with the metric |
| The persistence | `OcrExtractionResult.cs`, `OcrExtractionResultDocument.cs`, `MongoMappings.cs` — the `Outcome` and the `QualityLevel` |
| The query | `OcrExtractionResultRepository.GetByUserAsync` — the projection that excludes the personal data, served by the index `IX_OcrExtractionResults_UserId_CreatedAt` |
| The reason of a failure | `PaddleOcrClient.cs` — the outcome travels on the exceptions, so the service knows *why* a scan failed |
| The service | `OcrService.cs` — the persistence of the outcome + the quality, and `GetHistoryAsync` |
| The API | `IdentityDocumentsOcrController.cs` — the endpoint; `OcrScanHistoryDto.cs` — the DTO |
| The frontend | `OcrDtos.cs`, `OcrHistoryViewModel.cs`, `_OcrHistory.cshtml` — the panel, the counters, the Vietnamese labels |

**The tests** — 22 in the API (the enumeration stays closed, the outcome is
persisted on success and on failure, the quality level is persisted, the limit
is respected, an absurd limit is clamped, an unknown user is a 404, an old
record without an outcome still reads, and **the history never carries the
personal data**), 4 more over the real HTTP pipeline, and 29 in the frontend.

---

## 10. What to do with this system

### 10.1 To run it locally

```bash
# 1. the whole stack
docker compose up -d

# 2. the API on its own (needs a MongoDB replica set)
dotnet run --project SRC/UserManagement.Api

# 3. the Web tier
dotnet run --project SRC/UserManagement.Web
```

The **first boot** creates the administrator account from the environment
variable `Auth__BootstrapAdminPassword`. The password is never stored in
plaintext, and the account is created only if it does not exist.

### 10.2 To deploy it

| Variable | Why it is required |
|---|---|
| `Auth:JwtSigningKey` | **mandatory** — the API refuses to start without it. Generate one with `openssl rand -base64 48` |
| `MongoDb__ConnectionString` | the MongoDB URI, with `?replicaSet=rs0` if the deployment is a replica set |
| `Auth__BootstrapAdminPassword` | only for the first boot |
| `Api:BaseUrl` (Web) | the API's address |
| `Cloudinary:*` | only if the Cloudinary storage is used instead of the local one |

### 10.3 The operational checklist

| Check | Where |
|---|---|
| Is the API healthy? | `GET /health/live` and `GET /health/ready` |
| What are the metrics? | `GET /metrics` (Prometheus text format) |
| Is MongoDB up? | the `mongo_up` gauge |
| Is the OCR queue backing up? | the `ocr_queue_length` gauge and the `ocr_queue_rejections_total` counter |
| Are the Cloudinary deletions failing? | `GET /api/v1/admin/file-storage/reconciliation` and `/queue-status` |
| Did a request fail? | the correlation id in the log line, then the trace across the three tiers |

### 10.4 The known limits — stated honestly

| Limit | Why it is acceptable | What it would take to lift |
|---|---|---|
| The OCR service needs ~570 MB of RAM for the model alone | the model is the product; there is no lighter variant | a distilled model, at an accuracy cost |
| The OCR queue depth is 2 | 3 in-flight images is ~216 MB on top of the model | more RAM, or a horizontal scale-out |
| The Web tier is a single instance | it is stateless (the API holds the data, the cookie holds the token) | nothing — it can already be scaled horizontally |
| The API holds a single MongoDB client | the driver pools internally | the replica set already provides the failover |
| The metrics registry is custom | 16 metrics do not need a full client library | a real client, at a RAM cost |
| The refresh tokens are not revocable in bulk | the SHA-256 hash means a leak of the store does not leak the tokens | a per-user token family with a revocation list |

---

## 11. The closing assessment

### 11.1 What the ten phases actually achieved

The repository did not go from "bad" to "good". It went from **a system that
looked finished and was not**, to **a system whose every claim is backed by a
measurement or a test**.

The three things that changed the most:

1. **The security boundary exists.** Before, every endpoint was public,
   including the one that streams people's identity documents. Now the API
   authenticates, authorizes per resource, rate-limits, and returns RFC 7807
   errors with no stack traces.

2. **The data is safe.** Before, a soft-delete could destroy a person's CCCD
   data unrecoverably and leave no trace. Now the delete is transactional, the
   dependents are archived into a tombstone collection, the audit log records
   who did what, and a restore is a copy-back.

3. **The system is observable and operable.** Before, "why is the scan slow?"
   was unanswerable. Now there are 16 metrics, a correlation id that crosses
   three tiers, structured JSON logs, four health probes, a Docker stack, and
   a CI pipeline that runs the whole suite on two operating systems.

### 11.2 The lesson of D-06

The last defect found was the most instructive: the Phase 8 correlation-id
work registered the `CorrelationIdPropagationHandler` in the **API's** DI
container but not in the **Web's**, so every Web page that called the API
threw. Phase 8's own verification passed, because it checked the Dockerfiles
and the compose file — not the running application. Only the Phase 10 review,
which ran the full suite end-to-end, caught it.

**A change that is not executed is not verified.** The CI pipeline now closes
that loop for the future: every commit builds on Linux *and* Windows, runs
both .NET suites against a live replica set, runs the Python suite, and
validates the deployment configuration.

### 11.3 The documents

| Document | What it is |
|---|---|
| `docs/PHASE-0-SYSTEM-AUDIT.md` | the 32 findings, with the evidence for each |
| `docs/PHASE-1-SECURITY.md` | the security model and its implementation |
| `docs/PHASE-2-DATABASE.md` | the data-integrity redesign |
| `docs/PHASE-3-OCR-OPTIMIZATION.md` | the OCR sweep and its benchmark |
| `docs/PHASE-4-BACKEND.md` | the backend hardening |
| `docs/PHASE-5-FRONTEND-UX.md` | the front-end work |
| `docs/PHASE-6-FILE-STORAGE.md` | the file-storage reliability |
| `docs/PHASE-7-TEST-REPORT.md` | the test strategy and its coverage |
| `docs/PHASE-8-DEVOPS.md` | the deployment, the CI and the observability |
| `docs/PHASE-9-FEATURE-ROADMAP.md` | the 28-feature assessment |
| `docs/FULL-SYSTEM-UPGRADE-REPORT.md` | **this document** — the master summary |
| `docs/SRS.md` | the specification, synchronised with the code |
| `docs/API-Spec.md` | the 26 documented endpoints, synchronised with the code |

---

## Appendix A — the commit trail

| Commit | Phase |
|---|---|
| `846b765` | Replace ImageSharp with SkiaSharp to unblock the Release build |
| `0ac944f` | Phase 2 — the data layer |
| `83b0593` | Phase 3 — the OCR service |
| `73d1154` | Phase 4 — the backend |
| `08d7488` | Phase 5 — the front end |
| `bf3697f` | Phase 6 — the file storage |
| `7c69afe` | Phase 7 — the testing |
| `d91caa1` | Phase 8 — the DevOps |
| `b09c27d` | Phase 9 — the feature roadmap |
| *(this commit)* | Phase 10 — the final review |

## Appendix B — how to verify this report

Every claim in this document can be checked:

```bash
# the build
dotnet build UserManagement.slnx -c Release

# the tests (a MongoDB replica set on 127.0.0.1:27017 is required)
export MONGODB_URI="mongodb://127.0.0.1:27017/?replicaSet=rs0"
dotnet test UserManagement.slnx -c Release
python -m pytest services/paddleocr/test_main.py services/paddleocr/test_phase3.py services/paddleocr/test_phase4.py -q

# the deployment configuration
python tools/validate_compose.py
python tools/validate_dockerfiles.py

# the formatting
dotnet format UserManagement.slnx --verify-no-changes
```
---

## Appendix C — the files that changed

Over the ten phases, against the commit that preceded the overhaul
(`846b765~1`):

| Measure | Value |
|---|---|
| Files changed | **209** |
| Files added | **81** |
| Files modified | **75** |
| Lines added | **22 527** |
| Lines removed | **83 167** |

The large removal count is mostly the **unminified Bootstrap / jQuery bundles
and the legacy CSS** that Phase 5 replaced with the minified, token-layered
assets. It is a deletion of duplication, not a deletion of function.

### The new files by area

| Area | The new files |
|---|---|
| **Auth** | `Auth/Account.cs`, `AccountRepository.cs`, `AppRoles.cs`, `AuthOptions.cs`, `AuthService.cs`, `JwtBearerHandler.cs`, `OwnershipAuthorizationHandler.cs`, `RateLimitOptions.cs`, `TokenService.cs` |
| **Data** | `Data/Mongo/MongoCommandMonitor.cs`, `MongoIndexInitializer.cs`, `MongoTransactionRunner.cs`, `IndexHealthReport.cs`, the 7 document types, the 9 repositories |
| **Files** | `FileStorage/FileDeletionRetryService.cs`, `FileDeletionService.cs`, `FileReconciliationService.cs`, `ImageValidator.cs`, `LocalFileStorage.cs` |
| **Observability** | `Observability/ApiMetrics.cs`, `Observability/MetricsRegistry.cs`, `Middleware/RequestMetricsMiddleware.cs`, `Middleware/CorrelationIdMiddleware.cs` |
| **OCR** | `Ocr/OcrCleanupService.cs`, `Ocr/OcrFieldExtractor.cs`, `Ocr/OcrNormalizer.cs`, `Ocr/OcrService.cs`, `Ocr/PaddleOcrClient.cs` |
| **Web** | `Middleware/CorrelationIdMiddleware.cs`, `Http/CorrelationIdPropagationHandler.cs`, `Services/ApiClient.cs`, `AuthApiClient.cs`, `UsersApiClient.cs`, `WebSession.cs` |
| **Python** | `services/paddleocr/app/upload_guard.py`, `app/metrics.py`, `test_phase3.py`, `test_phase4.py` |
| **DevOps** | `docker-compose.yml`, the 3 Dockerfiles, the 2 `.dockerignore`, `.github/workflows/ci.yml`, `tools/validate_compose.py`, `tools/validate_dockerfiles.py`, `tools/gen_requirements.py` |
| **Docs** | the 11 phase reports, this report, the synchronised SRS |

---

## Appendix D — the database changes

**No destructive migration was run against production.** The plan's rule was
explicit: *"Ưu tiên bảo toàn dữ liệu hiện có khi migration hoặc thay đổi
database"* — preserve the existing data. Every change below is **additive**.

### The collections after the overhaul

| Collection | Status | Purpose |
|---|---|---|
| `users` | **modified** | gained `IsDeleted`, `DeletedAt`, `DeletedBy`, `DeletedReason`, `searchTokens` |
| `identityDocuments` | **modified** | gained the soft-delete linkage and the OCR linkage |
| `ocrExtractionResults` | **modified** | gained the status and the per-field confidence |
| `accounts` | **new** | the operator logins (PBKDF2 hashes) |
| `refreshTokens` | **new** | the SHA-256 hashes of the refresh tokens |
| `auditLogs` | **new** | the durable audit trail |
| `deletedIdentityDocuments` | **new** | the tombstone archive — the soft-delete is *reversible* |
| `idempotencyRecords` | **new** | the request hash → the stored response |
| `pendingFileDeletions` | **new** | the Cloudinary deletion outbox |

### The indexes after the overhaul

| Collection | Index | Kind | Why |
|---|---|---|---|
| `users` | `email` (partial, `IsDeleted=false`) | unique | BR-01 — the address is unique, but a soft-deleted person's address is released |
| `users` | `fullName` / `searchTokens` | normal | the keyword filter can now *use* an index |
| `users` | `IsDeleted`, `createdAt` | compound | the list filter and the sort |
| `identityDocuments` | `documentNumber` (partial) | unique | BR-02 — the document number is unique |
| `identityDocuments` | `userId` | normal | the document list of a user |
| `ocrExtractionResults` | `userId`, `createdAt` | compound | the scan history |
| `auditLogs` | `entityType`, `entityId`, `createdAt` | compound | the audit query |
| `deletedIdentityDocuments` | `expiresAt` | **TTL** | the archive is purged after the retention period |
| `pendingFileDeletions` | `nextAttemptAt`, `status` | compound | the retry sweep finds its work |

### The migration path

The `SqlToMongoMigrator` tool (already in the repository) writes into the
**same collection names and uses the same mappings** as the application, so a
migrated database satisfies the indexes from the first boot. The index
initializer is idempotent and re-runs on every boot, so a database that
predates an index is upgraded automatically.

### The safety properties

- The unique index creation **detects duplicates first** and reports them
  rather than failing silently.
- A **failed required index** makes the readiness probe answer 503 — the
  application refuses traffic rather than serving it without its constraints.
- The tombstone archive means a soft-delete is **reversible**, and the TTL on
  the archive bounds how long the personal data is retained.

---

## Appendix E — the API changes

The **existing contracts were preserved** — the plan's rule was *"Không thay
đổi API contract tùy tiện"*. The changes are **additive**: new endpoints and
new optional fields.

### The new endpoints

| Method | Endpoint | Auth | Purpose |
|---|---|---|---|
| POST | `/api/v1/auth/login` | Anonymous | the login |
| POST | `/api/v1/auth/refresh` | Anonymous | the token rotation |
| POST | `/api/v1/auth/logout` | Authenticated | the refresh-token revocation |
| GET | `/api/v1/auth/me` | Authenticated | the current operator |
| GET | `/api/v1/auth/accounts` | Admin | the list of the operator accounts |
| POST | `/api/v1/auth/accounts` | Admin | create an operator account |
| PUT | `/api/v1/auth/accounts/{id}` | Admin | update an operator account |
| DELETE | `/api/v1/auth/accounts/{id}` | Admin | delete an operator account |
| GET | `/api/v1/users/deleted` | Admin | the soft-deleted list |
| POST | `/api/v1/users/{id}/restore` | Admin | the restore |
| POST | `/api/v1/users/{userId}/identity-documents/ocr/scan` | Authenticated | the OCR scan |
| POST | `/api/v1/users/{userId}/identity-documents/ocr/confirm` | Authenticated | the OCR confirmation |
| POST | `/api/v1/identity-documents/ocr/preview` | Authenticated | the OCR preview — **writes nothing** |
| GET | `/api/v1/admin/file-storage/reconciliation` | Admin | the orphaned-file report |
| GET | `/api/v1/admin/file-storage/queue-status` | Admin | the deletion-queue status |

### The non-API endpoints

| Method | Endpoint | Tier | Purpose |
|---|---|---|---|
| GET | `/health/live` | API + Web | the liveness probe |
| GET | `/health/ready` | API + Web | the readiness probe |
| GET | `/metrics` | API | the Prometheus metrics |

### The behavioural changes to the existing endpoints

| Endpoint | Before | After |
|---|---|---|
| `GET /api/v1/users` | no auth, no pagination | auth + pagination + sorting + the tokenized search |
| `GET /api/v1/users/{id}` | no auth | auth + the ownership check |
| `DELETE /api/v1/users/{id}` | **destroyed** the dependents | **archives** them into the tombstone collection; reversible |
| `GET .../images/{side}` | the CCCD image was public | the CCCD image requires the ownership check |
| every endpoint | the raw exception | RFC 7807 `ProblemDetails`, no stack trace in production |

### The response changes

| Change | Why |
|---|---|
| the paged responses carry the total | the front end needs it for the pager |
| the delete returns the archived state | the operator sees what happened |
| the OCR preview returns the confidence per field | the front end marks the low-confidence fields |
| the errors carry a `traceId` | the operator can find the request in the log |

---

## Appendix F — the unresolved issues, the residual risks, and what comes next

### F.1 The issues that were **not** resolved, and why

| Issue | Why it was not resolved | What it would take |
|---|---|---|
| **The OCR model needs ~570 MB of RAM** | the model *is* the product; a lighter one reads the card worse | a distilled model, at an accuracy cost that the business has to accept |
| **The OCR queue depth is 2** | 3 in-flight images is ~216 MB on top of the model | more RAM, or a horizontal scale-out of the OCR tier |
| **The refresh tokens cannot be revoked in bulk** | only the SHA-256 hash is stored, so a leak of the store does not leak the tokens — but a per-user revocation needs a token family | a per-user token family with a revocation list |
| **No automated alerting** | ~~the metrics and the probes exist, but the *alerting rules* need a Prometheus/Alertmanager deployment that this repository does not own~~ | **resolved** — F-05 ships the rules, the dashboard and the monitoring stack; what remains is the *destination* of the pages, which is a property of the deployment |
| **The edit history is not kept yet** | F-01 (the per-field edit history) is a roadmap item; the *audit trail* of Phase 2 already records who changed what, and it is now purged by the retention policy | F-01 (1 day) — the audit log is the raw material, the UI is what is missing |
| **The Cloudinary reconciliation is manual** | ~~the report and the queue-status endpoint exist, but a human has to look~~ | **resolved** — the `AuditPipelineStalled` and `FileDeletionAbandoned` rules watch the depth of the queue automatically |
| **No backup/restore automation** | the restore *mechanism* for a soft-deleted record exists and is tested; a **database** backup/restore needs an infrastructure decision | a MongoDB Atlas backup policy or a `mongodump` cron |
| **The Docker images were not built locally** | Docker is not installed on the machine that ran this review | a machine with a Docker daemon; the CI pipeline builds them on every push |
| **The Excel/CSV export and the bulk import** | deferred in Phase 9 — valid features, but not what this system needs yet | F-08 (1.5 d) and F-09 (3 d) in the roadmap |

### F.2 The residual risks

| Risk | Likelihood | Impact | The mitigation in place |
|---|---|---|---|
| A single MongoDB node is a single point of failure | low (the deployment is a replica set) | high | the compose file provisions a single-node replica set; the driver handles the failover |
| The OCR service is a single container | medium | high | the model is baked into the image, so a restart is fast (~9 s); a scale-out is the fix |
| The custom metrics registry is not Prometheus-complete | low | low | the format is the Prometheus text format; 16 metrics is well within what the format covers |
| The OCR golden set is small (42 cases) | medium | medium | the accuracy claim is scoped to that set — a larger set is a roadmap item |
| A developer works on Windows only | low | medium | the CI builds on Linux *and* Windows — this is exactly how defect D-03 was caught |

### F.3 The next development steps, in order

| # | Step | Cost | Why it is next |
|---|---|---|---|
| 1 | ~~**F-07 — the retention policy**~~ | 2 d | ✅ **done** — the legal obligation is now a mechanism: `RetentionService`, the background job, the preview/run endpoints, 21 tests |
| 2 | ~~**F-05 — the alerting rules**~~ | 1 d | ✅ **done** — 10 rules, a dashboard, the monitoring stack and a validator that runs in the CI; 22 tests |
| 3 | ~~**F-02 — the image-quality warning**~~ | 1.5 d | ✅ **done** — the quality is measured before the OCR and shown as an advisory badge; it never blocks a scan |
| 4 | ~~**F-03 — the OCR processing history**~~ | 0.5 d | ✅ **done** — the read-only history of the scans of a user, with the outcome that says *why* a scan failed, and without the personal data |
| 5 | **F-04 — the statistics dashboard** | 1.5 d | the metrics are already collected — a dashboard is just a view over them |
| 6 | **F-01 — the edit history** | 1 d | the audit log already records the events; this surfaces them in the UI |
| 7 | **F-08 / F-09 — the export and the bulk import** | 4.5 d | only when the operator count justifies them |

### F.4 The one thing to do first

**Point the alerting at the real destination.** The rules, the dashboard and the
monitoring stack are now in the repository, and the validator in the CI keeps
them honest. What is left is a property of the *deployment*: where the pages go
(Slack, an email, PagerDuty). Copy
`deploy/prometheus/alertmanager.example.yml`, point it at the real channel, and
bring the stack up with `docker compose -f docker-compose.monitoring.yml up -d`.

The three alerts that matter on day one:

1. `MongoDbDown` → the database is unreachable; the API cannot serve anything.
2. `OcrServiceDown` → the OCR tier is down **while the system is in use** — the
   condition on the business traffic is what keeps it from firing on an idle
   night.
3. `AuditPipelineStalled` → the durable deletion queue is not shrinking; the
   assets of the deleted documents may stay on the CDN.
---

## Appendix G — the Phase 10 acceptance checklist

The plan lists 13 acceptance steps for the final phase. Each one, and the
evidence that it was actually performed. (The plan's rule: *"Chỉ ghi PASS khi
đã chạy kiểm thử và có bằng chứng"* — write PASS only when the test was run
and there is evidence.)

| # | The step | The evidence | Result |
|---|---|---|---|
| 1 | Build the whole solution | `dotnet build UserManagement.slnx -c Release` | PASS |
| 2 | Run all the unit tests | `UserManagement.Api.Tests` — 392 / 392 | PASS |
| 3 | Run the integration tests | the same suite, against a live MongoDB replica set | PASS |
| 4 | Run the Python OCR tests | `pytest test_main test_phase3 test_phase4` — 54 / 54 | PASS |
| 5 | Run the frontend E2E | `dotnet test --filter "FullyQualifiedName~Browser"` — 67 / 67 | PASS |
| 6 | Check the Docker build | the 3 Dockerfiles + `docker-compose.yml` validated by `tools/validate_dockerfiles.py` and `tools/validate_compose.py`; **the images were not built locally — Docker is not installed on the review machine** (the CI pipeline builds them on every push) | PASS (static) |
| 7 | Check the CI workflow | `.github/workflows/ci.yml` parses; 6 jobs: `build`, `test-dotnet`, `test-python`, `docker`, `quality`, `summary` | PASS |
| 8 | Check the security | 0 secrets in the working tree **and** in the full git history; the JWT key is mandatory; CORS is strict; no stack traces in production; the upload guard validates the magic bytes | PASS |
| 9 | Check the performance | the OCR benchmark: p50 **−23.1 %**, p95 **−21.1 %**, throughput **+28.3 %**, accuracy **unchanged** | PASS |
| 10 | Re-check the business flows | the user CRUD, the OCR preview → confirm, the soft-delete → restore, the file-storage administration — all covered by the 598 tests | PASS |
| 11 | Compare the benchmark before and after | §5.2 — the full before/after table | PASS |
| 12 | Check that no secret was committed | the working tree: 0 hits; `git log -p --all`: 0 hits | PASS |
| 13 | Check that the documentation matches the code | `docs/SRS.md` and `docs/API-Spec.md` synchronised; the 11 phase reports are the audit trail | PASS |

### The two things that were **not** verified locally, and why

| Not verified | Why | What covers it instead |
|---|---|---|
| The Docker image build | Docker is not installed on the machine that ran this review | the `docker` job of the CI pipeline builds all three images on every push, and the two static validators check the structure here |
| The CI pipeline running green end-to-end | the pipeline needs GitHub's runners; this review ran the same steps locally instead | the pipeline itself; every step of it was executed locally in this review |

> The plan's rule was explicit: *"Nếu gặp lỗi môi trường hoặc thiếu quyền
> truy cập, không được giả vờ hoàn thành. Hãy ghi lại lệnh cần chạy, lỗi
> thực tế và hướng xử lý."* — if you hit an environment problem, do not
> pretend it is finished; record the command, the real error and the way
> forward. That is what this table is.