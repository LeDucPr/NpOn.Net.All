---
name: troubleshooting-diagnostics
description: "Chẩn đoán sự cố đa nền tảng cho NpOn.Net V3 (Linux/macOS/Windows): Connection Pool Starvation, SemaphoreSlim limits, Redis/Dragonfly handshake, JWKS/Push Revocation stale cache, Kafka IP resolution và Docker container memory profiling."
---

# Kỹ Năng Chẩn Đoán & Khắc Phục Sự Cố (`Troubleshooting & Diagnostics Skill`)

Kỹ năng này cung cấp các kịch bản chẩn đoán và khắc phục sự cố runtime đa nền tảng cho toàn bộ hệ thống **NpOn.Net V3**.

---

## 1. Sự Cố Treo Kết Nối Database (`Connection Pool Starvation`)

- **Triệu chứng**: Request gRPC hoặc HTTP timeout, `NpgsqlException: The connection pool has been exhausted` hoặc lỗi chờ kết nối Cassandra/ClickHouse.
- **Nguyên nhân phổ biến**:
  - Quên `await using` / `using` khi mở reader hoặc connection.
  - Không giải phóng `SemaphoreSlim` trong khối `finally`.
- **Cách khắc phục & Giám sát**:
  - Luôn bao bọc `await semaphore.WaitAsync(ct)` với `try { ... } finally { semaphore.Release(); }` trong `NpOn.Data` / `NpOn.Core.Infras`.
  - Kiểm tra số kết nối trên PostgreSQL:
    ```sql
    SELECT count(*), state FROM pg_stat_activity GROUP BY state;
    ```

---

## 2. Sự Cố Xác Thực Biên (`JWKS Refresh` / `Push Revocation` / `Fail-Closed 503`)

- **Triệu chứng**: `NpOn.SSO` trả hàng loạt `401 Unauthorized` sau khi xoay khóa JWT hoặc trả `503 Service Unavailable`.
- **Chẩn đoán**:
  - Kiểm tra `AccountService` có giữ khóa cũ trong `/.well-known/jwks.json` tối thiểu $\ge 2\times$ max access-token TTL (key overlap) hay không.
  - Kiểm tra kết nối giữa `NpOn.SSO` và Redis/Dragonfly: vì chính sách **Fail-Closed**, khi L1 revocation cache miss và Redis gián đoạn vượt ngưỡng, Gateway chủ động từ chối thay vì fail-open.
  - Kiểm tra log single-flight JWKS refresh xem `AccountService` có phản hồi đúng endpoint discovery không.

---

## 3. Sự Cố Sai Lệch Địa Chỉ IP Kafka / RedPanda Trong Container (Đa Nền Tảng)

- **Triệu chứng**: Service log báo `Broker: Broker transport failure` hoặc `Connect to advertised listener failed`.
- **Cách khắc phục đa nền tảng (lấy IP LAN cục bộ không dùng cmdlet chỉ của Windows)**:
  ```bash
  # Linux
  ip -4 route get 1.1.1.1 2>/dev/null | awk '{for(i=1;i<=NF;i++) if($i=="src"){print $(i+1); exit}}'
  # macOS
  ipconfig getifaddr en0 || ipconfig getifaddr en1
  ```
  ```powershell
  # PowerShell đa nền tảng (PS 5.1 & pwsh 7+)
  [System.Net.NetworkInformation.NetworkInterface]::GetAllNetworkInterfaces() |
      Where-Object { $_.OperationalStatus -eq 'Up' -and $_.NetworkInterfaceType -ne 'Loopback' } |
      ForEach-Object { $_.GetIPProperties().UnicastAddresses } |
      Where-Object { $_.Address.AddressFamily -eq 'InterNetwork' -and $_.Address.ToString() -notmatch '^169\.254\.' } |
      Select-Object -First 1 -ExpandProperty Address
  ```
- Kiểm tra cổng đang lắng nghe trên host bằng `ss -tulpn` (Linux) hoặc `lsof -i -P -n` (macOS) hoặc `Get-NetTCPConnection` (Windows).

---

## 4. Sự Cố Rò Rỉ Bộ Nhớ Container (`Container Memory Spill`) & ThreadPool

- **Lệnh giám sát tài nguyên container (chạy đồng nhất trên Linux/macOS/Windows)**:
  ```bash
  docker stats --no-stream --format "table {{.Name}}\t{{.CPUPerc}}\t{{.MemUsage}}\t{{.MemPerc}}"
  ```
- **Ngưỡng RAM tham chiếu**:
  - `sso-gateway` (`NpOn.SSO`): $\le 80 \text{ MiB}$
  - `tracker-service` (`NpOn.TrackerService`): $\le 100 \text{ MiB}$
  - `account-service` (`NpOn.AccountService`): $\le 120 \text{ MiB}$
- Nếu bộ nhớ tăng vọt > 300 MiB hoặc ThreadPool bị nghẽn:
  - Dùng `dotnet-counters monitor` / `dotnet-gcdump` kiểm tra L1 cache không giới hạn dung lượng, `BoundedChannel` backlog, hoặc `.Result`/`.Wait()` gây ThreadPool starvation.
  - Xác minh không ai tắt **Dynamic IL Emit** hoặc rò rỉ `ArrayPool` / `IObjectPoolStore` chưa `Return()` trong `finally`.

---

## 🇻🇳 Bảng Dịch & Mô Tả Thuật Ngữ (Tiếng Anh → Tiếng Việt → Mô Tả Tiếng Việt)

| Thuật ngữ Tiếng Anh | Dịch sang Tiếng Việt | Mô tả Tiếng Việt |
| :--- | :--- | :--- |
| **Connection Pool Starvation** | Cạn kiệt hồ kết nối | Toàn bộ kết nối DB bị giữ kín do quên đóng hoặc rò rỉ Semaphore, khiến request mới timeout. |
| **Container Memory Spill** | Tràn bộ nhớ container | Hiện tượng RAM container tăng bất thường do cache không giới hạn TTL/size hoặc rò rỉ buffer. |
| **Fail-Closed Rejection** | Từ chối an toàn khi mất kết nối | Trạng thái Gateway chủ động trả `503`/`401` khi không thể xác minh thu hồi token từ Redis. |
| **Key Overlap Window** | Cửa sổ chồng lấp khóa JWKS | Khoảng thời gian giữ đồng thời khóa cũ và khóa mới để tránh `401` hàng loạt lúc xoay vòng khóa. |
| **ThreadPool Starvation** | Đói luồng thực thi | Tình trạng nghẽn luồng xử lý ASP.NET Core do gọi đồng bộ `.Result` / `.Wait()` trên tác vụ I/O. |
