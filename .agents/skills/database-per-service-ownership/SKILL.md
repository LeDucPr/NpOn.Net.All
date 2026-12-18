---
name: database-per-service-ownership
description: "Quy chuẩn Database-per-Service Ownership trong NpOn.Net V3: loại bỏ catalog SQL trung tâm runtime, mỗi dịch vụ tự sở hữu schema/migration/query parameterized, cô lập Control-Plane khỏi Data-Plane (Static Stability), và bảo toàn 13-Engine Driver Parity (22 kiểu CQL)."
---

# Kỹ Năng Quyền Sở Hữu CSDL Theo Dịch Vụ & Driver Parity (`Database-per-Service Ownership Skill`)

Kỹ năng này thiết lập chuẩn mực kiến trúc **Database-per-Service Ownership** (*Quyền sở hữu cơ sở dữ liệu độc lập theo từng dịch vụ*) kết hợp **Static Stability** (*Tính ổn định tĩnh*) và **13-Engine Driver Parity** cho **NpOn.Net V3**.

---

## 1. Nguyên Tắc Database-per-Service Ownership

1. **Mỗi microservice làm chủ dữ liệu nội tại**:
   - `AccountService` tự sở hữu PostgreSQL database, schema migrations, và toàn bộ câu SQL nghiệp vụ định danh/phiên.
   - `TrackerService` tự sở hữu ClickHouse DDL (`system_log`, `mv_system_log_1m_stats`), TTL, và toàn bộ câu truy vấn phân tích (`ETrackerQueryCode`).
   - Mọi domain microservice mới tự sở hữu schema và migration scripts trong chính repository/thư mục dịch vụ của mình.
2. **Loại bỏ hoàn toàn Catalog SQL Trung Tâm Runtime**:
   - **Cấm** đặt một dịch vụ trung gian trên đường nóng thực thi SQL để cấp câu lệnh hay kiểu tham số qua gRPC lúc chạy.
   - Mọi truy vấn trong `*StorageAdapter` sử dụng **Parameterized Queries** gắn chặt vào mã nguồn dịch vụ (hằng số compile-time hoặc embedded `.sql` resource + `NpOnDbExecuteCommand` gõ mạnh).
3. **Lợi ích kiến trúc đạt được**:
   - Triển khai và tiến hóa schema độc lập từng dịch vụ mà không cần đồng bộ bảng ngoài.
   - Không có **Single Point of Failure** hay lỗi dây chuyền khi khởi động / cache miss.
   - Không làm rò rỉ enum driver (như `NpgsqlDbType`, `MySqlDbType`) sang dịch vụ khác.

---

## 2. Static Stability: Cô Lập Control-Plane Khỏi Data-Plane

- **Data-Plane** (Auth/Token validation, Gateway routing, Telemetry ingestion, Saga local commits) **phải luôn tự vận hành được** ngay cả khi bất kỳ dịch vụ cấu hình/Control-Plane nào tạm thời gián đoạn.
- Nếu có cấu hình dùng chung không nhạy cảm độ trễ (như từ điển đa ngôn ngữ hoặc công thức cấu hình nghiệp vụ), hãy cô lập thành dịch vụ Control-Plane bất đồng bộ hoặc snapshot cục bộ có cache last-known-good — **tuyệt đối không** biến nó thành bước đồng bộ bắt buộc trên hot-path dữ liệu.

---

## 3. Unified UDAL, Chống SQL/CQL Injection & 13-Engine Driver Parity

### 3.1 An Toàn Truy Vấn (CWE-89 Defense)
- **Parameterized Binding**: Mọi giá trị đầu vào bắt buộc truyền qua `INpOnDbCommandParam` có kiểu dữ liệu tường minh (`NpgsqlDbType`, `ECassandraDbType`, v.v.); **tuyệt đối cấm** nối chuỗi SQL/CQL thô.
- **Identifier Whitelisting**: Khi bắt buộc chọn tên bảng/cột động (ví dụ trong ETL hoặc phân vùng), phải kiểm tra khớp whitelist cố định và regex `^[a-zA-Z_][a-zA-Z0-9_]*$`.
- **Connection Throttling**: Mọi thao tác qua `IDbFactoryWrapper` phải đi qua `SemaphoreSlim` với giải phóng an toàn trong khối `finally`.

