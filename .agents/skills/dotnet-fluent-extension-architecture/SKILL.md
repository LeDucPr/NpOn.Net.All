---
name: dotnet-fluent-extension-architecture
description: "Quy chuẩn kiến trúc và thiết kế Fluent Extension (.Method()) chuẩn .NET 10 cho NpOn.Net V3: phân loại AddNpOn*/With*/UseNpOn*/MapNpOn*, IOptions<T> + ValidateOnStart, tách Host/SDK trên 4-Repo DAG (HttpEdgeProgram vs GrpcWorkerProgram), chống DI ngược và bảo toàn Dynamic IL Emit."
---

# Kỹ Năng Kiến Trúc Fluent Extension Chuẩn `.NET 10` (`Fluent Extension Architecture Skill`)

Kỹ năng này thiết lập chuẩn mực bắt buộc khi thiết kế, tái cấu trúc và kiểm định các **Fluent Extension Methods** (*Phương thức mở rộng gọi chuỗi liên tiếp*) xuyên suốt `NpOn.Core`, `NpOn.Core.Infras`, `NpOn.Platform`, và `NpOn.Net.V3`.

---

## 1. Phân Loại Fluent Extension (`Fluent Extension Taxonomy`)

| Kiểu nhận (`Receiver Type`) | Tiền tố bắt buộc | Giá trị trả về | Ví dụ chuẩn trong `NpOn.Net V3` |
|---|---|---|---|
| `IServiceCollection` | **`AddNpOn{Feature}`** | `IServiceCollection` hoặc `INpOn{Feature}Builder` | `services.AddNpOnData().AddPostgres(...)`, `services.AddNpOnSaga()` |
| **Fluent Sub-Builder** (`INpOn*Builder`) | **`With{SubFeature}`** *(chuẩn chung; `ISagaPluginBuilder` hỗ trợ thêm `Use*` adapter delegate)* | `INpOn{Feature}Builder` | `.WithReadReplicas(...)`, `.WithObjectPool<T>(100)`, `.WithPostgreSqlOutbox()` |
| `IApplicationBuilder` / `WebApplication` | **`UseNpOn{Middleware}`** | `IApplicationBuilder` / `WebApplication` | `app.UseNpOnTokenValidation()`, `app.UseTrackerGatewayLogging()` |
| `IEndpointRouteBuilder` | **`MapNpOn{Endpoints}`** | `IEndpointRouteBuilder` | `app.MapNpOnHealthEndpoints()`, `app.MapTrackerClientMetrics()` |

### Quy tắc bất biến khi viết `Add*` và `With*`
1. **Cấm đặt tên `Use*` trên `IServiceCollection`:** Mọi đăng ký dịch vụ dùng `AddNpOn*`.
2. **Thiết kế Sub-Builder sạch:** `INpOn*Builder` chỉ giữ `IServiceCollection Services { get; }` (và tùy chọn `IConfiguration? Configuration { get; }`), cài đặt bởi lớp `internal sealed`.
3. **Đồng bộ, không tác dụng phụ, hỗ trợ gọi lại (Idempotent):**
   - `Add*` và `With*` **CHỈ** đăng ký vào DI container, chạy đồng bộ hoàn toàn.
   - **Cấm tuyệt đối:** `.GetAwaiter().GetResult()`, `.Result`, `.Wait()`, `services.BuildServiceProvider()`, `Directory.CreateDirectory(...)`, hoặc `Console.WriteLine(...)` bên trong `Add*`/`With*`.
   - Dùng `TryAddSingleton` / `TryAddScoped` / `TryAddEnumerable` cho dịch vụ lõi dùng chung (`IObjectPoolStore`, `ILogAction`).

---

## 2. Liên Kết Options, Thứ Tự Ưu Tiên Cấu Hình & Kiểm Định Khởi Động

1. **Options Pattern (`IOptions<T>` / `IOptionsMonitor<T>`) & Startup Validation:**
   - Ràng buộc cấu hình qua `.AddOptions<TOptions>().Bind(configuration.GetSection(...)).ValidateDataAnnotations().ValidateOnStart()`.
   - Luôn hỗ trợ `Action<TOptions>? configure = null` để caller hoặc unit test cấu hình trực tiếp bằng code.
2. **Thứ tự ưu tiên cấu hình (`Configuration Precedence`) & Giá trị mặc định an toàn (`> 0`):**
   - Nạp `appsettings.yaml` trước rồi tới `EnvironmentVariables` để biến môi trường Docker/Kubernetes luôn ghi đè được file cấu hình.
   - Giữ nguyên tham số caller truyền trực tiếp; không bao giờ để pool size hoặc `PreAllocate(...)` rơi về `0` (mặc định an toàn $\ge 1$, pool kết nối mặc định `100`, DNS refresh $\ge 15\text{s}$).
3. **Cấm đọc cấu hình tĩnh toàn cục trong service/middleware mới:** Tránh **Global Mutable State** gây nhiễu các host test song song; truyền qua `IConfiguration` / `IOptions<T>`.
4. **Kiểm định DI lúc dựng Host (`ValidateOnBuild` & `ValidateScopes`):**
   - Mọi host (`NpOn.SSO`, `AccountService`, `TrackerService`) bắt buộc pass `ValidateScopes = true` và `ValidateOnBuild = true` trong `Development` và bộ test `NpOn.Platform.Tests`.

---

## 3. Tách Biệt Host & SDK Trên 4-Repo DAG

