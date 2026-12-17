# NpOn.Net V3 Agent Harness & Workspace Guide

Chào mừng các AI Agents (**Antigravity, Claude, Codex, Cursor**) và Developers đến với hệ sinh thái **NpOn.Net V3** (`NpOn.Net.All`) — Hệ thống Backend AIoT Y tế Hiệu năng cao trên nền tảng **.NET 10**, tổ chức theo mô hình **4-Repo Acyclic DAG**, **Pure Code-First gRPC**, **Database-per-Service Ownership**, và **Stateless Edge Auth (JWKS + Push Revocation)**.

---

## 📁 Bản Đồ Tài Liệu & Chỉ Dẫn Dành Cho Bot (Agent Navigation Map)

```text
.agents/
├── README.md                          # Tài liệu chỉ mục tổng quan V3
├── ARCHITECTURE.md                    # Bản đặc tả kỹ thuật kiến trúc 4-Repo DAG V3
├── SKILLS_AUDIT_MATRIX.md             # Ma trận kiểm toán & di trú Skills V2 -> V3
├── rules/                             # 9 bộ quy tắc kỹ thuật bắt buộc tuân thủ
│   ├── 01-architecture-guidelines.md  # 4-Repo DAG, Bounded Contexts, Code-First gRPC, IOptions<T>
│   ├── 02-ilemit-zeroallocation.md    # Dynamic IL Emit, Property-Based record & ObjectPoolStore
│   ├── 03-testing-benchmarks.md       # Unit/Compliance Tests, 3-Way Benchmark & verify-workspace
│   ├── 04-debugging-diagnostics.md    # Debug IL Emit, SemaphoreSlim, WAL Fallback & đa nền tảng
│   ├── 05-saga-and-outbox-rules.md    # Lock-Free Saga, OCC, Outbox/Inbox & Native Merge Audit
│   ├── 06-cpm-package-management.md   # CPM độc lập từng repo, NuGet Feed & ProjectRef Switch
│   ├── 07-enum-strongly-typed-prohibit-magic-numbers.md # Strongly-Typed Enums & UUIDv7 IndexerMode
│   ├── 08-database-driver-parity-and-exhaustive-testing.md # Driver Parity 22 kiểu CQL (Postgres & Cassandra)
│   └── 09-agent-heartbeat-watchdog.md # Báo cáo tiến độ [heartbeat]/[done]/[blocked] & Quota Guard
└── skills/                            # 22 kỹ năng chuyên sâu V3 (xem SKILLS_AUDIT_MATRIX.md)
```

---

## ⚡ Quy Trình Đóng Gói & Kiểm Chứng Đa Nền Tảng (Cross-Platform Verification Gate)

Mọi thay đổi trước khi bàn giao hoặc push **bắt buộc** vượt qua cả kiểm tra vệ sinh mã nguồn lẫn kiểm định toàn bộ 4 repository ở **cả 2 chế độ** (`UseLocalProjectReferences=false` và `UseLocalProjectReferences=true`):

```bash
# POSIX Bash (Linux / macOS / WSL)
./scripts/pack-feed.sh
./scripts/verify-workspace.sh --mode all
```

```powershell
# PowerShell (Windows PowerShell 5.1 & pwsh 7+)
./scripts/pack-feed.ps1
./scripts/verify-workspace.ps1 -Mode all
```

