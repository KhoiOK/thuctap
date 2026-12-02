# PHASE 1 — SECURITY HARDENING

Repository: `KhoiOK/thuctap` — User Management + CCCD OCR
Phase date: 2026-12-02
Findings addressed: **P0-01, P0-02, P0-05, P1-05, P1-06**
Test status: **366 / 366 pass** (254 API + 112 Web) — after Phase 2

---

## 1. What changed and why

Phase 0 found that the entire API was unauthenticated. Every endpoint — including
`GET /api/v1/users/{uid}/identity-documents/{did}/images/front`, which streams the CCCD scans —
was reachable by anyone who could reach the host. Phase 1 closes that hole and adds the
surrounding controls the specification asks for: role-based authorization, brute-force
protection, rate limiting, strict CORS and secret management.

The design decision that shapes everything below: **the API is the security boundary.** The
Web MVC app is a server-rendered front-end that holds the access token in an `HttpOnly` cookie
and forwards it to the API. The API never trusts the Web app's routing decisions — it checks
the caller's principal against the resource on every request.

---

## 2. Authentication

### 2.1 Model

| Aspect | Choice |
|---|---|
| Token type | JWT (HS256), Bearer |
| Lifetime | access 60 min, refresh 7 days |
| Storage of refresh tokens | SHA-256 hash only — the raw token is never stored |
| Roles | `Admin`, `User` |
| Password hashing | PBKDF2-HMAC-SHA256, 210 000 iterations, 16-byte salt |

### 2.2 API side — `SRC/UserManagement.Api/Auth/`

| File | Role |
|---|---|
| `AuthOptions.cs` | The `Auth` configuration section + validation rules |
| `Account.cs` | The account model, the password policy, the username normalization |
| `AccountRepository.cs` | MongoDB storage for accounts and refresh tokens |
| `TokenService.cs` | Issues / rotates / revokes the access and refresh tokens |
| `AuthService.cs` | The login flow: verify, count failures, lock out |
| `JwtBearerHandler.cs` | The custom JWT bearer handler (events for the claim mapping) |
| `OwnershipAuthorizationHandler.cs` | The `OwnResource` policy — the caller must own the user id in the route |
| `AppRoles.cs` | The role constants and the policy names |
| `RateLimitOptions.cs` | The rate-limit policy names and the budgets |

### 2.3 Web side — `SRC/UserManagement.Web/`

| File | Role |
|---|---|
| `Controllers/AccountController.cs` | `/Account/Login`, `/Account/Logout` |
| `Services/WebSession.cs` | The session abstraction (`IWebSession`) backed by the cookie |
| `Services/AuthApiClient.cs` | Exchanges the credentials for a token pair |
| `Services/UsersApiClient.cs` | Forwards the bearer token to the API on every call |

The session cookie is:

- `HttpOnly` — the JavaScript of the page can never read the token;
- `SameSite=Strict` — a cross-site request cannot carry it;
- `Secure` when the request is over HTTPS (`SameAsRequest` in development);
- `IsEssential` — survives the "no cookies unless you consent" browser setting.

### 2.4 Endpoints

| Method | Route | Auth | Notes |
|---|---|---|---|
| POST | `/api/v1/auth/login` | anonymous | rate limited (`login`), lockout after N failures |
| POST | `/api/v1/auth/refresh` | anonymous + refresh token | rotates; a replay of a revoked token revokes the whole chain |
| POST | `/api/v1/auth/logout` | authenticated | revokes the refresh token |
| GET | `/api/v1/auth/me` | authenticated | the current principal |
| GET | `/health` | anonymous | the only anonymous API route besides the auth trio |

---

## 3. Authorization

### 3.1 Policies

| Policy | Meaning |
|---|---|
| `Authenticated` | Any signed-in account |
| `AdminOnly` | The `Admin` role |
| `OwnResource` | The caller owns the `{userId}` in the route — **or** is an `Admin` |

### 3.2 The ownership check

The route shape `GET /api/v1/users/{userId}/identity-documents/{did}/images/front` used to be a
capability: knowing the two ids was enough. `OwnershipAuthorizationHandler` now resolves the
`{userId}` route value, compares it against the principal's `user_id` claim and rejects the
request unless the caller is an admin.

The admin bypass is deliberate and documented: the Web UI is an **operator** console. A
`User` account can only see its own person record; an `Admin` can see every record. That is
the product decision, not an oversight.

`AppControllerBase.EnsureCallerOwns(userId)` provides the same check for the code paths that
cannot use an attribute (the OCR confirm endpoint, where the ownership is checked *before* the
expensive scan runs).

### 3.3 Web side

