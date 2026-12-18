---
name: service-sso-gateway
description: "Quy chuẩn kiến trúc và bảo mật cho Cổng vào SSO / Edge BFF (NpOn.SSO trong NpOn.Net V3): HttpEdgeProgram, Thin Edge Gateway/BFF isolation, Stateless Asymmetric JWT/JWKS + Push Revocation (Fail-Closed, zero per-request Auth gRPC), Pure Code-First gRPC, giới hạn 30 MB / 60s, cấm Driver DB và Telemetry Fire-and-Forget."
---

# Kỹ Năng Thiết Kế & Kiểm Định `NpOn.SSO` (`SSO Edge Gateway / BFF Skill`)

Tài liệu này quy định các nguyên tắc kiến trúc, bảo mật và quan sát hệ thống bắt buộc đối với **Edge Auth Gateway (`NpOn.Net.V3/src/Gateways/NpOn.SSO`)** và các **BFF (Backend for Frontend)** trong hệ sinh thái **NpOn.Net V3**.

---

## 1. Ranh Giới Lớp & Cấm Tuyệt Đối DB Driver (`Zero Direct/Transitive DB Drivers in Gateway`)

- **Chức năng được phép tại `NpOn.SSO` (kế thừa `HttpEdgeProgram` trong `NpOn.Hosting.AspNetCore`)**:
  - Vận hành **Dual-Pipeline gRPC**: tiếp nhận RESTful HTTP/1.1 JSON (`:14023`, hỗ trợ các route `api/[controller]/[action]`, `api/v1/[controller]/[action]`, `v1/[controller]/[action]` trên `BaseSsoController` và `/v1/GatewayHealth/ping`, `/api/v1/GatewayHealth/ping`, `/api/v3/GatewayHealth/ping`) và Public gRPC (`:15023`).
  - Xác thực **Asymmetric JWT** qua **JWKS** + **Push Revocation** bằng `NpOn.Security.Jwt`, `NpOn.Security.Grpc`, `NpOn.Security.EdgeSync`, và shared adapter `NpOn.EdgeAuth.RabbitMq` (`AddNpOnRabbitMqEdgeAuthInvalidation()`, không copy-paste consumer RabbitMQ nội bộ); kiểm tra quyền theo `perm_ver` + mã logic `AccountPermissionCodes` (`[PermissionController(AccountPermissionCodes.*, ...)]`); cấu hình CORS, Rate Limiting và ánh xạ DTO (`FluentValidation`).
  - Đăng ký `SsoEdgeReadinessCheck` qua `AddNpOnReadinessCheck<SsoEdgeReadinessCheck>()` (bắt buộc kiểm tra `IsHydrated`, `!IsCapacityExceeded`, freshness trong `MaxStaleWindowSeconds`, và `HasCachedSigningKeys` trước khi `/healthz/ready` trả `200`).
  - Giao tiếp xuống backend **duy nhất** qua **Pure Code-First gRPC** (`protobuf-net.Grpc`) dùng shared contracts (`NpOn.IAccountService`, `NpOn.ITrackerService`).
- **TUYỆT ĐỐI CẤM**:
  - Không tham chiếu **trực tiếp hoặc chuyển tiếp** (`project.assets.json` / assembly closure) bất kỳ DB driver hoặc gói lưu trữ nào (`Npgsql`, `SqlConnection`, `MySqlConnector`, `StackExchange.Redis`, `NpOn.Data`, `NpOn.Data.*`, `NpOn.Saga*`).
  - Không tham chiếu logic nội tại (`*StorageAdapter`, `*ServiceDomain`) của microservices.

---

## 2. Lộ Trình Thin Edge Gateway & Tách BFF