### 3.2 Quy Chuẩn 13-Engine Driver Parity (`NpOn.Data.Postgres` $\leftrightarrow$ `NpOn.Data.Cassandra`)
- Toàn bộ 13 DataProviders trong `NpOn.Core.Infras` chia sẻ cùng hợp đồng `NpOn.Data.Abstractions` và **Dynamic IL Emit** (`DynamicObjectMapper` + `NpOnTypeConverter`).
- **22 kiểu dữ liệu CQL bắt buộc kiểm thử đầy đủ trên `NpOn.Data.Cassandra` (ScyllaDB/Cassandra)**:
  1. **Số học & Nguyên thủy (10)**: `uuid` (`Guid`), `ascii` (`string`), `bigint` (`long`), `smallint` (`short`), `tinyint` (`sbyte`), `int` (`int`), `double` (`double`), `float` (`float`), `decimal` (`decimal`), `boolean` (`bool`).
  2. **Nhị phân & Định danh thời gian (2)**: `blob` (`byte[]`), `timeuuid` (`TimeUuid` $\rightarrow$ `Guid`).
  3. **Thời gian (4)**: `date` (`LocalDate` $\rightarrow$ `DateTime`/`DateOnly`), `time` (`LocalTime` $\rightarrow$ `TimeSpan`/`TimeOnly`), `timestamp` (`DateTimeOffset`/`DateTime`), `duration` (`TimeSpan`).
  4. **Mạng & Số nguyên lớn (2)**: `inet` (`System.Net.IPAddress`), `varint` (`System.Numerics.BigInteger`).
  5. **Tập hợp & Cấu trúc (4)**: `list<T>`, `set<T>`, `map<K,V>`, `tuple<...>`, cộng Strongly-Typed Enums.
- **Null-Safety & Chống Tombstone Exception**: Luôn kiểm tra `row.IsNull(c)` trước `row.GetValue(Type, c)` để không ném `NullReferenceException` khi đọc Tombstone; hỗ trợ đủ `TimeSpan -> LocalTime` và `string -> Duration` cho đủ 22 kiểu CQL.
- **Tối ưu & Kiểm định**: Dùng `PrimaryKeyCache` (`ConcurrentDictionary<string, HashSet<string>>`), `IObjectPoolStore`, `ArrayPool<object?>.Shared`, đạt `> 10,000 ops/s` và **GC Gen2 = 0**, vượt qua cả stress concurrency 50 tasks / 20 threads.

