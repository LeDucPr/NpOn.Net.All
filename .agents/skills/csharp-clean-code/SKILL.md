---
name: csharp-clean-code
description: "Quy chuẩn viết codebase C#/.NET 10 sạch, dễ đọc và dễ bảo trì cho NpOn.Net V3: đặt tên theo dotnet/runtime, guard clauses, giảm lồng ghép nông, Single Responsibility, Strongly-Typed Enums cấm Magic Numbers, XML docs trên contract và bảo toàn Dynamic IL Emit + Zero-Allocation trên hot-path."
---

# Kỹ Năng Viết Mã C#/.NET 10 Sạch & Dễ Đọc (`C# Clean Code Skill`)

Kỹ năng này quy định tiêu chuẩn viết mã **C# / .NET 10** rõ ràng, ít lỗi bảo trì cho **NpOn.Net V3**, kết hợp chuẩn kỹ thuật của **.NET Runtime** với các bất biến hiệu năng (**Dynamic IL Emit** & **Zero-Allocation**).

---

## 1. Quy Chuẩn Đặt Tên, Định Dạng & Kiểu Dữ Liệu (`dotnet/runtime` + `.NET 10`)

- **Định dạng & Quy ước đặt tên nhất quán:**
  - Dùng **file-scoped namespaces** (`namespace NpOn.TrackerService.Services;`), dấu ngoặc nhọn **Allman braces** xuống dòng, thụt lề 4 khoảng trắng.
  - Khai báo tường minh access modifier (`public`, `internal`, `private`, `sealed`) — ưu tiên `sealed` cho các lớp Service/Middleware/Handler không thiết kế để kế thừa.
  - Quy ước đặt tên: `PascalCase` cho class/record/method/property/enum; `camelCase` cho tham số & biến cục bộ; `_camelCase` cho private instance field; `s_camelCase` cho private static field; `t_camelCase` cho `[ThreadStatic]`.
- **Tính bất biến & An toàn Null (`<Nullable>enable</Nullable>`):**
  - Domain Entity, Options và Contract DTO mới dùng `record` với thuộc tính `init` hoặc `required`; riêng `*RModel` ánh xạ qua Dynamic IL Emit cần giữ tương thích đã kiểm thử.
  - Không lạm dụng `!` (*null-forgiving operator*) để che cảnh báo compiler; kiểm tra null tường minh hoặc dùng pattern matching (`is { Length: > 0 }`).
- **Strongly-Typed Enums & Cấm Tuyệt Đối Magic Numbers:**
  - Không dùng số nguyên trần (`0`, `1`, `2`, `-1`) cho trạng thái, phân loại hay mã lỗi; dùng Enum định kiểu mạnh (`ETrackerSeverityBucket`, `ETrackerQueryCode`, `ESagaStatus`, `EInterServiceIdentity`) kèm `[Display(Name = "...")]` bằng **Tiếng Anh**.
  - Các ngưỡng kỹ thuật dùng hằng số đặt tên tập trung trong lớp chuyên biệt.

---

## 2. Kiểm Soát Độ Phức Tạp: `Guard Clauses` & `Shallow Nesting`

- **Thoát sớm ngay đầu hàm (`Early Return` / `Guard Clauses`):**
  - Sử dụng `ArgumentNullException.ThrowIfNull(arg)` và `ArgumentException.ThrowIfNullOrWhiteSpace(str)`.
  - Kiểm tra điều kiện biên/lỗi trước và `return` sớm để phần logic chính nằm ở mức thụt lề thấp nhất.
- **Độ sâu lồng ghép tối đa ($\le 2\text{--}3$ cấp):**
  - Tránh "arrow code" lồng nhiều tầng; tách thành các helper `private static` có tên mô tả rõ ý định hoặc dùng `switch` expression / pattern matching.

---

## 3. `Single Responsibility`, Chống Over-Engineering & Kỷ Luật Lỗi

- **Mỗi lớp / mỗi hàm làm trọn 1 trách nhiệm:** Tách các hàm thuần túy dễ test đơn vị (`ClassifyOutcome`, `ResolveTraceId`, `MaskJsonNode`) khỏi hàm điều phối I/O.
- **Chống Over-Engineering:** Không tạo interface + wrapper + factory thừa cho helper nội bộ chỉ có 1 triển khai và không nằm trên ranh giới tầng (chỉ tạo interface cho **Ports** tại ranh giới tầng hoặc điểm cần đa triển khai/mock).
- **Comment giải thích "Tại sao (Why)", không lặp lại "Cái gì (What)"**: Chỉ chú thích lý do nghiệp vụ, ràng buộc UTC, hoặc an toàn luồng.
- **XML Documentation bắt buộc trên hợp đồng công khai:** Mọi interface, class/record DTO, Enum và extension method `public` phải có `/// <summary>...</summary>` súc tích.
- **Kỷ luật xử lý lỗi, log và toán tử logic:**
  - **Cấm `throw e;`**: Luôn dùng `throw;` (**Stack Trace Preservation**) khi ném lại ngoại lệ; không nhân đôi `LogError(e)` trong cùng handler.
  - **Cấm `Console.WriteLine` trong thư viện sản phẩm**: Mọi log đi qua `ILogger` / `[LoggerMessage]` đúng mức độ.
  - **Cấm toán tử bitwise `&` trên `bool`**: Luôn dùng `&&` / `||` ngắn mạch.
  - Mọi thông điệp lỗi và comment phải chuyên nghiệp, trung lập, mô tả đúng nguyên nhân.

