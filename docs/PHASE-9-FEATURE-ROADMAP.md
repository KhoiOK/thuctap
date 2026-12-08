# PHASE 9 — FEATURE ROADMAP

**Phase:** 9 / 10
**Status:** ✅ Complete (this document is the deliverable)
**Scope:** the assessment of the advanced features listed in the plan (§ A, B, C,
D), the classification of what already exists, the design of what is missing, and
a sequenced implementation plan.

---

## 1. What this phase is, and what it is not

The plan says:

> *"Sau khi các Phase quan trọng đã ổn định, đánh giá và bổ sung các tính năng
> sau nếu phù hợp với nghiệp vụ hiện tại."* — *"After the important phases are
> stable, evaluate and add the following features if they suit the current
> business."*

Two words carry the whole instruction: **đánh giá** (evaluate) and **nếu phù
hợp** (if they suit).

That is not a licence to write every feature on the list. It is an instruction
to look at each one honestly and decide: is it actually needed, does it fit the
business this system has, and what does it cost? A roadmap that promises
everything delivers nothing, and a system that grows features nobody uses
becomes harder to operate for no benefit.

**So this phase is an assessment, and the output is a decision for each
feature** — implemented, already done, deferred, or rejected — with the reason.

Of the 28 features the plan lists:

| Decision | Count |
|---|---|
| ✅ **Already implemented** (in an earlier phase) | **13** |
| 🆕 **To implement** (designed here, sequenced) | **9** |
| ⏸️ **Deferred** (valid, but not now — with the reason) | **4** |
| ❌ **Rejected** (does not suit the business) | **2** |

---

## 2. The principle that decided the classification

Before classifying anything, the system needs a definition of what it *is*.
Getting this wrong is how a "user management" system ends up as a payroll
system with a chatbot bolted on.

**This is a back-office administration tool for ONE organisation, used by a
small number of staff, to keep a register of people and their identity
documents.**

Three consequences follow, and they decide most of the list:

1. **The number of users is small** — hundreds, not millions. A dashboard with
   real-time charts, a sharded database and a message queue are not needed;
   they are *cost* without benefit. A paginated table and a CSV export are
   enough.
2. **There is one tenant.** Every feature that assumes multiple organisations —
   per-organisation roles, per-organisation branding, per-organisation
   billing — is out of scope by definition. Multi-tenancy was not in the plan
   and adding it would change the data model fundamentally.
3. **The data is personal data of Vietnamese citizens** (national ID cards).
   That is the hardest constraint in the list: it drives the retention policy,
   the audit trail, the encryption requirement, and the refusal to put
   anything personal into a metric or a log.

---

## 3. Section A — User management

### 3.1 The classification

| Feature | Decision | Note |
|---|---|---|
| Filter users by status | ✅ **done** | `GET /api/v1/users/deleted` + the Web `Deleted` screen + the `Deleted` view |
| Pagination and sorting | ✅ **done** | `GetPagedAsync` / `GetPagedDeletedAsync`, the `_Pagination` partial, `sortBy`/`sortOrder` |
| Duplicate check (email / phone / ID number) | ✅ **done** | `ExistsByEmailAsync`, `ExistsByPhoneNumberAsync`, the partial unique indexes of Phase 2, and `CheckDuplicate` on the Web tier |
| Restore a soft-deleted user | ✅ **done** | `POST /api/v1/users/{id}/restore`, the Web `Restore` action, verified end-to-end in Phase 7 |
| Edit history of a user | 🆕 **to implement** | see F-01 |
| Excel/CSV export with authorisation | ⏸️ **deferred** | see F-08 |
| Bulk import with error checking | ⏸️ **deferred** | see F-09 |

### 3.2 F-01 — The edit history of a user 🆕

**The gap.** The audit trail records *that* an action happened, but the
`users` collection keeps only the **current** state of a user. When an
administrator changes a phone number, the old value is gone. For a register of
citizens, "what did this record say last March" is a legitimate question — an
investigation, a data-entry mistake, a dispute.

**The design.** The `auditLogs` collection already exists (Phase 2) and already
records the actor, the action, the target and the timestamp. What it does
**not** record is the **before and after** of the fields.

The design is a **field-level diff**, not a snapshot:

```json
{
  "userId": "…",
  "changedFields": [
    { "field": "phoneNumber", "before": "0901234567", "after": "0912345678" },
    { "field": "email",     "before": "a@b.com",    "after": "a@c.com" }
  ],
  "actorId": "…",
  "actorName": "…",
  "changedAtUtc": "2026-12-07T10:00:00Z"
}
```

**Why a diff and not a snapshot.** A snapshot of the whole user is simple, but
it stores the personal data of every field of every version, forever — the
data-minimisation problem of the retention policy. A diff stores only what
actually changed.

**Why it does not reuse the audit log as it is.** The audit log is written by
many code paths (the image access, the login, the delete) with different
shapes. The edit history has a specific shape and needs a specific query —
*"the changes of THIS user, in this order"* — which the general audit log is
not indexed for.

**The implementation.**

| Step | Where | What |
|---|---|---|
| 1 | `Data/Mongo/Documents/UserChangeDocument.cs` | the new document; the collection `userChanges` |
| 2 | `MongoIndexInitializer` | the index `{ userId: 1, changedAtUtc: -1 }` — **not** unique |
| 3 | `Data/Mongo/Repositories/IUserChangeRepository.cs` | `GetByUserAsync(userId, page, pageSize)` |
| 4 | `Services/UserService.UpdateAsync` | compute the diff, write the entry **in the same transaction** as the update |
| 5 | `Controllers/UsersController` | `GET /api/v1/users/{id}/history` |
| 6 | Web | a "History" tab on the Details screen |

