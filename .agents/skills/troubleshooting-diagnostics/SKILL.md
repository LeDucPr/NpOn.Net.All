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
  - Kiểm tra kết nối giữa `NpOn.SSO`, RabbitMQ fanout (`NpOn.EdgeAuth.RabbitMq`) và gRPC `GetEdgeAuthSnapshotAsync`: vì chính sách **Fail-Closed**, khi L1 cache chưa hydrate, vượt `MaxRevokedEntries`, chưa có khóa JWKS (`!HasCachedSigningKeys`), hoặc stale quá `MaxStaleWindowSeconds` (`300s`), Gateway trả ngay `503` (và `/healthz/ready` chuyển `unready`).
  - Kiểm tra log single-flight JWKS refresh (có cold-start cooldown `JwksRefreshCooldownSeconds = 15s` chống bão request khi `AccountService` sập).

---

## 3. Chẩn Đoán Chết Pod (`v1`) & Sai Lệch Hợp Đồng Code-First gRPC (`Dead-Pod / Contract Mismatch`)

- **Triệu chứng**: Gateway nhận `RpcException` hoặc trả `CommonApiResponse` với `EErrorCode.GrpcUnavailable` (`516`), `EErrorCode.GrpcDeadlineExceeded` (`519`), `EErrorCode.GrpcUnimplemented` (`515`), `EErrorCode.GrpcInternal` (`517`), kèm header **`X-Upstream-Grpc-Status`**.
- **Phân loại nhanh theo 3 chế độ lỗi**:
  1. **`X-Upstream-Grpc-Status: Unavailable`** (`StatusCode.Unavailable`): Pod đích có 0 Ready Replicas, bị scale về 0, hoặc Envoy trả `UF`/`UH`. `SharedGrpcClientResolver` retry tối đa `NpOnGrpcOptions.MaxRetryAttempts` (mặc định `3`, backoff `200ms..1000ms`, multiplier `1.5`); kiểm tra `kubectl get endpoints,pods -n npon-apps` và `/healthz/ready`.
  2. **`X-Upstream-Grpc-Status: Unimplemented`** (`StatusCode.Unimplemented`): Pod `v1` đã bị thay bằng bản `v2` đổi tên `[ServiceContract]`/`[OperationContract]` nên đường dẫn `/Service/Method` không còn tồn tại. **Không retry**, **không ghi Saga Outbox**; kiểm tra log `[GRPC CONTRACT MISMATCH]` của `ResilientGrpcInterceptor`.
  3. **`X-Upstream-Grpc-Status: ContractMismatch` hoặc `Internal`** (`ProtoException` / wire deserialization): `[DataMember(Order = N)]` bị đổi số hoặc đổi kiểu wire giữa client `v1` và server `v2`. Khắc phục bằng quy tắc bất biến `[DataMember(Order = N)]` và tiến hóa **Expand-and-Contract** (giữ operation `v1` song song với `v2` khi rolling upgrade).
- **Kiểm tra Envoy `v1.33` Edge Gateway & Hardened L7 Mesh**:
  - Khi Envoy Edge trả `503` (`errorCode: 516` + header `Retry-After: 5`), `504` (`errorCode: 519`) hoặc `429` (`errorCode: 523` + `Retry-After: 1`) qua `local_reply_config`, kiểm tra:
    1. Probe Envoy `:15021/healthz/ready` (chỉ ra `envoy_admin` `127.0.0.1:9901/ready`) và Pod readiness.
    2. K8s Headless Services (`sso-controller-headless`, `account-service-headless`, `tracker-service-headless` với `clusterIP: None`) và `STRICT_DNS` endpoint resolution (kiểm tra `outlier_detection` `consecutive_5xx: 3` / `base_ejection_time: 15s` hay `circuit_breakers` có đang mở mạch không).
    3. Xác thực file cấu hình Envoy trực tiếp qua `docker run --rm ... envoyproxy/envoy:v1.33-latest --mode validate -c /etc/envoy/envoy.yaml` (dùng cert tạm và xóa ngay sau kiểm tra) và `overlays/prod-envoy-mesh` (`optional: false` cho `mesh-certs`).
