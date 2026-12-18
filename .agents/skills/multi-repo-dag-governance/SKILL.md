---
name: multi-repo-dag-governance
description: "Quản trị kiến trúc 4-Repo Acyclic DAG trong NpOn.Net V3 (NpOn.Core -> NpOn.Core.Infras & NpOn.Platform -> NpOn.Net.V3): phân bổ package, quy tắc tách biệt Core/Infras/Platform, cấm Sdk.Web trên thư viện, cấm ghép Messaging vào Data, và kiểm định DAG đa nền tảng."
---

# Kỹ Năng Quản Trị Kiến Trúc 4-Repo Acyclic DAG (`Multi-Repo DAG Governance Skill`)

Kỹ năng này quy định ranh giới cứng và quy tắc phụ thuộc một chiều (**Acyclic DAG** — *Đồ thị phụ thuộc có hướng không chu trình*) giữa 4 repository độc lập của hệ sinh thái **NpOn.Net V3**.

---

## 1. Cấu Trúc 4-Repository Acyclic DAG

```text
                    ┌───────────────────────────────────┐
                    │       NpOn.Core (5 packages)      │
                    └─────────────────┬─────────────────┘
                                      ▲
                 ┌────────────────────┴────────────────────┐
                 │                                         │
┌────────────────┴──────────────────┐    ┌─────────────────┴─────────────────┐
│   NpOn.Core.Infras (21 packages)  │    │     NpOn.Platform (6 packages)    │
│  13 DataProviders + 5 Messaging   │    │  Grpc, Hosting.AspNetCore,        │
│  + 3 Saga Concrete Adapters       │    │  Security.Jwt, Security.Grpc,     │
│  (Atomic Lua Redis, POSIX Saga)   │    │  Security.EdgeSync, Observability │
└────────────────▲──────────────────┘    └─────────────────▲─────────────────┘
                 │   (Platform KHÔNG phụ thuộc Infras)     │
                 └────────────────────┬────────────────────┘
                                      │
                    ┌─────────────────┴─────────────────┐
                    │    NpOn.Net.V3 (Services/Apps)    │
                    │  NpOn.SSO, Account, Tracker,      │
                    │  Shared (EdgeAuth.RabbitMq), Tests│
                    └───────────────────────────────────┘
```

### 1.1 Quy Ước Từng Repository
1. **`NpOn.Core` (5 packages)**:
   - `NpOn.Core`, `NpOn.Data.Abstractions`, `NpOn.Data`, `NpOn.Messaging.Abstractions`, `NpOn.Saga`.
   - **Ràng buộc tuyệt đối**: Pure .NET CLR kernel. **Zero** DB/broker SDKs, **zero** `Microsoft.AspNetCore.App`, **zero** `Microsoft.NET.Sdk.Web`.
   - Cổng telemetry trung lập (`ISagaTelemetryObserver`, `SagaTelemetryEvent`, `ESagaTelemetryStage`) đặt tại `NpOn.Core` kèm `[assembly: TypeForwardedTo(...)]` trong `NpOn.Saga` để `NpOn.Observability.Tracker` không kéo chuyển tiếp `NpOn.Saga`/`NpOn.Data`.
   - Không tích lũy thêm enum đặc thù provider DB mới vào `NpOn.Core` (`ERedisCommand` giữ tương thích 3.0.x và định hướng di trú sang `NpOn.Data.Redis` ở v4).