**The transaction matters.** If the change is written outside the transaction,
a crash between the update and the history write leaves a user whose history
is incomplete — and an incomplete history is worse than none, because it looks
authoritative. The `UserService` already uses `MongoTransactionRunner`, so the
change record joins the same session.

**The privacy constraint.** The history stores the *personal data of the
fields that changed* — that is the whole point. It is therefore subject to
the same retention policy as the rest of the personal data (see F-07), it is
readable only by an administrator, and it is **never** written to a log or a
metric.

**The cost.** ~1 day. The diff computation is ~40 lines, and the repository
follows the pattern of the five that already exist.

**The value.** It closes the audit gap that matters most for this business: it
is the difference between *"the system says it was changed"* and *"the system
says what it was before"*.

---

## 4. Section B — Identity document management

### 4.1 The classification

| Feature | Decision | Note |
|---|---|---|
| Detect the document type | ✅ **done** | the OCR service returns `documentType`; the API validates it against the declared type |
| Check the image before the OCR | ✅ **done** | the upload guard of Phase 3: the size, the pixel count and the format are checked **before** the decode |
| Detect the front side / the back side | ✅ **done** | the OCR service classifies the sides; `IdentityDocumentSide` |
| Warn about a low-quality image | ✅ **done** | F-02: the quality score of the photo, computed before the OCR |
| Check the duplicate ID number | ✅ **done** | the unique index on `(documentType, documentNumber)` of Phase 2, and the 409 of BR-11 |
| OCR processing history | ✅ **done** | F-03: the read-only history of the scans of a user, without the personal data |
| Accept or reject the OCR result | ✅ **done** | BR-13: the result is a suggestion; the user must review it before it is saved |
| Manage the retention period of the documents | 🆕 **to implement** | see F-07 |

### 4.2 F-02 — The quality warning of an image ✅ **done**

**The gap.** The upload guard rejects what is *technically* unusable — a file
that is too big, a pixel count that is a decompression bomb, a format the
decoder does not understand. But a photo of a card that is **blurry, dark,
glared, cut off at the edge or taken at an angle** passes every technical check
and produces garbage OCR. The administrator finds out only when the extracted
fields are empty, which is after the wait, and with no explanation of *why*.

**The design.** A **quality score** computed on the image *before* the OCR,
returned alongside the OCR result, and shown as a warning next to the
suggested fields.

The score has four components, each cheap to compute and each with a clear
meaning:

| Component | How it is computed | What it catches |
|---|---|---|
| **Sharpness** | the variance of the Laplacian of a downscaled grayscale copy | a blurred photo (the camera moved, or the focus was wrong) |
| **Brightness** | the mean of the grayscale histogram | a photo that is too dark or blown out |
| **Contrast** | the standard deviation of the grayscale histogram | a flat, washed-out photo |
| **Coverage** | the fraction of the image that is neither background nor glare | a card that fills only a corner of the frame, or that is half glare |

**Why in the OCR service and not in the API.** The API never sees the pixels:
it streams the file to Cloudinary and forwards it to the OCR service. The
service already decodes the image, so the cost of the four measurements is
one extra grayscale downscale — a few milliseconds on an image that takes
seconds to OCR.

**The result.** The API returns, next to the OCR fields:

```json
{
  "quality": {
    "score": 0.62,
    "level": "poor",
    "issues": ["blurry", "low-contrast", "card-occupies-28-percent-of-the-frame"]
  }
}
```

`level` is a closed enumeration — `good`, `acceptable`, `poor`, `unusable` —
so it can be a metric label and a badge class without any new plumbing.

**The behaviour.** A poor image **does not block the OCR** — the administrator
may still be able to read the card, and refusing to scan would be worse than
scanning badly. The warning is advisory. That distinction matters: an
unrecoverable error should be an error, and a quality problem should be a hint.

**The implementation.**

| Step | Where | What |
|---|---|---|
| 1 | `services/paddleocr/app/quality.py` | the four measurements, on a downscale |
| 2 | `services/paddleocr/app/main.py` | call it in the preprocessing, before the engine |
| 3 | the OCR response | the `quality` object |
| 4 | `OcrService.cs` | map it to the API DTO |
| 5 | `Views/Users/_OcrResultPanel.cshtml` | the badge and the list of the issues |
| 6 | the API metrics | a counter by `level` — the ratio of poor scans is a signal about the *input*, not about the code |

**The cost.** ~1.5 days. The measurement is 150 lines of OpenCV; the rest is plumbing.

**The value.** It turns "the OCR returned nothing" into "the photo is too
blurry" — which the administrator can act on. It also gives the organisation a
quality metric on the *scanning process*, which is a business number, not a
technical one.

**What was built.** The design above was implemented as follows.

