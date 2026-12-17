# Rule 07: Strongly-Typed Enums, Prohibition of Magic Numbers & UUIDv7

## 1. Cấm Tuyệt Đối Magic Numbers

Trong toàn bộ codebase `NpOn.Net V3` (Entities, Domains, DTOs, Gateways, StorageAdapters, Queries):
- **TUYỆT ĐỐI CẤM** dùng số nguyên trần (`0`, `1`, `2`, `-1`,...) để biểu thị trạng thái, kết quả xử lý, loại thao tác dữ liệu, hoặc định danh engine DB.
- Mọi enum bắt buộc gắn `[Display(Name = "...")]` viết bằng **Tiếng Anh** (ví dụ: `[Display(Name = "Pending")]`).
- Các enum trọng tâm: `EDb` (`Postgres = 3`, `ClickHouse = 9`, `Sqlite = 14`, ...), `ESagaStatus`, `EMergeClassification`, `ESagaInboxProcessingResult`, `EExecType`, `EDbAccessMode`.

```csharp
// SAI:
public int Status { get; set; } = 1;

// ĐÚNG CHUẨN:
public ESagaStatus Status { get; set; } = ESagaStatus.Executing;
```

---

## 2. Quy Chuẩn Khởi Tạo Định Danh Toàn Cục (`IndexerMode` — UUID v7)

- **Mặc định toàn hệ thống là UUID Version 7 (`Guid.CreateVersion7()`)**:
  - Dùng `IndexerMode.CreateGuid()`, `IndexerMode.CreateGuidV7()`, `IndexerMode.CreateSagaId()`, `IndexerMode.CreateAuditId()` (`Version == 7`, sắp xếp theo thời gian chuẩn RFC 9562 để triệt tiêu B-Tree Page Splits).
- **Chuyên biệt theo ngữ cảnh**:
  - `IndexerMode.CreateGuidV4()`: Cho security nonce / token cần ẩn mốc thời gian tạo.
  - `IndexerMode.CreateCombGuid()`: Cho MSSQL Clustered Index.
  - `IndexerMode.CreateShortGuid()`: Cho URL slug / header ngắn 22 ký tự URL-safe Base64.

---

## 🇻🇳 Bảng Dịch & Mô Tả Thuật Ngữ (Tiếng Anh → Tiếng Việt → Mô Tả Tiếng Việt)

| Thuật ngữ Tiếng Anh | Dịch sang Tiếng Việt | Mô tả Tiếng Việt |
| :--- | :--- | :--- |
| **B-Tree Page Split** | Phân mảnh tách trang B-Tree | Hiện tượng chèn UUID v4 ngẫu nhiên gây tách trang chỉ mục; được khắc phục bằng UUID v7 có thứ tự thời gian. |
| **Magic Number** | Số ma thuật không rõ ngữ nghĩa | Số nguyên trần đặt trực tiếp trong logic thay cho hằng số hoặc Strongly-Typed Enum. |
| **Strongly-Typed Enum** | Kiểu liệt kê định kiểu mạnh | Kiểu `enum` tường minh có `[Display(Name = "...")]` bằng tiếng Anh cho mọi trạng thái nghiệp vụ. |
