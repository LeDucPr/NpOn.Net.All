---
name: service-sso-gateway
description: "Quy chuẩn kiến trúc và bảo mật cho Cổng vào SSO / Edge BFF (NpOn.SSO trong NpOn.Net V3): HttpEdgeProgram, Thin Edge Gateway/BFF isolation, Stateless Asymmetric JWT/JWKS + Push Revocation (Fail-Closed, zero per-request Auth gRPC), Pure Code-First gRPC, giới hạn 30 MB / 60s, cấm Driver DB và Telemetry Fire-and-Forget."
---

# Kỹ Năng Thiết Kế & Kiểm Định `NpOn.SSO` (`SSO Edge Gateway / BFF Skill`)

Tài liệu này quy định các nguyên tắc kiến trúc, bảo mật và quan sát hệ thống bắt buộc đối với **Edge Auth Gateway (`NpOn.Net.V3/src/Gateways/NpOn.SSO`)** và các **BFF (Backend for Frontend)** trong hệ sinh thái **NpOn.Net V3**.

---

## 1. Ranh Giới Lớp & Cấm Tuyệt Đối DB Driver (`Zero DB Drivers in Gateway`)

- **Chức năng được phép tại `NpOn.SSO` (kế thừa `HttpEdgeProgram` trong `NpOn.Hosting.AspNetCore`)**:
  - Vận hành **Dual-Pipeline gRPC**: tiếp nhận RESTful HTTP/1.1 JSON (`:14023`) và Public gRPC (`:15023`).
  - Xác thực **Asymmetric JWT** qua **JWKS** + **Push Revocation** (`NpOn.Security.Jwt`), kiểm tra quyền theo `perm_ver` / `[PermissionController]`, cấu hình CORS, Rate Limiting và ánh xạ DTO (`FluentValidation`).
  - Giao tiếp xuống backend **duy nhất** qua **Pure Code-First gRPC** (`protobuf-net.Grpc`) dùng shared contracts (`NpOn.IAccountService`, `NpOn.ITrackerService`).
- **TUYỆT ĐỐI CẤM**:
  - Không tham chiếu bất kỳ DB driver hoặc DataProvider nào (`Npgsql`, `SqlConnection`, `MySqlConnector`, `StackExchange.Redis` trực tiếp làm DB driver nghiệp vụ, `NpOn.Data`, `NpOn.Data.*`).
  - Không tham chiếu logic nội tại (`*StorageAdapter`, `*ServiceDomain`) của microservices.

---

## 2. Lộ Trình Thin Edge Gateway & Tách BFF

- **Chống mẫu Monolithic Gateway**: Không dồn Controller của mọi miền nghiệp vụ (Y tế, IoT, Thanh toán) vào chung `NpOn.SSO`.
- **Kiến trúc Thin Edge Gateway**:
  - Lớp rìa ngoài cùng (`YARP` / `Envoy Ingress` / `APISIX`) chỉ xử lý TLS Termination, WAF, Rate Limiting và định tuyến (`/api/auth/*`, `/api/medical/*`, `/api/iot/*`).
  - `NpOn.SSO` chỉ giữ Auth/Identity/Account/Permission; các domain BFF khác kế thừa `HttpEdgeProgram` và dùng chung `NpOn.Security.Jwt` + `NpOn.Observability.Tracker`.

---

## 3. Stateless Edge Auth: JWKS + Push Revocation (`Fail-Closed`, Zero Per-Request Auth gRPC)

- **Xác thực tại chỗ không gọi gRPC kiểm tra phiên mỗi request (`NpOn.Security.Jwt`)**:
  - `TokenValidationMiddleware` xác minh chữ ký **ES256 / RS256** cục bộ bằng khóa công khai từ JWKS (`/.well-known/jwks.json` của `AccountService`), hỗ trợ **Single-Flight JWKS Refresh** khi gặp `kid` mới và giữ **last-known-good JWKS** cho Static Stability.
  - Kiểm tra danh sách thu hồi (`sid` / `jti`) trên **L1 Bounded Revocation Cache** (cập nhật realtime qua Push Revocation từ Redis Pub/Sub), kèm Redis hydration khi cold-start Pod hoặc reconnect.
  - Kiểm tra quyền dựa trên claims + `perm_ver` snapshot từ Redis/L1 thay cho startup RPC sync race hay synchronous gRPC per-request.
- **Chính sách Fail-Closed Bắt Buộc**:
  - Token lỗi chữ ký, thiếu `kid`, hết hạn, bị thu hồi, hoặc L1 miss khi Redis gián đoạn quá ngưỡng an toàn $\rightarrow$ **trả ngay `401 Unauthorized` / `403 Forbidden` / `503 Service Unavailable`** (tuyệt đối không fail-open).
