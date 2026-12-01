# Chuyển dữ liệu SQL Server → MongoDB

Tài liệu này mô tả việc chuyển toàn bộ database của ứng dụng User Management từ
**SQL Server + EF Core 10** sang **MongoDB 8.x**, và là runbook cho công cụ
`tools/SqlToMongoMigrator`.

- Thiết kế document model mới: [`docs/Database-Design.md`](Database-Design.md)
- Đặc tả nghiệp vụ (không đổi): [`docs/SRS.md`](SRS.md), [`docs/API-Spec.md`](API-Spec.md)

---

## 1. Tóm tắt quyết định thiết kế

| Quyết định | Lý do |
|---|---|
| **3 collection** thay vì 3 bảng | `users`, `identityDocuments`, `ocrExtractionResults` |
| **String GUID làm `_id`** | UUID không bị đổi khi migrate; route `{id:guid}` của API giữ nguyên |
| **`DateOnly` → chuỗi ISO `"yyyy-MM-dd"`** | BSON không có kiểu chỉ-ngày; một BSON date nửa đêm UTC bị lệch ngày ở múi giờ âm |
| **`DateTime` → BSON Date UTC** | Cùng thời điểm với bản cũ, nhưng có hậu tố `Z` nên rõ ràng |
| **Tách `identityDocuments` khỏi `users`** | Ràng buộc duy nhất `(documentType, documentNumber)` là **toàn hệ thống**, không phải theo user; vòng đời ảnh Cloudinary cũng độc lập |
| **Repository thay cho `DbSet`** | Mọi truy vấn MongoDB nằm trong một chỗ, service không gọi driver |
| **Partial unique index** cho email/SĐT | Tương đương chính xác `CREATE UNIQUE INDEX ... WHERE IsDeleted = 0` |
| **Transaction khi có replica set** | Xóa mềm User ghi 3 collection; fallback "ghi tuần tự + bù trừ" khi standalone |
| **Không lưu binary ảnh** | Ảnh nằm trên Cloudinary, DB chỉ giữ public id |

## 2. Ánh xạ cột → trường BSON

### 2.1. `Users` → `users`

| Cột SQL Server | Kiểu SQL | Trường BSON | Kiểu BSON | Ghi chú |
|---|---|---|---|---|
| `Id` | `uniqueidentifier` | `_id` | string | GUID chuẩn `"D"` |
| `FullName` | `nvarchar(100)` | `FullName` | string | |
| `FullNameSearch` | `nvarchar(100)` | `FullNameSearch` | string | |
| `Email` | `nvarchar(255)` | `Email` | string | luôn chữ thường |
| `PhoneNumber` | `varchar(15)` | `PhoneNumber` | string | đã chuẩn hóa |
| `DateOfBirth` | `date` | `DateOfBirth` | string | `"yyyy-MM-dd"` hoặc `null` |
| `Gender` | `tinyint` | `Gender` | int32 | `null` nếu không xác định |
| `Address` | `nvarchar(500)` | `Address` | string | |
| `IsDeleted` | `bit` | `IsDeleted` | bool | |
| `DeletedAt` | `datetime2` | `DeletedAt` | Date (UTC) | |
| `CreatedAt` | `datetime2` | `CreatedAt` | Date (UTC) | |
| `UpdatedAt` | `datetime2` | `UpdatedAt` | Date (UTC) | |

### 2.2. `IdentityDocuments` → `identityDocuments`

| Cột SQL Server | Kiểu SQL | Trường BSON | Kiểu BSON |
|---|---|---|---|
| `Id` | `uniqueidentifier` | `_id` | string |
| `UserId` | `uniqueidentifier` | `UserId` | string |
| `DocumentType` | `tinyint` | `DocumentType` | int32 |
| `DocumentNumber` | `varchar(20)` | `DocumentNumber` | string |
| `IssuedDate` | `date` | `IssuedDate` | string (`yyyy-MM-dd`) |
| `ExpiryDate` | `date` | `ExpiryDate` | string (`yyyy-MM-dd`) |
| `FrontImagePublicId` | `nvarchar(500)` | `FrontImagePublicId` | string |
| `BackImagePublicId` | `nvarchar(500)` | `BackImagePublicId` | string |
| `FrontImageVersion` | `bigint` | `FrontImageVersion` | int64 |
| `BackImageVersion` | `bigint` | `BackImageVersion` | int64 |
| `FrontImageWidth` | `int` | `FrontImageWidth` | int32 |
| `FrontImageHeight` | `int` | `FrontImageHeight` | int32 |
| `BackImageWidth` | `int` | `BackImageWidth` | int32 |
| `BackImageHeight` | `int` | `BackImageHeight` | int32 |
| `CreatedAt` | `datetime2` | `CreatedAt` | Date (UTC) |
| `UpdatedAt` | `datetime2` | `UpdatedAt` | Date (UTC) |

