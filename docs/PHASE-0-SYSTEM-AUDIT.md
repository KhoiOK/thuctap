# PHASE 0 — SYSTEM AUDIT

Repository: `KhoiOK/thuctap` — User Management + CCCD OCR
Audit date: 2026-12-02
Audit scope: `SRC/UserManagement.Api`, `SRC/UserManagement.Web`, `services/paddleocr`, `tests/`, `tools/`, `docs/`

This document records the **state of the system as found**, before any Phase 1+ change.
No fix described here has been applied yet — each item carries a severity, a root cause,
the exact file/line, the proposed fix and the acceptance criteria.

---

## 1. Architecture as found

### 1.1 Components

| Component | Tech | Path | Port |
|---|---|---|---|
| Backend API | ASP.NET Core 10 (net10.0) | `SRC/UserManagement.Api` | 5001 |
| Frontend MVC | ASP.NET Core 10 MVC + Razor + jQuery/Bootstrap | `SRC/UserManagement.Web` | 5002 |
| OCR microservice | Python 3.11 / FastAPI / PaddleOCR 3.2.0 | `services/paddleocr` | 8100 |
| Database | MongoDB (driver 3.14.1) | — | — |
| Object storage | Cloudinary (raw HTTP + SHA-1 signing, no vendor SDK) | — | — |

### 1.2 Data flow (OCR / Quick Create)

```
Browser
  └─ POST /Users/QuickCreate/OcrPreview   (Web MVC, multipart, antiforgery)
       └─ IUsersApiClient.PreviewOcrAsync
            └─ HTTP → API  POST /api/v1/users/ocr/preview   (multipart)
                 ├─ ImageValidator  (size → magic bytes → decode → max pixels)
                 ├─ OcrService.PreviewAsync
                 │    ├─ PaddleOcrClient.RecognizeAsync
                 │    │    └─ HTTP → OCR service POST /ocr/identity-document
                 │    │         ├─ preprocess_image (gray → CLAHE → resize → NLMeans → BGR)
                 │    │         ├─ _EngineWorker.predict  (pinned thread, bounded queue)
                 │    │         ├─ find_fields_geo (bounding-box geometry pairing)
                 │    │         └─ parse_mrz (ICAO 9303 check digit)
                 │    ├─ OcrFieldExtractor.Extract
                 │    └─ OcrNormalizer.Normalize
                 └─ JSON response → browser pre-fills the form
```

### 1.3 Collections

| Collection | Document | Soft delete | Notes |
|---|---|---|---|
| `users` | `UserDocument` | yes (`isDeleted` + `deletedAt`) | unique email/phone **partial** on `isDeleted=false` |
| `identityDocuments` | `IdentityDocumentDocument` | no (hard delete) | unique `(userId, documentType)`, unique `(documentType, documentNumber)` |
| `ocrExtractionResults` | `OcrExtractionResultDocument` | no | unique `scanId`, TTL-ish cleanup by `expiresAt` |

### 1.4 API endpoints as found

| Method | Route | Auth | Notes |
|---|---|---|---|
| GET | `/health` | **none** | pings MongoDB |
| GET | `/api/v1/users` | **none** | paged list |
| GET | `/api/v1/users/{id}` | **none** | |
| POST | `/api/v1/users` | **none** | |
| PUT | `/api/v1/users/{id}` | **none** | |
| DELETE | `/api/v1/users/{id}` | **none** | soft delete |
| GET | `/api/v1/users/{uid}/identity-documents` | **none** | |
| GET | `/api/v1/users/{uid}/identity-documents/{did}` | **none** | |
| POST | `/api/v1/users/{uid}/identity-documents` | **none** | multipart, 15 MB |
| PUT | `/api/v1/users/{uid}/identity-documents/{did}` | **none** | multipart, 15 MB |
| DELETE | `/api/v1/users/{uid}/identity-documents/{did}` | **none** | |
| GET | `/api/v1/users/{uid}/identity-documents/{did}/images/{side}` | **none** | streams CCCD image |
| POST | `/api/v1/users/{uid}/ocr/scan` | **none** | multipart |
| POST | `/api/v1/users/{uid}/ocr/confirm` | **none** | |
| POST | `/api/v1/users/ocr/preview` | **none** | no persistence |

Web MVC (server-rendered, antiforgery on all POST):

| Method | Route |
|---|---|
| GET | `/Users`, `/Users/Details/{id}`, `/Users/Create`, `/Users/Edit/{id}`, `/Users/QuickCreate` |
| POST | `/Users/Create`, `/Users/Edit/{id}`, `/Users/Delete/{id}`, `/Users/QuickCreate`, `/Users/QuickCreate/OcrPreview` |
| GET | `/Documents/Create` (nested under Users controller) |

---

## 2. Findings

Severity: **P0** = data loss / data leak / system compromise · **P1** = correctness, availability or
regression risk · **P2** = quality, maintainability · **P3** = cosmetic / documentation.

### P0-01 — The API has no authentication or authorization whatsoever

**Severity:** P0
**Files:** `SRC/UserManagement.Api/Program.cs` (no `AddAuthentication`/`AddAuthorization`),
`SRC/UserManagement.Api/Controllers/*.cs` (no `[Authorize]` attribute anywhere)
**Evidence:** a repository-wide search for `Authorize|AddAuthentication|AddAuthorization|UseAuthentication|JwtBearer`
across `SRC/**/*.cs` returns **zero** matches.

**Impact:** every endpoint is public. Anyone who can reach the API host can:

- read every user record (name, e-mail, phone, date of birth, address);
- read every CCCD image through `GET /api/v1/users/{uid}/identity-documents/{did}/images/front`
  — this endpoint was written to proxy an `authenticated`-type Cloudinary asset, so it is the
  **only** thing standing between the internet and the identity scans;
- delete any user, or any identity document;
- upload arbitrary images and consume the OCR engine (a free compute amplifier, see P1-05).

**Root cause:** the system was built as a demo; the API contract in `docs/API-Spec.md` never
defined an auth scheme, so none was implemented.

