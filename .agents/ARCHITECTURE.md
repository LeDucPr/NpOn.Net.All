# NpOn.Net V3: Kiến Trúc Kỹ Thuật Đa Repository (Master Architecture Blueprint)

> **Dành cho AI Agents & Developers**:  
> Đây là đặc tả kiến trúc chuẩn của hệ sinh thái **NpOn.Net V3** trên nền tảng **.NET 10**, tổ chức theo mô hình **4-Repo Acyclic DAG**, **Pure Code-First gRPC (`protobuf-net.Grpc`)**, **Database-per-Service Ownership**, **Stateless Edge Auth (JWKS + Push Revocation)** và **Unified UDAL + Dynamic IL Emit**.

---

## 1. Cấu Trúc 4-Repository Acyclic DAG (Directed Acyclic Graph)

Hệ thống tách biệt 4 repository độc lập dưới thư mục điều phối `NpOn.Net.All/`, đảm bảo chiều phụ thuộc một chiều tuyệt đối (**Zero Reverse Dependencies**, **Zero Cycles**):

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
│  13 DataProviders (UDAL Drivers)  │    │  NpOn.Grpc, NpOn.Hosting.AspNetCore│
│   5 Messaging Providers (Decoupled│    │  NpOn.Security.Jwt (JWKS + O(1))  │
│     from NpOn.Data!)              │    │  NpOn.Security.Grpc (Auth Interc.)│
│   3 Saga Concrete Adapters        │    │  NpOn.Security.EdgeSync (Sync)    │
│   (Atomic Lua Redis, POSIX Saga)  │    │  NpOn.Observability.Tracker       │
└────────────────▲──────────────────┘    └─────────────────▲─────────────────┘
                 │      (Platform KHÔNG phụ thuộc          │
                 │       vào NpOn.Core.Infras / NpOn.Data!)│
                 └────────────────────┬────────────────────┘
                                      │
                    ┌─────────────────┴─────────────────┐
                    │  Repo 4: NpOn.Net.V3 (Services)   │
                    │  Gateways: NpOn.SSO (0 NpOn.Data) │
                    │  Shared: NpOn.EdgeAuth.RabbitMq   │
                    │  Services: Account, Tracker       │
                    │  Tests: Architecture, Integration │
                    └───────────────────────────────────┘
