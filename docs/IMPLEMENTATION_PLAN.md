# Implementation Plan – User Management System

**Companion documents:** `docs/MASTER_AUDIT_REPORT.md` (findings, evidence labels), `docs/ARCHITECTURE_MAP.md` (architecture, endpoints, contracts).
**Scope rule for this plan:** it describes the real fixes to apply in subsequent phases. This audit phase made **no bulk code changes, no commit and no push**. Each item below is intended to be implemented individually, with its test, and verified with a real run before being marked done.

---

## Phase 1 – Frontend

**Goal:** restore broken UI behaviour and make failure feedback honest, without redesigning the app.

| ID | Source finding | Concrete work | Files to touch | Test to add / run | Exit criteria |
|---|---|---|---|---|---|
| F1.1 | H-01 | Change `IUsersApiClient.ScanOcrAsync` / `PreviewOcrAsync` to expose OCR quality to the caller (`out` parameter or result object). Update both Web controllers to pass the returned quality into the 400 JSON. | `SRC/UserManagement.Web/Services/UsersApiClient.cs`, `Controllers/DocumentsController.cs`, `Controllers/UsersController.cs` | `UsersApiClientTests` (fake handler returns problem with `Quality`); `DocumentsControllerTests` asserting `quality` in 400 JSON | Quality object reaches `ocr.js`/`quick-create-user.js`; no change to browser JSON shape |
| F1.2 | M-04 | Make the file-preview selector match the inputs: add `data-preview-for` to both file inputs (or select by `data-preview-target`) and keep object-URL revocation. | `SRC/UserManagement.Web/Views/Documents/Form.cshtml` | Playwright test in `tests/UserManagement.Web.Tests/BrowserDocumentTests.cs`: choose file → preview visible with `blob:` src; choose second file → first URL revoked | Preview works for front and back on Create/Edit; passport hides back preview |
| F1.3 | M-02 | Change `Web/Controllers/FileStorageAdminController` from `[Authorize]` to an AdminOnly attribute matching the API. | `SRC/UserManagement.Web/Controllers/FileStorageAdminController.cs` | MVC authorisation test: User role → 403, Admin → 200 | No non-admin can reach the page |
| F1.4 | M-03 | Make `CheckDuplicate` evaluate both email and phone and use an exact-match server query instead of the first 50 keyword results. Keep the JS contract or update it synchronously. | `SRC/UserManagement.Web/Controllers/UsersController.cs`, `wwwroot/js/duplicate-check.js`, tests | Controller tests for both-fields-filled and >50 matches; browser harness with fetch stub | Duplicate phone detected while email is also filled |
| F1.5 | M-01 | Dispose every `HttpResponseMessage` in `UsersApiClient` CRUD helpers exactly once, including failure paths. | `SRC/UserManagement.Web/Services/UsersApiClient.cs` | `UsersApiClientResponseDisposalTests` with a counting fake handler | No undisposed response in the Web client |
| F1.6 | L-01 | Correct the stale `?access_token=` comment in `JwtBearerHandler`; keep header-only behaviour. | `SRC/UserManagement.Api/Auth/JwtBearerHandler.cs` | None (documentation-only) | Comment matches code |

**Phase 1 verification commands:**
```powershell
dotnet build UserManagement.slnx --configuration Release
$env:MONGODB_TEST_URI='mongodb://127.0.0.1:27017/?replicaSet=rs0'
dotnet test tests/UserManagement.Web.Tests/UserManagement.Web.Tests.csproj --configuration Release --filter 'FullyQualifiedName~ViewModel|FullyQualifiedName~DuplicateCheck|FullyQualifiedName~BrowserDocument'
cd SRC/UserManagement.Web; npm run build:css
```

---

## Phase 2 – Backend and API

**Goal:** tighten request handling and authorisation consistency without changing the external API contract.

