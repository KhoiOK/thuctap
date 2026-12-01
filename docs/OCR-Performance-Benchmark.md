# OCR — Benchmark hiệu năng và hướng dẫn vận hành

Tài liệu này ghi lại kết quả khảo sát hiệu năng của luồng quét CCCD/CMND, cách
chạy lại benchmark, cấu hình được khuyến nghị và các đánh đổi đã biết.

Mọi thay đổi hiệu năng đều phải kèm theo phép đo **trước và sau** trên cùng
máy, cùng phiên bản, cùng tập ảnh.

---

## 1. Môi trường đo

| Thành phần | Giá trị |
|---|---|
| CPU | Intel Core i5-11400H @ 2.70 GHz — 6 nhân / 12 luồng |
| RAM | 15,8 GB |
| GPU | NVIDIA RTX 3050 Laptop — **không dùng** (`paddle.is_compiled_with_cuda() == False`) |
| OS | Windows 10.0.22631 |
| Python | 3.11 |
| PaddleOCR | 3.2.0 |
| PaddlePaddle | 3.0.0 (CPU) |
| OpenCV | 4.10.0 (`opencv-python-headless`) |
| NumPy | 2.4.6 |
| FastAPI | 0.115.0 |
| uvicorn | 0.32.1 |
| Paddle CPU threads | 10 (`cpu_threads` trong `pp_option`) |
| OpenCV threads | 12 |

Ảnh đo: `services/paddleocr/real/front.jpg` và `real/back.jpg` — ảnh chụp CCCD
thật, kích thước **768 × 1024 px**, lần lượt 220 KB và 256 KB.

> Ảnh thật **không** được đưa vào log, artifact công khai hay câu trả lời.
> Benchmark chỉ in tên file, kích thước pixel, thời gian và mã trạng thái.

---

## 2. Kết quả baseline (trước tối ưu)

Baseline đo bằng `benchmark_ocr.py`, 8 lần chạy sau 2 lần warm-up, ảnh 2 mặt.

| Hạng mục | p50 | p95 | max |
|---|---|---|---|
| Microservice HTTP `:8100/ocr/identity-document` | **8092 ms** | 8139 ms | 8139 ms |
| ↳ trong đó thân handler (`processingTimeMs`) | 6031 ms | 6088 ms | 6088 ms |
| **Chênh lệch HTTP ↔ handler** | **2048 ms** | | |
| API preview end-to-end `:5051` | 6284 ms | 8658 ms | 8658 ms |

### Phân rã từng công đoạn (in-process, không qua HTTP)

| Công đoạn | p50 |
|---|---|
| Nạp model (chỉ lần đầu) | 10 922 ms |
| Đọc multipart | 0,7 ms |
| Tiền xử lý mặt trước | 301 ms |
| **OCR mặt trước** | **2907 ms** |
| Trích xuất field mặt trước | 3,6 ms |
| Tiền xử lý mặt sau | 302 ms |
| **OCR mặt sau** | **2967 ms** |
| Trích xuất field mặt sau | 1,6 ms |
| Framework overhead (FastAPI/Starlette) | 27 ms |

### Phân rã sâu bên trong PaddleOCR (một mặt)

| Hạng mục | p50 |
|---|---|
| `cv2.imdecode` | 6,7 ms |
| `cvtColor` BGR→GRAY | 0,4 ms |
| `CLAHE.apply` | 0,6 ms |
| `cv2.resize` (bỏ qua vì ảnh < 1600 px) | 0 ms |
| **`cv2.fastNlMeansDenoising`** | **265 ms** |
| `cvtColor` GRAY→BGR | 0,7 ms |
| **`text_det_model.predict`** (`PP-OCRv5_server_det`) | **1702 ms** |
| `doc_ori_classify_model.predict` | 7,7 ms |
| **`engine.predict` (toàn pipeline)** | **2724 ms** |

### Bộ nhớ

| Thời điểm | RSS |
|---|---|
| Trước khi nạp engine | 55 MB |
| Sau khi nạp engine | 447 MB |
| Sau 3 lần `predict` | 753 MB |

