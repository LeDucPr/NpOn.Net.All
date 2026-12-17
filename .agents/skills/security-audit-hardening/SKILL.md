---
name: security-audit-hardening
description: "Kỹ năng rà soát và tăng cường bảo mật cho NpOn.Net V3 theo chuẩn OWASP API Top 10 & CWE Top 25: Asymmetric ES256/RS256 JWT + JWKS + Push Revocation (Fail-Closed), chống SQL/CQL Injection, phòng thủ Timing Attack (FixedTimeEquals), Argon2id/PBKDF2, Zero-Trust mTLS/XFCC và kiểm soát DoS."
---

# Kỹ Năng Rà Soát Bảo Mật & Tăng Cường Phòng Thủ (`Security Audit & Hardening Skill`)

Quy chuẩn này dựa trên **OWASP API Security Top 10** và **CWE/SANS Top 25**, áp dụng cho toàn bộ kiến trúc phân tán **NpOn.Net V3**.

---

## 1. Phòng Chống Injection (CWE-89: SQL / CQL / NoSQL / Command Injection)

- **Parameterized Queries**: Mọi câu lệnh SQL/CQL trong `*StorageAdapter` và các DataProvider (`NpOn.Core.Infras`) bắt buộc truyền giá trị qua `INpOnDbCommandParam` (`@param`). **TUYỆT ĐỐI CẤM** nội suy chuỗi dữ liệu đầu vào vào câu lệnh.
- **Dynamic Identifier Whitelisting**: Tên bảng và tên cột động bắt buộc phải khớp whitelist cố định và vượt qua regex `^[a-zA-Z_][a-zA-Z0-9_]*$`.

---

## 2. Xác Thực Bất Đối Xứng, JWKS & Fail-Closed Edge Security (BOLA / BFLA)

- **Asymmetric JWT (`ES256` / `RS256`) + JWKS Discovery**:
  - `AccountService` ký access token ngắn hạn (`5–15 phút`) bằng khóa riêng; Edge Gateway/BFF xác minh cục bộ bằng khóa công khai tải từ `/.well-known/jwks.json` (`NpOn.Security.Jwt`), không phân phối shared symmetric secret ra biên.
  - Kiểm tra đầy đủ `IssuerSigningKey`, `ValidateIssuer`, `ValidateAudience`, `ValidateLifetime`, `ClockSkew <= 5s`, từ chối `alg=none` hoặc thuật toán không hợp lệ.
  - Áp dụng key overlap $\ge 2\times$ max access-token TTL khi xoay `kid`, **Single-Flight Refresh**, và giữ **last-known-good JWKS** cho Static Stability.
- **Push Revocation & Fail-Closed Policy**:
  - Thu hồi phiên (`sid`/`jti`) qua Transactional Outbox $\rightarrow$ Redis Pub/Sub $\rightarrow$ L1 bounded cache tại Gateway kèm Redis hydration khi cold-start/reconnect.
  - **Fail-Closed bắt buộc**: Mọi lỗi token hoặc khi L1 miss mà Redis không khả dụng quá ngưỡng đều phải trả `401`/`403`/`503` — tuyệt đối không fail-open.
- **Phòng thủ Timing Attack (CWE-208) & Mật khẩu**:
  - Dùng **Argon2id** (hoặc **PBKDF2** SHA256/SHA512 nhiều vòng + salt ngẫu nhiên riêng từng tài khoản).
  - So sánh hash, secret hoặc reset token bắt buộc bằng `CryptographicOperations.FixedTimeEquals(...)` (cấm `==` hay `SequenceEqual`).

---

## 3. Zero-Trust S2S, Service Mesh & Bảo Vệ Dữ Liệu Truyền Tải

- **Strict S2S Auth & `EInterServiceIdentity` Whitelist**:
  - Hỗ trợ `Jwt`, `Mtls` (Option 3A), và `ServiceMesh` (Option 3B Envoy Sidecar với `h2c` trên `127.0.0.1` + `SANITIZE_SET` header XFCC).
  - Kiểm tra IP TCP socket gốc (`RawRemoteIp`) và giới hạn `KnownProxies` tại Gateway để chống **XFF Spoofing**.
- **DataProtection Keys & Secret Masking**:
  - Khóa DataProtection mount qua volume riêng phân quyền hạn chế (`chmod 600`).
  - Chuỗi kết nối, private key, mật khẩu truyền qua EnvVars / Secrets Manager; mọi log phải đi qua `SensitiveDataMasker` (`"***"`).

---

## 4. Chống DoS, Connection Starvation & Poison Message (CWE-400)

- **Connection Throttling**: Mọi kết nối DB đi qua `SemaphoreSlim` (kết hợp `try ... finally { Release(); }`).
- **Payload & Timeout Bounds**: Giới hạn `30 MB` (`31,457,280` bytes) và `60s` trên Gateway, gRPC client/server và Envoy.
- **Rate Limiting & Circuit Breaker**: Áp dụng Rate Limiter theo IP/Token tại `NpOn.SSO` và Circuit Breaker + Exponential Backoff giới hạn retry trên gRPC/Telemetry để tránh Retry Storm.
- **Dead Letter Queue (DLQ)**: Sau tối đa 3 lần retry thất bại trong Kafka/RabbitMQ, đẩy message độc sang DLQ và kích hoạt cảnh báo.

---

## 🇻🇳 Bảng Dịch & Mô Tả Thuật Ngữ (Tiếng Anh → Tiếng Việt → Mô Tả Tiếng Việt)

| Thuật ngữ Tiếng Anh | Dịch sang Tiếng Việt | Mô tả Tiếng Việt |
| :--- | :--- | :--- |
| **Asymmetric JWT (ES256 / RS256)** | JWT chữ ký bất đối xứng | Dùng khóa riêng để ký tại dịch vụ định danh và khóa công khai JWKS để kiểm chứng tại Gateway. |
| **BOLA / BFLA** | Lỗ hổng phân quyền mức đối tượng / chức năng | Nhóm rủi ro hàng đầu OWASP API khi người dùng truy cập trái phép tài nguyên hoặc API quản trị. |
| **Dead Letter Queue (DLQ)** | Hàng đợi thư chết | Hàng đợi cách ly message hỏng sau 3 lần retry thất bại để tránh nghẽn consumer. |
| **Fail-Closed Policy** | Chính sách từ chối an toàn | Trả ngay `401`/`403`/`503` khi không xác minh được token hoặc mất kết nối kho thu hồi. |
| **FixedTimeEquals** | So sánh thời gian hằng số | Hàm mật mã so sánh mảng byte trong thời gian cố định nhằm triệt tiêu Timing Attack (CWE-208). |
| **Parameterized Query** | Truy vấn gắn tham số an toàn | Tách biệt cấu trúc SQL/CQL khỏi dữ liệu đầu vào để chặn hoàn toàn CWE-89 Injection. |
| **SANITIZE_SET (XFCC)** | Làm sạch và ghi đè header chứng chỉ | Chính sách Envoy xóa XFCC giả mạo từ bên ngoài trước khi gắn danh tính mTLS thật. |
| **XFF Spoofing** | Giả mạo IP qua header `X-Forwarded-For` | Kỹ thuật chèn IP nội bộ giả nhằm vượt mặt kiểm tra nguồn tin cậy của proxy. |
