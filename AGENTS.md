# NpOn.Net V3: AI Agent & Developer Operating Manifest (`AGENTS.md`)

Chào mừng AI Agent và Developer đến với hệ sinh thái **NpOn.Net V3** (`NpOn.Net.All`) — Hệ thống Backend AIoT Y tế Hiệu năng cao dựa trên nền tảng **.NET 10**, tổ chức theo mô hình **4-Repo Acyclic DAG**, **Pure Code-First gRPC**, **Database-per-Service Ownership**, và **Stateless Edge Auth (JWKS + Push Revocation)**.

---

## 1. Kiến Trúc 4-Repo Acyclic DAG & Cơ Chế Vận Hành

Hệ thống `NpOn.Net V3` tách biệt rạch ròi 4 repository độc lập dưới thư mục điều phối `NpOn.Net.All/`:

```text
                    ┌───────────────────────────────────┐
                    │       Repo 1: NpOn.Core (5)       │
                    │  Pure CLR, Abstractions, IL Emit, │
                    │  Messaging Abstractions, Saga Core │
                    └─────────────────┬─────────────────┘
                                      ▲
                 ┌────────────────────┴────────────────────┐
                 │                                         │
┌────────────────┴──────────────────┐    ┌─────────────────┴─────────────────┐
│   Repo 2: NpOn.Core.Infras (21)   │    │     Repo 3: NpOn.Platform (4)     │
│  13 DataProviders + 5 Messaging   │    │  NpOn.Grpc, NpOn.Hosting.AspNetCore│
│  (decoupled from NpOn.Data)       │    │  NpOn.Security.Jwt (JWKS + Push)  │
│  + 3 Saga Concrete Adapters       │    │  NpOn.Observability.Tracker       │
└────────────────▲──────────────────┘    └─────────────────▲─────────────────┘
                 │      (Platform KHÔNG phụ thuộc          │
                 │       vào NpOn.Core.Infras!)            │
                 └────────────────────┬────────────────────┘
                                      │
                    ┌─────────────────┴─────────────────┐
                    │  Repo 4: NpOn.Net.V3 (Services)   │
                    │  NpOn.SSO (Thin Edge Gateway)     │
                    │  AccountService | TrackerService  │
                    └───────────────────────────────────┘
```

### 1.1 Quy Ước Ranh Giới 4 Repository
- **`NpOn.Core/` (5 packages)**: Pure .NET CLR kernel (`NpOn.Core`, `NpOn.Data.Abstractions`, `NpOn.Data`, `NpOn.Messaging.Abstractions`, `NpOn.Saga`). **Tuyệt đối cấm** DB/broker driver, cấm `Microsoft.AspNetCore.App`, cấm `Microsoft.NET.Sdk.Web`.
- **`NpOn.Core.Infras/` (21 packages)**: Chỉ phụ thuộc `NpOn.Core`. Gồm **13 DataProviders** (`Postgres`, `Redis`, `ClickHouse`, `Cassandra` + 9 specialized: `DuckDb`, `ElasticSearch`, `MinIo`, `MongoDb`, `Mssql`, `MySql`, `Neo4j`, `Sqlite`, `YugaByte`), **5 Messaging Providers** (`Kafka`, `RabbitMq`, `ZeroMq`, `Mqtt`, `Nats` — hoàn toàn độc lập khỏi `NpOn.Data`), và **3 Saga Adapters** (`NpOn.Saga.Postgres`, `NpOn.Saga.ClickHouse`, `NpOn.Saga.RabbitMq`).
- **`NpOn.Platform/` (4 packages)**: Cross-cutting ASP.NET Core / Kestrel / gRPC / Security / Observability (`NpOn.Grpc`, `NpOn.Hosting.AspNetCore`, `NpOn.Security.Jwt`, `NpOn.Observability.Tracker`). Dùng `Microsoft.NET.Sdk` + `<FrameworkReference Include="Microsoft.AspNetCore.App" />` (**cấm** `Microsoft.NET.Sdk.Web`), chỉ phụ thuộc `NpOn.Core` (cấm phụ thuộc `NpOn.Core.Infras`).
- **`NpOn.Net.V3/`**: Gateways/BFFs (`NpOn.SSO` sử dụng `HttpEdgeProgram`, zero DB drivers), Microservices (`AccountService`, `TrackerService` sử dụng `GrpcWorkerProgram`), Shared Service Contracts (5 contracts Account + 6 contracts Tracker), và Test/Benchmark Suites (`NpOn.Architecture.Tests`, `NpOn.Integration.Tests`, `NpOn.OmsDapper`).

