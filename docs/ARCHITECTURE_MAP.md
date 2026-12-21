# Architecture Map – User Management System

**Scope:** `SRC/UserManagement.Web`, `SRC/UserManagement.Api`, `services/paddleocr`, MongoDB, Cloudinary/local file storage, Docker Compose, monitoring, tests and CI.
**Basis:** source read on 2026-12-21. This document describes the code as it exists, including the discrepancies recorded in `docs/MASTER_AUDIT_REPORT.md`.

---

## 1. System architecture

```mermaid
flowchart LR
    Browser["Operator browser\n(Razor + Tailwind + JS)"]

    subgraph WebTier["Web tier – SRC/UserManagement.Web (net10.0 MVC)"]
        MVC["Controllers\nAccount / Users / Documents / FileStorageAdmin"]
        Services["Services\nAuthApiClient, UsersApiClient, WebSession"]
        Views["Razor Views + wwwroot/js + css"]
    end

    subgraph ApiTier["API tier – SRC/UserManagement.Api (net10.0 Web API)"]
        Ctrl["Controllers api/v1/*\nAuth, Users, IdentityDocuments, OCR, Admin"]
        AppSvc["Services\nAuthService, UserService, OcrService,\nRetentionService, FileDeletionService"]
        Data["Data/Mongo\nMongoDbContext, repositories,\nMongoIndexInitializer, transaction runner"]
        Store["File storage\nCloudinary (default) / LocalFileStorage"]
        Middleware["Middleware\nJWT handler, authorization,\nrate limiter, metrics, exception handler"]
    end

    subgraph OcrTier["OCR tier – services/paddleocr (FastAPI, Python 3.11)"]
        Http["FastAPI endpoints\n/health/*, /metrics, /ocr/identity-document"]
        Guard["upload_guard.py\nmax bytes / max pixels / magic bytes"]
        Worker["_EngineWorker (single thread)\nbounded queue maxsize=2, 120s wait"]
        Engine["PaddleOCR inference\nCPU threads=4, quality.py, MRZ parser"]
    end

    Mongo[("MongoDB 7\nreplica set rs0\nusers, documents, OCR results,\naudit logs, quarantine,\nrefresh tokens, deletion queue")]
    Cloud["Cloudinary\nauthenticated assets\ntmp/{scanId} -> identity-documents/..."]
    Monitor["Prometheus + Alertmanager + Grafana\n(optional compose overlay)"]

    Browser -->|HTTPS form/JSON| MVC
    MVC --> Services
    MVC --> Views
    Services -->|Bearer token in Authorization header| Middleware
    Middleware --> Ctrl
    Ctrl --> AppSvc
    AppSvc --> Data
    Data --> Mongo
    AppSvc --> Store
    Store --> Cloud
    AppSvc -->|HTTP multipart| Http
    Http --> Guard
    Guard --> Worker
    Worker --> Engine
    Http -.->|/metrics| Monitor
    Middleware -.->|/metrics| Monitor
```

**Topology notes from `docker-compose.yml`:**
- `mongo`: single-node replica set `rs0`, `--bind_ip_all`, host port `27017`, no authentication configured (finding C-01).
- `paddleocr`: host port `8100`, `OCR_CPU_THREADS=4`, `OCR_MAX_PENDING_REQUESTS=2`, `OCR_QUEUE_TIMEOUT_SECONDS=120`, `OCR_MAX_UPLOAD_BYTES=10485760`, `OCR_MAX_PIXELS=40000000`, 1500 MB / 4 CPU limit.
- `api`: host port `5001`, `ASPNETCORE_ENVIRONMENT=Production`, internal `MONGODB_URI`, `Ocr__BaseUrl=http://paddleocr:8100`, secrets from `.env`.
- `web`: host port `10000`, `Api__BaseUrl=http://api:5001`, depends on API health.
- All three App containers run as non-root; Prometheus/Grafana are a separate overlay (`docker-compose.monitoring.yml`).

---

## 2. Data flows

### 2.1 Login and authenticated browsing