| ID | Finding / area | Concrete work | Files | Test | Exit criteria |
|---|---|---|---|---|---|
| F2.1 | C-02 / H-02 | Attach `[EnableRateLimiting(RateLimitPolicies.Login)]` to login, refresh and logout (or install a global limiter). Ensure 429 uses ProblemDetails and does not leak which factor tripped. | `SRC/UserManagement.Api/Controllers/AuthController.cs`, `Program.cs` if global | `RateLimitTests` via `WebApplicationFactory`: N+1st login from same IP → 429; different IP unaffected | Login limiter is exercised by a test, not just configured |
| F2.2 | API consistency | Inventory endpoints without a rate-limit policy (`auth/me`, accounts, admin retention/file-storage, OCR history) and attach the appropriate `api` or `AdminOnly` policy where justified. Avoid throttling health probes. | API controllers, `Program.cs` | Policy metadata tests asserting each endpoint's policy | No unintended unlimited authenticated endpoint remains |
| F2.3 | Idempotency | Keep the `user.create` replay behaviour; add a test for the "stale key points at deleted resource" branch (`UsersController.cs:158-164`) and confirm it does not create a duplicate. | `tests/UserManagement.Api.Tests/Phase4/Idempotency*` | New xUnit case | Replay semantics unchanged and verified |
| F2.4 | Error handling | Verify `GlobalExceptionHandler` still maps domain exceptions to RFC 7807 after the above changes; no stack trace or credential in responses. | `SRC/UserManagement.Api/Middleware/GlobalExceptionHandler.cs` | Existing controller tests + a deliberate exception case | 500/400 responses remain ProblemDetails |
| F2.5 | Input validation | Confirm automatic model validation is active for all API DTOs; add boundary tests for oversized username/password and invalid role values. | `DTOs/Auth/AuthRequests.cs`, `DTOs/Users/UserUpsertRequest.cs` | Validator/controller tests | Invalid input → 400 before service calls |

**Phase 2 verification:** build + `dotnet test tests/UserManagement.Api.Tests/...` against the MongoDB replica set.

---

## Phase 3 – Database and data

**Goal:** make the persistence guarantees explicit and safe to operate.

| ID | Area | Concrete work | Files | Test | Exit criteria |
|---|---|---|---|---|---|
| F3.1 | Mongo auth (C-01) | Enable MongoDB authorisation, create a least-privilege application user, move credentials to the environment, bind Mongo to the internal network (remove public `27017` mapping for deployed stacks). | `docker-compose.yml`, `.env.example`, API connection configuration | Compose smoke test: unauthenticated connection fails, configured user succeeds | No anonymous Mongo access from outside the stack |
| F3.2 | Index enforcement | Keep `MongoIndexInitializer` required indexes; run `databaseConstraintTests` against a fresh database and verify the exact index names/partial filters. | `SRC/UserManagement.Api/Data/Mongo/MongoIndexInitializer.cs`, `tests/.../Data/DatabaseConstraintTests.cs` | Existing constraint tests + `listIndexes` assertion | Duplicate active email/phone/document rejected; deleted records can reuse values |
| F3.3 | Transactions | Verify soft delete and OCR confirm on a real replica set; verify the compensation path on standalone MongoDB is still reachable and correct. | `SRC/UserManagement.Api/Services/UserService.cs`, `OcrService.cs` | `Phase2DataIntegrityTests`, `Phase7` tests | No partial delete/quarantine state after failure |
| F3.4 | Deletion queue | Verify `pending_file_deletions` retry/backoff and reconciliation after a simulated Cloudinary failure. | `FileDeletionRetryService`, `FileReconciliationService` | `Phase6/FileDeletionRetryServiceTests`, `FileReconciliationServiceTests` | Queue drains without losing assets; orphans reported |
| F3.5 | Restore | Verify quarantine→restore for both image sides and that audit logs survive the cycle. | `UserService.RestoreAsync`, `IdentityDocumentService` | `BrowserRestoreTests`, `Phase2DataIntegrityTests` | Restored documents are readable with their original IDs |

**Phase 3 verification:** `docker compose up -d mongo mongo-init`, then full API and Web test suites with `MONGODB_TEST_URI` pointing at the replica set.

---

## Phase 4 – OCR accuracy

**Goal:** improve field extraction quality without inventing test data or changing the response schema.

