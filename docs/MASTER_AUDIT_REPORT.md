# Master Audit Report – User Management System

**Audit date:** 2026-12-21
**Repository state:** local working tree at `D:/New folder (2)`, branch `main`, commit as checked out at audit time. Latest available upstream URL from the request: `https://github.com/KhoiOK/thuctap`.
**Method:** read-only source audit. No bulk code changes, no commit, no push, no production data access, no fabricated test results.

---

## 0. Evidence labels used in this report

| Label | Meaning |
|---|---|
| **A – Source-verified defect** | The defect is proven by the code shown at the cited lines; no runtime reproduction was needed to establish the logical error. |
| **B – Unverified risk** | An attack path, load behaviour, or operational failure is plausible from source but needs a targeted test/reproduction before it is called a defect. |
| **C – Runtime-reproduced defect** | A defect observed during an actual run. **This audit reproduced none** – see §7. |

Nothing in sections 1–5 is labelled C. Earlier frontend work recorded builds and browser checks in `docs/FRONTEND_IMPROVEMENT_REPORT.md`, but those were not re-run in this audit and are not treated as new evidence here.

---

## 1. Critical

### C-01 [B – Unverified risk] MongoDB is reachable from every host with no authentication configured

**Location:** `docker-compose.yml:26-33` (`mongo` service), `SRC/UserManagement.Api/appsettings.json` connection configuration, `docker-compose.yml:140` (`MONGODB_URI`).

**Relevant logic:**
```yaml
mongo:
  image: mongo:7
  command: ["mongod", "--replSet", "rs0", "--bind_ip_all"]
  ports:
    - "27017:27017"
```
The API connects with a URI that contains no credentials. There is no `MONGO_INITDB_ROOT_USERNAME`/`MONGO_INITDB_ROOT_PASSWORD` in the compose service, and no `authSource`/username/password in the API environment.

**Cause:** the local-development topology (single node, no auth) is used as the documented deployment topology. MongoDB's default is no access control.

**Impact (if deployed as-is on a reachable host):** anyone who can reach port 27017 can read or delete every user record, identity document metadata, OCR result, audit log, refresh token and quarantine collection. This is a full confidentiality and integrity loss, not only a data leak.

**Reproduction (planned, not performed):** start the stack on a host with a public interface, run `mongosh --host <host>:27017 --eval 'db.getMongo().getDBNames()'`, confirm unauthenticated enumeration, then attempt a read of `UserManagementDb`. **Do not run against production data.**

**Fix:** for any non-local environment, enable MongoDB authorization, create a dedicated application user with least privilege, put the credentials in the environment/secret store, bind MongoDB to the internal Docker network only (remove the host `ports` mapping or bind to `127.0.0.1`), and add an integration test that asserts an unauthenticated connection is rejected.

**Test to add:** a Compose-level smoke test that connects without credentials and expects failure; a test that connects with the configured application credentials and expects success.

---

### C-02 [B – Unverified risk] Login route limiter is defined but never attached

**Location:** `SRC/UserManagement.Api/Program.cs:429-442` (policy definition), `SRC/UserManagement.Api/Auth/RateLimitOptions.cs:7-11` (`Login` policy name), `SRC/UserManagement.Api/Controllers/AuthController.cs:16-38`.

**Relevant logic:**
```csharp
options.AddPolicy(RateLimitPolicies.Login, httpContext => ...);
```
but `AuthController` has no `[EnableRateLimiting(RateLimitPolicies.Login)]`, and a repository-wide search finds `RateLimitPolicies.Login` only in `Program.cs` and the test host builder – never on an endpoint. No `GlobalLimiter` is configured.

**Cause:** the policy was registered but not applied to `POST /api/v1/auth/login`, `/refresh` or `/logout`. The account lockout at `AuthService.cs:127-155` (`MaxFailedLoginAttempts = 10`, `LockoutMinutes = 15`) still limits repeated failures for a *known account*, and username/password lengths are bounded at `DTOs/Auth/AuthRequests.cs:6-15`, but neither replaces a per-IP limiter for credential stuffing across many accounts.

**Impact (if confirmed under load):** unbounded per-IP login, refresh and logout request rates; account lockout can be used to deny service to a specific account; brute-force attempts against many accounts are not throttled at the edge.

**Reproduction (planned, not performed):** with the API running, send >10 login requests in one minute from one IP using different usernames and observe whether any receives HTTP 429. Expected by source: none. Confirm whether account-level lockout triggers first for a single account.

