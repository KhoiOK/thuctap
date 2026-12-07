# User Management

Hệ thống quản lý User (CRUD + quản lý giấy tờ tùy thân) theo tài liệu đặc tả trong thư mục `docs/`.

## Cấu trúc solution

```
SRC/
  UserManagement.Api/     Backend REST API (.NET 10, MongoDB, MongoDB.Driver 3.14.1)
  UserManagement.Web/     Frontend ASP.NET Core MVC (.NET 10, Tailwind CSS CLI)
services/
  paddleocr/              Microservice OCR Python (FastAPI + PaddleOCR 3.2.0)
tests/
  UserManagement.Api.Tests/    xUnit + WebApplicationFactory
  UserManagement.Web.Tests/    xUnit + WebApplicationFactory
tools/
  SqlToMongoMigrator/    Công cụ chuyển dữ liệu SQL Server → MongoDB
  RsInit/                Khởi tạo replica set "rs0" cho MongoDB local
  gen_requirements.py    Sinh lại requirements.txt với hash thật từ PyPI
docs/                      Tài liệu đặc tả (SRS, API, Database, UI, AI Coding Plan)
.github/workflows/ci.yml  Pipeline CI (build, test, docker, quality)
docker-compose.yml        Chạy cả stack (MongoDB + OCR + API + Web) bằng 1 lệnh
```

> **Lưu ý về phân biệt chữ hoa/chữ thường.** Thư mục là `SRC/` (viết hoa).
> Trên Linux (CI, Docker) đường dẫn phân biệt chữ hoa/chữ thường, nên mọi tham
> chiếu phải viết đúng `SRC/`. CI có bước kiểm tra riêng để bắt lỗi loại này.

## Yêu cầu môi trường

- .NET SDK 10.0.401+
- Node.js 20+ (cho Tailwind CSS CLI)
- **MongoDB 8.x** — khuyến nghị chạy dưới dạng **single-node replica set** để có multi-document transaction
- PaddleOCR (tuỳ chọn, cho luồng quét OCR)

> Không còn cần SQL Server cho ứng dụng. Công cụ `tools/SqlToMongoMigrator` chỉ cần
> SQL Server khi bạn đang chuyển dữ liệu cũ sang MongoDB.

## Cấu hình

Sao chép và chỉnh sửa các file `appsettings.json` nếu cần.

### `src/UserManagement.Api/appsettings.json`

| Khóa | Mô tả |
|---|---|
| `ConnectionStrings:MongoDb` | Connection string MongoDB (**KHÔNG** commit — dùng env var / user-secrets) |
| `MongoDb:DatabaseName` | Tên database, mặc định `UserManagementDb` |
| `MongoDb:ServerSelectionTimeoutSeconds` | Thời gian chờ chọn server, mặc định 30 |
| `MongoDb:ConnectTimeoutSeconds` | Timeout socket, mặc định 15 |
| `MongoDb:EnsureIndexesOnStartup` | Tạo index idempotent khi khởi động, mặc định `true` |
| `FileStorage:RootPath` | Thư mục lưu ảnh (ngoài wwwroot) |
| `FileStorage:MaxFileSizeBytes` | 5 MB |
| `FileStorage:MaxRequestBodyBytes` | ~11 MB |
| `Cloudinary:CloudName` | Cloud name của tài khoản Cloudinary |
| `Cloudinary:ApiKey` | API key (không nhạy cảm) |
| `Cloudinary:ApiSecret` | API secret — **KHÔNG** commit, dùng env var / user-secrets |
| `Cloudinary:Folder` | Folder gốc, mặc định `user-management` |
| `Cloudinary:UseSecureDelivery` | `true` → delivery type `authenticated` (BR-17) |
| `Cloudinary:AutoInvalidate` | `true` → xoá/xoay cũng invalidate CDN cache (BR-16) |
| `Ocr:Enabled` | `true` bật API-12/API-13; `false` → 503, UI giữ luồng nhập tay |
| `Ocr:BaseUrl` | Base URL PaddleOCR, mặc định `http://localhost:8100` |
| `Ocr:MinConfidence` | Ngưỡng confidence tối thiểu để auto-fill (BR-14) |
| `Ocr:HighConfidence` | Ngưỡng badge "confidence cao" |
| `Ocr:AllowTwoDigitYearInference` | Cho phép năm 2 chữ số (`20/04/95` → `1995-04-20`) |
| `Cors:AllowedOrigins` | Origin Frontend được phép |
| `App:TimeZoneId` | `Asia/Ho_Chi_Minh` |

