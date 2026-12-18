---
name: il-emit-engineering
description: "Hướng dẫn và quy chuẩn kỹ thuật Dynamic IL Emit trong NpOn.Core / NpOn.Data.Abstractions và NpOn.Core.Infras: cân bằng IL evaluation stack, OpCodes, cache WrapperCacheStore, zero-allocation ObjectPoolStore/ArrayPool và Driver Parity 22 kiểu CQL."
---

# Kỹ Năng Kỹ Thuật Dynamic IL Emit & Zero-Allocation (`IL Emit Engineering Skill`)

Tầng lõi dữ liệu trong `NpOn.Core` (`NpOn.Data.Abstractions`, `NpOn.Saga`) và các adapter trong `NpOn.Core.Infras` sử dụng `System.Reflection.Emit.DynamicMethod` để sinh mã máy tại runtime. Kỹ năng này quy định các bất biến kỹ thuật bắt buộc bảo toàn:

---

## 1. Nguyên Tắc Cân Bằng IL Evaluation Stack

- **Nguyên tắc vàng**: Mỗi lệnh `OpCode` đẩy (`push`) một giá trị lên stack thì phải có lệnh tiêu thụ (`consume`) hoặc dỡ bỏ (`OpCodes.Pop`) giá trị đó.
- **Nếu stack bị mất cân bằng (Stack Imbalance)**: CLR sẽ ném ngoại lệ `System.InvalidProgramException: Common Language Runtime detected an invalid program`.
- **Tuyệt đối cấm vô hiệu hóa hoặc thay thế IL Emit bằng Reflection (`Type.GetProperty().SetValue()`) trên hot-path.**

### Các Cặp OpCode Chuẩn
1. **Đọc trường từ DataReader / Row**:
   ```csharp
   il.Emit(OpCodes.Ldarg_0); // reader
   il.Emit(OpCodes.Ldc_I4, ordinal); // index cột
   il.Emit(OpCodes.Callvirt, getSpecificMethod); // reader.GetInt64(ordinal)
   ```
2. **Gán thuộc tính cho Đối Tượng Đích**:
   ```csharp
   il.Emit(OpCodes.Ldloc, targetInstance);
   // Giá trị vừa đọc nằm trên stack -> gọi Setter
   il.Emit(OpCodes.Callvirt, propertySetter);
   ```
3. **Chuyển đổi kiểu & Boxing / Unboxing**:
   - Thuộc tính là Value Type (`int`, `long`, `Guid`, `DateTime`): dùng `OpCodes.Unbox_Any` nếu đọc từ `object`.
   - Thuộc tính là Reference Type (`string`, `byte[]`, `class`): dùng `OpCodes.Castclass`.
   - Truyền Value Type vào phương thức nhận `object`: bắt buộc gọi `il.Emit(OpCodes.Box, propType)`.

---

## 2. Quy Tắc Bộ Nhớ Zero-Allocation, Caching & Driver Parity

- **Tuyệt đối không biên dịch lại Delegate (Zero Recompilation) & Không Cấp Phát Closure Trên Hot-Path**:
  - Mọi `DynamicMethod` sau khi gọi `.CreateDelegate()` phải được lưu vĩnh viễn trong `WrapperCacheStore` (`ConcurrentDictionary`) kết hợp khe L1 MRU (`WeakReference` — **0 B** khi cache hit).
  - Khóa cache dùng chữ ký schema **có tiền tố độ dài chống va chạm (length-prefixed schema key)** (tránh đụng `["a|b","c"]` với `["a","b|c"]`).
  - **Cấm hoisting closure trên đường nóng tra cứu mapper**: Tách nhánh biên dịch sang hàm `[NoInlining]` slow-path và truyền state tường minh qua `static` lambda của `ConcurrentDictionary.GetOrAdd(key, static (k, arg) => ..., arg)` để triệt tiêu 24–32 B/call closure allocation.
  - Dùng `propInfo.SetMethod!` + `BuildWritablePropertyMap` (hỗ trợ cả `private`/`internal` setter và thuộc tính ẩn lớp cha bằng `new`, tránh crash từ `GetSetMethod()`), kết hợp đường nhanh `Isinst` + `Dup` + `Brtrue_S` cho kiểu `string` trong Flat/Direct IL mappers.
