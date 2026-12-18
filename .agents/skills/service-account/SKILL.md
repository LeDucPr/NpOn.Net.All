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
  - Lắng nghe gRPC HTTP/2 tại cổng `40004` và HTTP nội bộ chuẩn tại cổng `40104` (CHỈ giữ chuẩn OIDC `/.well-known/jwks.json`, `/healthz*`, `/metrics` — **cấm** thêm endpoint ad-hoc HTTP JSON `/internal/*`; toàn bộ snapshot/catalog sync đi qua Pure Code-First gRPC gắn `[InterServiceOnly]` từ `NpOn.Grpc.Auth`).
  - Kế thừa `GrpcWorkerProgram` (`NpOn.Hosting.AspNetCore`) — không kéo thừa MVC Controllers hay `tusdotnet`.
  - Giao tiếp bằng **100% Pure Code-First gRPC** (`protobuf-net.Grpc`) qua 5 shared contract packages: `NpOn.AccountEnum`, `NpOn.ShareAccountConstant` (chứa `AccountPermissionCodes` host-agnostic dùng chung với `NpOn.SSO`), `NpOn.AccountServiceCommand`, `NpOn.AccountServiceReadModel`, `NpOn.IAccountService`.
  - Defense-in-depth gRPC dùng `NpOn.Security.Grpc` + `NpOn.Security.EdgeSync` + `NpOn.EdgeAuth.RabbitMq`, gắn cùng mã logic `[PermissionController(AccountPermissionCodes.*, ...)]` với `NpOn.SSO`; cấu hình `EdgeSecurityOptions` tự kế thừa `JwtIssuerOptions.Issuer`/`Audience` khi không override riêng.
  - `AccountServiceReadinessCheck` bắt buộc xác minh đủ `catalogClient.Count > 0`, `bootstrapState.IsReady`, `revocationCache.IsHydrated`, `!revocationCache.IsCapacityExceeded`, freshness (`MaxStaleWindowSeconds`), và `jwksKeyProvider.HasCachedSigningKeys`.
  - Whitelist danh tính liên dịch vụ `AllowedInterServiceIdentities`: `Sso`, `AccountService` (giới hạn `30 MB` / `60s`).
  - Domain Entity (`Account`, `AccountInfo`, `AccountGroup`, `AccountLogin`) và ReadModel ánh xạ tốc độ cao qua **Dynamic IL Emit** + `IObjectPoolStore`.

---

## 2. Database-per-Service Ownership, Atomic Lua Redis & Lock-Free Saga

- **`AccountService` làm chủ hoàn toàn cơ sở dữ liệu PostgreSQL `account`:**
  - Toàn bộ schema DDL, migration scripts cục bộ (kèm `PostgresSagaMigrations.ReadCoreMigrationSql()` làm embedded fallback từ `NpOn.Saga.Postgres`), và các câu truy vấn SQL parameterized nằm trong `NpOn.AccountService/Catalog/` (`account_queries.seed.sql` + `account_queries.db` được kiểm chứng SHA-256 qua `build-query-catalogs.sh --verify-only`).
  - **Tuyệt đối không** phụ thuộc dịch vụ catalog SQL bên ngoài lúc chạy — đảm bảo triển khai độc lập và **Static Stability**.
- **Thực thi qua Unified UDAL (`NpOn.Data.Postgres` & `NpOn.Data.Redis`):**
  - PostgreSQL: mọi truy vấn đi qua `IPostgresFactoryWrapper` với `SemaphoreSlim` throttling, `.AddParameterValue(name, value)` gõ mạnh (chống CWE-89), `IObjectPoolStore`, và **Dynamic IL Emit**.
  - Redis/Dragonfly: mọi thao tác nguyên tử (`INCRBY`/`HSET`/`SADD`/`ZADD` + TTL) thực thi bằng **Atomic Lua Scripts (`ScriptEvaluateAsync`)** qua `IRedisAtomicOperations` với `ERedisExpiryMode` (`Always`/`WhenNoExpiry`) — **0** lời gọi 2 bước `KeyExpireAsync` dễ sinh immortal key khi crash.
