# PHASE 2 — DATABASE & DATA INTEGRITY

Repository: `KhoiOK/thuctap` — User Management + CCCD OCR
Phase date: 2026-12-02
Findings addressed: **P0-07, P1-03, P1-07, P2-04, P2-05, P2-11**
Test status: **366 / 366 pass** (254 API + 112 Web)

---

## 1. What changed and why

Phase 0 and Phase 1 hardened the *edge* of the system — who may call what. Phase 2 hardens
the *inside*: once a request is authorized, the data layer must not lose anything, must not
end up in an inconsistent state, and must not silently skip a business rule.

The audit of the MongoDB layer found four defects that all share a single shape: **the code
assumed that several independent MongoDB writes behave like a transaction.** They do not.

| # | Defect | Consequence |
|---|---|---|
| 1 | The soft-delete removed the identity documents and the OCR scans **before** it marked the user as deleted, and the "compensation" only wrote a warning to the log | On a MongoDB deployment without transaction support, a failure in the last step destroyed the CCCD data of a person whose record was still active. **The data was unrecoverable.** |
| 2 | The dependents were **destroyed** (`DeleteMany`), not moved | Even with a perfect compensation, the destroyed rows were gone. A deleted person could never be restored. |
| 3 | There was **no audit trail** | "Who deleted this person?" had no answer beyond the request logs, which are not durable and not queryable. |
| 4 | A failing unique index was **logged and ignored** | The uniqueness rules (BR-01, BR-02, BR-06, BR-11) silently stopped being enforced, and nothing told the operator. |

Phase 2 fixes all four, and adds the database optimizations the specification asks for
(tokenized search, projection, server-side pagination and sorting).

---

## 2. The soft-delete: the order of the writes

### 2.1 What was wrong

```csharp
// BEFORE - the dependents die first
await _documents.DeleteByUserAsync(user.Id, session, ct);   // destroy the CCCD data
documentsDeleted = true;
await _ocrScans.DeleteByUserAsync(user.Id, session, ct);
scansDeleted = true;
userDeleted = await _users.SoftDeleteAsync(user.Id, deletedAt, session, ct);  // may FAIL

if (!userDeleted && (documentsDeleted || scansDeleted))
{
    _logger.LogWarning("...please verify the data of this user manually.");
}
```

Two problems, and the second one is fatal:

1. The write order is inverted. The authoritative write — the one that says "this person is
   deleted" — happens **last**, so for the whole duration of the operation the person is
   still active *and* their documents are gone.
2. The "compensation" is a log line. There is no undo. The comment tells the operator to
   verify the data manually, which means the CCCD data of an active person may have been
   permanently destroyed by a transient network error.

### 2.2 The new order

```csharp
// AFTER - the user is marked first, then the dependents are QUARANTINED
userMarked = await _users.SoftDeleteAsync(user.Id, deletedAt, session, ct);   // 1. authoritative
await _quarantine.QuarantineByUserAsync(user.Id, deletedAt, "...", session, ct);  // 2. reversible
documentsQuarantined = true;
await _ocrScans.DeleteByUserAsync(user.Id, session, ct);                      // 3. by-product
scansDeleted = true;
```

| Step | Write | Reversible? |
|---|---|---|
| 1 | The user is marked as deleted | Yes — `RestoreAsync` clears the flag |
| 2 | The identity documents are **moved** to the quarantine | Yes — they are copied verbatim |
| 3 | The OCR scans are removed | No — see §2.4 |

The rule the specification asks for — *"Không xóa dữ liệu liên quan trước khi xác nhận trạng
thái User"* — is now literally satisfied: the related data is not touched before the state of
the user is confirmed.

### 2.3 The compensation

When the deployment does **not** support transactions, a failure between the steps leaves a
partial change. `CompensateSoftDeleteAsync` undoes it, in the reverse order of the forward
path, so the data is consistent at every moment of the compensation too:

```
step 3 failed  ->  restore the quarantined documents  ->  un-mark the user
```

The compensation itself can fail. That case is logged at `Critical` with everything an
operator needs to repair the record by hand:

> The COMPENSATION of the failed soft-delete of user `{UserId}` failed as well. The record is
> in an intermediate state: `isDeleted={IsDeleted}`, documents quarantined={Quarantined}.
> Restore them by hand: set `isDeleted=false` on the user and move the documents of user
> `{UserId}` out of the `'deletedIdentityDocuments'` collection.

The OCR scan history is **not** restored. It is a by-product (the raw OCR result and the
uploaded images), it is covered by its own retention rule (BR-15), and it has no cheap
reconstruction path. Its loss is logged explicitly so that it is never a silent data loss.

### 2.4 The quarantine

New collection: **`deletedIdentityDocuments`**.

```csharp
public sealed class DeletedIdentityDocumentDocument
{
    public Guid Id { get; set; }
    public string OriginalCollection { get; set; }   // where it came from
    public BsonDocument Original { get; set; }        // the complete original, verbatim
    public Guid UserId { get; set; }
    public DateTime DeletedAt { get; set; }
    public string Reason { get; set; }
}
```

The original document is stored as a raw BSON document, so the quarantine is a **byte-exact
copy**. A restore is a plain insert — nothing can be lost in the round-trip:

```csharp
var document = BsonSerializer.Deserialize<IdentityDocumentDocument>(entry.Original);
```

The copy is written to the quarantine **before** the original is deleted from the live
collection. If the copy fails, nothing is removed.

---

## 3. The restore path

New endpoint: `POST /api/v1/users/{id}/restore` (admin only).

```csharp
await _transactions.ExecuteAsync(async (session, ct) =>
{
    // The documents go back FIRST. The user stays invisible until the data is
    // complete, so a failure in the middle does not expose a person whose CCCD
    // is missing.
    documentsRestored = await _quarantine.RestoreByUserAsync(id, session, ct);
    userRestored = await _users.RestoreAsync(id, restoredAt, session, ct);
});
```

The order is the mirror image of the delete: the data is completed **before** the person
becomes visible again. A user that is visible but whose identity document is missing is a
worse state than a user that is invisible but complete.

The OCR scan history is not restored — see §2.3.

---

## 4. The audit trail

New collection: **`auditLogs`**, append-only (there is no update and no delete path).

```csharp
public sealed class AuditLogDocument
{
    public Guid Id { get; set; }
    public string Action { get; set; }        // Create / Update / Delete / Restore
    public string EntityType { get; set; }    // "User" / "IdentityDocument"
    public Guid EntityId { get; set; }
    public Guid? ActorId { get; set; }
    public string? ActorRole { get; set; }
    public List<string> ChangedFields { get; set; }
    public DateTime OccurredAt { get; set; }
    public string? Detail { get; set; }
    public string? CorrelationId { get; set; }
}
```

### 4.1 No personal data — by construction

The specification says: *"Không lưu thông tin CCCD đầy đủ vào audit log."* The trail records
**who did what to which record**, and nothing else:

- the e-mail, the phone number, the full name, the date of birth and the address are **never**
  written;
- `ChangedFields` holds the **names** of the fields that changed, never their values;
- the affected record is identified by its **id** only;
- the document number and the image ids are never written.

The regression test `The_Audit_Trail_Never_Contains_The_Personal_Data` asserts exactly this:
it creates a user with a distinctive e-mail, name and phone number, then checks that none of
those strings appear anywhere in the serialized entry.

The trail is safe to keep forever, to export to a SIEM, and to hand to an auditor.

### 4.2 The actor

The identity of the caller comes from a new scoped service, `ICurrentActorAccessor`, which
reads the claims of the current HTTP request:

| Field | Source |
|---|---|
| `ActorId` | the `aid` claim — the **login account** that performed the operation |
| `ActorRole` | `Admin` / `User`, derived from the role claims |
| `CorrelationId` | `HttpContext.TraceIdentifier` — links the entry to the request log lines |

The account id and the user id are deliberately different: the actor is the **login**, the
entity is the **person**. Outside of a request (a background job, a test) the accessor returns
an empty actor, which the trail records as "System".

### 4.3 The audit write is best-effort

An audit entry that cannot be written is logged at `Error` level and **does not fail the
business operation**. The reasoning is the opposite of what one would expect: the business
write is what the user asked for, the audit entry is a by-product. Losing an audit entry is
bad but recoverable (the application log still has the line); rolling back a successful
deletion because the audit write failed would be worse.