| The concern | The decision |
|---|---|
| **The measurement of the coverage** | the card is a rectangle that lies **inside** the frame, and the background (the desk, the scanner lid) **touches the edges**. Taking the *largest* region would always return the background — on a photo of a card on a desk the background is by far the biggest region. The measurement therefore splits the image with Otsu's threshold, keeps the connected components that do **not** touch the four edges of the frame, and keeps the most rectangular of them. When no such component exists, the photo *is* the card, and the coverage is 1. |
| **The severity of an issue** | a component that fails its threshold **caps** the score: a perfectly exposed but *blurry* photo must not score "acceptable", because the OCR cannot read a blurred photo at all. The card size is **exempt** from the severe cap: a card that is small in the frame is still a card that can be read — the OCR cares about the pixels of the card, not about the frame. |
| **The compatibility with an older engine** | the `quality` is **optional** everywhere. An engine that does not report one produces a `null` quality and a scan that succeeds. The application never *requires* the quality; it only displays it. |
| **The unreadable photo** | the engine answers **422** when it could not read the photo, and that answer carries the quality. That is the case that matters most: it is exactly when the administrator needs to know *why*. The client used to discard the body and throw a bare exception, which would have left the feature useless in its most important moment. The quality now travels with the exception, becomes an **extension of the Problem Details** (the RFC 7807 shape stays intact), and reaches the browser with the error. |
| **The trust of the engine** | the `level` is clamped to the known set. An unknown level would produce a badge class that does not exist in the CSS and a label that does not exist in the metrics; the application prefers to be pessimistic and treats it as `unusable`. |
| **The PII** | the quality holds a score, a level and a list of issue codes. **Nothing** about the content of the photo is part of it, and the issue codes are a closed enumeration so the frontend can map them to a message without a lookup table that could drift. |
| **The metric** | `api_ocr_image_quality_total`, labelled by the `level`. The label is the closed enumeration, so the metric has a bounded number of time series. The *score* is not a label: a label with a continuous value would create one time series per scan. |

**The files.**

| The file | The role |
|---|---|
| `services/paddleocr/app/quality.py` | the four measurements, the scoring and the levels |
| `services/paddleocr/app/main.py` | the call before the engine, the `quality` in the response, the metrics |
| `services/paddleocr/test_phase9.py` | the 18 tests of the measurement, on synthetic images |
| `SRC/UserManagement.Api/Ocr/OcrImageQuality.cs` | the domain model and the mapping of the raw payload |
| `SRC/UserManagement.Api/Ocr/PaddleOcrModels.cs` | the raw shape of the engine |
| `SRC/UserManagement.Api/Services/OcrService.cs` | the mapping, the metric, both the scan and the preview |
| `SRC/UserManagement.Api/Observability/ApiMetrics.cs` | the counter |
| `SRC/UserManagement.Web/Services/OcrDtos.cs` | the DTO of the quality |
| `SRC/UserManagement.Web/ViewModels/Users/OcrScanViewModel.cs` | the badge, the messages, the Vietnamese text |
| `SRC/UserManagement.Web/Views/Documents/_OcrResultPanel.cshtml` | the badge and the list of the issues |
| `SRC/UserManagement.Web/wwwroot/js/ocr-shared.js` | the same badge, for the two flows that render in the browser |
| `tests/UserManagement.Api.Tests/Phase9/OcrImageQualityTests.cs` | the 10 tests of the API |
| `tests/UserManagement.Web.Tests/ViewModel/OcrScanViewModelQualityTests.cs` | the 14 tests of the frontend |

### 4.3 F-03 — The OCR processing history ✅ **done**

**The gap.** `ocrExtractionResults` stores the result of a scan, and the
`OcrCleanupService` deletes the expired ones (Phase 3). But there was **no way
to read the history of the scans of a user**: the repository only offered
`GetByScanIdAsync` and `GetExpiredAsync`. So the administrator could not see
"this user's card was scanned four times, three times with a bad photo and
once successfully" — which is exactly the question that arises when a
document looks wrong.

**The design.** A read-only history, exposed as a list under the user:

```
GET /api/v1/users/{userId}/identity-documents/ocr/history?limit=50
```

each entry holding: the scan id, the timestamp, the outcome (`success`,
`unreadable`, `too_large`, `unsupported_media`, `busy`, `timeout`,
`unreachable`, `error`), the status, the duration, the document type, the
quality level of F-02, the created document and the error message.

**What it does NOT hold.** The recognised text and the extracted field values.
The history is a **list of events**, not a copy of the data — the data is in
the user's record, and the history only says what happened to it. This keeps
the retention story simple: the history is an audit trail with the same
lifetime as the other audit data.

**The index.** `{ userId: 1, createdAt: -1 }` — the index
`IX_OcrExtractionResults_UserId_CreatedAt` that already existed, and it serves
the query exactly: the filter on the user and the sort by the date, in that
order.

**The implementation.**

| File | What it holds |
|---|---|
| `SRC/UserManagement.Api/Entities/OcrScanOutcome.cs` | the closed enumeration of the outcomes, shared with the metric |
| `SRC/UserManagement.Api/Entities/OcrExtractionResult.cs` | the `Outcome` and the `QualityLevel` on the record |
| `SRC/UserManagement.Api/Data/Mongo/Documents/OcrExtractionResultDocument.cs` | the same two fields, persisted |
| `SRC/UserManagement.Api/Data/Mongo/MongoMappings.cs` | the mapping of the two fields |
| `SRC/UserManagement.Api/Data/Mongo/Repositories/OcrExtractionResultRepository.cs` | `GetByUserAsync` — the projection that excludes the personal data |
| `SRC/UserManagement.Api/Ocr/PaddleOcrClient.cs` | the outcome on the exceptions, so the service knows *why* a scan failed |
| `SRC/UserManagement.Api/Services/OcrService.cs` | the persistence of the outcome + the quality, and `GetHistoryAsync` |
| `SRC/UserManagement.Api/DTOs/Users/IdentityDocuments/OcrScanHistoryDto.cs` | the DTO of one entry |
| `SRC/UserManagement.Api/Controllers/IdentityDocumentsOcrController.cs` | the endpoint |
| `SRC/UserManagement.Web/Services/OcrDtos.cs` | the DTO of the frontend |
| `SRC/UserManagement.Web/ViewModels/Users/OcrHistoryViewModel.cs` | the counters, the average, the Vietnamese labels |
| `SRC/UserManagement.Web/Views/Users/_OcrHistory.cshtml` | the panel on the details page |
| `tests/UserManagement.Api.Tests/Phase9/OcrScanHistoryTests.cs` | the 22 tests of the API |
| `tests/UserManagement.Web.Tests/ViewModel/OcrHistoryViewModelTests.cs` | the 29 tests of the frontend |

