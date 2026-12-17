# Rule 04: Debugging & Cross-Platform Diagnostics Guidelines

## 1. Gỡ Lỗi Dynamic IL Emit (Không Tắt IL Emit)

Khi `DynamicMethod` gặp lỗi runtime:
- `InvalidProgramException`: Lệch chiều cao evaluation stack (thiếu `OpCodes.Pop` hoặc sai số tham số) hoặc nhánh `OpCodes.Br` nhảy sai nhãn.
- `VerificationException`: Ép kiểu không tương thích hoặc thiếu `OpCodes.Box` / `OpCodes.Unbox_Any` cho Value Type / `Nullable<T>`.

Quy trình chẩn đoán:
1. Kiểm tra chữ ký method gọi qua `OpCodes.Call` (static, value-type struct) vs `OpCodes.Callvirt` (instance/virtual/interface).
2. Kiểm tra constructor không tham số (`GetConstructor(Type.EmptyTypes)`) và `PropertyInfo.CanWrite` trên ReadModel/DTO `record`.
3. Dùng kiểm tra IL instruction stream và unit test tái hiện — **tuyệt đối không** tắt IL Emit hay chuyển sang Reflection.

---

## 2. Gỡ Lỗi Connection Pool, SemaphoreSlim & Edge Auth

1. **SemaphoreSlim Starvation**: Nếu `CurrentCount == 0` kéo dài trong `BaseDbFactory`, kiểm tra mọi nhánh `GetConnectionAsync()` phải trả kết nối / gọi `Release()` trong khối `try ... finally`.
2. **ObjectPoolStore Leak**: Đảm bảo mọi `Get()` wrapper có `Return()` / `Dispose()` đối ứng để tránh cấp phát heap mới.
3. **Stateless Edge Auth (`401`/`503`)**:
   - `401`: Token hết hạn, sai chữ ký JWKS (`kid` chưa khớp), thiếu claim `sub`/`sid`/`jti`/`perm_ver`, hoặc `sid`/`jti` đã bị thu hồi trong `ITokenRevocationCache`.
   - `503`: L1 revocation store chưa hydrate (`!IsHydrated`) hoặc stream đồng bộ quá ngưỡng `EdgeSecurityOptions.MaxStaleWindowSeconds` (Fail-Closed). Kiểm tra kết nối RabbitMQ fanout `npon.edge.auth.invalidation` và endpoint `/.well-known/jwks.json` của `AccountService` (`:40104`).
4. **Tracing & Telemetry**: Truy vết qua W3C `traceparent` + `CorrelationId` trên gRPC metadata/HTTP headers; khi `TrackerService` gián đoạn, kiểm tra file đệm **NDJSON WAL** dự phòng trong `NpOn.Observability.Tracker`.

---

## 3. Lệnh Chẩn Đoán Đa Nền Tảng (Linux, macOS, Windows)

Cấm dùng cmdlet mạng chỉ chạy trên một hệ điều hành hoặc đường dẫn ổ đĩa cố định. Sử dụng công cụ đa nền tảng:

```bash
# Kiểm tra tiến trình, cổng mạng & tài nguyên container
ss -tulpn || lsof -i -P -n
docker stats --no-stream
kubectl get pods -A
dotnet-counters monitor --process-id <PID>
```

---

## 🇻🇳 Bảng Dịch & Mô Tả Thuật Ngữ (Tiếng Anh → Tiếng Việt → Mô Tả Tiếng Việt)

| Thuật ngữ Tiếng Anh | Dịch sang Tiếng Việt | Mô tả Tiếng Việt |
| :--- | :--- | :--- |
| **Connection Pool Starvation** | Cạn kiệt hồ kết nối | Tình trạng hết kết nối hoặc kẹt `SemaphoreSlim` do không giải phóng kết nối trong khối `finally`. |
| **NDJSON WAL Fallback** | Nhật ký ghi trước NDJSON dự phòng | Cơ chế ghi tạm log ra đĩa định dạng NDJSON khi đường truyền tới `TrackerService` hoặc broker gián đoạn. |
| **W3C Trace Context** | Ngữ cảnh truy vết chuẩn W3C | Chuẩn lan truyền `traceparent` và `CorrelationId` xuyên suốt HTTP, gRPC và message broker. |