---

## 4. An Toàn Bất Đồng Bộ (`Async/Await`) & Quản Lý Tài Nguyên

- **Cấm chặn luồng đồng bộ:** Tuyệt đối không gọi `.Result`, `.Wait()`, `.GetAwaiter().GetResult()` trên request thread hay trong hàm DI `Add*()`.
- **Truyền `CancellationToken` xuyên suốt:** Mọi phương thức I/O, gRPC, DB, Channel nhận `CancellationToken cancellationToken = default` và truyền xuống hạ nguồn.
- **Giải phóng tài nguyên chuẩn mực:** Dùng `using` / `await using` hoặc `try ... finally` cho `SemaphoreSlim`, `IServiceScope`, streams, và trả buffer về `ArrayPool<T>` / `IObjectPoolStore`.

---

## 5. Vùng Bảo Vệ Hot-Path & Kiểm Chứng Đa Nền Tảng

> [!IMPORTANT]
> **NGUYÊN TẮC CÂN BẰNG CLEAN CODE ↔ HIỆU NĂNG:**
> 1. **Tuyệt đối giữ nguyên Dynamic IL Emit (`System.Reflection.Emit.DynamicMethod`)** trong `DynamicObjectMapper`, `CompiledSagaMetadata`, và các DataProvider mapping extensions — không thay bằng Reflection.
> 2. **Cấm LINQ cấp phát heap, closure capture hoặc `$"..."` string interpolation** trong vòng lặp nóng hoặc middleware mỗi request; dùng `Span<T>`, `ArrayPool<T>`, `IObjectPoolStore` và `[LoggerMessage]`.
> 3. **Xác nhận không suy giảm hiệu năng (`Gen2 = 0`)** sau mọi đợt refactor.

```bash
# POSIX Bash
./scripts/verify-workspace.sh
```

```powershell
# PowerShell (PS 5.1 & pwsh 7+)
./scripts/verify-workspace.ps1
```

---

## 🇻🇳 Bảng Dịch & Mô Tả Thuật Ngữ (Tiếng Anh → Tiếng Việt → Mô Tả Tiếng Việt)

| Thuật ngữ Tiếng Anh | Dịch sang Tiếng Việt | Mô tả Tiếng Việt |
| :--- | :--- | :--- |
| **Allman Braces** | Quy chuẩn xuống dòng dấu ngoặc nhọn | Đặt `{` và `}` trên dòng riêng theo chuẩn `dotnet/runtime` giúp khối lệnh đối xứng và dễ đọc. |
| **Closure Capture** | Bắt giữ biến qua bao đóng | Hiện tượng lambda/LINQ tạo đối tượng ẩn trên heap giữ biến cục bộ, gây áp lực GC trên hot-path. |
| **Dynamic IL Emit** | Sinh mã trung gian IL động lúc chạy | Tạo delegate mapping bằng `DynamicMethod` đạt tốc độ native, cấm thay thế bằng Reflection. |
| **Early Return** | Thoát hàm sớm | Kết thúc ngay phương thức khi gặp điều kiện không hợp lệ để giữ luồng xử lý chính phẳng. |
| **File-Scoped Namespace** | Không gian tên phạm vi tệp | Cú pháp `namespace X;` giúp loại bỏ một cấp thụt lề thừa cho toàn bộ file mã nguồn. |
| **Guard Clauses** | Mệnh đề kiểm tra biên đầu hàm | Các kiểm tra điều kiện tiên quyết (`ArgumentNullException.ThrowIfNull`) đặt ở đầu hàm chống lỗi null sớm. |
| **Magic Numbers** | Con số ma thuật vô nghĩa | Số nguyên trần thay cho trạng thái/phân loại, bị cấm tuyệt đối để dùng Strongly-Typed Enums. |
| **Over-Engineering** | Kỹ thuật hóa quá mức | Tạo thêm lớp trừu tượng hay pattern phức tạp khi bài toán không đòi hỏi ranh giới hoặc đa hình. |
| **Shallow Nesting** | Cấu trúc lồng ghép nông | Giới hạn độ sâu `if`/`for`/`try` tối đa 2–3 cấp nhằm triệt tiêu code mũi tên khó đọc. |
| **Single Responsibility Principle** | Nguyên lý đơn trách nhiệm | Mỗi lớp hoặc phương thức chỉ đảm nhiệm một nhiệm vụ rành mạch và dễ viết unit test. |
| **Stack Trace Preservation** | Bảo toàn dấu vết ngăn xếp lỗi | Bắt buộc dùng `throw;` thay vì `throw e;` khi ném lại ngoại lệ để không mất dòng lỗi gốc. |
| **ThreadPool Starvation** | Cạn kiệt hồ luồng thực thi | Nghẽn toàn bộ request server do gọi `.Result` hoặc `.Wait()` chặn luồng bất đồng bộ. |
| **Zero-Allocation** | Không cấp phát bộ nhớ rác | Thiết kế hàm hot-path dùng `Span<T>`, `ArrayPool<T>`, `IObjectPoolStore` và `[LoggerMessage]` giữ `GC Gen2 = 0`. |
