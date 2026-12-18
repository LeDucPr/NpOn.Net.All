---
name: clean-boundaries-di
description: "Quy chuẩn ranh giới hệ thống và Dependency Injection (DI) sạch trong NpOn.Net V3: quy tắc phụ thuộc hướng tâm trên 4-Repo DAG, tách HttpEdgeProgram vs GrpcWorkerProgram, Composition Root và NpOn.Platform, Ports & Adapters tách bạch Broker/DB, chống Service Locator, Captive Dependency và Static Side-Effects."
---

# Kỹ Năng Ranh Giới Hệ Thống & Dependency Injection Sạch (`Clean Boundaries & DI Skill`)

Kỹ năng này chuẩn hóa ranh giới kiến trúc phân tầng và cách tổ chức **Dependency Injection (DI)** (*Tiêm phụ thuộc*) an toàn, cô lập và dễ kiểm thử cho toàn bộ hệ sinh thái **NpOn.Net V3**.

---

## 1. Quy Tắc Phụ Thuộc Hướng Tâm Trên 4-Repo DAG

- **Chiều phụ thuộc bắt buộc (`Inward Dependency Rule`):**
  - `NpOn.Core` & Service Contracts/Domain (`record`, Strongly-Typed Enums, Pure Code-First `[ServiceContract]`) $\rightarrow$ tầng lõi thuần CLR, không phụ thuộc hạ tầng hay Web Host.
  - `Application / Service` (`NpOn.Net.V3/src/Services/*`) $\rightarrow$ chỉ phụ thuộc vào **Ports** (*Cổng giao tiếp trừu tượng* như `ISystemLogStorageAdapter`, `ITelemetryLogPublisher`, `IObjectPoolStore`, `ITokenRevocationCache`) và shared Code-First contracts.
  - `Adapters / Infrastructure` (`NpOn.Core.Infras`, `NpOn.Platform`, và `*StorageAdapter` nội bộ service) $\rightarrow$ cài đặt Port, gói gọn SDK (`Npgsql`, `ClickHouse.Client`, `CassandraCSharpDriver`, `RabbitMQ.Client`, `Confluent.Kafka`).
  - `Program.cs` (**Composition Root** — *Gốc lắp ghép*) $\rightarrow$ điểm duy nhất nối Adapters vào Ports.
- **Các đường ranh giới TUYỆT ĐỐI CẤM vi phạm:**
  1. **Cấm `NpOn.Core` $\rightarrow$ `Core.Infras` / `Platform` / `Net.V3`.**
  2. **Cấm `NpOn.Platform` $\rightarrow$ `NpOn.Core.Infras` / `NpOn.Net.V3` / `NpOn.Data*`:** Toàn bộ 6 gói trong `NpOn.Platform` (`NpOn.Grpc`, `NpOn.Hosting.AspNetCore`, `NpOn.Security.Jwt`, `NpOn.Security.Grpc`, `NpOn.Security.EdgeSync`, `NpOn.Observability.Tracker`) chỉ dùng Ports trung lập (`ITokenRevocationCache`, `IEdgePermissionEvaluator`, `IEdgeAuthSnapshotClient`, `IEdgeAuthInvalidationTransport`, `ITrackerLogPublisher`, `ISagaTelemetryObserver`), **không** tham chiếu `NpOn.Data*`, `NpOn.Saga`, `NpOn.IAccountService` hay `NpOn.AccountEnum`. `NpOn.Security.Jwt` và `NpOn.Security.EdgeSync` **không** phụ thuộc `NpOn.Grpc`.
  3. **Tách biệt Web Host vs gRPC Worker Host:** `HttpEdgeProgram` (`AddControllers()`, CORS, Rate Limiter, ForwardedHeaders, JWKS validation) chỉ dùng cho Gateway/BFF (`NpOn.SSO`); các gRPC Microservice nội bộ (`AccountService`, `TrackerService`) dùng `GrpcWorkerProgram` gọn nhẹ. Chuẩn readiness probe (`/healthz/ready`) nối `IReadinessCheck` lên `Microsoft.Extensions.Diagnostics.HealthChecks.IHealthCheck` (`NpOnReadinessHealthCheck`), chạy song song có timeout bounded (`PerCheckTimeoutSeconds = 5`) và **tuyệt đối không rò rỉ `ex.Message`** ra response ẩn danh (`"check_failed"` / `"check_timed_out"`).
  4. **Cấm DB Driver trực tiếp & chuyển tiếp trong Gateway (`NpOn.SSO`) & Tách Messaging khỏi `NpOn.Data`:** `NpOn.SSO` và `NpOn.EdgeAuth.RabbitMq` không chứa `Npgsql`, `ClickHouse`, `Cassandra`, `StackExchange.Redis` hoặc `NpOn.Data*` (kể cả chuyển tiếp). Các Messaging Providers (`Kafka`, `RabbitMq`, `ZeroMq`, `Mqtt`, `Nats`) không kéo `NpOn.Data`. `TrackerService` chỉ dùng `NpOn.Grpc` (`[InterServiceOnly]`) — **zero** phụ thuộc `NpOn.Security.Jwt` hay RabbitMQ.
  5. **Cấm `Microsoft.NET.Sdk.Web` trên thư viện lớp:** Toàn bộ class library (`NpOn.Core`, `NpOn.Core.Infras`, `NpOn.Platform`, shared contracts/adapters) bắt buộc dùng `<Project Sdk="Microsoft.NET.Sdk">` (chỉ `NpOn.Platform` thêm `<FrameworkReference Include="Microsoft.AspNetCore.App" />` khi cần).

