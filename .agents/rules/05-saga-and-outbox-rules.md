# Rule 05: Distributed Saga, Optimistic Concurrency & Multi-Engine Audit

## 1. Kiến Trúc Saga Không Khóa (`NpOn.Saga` + `NpOn.Saga.*`)

- **Phân bổ gói theo DAG**:
  - Hợp đồng và engine lõi (`ISagaOutboxStore`, `ISagaInboxStore`, `ISagaAuditSink`, `CompiledSagaMetadata`, DTO `record`s) nằm tại `NpOn.Core/src/NpOn.Saga`.
  - Adapter thực thi nằm tại `NpOn.Core.Infras/src/Saga/` (`NpOn.Saga.Postgres`, `NpOn.Saga.ClickHouse`, `NpOn.Saga.RabbitMq`).
- **Không dùng Distributed Locks**: Cấm `SELECT FOR UPDATE` xuyên mạng hoặc 2PC. Áp dụng Local Transactions + Eventual Consistency + Compensating Actions.
- **Tách ranh giới Outbox trong `AccountService`**: Lưu bảng nội bộ (`acc_srv_account_login`, `acc_srv_account_login_hist`) trực tiếp trong transaction của Account DB; chỉ dùng `NpOn.Saga` Outbox (`NpOn.Saga.Postgres` + `NpOn.Saga.RabbitMq`) cho sự kiện tích hợp liên dịch vụ (`SessionRevokedEvent`, `AccountDisabledEvent`, `PermissionUpdatedEvent`, `EdgeAuthInvalidationEvent` phát tới RabbitMQ fanout `npon.edge.auth.invalidation`, và Audit event).

---

## 2. Khóa Xung Đột 3 Lớp (OCC + Outbox + Inbox)

1. **Optimistic Concurrency Control (`version`)**: Mọi thực thể Saga bắt buộc kiểm tra `WHERE version = @expected_version`; nếu `affected_rows == 0`, từ chối ghi đè và báo xung đột ngay.
2. **Transactional Outbox**: Lưu cùng ACID transaction với nghiệp vụ, đóng dấu `(entity_key, pre_version, post_version, sequence_number)`, dùng `Partition Key = entity_key` để giữ thứ tự FIFO.
3. **Inbox Causality Guard**: Chỉ chấp nhận event khi `event.pre_version == last_applied_version` để chặn event trùng lặp hoặc đến sai thứ tự.

---

## 3. Native Multi-Engine `MERGE`, Khóa 10-Byte & Delta-Only Audit

- **PostgreSQL / YugabyteDB**: `RETURNING (xmax = 0) AS is_insert` + `NpgsqlBinaryImporter` (`COPY ... FROM STDIN BINARY`).
- **MSSQL**: `MERGE ... OUTPUT $action, DELETED.*, INSERTED.*` + `SqlBulkCopy`.
- **MySQL**: `affected_rows` (1: Insert, 2: Update) + `LOAD DATA LOCAL INFILE`.
- **ClickHouse**: `ReplacingMergeTree(version)` + `ClickHouseBulkCopy`.
- **ScyllaDB / Cassandra**: Paxos LWT `IF version = :expected_ver` + Token-Aware batched prepared statements.
- **Zero-Allocation Composite Key & Delta-Only**:
  - Bảng đa khóa dùng `stackalloc char[128]` + `FarmHash64` tạo khóa 10 bytes `(entity_type_id: INT2, key_hash: BIGINT)`.
  - Chỉ ghi trường thực sự thay đổi vào audit log; nếu không đổi, gán `EMergeClassification.NoOp` và bỏ qua ghi để tránh Write Amplification.
  - Đệm bất đồng bộ qua `System.Threading.Channels` trước khi flush sang Audit DB.

---

## 🇻🇳 Bảng Dịch & Mô Tả Thuật Ngữ (Tiếng Anh → Tiếng Việt → Mô Tả Tiếng Việt)

| Thuật ngữ Tiếng Anh | Dịch sang Tiếng Việt | Mô tả Tiếng Việt |
| :--- | :--- | :--- |
| **Delta-Only Audit** | Kiểm toán chỉ ghi phần thay đổi | Chỉ lưu các trường có giá trị cũ/mới khác nhau và bỏ qua trường hợp `EMergeClassification.NoOp`. |
| **Inbox Causality Guard** | Bộ bảo vệ thứ tự nhân quả Inbox | Kiểm tra `pre_version == last_applied_version` để bảo đảm event không bị áp dụng sai thứ tự. |
| **Optimistic Concurrency Control (OCC)** | Kiểm soát đồng thời lạc quan | Dùng cột `version` CAS token chống ghi đè xung đột mà không giữ khóa bi quan trên DB. |
| **Transactional Outbox** | Hộp thư đi gắn giao dịch | Ghi sự kiện tích hợp vào bảng Outbox trong cùng ACID transaction với dữ liệu nghiệp vụ. |