> Biến môi trường `MONGODB_URI` được ưu tiên cao hơn `ConnectionStrings:MongoDb`.

### `src/UserManagement.Web/appsettings.json`

| Khóa | Mô tả |
|---|---|
| `Api:BaseUrl` | Base URL Backend API |
| `Api:TimeoutSeconds` | Timeout HTTP client |
| `Display:TimeZoneId` | `SE Asia Standard Time` (Windows) |

## MongoDB

### Chạy MongoDB local

Multi-document transaction (dùng khi xóa mềm User và khi confirm lần quét OCR) **chỉ
hoạt động trên replica set** hoặc sharded cluster. Cách đơn giản nhất cho local:

```powershell
mongod --dbpath C:\data\mongodb --replSet rs0 --bind_ip 127.0.0.1 --port 27017
```

Sau đó khởi tạo replica set **một lần**:

```powershell
# Cách 1 — công cụ trong repo (tự chờ node thành PRIMARY)
dotnet run --project tools/RsInit
```

```javascript
// Cách 2 — mongosh
rs.initiate({ _id: "rs0", members: [{ _id: 0, host: "127.0.0.1:27017" }] })
```

Khi không có transaction, `MongoTransactionRunner` tự động chuyển sang chiến lược
"ghi tuần tự + bù trừ" và ghi log cảnh báo — ứng dụng vẫn chạy được.

### Chuyển dữ liệu từ SQL Server

```powershell
dotnet run --project tools/SqlToMongoMigrator -- `
  --sql "Server=localhost;Database=UserManagementDb;Trusted_Connection=True;TrustServerCertificate=True" `
  --mongo "mongodb://127.0.0.1:27017/?replicaSet=rs0" `
  --target-db UserManagementDb
```

Công cụ chạy theo lô, **idempotent** (upsert theo GUID) và tự verify số dòng
nguồn/đích sau khi chạy. Xem [`docs/MongoDB-Migration.md`](docs/MongoDB-Migration.md)
để biết chi tiết.

## Cách chạy Backend API

```bash
cd src/UserManagement.Api
dotnet run
```

API lắng nghe tại `https://localhost:5001`. Swagger UI: `https://localhost:5001/swagger`.
Endpoint `/health` cũng kiểm tra kết nối MongoDB (trả 503 nếu database không truy cập
được).

> **Lỗi `address already in use`:** nếu một tiến trình khác đang giữ port `5051`
> (hoặc `5052` cho Web), `dotnet run` sẽ không khởi động được. Kiểm tra và dừng:
>
> ```powershell
> Get-NetTCPConnection -State Listen -LocalPort 5051 | Select-Object OwningProcess
> Get-Process UserManagement.Api -ErrorAction SilentlyContinue | Stop-Process -Force
> ```

## Cách chạy Frontend

Trong lần đầu, build Tailwind CSS:

```bash
cd src/UserManagement.Web
npm install
npm run build:css
```

Sau đó chạy ứng dụng:

```bash
dotnet run
```

Web lắng nghe tại `https://localhost:5002`. Truy cập `/` sẽ tự redirect sang `/Users`.

## Cách build Tailwind CSS

```bash
# Build một lần (cho production)
npm run build:css

# Watch trong khi dev
npm run watch:css
```

## Cách chạy test

Tại thư mục gốc solution:

```bash
dotnet test
```

Các test cần một MongoDB đang chạy. Mỗi test class tạo **database riêng** và xoá sau
khi kết thúc, nên các test chạy song song không ảnh hưởng lẫn nhau.