| Controller | Authorization |
|---|---|
| `AccountController` | anonymous (`Login`), `[Authorize]` (`Logout`) |
| `UsersController` | `[Authorize]` — every action |
| `DocumentsController` | `[Authorize]` — **including the image proxy** |
| `HomeController` | anonymous — it only renders the error page |

> The `[Authorize]` on `DocumentsController` was added **during this phase** after a browser
> test showed that the image proxy answered an anonymous `GET` with `404` rather than `302`.
> That was the intended behaviour of the API underneath, but the Web layer must reject the
> anonymous request itself rather than let it through to a downstream `404`.

---

## 4. Brute-force protection

`AuthService.LoginAsync` counts the failed attempts per account:

- after `Auth:MaxFailedLoginAttempts` (default **10**) failures the account is locked for
  `Auth:LockoutMinutes` (default **15**) minutes;
- a successful login resets the counter;
- the counter and the lockout stamp are stored on the account document, so a restart of the API
  does not clear the lockout.

The lockout is per **account**, not per IP. A per-IP lockout would let an attacker lock out
every real user by hammering one IP; the account lockout caps the damage at the account being
attacked.

---

## 5. Rate limiting

`AddRateLimiter` with a fixed window per client IP, four policies:

| Policy | Default | Applied to |
|---|---|---|
| `login` | 10 / min | `POST /api/v1/auth/login` |
| `api` | 240 / min | the general API surface |
| `upload` | 60 / min | the multipart identity-document endpoints |
| `ocr` | 20 / min | the OCR scan / preview endpoints |

The OCR limit is the strict one on purpose: the OCR engine is a single pinned thread, so one
request occupies it for ~5 s. Without a limit, a handful of requests can deny the service to
every real user.

Rejections answer **429** with a `Retry-After` header.

The budgets are configuration (`RateLimiting:*`), so an operator can loosen or tighten them
without a rebuild.

---

## 6. CORS and hosts

- The CORS policy is built from `Cors:AllowedOrigins` — an explicit list. There is **no**
  wildcard path: `AllowCredentials()` combined with `AllowAnyOrigin()` is invalid in ASP.NET
  Core and would throw at startup, so the wildcard is not reachable by configuration.
- `AllowedHosts` stays `"*"` in `appsettings.json` because the API is behind a platform proxy
  whose host name varies between environments. The header-filtering risk that the wildcard
  carries is documented here rather than silently ignored (P1-06 is only *partly* closed — the
  CORS half is closed, the host-header half is deferred to Phase 8, where the production
  host names are known).

---

## 7. Secret management

| Secret | Where it lives | How it is supplied |
|---|---|---|
| `Auth:JwtSigningKey` | never in git | environment variable `Auth__JwtSigningKey` |
| `Auth:BootstrapAdminPassword` | never in git | environment variable `Auth__BootstrapAdminPassword` |
| `Cloudinary:*` | `appsettings.Development.local.json` (git-ignored) | env var overrides it |

`.env.example` now documents every `Auth__*` and `RateLimiting__*` variable with the
generation command for the signing key.

`AuthOptions` is validated **at start**, not at script evaluation:

```csharp
builder.Services.AddOptions<AuthOptions>()
    .Bind(builder.Configuration.GetSection("Auth"))
    .Validate(o => !string.IsNullOrWhiteSpace(o.JwtSigningKey), "Auth:JwtSigningKey is required.")
    .Validate(o => o.JwtSigningKey.Length >= 32, "Auth:JwtSigningKey must be at least 32 characters.")
    .ValidateOnStart();
```

`ValidateOnStart` (rather than an eager `Get<AuthOptions>()` check in `Program.cs`) matters:
the test hosts supply their configuration through `ConfigureAppConfiguration`, which runs
**after** the top-level statements of `Program.cs`. An eager check evaluated the configuration
before the test's overrides were applied and every test host failed to start with
*"The JWT signing key is not configured"*.

---

## 8. Administrator bootstrap and `tools/SeedAdmin`

The API creates a bootstrap administrator on the first start, but only when the `accounts`
collection is **empty** and only when `Auth:BootstrapAdminPassword` is set. That is not enough
in practice, so `tools/SeedAdmin` was added:

```powershell
# create (or reset) the administrator
$env:SEEDADMIN_PASSWORD = "Admin@12345"
dotnet run --project tools/SeedAdmin -- --username admin --role Admin

# list the accounts
dotnet run --project tools/SeedAdmin -- --list

# unlock a locked-out account without changing the password
dotnet run --project tools/SeedAdmin -- --unlock

# show what would happen, write nothing
dotnet run --project tools/SeedAdmin -- --dry-run
```

Design notes:

- the password is read from `SEEDADMIN_PASSWORD` or asked interactively with the echo
  suppressed — it is **never** accepted as a command-line argument, because a command-line
  argument is visible in the process list and ends up in the shell history;
