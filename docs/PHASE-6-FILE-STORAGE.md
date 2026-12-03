# PHASE 6 — CLOUDINARY & FILE STORAGE RELIABILITY

**Phase:** 6 / 10
**Status:** ✅ Complete
**Scope:** the file storage of the identity document images — the Cloudinary client,
the upload / download / delete paths, the background cleanup jobs and the
reconciliation of the assets that live on the CDN.

---

## 1. The starting point

Phase 0 audited the file storage and found one structural problem and two smaller
ones.

### The structural problem: a failed delete was forgotten

The application removes the **database row first** and the **Cloudinary asset
second**. That order is deliberate and correct — the database is the source of truth,
and an image that survives is recoverable while a database row that is gone is not —
but it has a consequence that the old code did not handle:

```
   DELETE /api/v1/users/{id}/identity-documents/{id}
        │
        ├─ 1. MongoDB: the document row is deleted        ← the row is gone
        └─ 2. Cloudinary: the asset is deleted            ← ✗ FAILS (outage)
                    │
                    └─ the image stays on the CDN, and NOTHING points at it any more
```

The failure was logged and swallowed. The consequence was a **permanent, invisible
copy of somebody's identity document** on the CDN:

* no database row points at it, so the application never reports it;
* nothing retries the delete, so it is never removed;
* the reconciliation did not exist, so nobody could even find it.

Audit finding **P1-08** described it exactly:

> Cloudinary deletion failures are logged but never retried … a Cloudinary outage
> during a delete leaves a durable retry record; after the outage the asset is
> removed; a reconciliation report lists orphans.

Three paths had this shape:

| Path | What it does | Phase 0 |
|---|---|---|
| `IdentityDocumentService.DeleteAsync` | deletes the row, then the two assets of the document | **P1-08** |
| `UserService.SoftDeleteAsync` | soft-deletes the user, then the assets of all of their documents | **P1-08** |
| `OcrService` / `OcrCleanupService` | deletes the temporary images of a scan | retried hourly, **but only for the OCR assets** (**P2-04**) |

### The smaller findings

| # | Finding |
|---|---|
| **P2-03** | `DownloadAsync` buffered the whole image in memory (fixed in Phase 4) |
| **P2-04** | `OcrCleanupService` had a **hard-coded** `TimeSpan.FromHours(1)` interval, and it only cleaned the OCR assets — a file orphaned by P1-08 had **no** cleanup path at all |
| — | The upload compensation existed, but it was **best-effort** too: a failed delete of an upload that was never linked left the same orphan |
| — | The public id is built from a caller-supplied prefix and a caller-supplied folder path, and **neither was sanitized** — a prefix could inject a path segment or a query string into the delivery URL |
| — | There was **no reconciliation**: nothing could answer "which images are on the CDN but not referenced any more?" |

---

## 2. The file state machine

The specification asks for the file lifecycle to be explicit:

```
   Pending ──upload──► Uploaded ──link to a record──► Linked ──delete──► Deleted
      │                   │                            │
      │                   │                            │
      └───────────────────┴────────────────────────────┘
              a failure at any step → the file goes back to Pending
                        (and the queue remembers it)
```

The two middle states are the ones the specification cares about most, because they
are exactly where the data can be lost:

| State | Meaning | Where it lives | How a failure is handled |
|---|---|---|---|
| **Pending** | the upload is known but not finished | the request itself | the compensation deletes the asset |
| **Uploaded** | the asset is on the CDN but nothing points at it yet | the `pendingFileDeletions` queue | the queue record IS the state |
| **Linked** | a live record points at the asset | the identity document | — |
| **Deleted** | the asset is gone | nowhere | — |

The state is **not** a column on the business record. It is derived from two facts:

* the asset exists on the CDN;
* a live record points at it.

The only state that has to be **stored** is the transition out of `Uploaded` — the
moment where the asset exists but nothing points at it. That is the
`pendingFileDeletions` collection.

---

## 3. What changed

### 3.1 The durable deletion queue (P1-08)

**New collection: `pendingFileDeletions`** (`SRC/UserManagement.Api/Data/Mongo/Documents/PendingFileDeletionDocument.cs`)

One document per asset whose deletion has not been completed:

| Field | Meaning |
|---|---|
| `PublicId` / `PublicIdKey` | the asset. `PublicIdKey` carries the **unique** index |
| `Reason` | a technical marker: `DocumentDelete`, `DocumentReplace`, `UserSoftDelete`, `UploadCompensation` |
| `OwnerId` | the id of the record that owned the asset — an id, never personal data |
| `CreatedAt` / `LastAttemptAt` / `AttemptCount` / `LastError` | the retry bookkeeping |
| `AbandonedAt` | set when the record has exhausted its attempts |

**New service: `FileDeletionService`** (`SRC/UserManagement.Api/FileStorage/FileDeletionService.cs`)

Every delete of a business asset now goes through it. The order is the whole point:

```csharp
// STEP 1 - the obligation becomes durable BEFORE the attempt.
await _pending.EnqueueAsync(id, reason, ownerId, cancellationToken);

// STEP 2 - the attempt.
var failed = await TryDeleteAsync(id, cancellationToken);

if (failed.Count == 0)
{
    // STEP 3 - the obligation is discharged.
    await CompleteAsync(id, cancellationToken);
    return true;
}

// STEP 4 - the record stays in the queue with its attempt counter.
```

Writing the record **before** the attempt is what closes the hole:

| Failure point | Old behaviour | New behaviour |
|---|---|---|
| Before the delete | the asset stays on the CDN forever | the record is already in the queue → the retry job removes it |
| During the delete | the asset stays on the CDN forever | the record is in the queue → the retry job removes it |
| After the delete, before the queue entry is removed | the asset is gone, the queue entry lingers | one harmless extra delete attempt later (Cloudinary reports a missing asset as a success) |
| The queue write itself fails | — | logged at **Error** level; the delete is attempted anyway (losing the asset is no worse than losing the queue entry) |

The queue is **idempotent**: the unique index on `PublicIdKey` means two delete paths
that race, or a retry that runs while the original request is still in flight, create
**one** record, not two. Without it the second record would stay in the queue forever
because the first one already removed it.

### 3.2 The retry job

**`SRC/UserManagement.Api/FileStorage/FileDeletionRetryService.cs`** — a
`BackgroundService` that drains the queue.

| Aspect | Value | Why |
|---|---|---|
| Interval | 5 minutes (`FileStorageMaintenance:RetryInterval`) | fast enough to recover from an outage quickly, slow enough not to hammer the API |
| Batch size | 100 (`BatchSize`) | a bounded unit of work |
| Max attempts | 12 (`MaxAttempts`) | a deletion that keeps failing for days is a **configuration** problem, not a transient outage |
| Startup delay | 30 seconds (`StartupDelay`) | the application needs to finish starting up |

The job never deletes an asset that a live record points at: **the queue only holds
assets whose record is already gone**. That is the rule that makes the job safe.

When a record exhausts its attempts it is **abandoned**, not deleted: it leaves the
retry queue but stays in the collection, so the reconciliation report can still list it
as a permanent orphan. Silently dropping it would recreate the original problem.

### 3.3 The reconciliation report

**`SRC/UserManagement.Api/FileStorage/FileReconciliationService.cs`**

It answers the question *"which images are on the CDN but not referenced by any record
any more?"* from two directions:

| Direction | What it does |
|---|---|
| **From the CDN** | `GET /resources/image/{type}/{folder}` lists the assets of the folder; each one is checked against the public ids the **live** records hold |
| **From the queue** | every pending and every abandoned deletion is an orphan by definition |

The rule that makes the report safe: **an asset that a live record references is
never reported as an orphan**. The report is a diagnostic — it never deletes anything.
A report that deleted could remove an asset that a live record points at (for example
because the listing was truncated), and that would be a data-loss bug.

The soft-deleted users are excluded from the "referenced" set on purpose: their assets
are **supposed** to be gone, so an asset that belongs to a soft-deleted user is an
orphan, not a false positive.

**New endpoint:** `GET /api/v1/admin/file-storage/reconciliation` (admin only) returns
the report; `GET /api/v1/admin/file-storage/queue-status` returns the cheap counters
that a monitoring system can poll.

### 3.3.1 The operator's page

**`SRC/UserManagement.Web/Controllers/FileStorageAdminController.cs`** +
**`Views/FileStorageAdmin/Index.cshtml`**

