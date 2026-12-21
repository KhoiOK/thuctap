# Frontend Improvement Report — User Management

**Date:** 2026-12-21
**Scope:** `SRC/UserManagement.Web` (Razor views, CSS/Tailwind, JavaScript, browser-facing MVC endpoints)

---

## 1. Tổng quan Frontend

Ứng dụng là ASP.NET Core MVC + Razor, dùng Tailwind CSS CLI (`app.src.css` → `app.css`), jQuery Validation và JavaScript thuần. Giao diện gồm: đăng nhập, layout shell (sidebar/topbar/breadcrumb/toast/modal), danh sách và form người dùng, luồng giấy tờ/OCR, trang quản trị file và các thành phần dùng chung.

---

## 2. Các lỗi phát hiện

| # | Mức độ | Vấn đề | Bằng chứng / nguyên nhân |
|---|---|---|---|
| 1 | **Critical** | Form đăng nhập dùng 4 class CSS **không tồn tại** trong output Tailwind (`form-group`, `form-label`, `form-input`, `form-error`). | `Login.cshtml` so với `app.css` (khớp 0 occurrence). Ảnh đăng nhập cho thấy label/input/button chồng lấn, khoảng cách không đồng đều — đúng hệ quả của việc thiếu rule layout. |
| 2 | **High** | Không có icon ẩn/hiện mật khẩu, không có loading/disabled state khi submit. | `Login.cshtml` trước khi sửa chỉ có input password và button thường. |
| 3 | **High** | Thông báo tài khoản quản trị là đoạn text dài ngay dưới nút Đăng nhập. | `Login.cshtml` trước khi sửa. |
| 4 | **High** | Kiểm tra trùng email và số điện thoại **dùng chung một `AbortController`**. Gõ email có thể huỷ request kiểm tra số điện thoại đang chạy và ngược lại; stale response cũng có thể ghi đè message của field khác. | `duplicate-check.js`: biến `inflight` dùng chung cho cả form. |
| 5 | **High** | OCR (cả form giấy tờ lẫn Quick Create) không có `AbortController`; đổi ảnh/rescan có thể để response cũ ghi đè kết quả mới. | `ocr.js`, `quick-create-user.js`. |
| 6 | **High** | Preview ảnh CCCD/Passport **không hoạt động**: input khai báo `data-preview-target`, JS tìm `data-preview-for`. | `Documents/Form.cshtml`. Ảnh chọn xong không render, object URL cũng không được revoke đúng cách. |
| 7 | **Medium** | Client-side chỉ kiểm tra kích thước ảnh, không kiểm tra MIME type. | `Documents/Form.cshtml`. |
| 8 | **Medium** | Các view dùng class CSS không tồn tại: `alert-error`, `empty-state-icon/title/text`, `ocr-actions-text`, `ocr-history-stat`, `card-subtitle`. | `Deleted.cshtml`, `FileStorageAdmin/Index.cshtml`, `Documents/Form.cshtml`, `_OcrHistory.cshtml`. Hệ quả: alert lỗi và empty-state không được tạo kiểu. |
| 9 | **Medium** | Trang "Người dùng đã xóa" thiếu breadcrumb, không nhất quán với các trang khác. | `Users/Deleted.cshtml`. |
| 10 | **Medium** | OCR có thể ghi đè giá trị người dùng đã sửa tay sau khi rescan. | `ocr.js` `applyFieldValue()` trước khi sửa không kiểm tra trạng thái chỉnh sửa. |
| 11 | **Low** | Một số touch target 36px trên mobile (khuyến nghị ≥ 44px). | Đo bằng compiled CSS tại 390px; các nút action dùng `icon-btn w-9 h-9`. |

---

## 3. Mức độ nghiêm trọng

- **Critical:** 1 (login layout)
- **High:** 5
- **Medium:** 4
- **Low:** 1

---

## 4. File đã thay đổi

| File | Thay đổi |
|---|---|
| `Views/Account/Login.cshtml` | Dùng class design-system có thật (`label`, `field`, `input-group`, `btn`, `alert`), cấu trúc auth-field, icon brand, password toggle, spinner, hint gọn. |
| `wwwroot/js/login.js` **(mới)** | Password show/hide + ARIA, submit loading/disabled, chống double submit, restore khi bfcache. |
| `wwwroot/css/app.src.css` | Thêm component `.auth-*`, alias `.alert-error`, `.empty-state-*`, `.card-subtitle`, `.ocr-actions-text`, `.ocr-history-stat`. |
| `wwwroot/css/app.css` | Build lại từ Tailwind CLI. |
| `wwwroot/js/duplicate-check.js` | State riêng theo từng field (email/phone), debounce riêng, requestId riêng, abort riêng, clear message khi submit. |
| `wwwroot/js/ocr.js` | AbortController, kiểm tra file type/size, huỳnh scan cũ khi đổi ảnh, giữ giá trị người dùng đã sửa, bỏ qua response bị abort. |
| `wwwroot/js/quick-create-user.js` | AbortController cho OCR preview, huỳnh request khi đổi ảnh/mode, bỏ qua response bị abort. |
| `Views/Documents/Form.cshtml` | Sửa selector preview (`data-preview-for`), kiểm tra MIME + 5MB, revoke object URL, preview ẩn đúng khi xoá file. |
| `Views/Users/Deleted.cshtml` | Thêm breadcrumb "Người dùng". |