| ID | Area | Concrete work | Files | Test | Exit criteria |
|---|---|---|---|---|---|
| F4.1 | Golden set | Confirm the ignored local golden set (`services/paddleocr/real/`, `testdata/`) is available to the engineer running accuracy work; never commit it. | `.gitignore`, local test data | `test_real_cccd.py` | Accuracy measured on real images, not synthetic-only |
| F4.2 | Preprocessing | Review the existing `experiment_*` and `measure_accuracy.py` results; keep only changes that measurably improve field-level accuracy. | `services/paddleocr/app/main.py`, `quality.py` | `test_phase4.py`, `test_real_cccd.py` | No regression in field accuracy or processing time |
| F4.3 | Geometry pairing | Keep `find_fields_geo` plus plain-text fallback; add cases for rotated/low-contrast cards where labels and values are far apart. | `services/paddleocr/app/main.py` | Python unit tests with synthetic geometry (no real personal data) | Field assignment remains correct on edge cases |
| F4.4 | Vietnamese normalisation | Review diacritic normalisation and 2-digit-year inference; ensure low-confidence inferences are still marked "cần kiểm tra". | `main.py` normalisation helpers, `OcrNormalizerTests` | `tests/UserManagement.Api.Tests/Ocr/OcrNormalizerTests.cs` | No silent correction of uncertain values |
| F4.5 | Confidence & quality | Ensure `app/quality.py` scores reach the API ProblemDetails and then the UI (F1.1). | `quality.py`, `PaddleOcrClientQualityTests`, `OcrImageQualityTests` | Existing Phase9 tests + new Web test | Blurry/partial images produce actionable messages |

**Phase 4 verification:** `python -m pytest test_phase4.py test_phase9.py test_real_cccd.py -q --tb=short` in `services/paddleocr`, plus the API Phase9 suite.

---

## Phase 5 – OCR performance

**Goal:** make timeout, queue and retry behaviour coherent under load.

| ID | Finding | Concrete work | Files | Test | Exit criteria |
|---|---|---|---|---|---|
| F5.1 | H-03 | Align `Ocr__TimeoutSeconds` with `OCR_QUEUE_TIMEOUT_SECONDS` (or lower the engine wait). Decide explicitly whether queued work is cancelled when the caller times out. | `SRC/UserManagement.Api/appsettings.json`, `OcrOptions.cs`, `docker-compose.yml`, `.env.example`, `services/paddleocr/app/main.py` | Fake-OCR-server timeout test + load test | API never reports timeout for a request the engine still executes |
| F5.2 | Retry semantics | Restrict `TransientHttpRetryHandler` to connection-level failures; do not blindly retry a POST that may be queued. | `SRC/UserManagement.Api/Http/TransientHttpRetryHandler.cs`, `Program.cs` | `Phase4ResilienceTests` | No duplicated OCR work on retry |
| F5.3 | Backpressure | Keep the bounded queue (`maxsize=2`) and 503 overload response; verify 503 is counted on both sides. | `services/paddleocr/app/main.py`, `ApiMetrics.cs` | `check_concurrency_load.py`, `Phase9/AlertingAndMetricsTests.cs` | Engine `overloaded` and API queue-rejection counters agree |
| F5.4 | Resources | Verify CPU thread pinning (`OCR_CPU_THREADS=4`), one worker, memory limit and health probes under sustained load. | `docker-compose.yml`, `Dockerfile`, `main.py` | `test_thread_affinity.py`, `measure_memory.py` | Stable RSS, responsive `/health/ready` under load |
| F5.5 | Temp cleanup | Verify expired `tmp/{scanId}/` assets are removed by `OcrCleanupService` and that no image is left after a 503. | `SRC/UserManagement.Api/Services/OcrCleanupService.cs`, `OcrService.cs` | `OcrCleanupServiceTests` | No orphaned temporary assets after failures |

**Phase 5 verification:** run the OCR service in Docker and execute the load/concurrency scripts; record actual numbers before claiming improvement.

---

## Phase 6 – Security

**Goal:** close the Critical risks and prevent regressions.

