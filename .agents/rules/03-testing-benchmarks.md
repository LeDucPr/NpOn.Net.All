# Rule 03: Testing, Verification & Benchmark Standards

## 1. Hệ Thống Kiểm Thử Tự Động Trên 4 Repository

Mọi thay đổi phải vượt qua toàn bộ test suites tương ứng theo cả 2 chế độ **Feed Mode (`UseLocalProjectReferences=false`)** và **Local ProjectRef Mode (`UseLocalProjectReferences=true`)**:

1. **`NpOn.Core/tests/NpOn.Core.Tests`**:
   - Kiểm chứng `DynamicObjectMapper` IL Emit, `NpOnTypeConverter`, `ObjectPoolStore`, `IndexerMode` (UUIDv7), `CompiledSagaMetadata`, `SagaEngine`.
   - Boundary & Null Safety: cột `null` / `DBNull.Value`, ép kiểu chéo, enum chưa định nghĩa.
2. **`NpOn.Core.Infras/tests/NpOn.Core.Infras.Tests`**:
   - Kiểm chứng 13 DataProviders, `InfrasComplianceTests` (tách `Mqtt`/`Nats`/`ZeroMq` khỏi `NpOn.Data*`, `IOptions<T> + ValidateOnStart()`), `SagaAuditFlushWorker`, và **22-type Postgres & Cassandra/ScyllaDB Driver Parity**.
3. **`NpOn.Platform/tests/NpOn.Platform.Tests`**:
   - Kiểm chứng `GrpcServerAuth`, `InterServiceAuth`, `EdgeSecurity` (JWKS + Push Revocation + Fail-Closed `401`/`503`), `SensitiveDataMasker`, `NdjsonWalFallback`, `IOptions<T> ValidateOnStart`, và `ValidateScopes` / `ValidateOnBuild`.
4. **`NpOn.Net.V3/tests/NpOn.Architecture.Tests` & `NpOn.Integration.Tests`**:
   - `NpOn.Architecture.Tests`: Cấm DB/Redis drivers trong `NpOn.SSO`, cấm catalog tập trung cũ, cấm legacy namespaces, cấm static config global, kiểm tra `AllContractAndDomainDtos_MustBePropertyBasedRecords`, Code-First gRPC, và DI validation.
   - `NpOn.Integration.Tests`: Nạp và chạy thực tế 17 Account PG queries & 3 Tracker ClickHouse queries từ SQLite `.db` qua `NpOn.LocalQueryCatalog`, cùng các kịch bản auth/JWKS/revocation/Saga.

---

## 2. Tiêu Chuẩn Hiệu Năng & Benchmark (`NpOn.OmsDapper`)

1. **Throughput & Zero GC Leak**:
   - Hot-path mapping vòng lặp 10,000 iterations bắt buộc đạt **`> 10,000 ops/sec`** và **`GC Gen2 = 0`** (`Assert.Equal(0, finalGen2)`), `Gen1 <= 2`.
   - Nếu `Gen0` tăng đột biến hoặc `Gen2 > 0`, kiểm tra ngay `ObjectPoolStore`, `ArrayPool<object?>.Shared`, và boxing trong IL Emit.
2. **3-Way Rotated Benchmark (`NpOn.Net.V3/tests/NpOn.OmsDapper`)**:
   - So sánh đồng cấp `Unified UDAL` vs `Dapper` vs `EF Core` (`AsNoTracking`) theo cơ chế xoay vòng thứ tự thực thi (Rotated Execution) để khử cache bias.

---

## 3. Lệnh Xác Thực Chuẩn Đa Nền Tảng

```bash
# POSIX Bash
./scripts/verify-workspace.sh --mode all
```

```powershell
# PowerShell (PS 5.1 & pwsh 7+)
./scripts/verify-workspace.ps1 -Mode all
```

---

## 🇻🇳 Bảng Dịch & Mô Tả Thuật Ngữ (Tiếng Anh → Tiếng Việt → Mô Tả Tiếng Việt)

| Thuật ngữ Tiếng Anh | Dịch sang Tiếng Việt | Mô tả Tiếng Việt |
| :--- | :--- | :--- |
| **Architecture Compliance Test** | Kiểm thử tuân thủ kiến trúc | Bài kiểm thử tự động trong `NpOn.Architecture.Tests` khóa cứng ranh giới DAG, DTO `record` và bảo mật. |
| **Rotated Execution** | Thực thi xoay vòng | Kỹ thuật đảo thứ tự chạy giữa UDAL, Dapper và EF Core để loại bỏ sai lệch do warmup cache. |
| **Zero GC Leak** | Không rò rỉ bộ nhớ thu gom rác | Tiêu chuẩn bắt buộc giữ `GC Gen2 = 0` trong các benchmark ánh xạ 10,000 vòng lặp. |