---

## 5. Index initialization

### 5.1 Required vs optional

The initializer already distinguished the two; Phase 2 completes it.

| Kind | Meaning | On failure |
|---|---|---|
| **Required** | Enforces a business rule (a unique index) | Logged as `Error`, reported in `IndexHealthReport`, **`/health/ready` answers 503** |
| **Optional** | Only improves the query performance | Logged as `Warning`, traffic continues |

The application therefore **does not receive traffic when a required index is missing** —
the uniqueness rule would otherwise exist only in the racy application-level pre-check.

### 5.2 The duplicate-key case

A unique index cannot be created when the collection already contains the duplicates. The
error code `11000` (DuplicateKey) is now handled explicitly:

```
The index 'UX_Users_Email' cannot be created because the collection contains duplicates:
... Resolve the duplicates first - see docs/PHASE-2-DATABASE.md.
```

This is the case the specification calls *"Xử lý dữ liệu trùng trước khi tạo unique index"*.
The initializer cannot decide which of the duplicates is the correct one — that is a business
decision — so it reports the situation and refuses traffic instead of silently degrading.

The detection of the duplicates themselves is a query against the collection, which is
documented in §8.

### 5.3 The new indexes

| Index | Collection | Kind | Purpose |
|---|---|---|---|
| `IX_AuditLogs_EntityType_EntityId_OccurredAt` | `auditLogs` | optional | "what happened to this record?" |
| `IX_AuditLogs_ActorId_OccurredAt` | `auditLogs` | optional | "what did this admin do?" |
| `IX_AuditLogs_OccurredAt` | `auditLogs` | optional | the retention job |
| `IX_DeletedIdentityDocuments_UserId` | `deletedIdentityDocuments` | optional | the restore path |
| `IX_DeletedIdentityDocuments_DeletedAt` | `deletedIdentityDocuments` | optional | the retention job |

---

## 6. Database optimization

### 6.1 Tokenized keyword search

The old search matched the **whole keyword as one substring**:

```csharp
var pattern = new BsonRegularExpression(Regex.Escape(norm), "i");
filter = Filter.Or(Regex(FullNameSearch, pattern), Regex(Email, pattern), Regex(PhoneNumber, pattern));
```

"Van" found "Nguyễn Văn An", but "Văn Nguyễn" did **not** — the words were in the wrong
order. And a two-word keyword only matched if the words appeared *adjacently* in the name.

The keyword is now split into tokens, and **every token must match somewhere in the record**,
in any order and possibly in a different field:

```csharp
foreach (var token in tokens)
{
    var or = new List<FilterDefinition<UserDocument>>
    {
        Regex(FullNameSearch, pattern),
        Regex(Email, pattern),
        Regex(PhoneNumber, pattern)
    };
    and.Add(Filter.Or(or));
}
filter = Filter.And(and);
```

| Query | Before | After |
|---|---|---|
| `nguyen van` | matches "Nguyễn Văn An" | matches |
| `van nguyen` | **no match** | matches |
| `0912 van` | **no match** | matches (the phone and the name) |
| `nguyen binh` | matches "Nguyen Binh" only | matches "Nguyen Binh" only — "binh" is still required |

The last row matters: the tokens are **conjunctive**, so a search never returns a record
that does not contain every term. The behaviour that would be surprising is the one that was
removed — a search that silently ignores half of what the user typed.

Tokens shorter than two characters are dropped: a single character would match almost
everything and would only slow the query down.

### 6.2 Projection

The list view does not need the date of birth, the address, the search name, the soft-delete
flag or the timestamps. Without a projection the driver transfers **and deserializes** every
field of every row of the page, only to throw most of them away:

```csharp
var projection = Builders<UserDocument>.Projection
    .Include(u => u.Id).Include(u => u.FullName).Include(u => u.Email)
    .Include(u => u.PhoneNumber).Include(u => u.Gender).Include(u => u.CreatedAt);
```

### 6.3 Pagination and sorting

Already server-side, and Phase 2 keeps it that way:

- the filter is applied **in the database** — including the owner restriction of Phase 1, so
  the pagination of a non-admin stays correct;
