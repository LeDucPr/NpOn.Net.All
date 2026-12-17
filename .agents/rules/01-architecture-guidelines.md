# Rule 01: V3 4-Repo DAG Architecture & Microservices Guidelines

## 1. Kiến Trúc 4-Repo Acyclic DAG & Quy Tắc Phụ Thuộc Hướng Tâm

Hệ thống `NpOn.Net V3` phân tách thành 4 repository độc lập theo đồ thị phụ thuộc một chiều (**Zero Cycles**, **Zero Reverse Dependencies**):

1. **`NpOn.Core` (5 packages — Pure CLR Kernel)**:
   - `NpOn.Core`, `NpOn.Data.Abstractions`, `NpOn.Data`, `NpOn.Messaging.Abstractions`, `NpOn.Saga`.
   - **Cấm tuyệt đối**: DB/broker drivers, `Microsoft.AspNetCore.App`, `Microsoft.NET.Sdk.Web`.
2. **`NpOn.Core.Infras` (21 packages — Pay-for-Play Providers)**:
   - **13 DataProviders**: `Postgres`, `Redis`, `ClickHouse`, `Cassandra`, `DuckDb`, `ElasticSearch`, `MinIo`, `MongoDb`, `Mssql`, `MySql`, `Neo4j`, `Sqlite`, `YugaByte`.
   - **5 Messaging Providers**: `Kafka`, `RabbitMq`, `ZeroMq`, `Mqtt`, `Nats` — **chỉ phụ thuộc** `NpOn.Core` + `NpOn.Messaging.Abstractions` (tách rời hoàn toàn khỏi `NpOn.Data`).
   - **3 Saga Adapters**: `NpOn.Saga.Postgres`, `NpOn.Saga.ClickHouse`, `NpOn.Saga.RabbitMq`.
   - **Cấm**: `AspNetCore`, `Grpc`, `NpOn.Platform`.
3. **`NpOn.Platform` (4 packages — Cross-Cutting SDK)**:
   - `NpOn.Grpc`, `NpOn.Hosting.AspNetCore` (`CommonProgram`, `HttpEdgeProgram`, `GrpcWorkerProgram`), `NpOn.Security.Jwt`, `NpOn.Observability.Tracker`.
   - Dùng `Microsoft.NET.Sdk` + `<FrameworkReference Include="Microsoft.AspNetCore.App" />` (**cấm** `Microsoft.NET.Sdk.Web`). Chỉ phụ thuộc `NpOn.Core`, **cấm** phụ thuộc `NpOn.Core.Infras` hay hợp đồng nghiệp vụ.
4. **`NpOn.Net.V3` (Edge Gateway, Services, Shared Catalog & Tests)**:
   - **Gateway (`NpOn.SSO`, dùng `HttpEdgeProgram`)**: Thin Edge Gateway. **Cấm tuyệt đối** mọi DB/Redis drivers (`Npgsql`, `Sqlite`, `StackExchange.Redis`, `NpOn.Data*`) và `NpOn.LocalQueryCatalog`. Xác thực cục bộ bằng Asymmetric JWT (`ES256`/`RS256` + JWKS) + Push Revocation (L1 `ITokenRevocationCache` + `IEdgePermissionEvaluator` + RabbitMQ fanout `npon.edge.auth.invalidation` + Cold-Start Snapshot RPC) theo chính sách **Fail-Closed** (`401`/`403`/`503`).
   - **`NpOn.AccountService` (dùng `GrpcWorkerProgram`)**: Quản lý định danh, băm mật khẩu (`PasswordSecurityMode`), phát hành JWKS `/.well-known/jwks.json`, phát Outbox event thu hồi phiên, sở hữu Postgres schema + SQLite catalog riêng (`Catalog/account_queries.db` qua `NpOn.LocalQueryCatalog`).
   - **`NpOn.TrackerService` (dùng `GrpcWorkerProgram`)**: Thu thập log phân tán 3 kênh `BoundedChannel`, ClickHouse schema + SQLite catalog riêng (`Catalog/tracker_queries.db` qua `NpOn.LocalQueryCatalog`), Kafka 3-topic (`npon.logs.*`), `/metrics`. **Không** tham chiếu `NpOn.IAccountService`.

---

## 2. Database-per-Service & Local SQLite Query Catalog (`NpOn.LocalQueryCatalog`)

- Mỗi microservice tự sở hữu schema, migration `.sql`, và bộ câu truy vấn parameterized SQL/CQL qua `NpOn.LocalQueryCatalog` (`local_query_catalog`, `local_query_param` nạp vào `FrozenDictionary`).
- **Cấm** hardcode chuỗi SQL trực tiếp trong repository C#, và **cấm** phụ thuộc vào bất kỳ dịch vụ catalog SQL tập trung nào lúc chạy (Static Stability).

---

## 3. Pure Code-First gRPC Dual-Pipeline & `IOptions<T>`

- **Pure Code-First gRPC (`protobuf-net.Grpc`)**: Mọi S2S RPC dùng `[ServiceContract]`, `[OperationContract]`, `[ProtoContract]`, `[ProtoMember(N)]`. Cấm duy trì schema RPC rời khỏi mã C#; 100% DTO là property-based `record` có parameterless constructor.
- **Dual-Pipeline**: Edge Gateway mở song song HTTP/1.1 JSON và HTTP/2 gRPC (`30 MB` / `60s` limit); Microservices dùng `GrpcWorkerProgram` (`WebApplication.CreateSlimBuilder(args)` với `ValidateScopes = true` và `ValidateOnBuild = true`).
- **Clean `IOptions<T>` DI**: Mọi cấu hình SDK/Provider gắn `services.AddOptions<TOptions>().BindConfiguration(section).ValidateDataAnnotations().ValidateOnStart()`. Cấm dùng biến tĩnh cấu hình toàn cục.
- **Connection Throttling**: Mọi kết nối CSDL qua Unified UDAL phải đi qua `IDbFactoryWrapper` / `INpOnDbFactoryRegistry` được bảo vệ bằng `SemaphoreSlim` chống Connection Pool Starvation.

---

## 🇻🇳 Bảng Dịch & Mô Tả Thuật Ngữ (Tiếng Anh → Tiếng Việt → Mô Tả Tiếng Việt)

| Thuật ngữ Tiếng Anh | Dịch sang Tiếng Việt | Mô tả Tiếng Việt |
| :--- | :--- | :--- |
| **Bounded Context** | Ngữ cảnh giới hạn nghiệp vụ | Ranh giới cô lập dữ liệu, schema và hợp đồng của từng microservice độc lập. |
| **Database-per-Service** | Cơ sở dữ liệu riêng theo dịch vụ | Mỗi dịch vụ tự quản lý DDL, migration và catalog SQLite riêng, không dùng kho SQL tập trung. |
| **Fail-Closed Policy** | Chính sách từ chối an toàn khi lỗi | Trả về `401`/`503` ngay khi token bị thu hồi hoặc kho L1 chưa hydrate/quá hạn an toàn. |
| **Inward Dependency Rule** | Quy tắc phụ thuộc hướng tâm | Tầng ngoài phụ thuộc vào lõi trừu tượng (`NpOn.Core`), không cho phép phụ thuộc ngược hoặc chéo tầng. |
| **Static Stability** | Tính ổn định tĩnh | Khả năng Gateway/Service tiếp tục vận hành bình thường khi control-plane hoặc dịch vụ phụ gián đoạn ngắn. |