- **Chống mẫu Monolithic Gateway**: Không dồn Controller của mọi miền nghiệp vụ (Y tế, IoT, Thanh toán) vào chung `NpOn.SSO`.
- **Kiến trúc Thin Edge Gateway (Envoy `v1.33` Edge Gateway — `envoy.edge.yaml` / `envoy-edge-gateway`)**:
  - Lớp rìa ngoài cùng (`Envoy v1.33` trên `:10000` + `:15021/healthz/ready`, admin `127.0.0.1:9901`) lọc `envoy.filters.http.local_ratelimit` (`1000 req/s`, burst `2000`), xóa `x-forwarded-client-cert` từ bên ngoài, định tuyến `/v1/auth/`, `/v1/account/`, `/v1/Account/`, `/v1/AccountGroup/`, `/v1/AccountInfo/`, `/v1/GatewayHealth/`, `/api/v1/`, `/api/v3/`, `/api/` $\rightarrow$ `sso_rest_cluster`, `/.well-known/jwks.json` $\rightarrow$ `accountservice_mtls` qua SPIFFE mTLS, public gRPC (`/Controllers.NpOn.SSO.*` với `content-type: application/grpc*`) $\rightarrow$ `sso_grpc_mtls`, catch-all `/v1/` & `/` trả `direct_response` `404` JSON (`{"status":false,"errorCode":514,...}`), và `local_reply_config` chuẩn hóa JSON `CommonApiResponse` cho `503` (`errorCode: 516` + `Retry-After: 5`), `504` (`519`), `429` (`523` + `Retry-After: 1`).
  - `NpOn.SSO` chỉ giữ Auth/Identity/Account/Permission; các domain BFF khác kế thừa `HttpEdgeProgram` và dùng chung `NpOn.Security.Jwt`, `NpOn.Security.Grpc`, `NpOn.Security.EdgeSync`, `NpOn.EdgeAuth.RabbitMq` và `NpOn.Observability.Tracker`.
  - Triển khai Kubernetes hỗ trợ cả `overlays/envoy-mesh` (dev) và `overlays/prod-envoy-mesh` (prod kế thừa `../prod`, `mesh-certs` `optional: false`, `runAsNonRoot` + `drop: ["ALL"]`, patch `sso-controller-ingress` $\rightarrow$ `envoy-edge-gateway:10000`).

---

## 3. Stateless Edge Auth: JWKS + Push Revocation (`Fail-Closed`, Zero Per-Request Auth gRPC)

- **Xác thực tại chỗ không gọi gRPC kiểm tra phiên mỗi request (`NpOn.Security.Jwt` + `NpOn.Security.EdgeSync`)**:
  - `TokenValidationMiddleware` xác minh chữ ký **ES256 / RS256** cục bộ bằng khóa công khai từ JWKS (`/.well-known/jwks.json` của `AccountService`), dùng `IJwksKeyProvider.HasCachedSigningKeys` (zero-alloc), hỗ trợ **Single-Flight JWKS Refresh** kèm cold-start failure cooldown và giữ **last-known-good JWKS** cho Static Stability.
  - Kiểm tra danh sách thu hồi (`sid` / `jti`) và phân quyền trên **L1 $O(1)$ Push-Overlay Cache** (`InMemoryTokenRevocationCache` + `FailClosedEdgePermissionEvaluator` dùng `ConcurrentDictionary` overlay, `GC Gen2 = 0`), nhận sự kiện realtime qua RabbitMQ fanout (`NpOn.EdgeAuth.RabbitMq`) và cold-start/reconnect hydration qua gRPC `GetEdgeAuthSnapshotAsync`.
  - Dùng mã quyền logic **Host-Agnostic** (`AccountPermissionCodes.*`) đồng nhất với `AccountService` để ngoại lệ `AccountPermissionException` (`Enable`/`Disable`) có hiệu lực đồng bộ ở cả 2 lớp; `PermissionValidationMiddleware` tái sử dụng kết quả kiểm tra `perm_ver` từ `TokenValidationMiddleware`.
- **Chính sách Fail-Closed Bắt Buộc**:
  - Token lỗi chữ ký, thiếu `kid` hoặc thiếu claims V3, hết hạn, bị thu hồi, hoặc L1 cache chưa hydrate / vượt capacity / stale quá `MaxStaleWindowSeconds` / chưa có JWKS key $\rightarrow$ **trả ngay `401 Unauthorized` / `403 Forbidden` / `503 Service Unavailable`** (tuyệt đối không fail-open).
  - `/healthz/ready` nối chuẩn `IHealthCheck` (`NpOnReadinessHealthCheck`), chạy song song có timeout bounded và ẩn hoàn toàn `ex.Message` (`"check_failed"` / `"check_timed_out"`).