1. `POST /Account/Login` (`SRC/UserManagement.Web/Controllers/AccountController.cs:47`) validates `LoginViewModel` (username 3–64, password ≤128) and calls `AuthApiClient.LoginAsync`.
2. `AuthApiClient.SendAsync` (`AuthApiClient.cs:159-186`) sends JSON to `POST /api/v1/auth/login` with no bearer token; the API `AuthController.Login` (`AuthController.cs:31-40`) calls `AuthService.LoginAsync`.
3. `AuthService` (`Auth/AuthService.cs:98-155`) normalises username, verifies PBKDF2 hash via `PasswordServiceAdapter`, counts failures and applies lockout. On success `TokenService.IssueTokens` creates a JWT (HS256, issuer/audience validated at use) plus a refresh token hashed in MongoDB.
4. `WebSession` (`Services/WebSession.cs:153-190`) stores access + refresh tokens in HTTP-only, Strict, Secure-when-HTTPS cookies named `UserManagement.AccessToken` / `.RefreshToken`.
5. Every later MVC request reads the access-token cookie server-side; `UsersApiClient.ApplyAuthorization` attaches it as an `Authorization: Bearer` header. Browser JavaScript never sees the token.
6. API `JwtBearerHandler` (`Auth/JwtBearerHandler.cs:30-49`) validates via `TokenService.ValidateAccessToken`; `Program.cs:358-369` defines `Authenticated`, `AdminOnly` and `OwnResource` policies.

### 2.2 User CRUD, search, pagination and duplicate check

- `GET /Users` → `UsersController.Index` → `_api.ListAsync(keyword, page, pageSize, sortBy, sortOrder)` → `GET /api/v1/users` → `UserService.GetPagedAsync` → Mongo regex/sort query. Non-admins are narrowed to their own `OwnerUserId` server-side (`API UsersController.cs:58-81`).
- `GET /Users/Search` and `/Users/CheckDuplicate` (`Web/Controllers/UsersController.cs:98`, `184`) both proxy to the API list endpoint. The duplicate check currently uses one keyword and the first 50 results (finding M-03).
- `POST /Users/Create` sends `Idempotency-Key` to `POST /api/v1/users`; `API UsersController.cs:139-176` validates the key, replays stored responses, and stores the created id. Uniqueness is enforced by Mongo partial unique indexes plus 409 on races.
- `PUT /Users/Edit/{id}` and `POST /Users/Delete/{id}` enforce `EnsureCallerOwns` for non-admins; delete is AdminOnly and runs the transactional soft-delete in `UserService.SoftDeleteAsync`.
- `GET /Users/Deleted` and `POST /Users/Restore/{id}` are AdminOnly end to end; restore reverses quarantine.

### 2.3 Document upload and OCR scan

1. Browser selects front/back JPG/PNG on `GET /Users/{userId}/Documents/Create` (`Web/Controllers/DocumentsController.cs:41`); inline JS previews the file locally (currently broken – finding M-04).
2. `POST /Users/{userId}/Documents/Create` uploads images via `UsersApiClient.CreateDocumentAsync` → multipart `POST /api/v1/users/{userId}/identity-documents` → `IdentityDocumentsController.Create` → `IdentityDocumentService` → Cloudinary/local storage + Mongo metadata.
3. `POST /Users/{userId}/Documents/Create/{documentId}/OcrScan` or `/Create/OcrScan` (`DocumentsController.cs:126-168`) → `UsersApiClient.ScanOcrAsync` → multipart `POST /api/v1/users/{userId}/identity-documents/ocr/scan`.
4. API `IdentityDocumentsOcrController.Scan` (`Auth + Ownership + [EnableRateLimiting("ocr")]`) → `OcrService.ScanAsync` → uploads images to `tmp/{scanId}/` in Cloudinary and posts front/back bytes to `POST /ocr/identity-document` on the OCR service.
5. OCR FastAPI handler: `upload_guard.validate_upload` checks size/pixels/magic bytes → decodes image → `_EngineWorker.predict` queues the job (max 2 pending, 120 s wait) → PaddleOCR detection/recognition → geometry pairing (`find_fields_geo`) with plain-text fallback → Vietnamese diacritic normalisation + MRZ validation → quality evaluation (`app/quality.py`) → JSON with fields, confidence, raw text, quality and timings.
6. API `PaddleOcrClient` parses the response, stores `OcrExtractionResult` in Mongo via `OcrService`, and returns `OcrScanResponseDto`. Web renders fields into the form; `ocr.js` does not auto-save and preserves user edits.
7. On failure, OCR quality should travel back in ProblemDetails → `UsersApiClient` → Web 400 JSON → `ocr-shared.js` empty panel. **This is broken by finding H-01.**