---

## 2. Quy Chuẩn Tổ Chức `Composition Root` & Nhóm `NpOn.Platform`

- **Một quy ước mở rộng `IServiceCollection` thống nhất:**
  - `AddNpOn{Feature}(this IServiceCollection services, IConfiguration config, Action<TOptions>? configure = null)`: Chỉ đăng ký DI đồng bộ, nhanh, **không** gọi `.GetAwaiter().GetResult()` hay `BuildServiceProvider()`.
  - `UseNpOn{Feature}(this IApplicationBuilder app)`: Chỉ gắn middleware vào pipeline khi bật cấu hình.
- **Options Pattern chuẩn & Cấm Xóa Sửa `ServiceDescriptor` (`OptionsFactory` Integrity):**
  - Luôn dùng `services.AddOptions<TOptions>().Configure(...)` + `ValidateDataAnnotations()` / `IValidateOptions<TOptions>` + `ValidateOnStart()` (như `NpOnSagaServiceCollectionExtensions` đã chuẩn hóa).
  - **Cấm** tự xóa `ServiceDescriptor` (`services.RemoveAt(...)`) hay giữ mutable holder dùng chung giữa nhiều `BuildServiceProvider()`, vốn vô hiệu hóa `IValidateOptions<T>` và gây rò rỉ trạng thái giữa các test host.
  - **Background Lifecycle**: Dịch vụ chạy nền dài hạn (như `EdgeAuthSyncHostedService`) kế thừa `BackgroundService` dùng `IHostApplicationLifetime.ApplicationStopping`, **cấm** liên kết vòng lặp nền vào `cancellationToken` khởi động ngắn hạn của `IHostedService.StartAsync`.
- **Single-Registration Rule (*Quy tắc đăng ký duy nhất*):**
  - Ưu tiên `TryAddSingleton` / `TryAddScoped` / `TryAddEnumerable` (kể cả khi đăng ký `IReadinessCheck` bằng factory) để mọi lời gọi `AddNpOn*` đều idempotent.
  - Chỉ đăng ký `IObjectPoolStore` đúng 1 lần với giá trị `PreAllocate` mặc định $\ge 1$.
  - Không gọi `services.AddControllers()` hai lần; tiêm đúng `ILogger<ConcreteService>` tại lớp cuối cùng; dùng hằng số định kiểu (`GrpcAuthHttpContextKeys`) thay cho magic string trong `HttpContext.Items`.
  - Mọi `DelegatingHandler` S2S (`InterServiceHttpDelegatingHandler`) phải **Fail-Closed** (ném `InvalidOperationException` khi `AuthMode == Jwt` mà thiếu `IInterServiceTokenService`, không âm thầm gửi request không xác thực).

---

## 3. Các Phản Mẫu DI Bắt Buộc Cấm (`DI Anti-Patterns`)

| Phản mẫu bị cấm | Biểu hiện nguy hiểm | Giải pháp chuẩn trong `NpOn.Net V3` |
|---|---|---|
| **Global Static Side-Effect** | Constructor ghi đè delegate `static` (gây xung đột giữa các host test song song). | Tiêm `ITelemetryLogPublisher` qua constructor hoặc dùng `ActivityListener` / `AsyncLocal` theo scope. |
| **Captive Dependency** | `Singleton` / `IHostedService` giữ trực tiếp dịch vụ `Scoped` hoặc `IDisposable` `Transient`. | Tạo `IServiceScopeFactory.CreateScope()` kèm `using` bên trong `BackgroundService` hoặc dùng `IOptionsMonitor<T>`. |
| **Service Locator** | Tiêm `IServiceProvider` vào service nghiệp vụ để gọi `.GetRequiredService<T>()`. | Dùng **Constructor Injection** tường minh; chỉ dùng `IServiceScopeFactory` tại Background Worker / Middleware. |
| **Post-Resolution Mutable State** | Resolve `Transient` interceptor rồi gán tay thuộc tính (`interceptor.Host = url`). | Truyền options bất biến ngay lúc đăng ký DI đồng bộ. |
| **Manual `BuildServiceProvider()`** | Gọi `services.BuildServiceProvider()` trong hàm `Add*()` tạo hai container `Singleton` song song. | Dùng overload factory `(sp => ...)` do DI container quản lý. |

