---
name: observability-logging-correlation
description: "Quy chuẩn quan sát phân tán OpenTelemetry + ClickHouse + Prometheus + Grafana cho NpOn.Net V3 (NpOn.Observability.Tracker): W3C traceparent, CorrelationId, [LoggerMessage] zero-allocation, SensitiveDataMasker, BoundedChannel 3 kênh + NDJSON WAL fallback và Exemplars."
---

# Kỹ Năng Quan Sát Phân Tán & Tương Quan Log (`Observability, Logging & Correlation Skill`)

Kỹ năng này quy định chuẩn mực thu thập log, metric và **Distributed Tracing** (*Truy vết phân tán*) xuyên suốt `NpOn.Platform` (`NpOn.Observability.Tracker`) và `NpOn.Net.V3` (`NpOn.SSO`, `AccountService`, `TrackerService`).

---

## 1. Lan Truyền Ngữ Cảnh Truy Vết Phân Tán (`W3C traceparent` & `TraceContext`)

- **Chuẩn `Activity.Current` + `AsyncLocal` (`TraceContext`):**
  - Mỗi HTTP request đi qua `TrackerGatewayLoggingMiddleware` hoặc gRPC request vào `TrackerGrpcLoggingInterceptor` khởi tạo/khôi phục `Activity` theo thứ tự ưu tiên: `traceparent` (`00-<32hex>-<16hex>-01`) $\rightarrow$ `X-Trace-Id` $\rightarrow$ `HttpContext.TraceIdentifier` $\rightarrow$ `IndexerMode.CreateHexGuidString()`.
  - gRPC metadata chuyển tiếp chuẩn hóa: `traceparent`, `x-trace-id`, `x-correlation-id`, `x-account-id`.
- **Tách biệt `CorrelationId` và `ProcessUid`:**
  - `CorrelationId` dùng cho tra cứu hỗ trợ vận hành theo định dạng dễ đọc (`HC-yyyyMMdd-HHmmss-XXXXXX`), trả về trên header `X-Trace-Id`, `X-Correlation-Id`, `X-Request-Id` và `CommonApiResponse.TraceId`.
  - `ProcessUid` (`Guid?`) giữ riêng cho mã quy trình/Saga nghiệp vụ; không gán nhầm `SpanId` vào `ProcessUid`.
- **Đồng bộ trường tương quan qua Pure Code-First `NpOn.ITrackerService` (`TrackerLogAddCommand`):**
  - Điền đầy đủ: `trace_id`, `correlation_id`, `service_name`, `action_name`, `category`, `severity_bucket`, `status_code`, `duration_ms`, `account_id`, `client_ip`, `error_code`, `query_code`, `process_uid`, `span_id`, `parent_span_id`.

---

## 2. Structured Logging Zero-Allocation & Che Giấu Bí Mật (`SensitiveDataMasker`)

- **Cấm String Interpolation trên Hot-Path:**
  - Sử dụng `[LoggerMessage(EventId = ..., Level = LogLevel.Warning, Message = "... {TraceId}")] static partial void Log...(ILogger logger, string traceId);` để tránh boxing và cấp phát chuỗi khi log level bị tắt.
  - Tuyệt đối không chèn `$"..."` vào `_logger.Log*` trong middleware, gRPC interceptor hay vòng lặp UDAL (`GC Gen2 = 0`).
- **Quy chuẩn Che Giấu Bí Mật (`SensitiveDataMasker`):**
  - Mọi payload, query string, form, header và exception message trước khi gán vào `InputPayload` / `ErrorMessage` phải qua `SensitiveDataMasker` thay thế bằng `"***"`.
  - Danh sách khóa nhạy cảm: `password`, `oldPassword`, `newPassword`, `confirmPassword`, `passwd`, `pwd`, `secret`, `clientSecret`, `token`, `accessToken`, `access_token`, `refreshToken`, `refresh_token`, `idToken`, `firebaseToken`, `jwt`, `authorization`, `apiKey`, `api_key`, `privateKey`, `private_key`, `cookie`, `otp`, `pin`, `passcode`, `connectionstring`.
  - Che được cả giá trị số (`"otp": 123456`), JSON escaped (`\"password\":\"...\"`), và chuỗi `Bearer <jwt>`; giới hạn đọc stream body tối đa **32 KB** và cắt gọn về `4096` ký tự.

---

## 3. Đường Ống Bất Đồng Bộ & Chịu Lỗi Hai Tầng (`Dual-Tier Resilience`)