- **Mixed Gateway Mode & `RestApiPathPrefixes`**: REST đi qua `InterServiceAuthOptions.RestApiPathPrefixes` (`["/api", "/v1", "/v2", "/v3"]`) dùng JWT người dùng (trừ `[AllowAnonymous]` hiệu lực, nơi bảo mật mức method thắng `[AllowAnonymous]` mức class); khi `!_protectAllNonAnonymousEndpoints && !isGrpc && (isRestApi || endpoint is null)`, `GrpcServerAuthMiddleware` cho phép non-gRPC HTTP path không khớp endpoint đi tiếp để ASP.NET Core trả `404 Not Found` chuẩn thay vì `401`. Mọi request `application/grpc` và strict hosts (`_protectAllNonAnonymousEndpoints == true`) vẫn luôn đi qua `GrpcServerAuthMiddleware` (`GrpcAuthHttpContextKeys.AuthMethod`) và `GrpcPermissionAuthorizationInterceptor` (`NpOn.Security.Grpc`) theo chế độ **100% Fail-Closed `401`**.

---

## 4. Giới Hạn Tải `30 MB / 60s`, Hardened L7 Service Mesh & Whitelist `EInterServiceIdentity`

- `GrpcMaxMessageSizeBytes: 31457280` (**30 MB**), `GrpcTimeoutSeconds: 60` (**60 giây**) đồng bộ giữa Gateway config, Kestrel, gRPC interceptor và Kubernetes/Envoy `v1.33`.
- **Hardened L7 Service Mesh (`envoy.{sso,account,tracker}.yaml` & K8s `envoy-configmap.yaml`)**:
  - Tất cả cluster Envoy `v1.33` dùng `connect_timeout` (`2s` upstream / `1s` `local_app_h2c`), `circuit_breakers` (`max_connections: 1024`, `max_pending_requests: 1024`, `max_requests: 2048`, `max_retries: 32`), `outlier_detection` (`consecutive_5xx: 3`, `consecutive_gateway_failure: 3`, `enforcing_consecutive_5xx: 100`, `interval: 5s`, `base_ejection_time: 15s`, `max_ejection_percent: 50`), HTTP/2 `http2_protocol_options.connection_keepalive` (`interval: 30s`, `timeout: 10s`), `:15021/healthz/ready` trên cả Docker lẫn K8s, và K8s Headless Services (`sso-controller-headless`, `account-service-headless`, `tracker-service-headless`, `clusterIP: None` + `STRICT_DNS` + `ROUND_ROBIN`). `TrackerService` giữ **0** cluster ra `AccountService`/RabbitMQ.
- Khai báo tường minh `AllowedInterServiceIdentities` (`EInterServiceIdentity.AccountService`, `EInterServiceIdentity.TrackerService`) và hỗ trợ `InterServiceAuthMode`: `"Jwt"` | `"Mtls"` | `"ServiceMesh"`.
- Trong `ServiceMesh`, chỉ tin cậy `InterServiceTrustedProxyIps` (`127.0.0.1,::1`) kết hợp kiểm tra `RawRemoteIp` (chống **XFF Spoofing**) và **SANITIZE_SET** cho header **XFCC (`x-forwarded-client-cert`)**.

---

## 5. Đẩy Log Bất Đồng Bộ Fire-and-Forget & Che Giấu Bí Mật (`NpOn.Observability.Tracker`)

- Kích hoạt `AddTrackerLogPipeline()` + `UseTrackerGatewayLogging()` (`TrackerGatewayLoggingMiddleware` & `TrackerGrpcLoggingInterceptor`) lan truyền W3C `traceparent` + `CorrelationId`.
- `TrackerLogChannelPublisher.TryPublish(...)` đẩy log vào 3 `BoundedChannel` (`Error`/`Warning`/`Normal`) hoàn toàn **non-blocking**, không ném ngoại lệ ra luồng request, có NDJSON WAL fallback.
- Mọi payload/header/query đi qua `SensitiveDataMasker` (`"***"`) trước khi xuất ra kênh log.

---

## 6. Xử Lý Chết Pod (`v1`) & Sai Lệch Hợp Đồng gRPC (`Dead-Pod & Changed-Contract Resilience`)

