---
name: architecture-analysis
description: "Phân tích kiến trúc phân tầng 4-Repo Acyclic DAG trong NpOn.Net V3, ranh giới Gateway vs Microservices, phát hiện rò rỉ Driver DB sang NpOn.SSO, kiểm tra hợp đồng Pure Code-First gRPC (protobuf-net.Grpc) và CPM đa nền tảng."
---

# Kỹ Năng Phân Tích Kiến Trúc NpOn.Net V3 (`Architecture Analysis Skill`)

Khi AI Agent hoặc Developer cần phân tích, đánh giá hoặc tái cấu trúc bất kỳ module nào trong hệ sinh thái **NpOn.Net V3**, hãy tuân thủ quy trình kiểm định kiến trúc sau:

---

## 1. Ranh Giới 4-Repo DAG & Tầng Bắt Buộc (`Strict Layer Boundaries`)

- **Chiều DAG một chiều**: `NpOn.Core` (5) $\rightarrow$ `NpOn.Core.Infras` (21) & `NpOn.Platform` (6: `NpOn.Grpc`, `NpOn.Hosting.AspNetCore`, `NpOn.Security.Jwt`, `NpOn.Security.Grpc`, `NpOn.Security.EdgeSync`, `NpOn.Observability.Tracker`) $\rightarrow$ `NpOn.Net.V3`.
- **Gateways / BFF (`NpOn.Net.V3/src/Gateways/NpOn.SSO`)**:
  - **CHỈ ĐƯỢC PHÉP**: Gọi **Pure Code-First gRPC** client (`NpOn.IAccountService`, `NpOn.ITrackerService`), xác thực JWT bất đối xứng qua JWKS + Push Revocation (`NpOn.Security.Jwt`, `NpOn.Security.Grpc`, `NpOn.Security.EdgeSync`, `NpOn.EdgeAuth.RabbitMq`), cấu hình middleware, CORS, rate limiter.
  - **TUYỆT ĐỐI CẤM**: Tham chiếu **trực tiếp hoặc chuyển tiếp** (`project.assets.json` / assembly closure) tới bất kỳ DB driver hoặc gói lưu trữ nào (`Npgsql`, `SqlConnection`, `MySqlConnector`, `MongoDB.Driver`, `Cassandra`, `ClickHouse.Client`, `NpOn.Data`, `NpOn.Data.*`).
- **Microservices (`AccountService`, `TrackerService`)**:
  - Sở hữu CSDL riêng (**Database-per-Service Ownership**), giao tiếp tầng dữ liệu duy nhất thông qua **Unified UDAL** (`IDbFactoryWrapper`, `INpOnDbFactoryRegistry`, `NpOnWrapperResult`).
  - `AccountService`: 100% Pure Code-First gRPC + chuẩn OIDC `/.well-known/jwks.json` + `/healthz*` (cấm ad-hoc HTTP JSON `/internal/*`); cấm Redis `SET NX` polling distributed lock (dùng PostgreSQL transactional advisory lock / OCC + bounded striped `SemaphoreSlim[]` và atomic Lua Redis scripts).
  - `TrackerService`: **Zero coupling** tới `AccountService` / `NpOn.Security.Jwt` / RabbitMQ / `EdgeSecurity:*` — chỉ dùng `NpOn.Grpc` (`GrpcServerAuthMiddleware` + `[InterServiceOnly]`) để giữ **Static Stability**.
  - Các Entity và Options/Result DTO mới ưu tiên `record` (immutable data structure), riêng `*RModel` / DTO ánh xạ bởi Dynamic IL Emit bảo toàn khả năng ghi an toàn qua test.
- **Messaging Providers (`NpOn.Core.Infras/src/Messaging/*`) & `NpOn.Platform` (6 packages)**:
  - `Kafka`, `RabbitMq`, `ZeroMq`, `Mqtt`, `Nats` chỉ được phụ thuộc `NpOn.Core` + `NpOn.Messaging.Abstractions` — **không** kéo `NpOn.Data`.
  - Toàn bộ 6 package trong `NpOn.Platform` **không** kéo `NpOn.Data*` hay `NpOn.Saga` (cổng `ISagaTelemetryObserver` nằm ở `NpOn.Core` kèm `TypeForwardedTo` từ `NpOn.Saga`).