| ID | Finding | Concrete work | Files | Test | Exit criteria |
|---|---|---|---|---|---|
| F6.1 | C-01 | MongoDB authentication + network isolation (same as F3.1, tracked here for security sign-off). | Compose, env template, API config | Unauthenticated connection denied | Public host has no open Mongo port |
| F6.2 | C-02 | Login limiter active (same as F2.1, security sign-off). | AuthController, tests | 429 after budget | Verified by test |
| F6.3 | OCR exposure | Stop publishing port 8100 to the host in deployed Compose; keep API↔OCR on the internal network. | `docker-compose.yml` | Port scan from host | `/ocr/identity-document` unreachable externally |
| F6.4 | Secrets | Rotate the local Cloudinary credentials that exist in `appsettings.Development.local.json`; ensure no secret is committed. Keep using `.env`/user-secrets. | Local config only (not committed) | `git ls-files` + CI image secret scan | No credential in git history or image |
| F6.5 | Ownership | Re-run the full ownership matrix: user, document, OCR scan/history/confirm, image proxy, both roles. | API controllers, `AppControllerBase` | Controller + browser tests | Non-owner receives 404 everywhere; admin allowed |
| F6.6 | Logging hygiene | Grep for document numbers, image bytes, tokens in logs; keep the existing "no token / no recognized text" behaviour. | All services | Log assertion tests where feasible | No PII or credential in log statements |
| F6.7 | Container hardening | Keep non-root users, health checks, resource limits; review after any Dockerfile change. | Three Dockerfiles, Compose | CI image inspect | Non-root `USER` present in all images |

**Phase 6 verification:** security checklist run with tests; no findings marked closed without evidence.

---

## Phase 7 – Integration testing

**Goal:** one reproducible command set that proves the whole system works end to end.

| ID | Area | Concrete work | Test / command | Exit criteria |
|---|---|---|---|---|
| F7.1 | Environment | Start MongoDB replica set, API, Web and OCR in Docker with real `.env` secrets. | `docker compose up -d` | `/health/ready` green for API and OCR |
| F7.2 | .NET suites | Run API and Web test projects against the replica set, with Playwright browsers installed. | `dotnet test tests/UserManagement.Api.Tests/...` then `dotnet test tests/UserManagement.Web.Tests/...` | All tests pass or failures documented with root cause; none skipped silently |
| F7.3 | OCR suites | Run fast and engine Python suites; run real-CCCD accuracy only with local ignored images. | `python -m pytest ...` (see audit report §7) | Results recorded with actual counts |
| F7.4 | E2E scenarios | Login → CRUD → search/pagination → duplicate check → document upload → OCR scan → confirm → image view → soft delete → restore → file-storage admin (admin vs user). | Browser tests in `tests/UserManagement.Web.Tests/` | Every scenario passes against real services, no fake OCR in the final run |
| F7.5 | CI parity | Ensure local commands match CI: Linux+Windows build, API/Web tests, fast Python suite, Docker builds, `dotnet format`. | `.github/workflows/ci.yml` | Green CI on the branch containing the fixes |
| F7.6 | Evidence | Record commands, counts, environment and failures in a new phase report (not by editing old reports to claim success). | New `docs/PHASE-...-REPORT.md` only if requested | No test marked Passed unless it was actually run |

---

## Cross-phase rules (from the audit request)

- Read source before changing it; do not assume structure.
- No mass rewrite, no framework/architecture change without a technical reason.
- No removal of existing features; no fabricated data or fake test results.
- No hardcoded secrets, tokens or passwords; no CCCD/image/token values in logs.
- Do not change the API contract without synchronising Web, API and tests (F1.1 is the only planned contract change, and it is internal to `IUsersApiClient`).
- Never mark a test Passed without running it; never ignore a failing test.
- No automatic commit or push.

---

## Suggested execution order

1. **F1.1 (quality feedback)** and **F2.1/C-02 (login limiter)** first: highest user impact / Critical risk.
2. **F3.1/F6.1/F6.3 (Mongo + OCR exposure)** before any deployment.
3. **F1.2–F1.6**, then **F2.2–F2.5**.
4. **F5.1–F5.5** with real load evidence.
5. **F4.1–F4.5** with the golden set.
6. **F7.1–F7.6** as the final gate.