**Fix:** attach `[EnableRateLimiting(RateLimitPolicies.Login)]` to login/refresh/logout, or install a global limiter with a login-specific partition. Prefer a partition key that combines IP and username for login, and ensure the rejection response is RFC 7807 and does not disclose which factor tripped.

**Test to add:** `RateLimitTests` using `WebApplicationFactory` asserting 429 after the configured budget on `POST /api/v1/auth/login`, and that a different IP partition is unaffected.

---

## 2. High

### H-01 [A – Source-verified defect] OCR image-quality feedback is silently discarded

**Location:**
- `SRC/UserManagement.Web/Services/UsersApiClient.cs:421-425`, `445-457`, `472-476`, `496-506`
- Callers: `SRC/UserManagement.Web/Controllers/DocumentsController.cs:140-154`, `SRC/UserManagement.Web/Controllers/UsersController.cs:379-426`
- Frontend consumers: `wwwroot/js/ocr.js:292-295`, `wwwroot/js/quick-create-user.js:358-360`

**Relevant logic:**
```csharp
public async Task<OcrScanResponseDto?> ScanOcrAsync(
    ...,
    OcrQualityDto? quality = null,   // passed BY VALUE
    CancellationToken cancellationToken = default)
...
if (!response.IsSuccessStatusCode)
{
    var problem = await TryReadProblemAsync(response, cancellationToken);
    quality = problem?.Quality;      // reassigns the local copy only
    return null;
}
```
The same pattern exists in `PreviewOcrAsync` at line 504. In C#, assigning a reference-type parameter that was not declared `ref`/`out` never updates the caller's variable. `DocumentsController` declares `OcrQualityDto? quality = null;` and passes it by value at line 142, then serializes that still-null value into the 400 response at line 153. `UsersController` does the equivalent for Quick Create.

**Cause:** a `ref`/`out` contract was intended (see the XML documentation at `UsersApiClient.cs:94-99` and `117-120`) but the signature uses a normal optional parameter.

**Impact:** when OCR rejects a photo for quality reasons (blurry, poor contrast, low coverage), the operator receives only "Không đọc được thông tin giấy tờ" with `quality: null`. The UI's `renderEmptyPanel(message, payload.quality)` cannot explain *why*, so the user retries blindly. The data is produced by the API and parsed into `ProblemDetailsDto.Quality`, then lost in the last hop.

**Reproduction:** with the API and OCR service running, submit a deliberately blurred CCCD image to `/Users/{id}/Documents/Create/{documentId}/OcrScan` (or Quick Create preview). Capture the Web response: `quality` is `null` even though the upstream ProblemDetails contains a quality object. A unit test with a fake `IApiClient` returning a problem that includes `Quality` reproduces it without external services.

**Fix (contract change required, synchronise all three layers):** change both methods to a true `out OcrQualityDto? quality` parameter (which must drop the default value) or – preferably – return a result object (`OcrScanResult`) carrying `Success`, `Data`, and `Quality`. Update `IUsersApiClient`, both Web controllers, and the Web/API tests together. Keep the wire contract between Web and browser unchanged (`{ ok, message, quality }`).

**Test to add:** `UsersApiClientTests.ScanOcrAsync_WhenProblemCarriesQuality_ExposesQualityToCaller` and the equivalent for preview; `DocumentsControllerTests` asserting the 400 JSON contains the quality fields.

---

### H-02 [A – Source-verified defect] The `Login` rate-limit policy is dead configuration
This is the same root cause as C-02; it is repeated here because it is also a High functional defect in the protection layer. Severity for deployment security is Critical (C-02); for a local-only deployment it is High. Fix and tests are identical to C-02.

---

### H-03 [B – Unverified risk] API OCR client timeout (60 s default) is shorter than the engine's configured queue wait (120 s)

**Location:** `SRC/UserManagement.Api/Ocr/OcrOptions.cs:20-21` (30 s default), `SRC/UserManagement.Api/appsettings.json:50-58` (60 s), `docker-compose.yml:93-100` (`OCR_QUEUE_TIMEOUT_SECONDS: "120"`), `services/paddleocr/app/main.py:220-224`, `336-356`, `SRC/UserManagement.Api/Ocr/PaddleOcrClient.cs:159-179`.

**Relevant logic:** the engine allows a request to wait up to 120 s in the bounded queue before returning 503; the API's `HttpClient` gives up at 60 s and throws `OcrUnavailableException` with outcome `Timeout`.