```

### 1.1 Phân Bổ Package Chi Tiết Theo Từng Repository

| Repository | Vai trò & Ràng buộc SDK | Danh sách Package (`.csproj`) |
|---|---|---|
| **`NpOn.Core`** | Pure .NET CLR kernel. **Cấm** DB/broker drivers, **cấm** `Microsoft.AspNetCore.App`, **cấm** `Microsoft.NET.Sdk.Web`. | 1. `NpOn.Core` (`CommonBaseDomain`, `CommonEnums`, `IndexerMode`, `ObjectPoolStore`, `WrapperCacheStore`, `HandleFlow`, `ISagaTelemetryObserver` thuần CLR)<br>2. `NpOn.Data.Abstractions` (`IDbFactoryWrapper`, `INpOnDbCommand`, `INpOnWrapperResult`, `NpOnTypeConverter`, `DynamicObjectMapper` IL Emit)<br>3. `NpOn.Data` (`BaseDbFactory`, `INpOnDbFactoryRegistry`, `AddNpOnData()`, ReadReplicas, Transactions, CommandBuilders)<br>4. `NpOn.Messaging.Abstractions` (`IMessagingProducer`, `IMessagingConsumer`)<br>5. `NpOn.Saga` (`ISagaOutboxStore`, `ISagaInboxStore`, `ISagaAuditSink`, `AddNpOnSaga()` chuẩn `IValidateOptions<T>` + `ValidateOnStart()`, `SagaOutboxRelayWorker` ±20% jitter, `CompiledSagaMetadata` IL Emit, `[TypeForwardedTo]` cho `ISagaTelemetryObserver`) |
| **`NpOn.Core.Infras`** | Concrete Infrastructure Adapters (pay-for-play). Chỉ phụ thuộc `NpOn.Core`. **Cấm** `AspNetCore`, `Grpc`, `Platform`. | **13 DataProviders**: Primary (`NpOn.Data.Postgres`, `NpOn.Data.Redis` với Lua script nguyên tử `ScriptEvaluateAsync` + `IRedisAtomicOperations` tương thích SemVer 3.0.0, `NpOn.Data.ClickHouse`, `NpOn.Data.Cassandra`) + Specialized (`DuckDb`, `ElasticSearch`, `MinIo`, `MongoDb`, `Mssql`, `MySql`, `Neo4j`, `Sqlite`, `YugaByte`)<br>**5 Messaging Providers** *(độc lập hoàn toàn khỏi `NpOn.Data`)*: Primary (`Kafka`, `RabbitMq`, `ZeroMq`) + Edge/IoT (`Mqtt`, `Nats`)<br>**3 Saga Adapters**: `NpOn.Saga.Postgres` (POSIX `Migrations/V001__saga_core.sql` + `<EmbeddedResource>` fallback `PostgresSagaMigrations.ReadCoreMigrationSql()`), `NpOn.Saga.ClickHouse`, `NpOn.Saga.RabbitMq` |
| **`NpOn.Platform`** | Cross-cutting Hosting, Code-First gRPC, Edge Security & Observability. Dùng `Microsoft.NET.Sdk` + `<FrameworkReference Include="Microsoft.AspNetCore.App" />` (**cấm** `Sdk.Web`). Chỉ phụ thuộc `NpOn.Core` (**zero** `NpOn.Core.Infras`, **zero** `NpOn.Data*`/`NpOn.Saga`). | 1. `NpOn.Grpc` (Code-First `protobuf-net.Grpc`, `ResilientGrpcInterceptor`, S2S Auth, `InterServiceOnlyAttribute`, `GrpcAuthHttpContextKeys`, `InterServiceAuthOptions.RestApiPathPrefixes`, `GrpcServerAuthMiddleware` 404 pass-through, `GrpcOperationVersionAttribute`, `GrpcContractVersionTelemetryInterceptor`, fail-closed `InterServiceHttpDelegatingHandler`)<br>2. `NpOn.Hosting.AspNetCore` (`CommonProgram`, `HttpEdgeProgram`, `GrpcWorkerProgram`, `CommonController`, chuẩn `IHealthCheck`-bridged `NpOnReadinessHealthCheck` chạy song song có timeout bounded & sanitized reasons)<br>3. `NpOn.Security.Jwt` (Asymmetric ES256/RS256 + JWKS `HasCachedSigningKeys` zero-alloc + cold-start cooldown, `ITokenRevocationCache`, `IEdgePermissionEvaluator` $O(1)$ `ConcurrentDictionary` push-overlay, host-agnostic `[PermissionController("code")]`, fail-closed; **zero `NpOn.Grpc`**)<br>4. `NpOn.Security.Grpc` (`GrpcPermissionAuthorizationInterceptor`, `AddNpOnGrpcAuthorization`, `UseExternalGrpcHeaderExtensions`)<br>5. `NpOn.Security.EdgeSync` (`EdgeAuthSyncHostedService` `BackgroundService`, `PermissionCatalogSyncService`, sync ports `IEdgeAuthSnapshotClient`/`IEdgeAuthInvalidationTransport`/`IPermissionCatalogSyncTransport`; **zero `NpOn.Grpc`**)<br>6. `NpOn.Observability.Tracker` (W3C `traceparent` + `CorrelationId`, `[LoggerMessage]`, `SensitiveDataMasker`, 3-bucket `BoundedChannel` + NDJSON WAL fallback; **zero `NpOn.Saga`/`NpOn.Data`**) |
| **`NpOn.Net.V3`** | Business Gateways/BFFs, Domain Microservices, Shared Adapters/Contracts & Test Suites. | **Gateway**: `NpOn.SSO` (Thin Edge Auth Gateway, routing `/v1/...`, `/api/v1/...`, `/api/...`, **zero** direct/transitive `NpOn.Data*` & DB drivers)<br>**Shared V3 Adapter**: `NpOn.EdgeAuth.RabbitMq` (adapter RabbitMQ fanout duy nhất cho `NpOn.SSO` & `AccountService`, zero DB drivers, cấm dùng ở `TrackerService`)<br>**Account**: `NpOn.AccountService` (Pure Code-First gRPC + OIDC JWKS, `pg_advisory_xact_lock` + `KeyedStripedLockPool`, zero Redis distributed lock) + 5 shared contracts (gồm `AccountPermissionCodes` host-agnostic) + local SQLite/SQL catalog<br>**Tracker**: `NpOn.TrackerService` (chỉ dùng `NpOn.Grpc` + `[InterServiceOnly]`, **zero** coupling tới `AccountService`/RabbitMQ/`NpOn.Security.Jwt`/`EdgeSecurity:*`) + 6 shared contracts + local ClickHouse DDL/catalog<br>**Deploy Mesh**: Envoy `v1.33` Edge Gateway (`envoy.edge.yaml`) + K8s `overlays/envoy-mesh` & `overlays/prod-envoy-mesh` (`*-headless` Services)<br>**Tests**: `NpOn.Architecture.Tests` (`GrpcExpandAndContractGuardTests` + `grpc-contract-snapshot.json`), `NpOn.Integration.Tests`, `NpOn.OmsDapper` |

---

## 2. Topology Runtime, Giao Tiếp & Cổng Dịch Vụ

```text
                       [ Web / Mobile / AIoT Clients ]
                                      │
                                      ▼ (North-South: HTTPS / Public gRPC)
   ┌──────────────────────────────────────────────────────────────────────┐
   │    Envoy v1.33 Edge Gateway (:10000 Public | :15021 /healthz/ready)  │
   │  local_ratelimit, local_reply_config (503/504/429 JSON), /v1/ & 404  │
   └───────────┬─────────────────────┬──────────────────────┬─────────────┘
               │ /v1/*, /api/v1/*    │ /.well-known/jwks    │ /Controllers.NpOn.SSO.*
               ▼                     ▼                      ▼
        ┌─────────────┐       ┌──────────────┐       ┌──────────────┐
        │  NpOn.SSO   │       │  Account     │       │ NpOn.SSO gRPC│
        │HttpEdgeProg.│       │ mTLS (:15443)│       │ mTLS (:15443)│
        │ JWKS + L1   │       └──────────────┘       └──────────────┘
        └──────┬──────┘
               │
  (Code-First gRPC HTTP/2 SPIFFE mTLS via *-headless + STRICT_DNS)
               ▼
   ┌──────────────────────────────────────────────────────────────────────┐
   │           Microservices Layer (GrpcWorkerProgram - Strict Mode)      │
   │   NpOn.AccountService (:40004)     │   NpOn.TrackerService (:40003)  │
   │   - Owns Account Postgres + SQL    │   - Owns ClickHouse DDL/Queries │
   │   - JWKS Endpoint + Outbox Revoke  │   - 3-Partition Queue + /metrics│
   └──────────────────────────────────────────────────────────────────────┘
```

### 2.1 Pure Code-First gRPC (`protobuf-net.Grpc`), Envoy `v1.33` Edge Mesh & Contract Evolution
- Toàn bộ giao tiếp đồng bộ liên dịch vụ (S2S) dùng **100% Pure Code-First `protobuf-net.Grpc`**.
- Interface dịch vụ gắn `[ServiceContract]`, phương thức dùng `[OperationContract]` trả về `ValueTask<T>` hoặc `Task<T>`, DTO gắn `[DataContract]` + `[DataMember(Order = N)]`.
- **Cổng bảo vệ Expand-and-Contract 3 bước (`Wire-Tag Immutability`)**:
  - **Bước 1 (Expand)**: Gắn `[GrpcOperationVersion("v1", Deprecated = true, ReplacementOperation = "...V2")]` lên operation cũ và chạy song song operation `v2`.
  - **Bước 2 (Migrate)**: `GrpcContractVersionTelemetryInterceptor` (đăng ký qua `AddNpOnGrpcContractEvolutionTelemetry()` / `WithContractEvolutionTelemetry()`) cache metadata bằng `ConcurrentDictionary` (zero reflection trên hot-path), phát metric OpenTelemetry `npon_grpc_operation_calls_total` (`grpc.service`, `grpc.method`, `contract.version`, `contract.deprecated`), gắn header/trailer không phá vỡ `x-grpc-deprecated-operation: true` & `x-grpc-sunset-replacement`, và được giám sát bởi Prometheus alert `DeprecatedGrpcOperationReceivingTraffic`.
  - **Bước 3 (Contract)**: Chỉ gỡ `v1` khi `sum(rate(npon_grpc_operation_calls_total{contract_deprecated="true"}[7d])) == 0`. `GrpcExpandAndContractGuardTests` đối chiếu `grpc-contract-snapshot.json` để chặn đổi số `Order`, đổi `WireCategory` hay xóa ngầm operation.
- **Chịu lỗi chết Pod (`v1`) & lệch hợp đồng**:
  - `SharedGrpcClientResolver` + `NpOnGrpcOptions` giới hạn retry có cấu hình (`MaxRetryAttempts = 3`, `200ms..1000ms`, multiplier `1.5`), **chỉ** retry `StatusCode.Unavailable` (cấm retry `Unimplemented`/`Internal`/`InvalidArgument`/`PermissionDenied`/`Unauthenticated`).
  - `ResilientGrpcInterceptor` chặn cả `Unavailable`/`DeadlineExceeded` lẫn lệch hợp đồng (`StatusCode.Unimplemented`, `ProtoException`, wire `Internal` — không ghi Saga Outbox) và luôn tổng hợp envelope thất bại khác `null` (`CommonResponse`/`CommonApiResponse`, zero NRE).
  - `CommonController.HandlerException` ánh xạ `RpcException`/`ProtoException` sang `EErrorCode` tương ứng kèm thông điệp đã làm sạch và header `X-Upstream-Grpc-Status` (`"ContractMismatch"` cho `ProtoException`).
- **Gateway Versioned Routing & `GrpcServerAuthMiddleware`**:
  - `NpOn.SSO` mở đồng thời REST JSON (`:14023`) và Public gRPC (`:15023`, giới hạn `30 MB` / `60s`) với route `api/[controller]/[action]`, `api/v1/[controller]/[action]`, `v1/[controller]/[action]`.
  - `InterServiceAuthOptions.RestApiPathPrefixes` (`["/api", "/v1", "/v2", "/v3"]`) + `GrpcServerAuthMiddleware` cho phép non-gRPC HTTP path không khớp endpoint (`!_protectAllNonAnonymousEndpoints && !isGrpc && (isRestApi || endpoint is null)`) đi tiếp qua pipeline để trả `404 Not Found` chuẩn thay vì `401`, trong khi mọi request `application/grpc` và strict hosts vẫn **100% Fail-Closed `401`**.
- **Envoy `v1.33` Edge Gateway & Hardened L7 Service Mesh**:
  - `envoy.edge.yaml` mở `:10000` (Edge HTTP/1.1+HTTP/2) và `:15021` (`/healthz/ready` $\rightarrow$ `127.0.0.1:9901/ready`); lọc `envoy.filters.http.local_ratelimit` (`1000 req/s`, burst `2000`), xóa `x-forwarded-client-cert` từ ngoài, định tuyến `/v1/...`, `/api/v1/...`, `/api/...` tới `sso_rest_cluster`, `/.well-known/jwks.json` qua SPIFFE mTLS tới `accountservice_mtls`, public gRPC tới `sso_grpc_mtls`, catch-all `404` JSON (`errorCode: 514`), và `local_reply_config` trả JSON `CommonApiResponse` cho `503` (`errorCode: 516` + `Retry-After: 5`), `504` (`519`), `429` (`523` + `Retry-After: 1`).
  - Toàn bộ cluster Envoy `v1.33` áp dụng `connect_timeout` (`2s`/`1s`), `circuit_breakers`, `outlier_detection` (`consecutive_5xx: 3`, `consecutive_gateway_failure: 3`, `interval: 5s`, `base_ejection_time: 15s`, `max_ejection_percent: 50`), HTTP/2 `connection_keepalive` (`30s`/`10s`), `:15021` health probes, và K8s Headless Services (`sso-controller-headless`, `account-service-headless`, `tracker-service-headless` với `clusterIP: None` + `STRICT_DNS` + `ROUND_ROBIN`). `overlays/prod-envoy-mesh` kế thừa `../prod` với `optional: false` `mesh-certs`, `runAsNonRoot` (`drop: ["ALL"]`) và hướng `sso-controller-ingress` qua `envoy-edge-gateway:10000`.
- **Cấm** sinh hoặc duy trì file `.proto` thủ công làm nguồn sự thật tách rời. Việc xuất `.proto` dẫn xuất lúc khởi động được kiểm soát qua `Grpc:ProtoExport` (`Enabled`, `OutputPath`, `AllowOutsideDevelopment`) trong `appsettings.yaml` và khóa tắt ở Production qua `prod-patches.yaml` (`Grpc__ProtoExport__Enabled="false"`, `Grpc__ProtoExport__AllowOutsideDevelopment="false"`). CLI không đầu `NpOn.Net.V3/tools/NpOn.ProtoExporter` xuất tất định `.npon/protos/*.proto` (LF) cùng `proto-manifest.json` (`sha256`, `bytes`, POSIX path) trong `pack-feed` `[4/4]` và CI artifact.

---

## 3. Database-per-Service Ownership & Static Stability

1. **Quyền sở hữu CSDL độc lập theo dịch vụ**:
   - Mỗi microservice (`AccountService`, `TrackerService`, domain services mới) tự sở hữu toàn bộ schema, migration scripts (`.sql` nhúng hoặc công cụ migration cục bộ), và câu truy vấn parameterized SQL/CQL (`NpOnDbExecuteCommand`).
   - Không dùng bất kỳ dịch vụ catalog SQL tập trung runtime nào làm mắt xích bắt buộc trên đường thực thi truy vấn của dịch vụ khác.
2. **Tách Control-Plane khỏi Data-Plane (Static Stability)**:
   - Các cấu hình dùng chung không nhạy cảm độ trễ (như bảng dịch đa ngôn ngữ hoặc quy tắc công thức cấu hình) nếu tách riêng phải là Control-Plane bất đồng bộ / snapshot cục bộ, **tuyệt đối không** nằm trên hot-path của Auth hoặc Telemetry.
3. **13-Engine Driver Parity & Unified UDAL**:
   - Mọi truy vấn đi qua `INpOnDbFactoryRegistry` / `IDbFactoryWrapper` kết hợp `SemaphoreSlim` chống **Connection Pool Starvation**, `IObjectPoolStore`, `ArrayPool<object?>.Shared`, và **Dynamic IL Emit** (`DynamicObjectMapper`, `WrapperCacheStore`).
   - Bảo toàn **Driver Parity**: toàn bộ 22 kiểu dữ liệu CQL trên `NpOn.Data.Cassandra` (ScyllaDB/Cassandra), kiểm tra `row.IsNull(c)` chống Tombstone `NullReferenceException`, `PrimaryKeyCache`, và chuẩn **Zero GC Leak** (`Gen2 = 0`, `OpsPerSec > 10,000`).

---

## 4. Stateless Edge Auth: Asymmetric JWKS + Push Revocation (Fail-Closed)

1. **Xác thực chữ ký bất đối xứng (ES256 / RS256 + JWKS)**:
   - `AccountService` ký access token ngắn hạn (`5–15 phút`) bằng khóa riêng tư và công bố khóa công khai qua `/.well-known/jwks.json` hỗ trợ xoay vòng `kid`.
   - `NpOn.SSO` (và mọi domain BFF) xác thực chữ ký cục bộ trong tiến trình qua `NpOn.Security.Jwt` + `NpOn.Security.Grpc` + `NpOn.Security.EdgeSync` — **0** secret đối xứng chia sẻ, **0** lời gọi gRPC kiểm tra phiên trên từng request, `EdgeSecurityOptions.JwksUri` config-driven (không hardcode DNS `cluster.local`).
   - **Static Stability & Zero-Alloc cho JWKS**: Áp dụng khoảng chồng khóa $\ge 2\times$ max access-token TTL khi xoay khóa, **`IJwksKeyProvider.HasCachedSigningKeys` zero-alloc**, **Single-Flight Refresh kèm cold-start failure cooldown** (chống bão yêu cầu khi `AccountService` chết), và giữ bản **last-known-good JWKS** trong RAM.
2. **Push Revocation + Transactional Outbox + $O(1)$ Overlay + Hydration**:
   - Khi logout, khóa tài khoản, đổi mật khẩu hoặc thay đổi ngoại lệ quyền, `AccountService` ghi `EdgeAuthInvalidationEvent` vào **Transactional Outbox** (`NpOn.Saga` + `NpOn.Saga.Postgres`) trong cùng ACID transaction (và chỉ nâng version Redis sau khi `saga.CommitAsync` thành công), rồi phát qua RabbitMQ fanout (`NpOn.EdgeAuth.RabbitMq`).
   - Edge Gateway giữ L1 revocation/permission cache dùng **`ConcurrentDictionary` push-overlay + watermark** ($O(1)$, `GC Gen2 = 0`, không rebuild `FrozenDictionary` $O(N)$), tự hydrate qua Pure Code-First gRPC (`GetEdgeAuthSnapshotAsync`) bằng `EdgeAuthSyncHostedService` (`BackgroundService`) khi cold-start Pod hoặc reconnect broker.
3. **Host-Agnostic Permission Codes, Readiness Gate & Fail-Closed**:
   - Dùng mã capability logic độc lập với Host (`AccountPermissionCodes.*` trên `[PermissionController("...")]`) đồng nhất ở cả `NpOn.SSO` và `AccountService`; bảo mật mức method thắng `[AllowAnonymous]` mức class.
   - **Fail-Closed & Sanitized Readiness bắt buộc**: Mọi lỗi chữ ký, token hết hạn, token nằm trong revocation cache, hoặc L1 cache chưa hydrate / vượt capacity / stale quá `MaxStaleWindowSeconds` / chưa có JWKS key đều trả ngay `401 Unauthorized` / `403 Forbidden` / `503 Service Unavailable`. `/healthz/ready` nối chuẩn `IHealthCheck` (`NpOnReadinessHealthCheck`), chạy song song có timeout bounded và không bao giờ rò rỉ `ex.Message`.

---

## 5. Saga Phân Tán Không Khóa & Observability

- **Lock-Free Saga (`NpOn.Saga` + `NpOn.Saga.*`)**: Optimistic Concurrency Control (`version`), PostgreSQL transactional advisory lock (`pg_advisory_xact_lock`) + bounded 256-stripe `KeyedStripedLockPool` (**cấm** Redis `SET NX` distributed lock và sync-over-async `Dispose()`), Transactional Outbox (`Partition Key = entity_key`, `SagaOutboxRelayWorker` ±20% jitter, chuẩn `IValidateOptions<T>` + `ValidateOnStart()`), Transactional Inbox (`pre_version == last_applied_version`), Atomic Lua Redis scripts (`ScriptEvaluateAsync` + `IRedisAtomicOperations`), Native `MERGE`, Binary `COPY`, và Delta-Only Audit.
- **Distributed Observability (`NpOn.Observability.Tracker` + `NpOn.TrackerService`)**:
  - `NpOn.Observability.Tracker` chỉ phụ thuộc `NpOn.Core` + `NpOn.Grpc` (**zero `NpOn.Saga`/`NpOn.Data`**); `NpOn.TrackerService` **zero coupling** với `AccountService`/RabbitMQ/`NpOn.Security.Jwt` (chỉ dùng `NpOn.Grpc` + `[InterServiceOnly]`).
  - W3C `traceparent` + `CorrelationId`, `[LoggerMessage]` zero-allocation, `SensitiveDataMasker` (`"***"`).
  - 3 kênh `BoundedChannel` cô lập (`Error` / `Warning` / `Normal` với `DropWrite` ở `Normal`, `DropOldest` ở `Error`/`Warning`) + Circuit Breaker + NDJSON WAL fallback.
  - ClickHouse `ReplacingMergeTree(created_at)` + `BloomFilter` + `mv_system_log_1m_stats` + Kafka 3-topic (`npon.logs.*`) + Prometheus `/metrics` & Exemplars.

---

## 6. Cơ Chế Đóng Gói & Kiểm Chứng Đa Nền Tảng

- **CPM độc lập từng repo & Standalone Per-Repo Restore**: Mỗi repo sở hữu `Directory.Packages.props` (`ManagePackageVersionsCentrally=true`), `Directory.Build.props`, `Directory.Build.targets`, `NuGet.Config` (không trỏ thư mục local không tồn tại, khóa `<packageSourceMapping>` chống dependency confusion), và `<Repo>.slnx`. Chạy `cd <Repo> && dotnet restore` **không cần `--configfile ../NuGet.Config`** phải thành công (`exit 0`).
- **Tách bạch Output Version vs Upstream Version**: `<Version>`/`<PackageVersion>` trong `Directory.Build.props` chỉ dành cho đầu ra repo hiện tại; tiêu thụ thượng nguồn tách 3 biến độc lập `NpOnCoreVersion`, `NpOnCoreInfrasVersion`, `NpOnPlatformVersion`.
- **Hai chế độ tham chiếu nhất quán**:
  1. **NuGet Feed Mode** (`UseLocalProjectReferences=false`, mặc định): `pack-feed.{sh,ps1}` đóng gói `5 Core + 21 Core.Infras + 6 Platform` và bước **`[4/4]`** đóng gói `10 V3 Shared Contracts` với `V3_CONTRACT_VERSION` cô lập (tổng `42` `.nupkg`/`.snupkg` trong `.npon/packages`; `<IsPackable Condition="'$(IsPackable)' == ''">true</IsPackable>` chặn rò rỉ `*ServiceDomain`, `*StorageAdapter`, `EdgeAuth`, `LocalQueryCatalog`, `ProtoExporter`), sau đó xuất `.npon/protos/` (`proto-manifest.json`). Trên CI, `NpOn.Net.V3/.github/workflows/ci.yml` chạy `detect-contract-changes` để tự động push khi tag `v*` hoặc thay đổi `Contract`/`Definitions`/`I*Service`, luôn bật `pack_packages: true` và upload `.proto` artifact qua `ci-reusable-dotnet.yml`.
  2. **Workspace Inner-Loop Mode** (`UseLocalProjectReferences=true`): Tất cả các tầng (`NpOn.Core.Infras`, `NpOn.Platform`, `NpOn.Net.V3`) đồng loạt chuyển `<PackageReference Include="NpOn.*" />` sang `<ProjectReference>` khi tồn tại repo anh em, tránh lệch đồ thị chuyển tiếp (`NU1105`/`NU1605`).
- **Tooling & Container đa nền tảng**: Chạy đồng nhất trên Linux, macOS, Windows và GitHub Actions CI (dùng ephemeral CI `NuGet.Config` không lộ plaintext token, BuildKit secret Dockerfiles độc lập, `compose.yaml` tách khỏi `compose.local-feed.yaml`, `build-query-catalogs.* --verify-only`) qua `scripts/pack-feed.sh|.ps1`, `scripts/verify-workspace.sh|.ps1`, và `Makefile`.

---

## 🇻🇳 Bảng Dịch & Mô Tả Thuật Ngữ (Tiếng Anh → Tiếng Việt → Mô Tả Tiếng Việt)

| Thuật ngữ Tiếng Anh | Dịch sang Tiếng Việt | Mô tả Tiếng Việt |
| :--- | :--- | :--- |
| **Acyclic DAG** | Đồ thị phụ thuộc không chu trình | Mô hình phụ thuộc một chiều 4 tầng (`Core` (5) $\rightarrow$ `Core.Infras` (21) & `Platform` (6) $\rightarrow$ `NpOn.Net.V3`). |
| **Asymmetric JWT (ES256 / RS256)** | JWT chữ ký khóa bất đối xứng | Token ký bằng khóa riêng tại `AccountService` và xác minh công khai tại Gateway không cần chia sẻ bí mật. |
| **Atomic Lua Redis Script** | Kịch bản Lua nguyên tử trên Redis | Thực thi ghi và đặt TTL nguyên tử qua `ScriptEvaluateAsync` (`IRedisAtomicOperations`), không dùng `KeyExpireAsync` tách rời. |
| **Central Package Management (CPM)** | Quản lý gói NuGet tập trung | Quản lý toàn bộ version thư viện trong `Directory.Packages.props`, cấm ghi `Version=` ở `.csproj`. |
| **Code-First gRPC** | gRPC ưu tiên mã nguồn C# | Hợp đồng giao tiếp định nghĩa bằng `[ServiceContract]` và `[DataContract]` với `protobuf-net.Grpc`. |
| **Database-per-Service Ownership** | Quyền sở hữu CSDL độc lập theo dịch vụ | Mỗi microservice tự quản lý schema, migration và câu SQL/CQL nội tại của mình. |
| **Driver Parity** | Tính đối xứng chuẩn mực giữa driver DB | Đảm bảo ScyllaDB/Cassandra (22 kiểu CQL, null-safety) đạt chuẩn tương đương PostgreSQL. |
| **Dynamic IL Emit** | Sinh mã trung gian IL động lúc chạy | Dùng `DynamicMethod` sinh mã ánh xạ native tốc độ cao thay cho Reflection trên hot-path. |
| **Expand-and-Contract Evolution** | Tiến hóa hợp đồng 3 bước mở rộng rồi thu gọn | Bổ sung `[GrpcOperationVersion]` + operation `v2` song song, theo dõi `npon_grpc_operation_calls_total` về 0 rồi mới gỡ `v1`, bảo vệ bởi `grpc-contract-snapshot.json` & `GrpcExpandAndContractGuardTests`. |
| **Fail-Closed Policy** | Chính sách từ chối an toàn | Từ chối truy cập khi không xác minh được token hoặc kho thu hồi/JWKS mất kết nối vượt ngưỡng an toàn. |
| **Headless Service Mesh (`STRICT_DNS`)** | Lưới dịch vụ L7 qua Headless Service | Dùng K8s `*-headless` (`clusterIP: None`) với Envoy `v1.33` `STRICT_DNS` + `ROUND_ROBIN`, `connect_timeout`, `outlier_detection`, `circuit_breakers` và `:15021`. |
| **Headless Proto Exporter (`NpOn.ProtoExporter`)** | Công cụ CLI xuất `.proto` dẫn xuất | Công cụ `<IsPackable>false</IsPackable>` xuất `.npon/protos/*.proto` + `proto-manifest.json` từ Code-First gRPC qua `--out`, `--version`, `--check`. |
| **Host-Agnostic Permission Code** | Mã quyền logic độc lập với Host | Định danh quyền chung (`AccountPermissionCodes.*`) trên `[PermissionController("...")]` khớp giữa Gateway và Microservice. |
| **JWKS (JSON Web Key Set)** | Tập khóa công khai JWT | Endpoint `/.well-known/jwks.json` phục vụ xác thực và xoay vòng khóa ký JWT tự động. |
| **Local Reply Config (`Envoy`)** | Phản hồi JSON cục bộ tại Envoy Edge | Cấu hình Envoy `v1.33` trả JSON chuẩn `CommonApiResponse` cho `503` (kèm `Retry-After: 5`), `504`, `429` và `404` catch-all. |
| **Prod Envoy Mesh Overlay** | Lớp phủ Kubernetes Production Envoy Mesh | Overlay `overlays/prod-envoy-mesh` kế thừa `../prod`, ép `optional: false` `mesh-certs`, `runAsNonRoot` và trỏ Ingress qua `envoy-edge-gateway:10000`. |
| **Push-Overlay Cache ($O(1)$)** | Bộ đệm lớp phủ sự kiện đẩy | Cơ chế `ConcurrentDictionary` overlay + watermark trong `FailClosedEdgePermissionEvaluator` giữ `GC Gen2 = 0`. |
| **Push Revocation** | Thu hồi phiên tức thời dạng đẩy | Phát sự kiện thu hồi qua Outbox + RabbitMQ fanout (`NpOn.EdgeAuth.RabbitMq`) tới L1 Edge cache thay cho gRPC mỗi request. |
| **Readiness HealthCheck Bridge** | Cầu nối probe sẵn sàng chuẩn .NET | Ánh xạ `IReadinessCheck` lên `IHealthCheck` (`NpOnReadinessHealthCheck`) chạy song song, có timeout và ẩn `ex.Message`. |
| **Single-Flight Refresh** | Cơ chế làm mới hợp nhất một luồng | Gộp các yêu cầu làm mới JWKS đồng thời thành một lần gọi duy nhất kèm cooldown chống bão cold-start. |
| **Standalone Per-Repo Restore** | Khôi phục gói độc lập theo từng repo | Cho phép `cd <Repo> && dotnet restore` thành công không cần `--configfile ../NuGet.Config` nhưng vẫn khóa `<packageSourceMapping>`. |
| **Static Stability** | Tính ổn định tĩnh | Khả năng Data-Plane (Edge Auth / Telemetry) vận hành độc lập ngay cả khi Control-Plane hoặc dịch vụ khác gián đoạn. |
| **Zero-Allocation** | Không cấp phát bộ nhớ rác | Tối ưu hot-path bằng `IObjectPoolStore`, `ArrayPool<T>`, `HasCachedSigningKeys` và `[LoggerMessage]` để giữ `GC Gen2 = 0`. |