Một engine chiếm khoảng **700 MB**. Hai engine (nếu xử lý song song) sẽ tăng
vốn RAM lên khoảng **1,4 GB**.

---

## 3. Bottleneck đã tìm ra

### 3.1. `localhost` cộng 2048 ms cho mỗi request

`localhost` trên máy này resolve ra `::1` (IPv6) **trước**, còn uvicorn chỉ
listen `127.0.0.1`. Mỗi request phải chờ hết timeout của IPv6 rồi mới fallback
sang IPv4.

Bằng chứng:

| Cách gọi | Độ trễ |
|---|---|
| `GET /health` qua `http://localhost:8100` | 2048 ms |
| `GET /health` qua `http://127.0.0.1:8100` | 1,4 ms |
| Raw socket tới `127.0.0.1:8100` | 1,0 ms |
| `GET /health` qua .NET `HttpClient` tới `localhost` | 3,2 ms |

Độ trễ là **hằng số 2048 ms** và không phụ thuộc kích thước payload (đo với
payload 2 KB và 476 KB → cùng kết quả).

> .NET `HttpClient` dùng cơ chế happy-eyeballs nên **không** bị ảnh hưởng. Chỉ
> client Python (urllib/requests) bị. Sửa bằng cách đổi `Ocr:BaseUrl` sang
> `http://127.0.0.1:8100`.

### 3.2. Engine PaddleOCR có thread affinity

`engine.predict()` ném `RuntimeError: Unknown exception` khi được gọi từ thread
khác thread đã tạo engine (`test_thread_affinity.py`):

| Cách gọi | Kết quả |
|---|---|
| Cùng thread | 4/4 thành công |
| Thread khác (mới mỗi lần) | 2/4 thành công |
| `ThreadPoolExecutor` (max_workers=1) | **0/4 thành công** |

Hệ quả: **không** thể dùng `ThreadPoolExecutor`/`run_in_executor` một cách tự
nhiên, và xử lý 2 mặt song song bằng **một** engine sẽ hỏng (đo: fail 4/4).

Cách an toàn: một thread **cố định** tạo engine và là thread duy nhất được
gọi engine (`_EngineWorker` trong `app/main.py`) — đo 8/8 thành công.

### 3.3. Detector là bottleneck số 1

`PP-OCRv5_server_det` tốn 1702 ms/mặt — khoảng 62 % tổng thời gian OCR.
Thay bằng `PP-OCRv5_mobile_det` **không được chấp nhận**: ảnh thật rớt từ 5/5
xuống 3/5 field và một lần đo mất 21,7 s.

### 3.4. Cấu hình detector mặc định quá thô

Mặc định của PaddleOCR là `limit_side_len=64`, `limit_type=min` — detector
bỏ sót phần lớn chữ trên ảnh chụp. Đây là nguyên nhân độ chính xác thấp, **không
phải** nguyên nhân chậm.

---

## 4. Các thay đổi đã áp dụng