### 1.2 Pure Code-First gRPC (`protobuf-net.Grpc`) & Dual-Pipeline
- Giao tiếp đồng bộ S2S sử dụng **100% Pure Code-First `protobuf-net.Grpc`** (`[ServiceContract]`, `[OperationContract]`, `[DataContract]`, `[DataMember(Order = N)]`).
- Cấm tạo hoặc duy trì file `.proto` thủ công tách rời khỏi mã C#.
- Cổng Gateway/BFF mở song song HTTP/1.1 REST JSON cho client ngoài và HTTP/2 Binary gRPC (`30 MB` / `60s`) cho S2S / gRPC client.

### 1.3 Database-per-Service Ownership & Stateless Edge Auth
- **Database-per-Service**: Mỗi microservice (`AccountService`, `TrackerService`, domain services) tự sở hữu toàn bộ schema, migrations và câu truy vấn parameterized SQL/CQL cục bộ; **không** phụ thuộc vào dịch vụ catalog SQL trung tâm lúc chạy.
- **Stateless Edge Auth (`NpOn.Security.Jwt` + `NpOn.SSO`)**:
  - `AccountService` ký JWT ngắn hạn bằng khóa bất đối xứng (**ES256 / RS256**) và công bố `/.well-known/jwks.json` (hỗ trợ key overlap $\ge 2\times$ TTL, single-flight refresh, last-known-good fallback).
  - Thu hồi phiên qua **Push Revocation** (Transactional Outbox + Redis/Dragonfly Pub/Sub + L1 cache + Redis hydration) thay cho gọi gRPC đồng bộ mỗi request.
  - **Fail-Closed bắt buộc**: Từ chối (`401`/`403`/`503`) ngay khi chữ ký lỗi, token bị thu hồi, hoặc mất kết nối kho thu hồi quá ngưỡng an toàn.

---

## 2. Cơ Chế Đóng Gói NuGet, Inner-Loop & Lệnh Đa Nền Tảng

- **Đóng gói chuẩn NuGet (`.nupkg` + `.snupkg`)**:
  - Mỗi repo sở hữu `Directory.Build.props`, `Directory.Build.targets`, `Directory.Packages.props`, `NuGet.Config`, và `<Repo>.slnx` độc lập để chạy riêng lẻ trong CI (GitHub Packages) hoặc nội bộ workspace (`.npon/packages`).
  - Dùng **SemVer bất biến** (`3.0.0-local.<timestamp>` hoặc tag SemVer trong CI); không dùng version tĩnh tái ghi đè hay xóa thủ công cache toàn cục.
- **Hai chế độ tham chiếu đồng nhất**:
  1. **NuGet Feed Mode** (`UseLocalProjectReferences=false`, mặc định): `scripts/pack-feed` đóng gói theo thứ tự topo `NpOn.Core` $\rightarrow$ `.npon/packages` $\rightarrow$ `NpOn.Core.Infras` & `NpOn.Platform`, rồi build/test `NpOn.Net.V3`.
  2. **Local ProjectReference Mode** (`UseLocalProjectReferences=true`): `Directory.Build.targets` trong các repo hạ nguồn đồng loạt chuyển `<PackageReference Include="NpOn.*" />` thành `<ProjectReference>` khi repo anh em tồn tại, đảm bảo nhất quán đồ thị chuyển tiếp.