- **3 Chế Độ Lỗi Pure Code-First gRPC (`protobuf-net.Grpc`)**:
  1. **`StatusCode.Unavailable` (Pod `v1` chết / 0 Ready Replicas)**: `SharedGrpcClientResolver.BuildDefaultMethodConfig` chỉ retry lỗi nhất thời `StatusCode.Unavailable` với cấu hình giới hạn trên `NpOnGrpcOptions` (`MaxRetryAttempts = 3`, `InitialRetryBackoffMs = 200`, `MaxRetryBackoffMs = 1000`, `RetryBackoffMultiplier = 1.5` — đặt `MaxRetryAttempts = 1` để tắt retry).
  2. **`StatusCode.Unimplemented` (Pod `v1` bị thay bằng `v2` đổi tên Service/Operation)**: **TUYỆT ĐỐI KHÔNG RETRY** và **KHÔNG ghi Saga Outbox** (`allowOutboxFallback: false`); fail-fast ngay lập tức.
  3. **`ProtoBuf.ProtoException` / `StatusCode.Internal` lỗi wire deserialization (đổi `[DataMember(Order = N)]` hoặc kiểu wire)**: **TUYỆT ĐỐI KHÔNG RETRY** và **KHÔNG ghi Saga Outbox**; `ResilientGrpcInterceptor` ghi log `[GRPC CONTRACT MISMATCH]` và (khi `AllowGracefulDegradation && DegradeOnContractMismatch`) trả về envelope `CommonResponse` / `CommonApiResponse` thất bại **khác `null`** (không bao giờ trả `default!` gây `NullReferenceException`).
- **Ánh Xạ Lỗi Chuẩn Tại `CommonController.HandlerException`**:
  - Mọi `RpcException` / `ProtoException` thoát ra controller được ánh xạ sang `EErrorCode` chuẩn (`GrpcUnavailable`, `GrpcDeadlineExceeded`, `GrpcUnimplemented`, `GrpcPermissionDenied`, `GrpcNotFound`, `GrpcInternal`, `Unauthorized`, ...) kèm thông điệp đã làm sạch (không rò rỉ `Status.Detail` thô) và gắn header **`X-Upstream-Grpc-Status`** (`"ContractMismatch"` cho `ProtoException`).
- **Quy Tắc Tiến Hóa Hợp Đồng 3 Bước Zero-Downtime (`Expand-and-Contract Guard`)**:
  - `[DataMember(Order = N)]` là **bất biến vĩnh viễn** — cấm đánh số lại, đổi `WireCategory` hoặc tái sử dụng tag cũ đã xóa (được kiểm tra tự động qua `grpc-contract-snapshot.json` và `GrpcExpandAndContractGuardTests`).
  - **Bước 1 (Expand)**: Thêm operation `v2` song song và gắn `[GrpcOperationVersion("v1", Deprecated = true, ReplacementOperation = "...V2")]` lên operation cũ.
  - **Bước 2 (Migrate)**: Bật `AddNpOnGrpcContractEvolutionTelemetry()` / `WithContractEvolutionTelemetry()` (`GrpcContractVersionTelemetryInterceptor`) để phát metric `npon_grpc_operation_calls_total` (`grpc.service`, `grpc.method`, `contract.version`, `contract.deprecated`), gắn header/trailer `x-grpc-deprecated-operation: true` & `x-grpc-sunset-replacement`, và giám sát qua Prometheus alert `DeprecatedGrpcOperationReceivingTraffic` đến khi traffic `v1` bằng **0** (`sum(rate(npon_grpc_operation_calls_total{contract_deprecated="true"}[7d])) == 0`).
  - **Bước 3 (Contract)**: Chỉ gỡ `v1` sau khi xác nhận 0-traffic; mọi caller `v1` sót lại sẽ bị `ResilientGrpcInterceptor` cắt nhanh (`StatusCode.Unimplemented`, không retry/outbox).

---

## 🇻🇳 Bảng Dịch & Mô Tả Thuật Ngữ (Tiếng Anh → Tiếng Việt → Mô Tả Tiếng Việt)