**Cause:** the two timeout budgets were tuned independently.

**Impact (if confirmed under queueing):** the API reports a generic timeout while the engine later performs work whose result is discarded (`main.py:352-356`); the user sees a failure for a scan that was actually processed. Metrics on the two sides will disagree (`OcrScans{outcome=timeout}` vs engine `overloaded`). The API's `TransientHttpRetryHandler` (`Program.cs:197`) may also retry a request that the engine will still execute, duplicating work. **This needs a load test before it is called a confirmed defect.**

**Reproduction (planned):** saturate the single OCR worker with two long scans, submit a third through the API, and observe whether the API times out at ~60 s while the engine finishes the third scan later. Inspect both metric sets.

**Fix:** align the budgets: set `Ocr__TimeoutSeconds` above `OCR_QUEUE_TIMEOUT_SECONDS + inference margin`, or reduce the engine queue timeout below the API timeout. Ensure retries are only applied to connection failures, never to a request that may be queued/executing; add an idempotency key for OCR scans if retries must remain.

**Test to add:** an integration test with a fake OCR server that delays past the configured API timeout and asserts the outcome/metrics; a load test asserting that engine `overloaded` count equals API queue-rejection count.

---

## 3. Medium

### M-01 [A – Source-verified defect] `HttpResponseMessage` instances are not disposed in `UsersApiClient`

**Location:** `SRC/UserManagement.Web/Services/UsersApiClient.cs:219-239`, `281-316`, `569-570`, `575-589`, `591-636`, `638-672`.

**Relevant logic:**
```csharp
var response = await SendNoBodyAsync(HttpMethod.Delete, ...);
return await ReadNoBodyAsync(response);   // no using / dispose

private async Task<ApiResult<T>> ReadJsonAsync<T>(HttpResponseMessage response, ...)
{
    ... // reads content, never disposes response
}
```
`ScanOcrAsync`/`PreviewOcrAsync` do use `using (response)` at lines 445 and 496, so the leak is limited to the general CRUD helpers. `AuthApiClient` correctly uses `using var response` at lines 103, 112, 123, 136.

**Cause:** the response lifetime is owned by neither the helper that creates it nor the helper that reads it.

**Impact:** under sustained user-management traffic, response objects and their streams remain finalizable until GC; connection return to the pool can be delayed, increasing socket pressure and memory in the Web tier. `HttpClient` is reused correctly, but that does not remove the need to dispose responses.

**Reproduction:** a unit test with a counting fake `HttpMessageHandler` that observes `Dispose` calls; under load, measure open sockets of the Web process during repeated user CRUD. The source-level ownership gap is verified; the operational impact is load-dependent.

**Fix:** dispose at the call site (`using var response = await Send...`) or move disposal into `ReadJsonAsync`/`ReadNoBodyAsync` with `using`. Do both only once. Keep the `ApiResult<T>` contract unchanged.

**Test to add:** `UsersApiClientResponseDisposalTests` asserting each Send*/Read* pair disposes exactly once, including error paths.

---

### M-02 [A – Source-verified defect] Web file-storage admin page is reachable by non-admin operators

**Location:** `SRC/UserManagement.Web/Controllers/FileStorageAdminController.cs:25-42`; API counterpart `SRC/UserManagement.Api/Controllers/FileStorageAdminController.cs:29-32`.

**Relevant logic:**
```csharp
// Web
[Authorize]
public class FileStorageAdminController : Controller
...
// API
[Authorize(Policy = AppPolicies.AdminOnly)]
public class FileStorageAdminController : AppControllerBase
```

**Cause:** the Web route enforces only authentication while the API requires `AdminOnly`. The page calls `api/v1/admin/file-storage/reconciliation` and `/queue-status`, which return 403 for a normal user.

**Impact:** a non-admin can navigate to `/Admin/FileStorage` and receives a page with failed API calls / error alert rather than a clean 403 or redirect. It is an authorisation UX inconsistency and an information-free but confusing surface. It is **not** a data exposure: the API policy still blocks the data.

**Reproduction:** sign in as a `User` role account, navigate to `/Admin/FileStorage`, observe the page render and the two API calls fail with 403.

**Fix:** change the Web controller attribute to `[Authorize(Roles = AppRoles.Admin)]` (or a named policy matching the API). Add a test asserting 403 for a non-admin and 200 for an admin.

**Test to add:** `FileStorageAdminAuthorizationTests` with both role principals against the MVC route.

---