---

## 4. Kiểm Định Ranh Giới Tự Động (`Architecture Fitness Functions`)

- Bật `ValidateScopes = true` và `ValidateOnBuild = true` trên mọi host (`NpOn.SSO`, `AccountService`, `TrackerService`) và kiểm thử trong `NpOn.Platform.Tests` + `NpOn.Architecture.Tests`.
- Tham khảo thêm [dotnet-fluent-extension-architecture](../dotnet-fluent-extension-architecture/SKILL.md) và [cross-review-governance](../cross-review-governance/SKILL.md).

```bash
# POSIX Bash: Chạy kiểm định kiến trúc và DI validation
dotnet test NpOn.Platform/NpOn.Platform.slnx -c Release
dotnet test NpOn.Net.V3/NpOn.Net.V3.slnx -c Release --filter "FullyQualifiedName~Architecture"
```

```powershell
# PowerShell (PS 5.1 & pwsh 7+)
dotnet test NpOn.Platform/NpOn.Platform.slnx -c Release
dotnet test NpOn.Net.V3/NpOn.Net.V3.slnx -c Release --filter "FullyQualifiedName~Architecture"
```

---

## 🇻🇳 Bảng Dịch & Mô Tả Thuật Ngữ (Tiếng Anh → Tiếng Việt → Mô Tả Tiếng Việt)

| Thuật ngữ Tiếng Anh | Dịch sang Tiếng Việt | Mô tả Tiếng Việt |
| :--- | :--- | :--- |
| **Architecture Fitness Function** | Hàm kiểm định thể lực kiến trúc | Bộ unit test tự động (`NpOn.Architecture.Tests`) đánh rớt CI khi phát hiện phụ thuộc sai tầng. |
| **Captive Dependency** | Phụ thuộc bị giam cầm vòng đời | Lỗi DI khi `Singleton` giữ `Scoped` hoặc `IDisposable` `Transient`, gây lỗi đa luồng hoặc rò rỉ tài nguyên. |
| **Composition Root** | Gốc lắp ghép phụ thuộc | Điểm duy nhất tại tầng khởi chạy (`Program.cs`) kết nối mọi interface Port với Implementation Adapter. |
| **Dual Container Bug** | Lỗi hai container DI song song | Lỗi phát sinh khi gọi `services.BuildServiceProvider()` trong bước đăng ký, tạo các bản sao `Singleton` tách biệt. |
| **Global Mutable State** | Trạng thái tĩnh thay đổi toàn cục | Biến `static` bị ghi đè khi chạy, phá hủy tính cô lập giữa các host và bài test song song. |
| **Inward Dependency Rule** | Quy tắc phụ thuộc hướng tâm | Nguyên tắc các tầng hạ tầng và ứng dụng hướng phụ thuộc vào hợp đồng cốt lõi, không bao giờ đảo chiều ra ngoài. |
| **Readiness HealthCheck Bridge** | Cầu nối probe sẵn sàng chuẩn .NET | Ánh xạ `IReadinessCheck` lên `IHealthCheck` (`NpOnReadinessHealthCheck`) chạy song song, có timeout và ẩn chi tiết ngoại lệ. |
| **Service Locator Anti-Pattern** | Phản mẫu Bộ định vị dịch vụ | Truyền `IServiceProvider` vào logic nghiệp vụ để tự resolve service, làm ẩn hợp đồng constructor. |
| **Single-Registration Rule** | Quy tắc đăng ký duy nhất | Chỉ đăng ký mỗi thành phần hạ tầng (`IObjectPoolStore`, `AddControllers()`) đúng 1 lần qua `TryAdd*`. |
| **`ValidateOnBuild` / `ValidateScopes`** | Kiểm định đồ thị DI lúc dựng host | Cờ của .NET Host giúp phát hiện sớm thiếu đăng ký hoặc sai phạm vi vòng đời trước khi nhận traffic. |