- **Tái sử dụng an toàn qua `ObjectPoolStore` & `ArrayPool<T>`**:
  - Mọi wrapper kết quả (`NpOnWrapperResult`, `INpOnBlock`, `NpOnDataPage`) và mảng thuê từ `ArrayPool<object?>.Shared.Rent()` phải được hoàn trả trong `finally` với **`clearArray: true`** đối với mảng chứa tham chiếu managed (tránh giữ sống đối tượng trên heap).
  - Bảo vệ chống double-return / hỏng pool bằng nguyên tử **`Interlocked.Exchange(ref _disposed, 1)`** / **`Interlocked.Exchange(ref _returnToPool, ...)`** trên mọi block, page và pooled wrapper (kèm `Reset()` trong `Dispose()` và trả lại pool nếu `Init` ném ngoại lệ).
  - Trên vòng lặp 10,000 queries, bắt buộc đạt **Throughput > 10,000 ops/sec** và **GC Gen2 = 0** (Zero GC Leak).
- **Bảo toàn Null-Safety & Driver Parity (`NpOn.Data.Postgres` $\leftrightarrow$ `NpOn.Data.Cassandra`)**:
  - Kiểm tra `row.IsNull(c)` trước `row.GetValue(Type, c)` để không ném `NullReferenceException` khi đọc Tombstone.
  - Hỗ trợ đối xứng toàn bộ **22 kiểu dữ liệu CQL** (bao gồm `TimeSpan` $\rightarrow$ `LocalTime` và `string` $\rightarrow$ `Duration`) qua `NpOnTypeConverter` (`NpOn.Data.Abstractions`), static `DbType` caching và `PrimaryKeyCache`.

### Kiểm Chứng IL Emit Đa Nền Tảng

```bash
# POSIX Bash
dotnet test NpOn.Core/NpOn.Core.slnx -c Release
dotnet test NpOn.Core.Infras/NpOn.Core.Infras.slnx -c Release
```

```powershell
# PowerShell (PS 5.1 & pwsh 7+)
dotnet test NpOn.Core/NpOn.Core.slnx -c Release
dotnet test NpOn.Core.Infras/NpOn.Core.Infras.slnx -c Release
```

---

## 🇻🇳 Bảng Dịch & Mô Tả Thuật Ngữ (Tiếng Anh → Tiếng Việt → Mô Tả Tiếng Việt)

| Thuật ngữ Tiếng Anh | Dịch sang Tiếng Việt | Mô tả Tiếng Việt |
| :--- | :--- | :--- |
| **ArrayPool** | Kho tái sử dụng mảng | `ArrayPool<object?>.Shared` cấp và thu hồi mảng dữ liệu phẳng với `clearArray: true` để tránh giữ rác trên Managed Heap. |
| **Atomic Pool Return** | Hoàn trả về hồ tài nguyên nguyên tử | Dùng `Interlocked.Exchange` đảm bảo mỗi block/page/wrapper chỉ được trả về pool duy nhất một lần. |
| **Boxing / Unboxing** | Đóng gói / Mở gói kiểu giá trị | Chuyển đổi qua lại giữa Value Type trên stack và `object` trên heap bằng `OpCodes.Box` / `OpCodes.Unbox_Any`. |
| **Closure-Free Hot-Path** | Đường nóng không cấp phát closure | Dùng nhánh `[NoInlining]` slow-path + `static` lambda cho `GetOrAdd` để triệt tiêu 24–32 B/call closure trên mỗi tra cứu. |
| **Dynamic IL Emit** | Sinh mã trung gian IL động lúc chạy | Dùng `DynamicMethod` tạo mã ánh xạ dữ liệu tốc độ native C# thay thế hoàn toàn Reflection. |
| **IL Evaluation Stack** | Ngăn xếp đánh giá lệnh IL | Ngăn xếp thực thi của CLR yêu cầu cân bằng push/pop tuyệt đối để tránh `InvalidProgramException`. |
| **ObjectPoolStore** | Kho tái sử dụng đối tượng wrapper | Lưu trữ và tái cấp phát các wrapper kết quả truy vấn trong `finally` để giữ `GC Gen2 = 0`. |
| **WrapperCacheStore** | Kho đệm delegate đã biên dịch | Lưu trữ vĩnh viễn các delegate sinh bởi IL Emit theo cặp `(TargetType, SchemaSignature)`. |
| **Zero-Allocation** | Không cấp phát bộ nhớ rác | Tối ưu đường nóng để không tạo đối tượng thừa trên heap, bảo vệ độ trễ và Garbage Collector. |