### M-03 [A – Source-verified defect] Duplicate check only inspects one field and one page

**Location:** `SRC/UserManagement.Web/Controllers/UsersController.cs:184-247`, especially lines 202-207 and 215-239.

**Relevant logic:**
```csharp
var keyword = trimmedEmail.Length > 0 ? trimmedEmail : trimmedPhone;
var field = trimmedEmail.Length > 0 ? "email" : "phoneNumber";
var result = await _api.ListAsync(keyword, 1, 50, "createdAt", "desc", cancellationToken);
```
When both email and phone are filled, the phone is never checked. When more than 50 records match the keyword, a duplicate beyond page 1 is missed.

**Cause:** a single keyword is used for both fields and the check is bounded to the first 50 results.

**Impact:** the operator sees a false "no duplicate" for a phone number while the email is being changed. The final uniqueness guarantee still exists in MongoDB (`UX_Users_PhoneNumber` partial unique index at `MongoIndexInitializer.cs:114-122`) and the API returns 409 on a race, so this is a degraded UX/early-warning defect, not a data-integrity breach.

**Reproduction:** create user A with phone `09xx`. Open Edit for user B, set an unused email and A's phone. The check reports no duplicate; saving produces 409 from the API. For the pagination case, seed >50 users sharing a keyword and place the duplicate on page 2.

**Fix:** call `CheckDuplicate` once per field (the JS already sends both values to the same endpoint), return a result per field, or add a dedicated API duplicate-check endpoint with exact match. Remove the arbitrary 50-item cap by using a server-side exact filter.

**Test to add:** controller tests covering (a) both fields filled with a phone duplicate, (b) duplicate outside the first 50 results, (c) `excludeId` behaviour.

---

### M-04 [A – Source-verified defect] Document image preview selector never matched its inputs (historical regression, current working tree still contains the mismatch)

**Location:** `SRC/UserManagement.Web/Views/Documents/Form.cshtml:222-225`, `253-256`, `320-340`.

**Relevant logic:**
```html
<input asp-for="FrontImage" type="file" ... data-preview-target="front-preview" />
<img data-preview-for="FrontImage" class="doc-thumb mt-3 hidden" ... />
```
```javascript
document.querySelectorAll('input[type="file"][data-preview-for]').forEach(input => {
```
The inputs carry `data-preview-target`; the script selects `data-preview-for` **on the input**. The selector matches zero elements, so the `change` listeners that create and revoke object URLs are never registered.

**Cause:** an incomplete rename. `docs/FRONTEND_IMPROVEMENT_REPORT.md:52` claims this was fixed, but the current file still has `data-preview-target` on both inputs and the input-selector still requires `data-preview-for`. The report's claim is not supported by the file as it stands.

**Impact:** no local preview of the selected front/back image before upload; stale object URLs are not revoked on file change. This is a UX regression in the document upload flow. Server-side upload still works.

**Reproduction:** open the document Create form, choose a JPG/PNG file, observe the `<img>` remains `hidden`.

**Fix:** add `data-preview-for` to both file inputs (keeping or removing the unused `data-preview-target` consistently), or change the selector to `[data-preview-target]` and resolve the target by id. Update the frontend report to match reality when fixed.

**Test to add:** a Playwright test `BrowserDocumentTests` that sets a file on the input and asserts the preview image becomes visible with a `blob:` src; a JS-level test that a second selection revokes the previous object URL.

---

### M-05 [B – Unverified risk] Login endpoint accepts unlimited-length JSON fields at the API boundary before validation

**Location:** `SRC/UserManagement.Api/DTOs/Auth/AuthRequests.cs:6-15`; `AuthController.cs:31-39`.

The DTO has `[StringLength(64)]` on username and `[StringLength(128)]` on password. The Web `LoginViewModel` mirrors this (`ViewModels/Auth/LoginViewModel.cs:10-19`). **Risk only:** if validation is bypassed by a directly crafted API request in a deployment where automatic model-state validation is altered, a very large body reaches `AuthService.LoginAsync`. No such bypass is proven. Existing validation appears correct; this is listed to make the boundary explicit, not as a confirmed bug.

**Fix/test:** keep model validation on; add an API test asserting 400 for oversized credentials and a request-size limit at the proxy.

---

## 4. Low

### L-01 [A – Source-verified defect] `JwtBearerHandler` comments claim query-string token support that does not exist

**Location:** `SRC/UserManagement.Api/Auth/JwtBearerHandler.cs:27-29` and lines 30-49.