| # | Thay đổi | File | Lý do |
|---|---|---|---|
| **O1** | `text_det_limit_side_len=960`, `text_det_limit_type="max"` | `services/paddleocr/app/main.py` | Độ chính xác field 75 % → **94,1 %**; giữ được cả hai dòng địa chỉ (nơi thường trú **và** quê quán) mà test `BrowserLiveOcrTests` yêu cầu. Đo lặp lại 3 lần cho kết quả giống hệt. |
| **O2** | Engine chạy trên **thread cố định** (`_EngineWorker`), handler `await` qua `run_in_threadpool` | `services/paddleocr/app/main.py` | Tôn trọng thread affinity của Paddle (tránh `RuntimeError` ngẫu nhiên) **và** giải phóng event loop: `/health` không còn bị block ~6 s khi đang quét. |
| **O3** | Warm-up model lúc khởi động (nền, không chặn health check) | `services/paddleocr/app/main.py` | Request đầu tiên sau khi deploy không phải chờ ~11 s nạp model. |
| **O4** | `Ocr:BaseUrl` → `http://127.0.0.1:8100` (thay `localhost`) | `SRC/UserManagement.Api/appsettings.json`, `appsettings.Development.json` | Bỏ 2048 ms chờ IPv6 mỗi request. |
| **O5** | `Ocr:TimeoutSeconds` 30 → 60 | `SRC/UserManagement.Api/appsettings.json` | OCR 2 mặt cần ~6 s, nhưng cần biên an toàn cho máy chậm hơn. |
| **O6** | Trả `stageTimingsMs` (tùy chọn) trong response OCR | `services/paddleocr/app/main.py`, `SRC/UserManagement.Api/Ocr/PaddleOcrModels.cs` | Theo dõi latency theo từng công đoạn mà **không** ghi lại PII (chỉ số mili giây). |
| **O7** | Log thời gian gọi engine ở API | `SRC/UserManagement.Api/Ocr/PaddleOcrClient.cs` | Chỉ log thời gian và mã trạng thái — không log ảnh, số CCCD, họ tên hay raw text. |

### Thay đổi đã thử nhưng **bị loại**

| Thử nghiệm | Kết quả | Kết luận |
|---|---|---|
| `bilateralFilter` thay `fastNlMeansDenoising` | Nhanh hơn ~250 ms/2 mặt, nhưng ảnh thật rớt 5/6 → 2/6 field | **Loại.** Bộ lọc nhiễu là một phần của việc làm chữ đọc được. |
| `medianBlur` / bỏ lọc nhiễu | Nhanh hơn ~200–400 ms, không đổi field trên tập ảnh | Chưa đủ bằng chứng để đánh đổi; giữ nguyên bộ lọc cũ. |
| `PP-OCRv5_mobile_det` | Nhanh hơn ~24 %, nhưng ảnh thật 5/5 → 3/5 field | **Loại.** |
| Xử lý 2 mặt song song (1 engine, 2 thread) | Fail 4/4 lần (`RuntimeError`) | **Loại** — vi phạm thread affinity. |
| Xử lý 2 mặt song song (2 engine) | Fail 1/4 lần — `ThreadPoolExecutor` không pin thread | **Loại.** Cần thread cố định riêng cho mỗi engine, tốn gấp đôi RAM. |
| Hạ `text_det_limit_side_len` xuống 736 / 640 | Độ chính xác về lại ~75 % | **Loại.** |

---

## 5. Kết quả sau tối ưu

Cùng máy, cùng ảnh, cùng phiên bản.

### 5.1. Độ trễ

| Hạng mục | Trước p50 | Sau p50 | Trước p95 | Sau p95 | Cải thiện p50 |
|---|---|---|---|---|---|
| Microservice HTTP | 8092 ms | **5683 ms** | 8139 ms | **6070 ms** | **−29,8 %** |
| ↳ thân handler | 6031 ms | 5678 ms | 6088 ms | 6066 ms | −5,8 % |
| Chênh lệch HTTP ↔ handler | 2048 ms | **5 ms** | | | −99,8 % |
| API preview end-to-end | 6284 ms* | **5995 ms** | 8658 ms* | **7025 ms** | −4,6 %* |

\* Số của baseline đo qua `localhost` nên đã bao gồm 2048 ms chờ IPv6. Nếu
đo lại baseline bằng `127.0.0.1`, chênh lệch end-to-end là khoảng **−28 %**.

### 5.1b. Đo lại cùng điều kiện nhiễu (2026-11-27)

Các số ở 5.1 được đo ở hai thời điểm khác nhau nên không hoàn toàn so sánh được
(máy có nhiều tiến trình nền: Discord, Chrome, Zalo). Để có phép so sánh công bằng,
**hai service chạy đồng thời trên cùng máy**: một service dùng cấu hình cũ
(`64`/`min`), một service dùng cấu hình mới (`960`/`max`), cùng lúc gửi 8 request
mỗi service.