---

## 5. Giao diện đã cải tiến

- **Login:** card căn giữa cả 2 chiều, logo rõ, title/subtitle phân cấp, label nằm trên input, input cao 48px đồng nhất, icon user/password, nút toggle có `aria-pressed`, nút Đăng nhập nằm dưới input, spinner + disabled state, error alert rõ ràng, hint gọn dạng panel.
- **Layout/Dashboard:** theme và sidebar đã có sẵn; bổ sung breadcrumb cho trang Deleted, alias CSS giúp alert/empty-state hiển thị đúng trên Deleted và FileStorageAdmin; action buttons trong bảng đạt 44px trên mobile.
- **User management:** duplicate check email/phone độc lập; form lock chống double submit đã có; validation và lỗi theo field giữ nguyên.
- **OCR:** preview ảnh thực hoạt động, có kiểm tra JPG/PNG + 5MB, progress panel, confidence badge, không auto-save, scan có thể bị huỷ an toàn, không ghi đè dữ liệu đã sửa tay.

---

## 6. Chức năng đã kiểm tra

| Hạng mục | Kết quả | Cách kiểm tra |
|---|---|---|
| Build CSS Tailwind | **Passed** | `npm run build:css` |
| Build Web project | **Passed** | `dotnet build ... -p:OutputPath=bin/fe-verify/` (0 warning, 0 error) |
| JS syntax (8 file) | **Passed** | `node --check` cho từng file |
| CSS class usage trong Views | **Passed** | script so sánh class trong view với CSS biên dịch — không còn class undefined |
| Login layout 360/390/430/768/1024/1366/1440/1920 | **Passed** | Browser MCP + compiled CSS: label trên input, input 48px, button dưới password, card fits, không horizontal overflow |
| Password toggle | **Passed** | Browser MCP: click → `type=text`, `aria-pressed=true`, label "Ẩn mật khẩu" |
| Duplicate check độc lập | **Passed** | Browser harness với fetch stub: 2 request email/phone cùng lúc, không abort chéo |
| ViewModel/API result unit tests | **Passed** | `dotnet test --filter FullyQualifiedName~ViewModel\|...ApiResultTests` → 65/65 |
| Login thành công/thất bại, logout, CRUD, search, pagination, OCR thật | **Không chạy được** | Cần MongoDB tại `127.0.0.1:27017`; môi trường không có `mongod`/Docker. Các Playwright test bị treo khi chờ DB nên đã dừng — **không đánh giá Passed**. |

---

## 7. Kết quả build

```
npm run build:css        → Rebuilding... Done (0 lỗi)
dotnet build Web         → Build succeeded. 0 Warning(s), 0 Error(s)
node --check (8 JS)      → syntax ok
View CSS class audit     → no undefined classes
```

Lưu ý: `dotnet build` solution mặc định ban đầu gặp lỗi `MSB3021` do process `UserManagement.Web.exe` (PID 26096) đang chạy và giữ file output. Đã build sang `bin/fe-verify/` để xác minh; không phải lỗi code.

---

## 8. Kết quả test

- **Đã chạy và Passed:** 65 unit test (ViewModel + ApiResult), browser geometry checks cho login ở 8 breakpoint, password toggle interaction, duplicate-check independence harness.
- **Không chạy được / không báo Passed:** Playwright E2E và browser integration tests (đăng nhập thật, CRUD, OCR thật) vì thiếu MongoDB local. Không có giả lập kết quả OCR hay API.

---

## 9. Các lỗi còn tồn tại

1. **Chưa xác nhận bằng E2E thật** các luông đăng nhập/CRUD/OCR vì thiếu MongoDB. Cần chạy lại `docker compose up -d mongodb` (hoặc `mongod` local) rồi `dotnet test tests/UserManagement.Web.Tests`.
2. ~~Touch target 36px trên mobile cho 3 nút action trong bảng.~~ **Đã sửa:** CSS mobile đặt `min-w-11 min-h-11` (44px) cho action links trong `.table-responsive`. Cần xác nhận lại bằng browser khi có MongoDB.
3. Google Fonts bị chặn trong sandbox; app có font fallback, nhưng thiết kế có thể khác khi load font thật.
4. `app.src.css` vẫn dùng 2 lần `!important` trong responsive table (có comment giải thích) — chấp nhận được nhưng có thể refactor sau.

---

## 10. Hướng phát triển tiếp theo

1. Cài MongoDB local hoặc bật container rồi chạy toàn bộ Playwright suite để có regression evidence đầy đủ.
2. ~~Nâng touch target action buttons lên 44px trên mobile.~~ **Đã làm** trong `app.src.css`.
3. Thêm component CSS cho `.btn-*` loading state dùng chung thay vì spinner riêng ở login.
4. Tách inline JS trong `Documents/Form.cshtml` thành file `document-form.js` để dễ unit-test.
5. Thêm test tự động kiểm tra "mọi class trong Razor đều tồn tại trong CSS" vào CI (script audit hiện tại chạy tay).