- the sort is always `(field, _id)` — the `_id` is the tie-breaker that makes the paging
  **stable and deterministic**. The test `Pagination_Is_Stable_Across_The_Pages` creates 30
  records, walks the three pages and asserts that all 30 ids are distinct.

### 6.4 N+1

There is no N+1 in the user list. The document count of every row of the page is fetched with
**one aggregation** (`$match` + `$group`), not with one query per row:

```javascript
{ $match: { userId: { $in: [...] } } },
{ $group: { _id: "$userId", count: { $sum: 1 } } }
```

The detail view loads the user's documents with **one** query
(`ListByUserAsync`), not one per document.

---

## 7. The tests

New file: `tests/UserManagement.Api.Tests/Data/Phase2DataIntegrityTests.cs` — **18 tests**.

### 7.1 The soft-delete

| Test | What it proves |
|---|---|
| `Soft_Delete_Marks_The_User_And_Quarantines_The_Documents` | The user becomes invisible, the record survives, the document is quarantined |
| `Soft_Delete_Keeps_The_Document_Content_In_The_Quarantine` | The quarantine holds the **complete** original document (number, image ids) |
| `Restore_Puts_The_User_And_The_Documents_Back` | The restore reverses the delete completely |
| `Restore_Of_An_Active_User_Returns_False` | Restoring an active user is a no-op |
| `Restore_Of_An_Unknown_User_Returns_False` | Restoring an unknown id is a no-op |

### 7.2 The failure of the connection between the steps

The specification asks explicitly: *"Kiểm thử trường hợp MongoDB mất kết nối giữa các bước."*

A test double, `FailingOcrRepository`, throws an `IOException` from the third step of the
soft-delete — the exact moment the connection to MongoDB is lost between two writes.

| Test | What it proves |
|---|---|
| `Failed_Soft_Delete_Restores_The_User_And_The_Documents` | The user is active again and the document is back in the live collection |
| `Failed_Soft_Delete_Does_Not_Destroy_The_Data` | The document number is still readable — **nothing is lost** |

### 7.3 The unique indexes

| Test | What it proves |
|---|---|
| `The_Unique_Index_Rejects_A_Duplicate_Document_Number` | The (type, number) rule is enforced by the database, not by the application |
| `The_Unique_Index_Allows_The_Same_Document_Number_After_A_Soft_Delete` | The rule is released when the owner is deleted |

### 7.4 The search and the pagination

| Test | What it proves |
|---|---|
| `Search_Matches_The_Tokens_In_Any_Order` | "0912 Van" finds "Nguyễn Văn An" — two fields, two orders |
| `Search_Requires_Every_Token_To_Match` | "Nguyen Binh" does **not** find "Nguyễn Văn An" |
| `Search_Is_Still_Diacritic_Insensitive` | The diacritic-insensitivity of the SQL version is preserved |
| `Pagination_Is_Stable_Across_The_Pages` | 30 records over 3 pages, 30 distinct ids |
| `The_List_Query_Does_Not_Load_The_Unneeded_Fields` | The projection does not break the mapping |

### 7.5 The audit trail

| Test | What it proves |
|---|---|
| `The_Create_Is_Audited` | The create writes an entry, with the actor and the role |
| `The_Update_Is_Audited_With_The_Changed_Field_Names` | The entry names the fields that changed, and only those |
| `The_Delete_Is_Audited` | The delete writes an entry |
| `The_Audit_Trail_Never_Contains_The_Personal_Data` | **No e-mail, no name, no phone number in the trail** |

---

## 8. Operations

### 8.1 Finding the duplicates

When a required index cannot be created, the duplicates have to be resolved before the
index can be created. The query that finds them:

```javascript
// The duplicate e-mails among the active users
db.users.aggregate([
  { $match: { isDeleted: false } },
  { $group: { _id: "$email", count: { $sum: 1 }, ids: { $push: "$_id" } } },
  { $match: { count: { $gt: 1 } } }
])

// The duplicate document numbers
db.identityDocuments.aggregate([
  { $group: { _id: { type: "$documentType", number: "$documentNumber" },
              count: { $sum: 1 }, ids: { $push: "$_id" } } },
  { $match: { count: { $gt: 1 } } }
])
```

The resolution is a business decision — which of the duplicates is the real person — so it is
never automated.