### 2.3. `OcrExtractionResults` → `ocrExtractionResults`

| Cột SQL Server | Kiểu SQL | Trường BSON | Kiểu BSON |
|---|---|---|---|
| `Id` | `uniqueidentifier` | `_id` | string |
| `UserId` | `uniqueidentifier` | `UserId` | string |
| `ScanId` | `uniqueidentifier` | `ScanId` | string |
| `DocumentType` | `tinyint` | `DocumentType` | int32 |
| `Status` | `tinyint` | `Status` | int32 |
| `FrontImagePublicId` | `nvarchar(500)` | `FrontImagePublicId` | string |
| `BackImagePublicId` | `nvarchar(500)` | `BackImagePublicId` | string |
| `DocumentId` | `uniqueidentifier` | `DocumentId` | string |
| `RawResult` | `nvarchar(max)` | `RawResult` | string |
| `ExtractedFields` | `nvarchar(max)` | `ExtractedFields` | string |
| `ProcessingTimeMs` | `int` | `ProcessingTimeMs` | int32 |
| `ErrorMessage` | `nvarchar(1000)` | `ErrorMessage` | string |
| `CreatedAt` | `datetime2` | `CreatedAt` | Date (UTC) |
| `ExpiresAt` | `datetime2` | `ExpiresAt` | Date (UTC) |

## 3. Ánh xạ index

| SQL Server | MongoDB | Ghi chú |
|---|---|---|
| `PK_Users` | `_id_` | |
| `UX_Users_Email` (filtered) | `UX_Users_Email` (partial) | `partialFilterExpression: { IsDeleted: false }` |
| `UX_Users_PhoneNumber` (filtered) | `UX_Users_PhoneNumber` (partial) | idem |
| `IX_Users_FullName` (filtered) | `IX_Users_FullName` | không partial: filter `IsDeleted` đã có sẵn trong mọi truy vấn |
| `IX_Users_CreatedAt` (filtered) | `IX_Users_CreatedAt` | idem |
| `UX_IdentityDocuments_UserId_DocumentType` | cùng tên | |
| `UX_IdentityDocuments_Type_Number` | cùng tên | |
| `FK_IdentityDocuments_Users` | *(không có)* | MongoDB không có FK — service lo |
| `UX_OcrExtractionResults_ScanId` | cùng tên | |
| `IX_OcrExtractionResults_UserId_CreatedAt` | cùng tên | |
| `IX_OcrExtractionResults_Status_ExpiresAt` | cùng tên | |
| *(mới)* | `IX_Users_Email_Active` | hỗ trợ truy vấn tìm kiếm |
| *(mới)* | `IX_Users_IsDeleted` | hỗ trợ filter active |
| *(mới)* | `IX_IdentityDocuments_UserId` | hỗ trợ liệt kê giấy tờ của user |

### 3.1. Vì sao dùng partial unique index

SQL Server:

```sql
CREATE UNIQUE INDEX UX_Users_Email ON Users(Email) WHERE IsDeleted = 0;
```

MongoDB — cùng một ngữ nghĩa:

```csharp
new CreateIndexOptions<UserDocument>
{
    Name = "UX_Users_Email",
    Unique = true,
    PartialFilterExpression = Builders<UserDocument>.Filter.Eq(u => u.IsDeleted, false)
}
```

Kết quả: email của một user **đã xóa mềm** được dùng lại được, còn hai user đang
hoạt động không thể trùng email. Đây là hành vi giống hệt bản SQL Server.

## 4. Công cụ `SqlToMongoMigrator`

### 4.1. Đặc tính

- **Chạy theo lô** — đọc và ghi theo batch (mặc định 500 document).
- **Idempotent** — mọi dòng được upsert theo GUID (`ReplaceOne` + `IsUpsert`), nên chạy
  lại không tạo dữ liệu trùng.
- **Tái sử dụng đúng code của ứng dụng** — công cụ reference
  `UserManagement.Api` và dùng chính `MongoMappings` + các document POCO, nên shape BSON
  không bao giờ lệch với những gì API đọc.