**Proposed fix (Phase 1):** introduce an admin/account authentication scheme on the API,
`[Authorize]` on every non-health endpoint, role-based authorization (Admin vs User), and a
matching login flow in the Web MVC layer. Because this changes the operating model, the demo
(`Demo`) and production (`Production`) behaviour must be documented separately and must not
be silently swapped.

**Acceptance:** an unauthenticated request to any `/api/v1/**` route returns 401/403; a normal
user cannot read another user's data; a user cannot elevate their own role.

---

### P0-02 — The CCCD image proxy has no access control of its own

**Severity:** P0
**File:** `SRC/UserManagement.Api/Controllers/IdentityDocumentsController.cs:105-146`
(`GetImage`), `SRC/UserManagement.Api/Services/IdentityDocumentService.cs:386-419` (`OpenImageAsync`)

**Finding:** `OpenImageAsync` checks only that the *user* exists and that the *document* belongs
to that user id in the URL. It never checks **who is asking**. Because the route is
`/api/v1/users/{userId}/...` and there is no identity on the request, any caller who can guess
or enumerate a `userId` + `documentId` can read the scan. The audit log records the event
(`LogImageAccess`) but does not gate it.

**Root cause:** same root cause as P0-01 — authorization was never a layer.

**Proposed fix:** the image endpoint must resolve the caller's principal and authorize against
the owning user id. With the ownership check in place the URL itself stops being a capability.

**Acceptance:** a user cannot fetch another user's document image; unauthorized access is logged
with the principal and rejected.

---

### P0-03 — `UserService.SoftDeleteAsync` can destroy dependent data with no way back

**Severity:** P0
**File:** `SRC/UserManagement.Api/Services/UserService.cs:209-280`

**Finding:** the soft delete touches three collections in this order:

1. `identityDocuments` → hard delete (the scan rows **and** their metadata are gone)
2. `ocrExtractionResults` → hard delete (the audit trail is gone)
3. `users` → soft delete (`isDeleted = true`)

On a **standalone** MongoDB (no replica set) `MongoTransactionRunner` cannot open a transaction —
`MongoTransactionRunner.cs:121-127` calls `action(null, ct)` and the three writes run
independently. If step 3 fails (network blip, validation, process crash) after steps 1 and 2
succeeded, the user row stays active but **all of its identity documents and OCR history are
irrecoverably gone**. The compensating strategy described in the code
(`UserService.cs:252-258`) only **logs a warning** — it does not restore anything:

```csharp
if (!userDeleted && (documentsDeleted || scansDeleted))
{
    _logger.LogWarning(
        "The soft-delete of user {UserId} could not be completed on a MongoDB deployment without transaction support. " +
        "The dependent documents were already removed - please verify the data of this user manually.",
        user.Id);
}
```

**Root cause:** the ordering makes the irreversible writes happen first. The spec text in
`promts.md` explicitly calls this out ("Không xóa dữ liệu liên quan trước khi xác nhận trạng thái User").

**Proposed fix (Phase 2):** invert the order — mark the user as "being deleted" **first**, then
delete the dependents, then finalize. If a dependent delete fails, the user row is still
readable and the operation is retryable. A standalone deployment additionally needs a
reconciliation job that finds users in the intermediate state.

**Acceptance:** an injected failure between step 2 and step 3 leaves no user without documents
and no lost data; the operation can be retried to completion.

**Resolution (Phase 2):** the order was inverted — the user is marked as deleted **first**, then
the dependents are **moved to a quarantine** (`deletedIdentityDocuments`, a byte-exact copy)
instead of being destroyed, then the OCR scans are removed. A real compensation
(`CompensateSoftDeleteAsync`) undoes a partial change on a deployment without transaction
support, and the restore path (`POST /api/v1/users/{id}/restore`) makes the whole operation
reversible. See `docs/PHASE-2-DATABASE.md` §2.

---

### P0-04 — Index creation failures are swallowed and the app serves traffic anyway

**Severity:** P0
**File:** `SRC/UserManagement.Api/Program.cs:195-209`

```csharp
catch (Exception ex)
{
    app.Logger.LogError(ex, "Could not create the MongoDB indexes. The application continues, but the uniqueness rules may not be enforced.");
}
```

**Finding:** if `UX_Users_Email` / `UX_Users_PhoneNumber` /
`UX_IdentityDocuments_Type_Number` fail to build (for example because duplicate data already
exists in the collection), the application **starts and accepts traffic**. The uniqueness rules
BR-01 / BR-02 / BR-11 then exist only in application code (a racy pre-check) and duplicate
e-mail addresses, phone numbers or document numbers can be persisted. The pre-check in
`UserService.CreateAsync:148-149` is a TOCTOU race: two concurrent creates both pass the
pre-check and both insert.

**Root cause:** "mandatory" and "optional" index creation are not distinguished.

**Proposed fix (Phase 2):** classify indexes as required vs optional. Required index failures
must fail the readiness probe (not necessarily the whole process — the operators need the
/health endpoint to diagnose it), and the duplicate-data precondition must be detected and
reported with a remediation script before the unique index can be created.

**Acceptance:** with a required index missing, readiness reports `not ready` and the deployment
platform refuses traffic; a duplicate-prevention test proves concurrent inserts cannot create
two users with the same e-mail.

**Resolution (Phase 2):** `IndexHealthReport` classifies the indexes as required vs optional, a
failed required index makes `/health/ready` answer 503, and the duplicate-key error (`11000`)
is handled explicitly with the remediation query documented in
`docs/PHASE-2-DATABASE.md` §8.1. See §5 of that document.

---

### P0-05 — `ImageSharp` 3.1.12 carries multiple known high-severity CVEs

**Severity:** P0
**File:** `SRC/UserManagement.Api/UserManagement.Api.csproj:12`,
`tools/SqlToMongoMigrator/SqlToMongoMigrator.csproj`

**Evidence (from `dotnet build`):**