```powershell
# Trỏ tới MongoDB local (mặc định là mongodb://127.0.0.1:27017)
$env:MONGODB_TEST_URI = "mongodb://127.0.0.1:27017/?replicaSet=rs0"
dotnet test
```

> Test dùng **partial unique index** thật, nên không thể chạy trên một MongoDB mock —
> đây là điểm cốt lõi của việc kiểm thử ràng buộc duy nhất.

## DevOps, deployment & giám sát

### Chạy cả stack bằng Docker

```powershell
Copy-Item .env.example .env
# điền AUTH_JWT_SIGNING_KEY (>= 32 ký tự) và BOOTSTRAP_ADMIN_PASSWORD
docker compose up -d
```

| Service | URL | Ghi chú |
|---|---|---|
| Web | http://localhost:10000 | frontend MVC |
| API | http://localhost:5001 | REST API |
| OCR | http://localhost:8100 | dịch vụ PaddleOCR |
| Metrics | http://localhost:5001/metrics | định dạng Prometheus |

MongoDB trong compose chạy dưới dạng **single-node replica set** — bắt buộc,
vì ứng dụng dùng multi-document transaction.

### Health check & metrics

| Endpoint | Ý nghĩa |
|---|---|
| `GET /health/live` | tiến trình còn sống (không phụ thuộc MongoDB) |
| `GET /health/ready` | sẵn sàng nhận traffic — 503 nếu MongoDB không reachable hoặc thiếu index bắt buộc |
| `GET /metrics` | 15 metric theo định dạng Prometheus (request, OCR, MongoDB, RAM, CPU) |

> `/metrics` **anonymous** có chủ đích: Prometheus scraper không có session.
> Metric chỉ chứa *hình dạng* của traffic (method, status class, route template) —
> **không bao giờ** chứa dữ liệu cá nhân (số giấy tờ, email, user id).

### Pipeline CI

`.github/workflows/ci.yml` chạy trên mỗi push / pull request:

```
build (Linux + Windows) → test-dotnet (MongoDB replica set thật)
                         → test-python
                         → docker (build 3 image + quét secret)
                         → quality (dotnet format + scan CVE + secret)
```

**CI không deploy.** Một pipeline xanh là *điều kiện* để deploy, không phải
tín hiệu để deploy. Việc triển khai production vẫn là hành động thủ công.

### Đóng gói dependency Python

`services/paddleocr/requirements.txt` được **ghim phiên bản chính xác** và
**kiểm tra hash** (`--require-hashes`). Khi cập nhật:

```powershell
python tools/gen_requirements.py
```

Tool lấy hash thật từ PyPI API — không bao giờ tự viết hash bằng tay.

## Trạng thái triển khai

- [x] **Phase 0** – Khảo sát và lập kế hoạch
- [x] **Phase 1** – Khởi tạo solution
- [x] **Phase 2** – Database và tầng dữ liệu (nay là MongoDB)
- [x] **Phase 3** – Backend API và nghiệp vụ User
- [x] **Phase 4** – Backend API quản lý giấy tờ và ảnh
- [x] **Phase 5** – Frontend MVC và API client
- [x] **Phase 6** – Triển khai các màn hình
- [x] **Phase 7** – Kiểm thử tích hợp End-to-End
- [x] **Phase 8** – Hoàn thiện và bàn giao
- [x] **Phase 9** – Chuyển database từ SQL Server sang MongoDB

## Tổng kết

- **341/341 tests passed** (229 API + 112 Web).
- `dotnet build -c Release`: 0 errors.
- E2E tests chạy qua toàn bộ stack thật: Web MVC + Backend API + MongoDB 8 (replica set) + Cloudinary (in-memory double) + PaddleOCR (fake client).
- Tài liệu chi tiết triển khai và quyết định kỹ thuật: xem `NOTES.md`.

## Tính năng mở rộng — OCR giấy tờ + Cloudinary (đã triển khai)

Bổ sung tự động quét OCR CCCD/CMND (PaddleOCR) và lưu ảnh trên Cloudinary.

