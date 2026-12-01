# Database Design – User Management

- **Database:** MongoDB 8.x
- **Driver:** `MongoDB.Driver` 3.14.1 (strongly-typed repositories)
- **Approach:** Document model + idempotent index creation on startup
- **Timezone:** Lưu thời gian UTC
- **Primary key:** string GUID (`_id`, canonical `"D"` format)

> **Migration history:** this document was rewritten when the project moved from
> SQL Server / EF Core 10 to MongoDB. The relational model it replaces is documented in
> `docs/MongoDB-Migration.md`, together with the mapping of every column to its BSON
> field and the runbook of the SQL Server → MongoDB migration.

## 1. Quy ước thiết kế

1. Tên collection dùng camelCase số nhiều (`users`, `identityDocuments`, `ocrExtractionResults`).
2. Khóa chính GUID được sinh từ ứng dụng và lưu dạng **chuỗi** ở trường `_id`
   (định dạng chuẩn `"D"`). Chuỗi được chọn để UUID không bị đổi trong lúc migrate
   và để route binding `{id:guid}` của API không thay đổi.
3. Các trường thời gian dùng **BSON Date** (UTC, độ chính xác mili-giây), ngoại trừ
   ngày sinh / ngày cấp / ngày hết hạn dùng **chuỗi ISO `"yyyy-MM-dd"`** — BSON không
   có kiểu "chỉ ngày" và một BSON date nửa đêm UTC bị lệch sang hôm trước ở múi giờ
   âm.
