---
name: saga-and-audit
description: "Thiết kế và kiểm thử luồng Saga trong NpOn.Core (NpOn.Saga) và NpOn.Core.Infras (NpOn.Saga.*): Transactional Outbox, Transactional Inbox (Idempotency), Non-blocking Lock-Free execution, Native MERGE auditing với PostgreSQL RETURNING và Binary Protocol COPY."
---

# Kỹ Năng Thiết Kế Saga Đa Engine & Khóa Xung Đột (`Saga, Multi-Engine & Concurrency Control Skill`)

Kỹ năng này hướng dẫn triển khai các giao dịch phân tán không khóa (**Lock-Free Saga** qua `NpOn.Saga` trong `NpOn.Core` và các concrete adapter `NpOn.Saga.Postgres`, `NpOn.Saga.ClickHouse`, `NpOn.Saga.RabbitMq` trong `NpOn.Core.Infras`), xử lý xung đột đồng thời và thực thi lệnh `MERGE` + Audit tốc độ cao trên đa database engine.

---

## 1. Cơ Chế "Khóa Xung Đột" (`Optimistic Concurrency Control` — 3 Lớp Bảo Vệ)

### Vấn Đề
Khi 2 tiến trình cùng đọc một bản ghi và ghi đè nối tiếp nhau, sẽ xảy ra hiện tượng **Lost Update** và làm gãy Audit Trail trong Inbox:
- Thread A đọc Version 1 $\rightarrow$ ghi Version 2 (Audit: $V_1 \rightarrow V_2$).
- Thread B đọc Version 1 $\rightarrow$ ghi Version 2' (Audit: $V_1 \rightarrow V_{2'}$).

### Quy Chuẩn Triển Khai 3 Lớp Bảo Vệ
1. **Lớp 1: Domain Entity Versioning (`CAS Token`)**:
   - Mọi bản ghi tham gia Saga bắt buộc có cột `version: long`.
   - Lệnh `UPDATE` hoặc `MERGE` bắt buộc kiểm tra `WHERE version = @expected_version`.
   - Nếu `affected_rows == 0`: Ném `SagaConcurrencyConflictException` ngay lập tức, rollback transaction và không ghi event rác vào Outbox.
2. **Lớp 2: Outbox Causality Token & Partition Ordering**:
   - Outbox event bắt buộc mang `(entity_key, pre_version, post_version, sequence_number)`.
   - Khi publish lên Kafka / RedPanda / RabbitMQ: dùng **`Partition Key = entity_key`** để đảm bảo 100% event của 1 thực thể đi tuần tự (**Strict FIFO**).
3. **Lớp 3: Inbox Causality Guard**:
   - Bảng `saga_inbox_entity_state (entity_type, entity_key, last_applied_version, last_message_id)`.
   - Chỉ áp dụng event khi `event.pre_version == last_applied_version`.
   - Nếu `event.post_version <= last_applied_version`: bỏ qua (**Duplicate / Stale**).
   - Nếu `event.pre_version > last_applied_version`: NACK / hoãn chờ event trước hoàn tất.

---

## 2. Ma Trận Đa Database Engine Cho Lệnh `MERGE` & Audit Tốc Độ Cao

| Database Engine | Cú pháp Native Merge / Upsert | Phân loại Insert vs Update (1 Pass) | Giao thức nạp Audit Siêu Tốc | Thông lượng Ước tính |
|---|---|---|---|---:|
| **PostgreSQL / YugabyteDB** | `INSERT ... ON CONFLICT (...) DO UPDATE ...` | `RETURNING (xmax = 0) AS is_insert` | `NpgsqlBinaryImporter` (`COPY ... FROM STDIN BINARY`) | **350,000 – 500,000 rec/s** |
| **Microsoft SQL Server** | `MERGE INTO Target USING Source ...` | `OUTPUT $action AS Action, DELETED.*, INSERTED.*` | `SqlBulkCopy` (TDS Protocol Streaming) | **250,000 – 400,000 rec/s** |
| **MySQL (InnoDB 8.0+)** | `INSERT INTO ... ON DUPLICATE KEY UPDATE ...` | `affected_rows` (`1` = Insert, `2` = Update) | `MySqlBulkLoader` (`LOAD DATA LOCAL INFILE`) | **200,000 – 350,000 rec/s** |
| **ClickHouse** | Append-Only Insert (`ReplacingMergeTree(version)`) | Mọi write là Insert mang `_version` mới | `ClickHouseBulkCopy` (RowBinary TCP Native) | **1,000,000+ rec/s** |
| **Cassandra / ScyllaDB** | `INSERT ... USING TIMESTAMP` | Paxos LWT: `UPDATE ... IF version = :expected_ver` | Token-Aware Batched Prepared Statements | **300,000 – 600,000 rec/s** |
| **MongoDB** | `bulkWrite` với `updateOne(..., upsert: true)` | `BulkWriteResult.UpsertedIds` | BSON Wire Protocol Batched Chunks | **150,000 – 250,000 rec/s** |