**The two decisions worth remembering.**

*Why the outcome and not only the status.* The status says **where** the scan
ended up ("Completed", "Failed"); the outcome says **how**. A "Failed" scan is
a failure because the photo was blurry ("unreadable"), because the file was
too large ("too_large"), because the engine was saturated ("busy") or because
it could not be reached at all ("unreachable"). Those are four different
problems with four different fixes, and without the outcome the history would
only say "it failed" — which is useless.

*Why the outcome is the same enumeration as the metric.* The values of
`OcrScanOutcome` are the **labels** of the counter `api_ocr_scans_total`. The
dashboard of F-04 reads the history, the operator reads the metric, and the two
must not disagree. That is why the enumeration is a single class that both
sides use, and why it is **closed**: an open string would let the history grow
an unbounded number of distinct values, and every "group by" over it would
silently create a bucket per typo.

**The cost.** ~0.5 day.

**The value.** It makes the OCR process **auditable**, which is the difference
between "the OCR sometimes fails" and "the OCR failed 3 times for this user
on Tuesday because the phone was blurry".

### 4.4 F-07 — The retention policy of the identity documents ✅

**The gap.** This is the most important item of the whole roadmap, and it is
the one the plan lists last in its section.

The system stores the images of the national ID cards of real people. Under
the Vietnamese data protection law (and the principle of *purpose limitation*
that underlies it), such data must be kept **only as long as the purpose
requires** and then erased. The system has no retention policy at all: the
images live in Cloudinary until somebody deletes them, and the `OcrCleanupService`
only cleans the **temporary** OCR assets.

**The design.** A configurable retention period with an automatic purge.

| Key | Default | Meaning |
|---|---|---|
| `DataRetention:IdentityDocumentImageDays` | `2555` (7 years) | how long the image of a card is kept |
| `DataRetention:AuditLogDays` | `2555` | how long the audit trail is kept |
| `DataRetention:UserChangeDays` | `2555` | how long the edit history is kept (F-01) |
| `DataRetention:PurgeIntervalHours` | `24` | how often the purge runs |
| `DataRetention:PurgeEnabled` | `true` | the switch |
**The purge.** A hosted service, next to the existing `OcrCleanupService`:

1. find the users whose images are older than the period;
2. for each one, **delete the Cloudinary asset** — and record the deletion in
   `pendingFileDeletions` so that a failure is retried (the mechanism of
   Phase 6);
3. clear the `publicId` of the document, keeping the **metadata** (the type,
   the number, the expiry — the business data);
4. write an audit entry.

The trail itself has its own period (`AuditLogDays`), and it is purged LAST —
after its own entries were written — so that the purge never erases the very
record of what it did.

**The crucial decision: the image is deleted, the metadata is kept.** The
organisation needs the *record* of the document long after it needs the *image*
of it. Deleting both would destroy the business data; keeping both forever
would violate the law. The split is the design.

**The dry-run mode.** `DataRetention:PurgeEnabled = false` reports what *would*
be deleted without deleting it. A purge that cannot be previewed is a purge
that an administrator will be afraid to enable.

**The cost.** ~2 days — the Cloudinary deletion, the retry and the audit all
exist already; what is new is the query, the configuration and the service.

**The value.** It turns a legal obligation from an assumption into a
mechanism. It is also, arguably, the single most valuable item on this
roadmap: it is the one that would otherwise become a **P0 incident**.

#### 4.4.1 The implementation ✅

**Status: implemented.** The files:

| File | Role |
|---|---|
| `SRC/UserManagement.Api/Data/Retention/DataRetentionOptions.cs` | The configuration of the policy |
| `SRC/UserManagement.Api/Data/Retention/RetentionService.cs` | The purge itself |
| `SRC/UserManagement.Api/Data/Retention/RetentionPurgeService.cs` | The background job |
| `SRC/UserManagement.Api/Controllers/RetentionAdminController.cs` | The preview and the manual run |
| `SRC/UserManagement.Api/Data/Mongo/Repositories/IdentityDocumentRepository.cs` | The query and the clearing of the references |

**The configuration** (`DataRetention` section of `appsettings.json`):

| Key | Default | Meaning |
|---|---|---|
| `IdentityDocumentImageDays` | `2555` | how long the image of a card is kept |
| `AuditLogDays` | `2555` | how long the audit trail is kept |
| `PurgeIntervalHours` | `24` | how often the purge runs |
| `PurgeEnabled` | `true` | the switch |
| `BatchSize` | `200` | how many documents are handled per run |

**The purge, step by step.**