### Lệnh Quét Rò Rỉ Driver DB Tại Gateway & Kiểm Tra Standalone Restore (Đa Nền Tảng)

```bash
# POSIX Bash
grep -rnE "Npgsql|SqlConnection|MySql|MongoDB|ClickHouse|Cassandra|NpOn\.Data" NpOn.Net.V3/src/Gateways/ NpOn.Platform/src/ || echo "OK: Gateway & Platform DB isolation clean"
grep -n '"NpOn.Data' NpOn.Net.V3/src/Gateways/NpOn.SSO/obj/project.assets.json || echo "OK: Zero transitive NpOn.Data in NpOn.SSO"
(cd NpOn.Net.V3 && dotnet restore NpOn.Net.V3.slnx)
```

```powershell
# PowerShell (PS 5.1 & pwsh 7+)
Get-ChildItem -Path "NpOn.Net.V3/src/Gateways","NpOn.Platform/src" -Recurse -Include "*.cs","*.csproj" |
    Select-String -Pattern "Npgsql|SqlConnection|MySql|MongoDB|ClickHouse|Cassandra|NpOn\.Data"
Select-String -Path "NpOn.Net.V3/src/Gateways/NpOn.SSO/obj/project.assets.json" -Pattern '"NpOn\.Data'
Push-Location NpOn.Net.V3; try { dotnet restore NpOn.Net.V3.slnx } finally { Pop-Location }
```

---

## 2. Kiểm Tra Hợp Đồng Pure Code-First gRPC (`protobuf-net.Grpc`) & Tiến Hóa Zero-Downtime

- Hệ thống sử dụng **100% Pure Code-First gRPC** (`protobuf-net.Grpc`). Tuyệt đối **không** dùng file `.proto` thủ công hay mapper code-gen tách rời.
- Interface Service phải gắn `[ServiceContract]`.
- Các phương thức phải gắn `[OperationContract]` và trả về `ValueTask<T>` hoặc `Task<T>`.
- DTO truyền qua gRPC phải gắn `[DataContract]` và từng trường gắn `[DataMember(Order = N)]` **bất biến** (cấm đổi số `Order` hoặc tái sử dụng tag đã bỏ — tránh `ProtoException` hoặc giải mã nhầm dữ liệu im lặng).
- **Chịu lỗi chết Pod & lệch hợp đồng**:
  - `SharedGrpcClientResolver` cấu hình retry qua `NpOnGrpcOptions` (`MaxRetryAttempts = 3`, `200ms..1000ms`), **chỉ** retry `StatusCode.Unavailable` — **cấm** retry `Unimplemented`, `InvalidArgument`, `PermissionDenied`, `Unauthenticated`, `Internal`.
  - `ResilientGrpcInterceptor` phát hiện `StatusCode.Unimplemented` / `ProtoException` / wire `Internal`, ghi `[GRPC CONTRACT MISMATCH]`, không ghi Saga Outbox và luôn tổng hợp envelope thất bại khác `null` (`CreateFailedFallbackResponse<TResponse>`).
  - `CommonController.HandlerException` ánh xạ `RpcException`/`ProtoException` sang `EErrorCode` tương ứng và gắn header `X-Upstream-Grpc-Status` (không rò rỉ `Status.Detail`).

---

## 3. Kiểm Tra Central Package Management (CPM) & SDK Hygiene

- Mọi file `.csproj` trong cả 4 repo **KHÔNG ĐƯỢC CÓ** thuộc tính `Version="..."` trong thẻ `<PackageReference>`. Mọi phiên bản đặt tại `Directory.Packages.props` riêng của từng repo.
- Mọi thư viện dưới `NpOn.Core`, `NpOn.Core.Infras`, và `NpOn.Platform` **KHÔNG ĐƯỢC DÙNG** `Microsoft.NET.Sdk.Web`.