```
warning NU1903: Package 'SixLabors.ImageSharp' 3.1.12 has a known high severity vulnerability,
  https://github.com/advisories/GHSA-j3p4-wp97-rph4
warning NU1903: ... GHSA-j9gm-c75j-xc9q
warning NU1903: ... GHSA-jjfr-hcj7-qf5w
warning NU1903: ... GHSA-v76p-62qx-wwq2
warning NU1902: ... GHSA-gwg2-r3hj-4w44
warning NU1902: ... GHSA-wmxv-xphr-5c9g
```

`ImageSharp` is the component that decodes every uploaded CCCD image — i.e. it is the
untrusted-input parser on the exact path that handles identity documents. A crafted image
triggering one of these advisories is processed server-side.

**Root cause:** the package was pinned and never upgraded; the license key was also never
supplied, so the Release build is currently blocked by the ImageSharp license check.

**Proposed fix:** upgrade to a patched `ImageSharp` version (3.2.0+ is already present in the
local NuGet cache and resolves the advisories), supply `SixLaborsLicenseKey` from configuration
in Release, and add a dependency audit step to CI.

**Resolution (Phase 1):** `ImageSharp` was removed entirely and replaced by **`SkiaSharp`
4.158.0** (MIT, zero advisories). There is no ImageSharp version that is simultaneously
CVE-free and license-free — 3.2.0+ enforces the license at `Release` build time and breaks
`dotnet publish` in the container. See `docs/PHASE-1-SECURITY.md` §9.1 for the migration and
the codec-behaviour comparison that justified SkiaSharp over StbImageSharp.

**Acceptance:** `dotnet list package --vulnerable --include-transitive` reports no known
vulnerable package; the Release build succeeds with the license configured.

---

### P1-01 — The solution file points at a directory that does not exist

**Severity:** P1
**File:** `UserManagement.slnx:3-13`

```xml
<Folder Name="/src/">
  <Project Path="src/UserManagement.Api/UserManagement.Api.csproj" />
```

The folder on disk is `SRC/` (upper case). On Windows the build succeeds because the
filesystem is case-insensitive. On **Linux** (the Docker build context and the Render
deployment) `dotnet build UserManagement.slnx` fails with `MSB3202` / file-not-found, because
`src/` ≠ `SRC/`.

**Root cause:** the repository was renamed from `src/` to `SRC/` at some point and the solution
file was not updated. Every other reference in the repo (`docs/`, `.gitignore` comments)
already uses `SRC/`.

**Proposed fix (Phase 8):** correct the paths in `UserManagement.slnx` to `SRC/...`. Also add a
Linux build to CI so the case-sensitivity regression cannot come back.

**Acceptance:** `dotnet build UserManagement.slnx` succeeds on `ubuntu-latest` in CI.

---

### P1-02 — `docs/SRS.md` still describes SQL Server + EF Core

**Severity:** P1
**File:** `docs/SRS.md:19,44-45,67,262,279,312,346`

**Finding:** the SRS is the specification of record. It still states
`Database | SQL Server`, `ORM | Entity Framework Core 10, Code-First, Migrations`,
`ConnectionStrings:Default | SQL Server`, and the ASCII architecture diagram shows
`+---- SQL Server`. The implementation has been on **MongoDB** since the migration documented in
`docs/MongoDB-Migration.md`.

**Root cause:** the SRS was not updated when the persistence layer was replaced.

**Proposed fix (Phase 8):** rewrite the affected SRS sections to describe MongoDB, the
repository abstraction, the transaction-capability probe and the compensating strategy.

**Acceptance:** no SRS section claims SQL Server or EF Core; a grep for `SQL Server|EF Core`
returns nothing outside the migration history.

---

### P1-03 — `MongoDbOptions.EnsureIndexesOnStartup` failure leaves duplicates possible (see P0-04) and the probe is not re-run

**Severity:** P1
**File:** `SRC/UserManagement.Api/Data/Mongo/MongoIndexInitializer.cs`

**Finding:** `InitializeAsync` calls `CreateOneAsync` for every index with no try/catch per
index. The first failure aborts the whole sequence, so a single broken index stops the rest
from being created — including the ones that were fine. There is also no way to tell, from
outside, which indexes exist.

**Root cause:** mandatory/optional distinction and per-index error handling are missing.

**Proposed fix:** wrap each index creation, classify, and expose the resulting index set on the
readiness endpoint.

**Resolution (Phase 2):** every index creation is wrapped individually, the outcome is
classified as required / optional, and the result is exposed through `IndexHealthReport` on
`/health/ready` (which answers 503 when a required index is missing). See
`docs/PHASE-2-DATABASE.md` §5.

---

### P1-04 — The OCR engine's queue depth is not configurable downward below the RAM budget

**Severity:** P1
**File:** `services/paddleocr/app/main.py:139-155`

**Finding:** `MAX_PENDING_REQUESTS` defaults to 2 and each queued request holds a **decoded
image** in RAM. With the tuned engine the idle RSS is ~646 MB and each in-flight scan adds a
decoded + preprocessed buffer. The bounded queue is correct, but the *default* of 2 plus one
in-flight request means up to 3 decoded images resident. The value is not documented anywhere
an operator would look, and there is no metric that exposes the current depth.

**Root cause:** the backpressure exists but is not observable.

**Proposed fix (Phase 3):** expose queue depth / in-flight count on the metrics endpoint and
document the RAM cost per queued request.

**Resolution (Phase 3):** the engine worker now exposes `queue_depth`, `in_flight` and
`queue_capacity`, and the `/metrics` endpoint reports them as gauges that are **read from the
engine at scrape time** (a copy would drift out of sync). The RAM cost per queued request
(~72 MB per side: the decoded grayscale plane + the CLAHE output + the denoised plane + the
BGR buffer) is documented in `docs/PHASE-3-OCR-OPTIMIZATION.md` §2.3, and the limit is set in
`.env.example`. See §7 of that document.

---

### P1-05 — There is no rate limiting anywhere

**Severity:** P1
**Files:** `SRC/UserManagement.Api/Program.cs` (no `AddRateLimiter`), `SRC/UserManagement.Web/Program.cs`