### 2.4 OCR preview (Quick Create) and confirm

- `POST /Users/QuickCreate/OcrPreview` → `PreviewOcrAsync` → `POST /api/v1/identity-documents/ocr/preview` → OCR engine; no user record and no persistence. Same H-01 quality-loss bug.
- `POST /Users/{userId}/identity-documents/ocr/confirm` (`IdentityDocumentsOcrController.Confirm`) validates that all temporary public IDs live under `tmp/{scanId}/`, then promotes them to `identity-documents/{userId}/{documentId}/` and creates the document inside a Mongo transaction. Ownership is checked first.

### 2.5 Document image serving

`GET /Users/{userId}/Documents/{documentId}/Image/{side}` → Web proxy → `UsersApiClient.GetDocumentImageAsync` → `GET /api/v1/users/{userId}/identity-documents/{documentId}/images/{side}` with bearer header. The API checks ownership, reads the asset, emits ETag and `If-None-Match` handling, and writes an audit log entry (`IdentityDocumentsController.cs:130-186`). This design avoids putting tokens in browser URLs; the stale comment in `JwtBearerHandler.cs:27-29` is finding L-01.

### 2.6 Soft delete, quarantine and restore

`UserService.SoftDeleteAsync` (`Services/UserService.cs:288-428`) runs in one Mongo transaction: mark `IsDeleted`, quarantine documents into `deleted_identity_documents`, delete OCR scans, and enqueue file deletions in `pending_file_deletions`. On standalone MongoDB, `CompensateSoftDeleteAsync` (lines 430-475) reverses each step. `RestoreAsync` reattaches quarantined documents. `FileDeletionRetryService` drains the queue; `RetentionService` previews/purges expired records under AdminOnly.

---

## 3. API endpoint inventory

All routes are relative to the API base URL (`http://api:5001` in Compose, `http://127.0.0.1:5001` locally). Auth policies come from `SRC/UserManagement.Api/Program.cs:358-369`: `Authenticated` = any valid JWT; `AdminOnly` = `Authenticated` + role `Admin`; ownership is checked in-controller with `EnsureCallerOwns` (404 on mismatch). "Rate limit" column uses `RateLimitPolicies` from `Auth/RateLimitOptions.cs`.