```bash
# POSIX Bash
grep -rn '<PackageReference[^>]*Version=' NpOn.Core NpOn.Core.Infras NpOn.Platform NpOn.Net.V3 || echo "OK: CPM clean"
grep -rn 'Microsoft\.NET\.Sdk\.Web' NpOn.Core NpOn.Core.Infras NpOn.Platform || echo "OK: No Sdk.Web bloat"
```

```powershell
# PowerShell (PS 5.1 & pwsh 7+)
Get-ChildItem -Path NpOn.Core, NpOn.Core.Infras, NpOn.Platform, NpOn.Net.V3 -Recurse -Filter "*.csproj" |
    Select-String -Pattern '<PackageReference[^>]*Version='
Get-ChildItem -Path NpOn.Core, NpOn.Core.Infras, NpOn.Platform -Recurse -Filter "*.csproj" |
    Select-String -Pattern 'Microsoft\.NET\.Sdk\.Web'
```

---

## 4. Kiểm Tra Ranh Giới DI & Composition Root

- `NpOn.Platform` chỉ phụ thuộc `NpOn.Core` (cấm tham chiếu `NpOn.Core.Infras` hay `NpOn.Net.V3`).
- Các Microservice gRPC dùng `GrpcWorkerProgram` (không kéo thừa MVC Controllers, `tusdotnet`, hay Cookie Auth của Edge Gateway).
- Cấm **Global Mutable State**, **Service Locator**, và **Captive Dependency** — chi tiết xem tại [clean-boundaries-di](../clean-boundaries-di/SKILL.md) và [multi-repo-dag-governance](../multi-repo-dag-governance/SKILL.md).

---

## 🇻🇳 Bảng Dịch & Mô Tả Thuật Ngữ (Tiếng Anh → Tiếng Việt → Mô Tả Tiếng Việt)

| Thuật ngữ Tiếng Anh | Dịch sang Tiếng Việt | Mô tả Tiếng Việt |
| :--- | :--- | :--- |
| **Acyclic DAG** | Đồ thị phụ thuộc không chu trình | Kiến trúc phụ thuộc một chiều qua 4 repo (`Core` $\rightarrow$ `Core.Infras` & `Platform` $\rightarrow$ `Net.V3`). |
| **Central Package Management (CPM)** | Quản lý gói thư viện tập trung | Khai báo toàn bộ version NuGet tại `Directory.Packages.props`, cấm đặt `Version="..."` trong `.csproj`. |
| **Code-First gRPC** | gRPC ưu tiên mã nguồn C# | Hợp đồng giao tiếp dùng `[ServiceContract]`, `[OperationContract]` và `[DataContract]` với `protobuf-net.Grpc`. |
| **Composition Root** | Gốc lắp ghép phụ thuộc | Tầng khởi chạy (`Program.cs`) nơi duy nhất nối Ports trừu tượng với Infrastructure Adapters. |
| **Gateway Isolation** | Cô lập cổng giao tiếp Gateway | Ngăn tuyệt đối `NpOn.SSO` hoặc BFF tham chiếu trực tiếp hay chuyển tiếp DB Driver hoặc `NpOn.Data*`. |
| **Ports and Adapters** | Kiến trúc Cổng và Bộ chuyển đổi | Tách biệt giao diện trừu tượng khỏi triển khai DB/Broker cụ thể để dễ kiểm thử và thay thế. |
| **Static Stability** | Tính ổn định tĩnh | Cô lập `TrackerService` khỏi `AccountService`/RabbitMQ để telemetry không bao giờ bị kéo sập bởi mặt phẳng xác thực. |
| **Unified UDAL** | Tầng truy xuất dữ liệu hợp nhất | Lớp trừu tượng chuẩn hóa kết nối DB (`IDbFactoryWrapper`, `NpOnWrapperResult`) cho 13 engine dữ liệu. |