4. Enum lưu dạng số trong document, API truyền chuỗi.
5. **Database không lưu binary của ảnh** — chỉ lưu Cloudinary public id.
6. Không dùng cascade delete: `UserService` xóa tường minh các document phụ thuộc.
7. User bị xóa mềm bằng `IsDeleted`.
8. Email và số điện thoại chỉ phải duy nhất trong nhóm User chưa bị xóa.
9. Mỗi User tối đa một giấy tờ cho mỗi loại.
10. Tên trường trong document giữ **PascalCase** (khớp với tên thuộc tính C#) để
    ánh xạ không cần ConventionPack; chỉ `_id` là ngoại lệ theo quy ước của MongoDB.

## 2. Collection `users`

| Trường | Kiểu BSON | Null | Ràng buộc / mô tả |
|---|---|---|---|
| `_id` | string (GUID "D") | No | PK, sinh ở ứng dụng |
| FullName | string | No | Họ tên |
| FullNameSearch | string | No | Họ tên chuẩn hóa để tìm kiếm không dấu |
| Email | string | No | Lưu chữ thường |
| PhoneNumber | string | No | Số điện thoại đã chuẩn hóa |
| DateOfBirth | string (`yyyy-MM-dd`) | Yes | Ngày sinh |
| Gender | int32 | Yes | 1=Male, 2=Female, 3=Other |
| Address | string | Yes | Địa chỉ |
| IsDeleted | bool | No | `false` mặc định |
| DeletedAt | Date (UTC) | Yes | Thời điểm xóa mềm UTC |
| CreatedAt | Date (UTC) | No | Thời điểm tạo UTC |
| UpdatedAt | Date (UTC) | Yes | Thời điểm cập nhật UTC |

### 2.1. Chuẩn hóa FullNameSearch

- Trim khoảng trắng đầu/cuối.
- Chuyển về chữ thường.
- Bỏ dấu tiếng Việt.
- Chuyển `đ` thành `d`.
- Chuẩn hóa khoảng trắng liên tiếp.
- Tính lại khi tạo hoặc cập nhật FullName.

Không dùng giá trị do Frontend gửi để gán trực tiếp cho `FullNameSearch`; Backend tự tính.

### 2.2. Chuẩn hóa Email

- Trim.
- Chuyển chữ thường.
- Validate định dạng.
- Kiểm tra trùng không phân biệt hoa thường.
- Unique index chỉ áp dụng cho User chưa xóa.

### 2.3. Chuẩn hóa PhoneNumber

- Loại khoảng trắng, dấu chấm và dấu gạch ngang.
- Đổi `+84` hoặc `84` thành `0`.
- Validate theo BR-02.
- Lưu giá trị chuẩn hóa.
- Unique index chỉ áp dụng cho User chưa xóa.

## 3. Collection `identityDocuments`

| Trường | Kiểu BSON | Null | Ràng buộc / mô tả |
|---|---|---|---|
| `_id` | string (GUID "D") | No | PK, sinh ở ứng dụng |
| UserId | string (GUID "D") | No | Tham chiếu `users._id` |
| DocumentType | int32 | No | 1=CCCD, 2=CMND, 3=Passport |
| DocumentNumber | string | No | Số giấy tờ đã chuẩn hóa |
| IssuedDate | string (`yyyy-MM-dd`) | Yes | Ngày cấp |
| ExpiryDate | string (`yyyy-MM-dd`) | Yes | Ngày hết hạn |
| FrontImagePublicId | string | No | Cloudinary public id ảnh trước/trang thông tin |
| BackImagePublicId | string | Yes | Null với Passport |
| FrontImageVersion | int64 | Yes | Cloudinary version, dùng để dựng ETag |
| BackImageVersion | int64 | Yes | Cloudinary version |
| FrontImageWidth | int32 | Yes | Metadata hiển thị |
| FrontImageHeight | int32 | Yes | Metadata hiển thị |
| BackImageWidth | int32 | Yes | Metadata hiển thị |
| BackImageHeight | int32 | Yes | Metadata hiển thị |
| CreatedAt | Date (UTC) | No | Thời điểm tạo UTC |
| UpdatedAt | Date (UTC) | Yes | Thời điểm cập nhật UTC |

### 3.1. Quy tắc DocumentType

| Giá trị DB | Giá trị API | Quy tắc ảnh |
|---:|---|---|
| 1 | CCCD | Front + Back |
| 2 | CMND | Front + Back |
| 3 | Passport | Front, Back phải null |

### 3.2. Chuẩn hóa DocumentNumber

- Trim khoảng trắng.
- CCCD: đúng 12 chữ số.
- CMND: 9 hoặc 12 chữ số.
- Passport: chuyển chữ hoa, 6–9 ký tự chữ cái hoặc số.
- Số giấy tờ phải duy nhất theo cặp `(DocumentType, DocumentNumber)` **trên toàn hệ thống**.
- Việc kiểm tra phải được thực hiện ở Backend và bảo vệ bằng unique index trong database.

## 4. Collection `ocrExtractionResults`

Audit trail của các lần quét OCR. Dùng để `confirm` một lần quét và để job dọn dẹp
xóa ảnh tạm (BR-15).

| Trường | Kiểu BSON | Null | Ràng buộc / mô tả |
|---|---|---|---|
| `_id` | string (GUID "D") | No | PK |
| UserId | string (GUID "D") | No | Tham chiếu `users._id` |
| ScanId | string (GUID "D") | No | Handle công khai của lần quét, unique toàn hệ thống |
| DocumentType | int32 | No | 1=CCCD, 2=CMND, 3=Passport |
| Status | int32 | No | Trạng thái lần quét (Completed / Failed / Confirmed / Expired) |
| FrontImagePublicId | string | Yes | Ảnh tạm trong thư mục `tmp/` |
| BackImagePublicId | string | Yes | Ảnh tạm trong thư mục `tmp/` |
| DocumentId | string (GUID "D") | Yes | Giấy tờ được tạo từ lần quét |
| RawResult | string | Yes | JSON thô của engine OCR |
| ExtractedFields | string | Yes | JSON các trường đã trích xuất |
| ProcessingTimeMs | int32 | Yes | Thời gian xử lý |
| ErrorMessage | string | Yes | Thông báo lỗi |
| CreatedAt | Date (UTC) | No | Thời điểm tạo UTC |
| ExpiresAt | Date (UTC) | Yes | Hạn xóa ảnh tạm |

## 5. Quan hệ

```text
users
  |
  | 1
  |
  | 0..3
  v
identityDocuments

users
  |
  | 1
  |
  | 0..n
  v
ocrExtractionResults
```

- Một User có từ 0 đến 3 IdentityDocuments.
- `identityDocuments.UserId` tham chiếu `users._id`.
- **MongoDB không có foreign key.** Tính toàn vẹn tham chiếu do tầng ứng dụng đảm bảo:
  `UserService.SoftDeleteAsync` xóa tường minh các document phụ thuộc trong cùng một
  transaction.
- Xóa mềm User không xóa document `users` khỏi database.

## 6. Index và constraint

| Tên | Collection / trường | Loại | Điều kiện / mục đích |
|---|---|---|---|
| `_id_` | users(_id) | Primary key | Định danh User |
| UX_Users_Email | users(Email) | Unique **partial** | `isDeleted = false` |
| UX_Users_PhoneNumber | users(PhoneNumber) | Unique **partial** | `isDeleted = false` |
| IX_Users_FullName | users(FullName, _id) | Compound | Hỗ trợ sắp xếp theo tên |
| IX_Users_CreatedAt | users(CreatedAt, _id) | Compound | Sắp xếp mặc định (`createdAt desc`) |
| IX_Users_Email_Active | users(Email) | Single field | Hỗ trợ phần equality của truy vấn tìm kiếm |
| IX_Users_IsDeleted | users(IsDeleted) | Single field | Hỗ trợ filter "chỉ user đang hoạt động" |
| `_id_` | identityDocuments(_id) | Primary key | Định danh giấy tờ |
| UX_IdentityDocuments_UserId_DocumentType | identityDocuments(UserId, DocumentType) | Unique | Tối đa một loại giấy tờ / User |
| UX_IdentityDocuments_Type_Number | identityDocuments(DocumentType, DocumentNumber) | Unique | Số giấy tờ duy nhất theo loại, toàn hệ thống |
| IX_IdentityDocuments_UserId | identityDocuments(UserId) | Single field | Liệt kê giấy tờ của một User |
| `_id_` | ocrExtractionResults(_id) | Primary key | Định danh bản ghi quét |
| UX_OcrExtractionResults_ScanId | ocrExtractionResults(ScanId) | Unique | Handle công khai của lần quét |
| IX_OcrExtractionResults_UserId_CreatedAt | ocrExtractionResults(UserId, CreatedAt desc) | Compound | Lịch sử quét của User |
| IX_OcrExtractionResults_Status_ExpiresAt | ocrExtractionResults(Status, ExpiresAt) | Compound | Drove job dọn dẹp (BR-15) |

Toàn bộ index được tạo bởi `MongoIndexInitializer` khi ứng dụng khởi động. Thao tác
`createIndex` của MongoDB là **idempotent** nên có thể gọi lại ở mọi lần boot. Nếu
tạo index thất bại, ứng dụng vẫn khởi động (ghi log lỗi) để vận hành viên có thể
kết nối và sửa.

### 6.1. Partial unique index (soft delete)

EF Core không có khái niệm "global query filter" cho MongoDB, nên hai cơ chế tương
đương được dùng:

**a) Filter "chỉ user đang hoạt động"** — repository luôn thêm điều kiện
`IsDeleted == false` vào mọi truy vấn thông thường:

```csharp
private static FilterDefinition<UserDocument> ActiveFilter
    => Builders<UserDocument>.Filter.Eq(u => u.IsDeleted, false);
```

**b) Unique index có điều kiện** — `partialFilterExpression` loại các document đã
xóa mềm khỏi ràng buộc duy nhất:

```csharp
new CreateIndexOptions<UserDocument>
{
    Name = "UX_Users_Email",
    Unique = true,
    PartialFilterExpression = Builders<UserDocument>.Filter.Eq(u => u.IsDeleted, false)
}
```

Đây là tương đương chính xác của:

```sql
CREATE UNIQUE INDEX UX_Users_Email ON Users(Email) WHERE IsDeleted = 0;
```

Những nghiệp vụ đặc biệt cần truy cập dữ liệu đã xóa phải gọi rõ ràng
`GetByIdAsync(id, includeDeleted: true)` — không được vô tình bỏ qua filter.

> **Lưu ý về `isDeleted`:** cờ này là `bool` không nullable và luôn được ghi tường
> minh, nên `partialFilterExpression` không bao giờ âm thầm bỏ sót document. Tương
> tự, `email` và `phoneNumber` là chuỗi không rỗng — một chuỗi rỗng vẫn là một giá
> trị khác `null`, nên không tạo lỗ hổng "nhiều giá trị thiếu".

### 6.2. Không chỉ kiểm tra trùng ở tầng ứng dụng

`UserService` kiểm tra trùng trước khi ghi để trả về thông báo lỗi thân thiện
(409), **nhưng** ràng buộc thật sự do unique index của MongoDB bảo vệ — hai request
đồng thời có thể cùng vượt qua bước kiểm tra trong ứng dụng. `GlobalExceptionHandler`
bắt `MongoWriteException` / `MongoBulkWriteException` có category `DuplicateKey` và
trả về HTTP 409 mà không làm lộ tên index hay giá trị bị trùng.

## 7. Tìm kiếm, phân trang và sắp xếp

