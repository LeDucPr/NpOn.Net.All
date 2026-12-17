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
│   Repo 2: NpOn.Core.Infras (21)   │    │     Repo 3: NpOn.Platform (4)     │
│  13 DataProviders (UDAL Drivers)  │    │  NpOn.Grpc (Code-First Dual-Pipe) │
│   5 Messaging Providers (Decoupled│    │  NpOn.Hosting.AspNetCore          │
│     from NpOn.Data!)              │    │  NpOn.Security.Jwt (JWKS + Push)  │
│   3 Saga Concrete Adapters        │    │  NpOn.Observability.Tracker       │
└────────────────▲──────────────────┘    └─────────────────▲─────────────────┘
                 │      (Platform KHÔNG phụ thuộc          │
                 │       vào NpOn.Core.Infras!)            │
                 └────────────────────┬────────────────────┘
                                      │
                    ┌─────────────────┴─────────────────┐
                    │  Repo 4: NpOn.Net.V3 (Services)   │
                    │  Gateways: NpOn.SSO               │
                    │  Services: Account, Tracker       │
                    │  Tests: Architecture, Integration │
                    └───────────────────────────────────┘
```

### 1.1 Phân Bổ Package Chi Tiết Theo Từng Repository

| Repository | Vai trò & Ràng buộc SDK | Danh sách Package (`.csproj`) |
|---|---|---|
| **`NpOn.Core`** | Pure .NET CLR kernel. **Cấm** DB/broker drivers, **cấm** `Microsoft.AspNetCore.App`, **cấm** `Microsoft.NET.Sdk.Web`. | 1. `NpOn.Core` (`CommonBaseDomain`, `CommonEnums`, `IndexerMode`, `ObjectPoolStore`, `WrapperCacheStore`, `HandleFlow`)<br>2. `NpOn.Data.Abstractions` (`IDbFactoryWrapper`, `INpOnDbCommand`, `INpOnWrapperResult`, `NpOnTypeConverter`, `DynamicObjectMapper` IL Emit)<br>3. `NpOn.Data` (`BaseDbFactory`, `INpOnDbFactoryRegistry`, `AddNpOnData()`, ReadReplicas, Transactions, CommandBuilders)<br>4. `NpOn.Messaging.Abstractions` (`IMessagingProducer`, `IMessagingConsumer`)<br>5. `NpOn.Saga` (`ISagaOutboxStore`, `ISagaInboxStore`, `ISagaAuditSink`, `AddNpOnSaga()`, `CompiledSagaMetadata` IL Emit) |
| **`NpOn.Core.Infras`** | Concrete Infrastructure Adapters (pay-for-play). Chỉ phụ thuộc `NpOn.Core`. **Cấm** `AspNetCore`, `Grpc`, `Platform`. | **13 DataProviders**: Primary (`NpOn.Data.Postgres`, `NpOn.Data.Redis`, `NpOn.Data.ClickHouse`, `NpOn.Data.Cassandra`) + Specialized (`DuckDb`, `ElasticSearch`, `MinIo`, `MongoDb`, `Mssql`, `MySql`, `Neo4j`, `Sqlite`, `YugaByte`)<br>**5 Messaging Providers** *(độc lập hoàn toàn khỏi `NpOn.Data`)*: Primary (`Kafka`, `RabbitMq`, `ZeroMq`) + Edge/IoT (`Mqtt`, `Nats`)<br>**3 Saga Adapters**: `NpOn.Saga.Postgres`, `NpOn.Saga.ClickHouse`, `NpOn.Saga.RabbitMq` |
| **`NpOn.Platform`** | Cross-cutting Hosting, Code-First gRPC, Edge Security & Observability. Dùng `Microsoft.NET.Sdk` + `<FrameworkReference Include="Microsoft.AspNetCore.App" />` (**cấm** `Sdk.Web`). Chỉ phụ thuộc `NpOn.Core`. | 1. `NpOn.Grpc` (Code-First `protobuf-net.Grpc` dual-pipeline, `ResilientGrpcInterceptor`, S2S Auth)<br>2. `NpOn.Hosting.AspNetCore` (`CommonProgram`, `HttpEdgeProgram`, `GrpcWorkerProgram`, `IOptions<T>` + `ValidateOnStart`, `ValidateScopes`/`ValidateOnBuild`)<br>3. `NpOn.Security.Jwt` (Asymmetric ES256/RS256 + JWKS, `ITokenRevocationCache`, `IEdgePermissionEvaluator`, fail-closed)<br>4. `NpOn.Observability.Tracker` (W3C `traceparent` + `CorrelationId`, `[LoggerMessage]`, `SensitiveDataMasker`, 3-bucket `BoundedChannel` + NDJSON WAL fallback) |
| **`NpOn.Net.V3`** | Business Gateways/BFFs, Domain Microservices, Shared Contracts & Test Suites. | **Gateway**: `NpOn.SSO` (Thin Edge Auth Gateway, zero DB drivers)<br>**Account**: `NpOn.AccountService` + 5 shared contracts (`NpOn.AccountEnum`, `NpOn.ShareAccountConstant`, `NpOn.AccountServiceCommand`, `NpOn.AccountServiceReadModel`, `NpOn.IAccountService`) + internal Domain/StorageAdapter + local SQL/migrations<br>**Tracker**: `NpOn.TrackerService` + 6 shared contracts (`NpOn.TrackerEnum`, `NpOn.TrackerConstant`, `NpOn.TrackerServiceCommand`, `NpOn.TrackerServiceReadModel`, `NpOn.ITrackerService`, `NpOn.Tracker2WayService`, không kéo `NpOn.IAccountService`) + internal Domain/StorageAdapter + local ClickHouse DDL/migrations<br>**Tests**: `NpOn.Architecture.Tests`, `NpOn.Integration.Tests`, `NpOn.OmsDapper` |

---

## 2. Topology Runtime, Giao Tiếp & Cổng Dịch Vụ

```text
                       [ Web / Mobile / AIoT Clients ]
                                      │
                                      ▼ (North-South: HTTPS / Public gRPC)
   ┌──────────────────────────────────────────────────────────────────────┐
   │            Thin Edge Gateway (YARP / Envoy Ingress / APISIX)         │
   │         TLS Termination, WAF, Rate Limit, Path Routing               │
   └───────────┬─────────────────────┬──────────────────────┬─────────────┘
               │ /api/auth/*         │ /api/domain/*        │
               ▼                     ▼                      │
        ┌─────────────┐       ┌──────────────┐              │
        │  NpOn.SSO   │       │  Domain BFF  │              │
        │HttpEdgeProg.│       │HttpEdgeProg. │              │
        │ JWKS + L1/  │       │ JWKS + L1/   │              │
        │ Redis Revok │       │ Redis Revok  │              │
        └──────┬──────┘       └──────┬───────┘              │
               │                     │                      │
  (Code-First gRPC HTTP/2 mTLS/Mesh) │        (Async: Kafka / RabbitMQ / ZMQ)
               ▼                     ▼                      ▼
   ┌──────────────────────────────────────────────────────────────────────┐
   │           Microservices Layer (GrpcWorkerProgram - Strict Mode)      │
   │   NpOn.AccountService (:40004)     │   NpOn.TrackerService (:40003)  │
   │   - Owns Account Postgres + SQL    │   - Owns ClickHouse DDL/Queries │
   │   - JWKS Endpoint + Outbox Revoke  │   - 3-Partition Queue + /metrics│
   └──────────────────────────────────────────────────────────────────────┘
```

### 2.1 Pure Code-First gRPC (`protobuf-net.Grpc`)
- Toàn bộ giao tiếp đồng bộ liên dịch vụ (S2S) dùng **100% Pure Code-First `protobuf-net.Grpc`**.
- Interface dịch vụ gắn `[ServiceContract]`, phương thức dùng `[OperationContract]` trả về `ValueTask<T>` hoặc `Task<T>`, DTO gắn `[DataContract]` + `[DataMember(Order = N)]`.
- Gateway/BFF vận hành theo mô hình **Dual-Pipeline gRPC**: phục vụ đồng thời REST JSON (`HTTP/1.1`) và Public/S2S gRPC (`HTTP/2`), áp dụng giới hạn `30 MB` (`31,457,280` bytes) và timeout `60s`.
- **Cấm** sinh hoặc duy trì file `.proto` thủ công làm nguồn sự thật tách rời.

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
   - `NpOn.SSO` (và mọi domain BFF) xác thực chữ ký cục bộ trong tiến trình qua `NpOn.Security.Jwt` — **0** secret đối xứng chia sẻ, **0** lời gọi gRPC kiểm tra phiên trên từng request.
   - **Static Stability cho JWKS**: Áp dụng khoảng chồng khóa $\ge 2\times$ max access-token TTL khi xoay khóa, **Single-Flight Refresh** khi gặp `kid` lạ (chống thundering herd lên `AccountService`), và giữ bản **last-known-good JWKS** trong RAM.
2. **Push Revocation + Transactional Outbox + Hydration**:
   - Khi logout, khóa tài khoản hoặc đổi mật khẩu, `AccountService` ghi `SessionRevokedEvent` / `AccountDisabledEvent` vào **Transactional Outbox** (`NpOn.Saga`) trong cùng ACID transaction, rồi phát qua Redis/Dragonfly Pub/Sub + durable stream.
   - Edge Gateway giữ L1 revocation cache (`sid`/`jti` $\rightarrow$ expiry), tự hydrate từ Redis khi cold-start Pod hoặc reconnect Pub/Sub.
3. **Claims + `perm_ver` Snapshot & Fail-Closed**:
   - Nhúng roles/scopes + `perm_ver` vào JWT; đồng bộ ngoại lệ quyền qua `PermissionUpdatedEvent` vào Redis/L1 thay cho startup RPC đồng bộ.
   - **Fail-Closed bắt buộc**: Mọi lỗi chữ ký, token hết hạn, token nằm trong revocation cache, hoặc Redis không khả dụng quá ngưỡng an toàn khi L1 miss đều trả ngay `401 Unauthorized` / `403 Forbidden` / `503 Service Unavailable`.

---

## 5. Saga Phân Tán Không Khóa & Observability

- **Lock-Free Saga (`NpOn.Saga` + `NpOn.Saga.*`)**: Optimistic Concurrency Control (`version`), Transactional Outbox (`Partition Key = entity_key`), Transactional Inbox (`pre_version == last_applied_version`), Native `MERGE` (`RETURNING (xmax = 0)`, `OUTPUT $action`), Binary `COPY` (`350,000+ rec/s`), `System.Threading.Channels`, và Delta-Only Audit.
- **Distributed Observability (`NpOn.Observability.Tracker` + `NpOn.TrackerService`)**:
  - W3C `traceparent` + `CorrelationId`, `[LoggerMessage]` zero-allocation, `SensitiveDataMasker` (`"***"`).
  - 3 kênh `BoundedChannel` cô lập (`Error` / `Warning` / `Normal` với `DropOldest` chỉ ở `Normal`) + NDJSON WAL / Kafka DLQ fallback.
  - ClickHouse `ReplacingMergeTree(created_at)` + `BloomFilter` + `mv_system_log_1m_stats` + Kafka 3-topic (`npon.logs.*`) + Prometheus `/metrics` & Exemplars.

---

## 6. Cơ Chế Đóng Gói & Kiểm Chứng Đa Nền Tảng

- **CPM độc lập từng repo**: Mỗi repo sở hữu `Directory.Packages.props` (`ManagePackageVersionsCentrally=true`), `Directory.Build.props`, `Directory.Build.targets`, `NuGet.Config`, và `<Repo>.slnx` cam kết trong Git.
- **Hai chế độ tham chiếu nhất quán**:
  1. **NuGet Feed Mode** (`UseLocalProjectReferences=false`, mặc định): Đóng gói `.nupkg` + `.snupkg` với SemVer bất biến (`3.0.0-local.<timestamp>` ở local hoặc SemVer tag/commit trên GitHub Packages).
  2. **Workspace Inner-Loop Mode** (`UseLocalProjectReferences=true`): Tất cả các tầng (`NpOn.Core.Infras`, `NpOn.Platform`, `NpOn.Net.V3`) đồng loạt chuyển `<PackageReference Include="NpOn.*" />` sang `<ProjectReference>` khi tồn tại repo anh em, tránh lệch đồ thị chuyển tiếp (`NU1105`/`NU1605`).
- **Tooling đa nền tảng**: Chạy đồng nhất trên Linux, macOS, Windows và GitHub Actions CI qua `scripts/pack-feed.sh|.ps1`, `scripts/verify-workspace.sh|.ps1`, và `Makefile` (chuẩn LF cho `.sh` và `.githooks/*`, tương thích PS 5.1 & `pwsh` 7+).

---

## 🇻🇳 Bảng Dịch & Mô Tả Thuật Ngữ (Tiếng Anh → Tiếng Việt → Mô Tả Tiếng Việt)

| Thuật ngữ Tiếng Anh | Dịch sang Tiếng Việt | Mô tả Tiếng Việt |
| :--- | :--- | :--- |
| **Acyclic DAG** | Đồ thị phụ thuộc không chu trình | Mô hình phụ thuộc một chiều 4 tầng (`Core` $\rightarrow$ `Core.Infras` & `Platform` $\rightarrow$ `NpOn.Net.V3`). |
| **Asymmetric JWT (ES256 / RS256)** | JWT chữ ký khóa bất đối xứng | Token ký bằng khóa riêng tại `AccountService` và xác minh công khai tại Gateway không cần chia sẻ bí mật. |
| **Central Package Management (CPM)** | Quản lý gói NuGet tập trung | Quản lý toàn bộ version thư viện trong `Directory.Packages.props`, cấm ghi `Version=` ở `.csproj`. |
| **Code-First gRPC** | gRPC ưu tiên mã nguồn C# | Hợp đồng giao tiếp định nghĩa bằng `[ServiceContract]` và `[DataContract]` với `protobuf-net.Grpc`. |
| **Database-per-Service Ownership** | Quyền sở hữu CSDL độc lập theo dịch vụ | Mỗi microservice tự quản lý schema, migration và câu SQL/CQL nội tại của mình. |
| **Driver Parity** | Tính đối xứng chuẩn mực giữa driver DB | Đảm bảo ScyllaDB/Cassandra (22 kiểu CQL, null-safety) đạt chuẩn tương đương PostgreSQL. |
| **Dynamic IL Emit** | Sinh mã trung gian IL động lúc chạy | Dùng `DynamicMethod` sinh mã ánh xạ native tốc độ cao thay cho Reflection trên hot-path. |
| **Fail-Closed Policy** | Chính sách từ chối an toàn | Từ chối truy cập khi không xác minh được token hoặc mất kết nối kho thu hồi vượt ngưỡng an toàn. |
| **JWKS (JSON Web Key Set)** | Tập khóa công khai JWT | Endpoint `/.well-known/jwks.json` phục vụ xác thực và xoay vòng khóa ký JWT tự động. |
| **Push Revocation** | Thu hồi phiên tức thời dạng đẩy | Phát sự kiện thu hồi qua Outbox + Redis Pub/Sub tới Edge cache thay cho gọi gRPC kiểm tra từng request. |
| **Single-Flight Refresh** | Cơ chế làm mới hợp nhất một luồng | Gộp các yêu cầu làm mới JWKS đồng thời thành một lần gọi duy nhất để tránh dội tải (thundering herd). |
| **Static Stability** | Tính ổn định tĩnh | Khả năng Data-Plane vận hành bình thường ngay cả khi Control-Plane hoặc dịch vụ phát hành gián đoạn ngắn. |
| **Zero-Allocation** | Không cấp phát bộ nhớ rác | Tối ưu hot-path bằng `IObjectPoolStore`, `ArrayPool<T>` và `[LoggerMessage]` để giữ `GC Gen2 = 0`. |
