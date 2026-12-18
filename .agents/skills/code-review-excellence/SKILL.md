---
name: code-review-excellence
description: "Kỹ năng review code đỉnh cao cho NpOn.Net V3 theo chuẩn Google Engineering Practices và Microsoft .NET Clean Architecture: kiểm soát 4-Repo DAG, Zero-Allocation, Dynamic IL Emit, Pure Code-First gRPC, CPM, cấm magic numbers và Stateless Edge Auth."
---

# Kỹ Năng Review Code Đỉnh Cao (`Code Review Excellence Skill`)

Quy chuẩn review mã nguồn này tổng hợp **Google Engineering Practices** và **Microsoft .NET Clean Architecture Best Practices**, áp dụng cho toàn bộ 4 repository của **NpOn.Net V3**.

---

## 1. Kiểm Soát Ranh Giới Kiến Trúc & 4-Repo DAG

- [ ] **DAG Integrity**: `NpOn.Core` (5) không kéo driver/AspNetCore; `NpOn.Platform` (6: `Grpc`, `Hosting.AspNetCore`, `Security.Jwt`, `Security.Grpc`, `Security.EdgeSync`, `Observability.Tracker`) chỉ phụ thuộc `NpOn.Core` (**zero** `NpOn.Core.Infras`, **zero** `NpOn.Data*`/`NpOn.Saga`); Messaging (`Kafka`, `RabbitMq`, `ZeroMq`, `Mqtt`, `Nats`) không kéo `NpOn.Data`.
- [ ] **Gateway Isolation & Stateless Edge Auth**: `NpOn.SSO` (và mọi BFF) KHÔNG chứa bất kỳ tham chiếu **trực tiếp hay chuyển tiếp** nào tới DB driver hoặc `NpOn.Data*`. Xác thực JWT qua JWKS + Push Revocation (`NpOn.Security.{Jwt,Grpc,EdgeSync}` + `NpOn.EdgeAuth.RabbitMq`, fail-closed), giao tiếp backend qua **Pure Code-First gRPC** (`protobuf-net.Grpc`). `TrackerService` có **zero coupling** tới `AccountService`/RabbitMQ/`NpOn.Security.Jwt`.
- [ ] **Code-First gRPC Contract Evolution & Dead-Pod Resilience**: `[DataMember(Order = N)]` là bất biến (cấm đánh số lại/tái dùng tag cũ; dùng chiến lược mở rộng `v2` song song); retry client chỉ áp dụng cho `StatusCode.Unavailable` qua `NpOnGrpcOptions` (cấm retry `Unimplemented`/`Internal`/`ProtoException`); `ResilientGrpcInterceptor` luôn tổng hợp envelope thất bại khác `null` và không đưa lỗi lệch hợp đồng vào Saga Outbox; `CommonController` gắn `X-Upstream-Grpc-Status` + `EErrorCode` chuẩn không lộ `Status.Detail`.
- [ ] **Database-per-Service**: Microservices tự sở hữu schema, migration và câu SQL/CQL parameterized nội tại.
- [ ] **Domain & DTO Immutability**: Options và Result DTO mới ưu tiên `record` với `init-only`; riêng `*RModel` được Dynamic IL Emit ánh xạ trực tiếp và Protobuf DTO giữ khả năng tương thích sau khi pass toàn bộ `DynamicObjectMapper` và `ProtobufRoundTrip` tests.
- [ ] **Central Package Management**: Không có thẻ `<PackageReference>` nào chứa `Version="..."` trong bất kỳ `.csproj` nào.

---

## 2. Kiểm Soát Hiệu Năng & Zero-Allocation

- [ ] **Cấm Reflection trên Hot-Path**: Tuyệt đối không dùng `Type.GetProperty()`, `PropertyInfo.SetValue()`, hoặc serializer reflection chậm trên hot-path. Bắt buộc dùng **Dynamic IL Emit** (`DynamicMethod`).
- [ ] **IL Evaluation Stack Balance**: Tiêu thụ hết giá trị đã push lên stack, gọi `OpCodes.Pop` khi discard return value, `OpCodes.Box` khi chuyển Value Type sang `object`.
- [ ] **Buffer, Wrapper & Driver Disposal Safety**: Mượn từ `ArrayPool<object?>.Shared` hoặc `IObjectPoolStore` và hoàn trả trong `finally` với `clearArray: true` (cho mảng chứa ref managed); mọi `Dispose()`/`DisposeAsync()` của driver/wrapper/block/channel dùng `Interlocked.Exchange` chống double-return; tránh hoisted closure trong `ConcurrentDictionary.GetOrAdd` trên hot-path (dùng `static` factory + `[NoInlining]` slow-path); rollback giao dịch dùng `CancellationToken.None`.
- [ ] **Zero GC Leak**: Vòng lặp 10,000 iterations đạt `OpsPerSec > 10,000` và **GC Gen2 = 0**.

---

## 3. Quy Chuẩn Kiểu Dữ Liệu & Cấm Magic Numbers

- [ ] **No Magic Numbers**: Không dùng số nguyên trần (`0`, `1`, `2`, `-1`) cho trạng thái, hành động CRUD hay phân loại. Bắt buộc dùng Strongly-Typed Enum kèm `[Display(Name = "...")]` tiếng Anh.
- [ ] **Type Mapping Safety & Driver Parity**: Dùng `NpOnTypeConverter` bảo đảm an toàn kiểu dữ liệu và null-safety (`row.IsNull(c)`) trên cả PostgreSQL lẫn ScyllaDB/Cassandra (22 kiểu CQL).

---

## 4. Quản Lý Đồng Thời & Saga Resiliency