| # | Method | Route | Auth / authorization | Rate limit | Purpose |
|---|---|---|---|---|---|
| API-01 | GET | `/api/v1/users` | Authenticated; non-admin scoped to own `OwnerUserId` | `api` | List/search/paginate users |
| API-01b | GET | `/api/v1/users/deleted` | AdminOnly | `api` | List soft-deleted users |
| API-02 | GET | `/api/v1/users/{id:guid}` | Authenticated + `EnsureCallerOwns(id)` | `api` | User detail |
| API-03 | POST | `/api/v1/users` | AdminOnly | `api` | Create user; `Idempotency-Key` supported |
| API-04 | PUT | `/api/v1/users/{id:guid}` | Authenticated + `EnsureCallerOwns(id)` | `api` | Update user |
| API-05 | DELETE | `/api/v1/users/{id:guid}` | AdminOnly | `api` | Soft-delete user |
| API-06 | POST | `/api/v1/users/{id:guid}/restore` | AdminOnly | `api` | Restore deleted user |
| API-07 | GET | `/api/v1/users/{userId}/identity-documents` | Authenticated + ownership | `api` | List documents |
| API-08 | GET | `/api/v1/users/{userId}/identity-documents/{documentId}` | Authenticated + ownership | `api` | Document detail |
| API-09 | POST | `/api/v1/users/{userId}/identity-documents` | Authenticated + ownership | `upload` | Create document (multipart images) |
| API-10 | PUT | `/api/v1/users/{userId}/identity-documents/{documentId}` | Authenticated + ownership | `upload` | Update document |
| API-11 | DELETE | `/api/v1/users/{userId}/identity-documents/{documentId}` | Authenticated + ownership | `api` | Delete document |
| API-12 | GET | `/api/v1/users/{userId}/identity-documents/{documentId}/images/{side}` | Authenticated + ownership; ETag/304; audit logged | `api` | Stream document image |
| API-12 | POST | `/api/v1/users/{userId}/identity-documents/ocr/scan` | Authenticated + ownership | `ocr` | Scan images (API-12 in code comments) |
| API-12b | POST | `/api/v1/identity-documents/ocr/preview` | Authenticated | `ocr` | Preview without persistence |
| API-13 | GET | `/api/v1/users/{userId}/identity-documents/ocr/history` | Authenticated + ownership | none configured | OCR scan history |
| API-13 | POST | `/api/v1/users/{userId}/identity-documents/ocr/confirm` | Authenticated + ownership | `ocr` | Confirm scan, promote images |
| API-14 | POST | `/api/v1/auth/login` | Anonymous | **defined `login` but NOT attached** (C-02) | Login |
| API-15 | POST | `/api/v1/auth/refresh` | Anonymous | none attached | Rotate refresh token |
| API-16 | POST | `/api/v1/auth/logout` | Anonymous | none attached | Revoke refresh token |
| API-17 | GET | `/api/v1/auth/me` | `[Authorize]` | none attached | Current identity |
| API-18 | GET | `/api/v1/auth/accounts` | AdminOnly | none attached | List login accounts |
| API-18 | POST | `/api/v1/auth/accounts` | AdminOnly | none attached | Create login account |
| API-18b | PUT | `/api/v1/auth/accounts/{id:guid}` | AdminOnly | none attached | Update account role/password |
| API-18c | DELETE | `/api/v1/auth/accounts/{id:guid}` | AdminOnly | none attached | Delete/disable account |
| API-14 (admin) | GET | `/api/v1/admin/file-storage/reconciliation` | AdminOnly | none attached | Orphan asset report |
| API-15 (admin) | GET | `/api/v1/admin/file-storage/queue-status` | AdminOnly | none attached | Deletion queue counters |
| — | GET | `/api/v1/admin/retention/preview` | AdminOnly | none attached | Retention dry-run |
| — | POST | `/api/v1/admin/retention/purge` | AdminOnly | none attached | Purge expired records |
| — | GET | `/api/v1/health` | Anonymous | none | API health summary |
| — | GET | `/health/live`, `/health/ready` | Anonymous | none | Compose probes |

Numbering above follows the source comments where present; some IDs are reused across controllers. The source of truth is the route table, not the number.

### OCR service endpoints (FastAPI, internal port 8100)

| Method | Route | Auth | Purpose |
|---|---|---|---|
| POST | `/ocr/identity-document` | none (internal network only) | Run OCR on front/back images |
| GET | `/health/live` | none | Liveness |
| GET | `/health/ready` | none | Readiness (model loaded) |
| GET | `/metrics` | none | Prometheus metrics |