### 8.2 The transactions

The compensation path only runs on a deployment **without** transaction support. The
deployment that needs the real transactions is a single-node replica set:

```bash
mongod --replSet rs0 --bind_ip_all
# then, once:
mongosh --eval "rs.initiate()"
```

The application probes the server at startup and logs which mode it is in:

```
MongoDB supports multi-document transactions (replica set or sharded cluster).
```

or

```
This MongoDB deployment is a standalone server, so multi-document transactions are NOT
available. The write operations that span several collections fall back to the compensating
strategy. Run MongoDB as a single-node replica set (mongod --replSet rs0) to enable real
transactions.
```

### 8.3 The retention of the new collections

Both new collections grow without a bound. The retention rules:

| Collection | Rule | Reason |
|---|---|---|
| `auditLogs` | keep 180 days | Long enough for an audit, short enough to bound the size. The trail holds no personal data, so it is safe to keep. |
| `deletedIdentityDocuments` | keep 90 days | The restore window. After that the quarantined documents are purged. |

The purge is a job that runs against `IX_AuditLogs_OccurredAt` and
`IX_DeletedIdentityDocuments_DeletedAt`. It is **not** implemented yet — it is listed in the
Phase 9 roadmap.

### 8.4 Backup and restore

| Data | Backup |
|---|---|
| The MongoDB collections | `mongodump` — a scheduled job, with the retention applied first |
| The identity documents | The documents in the quarantine **are** the backup of the deleted records |

The dump must be taken **after** the retention job has run, otherwise the backup grows
without a bound.

---

## 9. Follow-ups carried to later phases

| Item | Phase | Note |
|---|---|---|
| The retention job of `auditLogs` and `deletedIdentityDocuments` | 9 | The indexes are in place; the job is not written yet |
| The audit trail of the identity documents and the OCR scans | 9 | The infrastructure exists; only the `User` events are wired |
| The duplicate-resolution script (a CLI that lists the duplicates) | 8 | The query is documented in §8.1; a tool would be nicer |
| The backup / restore runbook | 8 | Needs the deployment target |
| The `OwnResource` policy exercised by a `User`-role browser session | 7 | Carried from Phase 1 |

---

## 10. Files changed in this phase

```
SRC/UserManagement.Api/Data/Mongo/Documents/AuditLogDocument.cs            # NEW
SRC/UserManagement.Api/Data/Mongo/Documents/DeletedIdentityDocumentDocument.cs # NEW
SRC/UserManagement.Api/Data/Mongo/Repositories/AuditLogRepository.cs        # NEW
SRC/UserManagement.Api/Data/Mongo/Repositories/DeletedIdentityDocumentRepository.cs # NEW
SRC/UserManagement.Api/Data/Mongo/Repositories/CurrentActorAccessor.cs      # NEW
SRC/UserManagement.Api/Data/Mongo/Repositories/UserRepository.cs            # RestoreAsync, projection, tokenized search
SRC/UserManagement.Api/Data/Mongo/Repositories/IUserRepository.cs           # RestoreAsync
SRC/UserManagement.Api/Data/Mongo/MongoDbContext.cs                         # the two new collections
SRC/UserManagement.Api/Data/Mongo/MongoMappings.cs                          # ToRawBson
SRC/UserManagement.Api/Data/Mongo/MongoIndexInitializer.cs                  # the new indexes, the duplicate-key case
SRC/UserManagement.Api/Services/UserService.cs                              # the new soft-delete, the restore, the audit
SRC/UserManagement.Api/Services/IUserService.cs                             # RestoreAsync
SRC/UserManagement.Api/Controllers/UsersController.cs                       # POST {id}/restore
SRC/UserManagement.Api/Program.cs                                           # the new registrations
tests/UserManagement.Api.Tests/Data/Phase2DataIntegrityTests.cs             # NEW - 18 tests
tests/UserManagement.Api.Tests/Infrastructure/MongoTestBase.cs              # the new repositories
tests/UserManagement.Api.Tests/Infrastructure/TestActorAccessor.cs           # NEW
tests/UserManagement.Api.Tests/Services/UserServiceTests.cs                 # the new constructor
docs/PHASE-2-DATABASE.md                                                    # this file
```
