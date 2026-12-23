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
│   Repo 2: NpOn.Core.Infras (21)   │    │     Repo 3: NpOn.Platform (6)     │
│  13 DataProviders + 5 Messaging   │    │  NpOn.Grpc, NpOn.Hosting.AspNetCore│
│  (decoupled from NpOn.Data)       │    │  NpOn.Security.{Jwt,Grpc,EdgeSync}│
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
                    │  Shared: NpOn.EdgeAuth.RabbitMq   │
                    └───────────────────────────────────┘
```

### 1.1 Quy Ước Ranh Giới 4 Repository
- **`NpOn.Core/` (5 packages)**: Pure .NET CLR kernel (`NpOn.Core`, `NpOn.Data.Abstractions`, `NpOn.Data`, `NpOn.Messaging.Abstractions`, `NpOn.Saga`). **Tuyệt đối cấm** DB/broker driver, cấm `Microsoft.AspNetCore.App`, cấm `Microsoft.NET.Sdk.Web`. Cổng `ISagaTelemetryObserver` nằm ở `NpOn.Core` kèm `[assembly: TypeForwardedTo(...)]` từ `NpOn.Saga` để `NpOn.Platform` không kéo chuyển tiếp `NpOn.Data`. `NpOn.Saga` dùng chuẩn `AddOptions<T>()` + `IValidateOptions<T>` + `ValidateOnStart()` và `SagaOutboxRelayWorker` có ±20% bounded jitter.
- **`NpOn.Core.Infras/` (21 packages)**: Chỉ phụ thuộc `NpOn.Core`. Gồm **13 DataProviders** (`Postgres`, `Redis` dùng Lua script nguyên tử `ScriptEvaluateAsync` + `IRedisAtomicOperations` tương thích SemVer 3.0.0 — zero non-atomic `KeyExpireAsync`, `ClickHouse`, `Cassandra` + 9 specialized: `DuckDb`, `ElasticSearch`, `MinIo`, `MongoDb`, `Mssql`, `MySql`, `Neo4j`, `Sqlite`, `YugaByte`), **5 Messaging Providers** (`Kafka`, `RabbitMq`, `ZeroMq`, `Mqtt`, `Nats` — hoàn toàn độc lập khỏi `NpOn.Data`), và **3 Saga Adapters** (`NpOn.Saga.Postgres` chuẩn hóa đường dẫn POSIX `Migrations/V001__saga_core.sql` + `<EmbeddedResource>` dự phòng, `NpOn.Saga.ClickHouse`, `NpOn.Saga.RabbitMq`).
- **`NpOn.Platform/` (6 packages)**: Cross-cutting ASP.NET Core / Kestrel / gRPC / Security / Observability (`NpOn.Grpc`, `NpOn.Hosting.AspNetCore`, `NpOn.Security.Jwt`, `NpOn.Security.Grpc`, `NpOn.Security.EdgeSync`, `NpOn.Observability.Tracker`). Dùng `Microsoft.NET.Sdk` + `<FrameworkReference Include="Microsoft.AspNetCore.App" />` (**cấm** `Microsoft.NET.Sdk.Web`), chỉ phụ thuộc `NpOn.Core` (**cấm** phụ thuộc `NpOn.Core.Infras`, **zero** trực tiếp hay chuyển tiếp `NpOn.Data*`/`NpOn.Saga`). Bao gồm `InterServiceAuthOptions.RestApiPathPrefixes` (`["/api", "/v1", "/v2", "/v3"]`), `GrpcServerAuthMiddleware` pass-through `404` cho HTTP không khớp endpoint trên mixed host (giữ gRPC & strict host Fail-Closed `401`), `GrpcOperationVersionAttribute` & `GrpcContractVersionTelemetryInterceptor`, và readiness probe (`/healthz/ready`) nối `IReadinessCheck` lên `Microsoft.Extensions.Diagnostics.HealthChecks.IHealthCheck` (`NpOnReadinessHealthCheck`), chạy song song có timeout bounded và ẩn chi tiết ngoại lệ (`"check_failed"` / `"check_timed_out"`).
- **`NpOn.Net.V3/`**: Gateways/BFFs (`NpOn.SSO` sử dụng `HttpEdgeProgram`, routing `/v1/...`, `/api/v1/...`, `/api/...`, **zero** DB drivers và **zero** `NpOn.Data*` cả trực tiếp lẫn chuyển tiếp trong `project.assets.json` / assembly closure), Shared V3 Adapter (`NpOn.EdgeAuth.RabbitMq` dùng chung giữa `NpOn.SSO` và `AccountService`, zero DB drivers), Microservices (`AccountService`, `TrackerService` sử dụng `GrpcWorkerProgram` — `TrackerService` có **zero coupling** với `AccountService`/RabbitMQ/`NpOn.Security.Jwt`/`EdgeSecurity:*`, chỉ dùng `NpOn.Grpc` + `[InterServiceOnly]`), Hạ tầng Envoy `v1.33` (`envoy.edge.yaml`, K8s `overlays/envoy-mesh` & `overlays/prod-envoy-mesh` với `-headless` Services), Shared Service Contracts (10 gói packable: 5 Account gồm `AccountPermissionCodes` host-agnostic + 5 Tracker), CLI `tools/NpOn.ProtoExporter` (`<IsPackable>false</IsPackable>`), và Test/Benchmark Suites (`NpOn.Architecture.Tests` gồm `GrpcExpandAndContractGuardTests` + `grpc-contract-snapshot.json`, `NpOn.Integration.Tests`, `NpOn.OmsDapper`).

### 1.2 Pure Code-First gRPC (`protobuf-net.Grpc`), Dual-Pipeline & Contract Resilience
- Giao tiếp đồng bộ S2S sử dụng **100% Pure Code-First `protobuf-net.Grpc`** (`[ServiceContract]`, `[OperationContract]`, `[DataContract]`, `[DataMember(Order = N)]`). `[DataMember(Order = N)]` là **bất biến** — mọi nâng cấp phá vỡ hợp đồng phải mở rộng theo chiến lược **Expand-and-Contract 3 bước** (Expand: thêm operation `v2` song song; Migrate: theo dõi metric OpenTelemetry `npon_grpc_operation_calls_total` từ `GrpcContractVersionTelemetryInterceptor` + `[GrpcOperationVersion]` + header `x-grpc-deprecated-operation`/`x-grpc-sunset-replacement` và Prometheus alert `DeprecatedGrpcOperationReceivingTraffic` cho tới khi `sum(rate(npon_grpc_operation_calls_total{contract_deprecated="true"}[7d])) == 0`; Contract: mới được gỡ `v1`). Snapshot bất biến `grpc-contract-snapshot.json` được kiểm tra tự động bởi `GrpcExpandAndContractGuardTests`.
- Cấm tạo hoặc duy trì file `.proto` thủ công tách rời khỏi mã C#, và **cấm** thêm endpoint ad-hoc HTTP JSON `/internal/*` trên microservice (`AccountService` chỉ giữ chuẩn OIDC `/.well-known/jwks.json`, `/healthz*`, `/metrics`, và Pure Code-First gRPC).
- **Xuất `.proto` dẫn xuất có kiểm soát (`Grpc:ProtoExport` & `NpOn.ProtoExporter`)**: Cấu hình tại `Grpc:ProtoExport` trong `appsettings.yaml` (`Enabled: true`, `OutputPath: "proto"`, `AllowOutsideDevelopment: false`; khóa Production trong `prod-patches.yaml` với `Grpc__ProtoExport__Enabled="false"` và `Grpc__ProtoExport__AllowOutsideDevelopment="false"`). Công cụ CLI không đầu `NpOn.Net.V3/tools/NpOn.ProtoExporter` xuất `.npon/protos/*.proto` (UTF-8 LF, sắp xếp tất định) kèm `proto-manifest.json` (`--out`, `--version`, `--check`), không commit `.proto` vào Git.
- **Chịu lỗi chết Pod (`v1`) & lệch hợp đồng gRPC**: Retry client cấu hình qua `NpOnGrpcOptions` (`MaxRetryAttempts = 3`, `InitialRetryBackoffMs = 200`, `MaxRetryBackoffMs = 1000`, `RetryBackoffMultiplier = 1.5`) và **chỉ retry `StatusCode.Unavailable`** (tuyệt đối không retry `Unimplemented`, `InvalidArgument`, `PermissionDenied`, `Unauthenticated`, `Internal`). `ResilientGrpcInterceptor` phát hiện `Unimplemented`/`ProtoException`/wire `Internal` (`[GRPC CONTRACT MISMATCH]`, không ghi Saga Outbox) và luôn tổng hợp envelope thất bại khác `null`; `CommonController.HandlerException` ánh xạ `RpcException`/`ProtoException` sang `EErrorCode` chuẩn kèm header `X-Upstream-Grpc-Status` (ẩn `Status.Detail`).
- Cổng Gateway/BFF mở song song HTTP/1.1 REST JSON cho client ngoài và HTTP/2 Binary gRPC (`30 MB` / `60s`) cho S2S / gRPC client.
- **Envoy `v1.33` Edge Gateway & Hardened L7 Service Mesh**:
  - `envoy.edge.yaml` (`:10000` edge public + `:15021/healthz/ready`, admin `127.0.0.1:9901`) định tuyến `/v1/...`, `/api/v1/...`, `/api/...` tới `sso_rest_cluster`, `/.well-known/jwks.json` tới `accountservice_mtls`, public gRPC tới `sso_grpc_mtls`, bắt catch-all `404` JSON, áp dụng `envoy.filters.http.local_ratelimit` và `local_reply_config` JSON chuẩn `CommonApiResponse` cho `503` (kèm `Retry-After: 5`), `504`, `429` (`Retry-After: 1`).
  - Tất cả Envoy sidecar/edge cluster (`v1.33`) dùng `connect_timeout` (`2s` upstream / `1s` local), `circuit_breakers`, `outlier_detection`, HTTP/2 `http2_protocol_options.connection_keepalive` (`30s`/`10s`), `:15021/healthz/ready`, và Kubernetes Headless Services (`*-headless`, `clusterIP: None` + `STRICT_DNS` + `ROUND_ROBIN`) trên cả `overlays/envoy-mesh` và `overlays/prod-envoy-mesh` (`runAsNonRoot`, `optional: false` `mesh-certs`, Ingress $\rightarrow$ `envoy-edge-gateway:10000`). Bảo toàn **zero** cluster tới `AccountService`/RabbitMQ trong `envoy.tracker.yaml` / `envoy-tracker.yaml`.

### 1.3 Database-per-Service Ownership & Stateless Edge Auth
- **Database-per-Service**: Mỗi microservice (`AccountService`, `TrackerService`, domain services) tự sở hữu toàn bộ schema, migrations và câu truy vấn parameterized SQL/CQL cục bộ (kiểm chứng SHA-256 qua `build-query-catalogs.* --verify-only`); **không** phụ thuộc vào dịch vụ catalog SQL trung tâm lúc chạy.
- **Stateless Edge Auth (`NpOn.Security.Jwt`, `NpOn.Security.Grpc`, `NpOn.Security.EdgeSync`, `NpOn.EdgeAuth.RabbitMq` + `NpOn.SSO`)**:
  - `AccountService` ký JWT ngắn hạn bằng khóa bất đối xứng (**ES256 / RS256**) và công bố `/.well-known/jwks.json` (hỗ trợ key overlap $\ge 2\times$ TTL, zero-alloc `HasCachedSigningKeys`, single-flight refresh kèm cold-start failure cooldown, last-known-good fallback).
  - Thu hồi phiên và cập nhật quyền qua **Push Revocation** (Transactional Outbox + RabbitMQ fanout qua `NpOn.EdgeAuth.RabbitMq` + L1 $O(1)$ `ConcurrentDictionary` push-overlay cache + gRPC snapshot hydration qua `EdgeAuthSyncHostedService` kế thừa `BackgroundService`) thay cho gọi gRPC đồng bộ mỗi request.
  - Dùng **Host-Agnostic Logical Permission Codes** (`[PermissionController(AccountPermissionCodes.*, ...)]`) đồng nhất giữa `NpOn.SSO` và `AccountService`; bảo mật mức method thắng `[AllowAnonymous]` mức class.
  - **Fail-Closed bắt buộc**: Từ chối (`401`/`403`/`503`) ngay khi chữ ký lỗi, token bị thu hồi, chưa hydrate, vượt capacity, chưa có JWKS key, hoặc stale quá `MaxStaleWindowSeconds`; readiness probe (`/healthz/ready`) kiểm tra đủ cả hydration và JWKS keys.

---

## 2. Cơ Chế Đóng Gói NuGet, Inner-Loop & Lệnh Đa Nền Tảng

- **Đóng gói chuẩn NuGet (`.nupkg` + `.snupkg`) & Standalone Per-Repo Restore**:
  - Mỗi repo sở hữu `Directory.Build.props`, `Directory.Build.targets`, `Directory.Packages.props`, `NuGet.Config`, và `<Repo>.slnx` độc lập để chạy riêng lẻ trong CI (GitHub Packages) hoặc nội bộ workspace (`.npon/packages`).
  - **Standalone Restore Invariant**: `(cd NpOn.Net.V3 && dotnet restore NpOn.Net.V3.slnx)` (tương tự cho `NpOn.Platform`, `NpOn.Core.Infras`) **không cần `--configfile ../NuGet.Config`** phải chạy sạch (`exit 0`) với `<packageSourceMapping>` chống dependency confusion active và không gây `NU1301` ở standalone CI.
  - **Output vs Upstream Version Decoupling**: `<Version>`/`<PackageVersion>` trong `Directory.Build.props` chỉ áp dụng cho gói đầu ra của repo hiện tại (`$(NpOnPackageVersion)`), tách bạch khỏi 3 biến tiêu thụ thượng nguồn độc lập (`NpOnCoreVersion`, `NpOnCoreInfrasVersion`, `NpOnPlatformVersion`) trong `Directory.Packages.props` và CI workflows.
  - Dùng **SemVer bất biến** có hash bao gồm `Configuration` (`Debug`/`Release`) + `README.md` và loại trừ `*/tests/*` (`pack-feed.*` & `dev-up.*`); không ghi token plaintext vào tracked `NuGet.Config`.
- **Hai chế độ tham chiếu đồng nhất**:
  1. **NuGet Feed Mode** (`UseLocalProjectReferences=false`, mặc định): `scripts/pack-feed` đóng gói theo thứ tự topo `NpOn.Core` (5) $\rightarrow$ `NpOn.Core.Infras` (21) & `NpOn.Platform` (6) $\rightarrow$ `[4/4]` 10 V3 Shared Contract `.nupkg` với `V3_CONTRACT_VERSION` cô lập (tổng `42` `.nupkg` trong `.npon/packages`, `<IsPackable Condition="'$(IsPackable)' == ''">true</IsPackable>`) và xuất `.npon/protos/` qua `NpOn.ProtoExporter`, rồi build/test `NpOn.Net.V3`.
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

- **Không dùng Redis Distributed Lock**: Áp dụng Saga Local Transactions với Eventual Consistency, PostgreSQL transactional advisory lock (`pg_advisory_xact_lock` qua `WithLock(...)`) kết hợp bounded 256-stripe `KeyedStripedLockPool` (**cấm** Redis `SET NX` polling lock và sync-over-async `Dispose()`). Mọi cập nhật cache/version Redis chỉ chạy **sau khi `saga.CommitAsync(...)` thành công**.
- **3 Lớp Bảo Vệ Xung Đột (OCC + Outbox + Inbox)**: Kiểm tra `WHERE version = @expected_version`, ghi Outbox cùng ACID transaction với `Partition Key = entity_key` (`SagaOutboxRelayWorker` dùng exponential backoff + ±20% jitter và chuẩn `IValidateOptions<T>` + `ValidateOnStart()`), và Inbox Causality Guard (`pre_version == last_applied_version`).
- **Atomic Lua Redis & Tối ưu `MERGE` / Audit**: Redis dùng `ScriptEvaluateAsync` Lua scripts (`IRedisAtomicOperations` + `ERedisExpiryMode`, **zero** non-atomic `KeyExpireAsync`); PostgreSQL dùng `RETURNING (xmax = 0)`, `NpgsqlBinaryImporter`, `ClickHouseBulkCopy`, `System.Threading.Channels` lock-free batching, và Delta-Only Audit (`NoOp` bỏ qua ghi).

---

## 7. Quy Trình CI/CD Đa Nền Tảng & Git Hook 2-Tier Shield

- **Tier 1 (Local)**: Git Hook `.githooks/pre-push` (LF line endings) chạy xác thực workspace trước khi push.
- **Tier 2 (Cloud)**: Reusable GitHub Actions workflow `.github/workflows/ci-reusable-dotnet.yml` (hỗ trợ `export_protos`, `proto_exporter_project`, upload artifact `.npon/protos/**`) + `.github/workflows/ci.yml` độc lập trong từng repo. Riêng `NpOn.Net.V3/.github/workflows/ci.yml` luôn bật `pack_packages: true` (10 V3 Contracts) + `export_protos: true`, và có job `detect-contract-changes` tự động `push_packages` khi tag `v*`, `push` nhánh chính thay đổi `Contract`/`Definitions`/`I*Service` (loại trừ `*ServiceDomain`), hoặc `workflow_dispatch`.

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
| **Acyclic DAG** | Đồ thị phụ thuộc có hướng không chu trình | Kiến trúc 4 repo một chiều từ `NpOn.Core` (5) xuống `NpOn.Core.Infras` (21) & `NpOn.Platform` (6) xuống `NpOn.Net.V3`. |
| **Atomic Lua Redis Script** | Kịch bản Lua nguyên tử trên Redis | Thực thi `INCRBY`/`HSET`/`SADD`/`ZADD` kèm TTL trong một lời gọi `ScriptEvaluateAsync`, triệt tiêu key không TTL khi crash. |
| **Central Package Management (CPM)** | Quản lý gói NuGet tập trung | Khai báo phiên bản gói tại `Directory.Packages.props` của từng repo, cấm `Version=` ở `.csproj`. |
| **Code-First gRPC** | gRPC ưu tiên mã nguồn C# | Hợp đồng dịch vụ dùng `[ServiceContract]` và `[DataContract]` với `protobuf-net.Grpc`. |
| **Database-per-Service Ownership** | Quyền sở hữu CSDL theo từng dịch vụ | Mỗi microservice tự quản lý schema, migration và câu SQL/CQL nội tại của mình. |
| **Driver Parity** | Tính đối xứng chuẩn mực giữa driver DB | Đảm bảo ScyllaDB/Cassandra (`NpOn.Data.Cassandra`) đạt chuẩn 22 kiểu CQL và null-safety như Postgres. |
| **Dynamic IL Emit** | Sinh mã trung gian IL động lúc chạy | Tạo mã ánh xạ tốc độ native qua `DynamicMethod` và cache vào `WrapperCacheStore`. |
| **Envoy L7 Headless Mesh** | Lưới dịch vụ L7 Envoy qua Headless DNS | Cân bằng tải L7 từng request qua `STRICT_DNS` + `-headless` (`clusterIP: None`), `circuit_breakers`, `outlier_detection` và HTTP/2 keepalive trên Envoy `v1.33`. |
| **Expand-and-Contract Guard** | Hàng rào tiến hóa hợp đồng 3 bước | Đảm bảo bất biến `[DataMember(Order = N)]` qua `grpc-contract-snapshot.json` và cổng zero-traffic `npon_grpc_operation_calls_total`. |
| **Fail-Closed Policy** | Chính sách từ chối an toàn khi lỗi | Từ chối request (`401`/`403`/`503`) khi không xác minh được token hoặc kho thu hồi/JWKS mất kết nối. |
| **Host-Agnostic Permission Code** | Mã quyền logic độc lập với Host | Hằng số quyền dùng chung (`AccountPermissionCodes.*`) giữa `NpOn.SSO` và `AccountService` để ngoại lệ quyền khớp cả 2 lớp. |
| **Headless Proto Exporter (`NpOn.ProtoExporter`)** | Công cụ CLI xuất `.proto` dẫn xuất | Xuất `.npon/protos/*.proto` + `proto-manifest.json` từ assembly Code-First gRPC (`--out`, `--version`, `--check`) phục vụ CI artifact, không commit vào Git. |
| **Immutable SemVer** | Phiên bản ngữ nghĩa bất biến | Đánh số phiên bản duy nhất (gồm hash `Configuration`) cho `.nupkg` (tách riêng `V3_CONTRACT_VERSION` cho 10 V3 Contracts) để tránh đụng cache Debug/Release. |
| **Push Revocation** | Thu hồi phiên tức thời dạng đẩy | Phát sự kiện thu hồi qua Transactional Outbox + RabbitMQ fanout (`NpOn.EdgeAuth.RabbitMq`) tới L1 $O(1)$ cache tại Edge. |
| **Quota Guard** | Hàng rào bảo vệ hạn mức tài nguyên | Quy tắc cấm tự tạo tiến trình nền ngoài yêu cầu và bắt buộc dọn sạch cuối mỗi phiên. |
| **Standalone Per-Repo Restore** | Khôi phục gói độc lập theo từng repo | Cho phép `cd <Repo> && dotnet restore` thành công không cần `--configfile ../NuGet.Config` nhưng vẫn giữ `<packageSourceMapping>`. |
| **Stateless Edge Auth** | Xác thực không trạng thái tại cổng biên | Xác minh JWT bất đối xứng bằng JWKS + Push Revocation trong RAM (`NpOn.Security.{Jwt,Grpc,EdgeSync}`), không gọi gRPC mỗi request. |
| **Strongly-Typed Enum** | Kiểu liệt kê định kiểu mạnh | Enum có `[Display(Name = "...")]` bằng tiếng Anh thay thế hoàn toàn số nguyên trần. |
| **Zero-Allocation** | Không cấp phát bộ nhớ rác | Dùng `IObjectPoolStore`, `ArrayPool<object?>.Shared` và `[LoggerMessage]` giữ `GC Gen2 = 0`. |