- **Có `--dry-run`** — báo cáo số dòng mà không ghi gì.
- **Tự verify** — sau khi migrate, so sánh số dòng nguồn/đích và báo `MISMATCH` nếu
  lệch.
- **Dùng chung mapping với test** — đường dẫn `DateOnly` và `DateTime` được xử lý
  y hệt trong test.

### 4.2. Cách dùng

```powershell
dotnet run --project tools/SqlToMongoMigrator -- \
  --sql "Server=localhost;Database=UserManagementDb;Trusted_Connection=True;TrustServerCertificate=True" \
  --mongo "mongodb://127.0.0.1:27017/?replicaSet=rs0" \
  --target-db UserManagementDb
```

| Tuỳ chọn | Ý nghĩa |
|---|---|
| `-s, --sql <conn>` | Connection string SQL Server (bắt buộc) |
| `-m, --mongo <conn>` | Connection string MongoDB (bắt buộc) |
| `-d, --target-db <name>` | Tên database đích (mặc định `UserManagementDb`) |
| `-b, --batch-size <n>` | Số document mỗi lần ghi (mặc định 500) |
| `--since <iso-8601>` | Chỉ migrate dòng thay đổi sau mốc thời gian UTC này |
| `--dry-run` | Chỉ báo cáo, không ghi |
| `--no-overwrite` | Giữ nguyên document đã tồn tại, chỉ insert document mới |
| `--skip-verification` | Bỏ qua bước verify |
| `--drop-target` | Xoá collection đích trước khi ghi (**nguy hiểm**) |
| `-h, --help` | In help |

### 4.3. Ví dụ output

```text
=========================================================
 SQL Server -> MongoDB migration
=========================================================
 Source    : Server=localhost;Database=UserManagementDb;Trusted_Connection=True
 Target    : mongodb://127.0.0.1:27017/?replicaSet=rs0
 Database  : UserManagementDb
 Batch size: 500
 Mode      : WRITE

[1/5] Reading the source counts ...
       Users               : 18
       IdentityDocuments   : 4
       OcrExtractionResults: 0

[2/5] Creating the indexes of the target ...
       Done.

[3/5] Migrating the users ...
       Inserted: 18, updated: 0, unchanged: 0
[4/5] Migrating the identity documents ...
       Inserted: 4, updated: 0, unchanged: 0
[5/5] Migrating the OCR scan records ...
       Inserted: 0, updated: 0, unchanged: 0

Verification ...
       Users                  source       18 = target       18  OK
       IdentityDocuments      source        4 = target        4  OK
       OcrExtractionResults   source        0 = target        0  OK

The migration finished successfully.
```

Chạy lại lần thứ hai cho kết quả `Inserted: 0, updated: 0, unchanged: 18` — chứng minh
tính idempotent.

## 5. Runbook chuyển đổi production

### Bước 1 — Chuẩn bị MongoDB

```powershell
mongod --dbpath C:\data\mongodb --replSet rs0 --bind_ip 127.0.0.1 --port 27017
```

```javascript
// mongosh — chạy một lần
rs.initiate({ _id: "rs0", members: [{ _id: 0, host: "127.0.0.1:27017" }] })
```

Hoặc dùng công cụ có sẵn trong repo (tự chờ node thành `PRIMARY`):

```powershell
dotnet run --project tools/RsInit
```

Đảm bảo `hello` trả về `setName`:

```javascript
db.adminCommand({ hello: 1 }).setName   // phải là "rs0"
```

### Bước 2 — Chạy thử (dry-run)

```powershell
dotnet run --project tools/SqlToMongoMigrator -- --sql "<conn>" --mongo "<conn>" --dry-run
```

### Bước 3 — Migrate vào database staging

```powershell
dotnet run --project tools/SqlToMongoMigrator -- --sql "<conn>" --mongo "<conn>" --target-db UserManagementDb_Staging
```

Kiểm tra bằng `mongosh`:

```javascript
use UserManagementDb_Staging
db.users.countDocuments()
db.identityDocuments.countDocuments()
db.users.getIndexes()
db.users.findOne()
```

### Bước 4 — Chốt chặn ghi trên SQL Server

Chuyển ứng dụng sang chế độ read-only, hoặc dừng ứng dụng, để không có dữ liệu mới
xuất hiện giữa lúc migrate và lúc chuyển traffic.

### Bước 5 — Migrate lần cuối (delta)

```powershell
dotnet run --project tools/SqlToMongoMigrator -- --sql "<conn>" --mongo "<conn>" --target-db UserManagementDb
```