2. **`NpOn.Core.Infras` (21 packages)**:
   - **13 DataProviders**: Primary (`Postgres`, `Redis` với Lua script nguyên tử & `IRedisAtomicOperations`, `ClickHouse`, `Cassandra`) + Specialized (`DuckDb`, `ElasticSearch`, `MinIo`, `MongoDb`, `Mssql`, `MySql`, `Neo4j`, `Sqlite`, `YugaByte`).
   - **5 Messaging Providers**: `Kafka`, `RabbitMq`, `ZeroMq`, `Mqtt`, `Nats`.
   - **3 Saga Concrete Adapters**: `NpOn.Saga.Postgres` (đường dẫn migration chuẩn POSIX `Migrations/V001__saga_core.sql` kèm `<EmbeddedResource>` dự phòng), `NpOn.Saga.ClickHouse`, `NpOn.Saga.RabbitMq`.
   - **Ràng buộc tuyệt đối**: Chỉ phụ thuộc `NpOn.Core`. **Không** phụ thuộc `NpOn.Platform` hoặc `Microsoft.AspNetCore.App`. Các gói Messaging (`Kafka`, `RabbitMq`, `ZeroMq`, `Mqtt`, `Nats`) chỉ phụ thuộc `NpOn.Core` + `NpOn.Messaging.Abstractions` — **không** kéo `NpOn.Data` hay `NpOn.Data.Abstractions`.
3. **`NpOn.Platform` (6 packages)**:
   - `NpOn.Grpc`: Code-First `protobuf-net.Grpc`, S2S Auth (`GrpcServerAuthMiddleware`, `InterServiceOnlyAttribute`, `GrpcAuthHttpContextKeys`, fail-closed `InterServiceHttpDelegatingHandler`), `ResilientGrpcInterceptor`. Chỉ phụ thuộc `NpOn.Core` (**zero** `NpOn.Data*`).
   - `NpOn.Hosting.AspNetCore`: `CommonProgram`, `HttpEdgeProgram`, `GrpcWorkerProgram`, `CommonController`, và chuẩn `IHealthCheck`-bridged readiness (`NpOnReadinessHealthCheck` chạy song song có timeout + ẩn chi tiết lỗi). **Zero** `NpOn.Data*`.
   - `NpOn.Security.Jwt`: Xác thực JWKS bất đối xứng thuần, `ITokenRevocationCache`, `IEdgePermissionEvaluator` (push-overlay $O(1)$ `ConcurrentDictionary`), `[PermissionController("logical.code")]`, `TokenValidationMiddleware`, `PermissionValidationMiddleware`. Chỉ phụ thuộc `NpOn.Core` + `protobuf-net` (**zero** `NpOn.Grpc`).
   - `NpOn.Security.Grpc`: `GrpcPermissionAuthorizationInterceptor`, `AddNpOnGrpcAuthorization`, `UseExternalGrpcHeaderExtensions` (phụ thuộc `NpOn.Grpc` + `NpOn.Security.Jwt`).
   - `NpOn.Security.EdgeSync`: `EdgeAuthSyncHostedService` (`BackgroundService`), `PermissionCatalogSyncService`, cùng các port `IEdgeAuthSnapshotClient` / `IEdgeAuthInvalidationTransport` / `IPermissionCatalogSyncTransport` (phụ thuộc `NpOn.Security.Jwt`, **zero** `NpOn.Grpc`).
   - `NpOn.Observability.Tracker`: W3C `traceparent`, `SensitiveDataMasker`, 3 kênh `BoundedChannel`, NDJSON WAL fallback. Chỉ phụ thuộc `NpOn.Core` + `NpOn.Grpc` (**zero** `NpOn.Saga`, **zero** `NpOn.Data*`).
   - **Ràng buộc tuyệt đối**: Toàn bộ 6 package chỉ phụ thuộc `NpOn.Core` (tuyệt đối **không** phụ thuộc `NpOn.Core.Infras`, **không** kéo trực tiếp hay chuyển tiếp `NpOn.Data*`, **không** phụ thuộc `NpOn.Net.V3`). Bắt buộc dùng `<Project Sdk="Microsoft.NET.Sdk">` + `<FrameworkReference Include="Microsoft.AspNetCore.App" />` (**cấm** `Microsoft.NET.Sdk.Web`).
