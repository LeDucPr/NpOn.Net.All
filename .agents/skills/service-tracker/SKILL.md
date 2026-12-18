---
name: service-tracker
description: "Quy chuẩn kiến trúc và vận hành NpOn.TrackerService trong NpOn.Net V3: GrpcWorkerProgram, Pure Code-First gRPC (NpOn.ITrackerService), đường ống ghi log bất đồng bộ 3 phân vùng (Error/Warning/Normal) Fire-and-Forget, Database-per-Service ClickHouse DDL & ETrackerQueryCode nội bộ, Kafka 3-topic và Prometheus /metrics + Grafana alerts."
---

# Kỹ Năng Thiết Kế & Giám Sát `Tracker` (`Tracker & Telemetry Skill`)

Tài liệu này quy định kiến trúc thu thập log/telemetry tốc độ cao, cô lập lỗi 3 phân vùng, lưu trữ OLAP ClickHouse và giám sát Prometheus/Grafana cho **`NpOn.TrackerService`** trong **NpOn.Net V3**.

---

## 1. Đường Ống Ghi Log Bất Đồng Bộ 3 Phân Vùng (`Fire-and-Forget 3-Partition Pipeline`)

- **Host, Hợp Đồng Pure Code-First gRPC & Cô Lập Tuyệt Đối (`Zero AccountService/RabbitMQ Coupling`)**:
  - `NpOn.TrackerService` lắng nghe gRPC HTTP/2 tại cổng `40003` và HTTP nội bộ (`/healthz*`, `/metrics`) tại cổng `40013` (`ListenAnyIP`), kế thừa `GrpcWorkerProgram` kèm `TrackerServiceReadinessCheck`.
  - Dùng **100% Pure Code-First gRPC** (`protobuf-net.Grpc`) qua 6 shared contract packages (`NpOn.TrackerEnum`, `NpOn.TrackerConstant`, `NpOn.TrackerServiceCommand`, `NpOn.TrackerServiceReadModel`, `NpOn.ITrackerService`, `NpOn.Tracker2WayService`).
  - **Ràng buộc Static Stability tuyệt đối**: `NpOn.TrackerService` **CHỈ** dùng `NpOn.Grpc` (`GrpcServerAuthMiddleware` + `[InterServiceOnly]` từ `NpOn.Grpc.Auth` trên `TrackerLogService.PushLogs`). **Tuyệt đối cấm** tham chiếu `NpOn.IAccountService`, `NpOn.Security.Jwt`, `NpOn.Security.Grpc`, `NpOn.Security.EdgeSync`, `NpOn.EdgeAuth.RabbitMq`, `NpOn.Messaging.RabbitMq`, `NpOn.Data.Redis` không dùng, cấu hình `EdgeSecurity:*`, hay outbound Envoy `:15004` (`accountservice_mtls`) trong code, Docker và Kubernetes — đảm bảo `TrackerService` hoạt động độc lập 100% ngay cả khi `AccountService` và RabbitMQ sập.
  - `PushLogs(...)` chỉ đẩy bản ghi vào `ITrackerLogIngestionQueue` (`TrackerLogPartitionedQueue`) và trả kết quả ngay; không `await` ClickHouse hay Kafka trên luồng gRPC.
- **3 Kênh Giới Hạn Tách Biệt Vật Lý (`ETrackerSeverityBucket`: `Error = 3`, `Warning = 2`, `Normal = 1`)**:
  - **`Error`** (`ErrorCap = 20000`, `ErrorBatch = 200 / 250ms`): Bảo toàn tối đa, không bị lưu lượng `Normal` chèn ép.
  - **`Warning`** (`WarningCap = 20000`, `WarningBatch = 500 / 1000ms`): Tách biệt hoàn toàn khỏi luồng `Normal`.
  - **`Normal`** (`NormalCap = 50000`, `NormalBatch = 2000 / 2500ms`): Áp dụng **`DropOldest`** khi bùng nổ lưu lượng, bảo vệ **0% rớt log ở kênh `Error` và `Warning`**.
- **Background Flush**: `TrackerLogBatchWriterService` chạy 3 vòng lặp song song đẩy batch xuống `ITrackerLogBatchSink` (`ClickHouseKafkaTrackerLogSink`).

---

## 2. Database-per-Service Ownership: ClickHouse DDL & `ETrackerQueryCode` Nội Bộ

- **`TrackerService` tự sở hữu toàn bộ ClickHouse schema, TTL và câu truy vấn đọc (`ETrackerQueryCode`):**
  - Toàn bộ câu truy vấn ClickHouse (`SystemLogSearchBySeverity`, `SystemLogSearchByTrace`, `SystemLogStatsByMinute`) được định nghĩa trực tiếp trong `Tracker` (`SystemLogStorageAdapter` dùng parameterized `NpOnDbExecuteCommand` + `NpOn.Data.ClickHouse`) — **không** gọi dịch vụ catalog SQL bên ngoài lúc chạy (**Static Stability**).