| Tài liệu | Nội dung |
|---|---|
| [`docs/OCR-Cloudinary-Spec.md`](docs/OCR-Cloudinary-Spec.md) | Đặc tả đầy đủ: kiến trúc, hợp đồng PaddleOCR, Cloudinary signed upload, API-12/API-13, schema DB, UI auto-fill, rủi ro, 10 điểm cần chốt |

**Trạng thái:** đã triển khai đầy đủ (Phase 8.5).

### Kiến trúc

```
services/paddleocr/          Microservice FastAPI + PaddleOCR 3.2.0 (:8100)
                              - /ocr/identity-document  (multipart, 2 mặt CCCD)
                              - /health
                              - Tiền xử lý: CLAHE + deskew + denoise

src/UserManagement.Api/
  FileStorage/CloudinaryStorage.cs   Signed upload (SHA-1), move (image/rename), delete (image/destroy)
  Ocr/                                PaddleOcrClient, OcrFieldExtractor, OcrNormalizer, OcrCleanupService
  Services/OcrService.cs             API-12 (scan) + API-13 (confirm)
  Entities/OcrExtractionResult.cs    Audit trail mỗi lần quét
```

Ranh giới trách nhiệm: **Python chỉ đọc pixel**, mọi quy tắc nghiệp vụ (chuẩn hóa tên,
ngày sinh, số CCCD, giới tính) nằm trong .NET để test được và giữ được tính nhất quán.

### Luồng hoạt động

1. `POST /api/v1/users/{userId}/identity-documents/ocr/scan` (multipart) →
   upload 2 ảnh vào folder tạm `tmp/{scanId}`, gọi PaddleOCR, trả về
   các field đã chuẩn hóa kèm confidence + cảnh báo.
2. Người dùng review trên UI (panel auto-fill, badge confidence, cờ "cần kiểm tra").
3. `POST /api/v1/users/{userId}/identity-documents/ocr/confirm` (json) →
   chuyển ảnh tạm sang folder vĩnh viễn `identity-documents/{userId}/{documentId}`,
   tạo `IdentityDocument`, ghi lại `OcrExtractionResult`.

Ảnh tạm hết hạn được dọn tự động bởi `OcrCleanupService` (BackgroundService).

### Khởi động PaddleOCR

```bash
cd services/paddleocr
pip install -r requirements.txt
uvicorn app.main:app --host 0.0.0.0 --port 8100
```

Hoặc dùng Docker:

```bash
docker build -t user-management-paddleocr services/paddleocr
docker run -p 8100:8100 user-management-paddleocr
```

Khi `Ocr:Enabled = false`, hai endpoint OCR trả 503 và UI giữ nguyên luồng nhập tay.

### Đối chiếu với SRS gốc (PDF)

`docs/SRS_He_thong_Quan_ly_User_v2_0.pdf` là **bản rút gọn cho AI Agent** của SRS-UM-001 v2.0
và là đặc tả gốc có thẩm quyền cao nhất.

| Tài liệu | Nội dung |
|---|---|
| [`docs/SRS-Goc-Doi-Chieu.md`](docs/SRS-Goc-Doi-Chieu.md) | Đối chiếu từng điều khoản PDF với code — 7 khoảng trống phát hiện được, thứ tự ưu tiên, test cần bổ sung |
| [`docs/NOTES-SRS-Goc.md`](docs/NOTES-SRS-Goc.md) | Bản tóm tắt ngắn của đối chiếu trên |

**Kết luận đối chiếu:** 11/11 endpoint, BR-01…BR-12 và 6 màn hình đã đáp ứng đúng.
7 khoảng trống nhỏ đã được sửa xong:

| # | Khoảng trống | Trạng thái |
|---|---|---|
| G1 | §6.1 PDF yêu cầu **PHẢI** ghi log truy cập ảnh | ✅ `IdentityDocumentsController.LogImageAccess` — timestamp, IP, userId, documentId, side |
| G2 | §6.2 PDF yêu cầu `Cache-Control: private, no-cache` | ✅ API-10 trả `private, no-cache` + ETag + Last-Modified |
| G3 | §FR-02 PDF yêu cầu chuẩn hóa tiền tố `84` khi tìm kiếm | ✅ `UserService.PhoneSearchCandidates` — `+84…`/`84…` → `0…` |