1. **Cấm `Microsoft.NET.Sdk.Web` trên mọi thư viện lớp (`NpOn.Core`, `NpOn.Core.Infras`, `NpOn.Platform`):**
   - Toàn bộ class library (`<OutputType>Library</OutputType>`) dùng `<Project Sdk="Microsoft.NET.Sdk">`.
   - Chỉ `NpOn.Platform` thêm `<FrameworkReference Include="Microsoft.AspNetCore.App" />` khi sử dụng kiểu ASP.NET Core / Kestrel / HTTP; tuyệt đối không kéo `tusdotnet` vào thư viện dùng chung hay microservice gRPC.
2. **Tách Host gRPC Microservice gọn nhẹ khỏi HTTP Edge Gateway Host:**
   - **Edge Gateway / BFF Host (`HttpEdgeProgram` cho `NpOn.SSO`)**: MVC Controllers, JWKS + Push Revocation Auth, CORS, Rate Limiter, ForwardedHeaders, Gateway Logging, gRPC Clients, giữ `GuidEmptyAsNullConverter` và `JsonIgnoreCondition.WhenWritingNull`.
   - **gRPC Microservice Host (`GrpcWorkerProgram` cho `AccountService`, `TrackerService`)**: Host gRPC tối giản (HTTP/2 gRPC + HTTP/1 `/metrics` + UDAL/Broker adapters) — **KHÔNG** gọi `AddControllers()`, **KHÔNG** kéo `tusdotnet`, Cookie Auth, CORS hay ForwardedHeaders dư thừa.
   - Bảo toàn `UseGrpcServerAuth(..., protectAllNonAnonymousEndpoints: !UseControllers)` và root probe `MapGet("/", () => appName).AllowAnonymous()`.

---

## 4. Hợp Đồng Dễ Đọc Cho Junior & Hàng Rào Chống Phình To

- **Guard Clauses & Shallow Nesting ($\le 3$ cấp):** Dùng `ArgumentNullException.ThrowIfNull(services)` và Early Return.
- **Không dùng tham số `out` trên chuỗi Fluent DI:** Thay bằng Options/Fluent builder.
- **Kỷ luật lỗi & XML Docs:** Dùng `throw;`, đúng log level, không dùng `&` trên `bool`, có `/// <summary>` trên `public` API, Strongly-Typed Enums.
- **Chống DI ngược (`Anti-Reverse-DI`):** `NpOn.Platform` chỉ định nghĩa **Ports** trung lập (`ITokenRevocationCache`, `IEdgePermissionEvaluator`, `ITelemetryLogPublisher`); không tham chiếu `NpOn.Core.Infras` hay hợp đồng nghiệp vụ của `NpOn.Net.V3`.
- **Chống phình to (`Anti-Bloat`):** Không gọi `AddControllers()` hai lần; không `new` connection/handler ngoài DI factory; không khởi tạo `JwtSecurityTokenHandler` mới trên mỗi HTTP request.
- **Bảo toàn Hot-Path:** Giữ nguyên **Dynamic IL Emit**, `WrapperCacheStore`, `ArrayPool<object?>.Shared`, `IObjectPoolStore`, `[LoggerMessage]`, và kiểm chứng đầy đủ trước khi đổi `*RModel` sang `record`.

---

## 5. Danh Sách Kiểm Chứng Đa Nền Tảng

```bash
# POSIX Bash
./scripts/verify-workspace.sh
dotnet test NpOn.Platform/NpOn.Platform.slnx -c Release
```

```powershell
# PowerShell (PS 5.1 & pwsh 7+)
./scripts/verify-workspace.ps1
dotnet test NpOn.Platform/NpOn.Platform.slnx -c Release
```

---

## 🇻🇳 Bảng Dịch & Mô Tả Thuật Ngữ (Tiếng Anh → Tiếng Việt → Mô Tả Tiếng Việt)

| Thuật ngữ Tiếng Anh | Dịch sang Tiếng Việt | Mô tả Tiếng Việt |
| :--- | :--- | :--- |
| **Anti-Reverse-DI** | Chống đảo ngược phụ thuộc | Cấm `NpOn.Core` hay `NpOn.Platform` tham chiếu ngược lên `NpOn.Core.Infras` hoặc `NpOn.Net.V3`. |
| **Captive Dependency** | Phụ thuộc bị giam cầm vòng đời | Lỗi DI khi `Singleton` giữ `Scoped` hoặc `IDisposable` `Transient`, gây rò rỉ hoặc lỗi đồng thời. |
| **Configuration Precedence** | Thứ tự ưu tiên cấu hình | Nạp `appsettings.yaml` trước rồi tới biến môi trường và tham số caller để đảm bảo khả năng ghi đè khi deploy. |
| **Fluent Extension Methods** | Phương thức mở rộng gọi chuỗi liên tiếp | Các hàm `AddNpOn*`/`With*`/`UseNpOn*`/`MapNpOn*` trả về chính builder hoặc container không dùng `out`. |
| **GrpcWorkerProgram / HttpEdgeProgram** | Lớp nền Host Worker gRPC và Edge Gateway | Hai lớp host tách biệt trong `NpOn.Hosting.AspNetCore` tránh kéo thừa MVC/CORS vào gRPC microservice. |
| **Options Pattern** | Mẫu cấu hình định kiểu mạnh | Đóng gói cấu hình vào Options POCO/record qua `IOptions<T>` và kiểm định bằng `ValidateOnStart()`. |
| **Ports** | Cổng giao tiếp trừu tượng | Interface trung lập đặt tại `NpOn.Core` hoặc `NpOn.Platform` để tách nghiệp vụ khỏi driver cụ thể. |
| **Startup Validation** | Kiểm định cấu hình lúc khởi động | Bật `ValidateOnStart()`, `ValidateOnBuild`, `ValidateScopes` để bắt lỗi cấu hình và DI ngay khi khởi chạy. |