An endpoint that only a machine reads does not help the person who has to act on it.
The page at **`/Admin/FileStorage`** renders the same report for an operator:

* four stat cards — the orphans, the deletions that are waiting, the ones that were
  abandoned, and the assets that are still in use;
* the table of the orphans with the public id, the state and the size;
* the **healthy** state when there is nothing to clean up.

Two properties are deliberate:

* **the page never deletes anything.** It is a report; the removals are the business
  of the delete paths and of the background retry job. A page that deleted could
  remove an asset that a live record points at;
* **the page carries no personal data.** It shows public ids and technical reasons —
  never a name, a document number or a date of birth. The page is about *assets*, not
  about people.

The page is reachable from the sidebar ("Vận hành → Đối soát file").

### 3.4 The Cloudinary asset listing

**`CloudinaryStorage.ListAssetsAsync`** — the listing that makes the reconciliation
possible.

| Aspect | Decision |
|---|---|
| Endpoint | `GET https://api.cloudinary.com/v1_1/{cloud}/resources/image/{type}/{folder}` |
| The `type` | `authenticated` when the secure delivery is on, `upload` otherwise — the assets were uploaded with that type, so listing the other one would show **nothing** |
| The signature | the same signed-parameter rule as the other calls (the query parameters are signed) |
| On failure | an **empty list**, never an exception — the reconciliation is a diagnostic and a broken listing must not break the application |
| When the storage is not configured | no call at all |

### 3.5 Every delete path now goes through the queue

| Path | Before | After |
|---|---|---|
| `IdentityDocumentService.DeleteAsync` | `_cloudinary.DeleteAsync` — best-effort | `_deletions.DeleteManyAsync(..., ReasonDocumentDelete, userId)` |
| `IdentityDocumentService.UpdateAsync` (the old assets) | `_cloudinary.DeleteAsync` — best-effort | `ReasonDocumentReplace` |
| `IdentityDocumentService.CreateAsync` / `UpdateAsync` (the upload compensation) | `_cloudinary.DeleteAsync` — best-effort | `ReasonUploadCompensation` |
| `UserService.SoftDeleteAsync` | `_cloudinary.DeleteAsync` — best-effort | `ReasonUserSoftDelete` |
| `OcrService` (the failed scan / the failed confirm) | `_cloudinary.DeleteAsync` — best-effort | `ReasonUploadCompensation` |
| `OcrCleanupService` (the expired scans) | `_cloudinary.DeleteAsync` — retried hourly | the queue **and** the hourly retry |

### 3.6 The OCR cleanup interval is configurable (P2-04)

```csharp
// Before - hard-coded inside the job:
private static readonly TimeSpan Interval = TimeSpan.FromHours(1);

// After - a setting:
public TimeSpan CleanupInterval { get; set; } = TimeSpan.FromHours(1);
```

A deployment that stores the temporary images in another region, or that has to
satisfy a shorter retention, no longer has to change the code and rebuild the image.

### 3.7 The names are normalized

The public id ends up in a delivery URL and in a CDN path, so the parts of it that
come from the caller are sanitized:

```csharp
internal static string NormalizeAssetPrefix(string? prefix)
internal static string NormalizeFolderSegment(string? folder)
```

| Input | Output |
|---|---|
| `front` | `front` |
| `front/1` | `front-1` |
| `../etc/passwd` | `etc-passwd` |
| `front?x=1` | `front-x-1` |
| `front\r\nX-Injected: 1` | `front-X-Injected-1` |
| `""` / `///` | `asset` |

The folder path is split on the slash and every segment is sanitized the same way, so
the result never starts with a slash and never contains a `..`.

### 3.8 The credentials stay secret

The API secret is read from the configuration and is used in **exactly two** places:
the request signature and the delivery-URL signature. It is never logged, never
returned and never written to a record. The error messages that Cloudinary produces
are surfaced — they are the difference between "401" and a fixable configuration
error — and they never contain the secret.

---

## 4. The configuration

```json
"Cloudinary": {
    "CleanupInterval": "01:00:00"
},
"FileStorageMaintenance": {
    "RetryInterval": "00:05:00",
    "BatchSize": 100,
    "MaxAttempts": 12,
    "StartupDelay": "00:00:30",
    "RunReconciliation": true
}
```