- **Mixed Gateway Mode**: REST `/api/*` dùng JWT/Cookie người dùng (trừ `[AllowAnonymous]`); mọi endpoint gRPC S2S bắt buộc đi qua xác thực liên dịch vụ (`GrpcServerAuthInterceptor`).

---

## 4. Giới Hạn Tải `30 MB / 60s` & Whitelist `EInterServiceIdentity`

- `GrpcMaxMessageSizeBytes: 31457280` (**30 MB**), `GrpcTimeoutSeconds: 60` (**60 giây**) đồng bộ giữa Gateway config, Kestrel, gRPC interceptor và Kubernetes/Envoy.
- Khai báo tường minh `AllowedInterServiceIdentities` (`EInterServiceIdentity.AccountService`, `EInterServiceIdentity.TrackerService`) và hỗ trợ `InterServiceAuthMode`: `"Jwt"` | `"Mtls"` | `"ServiceMesh"`.
- Trong `ServiceMesh`, chỉ tin cậy `InterServiceTrustedProxyIps` (`127.0.0.1,::1`) kết hợp kiểm tra `RawRemoteIp` (chống **XFF Spoofing**) và **SANITIZE_SET** cho header **XFCC (`x-forwarded-client-cert`)**.

---

## 5. Đẩy Log Bất Đồng Bộ Fire-and-Forget & Che Giấu Bí Mật (`NpOn.Observability.Tracker`)

- Kích hoạt `AddTrackerLogPipeline()` + `UseTrackerGatewayLogging()` (`TrackerGatewayLoggingMiddleware` & `TrackerGrpcLoggingInterceptor`) lan truyền W3C `traceparent` + `CorrelationId`.
- `TrackerLogChannelPublisher.TryPublish(...)` đẩy log vào 3 `BoundedChannel` (`Error`/`Warning`/`Normal`) hoàn toàn **non-blocking**, không ném ngoại lệ ra luồng request, có NDJSON WAL fallback.
- Mọi payload/header/query đi qua `SensitiveDataMasker` (`"***"`) trước khi xuất ra kênh log.

---

## 🇻🇳 Bảng Dịch & Mô Tả Thuật Ngữ (Tiếng Anh → Tiếng Việt → Mô Tả Tiếng Việt)

| Thuật ngữ Tiếng Anh | Dịch sang Tiếng Việt | Mô tả Tiếng Việt |
| :--- | :--- | :--- |
| **Asymmetric JWKS Validation** | Xác thực JWT bất đối xứng qua JWKS | Kiểm tra chữ ký `ES256`/`RS256` cục bộ trong RAM bằng khóa công khai tải từ `AccountService`. |
| **BFF (Backend for Frontend)** | Lớp backend theo miền/giao diện | Dịch vụ API tách riêng theo từng miền nghiệp vụ gọi xuống microservices qua Code-First gRPC. |
| **Dual-Pipeline gRPC** | Đường ống gRPC kép | Phục vụ đồng thời REST JSON (`:14023`) và Public gRPC (`:15023`) trên `NpOn.SSO`. |
| **Fail-Closed Policy** | Chính sách từ chối an toàn | Luôn trả `401`/`403`/`503` khi token không hợp lệ hoặc không truy vấn được trạng thái thu hồi. |
| **Mixed Gateway Mode** | Chế độ xác thực hỗn hợp tại Gateway | Cho phép REST `/api` xác thực JWT người dùng nhưng luôn kiểm tra S2S cho mọi lời gọi gRPC. |
| **Monolithic Gateway** | Cổng vào nguyên khối bị phình to | Anti-pattern dồn toàn bộ nghiệp vụ vào một project Gateway duy nhất gây nghẽn deploy. |
| **Push Revocation** | Thu hồi phiên tức thời dạng đẩy | Cập nhật danh sách `sid`/`jti` bị thu hồi qua Redis Pub/Sub + hydration thay cho gRPC đồng bộ. |
| **SANITIZE_SET (XFCC)** | Làm sạch và ghi đè header chứng chỉ | Quy tắc Envoy xóa XFCC giả từ ngoài và chỉ gán danh tính từ kết nối mTLS hợp lệ. |
| **Thin Edge Gateway** | Cổng biên mỏng ở rìa hệ thống | Gateway chỉ đảm nhiệm TLS, WAF, Rate Limit và định tuyến xuống các BFF độc lập. |
| **XFF Spoofing** | Giả mạo IP qua header `X-Forwarded-For` | Kỹ thuật chèn IP giả để vượt kiểm tra proxy nội bộ, chặn bằng `RawRemoteIp` và `KnownProxies`. |