---

## 3. Kỹ Thuật Đệm Bất Đồng Bộ Lock-Free (`System.Threading.Channels`)

- Ghi audit tuyệt đối không nằm trên luồng đồng bộ (hot-path).
- Tầng UDAL đẩy batch audit vào `Channel<SagaAuditBatch>` không khóa trong RAM; Background Worker gom micro-batch mỗi 10ms hoặc 5,000 bản ghi để flush bằng Binary Stream xuống Dedicated Audit DB.

---

## 4. Kiến Trúc Kép 2-Phase Chia Sẻ ADN & Khóa Phức Hợp (`Span<char>`)

- **Phase 1 (`CommandBuilder<T>`)**: Trích xuất `EntityKey`, `ExpectedVersion`, nén payload qua `CompiledSagaMetadata` IL Emit (`ArrayPool<T>`), gắn `RETURNING id, (xmax = 0) AS is_insert, version`.
- **Phase 2 (Post-Execution)**: Đọc kết quả gọn nhẹ, ghép ADN thành `EMergeClassification.Inserted` hoặc `Updated` (`affected_rows == 0` $\rightarrow$ ném `SagaConcurrencyConflictException`, hủy buffer).
- **Zero-Allocation Composite Key**: Nối chuỗi khóa trên `stackalloc char[128]` với `ISpanFormattable`, tính `FarmHash64(span)`, khóa chính 10 bytes `(entity_type: INT2, key_hash: BIGINT)`.

---

## 5. Quy Chuẩn Ghi Audit Delta-Only (`EMergeClassification.NoOp`)

- **Cấm ghi Full Snapshot khi Update**: Chỉ lưu các trường thực sự thay đổi (`delta_changes`), trích xuất trực tiếp tại DB (`IS DISTINCT FROM` + `jsonb_strip_nulls` ở PostgreSQL hoặc `OUTPUT DELETED.*, INSERTED.*` ở MSSQL).
- Nếu không có trường nào thay đổi: phân loại `EMergeClassification.NoOp` và **bỏ qua hoàn toàn không ghi Audit**.

---

## 🇻🇳 Bảng Dịch & Mô Tả Thuật Ngữ (Tiếng Anh → Tiếng Việt → Mô Tả Tiếng Việt)

| Thuật ngữ Tiếng Anh | Dịch sang Tiếng Việt | Mô tả Tiếng Việt |
| :--- | :--- | :--- |
| **Binary Protocol COPY** | Nạp lô qua giao thức nhị phân | Ghi batch audit tốc độ cực cao (`NpgsqlBinaryImporter`, `SqlBulkCopy`, `ClickHouseBulkCopy`). |
| **Causality Guard** | Bộ bảo vệ thứ tự nhân quả | Kiểm tra `pre_version == last_applied_version` tại Inbox để không áp dụng sự kiện sai thứ tự. |
| **Delta-Only Audit** | Kiểm toán chỉ lưu phần thay đổi | Chỉ ghi nhận trường có giá trị khác biệt, bỏ qua hoàn toàn các bản ghi `NoOp`. |
| **Dual-Write** | Ghi kép không nguyên tử | Lỗi lưu DB thành công nhưng gửi broker thất bại; giải quyết triệt để bằng Transactional Outbox. |
| **Idempotency** | Tính bất biến khi lặp lại | Bảo đảm xử lý lại cùng một message không làm sai lệch trạng thái dữ liệu đích. |
| **Lock-Free Saga** | Giao dịch phân tán không khóa | Dùng chuỗi giao dịch cục bộ kết hợp bù trừ thay cho Distributed Lock chéo nhiều dịch vụ. |
| **Native MERGE Auditing** | Kiểm toán gộp bản ghi gốc của DB | Dùng `RETURNING (xmax = 0)` hoặc `OUTPUT $action` để vừa Upsert vừa phân loại Insert/Update trong 1 pass. |
| **Optimistic Concurrency Control (OCC)** | Kiểm soát xung đột lạc quan | Kiểm tra `WHERE version = @expected_version` nhằm triệt tiêu Lost Update. |
| **Transactional Outbox / Inbox** | Hộp thư đi / đến gắn giao dịch | Cơ chế đồng bộ sự kiện đáng tin cậy và chống trùng lặp cho Saga đa dịch vụ. |