| Setting | Default | Meaning |
|---|---|---|
| `Cloudinary:CleanupInterval` | 1 h | how often the expired temporary OCR images are removed |
| `FileStorageMaintenance:RetryInterval` | 5 min | how often the pending-deletion queue is drained |
| `FileStorageMaintenance:BatchSize` | 100 | how many records one run processes |
| `FileStorageMaintenance:MaxAttempts` | 12 | how many failed attempts a record gets before it is abandoned |
| `FileStorageMaintenance:StartupDelay` | 30 s | how long the job waits before its first run |

---

## 5. The verification

### 5.1 The new tests

```
tests/UserManagement.Api.Tests/Phase6/FileDeletionQueueTests.cs        the durability contract
tests/UserManagement.Api.Tests/Phase6/FileDeletionRetryServiceTests.cs   the retry job
tests/UserManagement.Api.Tests/Phase6/FileReconciliationServiceTests.cs the report
tests/UserManagement.Api.Tests/FileStorage/CloudinaryAssetListingTests.cs  the listing
tests/UserManagement.Api.Tests/FileStorage/CloudinaryNamingTests.cs      the normalization
```

The central assertion of the phase:

```csharp
[Fact]
public async Task A_Failed_Delete_Leaves_A_Durable_Record_In_The_Queue()
{
    var cloudinary = new FlakyCloudinary();
    cloudinary.Seed("asset-1");
    cloudinary.FailDeleteFor.Add("asset-1");

    var deleted = await service.DeleteAsync("asset-1", FileDeletionService.ReasonDocumentDelete);

    deleted.Should().BeFalse("the delete did not succeed");

    var records = await _pending.ListPendingAsync();
    records.Should().HaveCount(1);
    records[0].PublicId.Should().Be("asset-1");
}
```

and the negative property that keeps the report safe:

```csharp
[Fact]
public async Task An_Asset_That_A_Live_Record_References_Is_Not_An_Orphan()
{
    // ...
    report.Orphans.Should().BeEmpty("both assets are referenced by a live record");
}
```

### 5.2 The result

```
UserManagement.Api.Tests:  315 tests, 315 passed
UserManagement.Web.Tests:  142 tests, 142 passed
```

**Every test of both suites passes.**

> The suites need a MongoDB replica set. Point them at a local one with:
>
> ```bash
> # Windows
> set MONGODB_URI=mongodb://127.0.0.1:27017/?replicaSet=rs0
> set MONGODB_TEST_URI=mongodb://127.0.0.1:27017/?replicaSet=rs0
> ```

---

## 6. The files

### New

```
SRC/UserManagement.Api/Data/Mongo/Documents/PendingFileDeletionDocument.cs   the durable record
SRC/UserManagement.Api/Data/Mongo/Repositories/PendingFileDeletionRepository.cs  the queue
SRC/UserManagement.Api/FileStorage/FileDeletionService.cs            the durable delete
SRC/UserManagement.Api/FileStorage/FileDeletionRetryService.cs       the background job
SRC/UserManagement.Api/FileStorage/FileReconciliationService.cs      the orphan report
SRC/UserManagement.Api/Controllers/FileStorageAdminController.cs    the admin endpoints
SRC/UserManagement.Web/Controllers/FileStorageAdminController.cs  the operator's page
SRC/UserManagement.Web/ViewModels/Users/FileStorageAdminViewModel.cs
SRC/UserManagement.Web/Views/FileStorageAdmin/Index.cshtml
tests/UserManagement.Api.Tests/Phase6/FileDeletionQueueTests.cs
tests/UserManagement.Api.Tests/Phase6/FileDeletionRetryServiceTests.cs
tests/UserManagement.Api.Tests/Phase6/FileReconciliationServiceTests.cs
tests/UserManagement.Api.Tests/FileStorage/CloudinaryAssetListingTests.cs
tests/UserManagement.Api.Tests/FileStorage/CloudinaryNamingTests.cs
tests/UserManagement.Api.Tests/Infrastructure/TestFileDeletionService.cs
tests/UserManagement.Web.Tests/BrowserFileStorageAdminTests.cs    the page, in a real browser
```

### Changed

