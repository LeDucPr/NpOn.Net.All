# Báo Cáo Stress Test & Kiểm Định Ngưỡng Chịu Tải (`NpOn.Net V3` trên K3s)

- **Thời điểm thực hiện**: `2026-12-23 00:43 (+07:00)`
- **Cụm kiểm thử**: Rancher Desktop K3s (`v1.34.5+k3s1`, 1 node `leducpc`)
- **Giới hạn tài nguyên mỗi pod**:
  - `envoy-edge-gateway`: `CPU 100m req / 1000m limit`, `RAM 128Mi req / 512Mi limit`
  - `sso-controller`: `CPU 250m req / 2000m limit`, `RAM 256Mi req / 2Gi limit`
  - `account-service`: `CPU 250m req / 2000m limit`, `RAM 256Mi req / 2Gi limit`
  - `tracker-service`: `CPU 200m req / 2000m limit`, `RAM 256Mi req / 1536Mi limit`
- **HPA (`autoscaling/v2`)**: Ngưỡng `CPU 60%` (`sso-controller`: `1→4`, `account-service`: `1→4`, `tracker-service`: `1→3`)

---

## 1. Giai Đoạn A — Trước Tối Ưu (Windows `host-switch` → `svclb` → `sso-controller`, Ephemeral JWT Key)

Mỗi mốc chạy `15 giây` trên `POST http://localhost:14023/api/AccountInfo/GetAccountInfo`:

| Mốc Concurrency | `200 OK` | Lỗi Transport (`IOException`) | Throughput (`req/s`) | P50 (ms) | P95 (ms) | P99 (ms) | Max (ms) | Ghi chú |
| :---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | :--- |
| **128** | 20,371 | 0 (0.00%) | **1,354.4** | 91.3 | 164.0 | 207.9 | 396.0 | `1` SSO, `1` Account, `1` Tracker |
| **256** | 21,295 | 0 (0.00%) | **1,414.7** | 176.7 | 283.3 | 335.9 | 428.9 | SSO CPU `1769m/2000m` |
| **512** | 18,752 | 3 (0.02%) | **1,243.4** | 360.4 | 791.5 | 1,083.2 | 1,434.4 | SSO chạm trần `1997m` → HPA scale `4` SSO, `4` Account |
| **1,024** | 22,264 | 0 (0.00%) | **1,474.5** | 121.2 | 192.0 | 260.4 | 606.5 | Sau scale: latency giảm 3x |
| **2,048** | 10,570 | **7,128 (40.28%)** | **698.0** | 602.3 | 951.8 | 1,181.3 | 1,393.3 | **Gãy ở tầng `host-switch`/`svclb`**, 0 pod chết |

---

## 2. Giai Đoạn B — Sau Khi Bật Shared ES256 Key + Envoy Mesh (`overlays/envoy-mesh`) + Chạy Trong Linux/K3s

Thay đổi đã áp dụng:
1. Tạo chứng chỉ SPIFFE mTLS (`npon-mesh-certs-{edge,sso,account,tracker}`) và bật `overlays/envoy-mesh` (`envoy-edge-gateway` + Envoy sidecar mTLS trên toàn bộ pod `npon-apps`).
2. Cấu hình Shared ES256 Signing Key (`JWT_ISSUER_PRIVATE_KEY_PEM` trong `npon-interservice-secret`, `JwtIssuer__AllowEphemeralDevKey: "false"`).
3. Chạy `loadtest` (`linux-musl-x64`) trực tiếp từ pod `npon-loadtest` trong K3s tới `http://envoy-edge-gateway.npon-apps.svc.cluster.local:10000`.

| Mốc Concurrency | Tổng Xử Lý | `200 OK` | `429` (Envoy RateLimit) | Lỗi Transport / `5xx` / `401` | Throughput (`req/s`) | Min (ms) | P50 (ms) | P95 (ms) | P99 (ms) | Max (ms) |
| :---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| **128** | 18,935 | 16,714 | 2,221 | **0 (0.00%)** | **1,259.7** | 0.6 | 93.2 | 189.7 | 254.6 | 644.7 |
| **256** | 20,689 | 16,798 | 3,891 | **0 (0.00%)** | **1,375.4** | 1.4 | 180.7 | 278.5 | 623.8 | 2,163.1 |
| **512** | 23,018 | 16,773 | 6,245 | **0 (0.00%)** | **1,531.6** | 5.4 | 351.3 | 366.6 | 391.1 | 778.6 |
| **1,024** | 17,824 | 15,844 | 1,980 | **0 (0.00%)** | **1,183.0** | 1.4 | 401.6 | 3,306.4 | 4,676.0 | 7,644.0 |
| **2,048** | 21,931 | 16,723 | 5,208 | **0 (0.00%)** | **1,455.5** | 59.4 | 1,415.4 | 1,538.7 | 1,588.4 | 1,984.6 |

### Kết quả kiểm chứng tại mốc `2,048` luồng:
- **0 lỗi kết nối (`IOException = 0`)**, **0 lỗi `5xx`**, **0 lỗi `401`** trên tổng số **102,397 requests** (so với 7,128 lỗi `IOException` ở Giai đoạn A).
- **Shared ES256 key hoạt động hoàn hảo**: cả `4` pod `account-service` và `4` pod `sso-controller` xác thực đồng nhất 100% qua mTLS Envoy sidecar.
- **Bảo vệ quá tải tại Envoy Edge**: `envoy-edge-gateway` (`618m` CPU, `94Mi` RAM) giữ `200 OK` ổn định quanh `~16,700` req/15s (`~1,115 req/s`) và trả `429` cho phần vượt ngưỡng — toàn bộ cụm sống khỏe (`2/2 Running`, `0` OOMKilled).

---

## 3. Stress Test `Login` & Rate Limiter (`POST /api/Account/Login`)

- **Tải**: `32` luồng đồng thời trong `25.03s` (`PBKDF2-HMAC-SHA256 600,000 iterations`).
- **Tổng xử lý**: **`212,541` requests** (`8,492.9 req/s`, **`0` exception/timeout**), `200 OK = 30`, `429 = 212,511` (`P50 = 1.7 ms`, `P95 = 7.6 ms`, `P99 = 21.2 ms`).

---

## 🇻🇳 Bảng Đối Chiếu Thuật Ngữ (Tiếng Anh → Tiếng Việt → Mô Tả Tiếng Việt)

| Thuật ngữ Tiếng Anh | Dịch sang Tiếng Việt | Mô tả Tiếng Việt |
| :--- | :--- | :--- |
| **Concurrency** | Số luồng đồng thời | Số lượng tác vụ/kết nối gửi request song song tại cùng một thời điểm. |
| **HorizontalPodAutoscaler (HPA)** | Tự động co giãn số lượng Pod | Tài nguyên Kubernetes tự tăng/giảm số replica dựa trên mức sử dụng CPU/RAM. |
| **mTLS (Mutual TLS)** | Xác thực TLS hai chiều | Cơ chế mã hóa và xác thực danh tính hai chiều giữa các Envoy sidecar bằng chứng chỉ SPIFFE. |
| **Throughput (`req/s`)** | Thông lượng (yêu cầu/giây) | Tổng số request xử lý thành công trung bình trong mỗi giây. |