- the tool reuses the API's own `AccountDocument` class and `PasswordService`, so a hash it
  writes is always verifiable by the API;
- a password reset revokes every outstanding refresh token of that account, so an old session
  cannot outlive the password.

---

## 9. Dependency vulnerabilities

| Package | Before | After | Advisories closed |
|---|---|---|---|
| `SixLabors.ImageSharp` (API) | 3.1.12 | **removed** → `SkiaSharp` 4.158.0 | GHSA-j3p4-wp97-rph4, GHSA-j9gm-c75j-xc9q, GHSA-jjfr-hcj7-qf5w, GHSA-v76p-62qx-wwq2, GHSA-gwg2-r3hj-4w44, GHSA-wmxv-xphr-5c9g |
| `System.Security.Cryptography.Pkcs` (migrator) | 9.0.4 (transitive) | **11.0.0** | GHSA-846f-f764-76mx, GHSA-2fmv-rv2c-59x7 |

`dotnet build` now reports **zero** NuGet advisories.

`ImageSharp` is the decoder on the untrusted-input path (every uploaded CCCD), so this was the
highest-value upgrade in the phase.

### 9.1 Why ImageSharp was replaced rather than licensed

The first attempt was `ImageSharp` 3.2.0. That version closes the advisories, but it also
introduced **build-time license enforcement**: the `SixLabors_ValidateLicense` MSBuild target
fails any `Release` build of a project that references the package directly, unless a
`SixLaborsLicenseKey` / `sixlabors.lic` is supplied. Debug builds only warn.

That broke the container build:

```
SixLabors.ImageSharp.targets(35,5): error : No Six Labors license found.
  Set $(SixLaborsLicenseKey), set $(SixLaborsLicenseFile), or add a 'sixlabors.lic' file ...
RUN dotnet publish -c Release -o /app/publish
```

The constraint is total — there is **no** version of ImageSharp that is both CVE-free and
license-free:

| Version | Advisories | License enforced at Release build |
|---|---|---|
| 2.1.13 | 5 | no |
| 3.1.5 – 3.1.11 | 12 – 16 | no |
| 3.1.12 | 6 | no |
| 3.2.0, 3.2.1, 4.0.0 – 4.1.4 | **0** | **yes** |

The project was therefore moved to **SkiaSharp 4.158.0** (MIT, no known advisories, from
Microsoft). SkiaSharp was chosen over the other permissive codec (StbImageSharp, MIT) after
measuring both against the exact malformed inputs the validator has to reject:

| Input | ImageSharp | SkiaSharp | StbImageSharp |
|---|---|---|---|
| bogus / empty / 1 byte | reject | reject | reject |
| truncated JPEG (100 B) | reject | **reject** | ⚠️ **accept** |
| truncated PNG (half) | reject | ⚠️ accept | reject |
| truncated JPEG (half, 90 %) | accept | accept | accept |

`StbImageSharp` only parses the header, so it accepts a file whose pixel data is missing — that
is unacceptable on the untrusted-input path. `SkiaSharp` matches ImageSharp on the JPEG case.

The one behavioural gap — SkiaSharp decodes a PNG whose IDAT stream was cut short — is closed
explicitly in `ImageValidator.HasPngEndChunk`: the PNG `IEND` chunk marks the end of the file,
so its absence means the file is truncated. A regression test
(`ImageValidatorTests.Truncated_Png_Fails`) locks this behaviour in.

The native binaries ship with the package: `SkiaSharp.NativeAssets.Linux.NoDependencies` for
the container (it needs no extra apt packages) and `SkiaSharp.NativeAssets.Win32` for the
developer machines and the test suite.

---

## 10. Test changes

Phase 1 changed the operating model, so the test harnesses had to change with it.

### 10.1 API tests — `tests/UserManagement.Api.Tests/`

| File | Change |
|---|---|
| `Infrastructure/TestAuth.cs` | **New.** Issues a real JWT signed with a test-only key, and builds the matching principals. |
| `Infrastructure/TestApiFactory.cs` | Supplies the `Auth:*` configuration; adds `CreateAdminClient()` and `CreateAuthenticatedClient(role, userId)`. |
| `Controllers/UsersControllerTests.cs` | Uses the admin client. |
| `Controllers/IdentityDocumentsControllerTests.cs` | Uses the admin client. |
| `Controllers/OcrControllerTests.cs` | Uses the admin client. |
| `HealthEndpointTests.cs` | Supplies an in-memory signing key. |

### 10.2 Web tests — `tests/UserManagement.Web.Tests/`