The comment says `?access_token=` is accepted for `<img>` endpoints, but the code only reads `Request.Headers.Authorization`. No repository code emits `access_token` in a URL (`rg` finds no usage outside this comment). The Web image proxy sends the bearer header server-side (`Services/UsersApiClient.cs:ApplyAuthorization`, `Controllers/DocumentsController.cs:325-360`).

**Impact:** none at runtime; a misleading maintenance comment could lead a future developer to build an insecure token-in-URL flow. Keep the header-only behaviour; fix the comment.

**Test to add:** no runtime test needed; document the header-only contract in the architecture map.

---

### L-02 [B – Unverified risk] Chat/OCR diagnostic scripts and result JSON live in the OCR service root

**Location:** `services/paddleocr/` – `diagnose_fields.py`, `bench-*.json`, `rt-*.json`, `svc-out.log`, `svc-err.log`, plus ignored `real/`, `testdata/`, `front.jpg`, `back.jpg`.

The sensitive paths are correctly ignored by `.gitignore:60-69` and `git check-ignore` confirms them. The benchmark JSONs are tracked but appear to be aggregate metrics. **Risk only:** verify no OCR result JSON contains real CCCD numbers or image data before any future public push. No such content was found in the files inspected in this audit.

---

## 5. What was checked and found sound (source-level, not a substitute for runtime tests)

These are **not findings**; they are controls that were verified and should be preserved by future phases.

- **Authentication and cookies:** `SRC/UserManagement.Web/Services/WebSession.cs:153-190` sets `HttpOnly`, `Secure` (when HTTPS) and `SameSite=Strict` on both access and refresh cookies; tokens are read from cookies by server-side clients (`AuthApiClient.cs:148-157`, `UsersApiClient.cs:178-185`) and sent as Authorization headers (`AuthApiClient.cs:174-177`).
- **JWT validation:** `SRC/UserManagement.Api/Auth/TokenService.cs:105-124` validates issuer, audience, lifetime and HS256 signing key; tokens are never logged (`AuthService.cs` and `TokenService.cs:126-130`). Key length is validated at startup (`Program.cs:339-352`).
- **Refresh-token replay:** `SRC/UserManagement.Api/Auth/AuthService.cs:161-202` revokes *all* tokens of an account when a revoked token is replayed.
- **Account lockout:** `AuthService.cs:127-155`, `appsettings.json:41-42` (10 failures, 15 minutes).
- **Ownership:** `SRC/UserManagement.Api/Controllers/AppControllerBase.cs:43-48` returns 404 for non-owned resources using `EnsureCallerOwns`; applied to all user/document/OCR endpoints.
- **Image access audit:** `SRC/UserManagement.Api/Controllers/IdentityDocumentsController.cs:130-186` logs userId, documentId, side, IP and account id, supports ETag/304, and checks ownership before storage access.
- **OCR confirmation temp-path binding:** `SRC/UserManagement.Api/Services/OcrService.cs:371`, `603`, `689-700` keeps temporary images under `tmp/{scanId}/`; confirmation validates the public IDs before promotion.
- **Mongo indexes:** `SRC/UserManagement.Api/Data/Mongo/MongoIndexInitializer.cs:102-122` creates partial unique indexes for `Email` and `PhoneNumber` filtered to active users.
- **Transactional soft delete:** `SRC/UserManagement.Api/Services/UserService.cs:288-475` uses `MongoTransactionRunner` with reverse compensation on standalone servers.
- **OCR backpressure:** `services/paddleocr/app/main.py:220-224`, `253`, `336-356` uses a bounded queue (`maxsize=2`), 120 s wait, and returns 503 when full; CPU threads pinned to 4 at line 419.
- **Upload guard:** `services/paddleocr/app/upload_guard.py` enforces byte and pixel limits before full decode; see `main.py:1950-1969` for 413/415 responses.
- **No committed secrets or personal images:** `git ls-files` shows no `*.local.json` or `.env`; `.gitignore:19-25`, `60-69` covers them. The Cloudinary credentials in `SRC/UserManagement.Api/appsettings.Development.local.json` are a **local, ignored file** and are not tracked – they must still be rotated because the values have existed on this machine, but this audit found no evidence of a commit.
- **Container hardening:** all three Dockerfiles end with non-root `USER` directives (`api:112`, `web:88`, `paddleocr:171`); Compose declares health checks and memory/CPU limits.
- **CI:** `.github/workflows/ci.yml` builds on Linux and Windows, runs API+Web tests against a real MongoDB replica set, runs the fast Python suite, builds all three images and checks formatting.