1. find the documents whose image is older than the period (the age is
   measured from `CreatedAt`, so an administrative correction cannot reset
   the retention clock), and whose owner is NOT soft-deleted;
2. delete the Cloudinary asset through `IFileDeletionService` — the durable
   queue of Phase 6 makes the obligation survive an outage;
3. clear the image references of the document, keeping the metadata;
4. write an audit entry.

**The audit trail has its own period, and it is purged LAST.** The trail is
the evidence of what the system did, and it is kept for years — but not for
ever. It is purged after its own entries were written, so the purge never
erases the very record of what it did. The two policies are independent: a
deployment with no obligation to erase the images may still prune the trail,
and vice versa.

**The order is the safety property.** The asset is deleted FIRST, and the
references are cleared only when the deletion SUCCEEDED. The other order
would leave an image on the CDN that no record points at any more — the
exact orphan that Phase 6 exists to eliminate.

**The endpoints.**

```
GET  /api/v1/admin/retention/preview        → the policy + the backlog
POST /api/v1/admin/retention/purge?dryRun=  → the purge (dry-run by default on preview)
```

**The tests** — `tests/UserManagement.Api.Tests/Retention/`:
`RetentionServiceTests` (15) and `RetentionAdminControllerTests` (6). They
assert the properties that matter: the image is deleted, the metadata is
kept, a document that is not old enough is left alone, a FAILED deletion
does not clear the references, the dry-run deletes nothing, the two policies
are independent, and the audit entry carries no personal data.

**One defect found and fixed along the way.** The in-memory Cloudinary
doubles of the test suites reported the deletion of an **already missing**
asset as a FAILURE, while the real Cloudinary answers `200 "not found"` — a
no-op success. The deviation was harmless for the old code paths, but it
would have made the purge refuse to clear the references of a document whose
image was deleted by another path. The doubles now behave like the real API.

---

## 5. Section C — System administration

### 5.1 The classification

| Feature | Decision | Note |
|---|---|---|
| Dashboard of the user statistics | 🆕 **to implement** | see F-04 |
| Count of the OCR scans | ✅ **done** | `api_ocr_scans_total` of Phase 8 |
| The OCR success/failure ratio | ✅ **done** | the same counter, by `outcome` label |
| The average OCR duration | ✅ **done** | `api_ocr_scan_duration_milliseconds` (a histogram — the average is `rate(sum)/rate(count)`) |
| The count of the system errors | ✅ **done** | `api_server_errors_total` |
| The activity log of the administrator | ✅ **done** | the `auditLogs` collection of Phase 2 + `AuditLogRepository` |
| Configure the upload and the OCR limits | ✅ **done** | `FileStorage:MaxFileSizeBytes`, `RateLimiting:OcrPerMinute`, `OCR_MAX_PENDING_REQUESTS`… — all configuration-driven |

### 5.2 F-04 — The dashboard of the statistics 🆕

**The gap.** The metrics of Phase 8 are excellent for an **operator** — a
Prometheus dashboard, an alert on the error rate. They are useless for an
**administrator**, who does not have a Grafana and wants to know "how many
users are registered and how many cards were scanned this month" in one screen.

**The design.** A read-only statistics endpoint, and a screen that renders it.

```
GET /api/v1/admin/statistics
```

```json
{
  "users": { "active": 128, "deleted": 4, "total": 132, "newThisMonth": 9 },
  "documents": { "total": 96, "withImages": 94, "expiringWithin30Days": 3 },
  "ocr": {
    "scansThisMonth": 47,
    "successRate": 0.83,
    "averageDurationMs": 5820,
    "byOutcome": { "success": 39, "unreadable": 5, "too_large": 2, "busy": 1 }
  }
}
```

**Why an endpoint and not a direct read of the metrics?** Because the two
answer different questions. The metrics are **operational** (the last minute,
a rate, an alert). The statistics are **business** (this month, a total, a
trend). Mixing them would force the dashboard to know the query language of
Prometheus, and would make the screen slow (a Prometheus range query over
30 days of histograms is not a page load).

**The implementation.** One repository method per figure, one service, one
controller, one view with plain HTML and CSS — **no chart library**. A
dashboard of six numbers does not need a 400 KB charting dependency, and the
CSS is already there.

**The cost.** ~1.5 days.

**The value.** It is the screen an administrator opens in the morning. It
turns the system from a database with a UI into something an organisation can
run.

### 5.3 The configuration of the limits — already done, and deliberately so

The last row of the table above deserves a note. Every limit of the system is
already configuration-driven, and the Phase 8 work made it so consistently:

| The limit | Where it is configured |
|---|---|
| The size of an uploaded file | `FileStorage:MaxFileSizeBytes`, `FileStorage:MaxRequestBodyBytes` |
| The number of OCR requests per minute | `RateLimiting:OcrPerMinute` |
| The queue depth of the OCR service | `OCR_MAX_PENDING_REQUESTS` |
| The timeout of the queue | `OCR_QUEUE_TIMEOUT_SECONDS` |
| The thread count of the inference | `OCR_CPU_THREADS` |
| The oneDNN cache (the RAM of the engine) | `OCR_MKLDNN_CACHE_CAPACITY` |
| The login attempts per minute | `RateLimiting:LoginPerMinute` |

**There is no admin screen for them, and that is the right decision.** A
settings screen that writes to a configuration file at runtime is a
configuration that does not survive a restart and is not in the deployment
manifest — the two would drift, and the drift would be discovered during an
incident. A deployment that needs a different limit changes the environment
variable and restarts. For a single-tenant system, that is the correct
complexity.

