---
name: stateless-edge-auth-jwks
description: "Quy chuẩn Stateless Edge Auth trong NpOn.Platform (NpOn.Security.Jwt, NpOn.Security.Grpc, NpOn.Security.EdgeSync) & NpOn.SSO: Asymmetric JWT (ES256/RS256) + JWKS rotation (single-flight refresh, HasCachedSigningKeys zero-alloc, cold-start cooldown, key overlap, last-known-good), Push Revocation qua Transactional Outbox + RabbitMQ fanout (NpOn.EdgeAuth.RabbitMq) + L1 O(1) overlay cache + hydration, host-agnostic logical permission codes, và chính sách Fail-Closed tuyệt đối."
---

# Kỹ Năng Xác Thực Biên Không Trạng Thái (`Stateless Edge Auth & JWKS Skill`)

Kỹ năng này chuẩn hóa kiến trúc bảo mật tại cổng biên (**Edge Gateway / BFF**) và xác thực gRPC tuyến hai trong **NpOn.Net V3**, tách rạch ròi 3 package nền tảng (`NpOn.Security.Jwt`, `NpOn.Security.Grpc`, `NpOn.Security.EdgeSync`), loại bỏ hoàn toàn các cuộc gọi gRPC xác thực/phân quyền đồng bộ trên từng request và bảo đảm **Static Stability** + **Fail-Closed Policy**.

---

## 1. Phân Tách 3 Gói Bảo Mật Trên `NpOn.Platform` & Zero Per-Request Auth gRPC

```text
  [AccountService] ──(1. Asymmetric ES256/RS256 JWT + perm_ver)──▶ [Client]
        │                                                              │
        ├─(2. /.well-known/jwks.json)──────────────────────────────────┤
        ├─(3. gRPC GetEdgeAuthSnapshotAsync — Cold-Start Hydration)────┤
        │                                                              ▼
        └─(4. Outbox -> RabbitMQ fanout: NpOn.EdgeAuth.RabbitMq)──────▶ [NpOn.SSO / BFF]
                                                                       (NpOn.Security.Jwt:
                                                                        Local JWKS + O(1) L1 Overlay
                                                                        + NpOn.Security.EdgeSync
                                                                        -> Fail-Closed!)
```

- **`NpOn.Security.Jwt`** *(phụ thuộc `NpOn.Core` + `protobuf-net`, **zero `NpOn.Grpc`**)*: Xác thực JWKS bất đối xứng thuần (`IJwksKeyProvider` / `JwksKeyProvider`), `ITokenRevocationCache` (`InMemoryTokenRevocationCache`), `IEdgePermissionEvaluator` (`FailClosedEdgePermissionEvaluator`), `[PermissionController("logical.code")]`, `TokenValidationMiddleware`, `PermissionValidationMiddleware`.
- **`NpOn.Security.Grpc`** *(phụ thuộc `NpOn.Grpc` + `NpOn.Security.Jwt`)*: `GrpcPermissionAuthorizationInterceptor` và `AddNpOnGrpcAuthorization(...)` — bảo vệ gRPC tuyến hai trên `NpOn.SSO` và `AccountService` (không ép consumer REST thuần kéo `NpOn.Grpc`).
- **`NpOn.Security.EdgeSync`** *(phụ thuộc `NpOn.Security.Jwt`, **zero `NpOn.Grpc`**)*: `EdgeAuthSyncHostedService` (kế thừa `BackgroundService`, **không** gắn vào `StartAsync` startup abort token, dùng `IEdgeAuthSnapshotClient.IsConfigured`), `PermissionCatalogSyncService`, và các port `IEdgeAuthSnapshotClient` / `IEdgeAuthInvalidationTransport` / `IPermissionCatalogSyncTransport`.
- **`NpOn.EdgeAuth.RabbitMq`** *(shared adapter trong `NpOn.Net.V3/src/Shared/`, **zero DB drivers**)*: Triển khai duy nhất `RabbitMqEdgeAuthInvalidationTransport` cho `NpOn.SSO` và `AccountService` (**cấm** dùng trong `TrackerService`).

---

## 2. Xác Thực Bất Đối Xứng (Asymmetric ES256 / RS256) & JWKS Rotation

1. **Loại bỏ Shared Symmetric Secret & Hardcoded Cluster DNS**:
   - `AccountService` ký **short-lived Access Token** (`5–15 phút`) bằng khóa riêng tư (`ES256` hoặc `RS256`) gắn `kid` (Key ID).
   - `EdgeSecurityOptions.JwksUri` mặc định `string.Empty` (config-driven, không nhúng cứng DNS `cluster.local` trong thư viện; `IValidatableObject` từ chối URI sai định dạng).
   - Gateway (`NpOn.SSO`) và mọi BFF xác minh chữ ký cục bộ bằng khóa công khai tải từ `/.well-known/jwks.json` thông qua `NpOn.Security.Jwt`.