- **Hot-Path Non-Blocking (`TrackerLogChannelPublisher`):**
  - Request thread chỉ gọi `ITelemetryLogPublisher.TryPublish(...)` vào 3 `BoundedChannel` tách biệt (`Error`, `Warning`, `Normal`).
  - Chỉ áp dụng `DropOldest` cho kênh `Normal` khi quá tải; bảo vệ 100% kênh `Error` và `Warning`.
  - Tiêm `ITelemetryLogPublisher` qua DI — không ghi đè delegate static toàn cục.
- **Dự phòng khi `TrackerService` / ClickHouse gián đoạn (`ITelemetryFallbackSink` tại Composition Root):**
  1. Ghi ra **Local Rolling NDJSON WAL** mang đủ trường JSON (Promtail đẩy lên Loki tra cứu ngay theo `trace_id`, đồng thời replay khi `TrackerService` hồi phục); hoặc
  2. Đẩy sang Kafka/RabbitMQ DLQ ở tầng Adapter nếu môi trường bật broker.
  - Luôn tăng metric counter `npon_service_tracker_dropped_total` / `npon_service_tracker_fallback_total`, không nuốt lỗi âm thầm.

---

## 4. Tối Ưu ClickHouse, Prometheus Exemplars & Grafana Correlation

- **ClickHouse (`system_log` & `mv_system_log_1m_stats`):**
  - Dùng `ReplacingMergeTree(created_at)`, `LowCardinality(String)`, nén `CODEC(Delta, ZSTD(1))` / `CODEC(ZSTD(3))`, `BloomFilter` trên `trace_id`/`query_code`/`error_code`, phân vùng `(toYYYYMM(created_at), severity_bucket)` và `TTL ... DELETE` (`14d` Normal, `60d` Warning, `180d` Error).
  - Mọi `DateTime` trước khi `ClickHouseBulkCopy` bắt buộc chuẩn hóa UTC (`DateTimeKind.Utc`).
- **Prometheus & Grafana Drill-Down:**
  - Tách cổng gRPC HTTP/2 (`40003`) và cổng Prometheus `/metrics` HTTP/1.1 (`40013`) bind `ListenAnyIP`.
  - Gắn `trace_id` vào **Prometheus Exemplars** của Histogram `npon_service_request_duration_ms_bucket` để nhảy 1-click giữa Prometheus $\rightarrow$ ClickHouse $\rightarrow$ Loki.
  - Xem thêm chi tiết vận hành `TrackerService` tại [service-tracker](../service-tracker/SKILL.md) và ranh giới DI tại [clean-boundaries-di](../clean-boundaries-di/SKILL.md).

---

## 🇻🇳 Bảng Dịch & Mô Tả Thuật Ngữ (Tiếng Anh → Tiếng Việt → Mô Tả Tiếng Việt)

| Thuật ngữ Tiếng Anh | Dịch sang Tiếng Việt | Mô tả Tiếng Việt |
| :--- | :--- | :--- |
| **BloomFilter Index** | Chỉ mục lọc xác suất Bloom | Chỉ mục phụ ClickHouse tăng tốc khoanh vùng `trace_id`, `error_code` và `query_code`. |
| **Bounded Channel** | Kênh đệm giới hạn dung lượng | Hàng đợi bất đồng bộ giới hạn phần tử trong RAM ngăn tràn bộ nhớ (OOM) khi collector chậm. |
| **Correlation ID** | Mã tương quan nghiệp vụ | Định danh dễ đọc giúp tra cứu đồng bộ log HTTP, gRPC, Broker và phản hồi lỗi API. |
| **Distributed Tracing** | Truy vết phân tán | Theo dõi hành trình xuyên suốt một yêu cầu qua Gateway, Microservices và Message Broker bằng W3C `traceparent`. |
| **Dual-Tier Resilience** | Khả năng chịu lỗi hai tầng | Kết hợp gRPC channel tốc độ cao làm đường chính và NDJSON WAL / DLQ làm đường dự phòng chống mất log `Error`. |
| **LowCardinality** | Kiểu dữ liệu ít giá trị rời rạc | Kiểu từ điển của ClickHouse tối ưu RAM và tốc độ lọc cho `service_name`, `action_name`. |
| **Prometheus Exemplars** | Mẫu dẫn chứng trên chỉ số | Nhãn `trace_id` đính kèm vào điểm dữ liệu histogram giúp mở ngay trace gây spike P95/P99. |
| **Secret Masking** | Che giấu thông tin bí mật | Thay thế mật khẩu, token, OTP, JWT, chuỗi kết nối bằng `"***"` qua `SensitiveDataMasker`. |
| **Write-Ahead Log (WAL)** | Nhật ký ghi trước trên đĩa | File NDJSON xoay vòng tạm lưu telemetry khi `TrackerService` gián đoạn để Loki đọc và replay sau. |