**Finding:** `promts.md` requires rate limiting for login, upload and OCR. Neither the API nor
the Web layer has any. Because the OCR endpoint is a multi-second CPU-bound operation on a
single pinned thread, an unauthenticated caller can saturate it and deny service to real users
(an amplification attack: one request holds a worker for ~5 seconds).

**Root cause:** never implemented.

**Proposed fix (Phase 1):** `AddRateLimiter` on the API with a fixed window per client IP and
per category (login / upload / OCR), and a stricter limit on the Web login endpoint.

---

### P1-06 — `AllowedHosts: "*"` and a CORS policy that allows credentials with a wildcard-capable shape

**Severity:** P1
**File:** `SRC/UserManagement.Api/appsettings.json` (`"AllowedHosts": "*"`), `Program.cs:78-92`

**Finding:** `AllowCredentials()` is combined with `WithOrigins(allowedOrigins)`. Today
`allowedOrigins` is a single explicit origin, so the combination is valid — but
`appsettings.json` ships the value, and a misconfiguration that sets `"*"` would throw at
runtime. More importantly `AllowedHosts: "*"` disables host-header filtering, which enables
cache-poisoning style host header injection against password-reset style endpoints (none exist
today, but the setting is the wrong default).

**Root cause:** defaults chosen for convenience, never tightened for production.

**Proposed fix:** make `AllowedHosts` environment-specific and refuse to start in Production
with a wildcard `AllowedHosts` or a wildcard CORS origin.

---

### P1-07 — The OCR microservice's readiness cannot be distinguished from liveness

**Severity:** P1
**File:** `services/paddleocr/app/main.py:1297-1308` (`/health`)

**Finding:** a single `/health` returns `status: "ok"` and a `modelsLoaded` **boolean**. The
endpoint is `async`, so it answers on the event loop (~14 ms) even while a scan is running —
good — but a container orchestrator that only looks at the HTTP status code will route traffic
to an instance whose model is still loading (the first request then waits ~11 s for the model
load).

**Root cause:** liveness and readiness were never separated.

**Proposed fix (Phase 3):** add `/health/live` (process is up) and `/health/ready` (model
loaded, engine thread alive, queue not saturated), and make the container healthcheck use
`/health/ready`.

**Resolution (Phase 3):** the probes are separated — `/health/live` always answers 200 (the
process can answer), `/health/ready` answers **503 until the model is loaded and the engine
thread is alive**, and `/health/model` reports the diagnostic state without gating. The
`HEALTHCHECK` of the Dockerfile now asks `/health/ready`. On the .NET side,
`PaddleOcrClient.IsHealthyAsync()` asks the readiness probe, and `/health/ready` of the API
reports the state of the OCR service (without gating on it — the OCR is an optional
feature). See §6 of `docs/PHASE-3-OCR-OPTIMIZATION.md`.

---

### P1-08 — Cloudinary deletion failures are logged but never retried

**Severity:** P1
**Files:** `SRC/UserManagement.Api/Services/UserService.cs:262-278`,
`SRC/UserManagement.Api/Services/IdentityDocumentService.cs:517-534`,
`SRC/UserManagement.Api/Ocr/OcrCleanupService.cs`

**Finding:** the OCR cleanup job correctly keeps a record alive when its asset delete fails
(`OcrCleanupService.cs:118-122`) — good — but the **other** two paths do not:

- `IdentityDocumentService.DeleteAsync` deletes the DB row first, then deletes the asset
  best-effort. A failed Cloudinary call leaves a permanent CCCD copy on the CDN that no
  database row points at any more → an orphaned PII copy that nothing will ever clean up.
- `UserService.SoftDeleteAsync` has the same shape.

**Root cause:** "best-effort cleanup" was implemented without a durable retry queue, and the
orphaned assets are not discoverable (there is no reconciliation job).

**Proposed fix (Phase 6):** record the pending deletions in MongoDB (a small `pendingFileDeletions`
collection) and drain it from a background job, exactly like the OCR cleanup job already does.

**Acceptance:** a Cloudinary outage during a delete leaves a durable retry record; after the
outage the asset is removed; a reconciliation report lists orphans.

**Resolution (Phase 6):** ✅ **Closed.** The durable queue is in place:

* the new `pendingFileDeletions` collection holds one record per asset whose deletion
  has not been completed. The record is written **before** the delete is attempted, so
  a crash, a restart or an outage can never lose the obligation. The unique index on
  the public id makes the queue idempotent;
* `FileDeletionService` is the single path every delete goes through —
  `IdentityDocumentService.DeleteAsync`, `UserService.SoftDeleteAsync`, the upload
  compensation of `IdentityDocumentService` / `OcrService` and the OCR cleanup job.
  A failed delete is a queued obligation, not a swallowed exception;
* `FileDeletionRetryService` is a background job that drains the queue every 5
  minutes. A record that exhausts its attempts is **abandoned** (not deleted) so that
  it stays visible in the report;
* `FileReconciliationService` produces the report: it lists the assets of the CDN
  folder that no live record references, plus the pending and the abandoned
  deletions. An asset that a live record references is **never** reported as an
  orphan, and the report never deletes anything;
* `GET /api/v1/admin/file-storage/reconciliation` exposes the report to an
  administrator, `GET /api/v1/admin/file-storage/queue-status` the cheap counters.

See `docs/PHASE-6-FILE-STORAGE.md` §3.

---

### P1-09 — `docs/` contains a large body of un-verified, partly contradictory documentation

**Severity:** P1
**Files:** `docs/SRS.md`, `docs/SRS-Goc-Doi-Chieu.md`, `docs/NOTES-Goc.md` (in repo root as `NOTES.md`),
`docs/API-Spec.md`, `docs/OCR-Cloudinary-Spec.md`, `docs/Database-Design.md`, `docs/UI-Spec.md`