2. **An Toàn Xoay Vòng Khóa, Zero-Alloc Check & Chống Bão Cold-Start**:
   - **Key Overlap Grace Period**: Khi xoay vòng `kid` mới, giữ khóa công khai cũ tối thiểu **`>= 2x` max access-token TTL** (`KeyOverlapRetentionSeconds = 1800`).
   - **`IJwksKeyProvider.HasCachedSigningKeys` (Zero-Alloc)**: Thuộc tính kiểm tra khóa trong RAM không cấp phát `List<SecurityKey>`, dùng bởi `TokenValidationMiddleware` và `GrpcPermissionAuthorizationInterceptor` để triệt tiêu gọi kép `GetSigningKeysAsync` mỗi request.
   - **Single-Flight Refresh + Cold-Start Cooldown**: Gộp các luồng tải JWKS đồng thời thành đúng 1 lời gọi và áp dụng `JwksRefreshCooldownSeconds` ngay cả khi `!hasKeys` sau lần lỗi cold-start đầu tiên — chống bão yêu cầu dội lên `AccountService` đang chết.
   - **Last-Known-Good Fallback**: Luôn giữ bản JWKS hợp lệ gần nhất trong RAM để Gateway tiếp tục xác minh chữ ký khi `AccountService` tạm gián đoạn.

---

## 3. Push Revocation, L1 $O(1)$ Overlay Cache & Cold-Start Hydration

- **Loại bỏ RPC kiểm tra phiên mỗi request**: Tuyệt đối **không** gọi `GetLogonInfoBySessionId` hay `CheckPermission` qua gRPC đồng bộ trong `TokenValidationMiddleware` / `PermissionValidationMiddleware`.
- **Luồng thu hồi & đồng bộ tức thời**:
  1. Khi đăng xuất, khóa tài khoản, đổi mật khẩu hoặc cập nhật quyền, `AccountService` ghi `EdgeAuthInvalidationEvent` vào **Transactional Outbox** (`NpOn.Saga` + `NpOn.Saga.Postgres`) trong cùng ACID transaction, rồi phát qua RabbitMQ fanout (`npon.edge.auth.invalidation`) bằng `NpOn.EdgeAuth.RabbitMq`.
  2. **Zero-Allocation L1 Cache (`FailClosedEdgePermissionEvaluator` & `InMemoryTokenRevocationCache`)**: Push invalidation cập nhật vào **`ConcurrentDictionary` push-overlay + watermark** với độ phức tạp **$O(1)$** và **`GC Gen2 = 0`** (tuyệt đối cấm sao chép toàn bảng và rebuild `FrozenDictionary` theo $O(N)$ khi nhận push event).
  3. **Cold-Start & Reconnect Hydration**: `EdgeAuthSyncHostedService` gọi gRPC `GetEdgeAuthSnapshotAsync` (Pure Code-First gRPC — **không** dùng ad-hoc HTTP JSON `/internal/*`) khi Pod khởi động, khi RabbitMQ `BasicNack`/reconnect, và định kỳ theo `Clamp(MaxStaleWindowSeconds / 2, 1, 120)`.
  4. **Readiness Gate**: `SsoEdgeReadinessCheck` và `AccountServiceReadinessCheck` bắt buộc kiểm tra `revocationCache.IsHydrated`, `!revocationCache.IsCapacityExceeded`, freshness trong `MaxStaleWindowSeconds`, và `jwksKeyProvider.HasCachedSigningKeys` trước khi trả `200 OK` tại `/healthz/ready`.

---

## 4. Host-Agnostic Logical Permission Codes, Precedence & Fail-Closed

1. **Host-Agnostic Logical Permission Codes (`[PermissionController("account.status.change")]`)**:
   - Dùng mã capability logic tường minh, độc lập với tên Assembly/Host (ví dụ `"account.status.change"`, `"account.info.manage"`, `"account.group.manage"`, `"account.permission.manage"`) đồng nhất trên cả `NpOn.SSO` lẫn `NpOn.AccountService` để ngoại lệ quyền `AccountPermissionException` (`Enable`/`Disable`) khớp 100% ở cả 2 lớp phòng thủ.
   - Khi không khai báo `Code`, `PermissionControllerCodeFormatter` tự rơi về `<Host>.<Type>.<Method>` và tôn trọng `[OperationContract(Name = "...")]` trên gRPC.
2. **Thứ Tự Ưu Tiên Thuộc Tính & Deduplication**:
   - **Method-level security thắng Class-level `[AllowAnonymous]`**: `[PermissionController]` / `[PermissionRequired]` / `[InterServiceOnly]` / `[Authorize]` ở mức phương thức luôn ghi đè `[AllowAnonymous]` ở mức lớp trên cả HTTP và gRPC.
   - `TokenValidationMiddleware` kiểm tra `IsPermissionVersionStaleAsync` một lần duy nhất và gắn cờ vào `HttpContext.Items` để `PermissionValidationMiddleware` không tra cứu lặp lại; chỉ miễn kiểm tra token dựa trên metadata `IAllowAnonymous` hoặc `AnonymousPathPrefixes` (không hardcode `/healthz`).
   - `[PermissionRequired]` là tùy chọn tinh chỉnh ở mức action (`actionMask = 0L` khi bỏ qua), nhất quán giữa `PermissionCatalogSyncService`, `PermissionValidationMiddleware` và `GrpcPermissionAuthorizationInterceptor`.