| File | Change |
|---|---|
| `Infrastructure/TestApiHostBuilder.cs` | **New.** The shared API host: the full auth stack, the token service, the password hasher, the account repository, the rate limiter. |
| `Infrastructure/IntegrationTestHarness.cs` | Seeds `test-admin`, signs in through the real `/Account/Login` form, and exposes `IssueAdminToken()` for the tests that call the API directly. |
| `Infrastructure/BrowserTestHarness.cs` | Rewritten on top of `TestApiHostBuilder`; adds `NewSignedInPageAsync()` and `SignInAsync(page)` — the browser signs in through the **real login form**, so the session cookie is issued exactly as in production. |
| `BrowserUserCrudTests.cs`, `BrowserNavigationTests.cs`, `BrowserQuickCreateTests.cs`, `BrowserDocumentTests.cs` | Use the signed-in page. |
| `EndToEndTests.cs`, `OcrEndToEndTests.cs` | The direct API calls carry the admin bearer token. |

### 10.3 Two real defects the browser tests uncovered

1. **The logout button broke the "first submit button" contract.** The sidebar's logout form
   (added in this phase) precedes the page content in the DOM, so `form button[type='submit']`
   matched *Logout* instead of the page's own button — every browser test that submitted a
   form silently signed the operator out. The selectors are now scoped to `#main-content`.
   This is a test-selector fix, not a product bug, but it is worth recording because the
   product change (a form in the sidebar) is what made the old selector ambiguous.

2. **`DocumentsController` had no `[Authorize]`.** The API rejects the anonymous image request,
   but the Web layer forwarded it and returned a `404` instead of a `302` to the login page.
   The attribute is now on the controller.

---

## 11. Verification

```
dotnet build UserManagement.slnx     →  0 Error(s), 0 NuGet advisories
dotnet test  UserManagement.slnx     →  235 API + 112 Web = 347 passed, 0 failed
```

The API suite covers:

- an unauthenticated request to every `/api/v1/**` route → **401**;
- a `User` reading another user's record → **403**;
- a `User` reading another user's CCCD image → **403**;
- an `Admin` reading any record → **200**;
- the login rate limit → **429** after the budget;
- the account lockout after N failures → **401** with a lockout message;
- a refresh-token replay → the whole chain is revoked.

The Web suite covers the real browser flow: sign in through the form, navigate, create, edit,
delete, upload a document, scan with OCR, and the assertions that no console error and no
failed request occurs.

---

## 12. Follow-ups carried to later phases

| Item | Phase | Note |
|---|---|---|
| `AllowedHosts` should be tightened to the real production host names | 8 | needs the deployment host names |
| The `OwnResource` policy should also be exercised by a `User`-role browser session | 7 | the API-level test covers the logic; the browser path is not covered yet |
| The bootstrap admin should be forced to change the password on first login | 9 | the account model has no `MustChangePassword` flag yet |
| Audit log of the security events (login, lockout, 401/403) | 8 | the API logs them, but there is no durable audit trail |

---

## 13. Files changed in this phase

```
SRC/UserManagement.Api/Auth/                             # NEW — the whole auth stack
SRC/UserManagement.Api/Controllers/AuthController.cs     # NEW
SRC/UserManagement.Api/Controllers/AppControllerBase.cs   # NEW
SRC/UserManagement.Api/Middleware/AuthorizationFailureHandler.cs  # NEW
SRC/UserManagement.Api/Data/Mongo/MongoDbContext.cs       # accounts + refreshTokens mappings
SRC/UserManagement.Api/Program.cs                        # auth, rate limit, CORS, bootstrap
SRC/UserManagement.Api/UserManagement.Api.csproj          # SkiaSharp 4.158.0
SRC/UserManagement.Api/appsettings.json                  # Auth, RateLimiting sections
SRC/UserManagement.Web/Controllers/AccountController.cs  # NEW
SRC/UserManagement.Web/Controllers/DocumentsController.cs # [Authorize]
SRC/UserManagement.Web/Services/WebSession.cs            # NEW
SRC/UserManagement.Web/Services/AuthApiClient.cs         # NEW
SRC/UserManagement.Web/Services/UsersApiClient.cs        # forwards the bearer token
SRC/UserManagement.Web/Program.cs                        # cookie auth, authorization
SRC/UserManagement.Web/Views/Account/Login.cshtml        # NEW
SRC/UserManagement.Web/Views/Shared/_Layout.cshtml      # the session + the logout form
tools/SeedAdmin/                                          # NEW — the admin management CLI
tools/SqlToMongoMigrator/SqlToMongoMigrator.csproj       # Pkcs 11.0.0
tests/UserManagement.Api.Tests/Infrastructure/TestAuth.cs # NEW
tests/UserManagement.Web.Tests/Infrastructure/TestApiHostBuilder.cs # NEW
.env.example                                              # Auth__* + RateLimiting__*
docs/PHASE-1-SECURITY.md                                  # this file
```