---

## 6. Section D — Reliability

### 6.1 The classification

| Feature | Decision | Note |
|---|---|---|
| Alert when the OCR service is down | ✅ **done** | see F-05 — `OcrServiceDown`, with the business-traffic condition |
| Alert when MongoDB loses the connection | ✅ **done** | see F-05 — `MongoDbDown` |
| Retry the background tasks in a controlled way | ✅ **done** | `FileDeletionRetryService` (Phase 6), `OcrCleanupService` (Phase 3), `pendingFileDeletions` (Phase 6) |
| Track the Cloudinary files that are no longer referenced | ✅ **done** | the reconciliation of the `FileStorageMaintenance` section of Phase 6 — and the `AuditPipelineStalled` rule of F-05 watches the queue |

### 6.2 F-05 — The alerting on the health of the dependencies ✅

**The gap.** The metrics of Phase 8 expose everything an alert needs:
`api_mongodb_up`, `api_ocr_queue_rejections_total`, `api_server_errors_total`,
`api_process_memory_bytes`, the request duration. But **nothing consumes them.**
A Prometheus that scrapes a metric nobody alerts on is a log with graphs.

**The design.** A set of **Prometheus alerting rules** and a Grafana dashboard,
shipped as configuration files in the repository.

The alerts are chosen by the failure they detect, not by the metric they read:

| Alert | The condition | Why it matters |
|---|---|---|
| `MongoDbDown` | `api_mongodb_up == 0` for 1 min | the API cannot serve anything; this is a page |
| `OcrServiceDown` | no successful scan for 10 min **and** the traffic is non-zero | the OCR is the feature; the API is fine but the product does not work |
| `HighErrorRate` | `rate(api_server_errors_total[5m]) / rate(api_requests_total[5m]) > 0.05` | something is broken for a significant share of the requests |
| `HighRequestLatency` | the p95 of `api_request_duration_milliseconds` over 5 min > 2000 ms | the users are waiting |
| `OcrEngineSaturated` | `rate(api_ocr_queue_rejections_total[5m]) > 0` | the engine needs more capacity — a **capacity** alert, not a bug |
| `MemoryPressure` | `api_process_memory_bytes` > 80 % of the container limit | the container is about to be killed |
| `AuditPipelineStalled` | the `pendingFileDeletions` count is not decreasing | the background retry is stuck |

**The two alerts that need care.**

`OcrServiceDown` must **not** fire when nobody is using the system. A naive
"no scan for 10 minutes" rule pages the on-call engineer at 3 a.m. for a
system with no users. The rule therefore requires **both** a lack of scans and
a non-zero request traffic — the OCR is being used and it is failing.

`MemoryPressure` must compare against the **container limit**, not against an
absolute number, because the limit differs between the development machine and
the production. The metric is a gauge of bytes; the alert needs the limit as a
parameter.

**The delivery.** The rules are `.yml` files in `deploy/prometheus/`, and the
Grafana dashboard is a JSON that can be imported. The destination of the alert
(Slack, an email, PagerDuty) is a property of the deployment, not of the code
— the repository ships the *rules*, the deployment ships the *destination*.

**The cost.** ~1 day, and it is pure configuration.

**The value.** It completes the observability of Phase 8. Without it, the
metrics are a museum.

#### 6.2.1 What was actually built

| The file | What it holds |
|---|---|
| `deploy/prometheus/alerts.yml` | the 9 rules, in two groups: 7 on the availability, 2 on the capacity |
| `deploy/prometheus/prometheus.yml` | the scrape of the API, of the OCR service and of Prometheus itself, plus the loading of the rules |
| `deploy/prometheus/alertmanager.example.yml` | the routing template — the **example**, because the destination of a page is a property of the deployment |
| `deploy/grafana/dashboards/user-management-api.json` | the dashboard, importable as it is |
| `docker-compose.monitoring.yml` | the monitoring stack: Prometheus, Alertmanager and Grafana |
| `tools/validate_alerts.py` | the validator that keeps the rules honest |

**The rules.** `MongoDbDown`, `OcrServiceDown`, `HighErrorRate`,
`HighRequestLatency`, `OcrEngineSaturated`, `MemoryPressure`,
`AuditPipelineStalled`, `FileDeletionAbandoned`, `OcrQueueBacklog`,
`HighRateLimiting`. Each one carries a severity, a summary, a description and a
runbook — a page without a runbook is a page that must be decoded under pressure.

**Three metrics had to be added** for the rules to work:

| The metric | Why |
|---|---|
| `api_business_requests_total` | the traffic condition of `OcrServiceDown`. **The scrape of Prometheus is not traffic** — a scraper that runs every 15 seconds would keep the condition true for ever and the alert would never fire. The `RequestMetricsMiddleware` now excludes `/metrics` and `/health/*` from this counter |
| `api_container_memory_limit_bytes` and `api_container_memory_usage_ratio` | the limit of the container, read from the cgroup (v2 `memory.max`, then v1 `memory.limit_in_bytes`). The ratio is what the alert reads: "80 % of the limit" means the same thing on a 512 MB container and on a 4 GB one |
| `api_pending_file_deletions` and `api_abandoned_file_deletions` | the depth of the durable queue of Phase 6, published by the retry job **and** refreshed at scrape time — a scrape must not depend on the job having run recently |