---

## 6. Test inventory (existing – not newly run in this audit)

| Suite | Location | What it covers | External prerequisite |
|---|---|---|---|
| API xUnit | `tests/UserManagement.Api.Tests/` | controllers, validators, idempotency, Mongo constraints, phase 2/4/6/7/8/9 services, retention, file storage, OCR service | MongoDB replica set via `MONGODB_TEST_URI` (default `mongodb://127.0.0.1:27017`) |
| Web xUnit + Playwright | `tests/UserManagement.Web.Tests/` | ViewModels, API results, document image proxy, duplicate check, live search, browser CRUD/navigation/restore/OCR/quick-create/file-storage-admin | MongoDB, Playwright browser binaries; browser harness starts real Kestrel hosts and uses fakes for Cloudinary/PaddleOCR |
| OCR pytest | `services/paddleocr/test_main.py`, `test_phase3.py`, `test_phase4.py`, `test_phase9.py`, `test_real_cccd.py`, `test_thread_affinity.py` | upload guard, parsing, normalisation, quality, metrics, concurrency/affinity; real-CCCD test needs local ignored images | Python 3.11, pytest; engine tests need PaddleOCR and ~1–2 GB RAM |
| CI | `.github/workflows/ci.yml` | build × 2 OS, API/Web tests, fast Python suite (`test_main.py test_phase3.py`), Docker builds, `dotnet format --verify-no-changes` | GitHub runners + service container |

**Not run in this audit:** no `dotnet test`, `pytest`, `npm run build:css`, `docker compose up`, or Playwright run was executed here. `docs/FRONTEND_IMPROVEMENT_REPORT.md` records earlier runs (65 unit tests passed; E2E blocked by missing local MongoDB). Those are historical records, not new verification.

---

## 7. Commands to run per project

All commands are from the repository root (`D:/New folder (2)`) in PowerShell unless noted.

### Solution / build
```powershell
dotnet restore UserManagement.slnx
dotnet build UserManagement.slnx --configuration Release
dotnet format UserManagement.slnx --verify-no-changes
```

### Web CSS
```powershell
cd SRC/UserManagement.Web
npm ci
npm run build:css
cd ../..
```

### MongoDB (local, required by integration tests)
```powershell
docker compose up -d mongo mongo-init
# verify readiness
docker exec um-mongo mongosh --quiet --eval 'db.hello().isWritablePrimary'
```

### API tests
```powershell
$env:MONGODB_TEST_URI='mongodb://127.0.0.1:27017/?replicaSet=rs0'
dotnet test tests/UserManagement.Api.Tests/UserManagement.Api.Tests.csproj --configuration Release --logger 'console;verbosity=normal'
```

### Web tests (includes browser tests)
```powershell
$env:MONGODB_TEST_URI='mongodb://127.0.0.1:27017/?replicaSet=rs0'
dotnet test tests/UserManagement.Web.Tests/UserManagement.Web.Tests.csproj --configuration Release
# If Playwright binaries are missing:
pwsh tests/UserManagement.Web.Tests/bin/Release/net10.0/playwright.ps1 install chromium
```

### OCR service tests
```powershell
cd services/paddleocr
python -m pytest test_main.py test_phase3.py -q --tb=short      # fast suite, CI parity
python -m pytest test_phase4.py test_phase9.py -q --tb=short     # engine/quality, needs model
python -m pytest test_real_cccd.py -q --tb=short                # only with local ignored real images
cd ../..
```

### Full stack
```powershell
Copy-Item .env.example .env   # then fill AUTH_JWT_SIGNING_KEY, BOOTSTRAP_ADMIN_PASSWORD, Cloudinary values
docker compose up -d
docker compose -f docker-compose.yml -f docker-compose.monitoring.yml up -d   # optional monitoring
```

---

## 8. Recommended order of work

1. **Phase 6 (Security) first for C-01/C-02:** MongoDB authentication/network exposure and the login limiter. These are the only Critical items.
2. **Phase 1 (Frontend) for H-01/M-01/M-02/M-03/M-04:** quality feedback contract, response disposal, admin authorisation, duplicate check, preview selector.
3. **Phase 5 (OCR performance) for H-03:** align timeout budgets, then load-test.
4. Then the remaining phases in `docs/IMPLEMENTATION_PLAN.md`.

No code was changed as part of this audit; the next phase should apply fixes one item at a time with the listed tests.
