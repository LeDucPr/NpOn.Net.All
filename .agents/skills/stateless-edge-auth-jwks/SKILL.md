---
name: stateless-edge-auth-jwks
description: "Quy chuẩn Stateless Edge Auth trong NpOn.Platform (NpOn.Security.Jwt) & NpOn.SSO: Asymmetric JWT (ES256/RS256) + JWKS rotation (single-flight refresh, key overlap, last-known-good), Push Revocation qua Transactional Outbox + Redis Pub/Sub + hydration, perm_ver snapshot, và chính sách Fail-Closed tuyệt đối."
---

# Kỹ Năng Xác Thực Biên Không Trạng Thái (`Stateless Edge Auth & JWKS Skill`)

Kỹ năng này chuẩn hóa kiến trúc bảo mật tại cổng biên (**Edge Gateway / BFF**) trong **NpOn.Net V3**, loại bỏ hoàn toàn các cuộc gọi gRPC xác thực/phân quyền đồng bộ trên từng request và bảo đảm **Static Stability** + **Fail-Closed Policy**.

---

## 1. Kiến Trúc Tổng Thể: Zero Per-Request Auth gRPC

```text
  [AccountService] ──(1. Asymmetric ES256/RS256 JWT + perm_ver)──▶ [Client]
        │                                                              │
        ├─(2. /.well-known/jwks.json)──────────────────────────────────┤
        │                                                              ▼
        └─(3. Outbox -> Redis Pub/Sub: SessionRevoked / PermUpdated)──▶ [NpOn.SSO / BFF]
                                                                       (NpOn.Security.Jwt:
                                                                        Local JWKS Verify +
                                                                        L1/Redis Revocation
                                                                        -> Fail-Closed!)
```

---

## 2. Xác Thực Bất Đối Xứng (Asymmetric ES256 / RS256) & JWKS Rotation

1. **Loại bỏ Shared Symmetric Secret**:
   - `AccountService` ký **short-lived Access Token** (`5–15 phút`) bằng khóa riêng tư (`ES256` hoặc `RS256`) gắn `kid` (Key ID).
   - Gateway (`NpOn.SSO`) và mọi BFF xác minh chữ ký cục bộ bằng khóa công khai tải từ `/.well-known/jwks.json` thông qua `NpOn.Security.Jwt`. Không phân phối khóa bí mật ký token ra ngoài `AccountService`.
2. **An Toàn Xoay Vòng Khóa & Static Stability**:
   - **Key Overlap Grace Period**: Khi xoay vòng `kid` mới, `AccountService` phải giữ khóa công khai cũ trong JWKS tối thiểu **`>= 2x` max access-token TTL** để mọi token đang lưu hành không bị từ chối oan.
   - **Single-Flight JWKS Refresh**: Khi gặp `kid` chưa có trong cache, gộp mọi yêu cầu làm mới đồng thời vào **một lời gọi duy nhất** (kèm rate-limit cooldown) nhằm chống thundering herd làm sập `AccountService`.
   - **Last-Known-Good Fallback**: Luôn giữ bản JWKS hợp lệ gần nhất trong RAM để Gateway tiếp tục xác minh chữ ký các token hiện hành nếu `AccountService` tạm thời không phản hồi.

---

## 3. Push Revocation, Transactional Outbox & Cold-Start Hydration

- **Loại bỏ RPC kiểm tra phiên mỗi request**: Tuyệt đối **không** gọi `GetLogonInfoBySessionId` hay `CheckPermission` qua gRPC đồng bộ trong `TokenValidationMiddleware` / `PermissionValidationMiddleware`.
- **Luồng thu hồi tức thời (Push Revocation)**:
  1. Khi đăng xuất, khóa tài khoản, đổi mật khẩu hoặc thu hồi phiên, `AccountService` ghi `SessionRevokedEvent` / `AccountDisabledEvent` vào **Transactional Outbox** (`NpOn.Saga`) trong **cùng transaction DB** với nghiệp vụ.
  2. Relay đẩy sự kiện lên Redis/Dragonfly Pub/Sub kèm khóa bền vững có TTL bằng thời gian sống tối đa của access token (`revoked:sid:{sid}` / `revoked:jti:{jti}`).
  3. Gateway (`NpOn.SSO`) cập nhật vào **L1 Bounded Revocation Cache** trong RAM theo thời gian thực.
  4. **Cold-Start & Reconnect Hydration**: Khi Pod mới khởi động hoặc kết nối Redis Pub/Sub vừa nối lại, thực hiện tra cứu/nạp từ Redis để không bao giờ bỏ sót sự kiện thu hồi xảy ra trong lúc mất kết nối.

---

## 4. Claims, `perm_ver` Snapshot & Chính Sách Fail-Closed Tuyệt Đối

1. **Claims + Policy-Versioned Permission Snapshot (`perm_ver`)**:
   - Nhúng roles/scopes gọn và `perm_ver` vào JWT; **không** gọi RPC đồng bộ danh sách controller khi Gateway startup (tránh rolling-deploy race).
   - Các thay đổi ngoại lệ phân quyền phát qua `PermissionUpdatedEvent` tới Redis/L1 snapshot; nếu `perm_ver` trong token lệch với snapshot mới hơn, làm mới snapshot từ Redis hoặc trả `401`/`403` để client refresh token.
2. **Chính sách Fail-Closed Bắt Buộc**:
   - Nếu chữ ký sai, `alg` không hợp lệ, thiếu `kid`, token hết hạn, `ClockSkew > 5s`, hoặc `sid`/`jti` nằm trong danh sách thu hồi $\rightarrow$ **trả ngay `401 Unauthorized` / `403 Forbidden`**.
   - Nếu L1 revocation cache miss (hoặc quá ngưỡng stale sau mất kết nối Pub/Sub) **và** không truy cập được Redis để xác minh $\rightarrow$ **bắt buộc Fail-Closed (`401` hoặc `503 Service Unavailable`)** — **tuyệt đối không fail-open**.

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
| **JWKS (JSON Web Key Set)** | Tập khóa công khai xác thực JWT | Endpoint chuẩn (`/.well-known/jwks.json`) công bố khóa công khai phục vụ kiểm tra chữ ký tại biên. |
| **Key Overlap Grace Period** | Khoảng thời gian chồng lấp khóa | Thời gian duy trì đồng thời khóa cũ và khóa mới (`>= 2x` TTL) khi xoay vòng `kid`. |
| **Last-Known-Good Fallback** | Dự phòng bản khóa hợp lệ gần nhất | Giữ lại bộ JWKS hợp lệ trước đó trong RAM để Gateway không gián đoạn khi dịch vụ phát hành gặp sự cố ngắn. |
| **Policy-Versioned Snapshot (`perm_ver`)** | Ảnh chụp quyền gắn phiên bản chính sách | Số phiên bản quyền nhúng trong JWT để phát hiện lệch quyền và cập nhật snapshot không cần gọi RPC mỗi request. |
| **Push Revocation** | Thu hồi phiên tức thời dạng đẩy | Phát sự kiện hủy phiên từ Outbox qua Redis Pub/Sub tới bộ nhớ đệm Edge Gateway. |
| **Single-Flight Refresh** | Làm mới hợp nhất một luồng | Cơ chế gom nhiều luồng cùng yêu cầu tải JWKS khi gặp `kid` mới thành đúng một request duy nhất. |
| **Thundering Herd** | Hiệu ứng dồn tải bầy đàn | Tình huống hàng nghìn request đồng thời đánh vào endpoint JWKS khi khóa mới vừa xoay vòng. |