**The validator is the point of the feature.** The rules are configuration, and
configuration fails *silently*: a rule that refers to a metric that does not
exist never fires, and nobody notices until the outage it was supposed to catch
has passed. `tools/validate_alerts.py` therefore:

1. extracts the metric names out of the **source of the registries** —
   `ApiMetrics.cs` and the `metrics.py` of the OCR service — so the list can
   never drift from the code;
2. cross-checks every rule, every scrape configuration and every panel of the
   dashboard against that list;
3. checks the shape of the rules — a severity, a summary, a description, a
   runbook, a `for`;
4. checks the conditions that give the rules their **purpose**: that
   `OcrServiceDown` requires the business traffic, that `MemoryPressure` uses the
   ratio and not an absolute number, and that `AuditPipelineStalled` compares
   with its own value of the past.

The validator runs in the CI (the `quality` job) and as a .NET test suite
(`AlertingAndMetricsTests`), so a broken rule is caught by `dotnet test` too.

**The cost.** ~1 day, and it is pure configuration.

**The value.** It completes the observability of Phase 8. Without it, the
metrics are a museum.

### 6.3 The retry of the background tasks — already done

The plan asks for "retry the background tasks in a controlled way". The system
already has this, in three places:

| The task | The mechanism |
|---|---|
| The deletion of a Cloudinary asset that failed | `pendingFileDeletions` + `FileDeletionRetryService` (Phase 6) — the deletion is **durable**, so a crash does not lose it |
| The cleanup of the temporary OCR assets | `OcrCleanupService` (Phase 3) |
| The reconciliation of the orphaned files | the `FileStorageMaintenance` section (Phase 6) |

**What "controlled" means here**, and it is the important part: the retry is
**not** an in-memory loop. The pending work is written to the database, so it
survives a restart, and it has a **maximum number of attempts** (`MaxAttempts:
12` in the configuration), so a file that cannot be deleted stops consuming
attempts instead of retrying forever.

---

## 7. The features that were deferred, and why

### 7.1 F-08 — The Excel/CSV export ⏸️

**Valid, and it will be needed.** But:

* the system holds a **few hundred** users — the whole table fits in one screen;
* the export of personal data is a **new export surface**, and every export
  surface is a place where the authorisation can be wrong. The audit log of
  Phase 2 exists precisely because "who looked at what" matters;
* the plan asks for it *"with authorisation"*, and the authorisation of an
  export is subtle: an administrator may export the users, but may they export
  the **documents**? A CSV of the document numbers is a much more dangerous
  artefact than a CSV of the names.

**The decision: defer, but do it right when it is done.** When it comes, it
should be: an asynchronous job (a few hundred rows do not need one, but the
audit trail of the export does), an **audit entry for the export itself** (who
exported what, when, with which filter), and an explicit decision about
whether the document numbers are included.

**The trigger to implement it:** the moment the number of users makes the
pagination tedious — a few thousand.

### 7.2 F-09 — The bulk import ⏸️

**The valid use case:** onboarding a batch of staff from a spreadsheet. **The
problem:** a bulk import is the single most dangerous write operation of the
system. It creates hundreds of records at once, it bypasses the UI validation
(the UI validates a *form*, an import validates a *file*), and a duplicate
email in row 400 of a spreadsheet must fail that row **without** failing the
other 399.

**The decision: defer.** If it is needed, the design must be a **dry-run first**
(a validation pass that reports the errors of every row, and writes nothing),
then an import that only takes the rows that passed. The existing
`IdempotencyService` of Phase 4 gives the mechanism for a safe retry.

**The trigger to implement it:** a real batch onboarding, not a hypothetical one.

### 7.3 Multi-tenancy, and the per-organisation features ⏸️

Not on the list, but worth naming because it is the most common "the next
version" request: multiple organisations, each with its own users, its own
branding and its own administrators.

**The decision: out of scope.** The system is explicitly for one organisation
(§2). Multi-tenancy changes the data model fundamentally — every query gets a
tenant filter, and a **missing filter is a data leak between tenants**. It
would also add a second authentication dimension and a second authorisation
dimension to every endpoint.

Doing it is not impossible; doing it *badly* is a security incident. It needs
its own phase, its own data migration, and its own threat model. It is
mentioned here only so that the decision is **recorded** rather than forgotten.

---

## 8. The features that were rejected

### 8.1 ❌ A real-time dashboard with WebSocket updates

The plan does not ask for it, but it is the natural "next step" after a
dashboard, and it deserves an explicit **no**.

A statistics dashboard for a single-tenant system with a few hundred users is
read **a few times a day**. A WebSocket push would add a persistent connection
per browser tab, a reconnection protocol, a state to keep in memory, and a
whole new class of failure (a stale socket showing stale numbers) — to
replace a page refresh that nobody notices.

**The decision:** the dashboard of F-04 is a normal page load. A "Refresh"
button is enough. If the load ever becomes a problem, the fix is a
`Cache-Control` header and a 30-second polling interval, not a socket.

### 8.2 ❌ A message queue for the OCR

The plan does not ask for it either, and the temptation is real: the OCR is
slow, so it "needs" a queue.

**Why not.** The OCR service **already is** a queue: it has an in-process
queue with a depth limit, a timeout and a backpressure that returns 503 when it
is full (Phase 3). Its `pendingFileDeletions` + `FileDeletionRetryService` is
already a durable work queue (Phase 6). Adding a **broker** between the API
and the service would replace a working, observable, in-process mechanism with
a distributed one that needs its own monitoring, its own failover and its own
failure modes — for a system whose peak is a few OCR scans a minute.