Vì công cụ idempotent, chạy lại toàn bộ cũng được — không cần theo dõi mốc thời
gian. Nếu muốn chỉ migrate phần thay đổi, dùng `--since`.

### Bước 6 — Verify

- Số dòng nguồn = số dòng đích (bước verify của công cụ).
- `GET /api/v1/users?pageSize=100` trả về đúng số user.
- Một user có giấy tờ hiển thị đúng ảnh (public id đã migrate nguyên vẹn).
- Tìm kiếm theo tên không dấu vẫn hoạt động (`FullNameSearch` không đổi).
- Xoá mềm một user thử nghiệm: giấy tờ và bản ghi OCR phải biến mất cùng lúc.

### Bước 7 — Chuyển traffic

```powershell
$env:MONGODB_URI = "mongodb://<host>:27017/?replicaSet=rs0"
```

Cập nhật secret store / user-secrets, **không** commit connection string.

### Bước 8 — Rollback

Trong giai đoạn cắt traffic, rollback chỉ cần:

1. Trả `MONGODB_URI` về connection string cũ (SQL Server) — nếu bạn vẫn giữ bản
   SQL Server.
2. Hoặc dùng `--since` để migrate ngược các thay đổi đã ghi vào MongoDB.

Vì MongoDB là nguồn dữ liệu mới, **hãy giữ SQL Server ở chế độ read-only trong ít
nhất 2 tuần** sau khi cắt traffic.

## 6. Kiểm thử

### 6.1. Test dữ liệu (constraint)

`tests/UserManagement.Api.Tests/Data/DatabaseConstraintTests.cs` chạy trên MongoDB
thật vì partial unique index không thể bị giả lập:

| Test | Ràng buộc |
|---|---|
| `Duplicate_Email_On_Active_User_Is_Rejected` | `UX_Users_Email` |
| `Duplicate_PhoneNumber_On_Active_User_Is_Rejected` | `UX_Users_PhoneNumber` |
| `Email_Can_Be_Reused_After_Soft_Delete` | partial filter |
| `Active_Filter_Hides_Soft_Deleted_Users` | filter active |
| `User_Cannot_Have_Two_Documents_Of_Same_Type` | `UX_IdentityDocuments_UserId_DocumentType` |
| `Duplicate_Document_Number_Across_Users_Is_Rejected` | `UX_IdentityDocuments_Type_Number` |
| `Same_Document_Number_Allowed_For_Different_Document_Types` | uniqueness theo cặp |
| `Deleting_A_User_Does_Not_Delete_Its_Documents_Automatically` | không cascade |

### 6.2. Hạ tầng test

- `MongoTestBase` — mỗi test class một database riêng (`UserManagementDb_Test_<guid>`),
  tạo index thật, drop database khi dispose.
- `TestApiFactory` — override `ConnectionStrings:MongoDb` và `MongoDb:DatabaseName` cho
  mỗi test.
- `MongoTestData` (Web tests) — helper seed/đọc dữ liệu trực tiếp trên collection,
  bao gồm cả document đã xoá mềm (repository giấu chúng).

Biến môi trường `MONGODB_TEST_URI` trỏ tới MongoDB test (mặc định
`mongodb://127.0.0.1:27017`).

## 7. Rủi ro và xử lý

| Rủi ro | Xử lý |
|---|---|
| Dữ liệu mới ghi vào SQL Server sau lúc migrate | Chốt chặn ghi trước bước 5, hoặc chạy lại công cụ (idempotent) |
| Duplicate key khi insert | Đã xử lý: `GlobalExceptionHandler` trả HTTP 409 với thông báo chung, không lộ tên index |
| Mất dữ liệu do transaction không được hỗ trợ | Dùng replica set; nếu không, `MongoTransactionRunner` ghi log cảnh báo khi bù trừ |
| Lệch ngày do múi giờ | `DateOnly` lưu chuỗi ISO → không có chuyển đổi múi giờ |
| Số dòng lệch sau migrate | Bước verify của công cụ báo `MISMATCH` và trả mã lỗi |
| MongoDB không có FK | `UserService.SoftDeleteAsync` xoá tường minh các document phụ thuộc trong transaction |

## 8. Những gì **không** đổi

Hợp đồng API, mã trạng thái HTTP, quy tắc validation, hành vi soft delete, phân
trang / tìm kiếm / sắp xếp, và toàn bộ luồng upload Cloudinary giữ nguyên. Người dùng
cuối không nhận ra khác biệt; khác biệt duy nhất là hạ tầng lưu trữ.