```
SRC/UserManagement.Api/Data/Mongo/MongoDbContext.cs               the new collection
SRC/UserManagement.Api/Data/Mongo/MongoIndexInitializer.cs         the new indexes
SRC/UserManagement.Api/Data/Mongo/Repositories/IIdentityDocumentRepository.cs  the reconciliation listing
SRC/UserManagement.Api/Data/Mongo/Repositories/IdentityDocumentRepository.cs
SRC/UserManagement.Api/FileStorage/ICloudinaryStorage.cs           ListAssetsAsync
SRC/UserManagement.Api/FileStorage/CloudinaryStorage.cs            the listing + the normalization
SRC/UserManagement.Api/FileStorage/CloudinaryOptions.cs            CleanupInterval
SRC/UserManagement.Api/Services/IdentityDocumentService.cs         the delete paths
SRC/UserManagement.Api/Services/UserService.cs                     the soft-delete path
SRC/UserManagement.Api/Services/OcrService.cs                      the upload compensation
SRC/UserManagement.Api/Ocr/OcrCleanupService.cs                    the configurable interval + the queue
SRC/UserManagement.Api/Program.cs                                 the registrations
SRC/UserManagement.Api/appsettings.json                           the new sections
SRC/UserManagement.Web/Program.cs                                 the attribute routing
SRC/UserManagement.Web/Services/UsersApiClient.cs                the report client
SRC/UserManagement.Web/Services/ApiDtos.cs                       the report DTOs
SRC/UserManagement.Web/Views/Shared/_Layout.cshtml               the sidebar entry
tests/UserManagement.Web.Tests/Infrastructure/TestApiHostBuilder.cs   the Phase 6 registrations
tests/UserManagement.Web.Tests/Infrastructure/BrowserTestHarness.cs   the attribute routing
```

---

## 7. The findings of the phase

| # | Finding | Resolution |
|---|---|---|
| P6-01 | A Cloudinary delete that failed was logged and forgotten — a permanent, invisible copy of an identity document stayed on the CDN (P1-08) | The durable queue + the retry job — §3.1, §3.2 |
| P6-02 | The orphaned assets were **not discoverable** — nothing could list them | The reconciliation report + the admin endpoint + the operator's page — §3.3 |
| P6-03 | The OCR cleanup interval was hard-coded and it only cleaned the OCR assets — a file orphaned by P1-08 had no cleanup path at all (P2-04) | The interval is a setting, and every delete path now uses the queue — §3.5, §3.6 |
| P6-04 | The upload compensation was best-effort too — a failed delete of an upload that was never linked left the same orphan | It goes through the queue — §3.5 |
| P6-05 | The public id was built from a caller-supplied prefix and folder path without sanitizing them | `NormalizeAssetPrefix` + `NormalizeFolderSegment` — §3.7 |
| P6-06 | There was no way to list the assets of a folder, so the reconciliation had no input | `ListAssetsAsync` — §3.4 |
| P6-07 | The credentials could have leaked through a log line or an error message | Verified: the secret is used in exactly two places and is never logged — §3.8 |

---

## 8. How to verify

```bash
# The application
cd SRC/UserManagement.Api
dotnet run

# The reconciliation report (admin token required)
curl -H "Authorization: Bearer $TOKEN" \
     http://localhost:5080/api/v1/admin/file-storage/reconciliation

# The queue counters
curl -H "Authorization: Bearer $TOKEN" \
     http://localhost:5080/api/v1/admin/file-storage/queue-status

# The queue itself
mongosh --eval 'db.getSiblingDB("UserManagementDb").pendingFileDeletions.find()'

# The operator's page (start the Web application too)
# http://localhost:5000/Admin/FileStorage

# Simulate an outage: stop the network, delete a document, watch the record appear
# in the queue, restore the network and wait for the retry job (5 minutes).
```

---

## 9. What is left

The file storage is now **durable and observable**. Two things remain outside the
scope of this phase and are picked up later:

* **the storage quota** — the limit on the size of an image is enforced per file
  (`FileStorage:MaxFileSizeBytes`), but there is no **per-account** quota and no
  **total** quota on the Cloudinary side. That is a product decision, not a
  reliability one;
* **the CDN cost** — the `type=authenticated` delivery protects the images, but every
  image view is proxied through the API, so the bandwidth cost grows with the traffic.
  It is documented here so that Phase 8 (monitoring) knows to watch it.