5 trụ cột kiểm định bắt buộc của hệ sinh thái V3:
1. **Phân tích kiến trúc & Ranh giới DAG (`NpOn.Architecture.Tests`)**: Zero root MSBuild shadowing, zero reverse dependency trong 4-Repo DAG, zero DB/Redis drivers trong `NpOn.SSO`, zero `Microsoft.NET.Sdk.Web` trên thư viện, 100% Pure Code-First gRPC và property-based `record` DTOs.
2. **Kiểm thử đơn vị & Tuân thủ (`NpOn.Core.Tests`, `NpOn.Core.Infras.Tests`, `NpOn.Platform.Tests`)**: Kiểm chứng `DynamicObjectMapper` IL Emit, `NpOnTypeConverter`, `ObjectPoolStore`, `IndexerMode`, `CompiledSagaMetadata`, D7 Messaging decoupling, `IOptions<T> + ValidateOnStart()`, JWKS + Push Revocation Fail-Closed, `SensitiveDataMasker`, và NDJSON WAL fallback.
3. **Kiểm thử tích hợp & Hiệu năng (`NpOn.Integration.Tests`, `NpOn.OmsDapper`)**: Nạp `NpOn.LocalQueryCatalog` từ SQLite `.db` thực tế, đo Throughput (`> 10,000 ops/s`) và `GC Gen2 = 0` trên vòng lặp 10,000 iterations.
4. **Báo cáo rõ ràng & Nhất quán**: Trạng thái `[PASS]` / `[WARN]` / `[FAIL]` kèm bằng chứng `file:line` và output thực thi.
5. **Chẩn đoán & Khắc phục gốc rễ**: Kiểm tra cân bằng IL Evaluation Stack, giải phóng `SemaphoreSlim` trong `finally`, và backpressure trên `BoundedChannel` mà không tắt IL Emit.

---

## 🔒 5 Điều Cấm Tuyệt Đối Dành Cho Mọi AI Bot

1. **TUYỆT ĐỐI KHÔNG BYPASS HOẶC THAY THẾ DYNAMIC IL EMIT**: Không thay thế `DynamicMethod` bằng Reflection (`PropertyInfo.SetValue`) hay source-generator reflection trên hot-path.
2. **TUYỆT ĐỐI KHÔNG TẠO FILE MSBUILD TẠI THƯ MỤC GỐC `NpOn.Net.All`**: Cấm đặt `Directory.Build.props`, `Directory.Build.targets`, hoặc `Directory.Packages.props` ở root vì sẽ che phủ cấu hình độc lập của 4 repo.
3. **TUYỆT ĐỐI KHÔNG ĐẶT `Version="..."` TRONG `.csproj`**: Mọi version NuGet phải khai báo tập trung tại `Directory.Packages.props` của từng repo.
4. **TUYỆT ĐỐI KHÔNG ĐƯA DB/REDIS DRIVERS VÀO `NpOn.SSO` HOẶC HARDCODE SQL VÀO REPOSITORY**: `NpOn.SSO` là Stateless Edge Gateway; `AccountService` và `TrackerService` nạp query từ `NpOn.LocalQueryCatalog` (`.db` SQLite cục bộ).
5. **TUYỆT ĐỐI KHÔNG ĐỂ `Console.WriteLine` HOẶC SECRET/LAN IP CỨNG TRONG MÃ NGUỒN**: Sử dụng `[LoggerMessage]` structured logging, `IOptions<T>` + `ValidateDataAnnotations().ValidateOnStart()`, và tiêm cấu hình qua biến môi trường/Secrets.

---

## 🇻🇳 Bảng Dịch & Mô Tả Thuật Ngữ (Tiếng Anh → Tiếng Việt → Mô Tả Tiếng Việt)

| Thuật ngữ Tiếng Anh | Dịch sang Tiếng Việt | Mô tả Tiếng Việt |
| :--- | :--- | :--- |
| **Acyclic DAG** | Đồ thị phụ thuộc không chu trình | Kiến trúc phụ thuộc một chiều giữa 4 repo từ `NpOn.Core` xuống `NpOn.Net.V3`. |
| **Central Package Management (CPM)** | Quản lý gói NuGet tập trung | Khai báo phiên bản thư viện tại `Directory.Packages.props` của từng repo độc lập. |
| **Code-First gRPC** | gRPC ưu tiên mã nguồn C# | Hợp đồng RPC định nghĩa bằng `[ServiceContract]` và `[DataContract]` với `protobuf-net.Grpc`. |
| **Dynamic IL Emit** | Sinh mã trung gian IL động lúc chạy | Sinh mã ánh xạ native qua `DynamicMethod` và cache vào `WrapperCacheStore`. |
| **Local Query Catalog** | Danh mục truy vấn SQLite cục bộ | Tiện ích `NpOn.LocalQueryCatalog` nạp SQL/CQL từ `.db` riêng của từng service vào `FrozenDictionary`. |
| **Stateless Edge Auth** | Xác thực không trạng thái tại cổng biên | Xác minh JWT bất đối xứng qua JWKS + Push Revocation, tuân thủ chính sách Fail-Closed. |