| Khía cạnh | SQL Server (cũ) | MongoDB (mới) |
|---|---|---|
| Tìm theo tên | `FullNameSearch LIKE '%kw%'` (collation không phân biệt hoa thường) | `Regex(FullNameSearch, /kw/i)` |
| Tìm theo email | `Email LIKE '%kw%'` | `Regex(Email, /kw/i)` |
| Tìm theo SĐT | `PhoneNumber = @p OR PhoneNumber LIKE '%kw%'` | `Regex(PhoneNumber, /kw/i)` + `In(PhoneNumber, candidates)` |
| Sắp xếp | `ORDER BY FullName, Id` | `Sort.FullName, Sort.Id` |
| Phân trang | `OFFSET @skip ROWS FETCH NEXT @take` | `Skip(n).Limit(n)` |
| Đếm | `COUNT(*)` | `CountDocuments(filter)` |

- Từ khóa được `Regex.Escape` trước khi đưa vào regex để ký tự đặc biệt được so
  khớp theo nghĩa đen, giống hành vi của `LIKE`.
- Chuẩn hóa từ khóa (bỏ dấu, chữ thường) giống hệt bản SQL Server.
- `_id` luôn là khóa sắp xếp thứ hai để phân trang **ổn định và xác định**.
- Số giấy tờ của từng dòng trong bảng được lấy bằng **một** aggregation `$group`
  (`IIdentityDocumentRepository.CountByUsersAsync`) — bản SQL Server dùng JOIN + GROUP BY.

## 8. Giao dịch đa document

MongoDB chỉ hỗ trợ multi-document transaction trên **replica set** hoặc **sharded
cluster**; một `mongod` standalone không hỗ trợ.

`MongoTransactionRunner` dò server một lần bằng lệnh `hello`:

- Có `setName` (replica set) hoặc `msg == "isdbgrid"` (sharded) → dùng
  `IClientSessionHandle.WithTransactionAsync` với `readConcern: Snapshot`,
  `writeConcern: Majority`, `readPreference: Primary`.
- Không có → chạy tuần tự và **bù trừ** (compensating strategy): các bước ghi được
  sắp xếp để bước có thể hoàn tác đến trước, và nếu bước cuối thất bại thì các
  bước trước được ghi log cảnh báo để vận hành viên kiểm tra.

Các thao tác nhiều collection của ứng dụng:

| Nghiệp vụ | Các collection bị ghi |
|---|---|
| Xóa mềm User | `users`, `identityDocuments`, `ocrExtractionResults` |
| Confirm một lần quét OCR | `identityDocuments`, `ocrExtractionResults` |

## 9. Lưu trữ ảnh

### 9.1. Nguyên tắc

**MongoDB không bao giờ lưu binary ảnh.** Collection `identityDocuments` chỉ giữ
Cloudinary public id (`FrontImagePublicId`, `BackImagePublicId`) cùng version và kích
thước để dựng ETag.

### 9.2. Cấu trúc thư mục trên Cloudinary

```text
user-management/
  identity-documents/
    {userId}/
      {documentId}/
        front-{guid}
        back-{guid}
  tmp/
    {scanId}/
      front-{guid}
      back-{guid}
```

- `{guid}` được sinh mới cho mỗi lần upload.
- Extension chỉ được xác định từ nội dung ảnh đã xác minh.
- Không dùng tên file client gửi để xây dựng đường dẫn.
- Đường dẫn lưu trong DB là public id tương đối so với folder gốc.

### 9.3. Quy tắc upload

- JPG/JPEG/PNG.
- Tối đa 5 MB mỗi ảnh.
- Tối đa 8.000 × 8.000 pixel.
- Kiểm tra magic bytes.
- Không tin Content-Type hoặc extension của client.
- Nên loại bỏ EXIF.
- Không tải toàn bộ ảnh lớn vào bộ nhớ nếu có thể xử lý bằng stream.
- Không để đường dẫn file vật lý xuất hiện trong API response.

### 9.4. Thứ tự ghi và xóa

**Thêm giấy tờ**

1. Validate metadata và file.
2. Ghi file mới lên Cloudinary.
3. Ghi document vào MongoDB (trong transaction).
4. Nếu ghi DB thất bại, xóa file mới.

**Thay ảnh**

1. Ghi file mới.
2. Cập nhật public id trong MongoDB.
3. Xóa file cũ.
4. Nếu cập nhật DB thất bại, xóa file mới và giữ ảnh cũ.