- **Kiểm tra Expand-and-Contract 0-Traffic Gate & Snapshot**:
  - Kiểm tra header/trailer `x-grpc-deprecated-operation: true` và `x-grpc-sunset-replacement` từ `GrpcContractVersionTelemetryInterceptor`.
  - Xác nhận Prometheus alert `DeprecatedGrpcOperationReceivingTraffic` và metric `npon_grpc_operation_calls_total{contract_version="v1", contract_deprecated="true"}` về `0` trong 7 ngày trước khi gỡ operation `v1`.
  - Nếu CI báo lỗi `GrpcExpandAndContractGuardTests`, đối chiếu `grpc-contract-snapshot.json` xem có đổi `[DataMember(Order = N)]`, đổi kiểu wire, hay xóa ngầm `[OperationContract]` không (cấm sửa snapshot để che lỗi breaking).
- **Route `/v1/...` hoặc `/api/v1/...` trả `404` vs `401`**:
  - `InterServiceAuthOptions.RestApiPathPrefixes` (`["/api", "/v1", "/v2", "/v3"]`) cùng `GrpcServerAuthMiddleware` cho phép non-gRPC HTTP path không khớp endpoint (`!_protectAllNonAnonymousEndpoints && !isGrpc && (isRestApi || endpoint is null)`) đi tiếp để ASP.NET Core trả `404 Not Found` chuẩn (thay vì `401`); đồng thời `envoy.edge.yaml` trả JSON `404` (`errorCode: 514`) cho route không tồn tại ở biên. Nếu route `/v1/...` hợp lệ lại bị `401`, kiểm tra `EdgeSecurity:AnonymousPathPrefixes` (với endpoint công khai) hoặc JWT/JWKS/Push Revocation.

---

## 4. Sự Cố Sai Lệch Địa Chỉ IP Kafka / RedPanda Trong Container (Đa Nền Tảng)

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

## 5. Sự Cố Rò Rỉ Bộ Nhớ Container (`Container Memory Spill`) & ThreadPool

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
  - Xác minh không ai tắt **Dynamic IL Emit**, không có hoisted closure trên đường nóng mapper, và mọi `ArrayPool<object?>.Shared.Return(..., clearArray: true)` / `IObjectPoolStore` / `Dispose()` đều bảo vệ bằng `Interlocked.Exchange` chống double-return.

---

## 🇻🇳 Bảng Dịch & Mô Tả Thuật Ngữ (Tiếng Anh → Tiếng Việt → Mô Tả Tiếng Việt)

| Thuật ngữ Tiếng Anh | Dịch sang Tiếng Việt | Mô tả Tiếng Việt |
| :--- | :--- | :--- |
| **Connection Pool Starvation** | Cạn kiệt hồ kết nối | Toàn bộ kết nối DB bị giữ kín do quên đóng hoặc rò rỉ Semaphore, khiến request mới timeout. |
| **Container Memory Spill** | Tràn bộ nhớ container | Hiện tượng RAM container tăng bất thường do cache không giới hạn TTL/size hoặc rò rỉ buffer. |
| **Contract Mismatch Fail-Fast** | Cắt lỗi nhanh khi lệch hợp đồng | Không retry và không ghi Saga Outbox khi gặp `StatusCode.Unimplemented` hoặc `ProtoException`. |
| **Fail-Closed Rejection** | Từ chối an toàn khi mất kết nối | Trạng thái Gateway chủ động trả `503`/`401` khi L1 cache chưa hydrate, stale vượt ngưỡng, hoặc thiếu JWKS. |
| **Key Overlap Window** | Cửa sổ chồng lấp khóa JWKS | Khoảng thời gian giữ đồng thời khóa cũ và khóa mới để tránh `401` hàng loạt lúc xoay vòng khóa. |
| **Outlier Detection & Headless DNS** | Phát hiện Pod lỗi & DNS Headless | Cơ chế Envoy `v1.33` tự loại Pod `5xx` liên tiếp trên danh sách IP từ `*-headless` (`STRICT_DNS`), tránh L4 TCP pinning. |
| **ThreadPool Starvation** | Đói luồng thực thi | Tình trạng nghẽn luồng xử lý ASP.NET Core do gọi đồng bộ `.Result` / `.Wait()` trên tác vụ I/O. |
| **Wire-Tag Immutability** | Tính bất biến của chỉ số trường Protobuf | Cấm đánh số lại hoặc tái sử dụng `[DataMember(Order = N)]` để tránh `ProtoException` hoặc đọc sai dữ liệu; kiểm chứng bởi `GrpcExpandAndContractGuardTests` & `npon_grpc_operation_calls_total`. |