- **Tooling Đa Nền Tảng (Linux, macOS, Windows, GitHub Actions CI)**:
  - Tuyệt đối không dùng lệnh hoặc đường dẫn chỉ chạy trên Windows (`Get-NetIPAddress`, dấu `\` cứng, `powershell.exe`-only).
  - Mọi `.sh` và `.githooks/*` dùng chuẩn **LF (`\n`)**; mọi `.ps1` tương thích cả **Windows PowerShell 5.1** lẫn **PowerShell 7+ (`pwsh`)**.

```bash
# POSIX Bash (Linux / macOS / WSL / Git Bash)
./scripts/pack-feed.sh
./scripts/verify-workspace.sh
dotnet test NpOn.Core/NpOn.Core.slnx -c Release
dotnet build NpOn.Net.V3/NpOn.Net.V3.slnx -p:UseLocalProjectReferences=true
```

```powershell
# PowerShell (Windows PowerShell 5.1 & pwsh 7+)
./scripts/pack-feed.ps1
./scripts/verify-workspace.ps1
dotnet test NpOn.Core/NpOn.Core.slnx -c Release
dotnet build NpOn.Net.V3/NpOn.Net.V3.slnx -p:UseLocalProjectReferences=true
```

---

## 3. Quy Định Tuyệt Đối Về Dynamic IL Emit & Zero-Allocation

> [!IMPORTANT]
> **NGUYÊN TẮC BẤT DI BẤT DỊCH VỀ IL EMIT**:
> - Khi tối ưu hóa, kiểm thử hay gỡ lỗi, **TUYỆT ĐỐI KHÔNG ĐƯỢC VÔ HIỆU HÓA HOẶC BYPASS IL EMIT**.
> - Không thay thế **Dynamic IL Emit** (`System.Reflection.Emit.DynamicMethod`) bằng Reflection (`Type.GetProperty().SetValue()`) trên hot-path.
> - Bảo đảm cân bằng **IL Evaluation Stack** (`OpCodes.Pop` khi discard return value, `OpCodes.Box` cho Value Types, `OpCodes.Castclass` / `OpCodes.Unbox_Any`).
> - Delegate đã biên dịch phải được cache lại trong `WrapperCacheStore` (zero recompilation).
> - Tái sử dụng tài nguyên qua `IObjectPoolStore` và `ArrayPool<object?>.Shared`; giữ **GC Gen2 = 0** và Throughput mapping $> 10,000 \text{ ops/sec}$ trong vòng lặp 10,000 iterations.

---

## 4. Yêu Cầu Bắt Buộc Kiểm Định Đa Tầng (5-Stage Verification)

Mỗi thay đổi trước khi hợp nhất phải vượt qua đầy đủ 5 giai đoạn kiểm định (qua `scripts/verify-workspace.*` & test suites từng repo):
1. **Kiểm tra ranh giới kiến trúc & DAG**: Zero reverse dependencies trong 4-repo DAG, zero DB drivers trong `NpOn.SSO`, zero `Sdk.Web` trong library, 100% CPM & Pure Code-First gRPC.
2. **Kiểm thử đơn vị & IL Emit (`NpOn.Core.Tests`, `NpOn.Core.Infras.Tests`, `NpOn.Platform.Tests`)**: Kiểm chứng `DynamicObjectMapper`, `ObjectPoolStore`, `IndexerMode`, `CompiledSagaMetadata`, DI `ValidateScopes`/`ValidateOnBuild`, JWKS/Fail-Closed middleware, `SensitiveDataMasker`, NDJSON WAL.
3. **Kiểm thử tích hợp & Hiệu năng (`NpOn.Architecture.Tests`, `NpOn.Integration.Tests`, `NpOn.OmsDapper`)**: Đo Throughput ($> 10,000 \text{ ops/s}$), Latency P95/P99, và GC Gen2 = 0.
4. **Báo cáo rõ ràng & Nhất quán**: Kết quả kiểm định trình bày trạng thái `[PASS]`/`[WARN]`/`[FAIL]` kèm bằng chứng `file:line` và output thực thi.
5. **Chẩn đoán & Khắc phục gốc rễ**: Kiểm tra cân bằng IL Stack, `SemaphoreSlim` release trong `finally`, và `Channel` capacity/backpressure mà **không** tắt IL Emit.

---

## 5. Quản Lý Gói Tập Trung (Central Package Management - CPM)

- Mỗi repository độc lập kích hoạt **CPM** qua `Directory.Packages.props` (`ManagePackageVersionsCentrally=true`).
- **Quy tắc tuyệt đối**: Không bao giờ khai báo `Version="..."` trong thẻ `<PackageReference>` của bất kỳ `.csproj` nào.

---

## 6. Kiến Trúc Saga Phân Tán Không Khóa & Native Merge Audit (`NpOn.Saga` + `NpOn.Saga.*`)

- **Không dùng Distributed Lock**: Áp dụng Saga Local Transactions với Eventual Consistency.
- **3 Lớp Bảo Vệ Xung Đột (OCC + Outbox + Inbox)**: Kiểm tra `WHERE version = @expected_version`, ghi Outbox cùng ACID transaction với `Partition Key = entity_key`, và Inbox Causality Guard (`pre_version == last_applied_version`).
- **Tối ưu `MERGE` & Audit**: `RETURNING (xmax = 0)`, `NpgsqlBinaryImporter` (`COPY ... FROM STDIN BINARY`), `ClickHouseBulkCopy`, `System.Threading.Channels` lock-free batching, và Delta-Only Audit (`NoOp` bỏ qua ghi).

---

## 7. Quy Trình CI/CD Đa Nền Tảng & Git Hook 2-Tier Shield

- **Tier 1 (Local)**: Git Hook `.githooks/pre-push` (LF line endings) chạy xác thực workspace trước khi push.
- **Tier 2 (Cloud)**: Reusable GitHub Actions workflow `.github/workflows/ci-reusable-dotnet.yml` + `.github/workflows/ci.yml` độc lập trong từng repo: restore upstream `NpOn.*` qua `GITHUB_TOKEN`, build, test, pack `.nupkg`/`.snupkg` với SemVer bất biến, và build container image chiseled nhẹ.

---

## 8. Bản Đồ Kỹ Năng Agent (`.agents/skills`) & Tài Liệu Kiến Trúc

- **Kiến trúc tổng thể V3**: [.agents/ARCHITECTURE.md](.agents/ARCHITECTURE.md)
- **Ma trận kiểm toán & di trú Skills V2 → V3**: [.agents/SKILLS_AUDIT_MATRIX.md](.agents/SKILLS_AUDIT_MATRIX.md)
- **Từ điển Thuật ngữ Song ngữ**: [GLOSSARY.md](GLOSSARY.md)
- **22 Kỹ năng V3 chuẩn hóa tại `.agents/skills/`**:
  - *Kiến trúc & Quản trị đa Repo*: `multi-repo-dag-governance`, `cross-platform-nuget-build`, `database-per-service-ownership`, `stateless-edge-auth-jwks`, `architecture-analysis`, `clean-boundaries-di`, `cross-review-governance`
  - *Mã nguồn & Hiệu năng*: `csharp-clean-code`, `dotnet-fluent-extension-architecture`, `code-review-excellence`, `il-emit-engineering`, `performance-benchmarking`, `problem-analysis`, `saga-and-audit`
  - *Dịch vụ, Bảo mật & Vận hành*: `service-sso-gateway`, `service-account`, `service-tracker`, `security-audit-hardening`, `observability-logging-correlation`, `troubleshooting-diagnostics`, `agent-heartbeat-watchdog`, `bilingual-glossary-documentation`

---

## 9. Quy Chuẩn Enum Gõ Mạnh & Cấm Tuyệt Đối Magic Numbers

- Mọi trạng thái (`status`), kết quả (`result`), hoặc hành vi (`operation`) trong Entities, DTOs, Gateways và Queries **bắt buộc dùng Strongly-Typed Enum** kèm `[Display(Name = "...")]` bằng **Tiếng Anh**.
- Tuyệt đối cấm sử dụng số nguyên trần (`0`, `1`, `2`, `-1`) trong logic nghiệp vụ.

---

## 10. Quy Chuẩn Đối Xứng Driver Database: PostgreSQL & ScyllaDB/Cassandra (`Driver Parity`)

- Mọi tính năng, test case, benchmark và kiểm chứng null-safety trên **PostgreSQL** (`NpOn.Data.Postgres`) **bắt buộc đạt chuẩn tương đương trên Cassandra / ScyllaDB** (`NpOn.Data.Cassandra`).
- Hỗ trợ đầy đủ **22 kiểu dữ liệu CQL**: `uuid`, `ascii`, `bigint`, `smallint`, `tinyint`, `int`, `double`, `float`, `decimal`, `boolean`, `blob`, `timeuuid`, `date`, `time`, `timestamp`, `duration`, `inet`, `varint`, `list<T>`, `set<T>`, `map<K,V>`, `tuple<...>`.
- **Null-Safety**: Luôn kiểm tra `row.IsNull(c)` trước `row.GetValue(Type, c)` để triệt tiêu `NullReferenceException` khi gặp Tombstone.
- **Mapping Performance & 3-Way Benchmark**: `NpOn.OmsDapper` so sánh `Unified UDAL` vs `Dapper` vs `EF Core` theo cơ chế Rotated Execution; đạt `> 10,000 ops/s`, **GC Gen2 = 0**.

---

## 11. Quy Chuẩn Khởi Tạo Định Danh Toàn Cục (`IndexerMode`)

- **Mặc định toàn hệ thống là UUID v7 (`Guid.CreateVersion7()`)**: `IndexerMode.CreateGuid()`, `CreateGuidV7()`, `CreateSagaId()`, `CreateAuditId()` để tránh phân mảnh B-Tree / Page Splits.
- **Chuyên biệt**: `CreateGuidV4()` cho Nonce/Security token giấu thời gian tạo; `CreateCombGuid()` cho MSSQL Clustered Index; `CreateShortGuid()` cho chuỗi 22 ký tự URL-safe Base64.

---

## 12. Quota Guard: Cấm Tiến Trình Agent Tự Chạy & Bắt Buộc Dọn Sạch Cuối Phiên

> [!IMPORTANT]
> Quy tắc bảo vệ tài nguyên bắt buộc đối với mọi AI Agent:

- **Cấm tự chạy khi khởi động / sau server restart:** Không revive hay đánh thức swarm worker, subagent, background task, hoặc schedule.
- **Cấm tự dựng** swarm, subagent, workflow, schedule/cron, automation, `IsDaemon: true` nếu người dùng không yêu cầu rõ trong **chính tin nhắn hiện tại**.
- **Bắt buộc dọn sạch trước câu trả lời cuối** của mỗi lượt đã tạo tiến trình nền: kill toàn bộ swarm worker (kể cả `monitor`), `manage_subagents kill_all`, kill mọi `manage_task` còn chạy, xác minh danh sách rỗng.
- Không tự nâng model worker không cần thiết; đọc file theo khoảng dòng và lọc log build/test để tiết kiệm token.

---

## 🇻🇳 Bảng Dịch & Mô Tả Thuật Ngữ (Tiếng Anh → Tiếng Việt → Mô Tả Tiếng Việt)

| Thuật ngữ Tiếng Anh | Dịch sang Tiếng Việt | Mô tả Tiếng Việt |
| :--- | :--- | :--- |
| **Acyclic DAG** | Đồ thị phụ thuộc có hướng không chu trình | Kiến trúc 4 repo một chiều từ `NpOn.Core` xuống `NpOn.Net.V3`, không vòng lặp phụ thuộc. |
| **Central Package Management (CPM)** | Quản lý gói NuGet tập trung | Khai báo phiên bản gói tại `Directory.Packages.props` của từng repo, cấm `Version=` ở `.csproj`. |
| **Code-First gRPC** | gRPC ưu tiên mã nguồn C# | Hợp đồng dịch vụ dùng `[ServiceContract]` và `[DataContract]` với `protobuf-net.Grpc`. |
| **Database-per-Service Ownership** | Quyền sở hữu CSDL theo từng dịch vụ | Mỗi microservice tự quản lý schema, migration và câu SQL/CQL nội tại của mình. |
| **Driver Parity** | Tính đối xứng chuẩn mực giữa driver DB | Đảm bảo ScyllaDB/Cassandra (`NpOn.Data.Cassandra`) đạt chuẩn 22 kiểu CQL và null-safety như Postgres. |
| **Dynamic IL Emit** | Sinh mã trung gian IL động lúc chạy | Tạo mã ánh xạ tốc độ native qua `DynamicMethod` và cache vào `WrapperCacheStore`. |
| **Fail-Closed Policy** | Chính sách từ chối an toàn khi lỗi | Từ chối request (`401`/`403`/`503`) khi không xác minh được token hoặc kho thu hồi mất kết nối. |
| **Immutable SemVer** | Phiên bản ngữ nghĩa bất biến | Đánh số phiên bản duy nhất cho `.nupkg` để tương thích cache CI và GitHub Packages. |
| **Push Revocation** | Thu hồi phiên tức thời dạng đẩy | Phát sự kiện thu hồi qua Transactional Outbox + Redis Pub/Sub tới Edge Gateway cache. |
| **Quota Guard** | Hàng rào bảo vệ hạn mức tài nguyên | Quy tắc cấm tự tạo tiến trình nền ngoài yêu cầu và bắt buộc dọn sạch cuối mỗi phiên. |
| **Stateless Edge Auth** | Xác thực không trạng thái tại cổng biên | Xác minh JWT bất đối xứng bằng JWKS + Push Revocation trong RAM, không gọi gRPC đồng bộ mỗi request. |
| **Strongly-Typed Enum** | Kiểu liệt kê định kiểu mạnh | Enum có `[Display(Name = "...")]` bằng tiếng Anh thay thế hoàn toàn số nguyên trần. |
| **Zero-Allocation** | Không cấp phát bộ nhớ rác | Dùng `IObjectPoolStore`, `ArrayPool<object?>.Shared` và `[LoggerMessage]` giữ `GC Gen2 = 0`. |