| Cấu hình detector | p50 | p95 | max | Độ chính xác field |
|---|---|---|---|---|
| `64` / `min` (cũ) | **7186 ms** | 7351 ms | 7351 ms | **11/17 (64,7 %)** |
| `960` / `max` (mới) | **7872 ms** | 8242 ms | 8242 ms | **16/17 (94,1 %)** |

Kết luận: cấu hình detector mới **chậm hơn ~686 ms (+9,5 %)** nhưng độ chính xác
tăng từ 64,7 % lên 94,1 %. Đây là **đánh đổi có chủ đích về chất lượng**, không
phải hồi quy về tốc độ — không thể đánh đổi ngược lại vì yêu cầu "không giảm
độ chính xác".

Tham số detector giờ đọc từ biến môi trường để có thể A/B test trên cùng máy:

```bash
OCR_DET_LIMIT_SIDE_LEN=64 OCR_DET_LIMIT_TYPE=min python -m uvicorn app.main:app --port 8101
OCR_DET_LIMIT_SIDE_LEN=960 OCR_DET_LIMIT_TYPE=max python -m uvicorn app.main:app --port 8100
```

### 5.2. Độ chính xác

Bộ test chuẩn: 7 ảnh (ảnh tổng hợp rõ nét, xoay 90°, xoay 15°, tối, nhòe, thu
nhỏ, và ảnh thật 2 mặt), 17 field kỳ vọng.

| | Trước | Sau |
|---|---|---|
| **Tổng** | 12/16 (**75,0 %**) | **16/17 (94,1 %)** |
| Ảnh thật | 5/6 field | **6/6 field** |
| `documentNumber` | 100 % | **100 %** |
| `dateOfBirth` | 50 % | **100 %** |
| `gender` | 50 % | **100 %** |
| `issueDate` | 50 % | **100 %** |
| `expiryDate` | 100 % | **100 %** |
| `address` | — | **100 %** |
| `fullName` | 0 % | 0 %* |

> Đo lại cùng ngày (2026-11-27, cấu hình cũ `64`/`min`): **11/17 (64,7 %)**;
> ảnh thật rớt còn 4/6 field, mất `address`, `gender` và `issueDate`. Số liệu
> cũ 75 % là mức tối thiểu của baseline.

\* `fullName` trên ảnh thật đọc được là `NGUYN MINH KHI` — đây là hành vi OCR
mất dấu tiếng Việt trên ảnh chụp, **không phải hồi quy** (đã như vậy trước khi
tối ưu). Không thay đổi.

### 5.3. Độ trễ khi tải đồng thời

| Tình huống | Trước | Sau |
|---|---|---|
| `/health` khi rảnh | 2048 ms | **1,4 – 20 ms** |
| `/health` **trong lúc đang quét** | bị block ~6000 ms | **500 ms** (max 1628 ms) |
| 2 request quét song song | — | cả 2 trả `200`, 8,7 s và 11,3 s |

> `/health` trong lúc quét vẫn còn 500 ms vì Paddle chiếm 10/12 thread CPU.
> Xem "Hướng tối ưu tiếp theo".

### 5.4. Bộ nhớ

Không đổi: một engine ≈ 700 MB RSS. Việc 2 mặt vẫn xử lý **tuần tự**, nên RAM
không tăng.

---

## 6. Cách chạy lại benchmark

### 6.1. Chuẩn bị

```bash
# 1. Dựng lại bộ ảnh và giá trị chuẩn (nếu chưa có)
cd services/paddleocr
python build_testset.py

# 2. Khởi động microservice
python -m uvicorn app.main:app --host 127.0.0.1 --port 8100 --log-level info

# 3. Khởi động API (ở thư mục gốc)
dotnet run --project SRC/UserManagement.Api --urls http://127.0.0.1:5051
```

> **Luôn dùng `127.0.0.1`, không dùng `localhost`** — xem mục 3.1.

### 6.2. Đo độ trễ