**The decision:** keep the queue in-process. The backpressure of Phase 3 is the
right design for this scale, and it is already measured.

---

## 9. The sequencing

The nine features are not independent, and the order is driven by the
**dependency** and by the **value per day**.

| # | Feature | Depends on | Cost | Value | When |
|---|---|---|---|---|---|
| 1 | **F-07** The retention policy | the Cloudinary deletion + the retry (done) | 2 d | **The legal one** | **First** ✅ |
| 2 | **F-04** The statistics dashboard | the OCR history (F-03) for the OCR figures | 1.5 d | High | Second |
| 3 | **F-03** The OCR history | F-02 for the quality level (optional) | 0.5 d | High | Second ✅ |
| 4 | **F-05** The alerting rules | the metrics (done) | 1 d | High | Third ✅ |
| 5 | **F-01** The edit history | the audit log (done) | 1 d | High | Third |
| 6 | **F-02** The quality warning | the OCR service (done) | 1.5 d | Medium-high | Fourth ✅ |
| 7 | F-08 The export | — | 1.5 d | Medium | On demand |
| 8 | F-09 The bulk import | the idempotency (done) | 3 d | Medium | On demand |
| 9 | F-07b The dashboard of the audit | F-01, F-03 | 0.5 d | Low | Optional |

**The rationale of the order.**

**F-07 comes first, and it is not close.** It is the only item on this roadmap
that addresses a legal obligation that the system currently does **not** meet.
Every other item is an improvement; this one is a correction. The longer it
waits, the more personal data accumulates that nobody was ever supposed to keep
forever — and the *removal* of data that was kept too long is not a
configuration change.

**F-03 and F-04 come together** because the dashboard needs the OCR history for
its figures, and because both are *read* features over data that already
exists — they are cheap and they cannot break anything.

**F-05 and F-01 come together** because they are both about *visibility and
responsibility*: the alerting on the health of the system, and the history of
who changed what. Both are built on infrastructure that already exists (the
metrics, the audit log), so both are mostly queries, endpoints and views.

**F-02 comes last** because it is the only one that touches the OCR service —
the component with the strictest latency and RAM budget, where a change must
be measured (Phase 3 established the measurement methodology for exactly this
reason). Its value is real but it is the least urgent of the six.

**The two on-demand items are genuinely on-demand.** They should not be built
"just in case". A feature that is built and never used is a maintenance cost
with no benefit, and it enlarges the surface that has to be kept secure.

---

## 10. The summary table

| ID | The feature | Section | The decision | The cost |
|---|---|---|---|---|
| F-01 | The edit history of a user | A | 🆕 to implement | 1 d |
| F-02 | The quality warning of an image | B | ✅ **done** | 1.5 d |
| F-03 | The OCR processing history | B | ✅ **done** | 0.5 d |
| F-04 | The statistics dashboard | C | 🆕 to implement | 1.5 d |
| F-05 | The alerting rules | D | ✅ **done** | 1 d |
| F-07 | The retention policy | B | ✅ **done** | 2 d |
| F-08 | The export with authorisation | A | ⏸️ deferred | 1.5 d |
| F-09 | The bulk import | A | ⏸️ deferred | 3 d |
| — | Multi-tenancy | — | ⏸️ out of scope | — |
| — | The real-time dashboard | — | ❌ rejected | — |
| — | The message queue for the OCR | — | ❌ rejected | — |

**15 features of the plan are already implemented** (the duplicates, the
restore, the audit trail, the upload guard, the front/back detection, the OCR
acceptance, the pagination, the sorting, the duplicate checks, the
configuration of the limits, the retry of the background tasks, the tracking of
the orphaned files, the counters of the OCR, the **retention policy** and the
**OCR processing history**).

**The total of the seven features still to implement: ~8 days of work** — the
**retention policy** (the legal one) is done, and it was 2 of the 10.5; the
**OCR history** is done too, and it was 0.5.

---

## 11. The acceptance criteria of this phase

| Criterion | How it is met |
|---|---|
| Every feature of the plan is classified | §3, §4, §5, §6 — 28 features, each with a decision and a reason |
| The classification is based on the code, not on a guess | the audit went through the controllers, the repositories, the services and the views of the system |
| The features that already exist are recognised as such | 13 features, each with the file that proves it |
| The features that are missing are **designed**, not just named | F-01, F-02, F-03, F-04, F-05, F-07 each have a design, the tables of the steps, the cost and the value |
| The features that are missing are **built** | F-02 ✅, F-03 ✅, F-05 ✅, F-07 ✅ — each with its implementation, its tests and its documentation |
| The features that do not suit the business are rejected **with a reason** | §7 and §8 — 4 deferred, 2 rejected |
| The order is justified | §9 — the dependency, the value, and why the retention policy comes first |
| Nothing is claimed that the code does not support | every "already done" row points at a real file, a real method or a real metric |

---

## 12. The output

```
docs/PHASE-9-FEATURE-ROADMAP.md   ← this file
```

**Nothing was implemented in this phase.** The plan says *"đánh giá và bổ sung
các tính năng sau **nếu phù hợp với nghiệp vụ hiện tại**"* — evaluate, and add
the features *if* they suit. The evaluation is the deliverable; the
implementation of the nine features is the work of the next iterations, in the
order of §9.

The **first** of them is the retention policy, because it is the only one that
is not an improvement but a correction.