| Thuật ngữ Tiếng Anh | Dịch sang Tiếng Việt | Mô tả Tiếng Việt |
| :--- | :--- | :--- |
| **Asymmetric JWKS Validation** | Xác thực JWT bất đối xứng qua JWKS | Kiểm tra chữ ký `ES256`/`RS256` cục bộ trong RAM bằng khóa công khai tải từ `AccountService`. |
| **BFF (Backend for Frontend)** | Lớp backend theo miền/giao diện | Dịch vụ API tách riêng theo từng miền nghiệp vụ gọi xuống microservices qua Code-First gRPC. |
| **Contract Mismatch Fail-Fast** | Cắt lỗi nhanh khi lệch hợp đồng | Không retry và không đưa vào Saga Outbox khi gặp `StatusCode.Unimplemented` hoặc `ProtoException`. |
| **Dual-Pipeline gRPC** | Đường ống gRPC kép | Phục vụ đồng thời REST JSON (`:14023`) và Public gRPC (`:15023`) trên `NpOn.SSO`. |
| **Expand-and-Contract Evolution** | Tiến hóa hợp đồng 3 bước mở rộng rồi thu gọn | Dùng `[GrpcOperationVersion]`, `GrpcContractVersionTelemetryInterceptor` (`npon_grpc_operation_calls_total` 0-traffic gate) và `grpc-contract-snapshot.json` để nâng cấp an toàn zero-downtime. |
| **Fail-Closed Policy** | Chính sách từ chối an toàn | Luôn trả `401`/`403`/`503` khi token không hợp lệ hoặc kho thu hồi/JWKS chưa hydrate hoặc stale vượt ngưỡng. |
| **Headless Service Mesh (`STRICT_DNS`)** | Lưới dịch vụ L7 qua Headless DNS | Dùng `*-headless` (`clusterIP: None`) với Envoy `v1.33` `STRICT_DNS`, `circuit_breakers`, `outlier_detection` và `:15021`. |
| **Host-Agnostic Permission Code** | Mã quyền logic độc lập với Host | Định danh quyền chung (`AccountPermissionCodes.*`) giúp ngoại lệ quyền khớp cả `NpOn.SSO` lẫn `AccountService`. |
| **Local Reply Config (`Envoy`)** | Phản hồi JSON cục bộ tại Envoy Edge | Cấu hình `envoy.edge.yaml` trả JSON `CommonApiResponse` cho `503` (`Retry-After: 5`), `504`, `429` (`Retry-After: 1`) và `404` catch-all. |
| **Mixed Gateway Mode & `RestApiPathPrefixes`** | Chế độ xác thực hỗn hợp & tiền tố REST | Cho phép non-gRPC path qua `RestApiPathPrefixes` (`["/api", "/v1", "/v2", "/v3"]`) hoặc route unmatched trả `404`, nhưng giữ `application/grpc` 100% Fail-Closed `401`. |
| **Monolithic Gateway** | Cổng vào nguyên khối bị phình to | Anti-pattern dồn toàn bộ nghiệp vụ vào một project Gateway duy nhất gây nghẽn deploy. |
| **Push Revocation** | Thu hồi phiên tức thời dạng đẩy | Cập nhật danh sách `sid`/`jti` và quyền qua RabbitMQ fanout (`NpOn.EdgeAuth.RabbitMq`) + gRPC snapshot hydration. |
| **Readiness HealthCheck Bridge** | Cầu nối probe sẵn sàng chuẩn .NET | Kiểm tra hydration và JWKS qua `NpOnReadinessHealthCheck` chạy song song, có timeout và ẩn `ex.Message`. |
| **SANITIZE_SET (XFCC)** | Làm sạch và ghi đè header chứng chỉ | Quy tắc Envoy xóa XFCC giả từ ngoài và chỉ gán danh tính từ kết nối mTLS hợp lệ. |
| **Thin Edge Gateway** | Cổng biên mỏng ở rìa hệ thống | Gateway chỉ đảm nhiệm TLS, WAF, Rate Limit và định tuyến xuống các BFF độc lập. |
| **XFF Spoofing** | Giả mạo IP qua header `X-Forwarded-For` | Kỹ thuật chèn IP giả để vượt kiểm tra proxy nội bộ, chặn bằng `RawRemoteIp` và `KnownProxies`. |