- **Cấm Redis Distributed Lock & Đảm Bảo Thứ Tự Commit Saga (`AGENTS.md` §6):**
  - **Tuyệt đối cấm** Redis `SET NX` polling distributed lock hoặc sync-over-async `Dispose()` (`.GetAwaiter().GetResult()`). Dùng PostgreSQL transactional advisory lock (`pg_advisory_xact_lock` qua `WithLock(...)`) + **OCC (`WHERE version = @expected_version`)** bên trong Saga transaction, kết hợp `KeyedStripedLockPool` (256 stripes cố định, **zero** unbounded `static ConcurrentDictionary<string, SemaphoreSlim>` leak).
  - Mọi cập nhật version Redis (`AdvanceAccountPermissionVersionAsync` / `AdvancePermissionCatalogVersionAsync`) **bắt buộc thực hiện sau khi `saga.CommitAsync(...)` thành công** (không bao giờ đột biến Redis trước khi PostgreSQL commit); reconcile/healing chạy ngoài khóa với mức song song giới hạn (`MaxDegreeOfParallelism = 8`).
  - Giữ các lớp repository/service tách gọn theo trách nhiệm (`AccountTokenAndPermissionRedisRepository` 5 partial: `Base`, `Permissions`, `Sessions`, `Snapshot`, `InMemoryStore`; `AccountPermissionService` 3 partial + `KeyedStripedLockPool`).

---

## 3. Phát Hành Asymmetric JWT, JWKS & Push Revocation (`NpOn.Saga` Outbox)

1. **Asymmetric JWT (`ES256` / `RS256`) & `/.well-known/jwks.json`**:
   - Phát hành short-lived Access Token (`5–15 phút`) gắn `kid`, `sid`, `jti`, roles/scopes và `perm_ver` (policy-versioned permission snapshot).
   - Công bố khóa công khai qua `/.well-known/jwks.json`; khi xoay vòng khóa, duy trì khóa cũ tối thiểu **`>= 2x` max access-token TTL** (Key Overlap Grace Period).
2. **Push Revocation & Transactional Outbox (Zero Per-Request Edge gRPC)**:
   - Khi logout, khóa tài khoản, đổi mật khẩu hoặc cập nhật ngoại lệ quyền: `AccountService` ghi `EdgeAuthInvalidationEvent` vào **Transactional Outbox** (`NpOn.Saga` + `NpOn.Saga.Postgres`) trong **cùng ACID transaction** với thay đổi DB.
   - `SagaOutboxRelayWorker` (exponential backoff + ±20% bounded jitter, chuẩn `IOptions<T>` + `IValidateOptions<T>` + `ValidateOnStart()`) đẩy sự kiện lên RabbitMQ fanout (`npon.edge.auth.invalidation`) để `NpOn.SSO` và các replica cập nhật tức thời L1 $O(1)$ cache qua shared adapter `NpOn.EdgeAuth.RabbitMq`.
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
| **Atomic Lua Redis Script** | Kịch bản Lua nguyên tử trên Redis | Thực thi ghi và đặt TTL nguyên tử qua `ScriptEvaluateAsync` (`IRedisAtomicOperations`), không dùng `KeyExpireAsync` rời. |
| **Database-per-Service Ownership** | Quyền sở hữu CSDL riêng theo dịch vụ | `AccountService` tự sở hữu schema, migration và câu SQL nội tại của mình trên PostgreSQL. |
| **Dual-Write** | Ghi kép không nguyên tử | Lỗi lưu DB thành công nhưng gửi broker thất bại; ngăn chặn bằng Transactional Outbox. |
| **Fire-and-Forget** | Gửi bất đồng bộ không chờ phản hồi | Đẩy audit/log sang `TrackerService` qua channel RAM mà không chặn luồng đăng nhập. |
| **FixedTimeEquals** | So sánh thời gian hằng số | Hàm `CryptographicOperations.FixedTimeEquals` ngăn tấn công dò bí mật qua chênh lệch thời gian. |
| **Host-Agnostic Permission Code** | Mã quyền logic độc lập với Host | Hằng số `AccountPermissionCodes.*` dùng chung giữa `NpOn.SSO` và `AccountService`. |
| **Key Overlap Grace Period** | Thời gian chồng lấp khóa JWKS | Duy trì đồng thời khóa công khai cũ và mới ($\ge 2\times$ TTL) khi xoay vòng `kid`. |
| **Push Revocation** | Thu hồi phiên tức thời dạng đẩy | Phát sự kiện thu hồi qua Outbox + RabbitMQ fanout (`NpOn.EdgeAuth.RabbitMq`) tới Gateway để vô hiệu hóa token tức thời. |
| **Striped Lock Pool (`KeyedStripedLockPool`)** | Hồ khóa phân dải cố định | Nhóm 256 `SemaphoreSlim` cố định thay thế `ConcurrentDictionary<string, SemaphoreSlim>` vô hạn và Redis `SET NX` lock. |
| **Transactional Outbox / Inbox** | Hộp thư đi / đến gắn giao dịch | Đảm bảo nhất quán sự kiện Saga và Idempotency khi cập nhật trạng thái tài khoản/phiên. |
