---
name: service-account
description: "Quy chuẩn kiến trúc, bảo mật và dữ liệu cho NpOn.AccountService trong NpOn.Net V3: Database-per-Service Ownership (tự sở hữu SQL/migrations PostgreSQL), Pure Code-First gRPC (NpOn.IAccountService), phát hành Asymmetric ES256/RS256 JWT + JWKS, Push Revocation qua Transactional Outbox, Argon2id/PBKDF2 + FixedTimeEquals và Fire-and-Forget tới TrackerService."
---

# Kỹ Năng Thiết Kế & Vận Hành `Account` (`Account Service Skill`)

Tài liệu này quy định các tiêu chuẩn bắt buộc khi phát triển, bảo trì hoặc kiểm định **dịch vụ định danh, phiên & phân quyền (`NpOn.AccountService`)** trong hệ sinh thái **NpOn.Net V3**.

---

## 1. Trách Nhiệm Cốt Lõi & Topology Dịch Vụ (`NpOn.AccountService`)

- **Phạm vi nghiệp vụ**: Quản lý tài khoản (`AccountInfoService`), xác thực & phát hành token/JWKS (`AuthenticationService`), nhóm tài khoản (`AccountGroupService`), và phân quyền (`AccountPermissionService`).
- **Host & Hợp đồng Pure Code-First gRPC (`GrpcWorkerProgram`)**:
  - Lắng nghe gRPC HTTP/2 tại cổng `40004`, kế thừa `GrpcWorkerProgram` (`NpOn.Hosting.AspNetCore`) — không kéo thừa MVC Controllers hay `tusdotnet`.
  - Giao tiếp bằng **100% Pure Code-First gRPC** (`protobuf-net.Grpc`) qua 5 shared contract packages: `NpOn.AccountEnum`, `NpOn.ShareAccountConstant`, `NpOn.AccountServiceCommand`, `NpOn.AccountServiceReadModel`, `NpOn.IAccountService`.
  - Whitelist danh tính liên dịch vụ `AllowedInterServiceIdentities`: `Sso`, `AccountService`, `TrackerService` (giới hạn `30 MB` / `60s`).
  - Domain Entity (`Account`, `AccountInfo`, `AccountGroup`, `AccountLogin`) và ReadModel ánh xạ tốc độ cao qua **Dynamic IL Emit** + `IObjectPoolStore`.

---

## 2. Database-per-Service Ownership (Tự Sở Hữu Schema & Parameterized SQL)

- **`AccountService` làm chủ hoàn toàn cơ sở dữ liệu PostgreSQL `account`:**
  - Toàn bộ schema DDL, migration scripts cục bộ, và các câu truy vấn SQL parameterized (`AuthenServiceQueryCode`, `AccountServiceQueryCode`, `AccountPermissionServiceQueryCode`, `AccountGroupServiceCode`) nằm trực tiếp trong repository/folder của `Account` (hằng số compile-time hoặc embedded `.sql` resources + `NpOnDbExecuteCommand`).
  - **Tuyệt đối không** phụ thuộc dịch vụ catalog SQL bên ngoài lúc chạy để lấy câu lệnh hoặc kiểu tham số — đảm bảo triển khai độc lập và **Static Stability**.
- **Thực thi qua Unified UDAL (`NpOn.Data.Postgres`):**
  - Mọi truy vấn đi qua `IPostgresFactoryWrapper` với `SemaphoreSlim` throttling, `.AddParameterValue(name, value)` gõ mạnh (chống CWE-89), `IObjectPoolStore` (`NpOnWrapperResult`), và **Dynamic IL Emit** (`ToList<T>()`, `ToFirstOrDefault<T>()`).

---

## 3. Phát Hành Asymmetric JWT, JWKS & Push Revocation (`NpOn.Saga` Outbox)

1. **Asymmetric JWT (`ES256` / `RS256`) & `/.well-known/jwks.json`**:
   - Phát hành short-lived Access Token (`5–15 phút`) gắn `kid`, `sid`, `jti`, roles/scopes và `perm_ver` (policy-versioned permission snapshot).
   - Công bố khóa công khai qua `/.well-known/jwks.json`; khi xoay vòng khóa, duy trì khóa cũ tối thiểu **`>= 2x` max access-token TTL** (Key Overlap Grace Period).