- [ ] **Optimistic Concurrency Control (OCC)**: Mọi cập nhật/Merge Saga bắt buộc kiểm tra `WHERE version = @expected_version`.
- [ ] **Dual-Write Protection**: Event Outbox ghi trong cùng ACID transaction với nghiệp vụ (`Partition Key = entity_key`).
- [ ] **Idempotent Inbox**: Kiểm tra trạng thái Inbox để chặn trùng lặp và bảo vệ thứ tự nhân quả (`pre_version == last_applied_version`).

---

## 5. Vệ Sinh Mã Nguồn & Async Hygiene

- [ ] **No Diagnostic Printfs**: Tuyệt đối không để `Console.WriteLine` trong mã nguồn sản phẩm.
- [ ] **Async/Await Hygiene**: Không dùng `.Result`, `.Wait()`, `.GetAwaiter().GetResult()`; truyền `CancellationToken` xuyên suốt.
- [ ] **Cross-Platform Hygiene**: Không dùng đường dẫn Windows cứng hay cmdlet riêng Windows trong script/tooling.

---

## 6. Fluent Extension `.Method()` & Độ Dễ Đọc Cho Junior (`Junior Readability`)

- [ ] **Quy ước tiền tố Fluent `.Method()`**: `IServiceCollection` dùng `AddNpOn*` (cấm `Use*` trên `IServiceCollection`), sub-builder dùng `With*`, `IApplicationBuilder` dùng `UseNpOn*`, `IEndpointRouteBuilder` dùng `MapNpOn*`.
- [ ] **Không tham số `out` trong DI Extensions**: Chuyển sang Options/Fluent builder và kiểm định `ValidateOnBuild = true` + `ValidateScopes = true`.
- [ ] **Độ sâu lồng ghép $\le 3$ & Guard Clauses**: Dùng `ArgumentNullException.ThrowIfNull(...)` và **Early Return**.
- [ ] **Bảo toàn Stack Trace & Kỷ luật lỗi**: Luôn dùng `throw;` (cấm `throw e;`), đúng log level, không dùng bitwise `&` trên `bool`.
- [ ] **XML Documentation**: Có `/// <summary>` trên mọi `public` API.

---

## 7. Liên Kết Quy Chuẩn Liên Quan

- [multi-repo-dag-governance](../multi-repo-dag-governance/SKILL.md) | [cross-platform-nuget-build](../cross-platform-nuget-build/SKILL.md)
- [dotnet-fluent-extension-architecture](../dotnet-fluent-extension-architecture/SKILL.md) | [cross-review-governance](../cross-review-governance/SKILL.md)
- [csharp-clean-code](../csharp-clean-code/SKILL.md) | [clean-boundaries-di](../clean-boundaries-di/SKILL.md) | [observability-logging-correlation](../observability-logging-correlation/SKILL.md)

---

## 🇻🇳 Bảng Dịch & Mô Tả Thuật Ngữ (Tiếng Anh → Tiếng Việt → Mô Tả Tiếng Việt)

| Thuật ngữ Tiếng Anh | Dịch sang Tiếng Việt | Mô tả Tiếng Việt |
| :--- | :--- | :--- |
| **Captive Dependency** | Phụ thuộc bị giam cầm vòng đời | Lỗi DI khi `Singleton` giữ `Scoped` hoặc `IDisposable` `Transient`, gây lỗi đồng thời và rò rỉ tài nguyên. |
| **Contract Mismatch Fail-Fast** | Cắt lỗi nhanh khi lệch hợp đồng | Không retry và không ghi Saga Outbox khi gặp `StatusCode.Unimplemented` hoặc `ProtoException`. |
| **Dynamic IL Emit** | Sinh mã trung gian IL động lúc chạy | Tạo delegate ánh xạ bằng `DynamicMethod` đạt tốc độ native, tuyệt đối không thay bằng Reflection trên hot-path. |
| **Early Return** | Thoát hàm sớm | Trả về ngay đầu hàm khi không thỏa điều kiện để giữ luồng xử lý chính phẳng và dễ đọc. |
| **Fluent Extension Methods** | Phương thức mở rộng gọi chuỗi liên tiếp | Chuỗi gọi `AddNpOn*().With*()` / `UseNpOn*()` / `MapNpOn*()` chuẩn .NET không dùng `out` param. |
| **Gateway Isolation** | Cô lập cổng giao tiếp Gateway | Đảm bảo `NpOn.SSO` không chứa bất kỳ driver DB hay `NpOn.Data*` trực tiếp hoặc chuyển tiếp nào. |
| **Guard Clauses** | Mệnh đề kiểm tra biên đầu hàm | Kiểm tra điều kiện bất hợp lệ ngay đầu phương thức (`ThrowIfNull`) để giảm lồng ghép sâu. |
| **Idempotent Disposal** | Giải phóng tài nguyên lũy đẳng | Bảo vệ `Dispose()`/`DisposeAsync()` bằng `Interlocked.Exchange` chống double-return trên pool/channel. |
| **Junior Readability** | Độ dễ đọc cho lập trình viên mới | Yêu cầu code phẳng ($\le 3$ cấp), guard clauses rõ ràng, `throw;` chuẩn và có XML docs. |
| **Magic Numbers** | Con số ma thuật vô nghĩa | Số nguyên trần thay cho trạng thái/loại hành động, bị cấm để nhường chỗ cho Strongly-Typed Enums. |
| **Optimistic Concurrency Control (OCC)** | Kiểm soát xung đột đồng thời lạc quan | Xác minh `version` khi cập nhật thực thể Saga để ngăn ghi đè sai thứ tự mà không cần khóa phân tán. |
| **Zero-Allocation** | Không cấp phát bộ nhớ rác | Tối ưu vòng lặp bằng `ArrayPool<T>`, `IObjectPoolStore` và `[LoggerMessage]` để giữ `GC Gen2 = 0`. |