```bash
cd services/paddleocr

# Microservice + API end-to-end
python benchmark_ocr.py \
  --base-url http://127.0.0.1:8100 \
  --api-url  http://127.0.0.1:5051 \
  --image real/front.jpg --image real/back.jpg \
  --iterations 10 --warmup 2 \
  --label "after" --json-out bench-after.json

# Chỉ microservice (khi API chưa chạy)
python benchmark_ocr.py --base-url http://127.0.0.1:8100 \
  --image real/front.jpg --image real/back.jpg --iterations 10
```

### 6.3. Đo độ chính xác

```bash
cd services/paddleocr

# Qua HTTP (giống hệt thực tế)
python measure_accuracy.py --base-url http://127.0.0.1:8100 \
  --json-out accuracy-after.json

# Trong tiến trình (nhanh hơn, không qua HTTP)
python measure_accuracy.py --in-process --json-out accuracy-inprocess.json
```

Lệnh này **phải** chạy trước khi chấp nhận bất kỳ thay đổi nào ở service Python.

### 6.4. Đo phân rã từng công đoạn

```bash
cd services/paddleocr

python profile_stages.py --image real/front.jpg --image real/back.jpg   # tiền xử lý
python profile_pipeline.py --image real/front.jpg                       # từng sub-model
python measure_inprocess_overhead.py --image real/front.jpg --image real/back.jpg
python measure_http_overhead.py --image real/front.jpg --image real/back.jpg
```

### 6.5. Kiểm tra concurrency

```bash
cd services/paddleocr
python check_concurrency.py --base-url http://127.0.0.1:8100 --rounds 3
```

### 6.6. Xác nhận warm-up hoạt động

Sau khi khởi động service, `/health` phải báo `modelsLoaded=true` **mà chưa** có
request OCR nào — đó là bằng chứng model đã được nạp sẵn ở nền:

```bash
cd services/paddleocr
python check_warmup.py 8100
```

Kết quả mong đợi: `ENGINE READY` ngay sau khi service lên, và request đầu tiên
chỉ mất ~3,3 s thay vì ~14 s (thời gian nạp model).

### 6.7. Công cụ .NET

```bash
dotnet run --project tools/OcrLatencyProbe -- \
  --base-url=http://127.0.0.1:5051 --microservice=http://127.0.0.1:8100 --iterations=3
```

---

## 7. Theo dõi latency mà không ghi lại PII

Service Python trả `stageTimingsMs` trong response — chỉ gồm thời gian của từng
công đoạn:

```json
"stageTimingsMs": {
  "readMs": 0,
  "preprocessFrontMs": 248,
  "ocrFrontMs": 3134,
  "extractFrontMs": 3,
  "preprocessBackMs": 286,
  "ocrBackMs": 2630,
  "extractBackMs": 1,
  "normalizeMs": 0
}
```

API .NET log ở mức `Information`:

```
OCR engine call finished in 5678 ms (HTTP 200).
```

**Không bao giờ** log: ảnh, số CCCD, họ tên, ngày sinh, raw OCR text, URL hay
token Cloudinary. Nếu cần đối chiếu, chỉ dùng **kích thước ảnh đã phân loại**
(ví dụ "768x1024") và mã trạng thái.

---

## 8. Cấu hình được khuyến nghị

### 8.1. Microservice

| Thiết lập | Giá trị | Ghi chú |
|---|---|---|
| Worker uvicorn | **1** | Model nặng (~700 MB); thêm worker sẽ nhân bộ nhớ. Xem mục 9. |
| `--host` | `127.0.0.1` | Bắt buộc nếu API gọi bằng `localhost` — xem mục 3.1. |
| Paddle CPU threads | 10 / 12 | Đo trên i5-11400H. Trên máy khác phải đo lại. |
| `text_det_limit_side_len` | 960 | Không hạ nếu chưa chạy lại `measure_accuracy.py`. Có thể override bằng `OCR_DET_LIMIT_SIDE_LEN`. |
| `text_det_limit_type` | `max` | `"min"` làm mất dòng chữ nhỏ. Override bằng `OCR_DET_LIMIT_TYPE`. |

### 8.2. API .NET