3. **Chính Sách Fail-Closed Bắt Buộc**:
   - Chữ ký sai, `alg` không hợp lệ, thiếu `kid`, thiếu claims V3 (`sub`/`sid`/`jti`/`perm_ver`), hết hạn, `ClockSkew > 5s`, hoặc bị thu hồi $\rightarrow$ **`401 Unauthorized`** (kèm `WWW-Authenticate` khi `perm_ver` cũ).
   - L1 cache chưa hydrate, vượt ngưỡng sức chứa (`IsCapacityExceeded`), quá `MaxStaleWindowSeconds`, hoặc chưa có JWKS key (`!HasCachedSigningKeys`) $\rightarrow$ **bắt buộc Fail-Closed `503 Service Unavailable`** (tuyệt đối không fail-open).
   - `prod-patches.yaml` mặc định `EdgeSecurity__RequireHttpsMetadata: "true"` (chỉ override `"false"` tại `overlays/envoy-mesh` khi Envoy localhost `:15004` kết thúc mTLS, hoặc `overlays/local-dev`).

---

## 5. Kiểm Chứng Bảo Mật (`NpOn.Platform.Tests`)

```bash
# POSIX Bash
dotnet test NpOn.Platform/NpOn.Platform.slnx -c Release --filter "FullyQualifiedName~Jwt|FullyQualifiedName~Revocation|FullyQualifiedName~Jwks"
```

```powershell
# PowerShell (PS 5.1 & pwsh 7+)
dotnet test NpOn.Platform/NpOn.Platform.slnx -c Release --filter "FullyQualifiedName~Jwt|FullyQualifiedName~Revocation|FullyQualifiedName~Jwks"
```

---

## 🇻🇳 Bảng Dịch & Mô Tả Thuật Ngữ (Tiếng Anh → Tiếng Việt → Mô Tả Tiếng Việt)

| Thuật ngữ Tiếng Anh | Dịch sang Tiếng Việt | Mô tả Tiếng Việt |
| :--- | :--- | :--- |
| **Asymmetric JWT (ES256 / RS256)** | JWT chữ ký khóa bất đối xứng | Token ký bằng khóa riêng tại dịch vụ định danh và xác thực bằng khóa công khai tại Edge Gateway. |
| **Cold-Start Hydration** | Nạp trạng thái khi khởi động mới | Đồng bộ danh sách token bị thu hồi từ Redis ngay khi Pod vừa lên hoặc kết nối lại Pub/Sub. |
| **Fail-Closed Policy** | Chính sách từ chối an toàn | Luôn từ chối request (`401`/`503`) khi không thể xác minh chữ ký hoặc mất kết nối kho thu hồi vượt ngưỡng. |
| **Host-Agnostic Permission Code** | Mã quyền logic độc lập với Host | Định danh quyền tường minh (`[PermissionController("account.status.change")]`) dùng chung giữa Gateway và Microservice. |
| **JWKS (JSON Web Key Set)** | Tập khóa công khai xác thực JWT | Endpoint chuẩn (`/.well-known/jwks.json`) công bố khóa công khai phục vụ kiểm tra chữ ký tại biên. |
| **Key Overlap Grace Period** | Khoảng thời gian chồng lấp khóa | Thời gian duy trì đồng thời khóa cũ và khóa mới (`>= 2x` TTL) khi xoay vòng `kid`. |
| **Last-Known-Good Fallback** | Dự phòng bản khóa hợp lệ gần nhất | Giữ lại bộ JWKS hợp lệ trước đó trong RAM để Gateway không gián đoạn khi dịch vụ phát hành gặp sự cố ngắn. |
| **Policy-Versioned Snapshot (`perm_ver`)** | Ảnh chụp quyền gắn phiên bản chính sách | Số phiên bản quyền nhúng trong JWT để phát hiện lệch quyền và cập nhật snapshot không cần gọi RPC mỗi request. |
| **Push-Overlay Cache ($O(1)$)** | Bộ đệm lớp phủ sự kiện đẩy | Cấu trúc `ConcurrentDictionary` overlay + watermark cập nhật invalidation $O(1)$ không rebuild `FrozenDictionary` ($O(N)$). |
| **Push Revocation** | Thu hồi phiên tức thời dạng đẩy | Phát sự kiện hủy phiên từ Outbox qua RabbitMQ fanout (`NpOn.EdgeAuth.RabbitMq`) tới L1 cache tại Edge. |
| **Single-Flight Refresh** | Làm mới hợp nhất một luồng | Cơ chế gom nhiều luồng cùng yêu cầu tải JWKS khi gặp `kid` mới thành đúng một request duy nhất. |
| **Thundering Herd** | Hiệu ứng dồn tải bầy đàn | Tình huống hàng nghìn request đồng thời đánh vào endpoint JWKS khi khóa mới vừa xoay vòng. |