**Finding:** the specification set has drifted. `docs/SRS.md` describes SQL Server (P1-02).
The root `NOTES.md` is 1696 lines of working notes. `docs/API-Spec.md` and the actual
controller routes were cross-checked and do agree, but several documents describe behaviour
that no longer exists (for example the OCR service's original unbounded queue).

**Root cause:** documentation was written once and never re-baselined after the MongoDB
migration, the OCR service rewrite and the Cloudinary switch.

**Proposed fix (Phase 8):** re-baseline the docs against the source, mark each document with a
`Last verified against: <commit>` header, and move working notes out of the repository root.

---

### P1-10 — The OCR preprocessing denoise is the single most expensive non-model step and is applied to a fixed 1600 px height

**Severity:** P1
**File:** `services/paddleocr/app/main.py:407-424`

**Finding:** `fastNlMeansDenoising(enhanced, None, 10, 7, 15)` costs ~265 ms per side and is
applied **after** the resize to height 1600. The comment in the code records that the denoise
must not be removed (accuracy drops), and that the search window was reduced 21 → 15 with no
accuracy loss on the golden set. The remaining cost is inherent to the filter, but the resize
threshold (1600) is a magic number that has not been swept against the golden set.

**Root cause:** the resize threshold was never benchmarked the way the denoise window was.

**Proposed fix (Phase 3):** sweep the resize threshold on the golden set and record the
accuracy/latency curve, exactly as `experiment_preprocessing.py` already does for the filters.

**Resolution (Phase 3, deferred):** the threshold was **left at 1600 px on purpose**. The
denoise cost is proportional to the pixel count, so lowering the threshold would trade
accuracy for speed — and `promts.md` explicitly forbids reducing the resolution without a
measured justification. The sweep is carried to the follow-up list in
`docs/PHASE-3-OCR-OPTIMIZATION.md` §13.

---

### P2-01 — `UserRepository.BuildKeywordFilter` cannot use any index

**Severity:** P2
**File:** `SRC/UserManagement.Api/Data/Mongo/Repositories/UserRepository.cs:157-181`

**Finding:** the keyword search is a case-insensitive regex over `fullNameSearch`, `email` and
`phoneNumber` with an `$or`. None of the three can use a b-tree index for a non-anchored
regex, so the search is a **collection scan** (plus the `$in` on the phone candidates, which
can use an index). `IX_Users_FullName` and `IX_Users_Email_Active` therefore only serve the
sort, not the search.

**Root cause:** the EF Core version relied on a case-insensitive SQL collation; the MongoDB
port kept the same semantics and inherited the same limitation.

**Proposed fix (Phase 2):** store a normalized `keywordSearch` token array (already-tokenized
lowercase, diacritic-free) and query it with an exact-match `$all`/`$in`, which is indexable.
Keep the regex path as a fallback for partial-word search.

**Resolution (Phase 2, partial):** the keyword is now **tokenized** and every token must match
somewhere in the record, in any order and possibly in a different field — the search behaves
the way a user expects. The regex path is kept (it is the fallback for a partial-word search),
so the collection scan remains: the token-array index is carried to the Phase 9 roadmap. The
list query also gained a **projection**, so the scan transfers only the fields the list view
needs. See `docs/PHASE-2-DATABASE.md` §6.

---

### P2-02 — `CountByUsersAsync` is called on every list page and issues an extra aggregation

**Severity:** P2
**File:** `SRC/UserManagement.Api/Services/UserService.cs:64-66`

The document count per row is fetched with one aggregation — correct, and already better than
the EF Core JOIN+GROUP BY. But it runs on **every** list request even when no row has a
document. A projection of the count is cheap at 10–100 rows, so this is low impact; it is
recorded for completeness rather than as a required change.

---

### P2-03 — `IdentityDocumentService.OpenImageAsync` downloads the whole image into memory to serve it

**Severity:** P2
**File:** `SRC/UserManagement.Api/Services/IdentityDocumentService.cs:401-419`,
`SRC/UserManagement.Api/FileStorage/CloudinaryStorage.cs:314-336`

**Finding:** `DownloadAsync` returns a `Stream` from `ReadAsStreamAsync` — but the underlying
`HttpClient` buffers the response by default, so the full image sits in memory. The image is
then handed to `File(result.Stream, ...)`, which streams it out. This is acceptable at 5 MB but
means N concurrent image views hold N × 5 MB.

**Root cause:** the Cloudinary client is a hand-rolled raw HTTP client with no explicit
`HttpCompletionOption.ResponseHeadersRead`.

**Proposed fix (Phase 6):** use `ResponseHeadersRead` so the body is streamed rather than
buffered.

**Resolution (Phase 4):** ✅ **Closed.** `DownloadAsync` now uses
`HttpCompletionOption.ResponseHeadersRead`, so the body is streamed instead of being
buffered by the handler. On top of that:

* the declared `Content-Length` is checked **before** the body is read, so an oversized
  asset is refused without downloading it;
* the copy itself is bounded by `Cloudinary:MaxDownloadBytes` (10 MB by default), so a
  response that lies about its length — or a chunked one that never ends — is cut off
  instead of filling the RAM.

The **upload** path got the same treatment in Phase 4: `ImageValidator` now probes the
dimensions from the **binary header** (the PNG IHDR chunk, the JPEG SOF marker) and
rejects an oversized image **before** SkiaSharp decodes it, so a decompression bomb can
no longer make the decoder allocate gigabytes. See `docs/PHASE-4-BACKEND.md` §2.4.

---

### P2-04 — `OcrCleanupService` retries only hourly and only for OCR temp assets

**Severity:** P2
**File:** `SRC/UserManagement.Api/Ocr/OcrCleanupService.cs:10`

`private static readonly TimeSpan Interval = TimeSpan.FromHours(1);` — hard-coded, not
configurable. A file orphaned by P1-08 has no cleanup path at all.

**Resolution (Phase 6):** ✅ **Closed.** Both halves of the finding are addressed:

* the interval is a **setting** now — `Cloudinary:CleanupInterval` (default 1 h). A
  deployment that stores the temporary images in another region, or that has to
  satisfy a shorter retention, no longer has to change the code and rebuild the
  image;
* the "only for OCR temp assets" half is gone: the OCR cleanup job now deletes through
  the **durable queue** (`FileDeletionService`), and every other delete path of the
  application — the identity document delete, the soft delete, the upload
  compensation — uses the same queue. The retry job
  (`FileDeletionRetryService`) therefore cleans up **every** kind of orphaned asset,
  not only the temporary OCR ones.

See `docs/PHASE-6-FILE-STORAGE.md` §3.5, §3.6.

---

### P2-05 — Dead and duplicated code

**Severity:** P2
**Files:**
- `SRC/UserManagement.Api/Entities/User.cs` vs `SRC/UserManagement.Api/Data/Mongo/Documents/UserDocument.cs`
  — two parallel type hierarchies kept in sync by `MongoMappings`;
- `SRC/UserManagement.Api/Services/IdentityDocumentService.cs:570-578` —
  `ValidateMetadataPublic` / `MapToDtoPublic` are `internal` shims that exist only because
  `OcrService` could not call `internal` members; the real fix is one shared internal static
  helper class;
- `SRC/UserManagement.Api/Services/UserService.cs` — `using System.Text.RegularExpressions;`
  and `using UserManagement.Api.FileStorage;` are unused;
- `SRC/UserManagement.Web/Services/ApiClient.cs` — a marker interface whose doc comment says
  "implemented in Phase 5", which is now; `IUsersApiClient` is the real client;
- `SRC/UserManagement.Api/Program.cs:167` — `options.ValueLengthLimit = int.MaxValue;`
  disables a Kestrel protection.

**Proposed fix:** consolidate the document/entity mapping, remove the unused usings and the
`int.MaxValue` value-length override, and fold `ApiClient` into `UsersApiClient`.

**Resolution (Phase 4, partial):** the `internal` shims `ValidateMetadataPublic` /
`MapToDtoPublic` are gone — the two members they wrapped are now `internal` and the
OCR service calls them directly — and the unused `using System.Text.RegularExpressions;`
of `UserService.cs` is removed. The parallel `Entity` / `Document` type hierarchies
remain **by design**: the mapping between them lives in one place (`MongoMappings`), and
collapsing them would couple the domain model to the persistence model for no
measurable gain. The `int.MaxValue` value-length override is deliberate: the request
body is bounded by the multipart limit instead.

---

### P2-06 — The OCR microservice has no structured logging, no correlation ID and no metrics

**Severity:** P2
**File:** `services/paddleocr/app/main.py`

**Finding:** the service logs with `logging` (`logger.warning("OCR overloaded: %s", exc)`) and
returns `stageTimingsMs` per request, but there is no request ID, no duration histogram and no
queue-depth metric. The `.NET` side has a `traceId` in ProblemDetails, but the OCR hop has none,
so a slow scan cannot be correlated across the two services.

**Root cause:** the two services were built separately and never agreed on a trace context.

**Proposed fix (Phase 8):** propagate `X-Request-Id` from the API to the OCR service, log it
with every line, and expose a `/metrics` endpoint (Prometheus text format) with request
duration, stage durations, queue depth and error rate.

**Resolution (Phase 3, partial):** the `/metrics` endpoint now exists and exposes the request
duration, the stage durations, the queue depth, the in-flight count, the engine state, the
upload sizes and the error rate (`services/paddleocr/app/metrics.py`). The **trace context is
not yet propagated** — that part stays with Phase 8, which owns the observability stack. See
§7 of `docs/PHASE-3-OCR-OPTIMIZATION.md`.

**Resolution (Phase 4):** ✅ **Closed.** The trace context is now propagated **end to end**:

* the API has a `CorrelationIdMiddleware` that gives every request an id (taken from the
  `X-Request-Id` header when it is valid, generated otherwise), puts it into
  `HttpContext.TraceIdentifier`, into the response header and into the logging scope;
* a `CorrelationIdPropagationHandler` copies that id into every outbound call, so the OCR
  hop and the Cloudinary hop carry it;
* the OCR service accepts the same header, validates it with the same rules and echoes it
  back in **every** response.

So a slow scan can now be correlated across the two services. See §2.1 of
`docs/PHASE-4-BACKEND.md`.

---

### P2-07 — No CI/CD pipeline exists

**Severity:** P2
**Directory:** `.github/` — **does not exist**

**Finding:** there is no GitHub Actions workflow, so nothing runs on push or pull request. The
spec requires restore → build → test (.NET) → install Python deps → test (Python) → Docker
build → format/dependency check.

**Proposed fix (Phase 8):** add `.github/workflows/ci.yml` implementing exactly that matrix.

---

### P2-08 — The OCR Dockerfile has no multi-stage build and no resource limits

**Severity:** P2
**File:** `services/paddleocr/Dockerfile`

**Finding:** the image is single-stage, so the build toolchain and the pip cache stay in the
final image. The model bake step is already there (good — it makes the container start offline),
but there are no `mem_limit` / `cpus` hints and no documented `--workers`/thread relationship
beyond `--workers 1`.

**Proposed fix (Phase 8):** multi-stage build, non-root user, explicit resource guidance, and
`HEALTHCHECK` pointed at `/health/ready`.

---

### P2-09 — The Python service has no pinned, hash-checked dependency set

**Severity:** P2
**File:** `services/paddleocr/requirements.txt`

**Finding:** the requirements are version-pinned (good) but there is no lock file, no hashes and
no separate dev-requirements file for pytest.

**Proposed fix (Phase 8):** keep `requirements.txt` as the runtime pin, add
`requirements-dev.txt`, and add a pip audit step.

---

### P2-10 — `promts.md` and the OCR experiment scripts are committed as working files

**Severity:** P2
**Files:** `promts.md` (repo root), `services/paddleocr/experiment_*.py` (12 files),
`services/paddleocr/measure_*.py`, `services/paddleocr/rt-*.json`, `pp-*.json`

**Finding:** the experiment scripts are valuable — they are the reproducible evidence for the
performance work — but they sit in the service folder next to production code, and their result
JSON files are mixed in with the source. `promts.md` is a task specification, not a source file.

**Proposed fix (Phase 8):** move the benchmark scripts to `tests/benchmarks/` (which the spec
already asks for) and keep the service folder to production code only.

---

### P3-01 — The frontend ships unminified Bootstrap/jQuery alongside the minified variants

**Severity:** P3
**Directory:** `SRC/UserManagement.Web/wwwroot/lib/`

`bootstrap.css` (281 KB) sits next to `bootstrap.min.css` (233 KB); `jquery.js` (285 KB) next to
`jquery.min.js` (88 KB); the same for bootstrap-grid / bootstrap-reboot / bootstrap-utilities.
Only the `.min` variants are needed at runtime, but every non-minified variant is downloadable.
`app.css` is 92 KB next to `app.src.css` (33 KB) — the compiled output is committed, which is
correct, but the source map situation is undocumented.

**Proposed fix (Phase 5):** keep only the variants the views reference, and verify the rendered
page does not request both.

**Resolution (Phase 5):** ✅ **Closed.** The `wwwroot/lib/` folder was reduced to the **four**
files that the Razor views actually reference:

```
lib/jquery/dist/jquery.min.js
lib/jquery-validation/dist/jquery.validate.min.js
lib/jquery-validation/dist/additional-methods.min.js
lib/jquery-validation-unobtrusive/dist/jquery.validate.unobtrusive.min.js
```

**56 unreferenced files (≈ 9.2 MB) were deleted**: the whole `lib/bootstrap/` tree (the
unminified CSS and JS, the `.min` siblings, the `bootstrap-grid` / `bootstrap-reboot` /
`bootstrap-utilities` variants and their source maps), the unminified `jquery.js` /
`jquery.slim.js`, the `.map` source maps and the unminified sources of the vendored
libraries. A grep over `Views/**/*.cshtml` confirms that **no view requests a removed file**.

`app.css` and `app.src.css` are both kept on purpose: `app.src.css` is the **source** of the
design-token layer and `app.css` is its **compiled output** that the layout links. The
`npm run build:css` step that compiles the source into the output is documented in
`docs/PHASE-5-FRONTEND-UX.md` §2.7 so the pair cannot drift apart.

The cleanup is locked down by `tests/UserManagement.Web.Tests/AssetHygieneTests.cs`, which
fails if a removed file comes back, if a view links to an asset that does not exist, if a view
links to a non-minified library, or if a token of the source CSS is missing from the compiled
output.

---

### P3-02 — The layout of the CSS/JS is not consistent and there is no design-token layer

**Severity:** P3
**Files:** `SRC/UserManagement.Web/wwwroot/css/app.src.css`, `wwwroot/js/site.js`,
`wwwroot/js/ocr.js`, `wwwroot/js/quick-create-user.js`

The OCR UI lives in two places (`ocr.js` and `quick-create-user.js`) with overlapping
responsibilities. There is no shared component layer, so the same spinner, the same toast and
the same empty-state markup are re-implemented per screen.

**Proposed fix (Phase 5):** extract a small `ui.js` with `toast`, `spinner`, `emptyState` and
`confirmDialog` helpers and use them everywhere.

**Resolution (Phase 5):** ✅ **Closed.** The shared layer is in place and the duplication is
removed.

**1. The design-token layer already existed and was completed.** `app.src.css` declares the
tokens of the whole system — the palette (`--um-primary`, `--um-surface`, `--um-text-primary`,
`--um-success`, `--um-error`, …), the radii (`--um-radius-sm` … `--um-radius-xl`), the easing
(`--um-ease-spring`) and the durations (`--um-duration-fast` … `--um-duration-slow`) — in a
`:root` block and in a `.dark` block, so the light and the dark theme share the same names. A
component layer sits on top of it: the `.card`, `.btn`, `.badge`, `.field-*`, `.ocr-*` and
`.page-*` families are defined **once** in the token file and consumed by every view, instead
of each screen re-declaring its own spacing and colors.

**2. The OCR duplication was extracted into `wwwroot/js/ocr-shared.js`.** The two OCR flows
(`ocr.js` for the identity document form, `quick-create-user.js` for the quick create modal)
shared the confidence thresholds, the badge markup, the date/gender normalization and the
value propagation — but each of them had its **own copy** of the code. They now consume a
single module (`window.OcrShared`) that owns:

| Helper | Purpose |
|---|---|
| `MIN_CONFIDENCE` / `HIGH_CONFIDENCE` | the thresholds, matching the server (`Ocr:MinConfidence` / `Ocr:HighConfidence`) |
| `kindOf` / `badgeHtml` | the confidence badge of a field |
| `toIsoDate` / `toGender` | the normalization of a date / gender for the inputs |
| `applyValue` | fills an input and notifies the validation |
| `renderFieldItems` / `renderWarnings` / `renderPanel` / `renderEmptyPanel` | the markup of the result panel |
| `hasFile` / `isPassport` | the state of the upload |

The result panel was the biggest duplication — two near-identical blocks of ~25 lines of string
concatenation each. It is now rendered by a **single** `renderPanel()` call, and the two flows
only differ by their title, their subtitle and their field labels. The dead `escapeHtml`
wrappers that were left over in both files were removed as well.

**3. The toast and the confirm dialog were already shared** through `site.js`, which exposes
`window.Toast`, `window.ConfirmDelete`, `window.Lightbox`, `window.Theme`, `window.debounce`
and `window.escapeHtml`. The OCR flows were the last screens that still called a **local**
copy of the toast; they now call the shared `window.Toast`.

The **page scripts** were split by responsibility so that no file mixes concerns:

| Script | Responsibility |
|---|---|
| `site.js` | theme, sidebar, toast, confirm modal, lightbox, form lock, field validation |
| `ocr-shared.js` | the helpers both OCR flows share |
| `ocr-progress.js` | the indeterminate progress panel with its steps |
| `ocr.js` | the OCR of the identity document form |
| `quick-create-user.js` | the OCR of the quick create modal |
| `live-search.js` | the debounced live search of the user list |
| `duplicate-check.js` | the pre-submit duplicate check of the forms |

`site.js` was kept as the single entry point for the cross-cutting widgets (the theme, the
sidebar, the toast) because they are needed on **every** page, while the OCR and the search
scripts are loaded **only** by the views that need them.

---

## 3. Prioritised plan

| Order | Phase | Findings addressed | Risk to data |
|---|---|---|---|
| 1 | 1 — Security | P0-01, P0-02, P1-05, P1-06, P0-05 | None (additive) |
| 2 | 2 — Database | P0-03, P0-04, P1-03, P2-01 | **High** — changes write ordering |
| 3 | 3 — OCR | P1-04, P1-07, P1-10 | Low — measured before/after |
| 4 | 6 — File storage | P1-08, P2-03, P2-04 | Medium — new collection |
| 5 | 4 — Backend | P2-05, P2-06 | Low |
| 6 | 5 — Frontend | P3-01, P3-02 | Low |
| 7 | 7 — Testing | all | None |
| 8 | 8 — DevOps | P1-01, P1-02, P1-09, P2-07, P2-08, P2-09, P2-10 | Low |
| 9 | 9 — Features | — | Low |
| 10 | 10 — Final | — | None |

### Dependencies between phases

- **Phase 1 must precede Phase 7.** Writing the "user cannot access another user's data" test
  before authentication exists would produce a vacuous test.
- **Phase 2 must precede Phase 7's data-integrity tests** for the same reason.
- **Phase 3 must precede Phase 7's load tests** — otherwise the load test measures the
  un-optimized engine.
- **Phase 8's CI must come after Phases 1 and 2**, otherwise the first pipeline run is red for
  reasons unrelated to CI.

### Changes with data-loss risk

1. **P0-03 soft-delete reordering** — changes the write order of three collections. Requires a
   backup of the `users`, `identityDocuments` and `ocrExtractionResults` collections before
   deployment and a documented rollback.
2. **P0-04 required-index gating** — if duplicates already exist in production, creating the
   unique index will fail and the app will refuse traffic. A duplicate-detection script and a
   remediation path are mandatory **before** enabling the gate.
3. **Phase 2 keyword-search index change** — adds a new field to `UserDocument`. Needs a
   backfill job over the existing users, and the backfill must be idempotent.

### Files expected to change

```
SRC/UserManagement.Api/Program.cs                        # auth, rate limit, CORS, readiness
SRC/UserManagement.Api/Controllers/UsersController.cs      # [Authorize], admin-only
SRC/UserManagement.Api/Controllers/IdentityDocumentsController.cs  # ownership checks
SRC/UserManagement.Api/Controllers/IdentityDocumentsOcr*.cs
SRC/UserManagement.Api/Middleware/GlobalExceptionHandler.cs # 401/403 mapping
SRC/UserManagement.Api/Data/Mongo/MongoIndexInitializer.cs  # required vs optional
SRC/UserManagement.Api/Data/Mongo/MongoTransactionRunner.cs
SRC/UserManagement.Api/Data/Mongo/Repositories/UserRepository.cs
SRC/UserManagement.Api/Services/UserService.cs            # soft-delete ordering
SRC/UserManagement.Api/Ocr/OcrOptions.cs, OcrCleanupService.cs
SRC/UserManagement.Api/FileStorage/CloudinaryStorage.cs   # ResponseHeadersRead
SRC/UserManagement.Web/Program.cs                         # auth cookie, rate limit
SRC/UserManagement.Web/Controllers/UsersController.cs
SRC/UserManagement.Web/Services/UsersApiClient.cs         # forward auth header
services/paddleocr/app/main.py                            # /health/live, /health/ready, /metrics
services/paddleocr/Dockerfile                             # multi-stage, healthcheck
services/paddleocr/requirements.txt
tests/UserManagement.Api.Tests/**                          # new auth/integrity tests
tests/UserManagement.Web.Tests/**                          # new auth/E2E tests
tests/benchmarks/**                                        # moved benchmark scripts
UserManagement.slnx                                        # SRC/ case fix
.github/workflows/ci.yml                                   # new
docs/SRS.md, docs/*.md                                     # re-baselined
```

---

## 4. Baseline measurements captured during the audit

Recorded so that every later phase can be compared against a number, not a claim.

### 4.1 Build

```
dotnet build UserManagement.slnx   →  0 Error(s), 47 Warning(s), 14.0 s
```

The 47 warnings are 42 NuGet advisories (see P0-05) and 5 nullable/style warnings in the test
projects.

### 4.2 OCR engine (from `docs/OCR-Performance-Benchmark.md` and the Phase-3 experiments)

| Metric | Baseline | Tuned (`mkldnn_cache_capacity=1`, `cpu_threads=4`) |
|---|---|---|
| Idle RSS after model load | ~791 MB | ~646 MB (−18 %) |
| RSS after first prediction | ~968 MB (peak) | ~800 MB |
| Two-sided scan latency p50 | 9 327 ms | 5 474 ms (−41 %) |
| `/health` latency during a scan | ~500 ms | ~14 ms |
| Golden-set field accuracy | 16/17 (94.1 %) | 16/17 (94.1 %) — unchanged |

### 4.3 Known-good behaviours verified during the audit (regression baseline)

- `dotnet build` succeeds → 0 errors.
- The solution **builds** but would **fail on Linux** because of P1-01.
- No authentication code exists anywhere in `SRC/`.
- No rate limiter is registered in either app.
- `MongoIndexInitializer` has no per-index error handling.
- The OCR service has one `/health` endpoint, `async`, reporting a boolean `modelsLoaded`.

---

## 5. Acceptance criteria for the whole programme

The upgrade is accepted when **all** of the following hold, each backed by a test run:

1. No `/api/v1/**` endpoint is reachable without authentication.
2. A user cannot read, modify or delete another user's data or images.
3. A failed soft-delete leaves the database consistent and the operation retryable.
4. The application refuses readiness when a required index is missing.
5. `dotnet list package --vulnerable` reports nothing.
6. `dotnet build` succeeds on **Linux** in CI.
7. OCR latency and RAM are at or below the Phase-3 tuned baseline, with accuracy unchanged at 16/17.
8. The OCR service answers `/health/ready` with 503 while the model is still loading.
9. A Cloudinary outage during a delete leaves a durable retry record, and the asset is removed
   after the outage ends.
10. Every unit, integration and OCR test in the repository passes.