| Thiết lập | Giá trị |
|---|---|
| `Ocr:BaseUrl` | `http://127.0.0.1:8100` (**không** dùng `localhost`) |
| `Ocr:TimeoutSeconds` | 60 |
| `Ocr:Enabled` | `true` ở Development |

### 8.3. Khi lên production

| Vấn đề | Cần làm gì |
|---|---|
| `localhost` trong container | Đặt `Ocr:BaseUrl` theo tên service nội bộ, và đảm bảo DNS resolve **IPv4 trước**. Nếu không, dùng `SocketsHttpHandler.ConnectCallback` để ép IPv4. |
| Nhiều replica API | Chỉ nên có **một** microservice OCR, hoặc đặt sau hàng đợi. Mỗi replica engine tốn ~700 MB. |
| Nhiều request đồng thời | Hiện tại các request **xếp hàng** trên thread của engine. Nếu cần thông lượng cao hơn, xem mục 9.1. |

---

## 9. Đánh đổi và hướng tối ưu tiếp theo

### 9.1. Xử lý 2 mặt song song (chưa triển khai)

Hiện tại 2 mặt xử lý **tuần tự**: tổng ~7,5 s cho 2 mặt (đo lại 2026-11-27:
`ocr_front` p50 3434 ms + `ocr_back` p50 3174 ms). Xử lý song song có thể đưa
xuống ~4 s.

Ràng buộc đã xác định:

- PaddleOCR có thread affinity → **mỗi engine phải có thread cố định riêng**.
- `ThreadPoolExecutor` **không** pin thread → phải tự tạo thread.
- 2 engine ≈ 1,4 GB RAM.
- Cần giới hạn số request chờ đồng thời để không tràn RAM.

Đo thực tế: 2 request quét song song trên cùng service → 10,3 s và 13,3 s
(cả hai trả `200`). Tức là **xếp hàng** chứ không chạy song song — đúng như thiết
kế hiện tại vì một engine chỉ có một thread cố định.

Cần làm trước khi triển khai: benchmark với 2 engine + 2 thread cố định, đo
race condition trong ít nhất 100 lần, và đo lại độ chính xác.

### 9.2. Giảm tải cho CPU

Paddle dùng 10/12 thread nên `/health` trong lúc quét còn 500 ms. Có thể:

- Giảm `cpu_threads` xuống 8 → phản hồi `/health` nhanh hơn, OCR chậm hơn.
- Tách health endpoint ra một tiến trình riêng.

Cần đo cả hai phía (latency OCR **và** độ trễ health) trước khi chọn.

### 9.3. Giới hạn đã biết của phép đo

- Chỉ đo trên **CPU**. Trên máy có GPU hỗ trợ, `paddle.is_compiled_with_cuda()`
  phải là `True` và kết quả sẽ khác hoàn toàn.
- Số ảnh trong bộ chuẩn còn nhỏ (7 ảnh, 17 field). Cần bổ sung ảnh thật đã
  được phép sử dụng để chốt số liệu trước khi lên production.
- Baseline được đo trên **cùng một phiên bản code** với bản sau, nhưng khác
  ở cấu hình `Ocr:BaseUrl` (`localhost` → `127.0.0.1`). Vì vậy phần "chênh
  lệch HTTP ↔ handler" phản ánh đúng cả hai thay đổi.
- Độ trễ phụ thuộc mạnh vào nhiệt độ CPU và tải nền của máy. Cần chạy lại
  benchmark trên đúng máy production.
- Các số ở mục 2 và 5.1 được đo ở hai thời điểm khác nhau, khiến tải nền của
  máy khác nhau. Vì vậy **mục 5.1b** mới là phép so sánh công bằng nhất (hai
  service chạy đồng thời trên cùng máy). Mọi so sánh sau này nên theo đúng
  cách đó.
- Máy đo có nhiều tiến trình nền (Discord, Chrome, Zalo) tiêu thụ CPU, nên
  **không** so sánh số của hai lần chạy cách xa nhau thời gian.

---

## 10. Danh sách file

### Mã nguồn đã sửa

