# Rule 02: Dynamic IL Emit, Property-Based Records & Zero-Allocation Guidelines

## 1. Vai Trò Cốt Lõi Của Dynamic IL Emit

Trong `NpOn.Core` và `NpOn.Core.Infras`, hiệu năng ánh xạ dữ liệu đạt mức native thông qua `System.Reflection.Emit.DynamicMethod`:
- Các thành phần trọng yếu: `DynamicObjectMapper`, `NpOnWrapperResultToObjectExtensions`, `PostgresMappingExtensions`, `ClickHouseMappingExtensions`, `CassandraMappingExtensions`, `JsonModeWithCache`, `DomainMetadataCache`, `CompiledSagaMetadata`, `BulkDomainRowExtractor`.
- **Tương đương Native Code**: Delegate được sinh một lần và biên dịch JIT, thực thi tốc độ tương đương mã C# viết tay.

---

## 2. Nguyên Tắc BẮT BUỘC Với IL Emit & Property-Based `record`

1. **TUYỆT ĐỐI KHÔNG bypass hoặc vô hiệu hóa IL Emit**:
   - Cấm thay thế IL Emit bằng Reflection (`PropertyInfo.SetValue`) hoặc mapper reflection trên hot-path.
2. **Chuẩn Property-Based `record` cho DTO & ReadModel**:
   - 100% `BaseCtrl`, `BaseDomain`, Commands, Queries, Events, ReadModels, Domains, gRPC Contracts và Request/OutputModels phải là **property-based `record`** có parameterless constructor công khai (`GetConstructor(Type.EmptyTypes) != null`) và `[ProtoContract]` / `[ProtoMember(N)]`.
   - Mọi ReadModel được ánh xạ qua `DynamicObjectMapper` bắt buộc có setter ghi được (`CanWrite == true` / `{ get; set; }`). **Cấm** dùng positional primary-constructor `record Foo(int A)` trên các DTO ánh xạ/tuần tự hóa.
3. **Quản lý IL Evaluation Stack nghiêm ngặt**:
   - Mọi lệnh `OpCodes.Call`, `OpCodes.Callvirt`, `OpCodes.Newobj` phải cân bằng stack push/pop tuyệt đối (stack balance là `0` hoặc `1` tại `OpCodes.Ret`).
   - Khi gọi method có giá trị trả về mà không dùng kết quả, bắt buộc emit `OpCodes.Pop`.
4. **Boxing / Unboxing & Nullable Types**:
   - Value types (`int`, `long`, `Guid`, `DateTime`, `Enum`, `Nullable<T>`) khi đọc từ `object` phải `OpCodes.Unbox_Any` hoặc chuyển qua `NpOnTypeConverter`; khi ghi ra `object` phải `OpCodes.Box`.
5. **Delegate Caching qua `WrapperCacheStore`**:
   - Mỗi kiểu `Type` / schema key chỉ sinh `DynamicMethod` đúng một lần và lưu trong `WrapperCacheStore` / `ConcurrentDictionary` (0% recompilation trên hot-path).

---

## 3. Zero-Allocation, Object Pooling & Exact-Size Buffers

- Wrapper trung gian (`NpOnWrapperResult`, `ITabularResultSet`, `RowWrapper`, `CollectionWrapper`) phải thuê và trả qua `IObjectPoolStore` (`Get` / `Return` / `Dispose`).
- Buffer dữ liệu phẳng thuê từ `ArrayPool<object?>.Shared` và trả lại trong `finally`.
- Ngoại lệ quan trọng cho `NpOnDbExecuteCommand.Parameters` trong `NpOn.LocalQueryCatalog`: dùng `Array.Empty<INpOnDbCommandParam>()` cho 0 tham số và mảng kích thước chính xác `new INpOnDbCommandParam[n]` nhân bản từ `FrozenDictionary` template (không dùng `ArrayPool.Shared.Rent()` vì để lại phần tử `null` dư ở cuối mảng).
- Logging trên hot-path bắt buộc dùng `[LoggerMessage]` source-generated zero-allocation; cấm `Console.WriteLine`.

---

## 🇻🇳 Bảng Dịch & Mô Tả Thuật Ngữ (Tiếng Anh → Tiếng Việt → Mô Tả Tiếng Việt)

| Thuật ngữ Tiếng Anh | Dịch sang Tiếng Việt | Mô tả Tiếng Việt |
| :--- | :--- | :--- |
| **Dynamic IL Emit** | Sinh mã trung gian IL động | Kỹ thuật dùng `DynamicMethod` sinh mã máy ánh xạ dữ liệu tốc độ native lúc chạy. |
| **Evaluation Stack Balance** | Cân bằng ngăn xếp định giá IL | Bảo đảm số lượng phần tử push/pop trên IL stack khớp chuẩn xác tại điểm `Ret`. |
| **Property-Based Record** | Bản ghi C# khai báo theo thuộc tính | Kiểu `record` có constructor không tham số và thuộc tính `{ get; set; }` tương thích IL Emit & gRPC. |
| **Zero-Allocation** | Không cấp phát bộ nhớ rác | Tái sử dụng đối tượng qua `IObjectPoolStore` và `ArrayPool<T>` nhằm giữ `GC Gen2 = 0`. |