4. **`NpOn.Net.V3` (Gateways, Microservices, Shared Adapters/Contracts, Tests)**:
   - `NpOn.SSO` (Thin Edge Gateway — **zero** DB drivers và **zero** `NpOn.Data*` cả trực tiếp lẫn chuyển tiếp trong `project.assets.json` / assembly closure; dùng `NpOn.Security.Jwt` + `NpOn.Security.Grpc` + `NpOn.Security.EdgeSync` + `NpOn.EdgeAuth.RabbitMq`).
   - `NpOn.EdgeAuth.RabbitMq` (`src/Shared/NpOn.EdgeAuth.RabbitMq`): adapter RabbitMQ fanout dùng chung duy nhất giữa `NpOn.SSO` và `NpOn.AccountService` (**zero** DB drivers, **cấm** tham chiếu từ `TrackerService`).
   - `AccountService` + 5 shared contracts; `TrackerService` + 6 shared contracts (chỉ dùng `NpOn.Grpc` + `[InterServiceOnly]`, **zero** coupling tới `AccountService` / `NpOn.Security.Jwt` / RabbitMQ / `EdgeSecurity:*`).
   - Test suites: `NpOn.Architecture.Tests`, `NpOn.Integration.Tests`, `NpOn.OmsDapper`.

---

## 2. Quy Tắc Chống Chu Trình & Phát Hiện Rò Rỉ Ranh Giới

- **Chiều phụ thuộc duy nhất**: `NpOn.Net.V3` $\rightarrow$ (`NpOn.Core.Infras`, `NpOn.Platform`) $\rightarrow$ `NpOn.Core`.
- **Cấm tuyệt đối**:
  - `NpOn.Core` tham chiếu bất kỳ package nào từ `Core.Infras`, `Platform`, hoặc `Net.V3`.
  - `NpOn.Platform` tham chiếu bất kỳ concrete driver DB/broker nào trong `NpOn.Core.Infras`, tham chiếu `NpOn.Data*` / `NpOn.Saga`, hoặc hợp đồng nghiệp vụ trong `NpOn.Net.V3`.
  - `NpOn.SSO` kéo trực tiếp hoặc **chuyển tiếp** (`project.assets.json`) `NpOn.Data` hay bất kỳ DB driver nào.
  - `NpOn.TrackerService` tham chiếu `NpOn.IAccountService`, `NpOn.Security.Jwt`, `NpOn.Messaging.RabbitMq`, `NpOn.EdgeAuth.RabbitMq`, hoặc cấu hình `EdgeSecurity:*` (phá vỡ **Static Stability**).
  - Messaging package kéo `NpOn.Data` vào đồ thị phụ thuộc (giữ nguyên tính tách rời giữa tầng truyền thông và tầng dữ liệu).
  - Bất kỳ library project nào (trừ executable host trong `NpOn.Net.V3`) khai báo `Microsoft.NET.Sdk.Web`.

### 2.1 Lệnh Kiểm Tra Ranh Giới Đa Nền Tảng

```bash
# POSIX Bash: Kiểm tra Sdk.Web trong thư viện, Messaging không kéo NpOn.Data, Platform & SSO zero NpOn.Data chuyển tiếp
grep -rn "Microsoft.NET.Sdk.Web" NpOn.Core/ NpOn.Core.Infras/ NpOn.Platform/ || echo "OK: No Sdk.Web in libraries"
grep -rn "NpOn.Data" NpOn.Core.Infras/src/Messaging/ NpOn.Platform/src/ || echo "OK: Messaging & Platform decoupled from NpOn.Data"
grep -n '"NpOn.Data' NpOn.Net.V3/src/Gateways/NpOn.SSO/obj/project.assets.json || echo "OK: Zero transitive NpOn.Data in NpOn.SSO"
```