**Xóa giấy tờ/User**

1. Xóa document giấy tờ (hoặc đánh dấu User đã xóa).
2. Commit transaction.
3. Xóa asset liên quan.
4. Nếu xóa asset thất bại, ghi log và xử lý dọn dẹp sau.

## 10. Thời gian

- Lưu `CreatedAt`, `UpdatedAt`, `DeletedAt` theo UTC dưới dạng BSON Date.
- Dùng `TimeProvider` được inject để thuận tiện kiểm thử.
- Ngày sinh, ngày cấp, ngày hết hạn dùng `DateOnly` ở C# và lưu thành chuỗi ISO
  `"yyyy-MM-dd"` trong MongoDB.
- Chuyển đổi UTC+7 chỉ ở lớp hiển thị.
- Khi kiểm tra ngày hết hạn, sử dụng ngày hiện tại theo múi giờ nghiệp vụ
  `Asia/Ho_Chi_Minh`.

> Bản SQL Server lưu `datetime2` không có múi giờ và ứng dụng luôn ghi UTC, nên giá
> trị là **cùng một thời điểm**; bản MongoDB chỉ làm rõ thêm bằng hậu tố `Z`.

## 11. Lớp dữ liệu và cấu hình

### 11.1. Document POCO

| Lớp | Collection |
|---|---|
| `UserDocument` | `users` |
| `IdentityDocumentDocument` | `identityDocuments` |
| `OcrExtractionResultDocument` | `ocrExtractionResults` |

### 11.2. Repository (tầng truy cập dữ liệu duy nhất)

| Interface | Implementation |
|---|---|
| `IUserRepository` | `UserRepository` |
| `IIdentityDocumentRepository` | `IdentityDocumentRepository` |
| `IOcrExtractionResultRepository` | `OcrExtractionResultRepository` |

Service **không** bao giờ gọi trực tiếp lên driver — mọi truy vấn MongoDB nằm trong
repository. Các method nhận `IClientSessionHandle?` để service có thể gom nhiều ghi
vào một transaction.

### 11.3. Ánh xạ

`MongoMappings` là nơi duy nhất chuyển đổi giữa entity và document:

- `ToDocument()` / `ToEntity()` cho ba loại dữ liệu.
- `ToDateOnlyString()` / `ToDateOnly()` cho `DateOnly`.
- `ToUtc()` cho `DateTime`.

Giữ toàn bộ ánh xạ ở một chỗ bảo đảm hai biểu diễn không bị lệch nhau và làm thay
đổi "một dòng" (ví dụ thêm một cột) trở nên dễ thấy.

### 11.4. Cấu hình

| Khóa | Ý nghĩa |
|---|---|
| `ConnectionStrings:MongoDb` | Connection string (không bao giờ commit) |
| `MONGODB_URI` | Biến môi trường, ưu tiên cao hơn connection string |
| `MongoDb:DatabaseName` | Tên database, mặc định `UserManagementDb` |
| `MongoDb:ServerSelectionTimeoutSeconds` | Thời gian chờ chọn server, mặc định 30 |
| `MongoDb:ConnectTimeoutSeconds` | Timeout socket, mặc định 15 |
| `MongoDb:EnsureIndexesOnStartup` | Tạo index khi khởi động, mặc định `true` |

## 12. Khởi tạo

- Không dùng migration script: MongoDB schemaless, index được tạo idempotent bởi
  `MongoIndexInitializer`.
- Không tự động xóa database khi ứng dụng khởi động.
- Dữ liệu từ SQL Server được chuyển bằng công cụ `tools/SqlToMongoMigrator`
  (xem `docs/MongoDB-Migration.md`).

## 13. Tiêu chí nghiệm thu database

- Ba collection được tạo với đúng các trường như tài liệu.
- Unique partial index hoạt động đúng: email trùng bị từ chối, nhưng email của user
  đã xóa mềm thì dùng lại được.
- User đã xóa không xuất hiện trong truy vấn thông thường.
- Mỗi User không thể có hai giấy tờ cùng loại.
- Không thể đăng ký trùng số giấy tờ theo loại, kể cả giữa hai User khác nhau.
- Xóa User xóa tường minh các giấy tờ và bản ghi quét OCR.
- Database chỉ lưu đường dẫn ảnh, không lưu binary ảnh.
- Tất cả thời điểm được lưu UTC.
- Chạy lại công cụ migrate không tạo dữ liệu trùng (idempotent).