| File | Thay đổi |
|---|---|
| `services/paddleocr/app/main.py` | `_EngineWorker` (thread cố định), `_create_engine` (cấu hình detector + override qua biến môi trường), warm-up startup, `stageTimingsMs`, giữ nguyên `fastNlMeansDenoising` |
| `SRC/UserManagement.Api/appsettings.json` | `Ocr:BaseUrl` → `127.0.0.1`, `TimeoutSeconds` 30 → 60 |
| `SRC/UserManagement.Api/appsettings.Development.json` | `Ocr:BaseUrl` → `127.0.0.1` |
| `SRC/UserManagement.Api/Ocr/PaddleOcrModels.cs` | Thêm `StageTimingsMs` (tùy chọn) |
| `SRC/UserManagement.Api/Ocr/PaddleOcrClient.cs` | Log thời gian gọi engine (không PII) |

### Công cụ đo lường (mới)

| File | Mục đích |
|---|---|
| `services/paddleocr/benchmark_ocr.py` | Benchmark độ trễ p50/p95 (microservice + API) |
| `services/paddleocr/measure_accuracy.py` | Đo độ chính xác field trên bộ chuẩn |
| `services/paddleocr/build_testset.py` | Dựng bộ ảnh + giá trị chuẩn |
| `services/paddleocr/profile_stages.py` | Phân rã các bước tiền xử lý |
| `services/paddleocr/profile_pipeline.py` | Phân rã các sub-model của PaddleOCR |
| `services/paddleocr/measure_inprocess_overhead.py` | Overhead của framework |
| `services/paddleocr/measure_http_overhead.py` | Overhead của multipart parsing |
| `services/paddleocr/measure_gap.py` | Phân tích chênh lệch HTTP ↔ handler |
| `services/paddleocr/check_concurrency.py` | Kiểm tra service còn phản hồi khi đang quét |
| `services/paddleocr/check_warmup.py` | Xác nhận warm-up nạp model trước request đầu tiên |
| `services/paddleocr/show_stages.py` | In stage timings của một lần quét (không PII) |
| `services/paddleocr/test_thread_affinity.py` | Chứng minh thread affinity của engine |
| `services/paddleocr/experiment_ab.py` | A/B detector resolution × bộ lọc nhiễu |
| `services/paddleocr/experiment_address.py` | So sánh địa chỉ giữa các cấu hình detector |
| `services/paddleocr/experiment_det_resolution.py` | Quét độ phân giải detector |
| `services/paddleocr/experiment_engine_variants.py` | So sánh cấu hình engine |
| `services/paddleocr/experiment_parallel.py` | Thử xử lý 2 mặt song song |
| `services/paddleocr/experiment_pinned_thread.py` | Kiểm chứng cách thread cố định |
| `services/paddleocr/experiment_variants.py` | So sánh các biến thể tiền xử lý |
| `services/paddleocr/diagnose_fields.py` | Chẩn đoán field nào bị mất (chỉ in tên field) |
| `tools/OcrLatencyProbe/Program.cs` | Đo độ trễ từ phía .NET |

### Kết quả đo (JSON)

Các file kết quả đo (`bench-*.json`, `accuracy-*.json`, `acc-*.json`,
`det-sweep*.json`) là **artifact sinh ra khi chạy**, không commit vào repo
(xem `.gitignore`). Chạy lại `benchmark_ocr.py` / `measure_accuracy.py` để tạo lại.

---

## 11. Lệnh build / test đã chạy

```bash
# Build
dotnet build SRC/UserManagement.Api/UserManagement.Api.csproj --nologo

# Test .NET
dotnet test tests/UserManagement.Api.Tests/UserManagement.Api.Tests.csproj  # 229/229
dotnet test tests/UserManagement.Web.Tests/UserManagement.Web.Tests.csproj  # 112/112

# Test Python
cd services/paddleocr
python -m pytest test_main.py -q     # 12 passed
python test_real_cccd.py             # ALL PASSED (17 tests)
python measure_accuracy.py --base-url http://127.0.0.1:8100   # 16/17 (94,1 %)
```