### 3.3 Quy Chuẩn Hồ Kết Nối, Giải Phóng Tài Nguyên & An Toàn Luồng Cho Toàn Bộ 18 Drivers + 3 Saga Adapters
- **Idempotent Disposal & Atomic Pool Return**: Mọi `INpOnBlock`, `NpOnDataPage`, `*ResultSetWrapper`/`*WrapperResult`, producer/consumer và `BatchChannelSession` bắt buộc bảo vệ `Dispose()` / `DisposeAsync()` bằng `Interlocked.Exchange(ref _disposed, 1)` (hoặc `Interlocked.Exchange` trên callback trả pool + `Reset()`) — tuyệt đối cấm trả trùng buffer/channel/wrapper về pool hai lần.
- **Managed Reference Hygiene (`clearArray: true`)**: Mọi `ArrayPool<object?>.Shared.Return(arr, clearArray: true)` trên mảng chứa tham chiếu managed bắt buộc truyền `clearArray: true` để tránh giữ rác lâu dài trên Gen2.
- **Safe Connection Open & Rollback**: Chỉ gán trường `Connection` sau khi `OpenAsync` thành công (lỗi giữa chừng phải đóng ngay kết nối cục bộ và trả pooled wrapper khi `Init` throw); rollback giao dịch luôn dùng `CancellationToken.None` (và giữ nguyên ngoại lệ gốc nếu rollback lỗi); `Open()` đồng bộ không được truyền token đã hủy sẵn (`CancellationToken.None`).
- **Thread-Safety & Zero Sync-over-Async trên Messaging Drivers (`Kafka`, `RabbitMq`, `ZeroMq`, `Mqtt`, `Nats`)**:
  - Guard `_connectLock` + `_disposed` ngăn zombie reconnect sau khi hủy; **cấm** sync-over-async deadlock trong `Dispose()`.
  - `RabbitMq`: gỡ sự kiện `BasicReturnAsync` khi đóng channel, bảo vệ `BatchChannelSession` trả channel đúng 1 lần, decode UTF-8 `byte[]` header `x-outbox-id`.
  - `Kafka`: giải phóng `SemaphoreSlim` cả khi `_offsetTracker.Track` ném ngoại lệ và giới hạn thời gian drain lúc tắt bằng `ShutdownWaitTimeout`.
  - `ZeroMq` / `Mqtt` / `Nats`: chụp snapshot client cục bộ chống TOCTOU, `TryEnqueueSend` trả `bool` fail-fast thay vì chờ timeout, tôn trọng `CancellationToken` khi `ConnectAsync`.

---

## 🇻🇳 Bảng Dịch & Mô Tả Thuật Ngữ (Tiếng Anh → Tiếng Việt → Mô Tả Tiếng Việt)

| Thuật ngữ Tiếng Anh | Dịch sang Tiếng Việt | Mô tả Tiếng Việt |
| :--- | :--- | :--- |
| **Atomic Pool Return** | Hoàn trả về hồ tài nguyên nguyên tử | Dùng `Interlocked.Exchange` đảm bảo mỗi wrapper/mảng/kênh chỉ được trả về pool duy nhất một lần. |
| **Control-Plane vs Data-Plane** | Mặt phẳng điều khiển và Mặt phẳng dữ liệu | Tách cấu hình quản trị không nóng (Control-Plane) khỏi luồng phục vụ traffic trực tiếp (Data-Plane). |
| **CQL Identifier Whitelisting** | Kiểm duyệt danh sách trắng định danh CQL | Chỉ cho phép tên bảng/cột khớp danh sách an toàn và regex `^[a-zA-Z_][a-zA-Z0-9_]*$`. |
| **Database-per-Service Ownership** | Quyền sở hữu CSDL độc lập theo dịch vụ | Mỗi microservice tự quản lý schema, migration và câu truy vấn nội tại không phụ thuộc catalog chung. |
| **Driver Parity** | Tính đối xứng chuẩn mực giữa driver DB | Đảm bảo ScyllaDB/Cassandra (`NpOn.Data.Cassandra`) đạt chuẩn 22 kiểu CQL, null-safety và benchmark như Postgres. |
| **Idempotent Disposal** | Giải phóng tài nguyên lũy đẳng | Đảm bảo gọi `Dispose()` / `DisposeAsync()` nhiều lần hoặc đồng thời an toàn, không ném lỗi hay làm hỏng pool. |
| **Parameterized Binding** | Gán tham số tách biệt khỏi câu lệnh | Truyền tham số qua `INpOnDbCommandParam` thay cho nối chuỗi nhằm chặn triệt để SQL/CQL Injection. |
| **PrimaryKeyCache** | Bộ nhớ đệm khóa chính bảng | Cache metadata khóa chính trong RAM để loại bỏ truy vấn metadata lặp lại trên hot-path. |
| **Static Stability** | Tính ổn định tĩnh | Khả năng dịch vụ tiếp tục chạy ổn định từ trạng thái cục bộ ngay cả khi dịch vụ cấu hình gián đoạn. |
| **Tombstone** | Dấu xóa bản ghi trong Cassandra/ScyllaDB | Bản ghi đánh dấu xóa trả về null khi đọc; bắt buộc kiểm tra `row.IsNull(c)` trước khi lấy giá trị. |