```powershell
# PowerShell (PS 5.1 & pwsh 7+)
Get-ChildItem -Path NpOn.Core, NpOn.Core.Infras, NpOn.Platform -Recurse -Filter "*.csproj" |
    Select-String -Pattern "Microsoft\.NET\.Sdk\.Web"
Get-ChildItem -Path NpOn.Core.Infras/src/Messaging, NpOn.Platform/src -Recurse -Filter "*.csproj" |
    Select-String -Pattern "NpOn\.Data"
Select-String -Path "NpOn.Net.V3/src/Gateways/NpOn.SSO/obj/project.assets.json" -Pattern '"NpOn\.Data'
```

---

## 3. Quy Trình Đưa Package Mới Vào DAG

1. **Xác định đúng tầng repo**:
   - Interface trừu tượng / primitive zero-allocation? $\rightarrow$ `NpOn.Core`.
   - Driver kết nối DB/Broker cụ thể hoặc Saga storage adapter? $\rightarrow$ `NpOn.Core.Infras`.
   - Middleware ASP.NET Core / Hosting / Security / Telemetry? $\rightarrow$ `NpOn.Platform`.
   - Endpoint / Service nghiệp vụ? $\rightarrow$ `NpOn.Net.V3`.
2. **Bảo đảm tính độc lập từng repo**: Mỗi repo phải restore, build, test và pack độc lập bằng file `<Repo>.slnx`, `Directory.Packages.props`, `Directory.Build.props`, `Directory.Build.targets` và `NuGet.Config` riêng.
3. **Kiểm chứng toàn bộ DAG** sau thay đổi bằng `./scripts/verify-workspace.sh` (hoặc `./scripts/verify-workspace.ps1`).

---

## 🇻🇳 Bảng Dịch & Mô Tả Thuật Ngữ (Tiếng Anh → Tiếng Việt → Mô Tả Tiếng Việt)

| Thuật ngữ Tiếng Anh | Dịch sang Tiếng Việt | Mô tả Tiếng Việt |
| :--- | :--- | :--- |
| **Acyclic DAG** | Đồ thị phụ thuộc không chu trình | Cấu trúc phụ thuộc một chiều giữa 4 repo, bảo đảm không có vòng lặp build hay tham chiếu ngược. |
| **Blast-Radius Isolation** | Cô lập bán kính ảnh hưởng | Tách riêng `Core`, `Core.Infras` và `Platform` để thay đổi một driver không làm phát hành lại toàn bộ lõi. |
| **Messaging Decoupling** | Tách rời tầng truyền thông khỏi dữ liệu | Bảo đảm `Kafka`/`RabbitMq`/`ZeroMq`/`Mqtt`/`Nats` không kéo theo `NpOn.Data`. |
| **Pay-for-Play Packaging** | Đóng gói dùng đến đâu nạp đến đó | Tách từng DataProvider và Messaging Provider thành NuGet package riêng lẻ, không kéo driver dư thừa. |
| **Pure CLR Kernel** | Nhân thuần .NET CLR | Tầng `NpOn.Core` không chứa tham chiếu `AspNetCore` hay driver bên ngoài. |
| **SDK Bloat** | Phình to SDK Web trong thư viện | Lỗi khai báo `Microsoft.NET.Sdk.Web` trên class library làm kéo thừa runtime web không cần thiết. |
| **Standalone Repo Integrity** | Tính tự chủ của từng kho mã | Mỗi repository tự chứa đủ cấu hình MSBuild/CPM/NuGet để chạy CI độc lập khi checkout riêng lẻ. |
| **Transitive Assembly Isolation** | Cô lập phụ thuộc chuyển tiếp | Xác minh `project.assets.json` và closure assembly của `NpOn.Platform` / `NpOn.SSO` hoàn toàn không chứa `NpOn.Data*`. |
| **`TypeForwardedTo` Compatibility** | Chuyển tiếp kiểu tương thích nhị phân | Chuyển port thuần CLR (`ISagaTelemetryObserver`) lên `NpOn.Core` mà không phá vỡ tương thích nhị phân 3.0.0 của `NpOn.Saga`. |
