# NpOn.Net V3: Từ Điển Thuật Ngữ Kiến Trúc, Bảo Mật & Hạ Tầng (`GLOSSARY.md`)

> **Tài liệu tra cứu song hành cùng [AGENTS.md](AGENTS.md) và [.agents/ARCHITECTURE.md](.agents/ARCHITECTURE.md)**  
> Tổng hợp toàn bộ thuật ngữ kỹ thuật, quy ước đặt tên **4-Repo Acyclic DAG**, giao tiếp **Pure Code-First gRPC**, **Database-per-Service Ownership**, **Stateless Edge Auth (JWKS + Push Revocation)**, tối ưu hiệu năng **.NET 10**, giao dịch phân tán `NpOn.Saga` và DevOps đa nền tảng trong hệ sinh thái **NpOn.Net V3** — kèm bảng đối chiếu **Tiếng Anh → Tiếng Việt → Mô tả Tiếng Việt** ở cuối tài liệu.

---

## 📑 Mục Lục Nhanh

1. [Bản Đồ Kiến Trúc V3 Tham Chiếu](#1-bản-đồ-kiến-trúc-v3-tham-chiếu)
2. [Nhóm 1: Kiến Trúc 4-Repo Acyclic DAG & Quy Ước Đặt Tên V3](#2-nhóm-1-kiến-trúc-4-repo-acyclic-dag--quy-ước-đặt-tên-v3)
3. [Nhóm 2: Giao Tiếp Liên Dịch Vụ (Pure Code-First gRPC), Mạng & Chịu Lỗi](#3-nhóm-2-giao-tiếp-liên-dịch-vụ-pure-code-first-grpc-mạng--chịu-lỗi)
4. [Nhóm 3: Stateless Edge Auth (JWKS + Push Revocation), Zero-Trust & Service Mesh](#4-nhóm-3-stateless-edge-auth-jwks--push-revocation-zero-trust--service-mesh)
5. [Nhóm 4: Database-per-Service, Unified UDAL & Dynamic IL Emit](#5-nhóm-4-database-per-service-unified-udal--dynamic-il-emit)
6. [Nhóm 5: Giao Dịch Phân Tán (`NpOn.Saga`), Messaging & Hệ Sinh Thái Database](#6-nhóm-5-giao-dịch-phân-tán-nponsaga-messaging--hệ-sinh-thái-database)
7. [Nhóm 6: Build Đa Nền Tảng, NuGet Feed, CI/CD & Observability](#7-nhóm-6-build-đa-nền-tảng-nuget-feed-cicd--observability)
8. [Bảng Tra Cứu Nhanh Chữ Viết Tắt (A–Z)](#8-bảng-tra-cứu-nhanh-chữ-viết-tắt-az)
9. [Phụ Lục Cuối File: Bảng Đối Chiếu Thuật Ngữ Song Ngữ](#9-phụ-lục-cuối-file-bảng-đối-chiếu-thuật-ngữ-song-bữ)

---

## 1. Bản Đồ Kiến Trúc V3 Tham Chiếu

```text
                       [ Web / Mobile / AIoT Clients ]
                                      │
                                      ▼  (North-South: HTTPS / Public gRPC)
   ┌──────────────────────────────────────────────────────────────────────┐
   │    Envoy v1.33 Edge Gateway (:10000 Public | :15021 /healthz/ready)  │
   │    local_ratelimit, local_reply_config (503/504/429 JSON), /v1/*     │
   └───────────┬─────────────────────┬──────────────────────┬─────────────┘
               │ /v1/*, /api/v1/*    │ /.well-known/jwks    │ /Controllers.NpOn.SSO.*
               ▼                     ▼                      ▼
        ┌─────────────┐       ┌──────────────┐       ┌──────────────┐
        │  NpOn.SSO   │       │AccountService│       │ NpOn.SSO gRPC│
        │HttpEdgeProg.│       │ mTLS (:15443)│       │ mTLS (:15443)│
        └──────┬──────┘       └──────────────┘       └──────────────┘
               │
  (Code-First gRPC HTTP/2 SPIFFE mTLS via *-headless + STRICT_DNS)
               ▼
   ┌──────────────────────────────────────────────────────────────────────┐
   │        Microservices Layer (GrpcWorkerProgram - Strict Mode)         │
   │     NpOn.AccountService (:40004)  |  NpOn.TrackerService (:40003)    │
   │   (Own Postgres + JWKS + Outbox)  | (Own ClickHouse + 3-Queue +/metrics)
   └─────────────────────────────────┬────────────────────────────────────┘
                                     │
                                     ▼
   ┌──────────────────────────────────────────────────────────────────────┐
   │      Unified UDAL + SemaphoreSlim + Dynamic IL Emit + ObjectPool     │
   └──────────────────────────────────────────────────────────────────────┘
```

---

## 2. Nhóm 1: Kiến Trúc 4-Repo Acyclic DAG & Quy Ước Đặt Tên V3

*   **4-Repo Acyclic DAG** (*Đồ thị phụ thuộc không chu trình 4 kho mã*): Cấu trúc phân tách một chiều gồm `NpOn.Core` (5 packages) $\rightarrow$ `NpOn.Core.Infras` (21 packages) & `NpOn.Platform` (6 packages) $\rightarrow$ `NpOn.Net.V3` (Gateways, Shared V3 Adapters, Microservices, Contracts, Tests).
*   **`NpOn.Core`** (*Kho lõi thuần CLR*): Chứa `NpOn.Core` (gồm cổng `ISagaTelemetryObserver` thuần CLR), `NpOn.Data.Abstractions`, `NpOn.Data`, `NpOn.Messaging.Abstractions`, `NpOn.Saga`. Không chứa driver DB/broker, không tham chiếu `Microsoft.AspNetCore.App`, không dùng `Sdk.Web`.
*   **`NpOn.Core.Infras`** (*Kho bộ chuyển đổi hạ tầng*): Chỉ phụ thuộc `NpOn.Core`. Gồm **13 DataProviders** (`Postgres`, `Redis` với Lua script nguyên tử & `IRedisAtomicOperations`, `ClickHouse`, `Cassandra`, `DuckDb`, `ElasticSearch`, `MinIo`, `MongoDb`, `Mssql`, `MySql`, `Neo4j`, `Sqlite`, `YugaByte`), **5 Messaging Providers** (`Kafka`, `RabbitMq`, `ZeroMq`, `Mqtt`, `Nats` — tách khỏi `NpOn.Data`), và **3 Saga Concrete Adapters** (`NpOn.Saga.Postgres` chuẩn POSIX + embedded fallback, `NpOn.Saga.ClickHouse`, `NpOn.Saga.RabbitMq`).
*   **`NpOn.Platform`** (*Kho nền tảng dịch vụ ASP.NET Core*): Chỉ phụ thuộc `NpOn.Core` (không phụ thuộc `NpOn.Core.Infras` hay `NpOn.Data*`/`NpOn.Saga`). Gồm 6 gói: `NpOn.Grpc`, `NpOn.Hosting.AspNetCore`, `NpOn.Security.Jwt`, `NpOn.Security.Grpc`, `NpOn.Security.EdgeSync`, `NpOn.Observability.Tracker`. Dùng `Microsoft.NET.Sdk` + `<FrameworkReference Include="Microsoft.AspNetCore.App" />`.
*   **`NpOn.Net.V3`** (*Kho ứng dụng & dịch vụ nghiệp vụ*): Chứa Gateway/BFF (`NpOn.SSO`, zero direct/transitive `NpOn.Data*`), Shared V3 Adapter (`NpOn.EdgeAuth.RabbitMq` dùng chung giữa `NpOn.SSO` & `AccountService`), Microservices (`Account`, `Tracker` hoàn toàn độc lập với `AccountService`/RabbitMQ), Shared Service Contracts (5 contracts Account gồm `AccountPermissionCodes`, 6 contracts Tracker), và Test/Benchmark suites (`NpOn.Architecture.Tests`, `NpOn.Integration.Tests`, `NpOn.OmsDapper`).
*   **`HttpEdgeProgram` & `GrpcWorkerProgram`** (*Lớp nền Host Biên & Worker gRPC*): Hai lớp nền trong `NpOn.Hosting.AspNetCore`. `HttpEdgeProgram` phục vụ Gateway/BFF (MVC, CORS, Rate Limiter, ForwardedHeaders, JWT); `GrpcWorkerProgram` tối giản cho các microservice gRPC thuần nội bộ.
*   **Thin Edge Gateway & BFF (Backend for Frontend)** (*Cổng biên mỏng & Dịch vụ trung gian theo miền*): Tách lớp rìa (YARP/Envoy/APISIX) khỏi từng BFF miền nghiệp vụ, loại bỏ anti-pattern Monolithic Gateway.
*   **Ports & Adapters / StorageAdapter** (*Cổng trừu tượng & Bộ chuyển đổi*): Tách logic nghiệp vụ khỏi triển khai gRPC/DB/Broker cụ thể, gắn kết duy nhất tại **Composition Root** (`Program.cs`).
*   **`Command` / `ReadModel`** (*Mô hình lệnh ghi / Mô hình dữ liệu đọc*): Tách biệt đầu vào thực thi (`*ServiceCommand`) và đầu ra chỉ đọc (`*ServiceReadModel`) theo tư duy CQRS.

---

## 3. Nhóm 2: Giao Tiếp Liên Dịch Vụ (Pure Code-First gRPC), Mạng & Chịu Lỗi

*   **Pure Code-First gRPC (`protobuf-net.Grpc`)** (*gRPC ưu tiên mã nguồn C# thuần túy*): Hợp đồng S2S định nghĩa trực tiếp qua `[ServiceContract]`, `[OperationContract]` (`ValueTask<T>`/`Task<T>`), `[DataContract]`, `[DataMember(Order = N)]`. Không dùng file `.proto` thủ công.
*   **3-Step Expand-and-Contract Guard (`GrpcOperationVersionAttribute` & `GrpcContractVersionTelemetryInterceptor`)**: Quy trình nâng cấp hợp đồng an toàn gồm **Expand** (gắn `[GrpcOperationVersion]` song song `v1`/`v2`), **Migrate** (đếm `npon_grpc_operation_calls_total` + cảnh báo `DeprecatedGrpcOperationReceivingTraffic` + header `x-grpc-deprecated-operation`/`x-grpc-sunset-replacement`), và **Contract** (chỉ xóa `v1` khi traffic bằng 0), kết hợp `grpc-contract-snapshot.json` & `GrpcExpandAndContractGuardTests` khóa bất biến `[DataMember(Order = N)]`.
*   **Dual-Pipeline gRPC & Versioned Routing (`RestApiPathPrefixes`)**: `NpOn.SSO` mở song song REST JSON (`/v1/...`, `/api/v1/...`, `/api/...`) và Binary HTTP/2 gRPC; `InterServiceAuthOptions.RestApiPathPrefixes` (`["/api", "/v1", "/v2", "/v3"]`) cùng `GrpcServerAuthMiddleware` pass-through `404` cho route HTTP không khớp trên mixed host mà vẫn giữ `application/grpc` 100% Fail-Closed `401`.
*   **`h2c` (HTTP/2 Cleartext)** (*HTTP/2 không mã hóa nội bộ*): Kênh chạy trên `127.0.0.1` bên trong Pod khi Envoy Sidecar đã đảm nhận mTLS 1.3.
*   **Envoy `v1.33` Edge Gateway (`envoy.edge.yaml`) & Hardened L7 Service Mesh**: Edge cổng `:10000` (cùng `:15021/healthz/ready`) dùng `local_ratelimit`, `local_reply_config` JSON (`503` kèm `Retry-After: 5`, `504`, `429`), catch-all `404`; mọi sidecar/edge cluster cấu hình `connect_timeout`, `circuit_breakers`, `outlier_detection`, HTTP/2 `connection_keepalive` (`30s`/`10s`), và K8s Headless Services (`*-headless`, `clusterIP: None` + `STRICT_DNS` + `ROUND_ROBIN`) trên cả `overlays/envoy-mesh` lẫn `overlays/prod-envoy-mesh`.
*   **Payload Limit (`30 MB`) & Deadline (`60s`)**: Giới hạn chuẩn `MaxReceiveMessageSize = 31,457,280` bytes và timeout `60s` trên Kestrel, gRPC interceptor và Envoy.
*   **Circuit Breaker, Exponential Backoff & Retry Storm**: Ngắt mạch khi dịch vụ đích lỗi liên tiếp và giãn cách thử lại để tránh bão retry làm sụp đổ dây chuyền (Cascading Failure).
*   **Backpressure** (*Điều tiết áp lực ngược*): Dùng `SemaphoreSlim` và `BoundedChannel` để hãm tải đầu vào khi tầng dưới đầy.

---

## 4. Nhóm 3: Stateless Edge Auth (JWKS + Push Revocation), Zero-Trust & Service Mesh

*   **Asymmetric JWT (`ES256` / `RS256`)** (*JWT chữ ký khóa bất đối xứng*): `AccountService` ký access token ngắn hạn (`5–15 phút`) bằng khóa riêng; Edge Gateway/BFF xác minh cục bộ bằng khóa công khai — không dùng khóa bí mật đối xứng chung.
*   **JWKS (`/.well-known/jwks.json`) & Key Overlap** (*Tập khóa công khai & Thời gian chồng khóa*): Cơ chế công bố khóa công khai hỗ trợ xoay vòng `kid` với thời gian chồng lấp $\ge 2\times$ max access-token TTL.
*   **Single-Flight JWKS Refresh & Last-Known-Good** (*Làm mới hợp nhất một luồng & Lưu khóa hợp lệ gần nhất*): Gộp mọi yêu cầu làm mới đồng thời khi gặp `kid` lạ để chống thundering herd lên `AccountService`, đồng thời giữ bộ khóa hợp lệ cuối cùng trong RAM để bảo toàn Static Stability.
*   **Push Revocation + Outbox + Cold-Start Hydration** (*Thu hồi tức thời dạng đẩy*): `AccountService` ghi `SessionRevokedEvent` / `AccountDisabledEvent` vào Transactional Outbox cùng transaction DB, đẩy qua Redis Pub/Sub tới L1 cache tại Edge, kèm Redis hydration khi Pod mới khởi động hoặc reconnect — loại bỏ hoàn toàn gRPC đồng bộ mỗi request.
*   **Policy-Versioned Permission Snapshot (`perm_ver`)**: Nhúng claims + `perm_ver` vào JWT và đồng bộ `PermissionUpdatedEvent` qua Redis/L1, loại bỏ startup RPC sync race.
*   **Fail-Closed Policy** (*Chính sách từ chối an toàn*): Từ chối ngay (`401`/`403`/`503`) khi token sai, đã thu hồi, hoặc Redis mất kết nối vượt ngưỡng an toàn trong trạng thái L1 miss.
*   **Zero-Trust, Defense-in-Depth & Envoy mTLS / SPIFFE / XFCC (`SANITIZE_SET`)**: Xác thực hai chiều liên dịch vụ, làm sạch header XFCC giả từ ngoài, đối chiếu whitelist `EInterServiceIdentity`, và kiểm tra `RawRemoteIp` chống XFF Spoofing.
*   **Argon2id / PBKDF2 & `CryptographicOperations.FixedTimeEquals`**: Băm mật khẩu chậm kèm salt ngẫu nhiên và so sánh chuỗi bí mật theo thời gian hằng số để chống Timing Attack (CWE-208).

---

## 5. Nhóm 4: Database-per-Service, Unified UDAL & Dynamic IL Emit

*   **Database-per-Service Ownership** (*Quyền sở hữu CSDL độc lập theo dịch vụ*): Mỗi microservice tự sở hữu schema, migration cục bộ và parameterized SQL/CQL (`NpOnDbExecuteCommand`); loại bỏ catalog SQL trung tâm runtime trên đường nóng.
*   **Static Stability (Control-Plane vs Data-Plane Isolation)** (*Ổn định tĩnh — Cô lập mặt phẳng điều khiển và dữ liệu*): Cấu hình localization/formula tùy chọn không được nằm trên hot-path của Auth hay Telemetry.
*   **Unified UDAL & `INpOnDbFactoryRegistry`**: Tầng truy cập dữ liệu hợp nhất điều tiết kết nối bằng `SemaphoreSlim` (chống Connection Pool Starvation, kết hợp PgBouncer).
*   **Dynamic IL Emit (`DynamicMethod`) & IL Evaluation Stack**: Sinh mã IL runtime tốc độ native (`> 200,000 ops/sec`), cache delegate vĩnh viễn trong `WrapperCacheStore`, tuyệt đối không thay bằng Reflection trên hot-path.
*   **Zero-Allocation (`IObjectPoolStore` + `ArrayPool<object?>.Shared`)**: Tái sử dụng wrapper và buffer phẳng, đạt **GC Gen2 = 0** trên bài test 10,000 iterations.
*   **`NpOnTypeConverter` & Driver Parity (22 kiểu CQL)**: Đối xứng 100% tính năng, null-safety (`row.IsNull(c)` chống Tombstone `NullReferenceException`), `PrimaryKeyCache`, và benchmark giữa `NpOn.Data.Postgres` và `NpOn.Data.Cassandra`.
*   **3-Way Benchmark (`NpOn.OmsDapper`)**: So sánh đối chuẩn xoay vòng giữa `Unified UDAL` vs `Dapper` vs `EF Core (AsNoTracking)`.

---

## 6. Nhóm 5: Giao Dịch Phân Tán (`NpOn.Saga`), Messaging & Hệ Sinh Thái Database

*   **Lock-Free Saga Pattern & Eventual Consistency**: Chuỗi giao dịch cục bộ không giữ Distributed Lock, dùng compensating transaction khi thất bại.
*   **Optimistic Concurrency Control (OCC — `version`)**: Kiểm tra `WHERE version = @expected_version`, ném `SagaConcurrencyConflictException` chống Lost Update.
*   **Transactional Outbox & Inbox (Causality Guard)**: Chống Dual-Write bằng ghi Outbox cùng ACID transaction (`Partition Key = entity_key`) và kiểm tra `pre_version == last_applied_version` tại Inbox.
*   **Native `MERGE` Auditing & Binary Protocol `COPY`**: `RETURNING (xmax = 0)` + `NpgsqlBinaryImporter`, `OUTPUT $action` + `SqlBulkCopy`, `ClickHouseBulkCopy`, `System.Threading.Channels` lock-free batching, và Delta-Only Audit (`NoOp` bỏ qua ghi).
*   **Dead Letter Queue (DLQ) & Poison Message**: Cách ly message lỗi sau tối đa 3 lần retry để không kẹt consumer.
*   **13 DataProviders + 5 Messaging Providers**: PostgreSQL, Dragonfly/Redis, ClickHouse (`ReplacingMergeTree`, `SummingMergeTree`), ScyllaDB/Cassandra, YugabyteDB, DuckDB, ElasticSearch, MinIO, MongoDB, MSSQL, MySQL, Neo4j, SQLite; Kafka/RedPanda, RabbitMQ, ZeroMQ, MQTT, NATS.

---

## 7. Nhóm 6: Build Đa Nền Tảng, NuGet Feed, CI/CD & Observability

*   **Central Package Management (CPM)**: Khai báo mọi phiên bản thư viện tại `Directory.Packages.props` riêng của từng repo (`ManagePackageVersionsCentrally=true`); cấm `Version="..."` trong `.csproj`.
*   **Hybrid NuGet Distribution (`.npon/packages` + GitHub Packages)**: Đóng gói `.nupkg` + `.snupkg` kèm SemVer bất biến, giữ nguyên đồ thị phụ thuộc chuyển tiếp và SourceLink.
*   **`UseLocalProjectReferences=true`**: Cờ MSBuild trong `Directory.Build.targets` của các repo hạ nguồn giúp chuyển đồng bộ toàn bộ `NpOn.*` sang `<ProjectReference>` khi phát triển song song nhiều repo.
*   **Cross-Platform Tooling (`bash` + PS 5.1/7+)**: Script `scripts/pack-feed.sh|.ps1`, `scripts/verify-workspace.sh|.ps1`, `.githooks/pre-push` (LF line endings) và `.gitattributes` chạy chuẩn trên Linux, macOS, Windows và GitHub Actions CI.
*   **Chiseled Container Image & SecurityContext**: Docker image tối giản không shell (`runAsNonRoot`, `readOnlyRootFilesystem`), giữ 2 bản image gần nhất trên GHCR.
*   **Observability (`NpOn.Observability.Tracker`)**: W3C `traceparent`, `CorrelationId`, `[LoggerMessage]` zero-allocation, `SensitiveDataMasker`, 3 kênh `BoundedChannel` + NDJSON WAL fallback, Prometheus `/metrics` & Exemplars, ClickHouse + Grafana.
*   **`IndexerMode` (UUID v7 mặc định) & Strongly-Typed Enums**: Dùng `Guid.CreateVersion7()` tránh phân mảnh B-Tree, và Enum có `[Display(Name = "...")]` tiếng Anh thay cho Magic Numbers.

---

## 8. Bảng Tra Cứu Nhanh Chữ Viết Tắt (A–Z)

| Viết tắt | Tên đầy đủ | Giải thích ngắn gọn |
|---|---|---|
| **AMQP** | Advanced Message Queuing Protocol | Giao thức hàng đợi tin nhắn dùng bởi RabbitMQ. |
| **BFF** | Backend for Frontend | Dịch vụ API trung gian theo miền/client gọi xuống microservices. |
| **CPM** | Central Package Management | Quản lý phiên bản NuGet tập trung qua `Directory.Packages.props`. |
| **CQL** | Cassandra Query Language | Ngôn ngữ truy vấn của ScyllaDB và Apache Cassandra (22 kiểu chuẩn). |
| **CQRS** | Command Query Responsibility Segregation | Tách biệt mô hình lệnh ghi (`Command`) và mô hình đọc (`ReadModel`). |
| **DAG** | Directed Acyclic Graph | Đồ thị phụ thuộc có hướng không chu trình (4 repo V3). |
| **DLQ** | Dead Letter Queue | Hàng đợi cách ly message lỗi sau tối đa 3 lần retry. |
| **GC** | Garbage Collector | Bộ thu gom rác của .NET CLR (`Gen2 = 0` trên hot-path). |
| **gRPC** | gRPC Remote Procedure Call | Giao thức RPC nhị phân HTTP/2 (Code-First `protobuf-net.Grpc`). |
| **h2c** | HTTP/2 Cleartext | HTTP/2 không TLS chạy trên `127.0.0.1` sau Envoy Sidecar. |
| **IL** | Intermediate Language | Mã trung gian .NET sinh bởi `DynamicMethod` trên hot-path. |
| **JWKS** | JSON Web Key Set | Tập khóa công khai (`/.well-known/jwks.json`) xác thực JWT bất đối xứng. |
| **JWT** | JSON Web Token | Token có chữ ký số mang claims định danh và `perm_ver`. |
| **mTLS** | Mutual Transport Layer Security | Bảo mật TLS xác thực chứng chỉ số hai chiều. |
| **OCC** | Optimistic Concurrency Control | Kiểm soát xung đột lạc quan bằng cột `version`. |
| **OLAP** | Online Analytical Processing | Xử lý phân tích dữ liệu lớn trực tuyến (ClickHouse). |
| **RBAC** | Role-Based Access Control | Kiểm soát truy cập theo vai trò và `perm_ver`. |
| **RYOW** | Read-Your-Own-Writes | Bất biến đọc lại được ngay dữ liệu vừa ghi. |
| **S2S** | Server-to-Server | Giao tiếp nội bộ trực tiếp giữa các dịch vụ máy chủ. |
| **SPIFFE / SVID** | Secure Production Identity Framework / Verifiable ID | Chuẩn định danh workload URI (`spiffe://...`) trong chứng chỉ X.509. |
| **UDAL** | Unified Data Access Layer | Tầng truy cập dữ liệu hợp nhất của NpOn.Net. |
| **UUID v7** | Universally Unique Identifier Version 7 | Định danh sắp xếp theo thời gian (`Guid.CreateVersion7()`, RFC 9562). |
| **WAL** | Write-Ahead Log | Nhật ký NDJSON ghi trước trên đĩa làm lớp dự phòng telemetry. |
| **XFCC** | X-Forwarded-Client-Cert | Header Envoy mang danh tính chứng chỉ mTLS đã làm sạch (`SANITIZE_SET`). |

---

## 9. Phụ Lục Cuối File: Bảng Đối Chiếu Thuật Ngữ Song Ngữ

| Thuật ngữ Tiếng Anh | Dịch sang Tiếng Việt | Mô tả Tiếng Việt |
| :--- | :--- | :--- |
| **Acyclic DAG** | Đồ thị phụ thuộc không chu trình | Mô hình phụ thuộc một chiều giữa 4 repo (`NpOn.Core` (5) $\rightarrow$ `Core.Infras` (21) & `Platform` (6) $\rightarrow$ `NpOn.Net.V3`). |
| **Asymmetric JWT (ES256 / RS256)** | JWT chữ ký bất đối xứng | Token ký bằng khóa riêng tại `AccountService` và xác thực bằng khóa công khai JWKS tại Gateway. |
| **Atomic Lua Redis Script** | Kịch bản Lua nguyên tử trên Redis | Thực thi ghi và đặt TTL trong một lệnh `ScriptEvaluateAsync` (`IRedisAtomicOperations`), không để lại key bất tử. |
| **Backpressure** | Điều tiết áp lực ngược | Cơ chế hãm tải bằng `SemaphoreSlim` và `BoundedChannel` để chống sập khi tầng dưới quá tải. |
| **Captive Dependency** | Phụ thuộc bị giam cầm vòng đời | Lỗi DI khi `Singleton` giữ `Scoped` hoặc `IDisposable` `Transient`, bị `ValidateScopes` bắt lúc khởi động. |
| **Central Package Management (CPM)** | Quản lý gói NuGet tập trung | Kiểm soát toàn bộ version thư viện trong `Directory.Packages.props`, cấm ghi `Version=` ở `.csproj`. |
| **Code-First gRPC** | gRPC ưu tiên mã nguồn C# | Hợp đồng giao tiếp định nghĩa bằng `[ServiceContract]` và `[DataContract]` với `protobuf-net.Grpc`. |
| **Connection Pool Starvation** | Cạn kiệt hồ kết nối | Tình trạng thiếu kết nối DB do không trả về pool đúng hạn; phòng tránh bằng `SemaphoreSlim` + `finally`. |
| **Contract Mismatch Fail-Fast** | Cắt lỗi nhanh khi lệch hợp đồng | Chính sách không retry và không đưa vào Saga Outbox khi gặp `StatusCode.Unimplemented` hoặc `ProtoException`. |
| **Database-per-Service Ownership** | Quyền sở hữu CSDL theo dịch vụ | Mỗi microservice tự sở hữu schema, migration và câu SQL/CQL cục bộ của mình. |
| **Driver Parity** | Tính đối xứng giữa các driver DB | Bảo đảm ScyllaDB/Cassandra (`NpOn.Data.Cassandra`) đạt chuẩn 22 kiểu CQL và null-safety như Postgres. |
| **Dynamic IL Emit** | Sinh mã trung gian IL động lúc chạy | Tạo delegate ánh xạ bằng `DynamicMethod` đạt tốc độ native và cache trong `WrapperCacheStore`. |
| **Envoy `v1.33` Edge Gateway** | Cổng biên Envoy phiên bản 1.33 | Cổng Edge (`envoy.edge.yaml`, `:10000`, `:15021`) hỗ trợ `/v1/...`, `/api/v1/...`, `local_ratelimit`, `local_reply_config` JSON (`503` + `Retry-After: 5`, `504`, `429`) và catch-all `404`. |
| **Expand-and-Contract Evolution** | Tiến hóa hợp đồng mở rộng rồi thu gọn | Thêm `[GrpcOperationVersion]` `v2` song song trên server, chờ `npon_grpc_operation_calls_total` `deprecated="true"` về 0 rồi mới gỡ `v1`, kiểm chứng bởi `grpc-contract-snapshot.json` & `GrpcExpandAndContractGuardTests`. |
| **Headless Service (`-headless`)** | Dịch vụ Kubernetes không ClusterIP | Service `clusterIP: None` (`*-headless`) để Envoy `STRICT_DNS` phân giải trực tiếp từng Pod IP cho cân bằng tải L7 và `outlier_detection`. |
| **Outlier Detection & Circuit Breakers** | Phát hiện Pod lỗi & Ngắt mạch Envoy | Cơ chế L7 chủ động loại Pod trả `5xx` liên tiếp (`consecutive_5xx: 3`, `base_ejection_time: 15s`) và giới hạn kết nối/request đồng thời tại Envoy `v1.33`. |
| **Prod Envoy Mesh Overlay** | Lớp phủ Kubernetes Production Envoy Mesh | Overlay `overlays/prod-envoy-mesh` kết hợp `../prod` với sidecar Envoy `v1.33`, `mesh-certs` `optional: false`, `runAsNonRoot` và Ingress qua `envoy-edge-gateway:10000`. |
| **Fail-Closed Policy** | Chính sách từ chối an toàn | Trả ngay `401`/`403`/`503` khi token không hợp lệ hoặc mất kết nối kho thu hồi/JWKS vượt ngưỡng an toàn. |
| **Guard Clauses** | Mệnh đề kiểm tra biên đầu hàm | Kiểm tra điều kiện bất hợp lệ ngay đầu hàm (`ArgumentNullException.ThrowIfNull`) để giữ code phẳng. |
| **Host-Agnostic Permission Code** | Mã quyền logic độc lập với Host | Định danh quyền dùng chung (`AccountPermissionCodes.*`) khớp đồng nhất giữa `NpOn.SSO` và `AccountService`. |
| **Immutable SemVer** | Phiên bản ngữ nghĩa bất biến | Chuẩn đánh số phiên bản không ghi đè (kèm hash `Configuration`), giúp NuGet cache và GitHub Packages tin cậy. |
| **JWKS (JSON Web Key Set)** | Tập khóa công khai xác thực JWT | Endpoint `/.well-known/jwks.json` phục vụ kiểm tra chữ ký và xoay vòng khóa ký JWT không downtime. |
| **Optimistic Concurrency Control (OCC)** | Kiểm soát xung đột lạc quan | Kiểm tra `WHERE version = @expected_version` và `pg_advisory_xact_lock` trong Saga, không dùng Redis distributed lock. |
| **Ports and Adapters** | Kiến trúc Cổng và Bộ chuyển đổi | Tách interface trừu tượng khỏi triển khai kỹ thuật (DB, Broker, gRPC), chỉ ghép nối tại Composition Root. |
| **Push-Overlay Cache ($O(1)$)** | Bộ đệm lớp phủ sự kiện đẩy | Cấu trúc `ConcurrentDictionary` overlay + watermark trong `FailClosedEdgePermissionEvaluator` đạt `GC Gen2 = 0`. |
| **Push Revocation** | Thu hồi phiên tức thời dạng đẩy | Phát sự kiện thu hồi qua Transactional Outbox + RabbitMQ fanout (`NpOn.EdgeAuth.RabbitMq`) tới L1 Edge cache. |
| **Readiness HealthCheck Bridge** | Cầu nối probe sẵn sàng chuẩn .NET | Cầu nối `IReadinessCheck` lên `IHealthCheck` (`NpOnReadinessHealthCheck`) chạy song song, có timeout và ẩn `ex.Message`. |
| **Single-Flight Refresh** | Làm mới hợp nhất một luồng | Gộp nhiều yêu cầu làm mới JWKS đồng thời thành một lần gọi duy nhất kèm cold-start cooldown. |
| **Standalone Per-Repo Restore** | Khôi phục gói độc lập theo từng repo | Chạy `cd <Repo> && dotnet restore` thành công không cần `--configfile ../NuGet.Config` mà vẫn giữ `<packageSourceMapping>`. |
| **Static Stability** | Tính ổn định tĩnh | Khả năng Data-Plane (Edge Auth / Telemetry) tiếp tục vận hành độc lập khi dịch vụ khác gián đoạn tạm thời. |
| **Strongly-Typed Enum** | Kiểu liệt kê định kiểu mạnh | Enum có `[Display(Name = "...")]` bằng tiếng Anh thay thế hoàn toàn cho Magic Numbers. |
| **Transactional Outbox / Inbox** | Hộp thư đi / đến gắn giao dịch | Bảo đảm chống Dual-Write và bảo đảm Idempotency trong luồng sự kiện Saga. |
| **Transitive Assembly Isolation** | Cô lập phụ thuộc chuyển tiếp | Xác minh `project.assets.json` và assembly closure của `NpOn.Platform` / `NpOn.SSO` có 0 tham chiếu `NpOn.Data*`. |
| **Version Decoupling** | Tách bạch phiên bản đầu ra và thượng nguồn | Tách `<Version>` xuất bản repo khỏi 3 biến tiêu thụ `NpOnCoreVersion`, `NpOnCoreInfrasVersion`, `NpOnPlatformVersion`. |
| **Wire-Tag Immutability** | Tính bất biến của chỉ số trường Protobuf | Cấm đánh số lại hoặc tái sử dụng `[DataMember(Order = N)]` để tránh `ProtoException` hoặc đọc sai dữ liệu khi rolling upgrade. |
| **Zero-Allocation** | Không cấp phát bộ nhớ rác | Tối ưu hot-path bằng `IObjectPoolStore`, `ArrayPool<object?>.Shared`, `HasCachedSigningKeys` và `[LoggerMessage]` giữ `GC Gen2 = 0`. |