**Exposure note:** `paddleocr` publishes port 8100 to the host in Compose. There is no authentication on the FastAPI endpoints. It must stay on an internal network in any deployed environment (finding C-01's network concern applies here too).

---

## 4. Web MVC route inventory (for contrast)

| Route | Auth | Notes |
|---|---|---|
| `GET/POST /Account/Login` | Anonymous | Cookie issuance via `WebSession` |
| `POST /Account/Logout` | `[Authorize]` | Cookie clear + API logout |
| `GET /` | `[Authorize]` | Home/dashboard |
| `GET /Users`, `/Users/Search`, `/Users/CheckDuplicate` | `[Authorize]` | Search and duplicate pre-check |
| `GET /Users/Details/{id}`, `/Users/Create`, `/Users/Edit/{id}`, `POST` equivalents | `[Authorize]` | CRUD; ownership enforced by API |
| `GET /Users/QuickCreate`, `POST /Users/QuickCreate/OcrPreview`, `POST /Users/QuickCreate` | `[Authorize]` | OCR-assisted creation |
| `GET /Users/Deleted`, `POST /Users/Restore/{id}` | `[Authorize]` (API is AdminOnly) | Admin UX |
| `GET /Users/{userId}/Documents/Create`, `POST` / `Edit` / `Delete` / `OcrScan` / `OcrHistory` / `Image` | `[Authorize]` | Document + OCR flow |
| `GET /Admin/FileStorage` | `[Authorize]` only | **Should be AdminOnly** (finding M-02) |

---

## 5. Persistence map (MongoDB)

Collections are accessed through `SRC/UserManagement.Api/Data/Mongo/` repositories; database name from `MongoDb:DatabaseName` (`UserManagementDb` default, `_Dev` in Development).

| Collection | Contents | Key indexes / constraints |
|---|---|---|
| `users` | Active and soft-deleted user records | `UX_Users_Email`, `UX_Users_PhoneNumber` unique partial (`IsDeleted=false`), `UX_Users_DocumentType_DocumentNumber`, `IX_Users_FullName`, `IX_Users_CreatedAt` |
| `identityDocuments` | Document metadata and storage public IDs | Ownership by `UserId`, cascade/quarantine on delete |
| `ocrExtractionResults` | OCR field results, confidence, quality, timings, scan ids | Keyed by document/scan |
| `deletedIdentityDocuments` | Quarantined images for restore | Populated inside soft-delete transaction |
| `auditLogs` | Image access and administrative actions | No document numbers or image bytes logged |
| `accounts` | Login accounts, PBKDF2 hashes, lockout counters | Normalised username unique |
| `refreshTokens` | Hashed refresh tokens, revocation timestamps | Replay revokes all tokens of the account |
| `pendingFileDeletions` | Durable asset deletion queue | Retried by `FileDeletionRetryService` |
| `idempotencyKeys` | Stored create responses | Scoped by operation `user.create` |

---

## 6. Monitoring and deployment

- `deploy/prometheus/prometheus.yml` scrapes API and OCR metrics; `deploy/prometheus/alerts.yml` defines alerting rules; Alertmanager receivers are example-only and send nothing until configured.
- `deploy/grafana/dashboards/user-management-api.json` is provisioned automatically.
- API metrics in `SRC/UserManagement.Api/Middleware/RequestMetricsMiddleware.cs` and `Metrics/ApiMetrics.cs`; OCR metrics in `services/paddleocr/app/metrics.py`.
- Both tiers expose `/health/live` and `/health/ready`; Compose uses readiness for API/OCR and liveness for Web.
- CI (`.github/workflows/ci.yml`) builds on Linux+Windows, runs .NET tests against a real replica set, runs the fast Python suite, builds images without pushing, and verifies formatting. There is no automatic deployment.

---

## 7. Contract-change warnings for later phases

1. Fixing H-01 requires changing `IUsersApiClient.ScanOcrAsync`/`PreviewOcrAsync` signatures and both Web controllers; update Web and API tests in the same commit. Do **not** change the browser-facing JSON (`{ ok, message, quality }`) unless `ocr.js`/`quick-create-user.js` are updated too.
2. Fixing C-02 attaches a rate limiter to existing routes – no contract change.
3. Fixing M-02 changes only the Web authorisation attribute – no contract change.
4. Fixing M-03 can be done inside `Web/Controllers/UsersController.CheckDuplicate` and its JS callers; if the JSON shape changes, update `duplicate-check.js` and its tests together.
5. Fixing H-03 changes configuration/timeout orchestration; keep the OCR response schema unchanged.