> PDF §1.7 ghi rõ *"Ảnh lưu trên thư mục server qua IFileStorageService (dễ thay bằng cloud)"*
> → quyết định dùng Cloudinary **đúng hướng thiết kế gốc**.

### Cấu hình Cloudinary & PaddleOCR

**Quan trọng:** `cloud_name`, `api_key` và `api_secret` phải thuộc **cùng một product
environment** trên Cloudinary. Nếu sai cloud name, Cloudinary trả 401 kèm
`Invalid cloud_name` hoặc `cloud_name mismatch` — không phải lỗi chữ ký.

Đặt secret qua biến môi trường (không commit vào source):

```powershell
# Cloudinary
$env:Cloudinary__CloudName  = "your-cloud"
$env:Cloudinary__ApiKey     = "your-key"
$env:Cloudinary__ApiSecret  = "your-secret"

# PaddleOCR
$env:Ocr__BaseUrl = "http://localhost:8100"
$env:Ocr__Enabled = "true"
```

Hoặc dùng file local (được `.gitignore` bỏ qua):

`src/UserManagement.Api/appsettings.Development.local.json`

```json
{
  "Cloudinary": {
    "CloudName": "your-cloud",
    "ApiKey": "your-key",
    "ApiSecret": "your-secret"
  }
}
```

Lấy 3 giá trị này ở **Cloudinary Console → Settings → API Keys**.


Hoặc dùng User Secrets khi phát triển:

```powershell
dotnet user-secrets set "Cloudinary:ApiSecret" "<secret>" --project src/UserManagement.Api
```

Xem `.env.example` để có mẫu đầy đủ. **Không** đặt `ApiSecret` vào `appsettings.json` đã commit.

## Lưu ý bảo mật

Phiên bản demo chưa có xác thực/phân quyền. Chỉ chạy trong môi trường nội bộ/VPN được kiểm soát. Không công khai ứng dụng ra Internet.

Xem chi tiết trong `docs/SRS.md` §1.3 và `docs/AI-Coding-Plan.md` §2.2.

Ảnh giấy tờ tùy thân là **PII nhạy cảm**. Khi dùng Cloudinary, bắt buộc dùng
`authenticated` delivery và không lộ `public_id` ra giao diện.

## Sinh lại SRS PDF (v2.1)

Tài liệu SRS nằm trong `docs/SRS_He_thong_Quan_ly_User_v2_0.pdf`. PDF được sinh tự động
từ mã nguồn trong `tools/`, nên khi sửa nội dung chỉ cần sửa HTML trong
`tools/sec9_*.py` rồi chạy lại lệnh build:

```powershell
python tools/build_srs_pdf.py
```

Pipeline gồm 4 bước:

| Bước | Script | Việc |
|---|---|---|
| 1 | `tools/subset_fonts.py` | Subset font (Arial, Calibri, Consolas) để file PDF không phình to |
| 2 | `tools/apply_markers.py` | Đổi header/footer sang v2.1 và gắn nhãn `[v2.1]` vào 12 điều khoản bị sửa |
| 3 | `tools/build_srs_pdf.py` | Render mục 9 (OCR + Cloudinary) bằng PyMuPDF Story rồi nối vào cuối |
| 4 | `tools/verify_pdf.py` | Kiểm tra footer, TOC, marker và dấu tiếng Việt |

Bản gốc v2.0 được giữ lại ở `docs/SRS_He_thong_Quan_ly_User_v2_0-v2.0-ORIGINAL.pdf`
(được `.gitignore` bỏ qua) để có thể rollback.

Lưu ý kỹ thuật: PyMuPDF biến ligature `ti` của Calibri thành `Ɵ` (U+019F) khi shaping,
làm hỏng trích xuất text. Vì vậy phần thân mới dùng Arial (font này PDF gốc đã nhúng
sẵn), còn header chỉ dùng Calibri đã subset.
#   t h u c t a p  
 