2. **Push Revocation & Transactional Outbox (Zero Per-Request Edge gRPC)**:
   - Khi logout, khóa tài khoản, đổi mật khẩu hoặc cập nhật ngoại lệ quyền: `AccountService` ghi `SessionRevokedEvent` / `AccountDisabledEvent` / `PermissionUpdatedEvent` vào **Transactional Outbox** (`NpOn.Saga` + `NpOn.Saga.Postgres`) trong **cùng ACID transaction** với thay đổi DB.
   - Relay đẩy sự kiện lên Redis/Dragonfly Pub/Sub kèm khóa bền vững có TTL để `NpOn.SSO` (và mọi BFF) cập nhật tức thời L1/Redis snapshot.
   - Lịch sử đăng nhập/đăng xuất bất đồng bộ đi qua Kafka / RabbitMQ (`NpOn.Messaging.*`).

---

## 4. Đẩy Log Bất Đồng Bộ Fire-and-Forget Tới `TrackerService`

- Tích hợp `NpOn.Observability.Tracker` + Pure Code-First client `NpOn.ITrackerService` (`:40003`) và/hoặc `IZeroMqTwoWayFactory`.
- Mọi sự kiện đăng nhập, đổi mật khẩu, khóa tài khoản (`SecurityAudit`) hoặc ngoại lệ đẩy qua `ITelemetryLogPublisher.TryPublish(...)` (**Fire-and-Forget**), không `await` ghi ClickHouse đồng bộ trên luồng xác thực.
- Tuyệt đối không ghi mật khẩu thô, private key, JWT hay refresh token vào log (đi qua `SensitiveDataMasker`).

---

## 5. Bảo Mật Mật Khẩu & Phòng Thủ Timing Attack (`Argon2id` / `PBKDF2` + `FixedTimeEquals`)

- Mọi luồng tạo/đổi mật khẩu mới dùng **Argon2id** (hoặc **PBKDF2** với `HashAlgorithmName.SHA256`/`SHA512`, số vòng lặp cao và **salt ngẫu nhiên riêng từng tài khoản**); tuyệt đối cấm MD5/SHA1 trần.
- Khi so sánh hash mật khẩu, API secret, HMAC hoặc reset token: **BẮT BUỘC** dùng `CryptographicOperations.FixedTimeEquals(expectedBytes, actualBytes)` (chống Timing Attack CWE-208).
- Luôn tuân thủ **Optimistic Concurrency Control (`WHERE version = @expected_version`)** và Inbox Causality Guard cho các giao dịch Saga.

---

## 🇻🇳 Bảng Dịch & Mô Tả Thuật Ngữ (Tiếng Anh → Tiếng Việt → Mô Tả Tiếng Việt)

| Thuật ngữ Tiếng Anh | Dịch sang Tiếng Việt | Mô tả Tiếng Việt |
| :--- | :--- | :--- |
| **Argon2id** | Thuật toán băm mật khẩu Argon2id | Thuật toán băm mật khẩu hiện đại kháng GPU/ASIC với bộ nhớ và độ phức tạp cấu hình được. |
| **Asymmetric JWT (ES256 / RS256)** | JWT chữ ký khóa bất đối xứng | `AccountService` ký token bằng khóa riêng và công bố khóa công khai qua `/.well-known/jwks.json`. |
| **Database-per-Service Ownership** | Quyền sở hữu CSDL riêng theo dịch vụ | `AccountService` tự sở hữu schema, migration và câu SQL nội tại của mình trên PostgreSQL. |
| **Dual-Write** | Ghi kép không nguyên tử | Lỗi lưu DB thành công nhưng gửi broker thất bại; ngăn chặn bằng Transactional Outbox. |
| **Fire-and-Forget** | Gửi bất đồng bộ không chờ phản hồi | Đẩy audit/log sang `TrackerService` qua channel RAM mà không chặn luồng đăng nhập. |
| **FixedTimeEquals** | So sánh thời gian hằng số | Hàm `CryptographicOperations.FixedTimeEquals` ngăn tấn công dò bí mật qua chênh lệch thời gian. |
| **Key Overlap Grace Period** | Thời gian chồng lấp khóa JWKS | Duy trì đồng thời khóa công khai cũ và mới ($\ge 2\times$ TTL) khi xoay vòng `kid`. |
| **Push Revocation** | Thu hồi phiên tức thời dạng đẩy | Phát sự kiện thu hồi qua Outbox + Redis Pub/Sub tới Gateway để vô hiệu hóa token ngay lập tức. |
| **Transactional Outbox / Inbox** | Hộp thư đi / đến gắn giao dịch | Đảm bảo nhất quán sự kiện Saga và Idempotency khi cập nhật trạng thái tài khoản/phiên. |
