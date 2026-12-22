# Báo Cáo Stress Test & Kiểm Định Ngưỡng Chịu Tải (`NpOn.Net V3` trên K3s)

- **Thời điểm thực hiện**: `2026-12-23 00:32 (+07:00)`
- **Môi trường**: Rancher Desktop K3s (`v1.34.5+k3s1`, 1 node `leducpc`), truy cập từ Windows qua `http://localhost:14023` (`LoadBalancer` → `host-switch` → `svclb`)
- **Giới hạn tài nguyên mỗi pod**:
  - `sso-controller`: `CPU 250m req / 2000m limit`, `RAM 256Mi req / 2Gi limit`
  - `account-service`: `CPU 250m req / 2000m limit`, `RAM 256Mi req / 2Gi limit`
  - `tracker-service`: `CPU 200m req / 2000m limit`, `RAM 256Mi req / 1536Mi limit`
- **HPA (`autoscaling/v2`)**: Ngưỡng `CPU 60%` (`sso-controller`: `1→4`, `account-service`: `1→4`, `tracker-service`: `1→3`)

---

## 1. Kết Quả Leo Thang Tải (`POST /api/AccountInfo/GetAccountInfo`)

Mỗi mốc chạy liên tục `15 giây` với HTTP/1.1 Keep-Alive (`SocketsHttpHandler`, `MaxConnectionsPerServer = 4096`), xác thực JWT ES256 + Stateless Edge Auth + gRPC nội bộ sang `AccountService` + query PostgreSQL + Telemetry Fire-and-Forget sang `TrackerService`.

| Mốc Concurrency | Tổng `200 OK` | Lỗi Transport (`IOException` / `HttpIOException`) | Throughput (`req/s`) | Min (ms) | P50 (ms) | P95 (ms) | P99 (ms) | Max (ms) | Trạng thái Pods / HPA |
| :---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | :--- |
| **128** | 20,371 | 0 (0.00%) | **1,354.4** | 8.8 | 91.3 | 164.0 | 207.9 | 396.0 | `1` SSO, `1` Account, `1` Tracker |
| **256** | 21,295 | 0 (0.00%) | **1,414.7** | 30.7 | 176.7 | 283.3 | 335.9 | 428.9 | SSO CPU `1769m`, Account CPU `931m` |
| **512** | 18,752 | 3 (0.02%) | **1,243.4** | 31.6 | 360.4 | 791.5 | 1,083.2 | 1,434.4 | SSO chạm trần **`1997m/2000m`** → HPA scale lên **`4` SSO, `4` Account, `2` Tracker** |
| **1,024** | 22,264 | 0 (0.00%) | **1,474.5** | 24.4 | **121.2** | **192.0** | **260.4** | 606.5 | Sau scale: latency **giảm 3x** so với mốc 512, **0 lỗi** |
| **2,048** | 10,570 | **7,128 (40.28%)** | **698.0** | 28.2 | 602.3 | 951.8 | 1,181.3 | 1,393.3 | **Điểm bão hòa transport** (`IOException`), **0 pod chết / 0 OOM** |

---

## 2. Kết Quả Stress Test `Login` & Rate Limiter (`POST /api/Account/Login`)

- **Tải**: `32` luồng đồng thời trong `25.03s` (với `PBKDF2-HMAC-SHA256 600,000 iterations`).
- **Tổng xử lý**: **`212,541` requests** (`8,492.9 req/s`, **`0` exception/timeout**).
- **Phân bố HTTP Status**:
  - `200 OK`: **`30`** (lượt đăng nhập hợp lệ đi qua trước khi chạm ngưỡng).
  - `429 Too Many Requests`: **`212,511`** (chặn ngay tại Rate Limiter của `NpOn.SSO` với `P50 = 1.7 ms`, `P95 = 7.6 ms`, `P99 = 21.2 ms`).
- **Hiệu quả**: Bảo vệ hoàn toàn `AccountService` khỏi cạn kiệt CPU do spam PBKDF2.

---

## 3. Phân Tích Điểm Nghẽn & Độ Bền Cụm

1. **Ngưỡng bão hòa của 1 pod `sso-controller` (~256–512 luồng đồng thời)**:
   - Tại `256` luồng, `1` pod `sso-controller` đạt `1,414.7 req/s` (`0` lỗi, CPU `1769m/2000m`).
   - Tại `512` luồng, CPU chạm trần `1997m/2000m`, P95 tăng lên `791.5 ms` và xuất hiện `3` lỗi `HttpIOException`. Ngay lúc này HPA kích hoạt scale lên `4` pods.
2. **Hiệu quả sau khi HPA scale (`1 → 4` pods tại mốc `1,024` luồng)**:
   - Dù số luồng tăng gấp đôi lên `1,024`, throughput đạt đỉnh **`1,474.5 req/s`** với **`0` lỗi**, P50 giảm mạnh từ `360.4 ms` xuống còn **`121.2 ms`**.
3. **Ngưỡng gãy tại `2,048` luồng đồng thời (`IOException = 7,128`, ~40.3% fail)**:
   - **Không có pod nào bị chết hay OOMKilled** (`sso-controller` và `account-service` giữ `Restarts = 0`, RAM tối đa `286Mi / 2Gi`).
   - Điểm gãy nằm ở **tầng kết nối mạng (`host-switch` / `svclb` port-forwarding của Rancher Desktop trên 1 node WSL2 + socket backlog)** khi `2,048` kết nối TCP đồng thời tranh chấp qua bridge Windows ↔ WSL2.

---

## 4. Khuyến Nghị Nếu Muốn Đẩy Ngưỡng Cao Hơn Nữa
1. **Dùng Shared ES256 Signing Key** (`JwtIssuer__PrivateKeyPem` qua Secret) khi chạy `account-service` ở chế độ nhiều pod (`> 1` replica).
2. **Bật Envoy Edge / Ingress (`overlays/envoy-mesh`)** và chạy benchmark từ bên trong Linux/K8s cluster (hoặc trên Linux host thật) để loại bỏ nút cổ chai `host-switch`/`wsl-proxy` của Rancher Desktop Windows ở ngưỡng `> 1,500` kết nối đồng thời.

---

## 🇻🇳 Bảng Đối Chiếu Thuật Ngữ (Tiếng Anh → Tiếng Việt → Mô Tả Tiếng Việt)

| Thuật ngữ Tiếng Anh | Dịch sang Tiếng Việt | Mô tả Tiếng Việt |
| :--- | :--- | :--- |
| **Concurrency** | Số luồng đồng thời | Số lượng tác vụ/kết nối gửi request song song tại cùng một thời điểm. |
| **HorizontalPodAutoscaler (HPA)** | Tự động co giãn số lượng Pod | Tài nguyên Kubernetes tự tăng/giảm số replica dựa trên mức sử dụng CPU/RAM. |
| **Saturation Point** | Điểm bão hòa | Ngưỡng tải mà từ đó độ trễ tăng vọt, thông lượng đi ngang/giảm hoặc bắt đầu rớt kết nối. |
| **Throughput (`req/s`)** | Thông lượng (yêu cầu/giây) | Tổng số request xử lý thành công trung bình trong mỗi giây. |