- **Bảng chính `system_log` (`ReplacingMergeTree(created_at)`)**:
  - `PARTITION BY (toYYYYMM(created_at), severity_bucket)` và `ORDER BY (severity_bucket, service_name, event_date, created_at, id)`.
  - `LowCardinality(String)`, nén `CODEC(Delta, ZSTD(1))` / `CODEC(ZSTD(3))`, chỉ mục `BloomFilter` / `TokenBF` trên `trace_id`, `query_code`, `error_code`.
  - TTL theo mức độ: `normal` **14 ngày**, `warning` **60 ngày**, `error` **180 ngày** (`ttl_only_drop_parts = 1`).
  - Mọi `DateTime` chuẩn hóa UTC (`DateTimeKind.Utc`) trước khi gọi `ClickHouseBulkCopy`.
- **Materialized View `mv_system_log_1m_stats` (`SummingMergeTree`)**:
  - Tổng hợp sẵn theo phút (`bucket_minute`, `total_count`), khớp 100% giữa SQL DDL, `SystemLogMinuteStatsRModel` và Grafana dashboard.

---

## 3. Định Tuyến Kafka 3 Topic & Giám Sát Prometheus `/metrics`

- **Optional Kafka 3-Topic Routing (`IsUseKafka: true`)**: Phát song song batch lên `npon.logs.error`, `npon.logs.warning`, `npon.logs.normal` để SIEM / Alerting tiêu thụ trực tiếp luồng lỗi.
- **Endpoint `/metrics` (`TrackerLogMetrics`)**:
  - `npon_tracker_logs_ingested_total{severity_bucket,category}`
  - `npon_tracker_logs_persisted_total{severity_bucket}`
  - `npon_tracker_logs_dropped_total{severity_bucket}`
  - `npon_tracker_queue_depth{severity_bucket}`
  - `npon_tracker_batch_flush_duration_ms{severity_bucket}`
  - `npon_tracker_batch_flush_count_total{severity_bucket}`
- **Alert Rules trọng yếu**: `HighTrackerErrorRate`, `TrackerErrorLogsDropped` (`severity_bucket="error" > 0`), `TrackerErrorQueueBacklog` (`> 5000`).
- Tham khảo quy chuẩn phía thượng nguồn (`NpOn.Observability.Tracker`, `TraceContext`, `SensitiveDataMasker`, NDJSON WAL fallback) tại [observability-logging-correlation](../observability-logging-correlation/SKILL.md).

---

## 🇻🇳 Bảng Dịch & Mô Tả Thuật Ngữ (Tiếng Anh → Tiếng Việt → Mô Tả Tiếng Việt)

| Thuật ngữ Tiếng Anh | Dịch sang Tiếng Việt | Mô tả Tiếng Việt |
| :--- | :--- | :--- |
| **Backpressure / Load Shedding** | Điều tiết áp lực ngược / Xả tải | Áp dụng `DropOldest` trên kênh `Normal` khi quá tải để bảo vệ kênh `Error` và `Warning`. |
| **BloomFilter / TokenBF Index** | Chỉ mục lọc xác suất Bloom / Token | Chỉ mục phụ ClickHouse tăng tốc tìm kiếm theo `trace_id`, `query_code`, `error_code`. |
| **Bounded Channel** | Kênh đệm giới hạn dung lượng | Hàng đợi lock-free trong RAM giới hạn số phần tử chống OOM khi ClickHouse chậm. |
| **Database-per-Service Ownership** | Quyền sở hữu CSDL riêng theo dịch vụ | `TrackerService` tự quản lý ClickHouse DDL, TTL và mọi câu truy vấn đọc `ETrackerQueryCode`. |
| **Fire-and-Forget** | Ghi bất đồng bộ không chờ phản hồi | `PushLogs` chỉ đưa vào hàng đợi và trả về ngay, tách biệt độ trễ lưu trữ khỏi luồng RPC. |
| **Materialized View (`SummingMergeTree`)** | Bảng tổng hợp tự động theo luồng ghi | `mv_system_log_1m_stats` cộng dồn thống kê log theo phút ngay khi ClickHouse nhận batch. |
| **OLAP (Online Analytical Processing)** | Xử lý phân tích dữ liệu lớn trực tuyến | Hệ lưu trữ dạng cột ClickHouse tối ưu nén `ZSTD` và thống kê log hàng tỷ bản ghi. |
| **Partition Isolation** | Cô lập tải theo phân vùng mức độ | Tách 3 hàng đợi và 3 worker độc lập cho `Error`, `Warning`, `Normal` để không chèn ép lẫn nhau. |
| **ReplacingMergeTree** | Engine bảng hợp nhất khử trùng lặp | Engine ClickHouse hỗ trợ phân vùng `(toYYYYMM(created_at), severity_bucket)` và tự gọn dữ liệu nền. |
| **Static Stability** | Tính ổn định tĩnh | Cô lập tuyệt đối `TrackerService` khỏi `AccountService`, `NpOn.Security.Jwt`, RabbitMQ và `EdgeSecurity:*`. |
| **TTL (Time To Live)** | Thời gian sống lưu trữ dữ liệu | Tự động xóa dữ liệu cũ theo phân vùng mức độ (`normal` 14d, `warning` 60d, `error` 180d). |
