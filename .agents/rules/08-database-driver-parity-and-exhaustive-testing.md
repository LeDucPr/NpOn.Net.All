# Rule 08: Database Driver Parity (PostgreSQL & ScyllaDB/Cassandra)

> **Mã quy tắc**: `RULE-08-DATABASE-DRIVER-PARITY`  
> **Phạm vi áp dụng**: `NpOn.Core/src/NpOn.Data.Abstractions`, `NpOn.Core.Infras/src/DataProviders/NpOn.Data.Postgres`, `NpOn.Core.Infras/src/DataProviders/NpOn.Data.Cassandra`, `NpOn.Core.Infras/tests/NpOn.Core.Infras.Tests`.

---

## 1. Nguyên Tắc Đối Xứng Tuyệt Đối (Driver Parity Standard)

Mọi tính năng, trường hợp kiểm thử, null-safety và tiêu chuẩn hiệu năng ánh xạ đã thiết lập cho **PostgreSQL** (`NpOn.Data.Postgres`) **bắt buộc phải đạt chuẩn tương đương trên Cassandra / ScyllaDB** (`NpOn.Data.Cassandra`).

---

## 2. Đầy Đủ 22 Kiểu Dữ Liệu CQL & Null-Safety

`NpOn.Data.Cassandra` phải hỗ trợ đọc/ghi và ánh xạ Dynamic IL Emit (0 Reflection trên hot-path) cho toàn bộ 22 kiểu CQL:
`uuid` (`Guid`), `timeuuid` (`TimeUuid` $\rightarrow$ `Guid`), `ascii`, `text`/`varchar`, `bigint` (`long`), `int`, `smallint` (`short`), `tinyint` (`sbyte`), `double`, `float`, `decimal`, `boolean` (`bool`), `blob` (`byte[]`), `date` (`LocalDate`), `time` (`LocalTime`), `timestamp` (`DateTimeOffset`/`DateTime`), `duration` (`TimeSpan`), `inet` (`IPAddress`), `varint` (`BigInteger`), `list<T>`, `set<T>`, `map<K,V>`, cùng `tuple<...>`, Strongly-Typed Enum và Nullable types.

**Null-Safety bắt buộc trong `CassandraResultSetWrapper`**:
- Luôn kiểm tra `row.IsNull(c)` trước khi gọi `row.GetValue(Type, c)` để triệt tiêu `NullReferenceException` khi gặp Tombstone.
- `CassandraCell<T>` cache tĩnh `DbType`, không dùng Reflection trên hot-path.

---

## 3. Ma Trận Kiểm Thử Đối Xứng & Chuẩn Hiệu Năng

- **Parity Test Matrix (`NpOn.Core.Infras.Tests`)**:
  - `StaticTypeCaching`, `TypeNormalization`, `CreateRowMapper_ShouldCacheCompiledDelegate` (100% cache hit), `MultiThreaded_ConcurrentMapping` (20 threads), `Concurrent50Tasks`, `ShouldSucceed100TimesWithoutFailure`, và kiểm thử toàn bộ 22 kiểu CQL (non-null & null tombstones).
- **Mapping Performance (10,000 iterations)**:
  - Throughput **`> 10,000 ops/sec`** (mục tiêu thực tế > 200,000 ops/s).
  - **`GC Gen2 = 0`** tuyệt đối (`Assert.Equal(0, finalGen2)`), `Gen1 <= 2`, buffer phẳng cấp phát qua `ArrayPool<object?>.Shared`.
- **3-Way Rotated Benchmark (`NpOn.Net.V3/tests/NpOn.OmsDapper`)**:
  - So sánh xoay vòng `Unified UDAL` vs `Dapper` vs `EF Core` (`AsNoTracking`) trên 4 chiều: Throughput, Latency (mean/min/max/P95), GC Gen0/1/2 delta, và DLL Footprint.

---

## 🇻🇳 Bảng Dịch & Mô Tả Thuật Ngữ (Tiếng Anh → Tiếng Việt → Mô Tả Tiếng Việt)

| Thuật ngữ Tiếng Anh | Dịch sang Tiếng Việt | Mô tả Tiếng Việt |
| :--- | :--- | :--- |
| **Driver Parity** | Tính đối xứng chuẩn mực giữa driver DB | Đảm bảo ScyllaDB/Cassandra đạt đầy đủ 22 kiểu CQL, null-safety và hiệu năng tương đương PostgreSQL. |
| **Tombstone** | Bản ghi đánh dấu xóa trong Cassandra | Ô dữ liệu bị xóa/null trong ScyllaDB/Cassandra cần kiểm tra `row.IsNull(c)` trước khi đọc giá trị. |
| **3-Way Rotated Benchmark** | Đo chuẩn xoay vòng 3 framework | So sánh `Unified UDAL` vs `Dapper` vs `EF Core` có đảo thứ tự chạy để khử sai lệch cache. |
