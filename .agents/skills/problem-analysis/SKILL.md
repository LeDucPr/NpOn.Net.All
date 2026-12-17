---
name: problem-analysis
description: "Kỹ năng chuyên gia phân tích vấn đề và phản biện kiến trúc trước khi cài đặt cho NpOn.Net V3: đối chiếu giả thuyết với luồng code thực tế, săn lỗi bất biến (RYOW, Cache Poisoning, OCC, Read-Modify-Write, Writable CTE, Control/Data-Plane coupling), loại bỏ over-engineering và chốt phương án tối giản an toàn."
---

# Kỹ Năng Chuyên Gia Phân Tích Vấn Đề (`Problem & Invariant Analysis Skill`)

Kỹ năng này chuẩn hóa quy trình **phân tích phản biện trước khi viết code (*Pre-Implementation Problem Analysis*)** trong **NpOn.Net V3**, giúp phân tách rạch ròi giữa **độ phức tạp thiết yếu (*Essential Complexity*)** và **kỹ thuật hóa quá mức (*Over-Engineering*)** dựa trên bằng chứng mã nguồn thực tế.

---

## 1. Khi Nào Cần Kích Hoạt

1. Đề xuất tính năng hạ tầng diện rộng (Read-Replica Routing, Caching, Saga, Multi-Engine Failover, Sharding, Stateless Edge Auth / JWKS Rotation).
2. Có hai phương án đối lập: một phương án "đầy đủ nhưng phức tạp" và một phương án "đơn giản hơn nhưng có thể ẩn chứa edge-case".
3. Cần kiểm toán schema dịch vụ, quyền RBAC/JWKS, hoặc hợp đồng Code-First gRPC trước khi sửa đổi diện rộng trên nhiều repo.

---

## 2. Quy Trình Phân Tích 5 Bước Dựa Trên Bằng Chứng Thực Tế

### Bước 1 — Tách Biến Giả Thuyết & Phạm Vi Thật (`Decompose the Thesis`)
- Viết lại luận điểm của đề xuất thành các khẳng định kiểm chứng được (*falsifiable claims*).
- Xác định rõ **những gì đang chạy đúng** và **các bất biến không được phá vỡ** (4-Repo Acyclic DAG, Database-per-Service Ownership, Dynamic IL Emit, Zero-Allocation, Fail-Closed Auth, Strongly-Typed Enums).

### Bước 2 — Truy Vết Luồng Thực Tế Trong Mã Nguồn (`Evidence-First Code Trace`)
- Đọc thẳng các luồng gọi thật xuyên suốt `NpOn.Net.V3` (`Gateways/` $\rightarrow$ `Services/` $\rightarrow$ `*StorageAdapter/` $\rightarrow$ local SQL/migrations) và `NpOn.Platform` / `NpOn.Core.Infras` / `NpOn.Core`.
- Mọi nhận định phải kèm **đường dẫn tệp + số dòng chính xác**.

### Bước 3 — Săn Lỗi Bất Biến Ẩn (`Invariant & Failure-Mode Hunt`)
Bắt buộc rà soát 7 nhóm bất biến dễ gãy nhất trong hệ thống phân tán **NpOn.Net V3**:
1. **Read-Your-Own-Writes (RYOW)** cùng request và **xuyên request (`Cross-Request RYOW`)** (ví dụ: ghi DB rồi dựng lại cache hoặc thu hồi phiên rồi request kế tiếp đi qua Gateway).
2. **Cache Poisoning** (*Nhiễm độc bộ nhớ đệm*): dữ liệu trễ từ replica hoặc L2 TTL dài làm sống lại trạng thái đã thu hồi.
3. **Read-Modify-Write (RMW) & Uniqueness Invariants**: đọc bản ghi cũ rồi ghi đè toàn bộ (lost update) hoặc phá vỡ tính duy nhất.
4. **Optimistic Concurrency Control (OCC) & Locks**: các câu `SELECT version`, `pg_advisory_xact_lock`, `FOR UPDATE` chạy nhầm phạm vi transaction.
5. **False-Read / Mutating Queries**: Writable CTE mở đầu bằng `WITH ... (DELETE/INSERT/UPDATE)`, `SELECT fn_mutate()`, hoặc `BulkMerge` gắn nhầm cờ read-only/retryable.
6. **Static / Cross-Host State Leaks**: trường `static` lưu host/key/cache bị chia sẻ nhầm giữa Primary và Replica hoặc giữa các test host song song.
7. **Control-Plane on Data-Plane Coupling**: đặt lời gọi cấu hình/đồng bộ bên ngoài (như catalog bên ngoài, startup RPC sync, hoặc per-request Auth gRPC) vào đường nóng gây mất **Static Stability**.

### Bước 4 — Cắt Bỏ Độ Phức Tạp Thừa (`Ruthless Simplification`)
- Với từng cơ chế đề xuất (`AsyncLocal` scope, decorator, enum mới, cấu hình mới): hỏi *"Nếu bỏ nó đi, lỗ hổng cụ thể nào (kèm file + dòng) sẽ mở ra? Có cách giải nào cô lập hơn tại biên hạ tầng mà không làm bẩn code nghiệp vụ không?"*
- Ưu tiên **Fail-Safe Default** (chưa gắn nhãn $\rightarrow$ đi nhánh an toàn nhất: Primary / không tự retry; Auth lỗi $\rightarrow$ Fail-Closed `401`/`503`).

### Bước 5 — Chốt Phương Án & Báo Cáo Kiểm Chứng (`Decision-Ready Output`)
1. **Kết luận thẳng**: Phần nào đúng 100%, phần nào có rủi ro thật.
2. **Danh sách lỗi thực tế** (kèm `file:line` và mức độ nghiêm trọng).
3. **Phương án tối giản đã bịt hết lỗ hổng** (so sánh trước/sau về số điểm chạm).
4. **Các đánh đổi nghiệp vụ hoặc phụ thuộc liên repo cần xác nhận** trước khi sửa mã nguồn.

---

## 🇻🇳 Bảng Dịch & Mô Tả Thuật Ngữ (Tiếng Anh → Tiếng Việt → Mô Tả Tiếng Việt)

| Thuật ngữ Tiếng Anh | Dịch sang Tiếng Việt | Mô tả Tiếng Việt |
| :--- | :--- | :--- |
| **Cache Poisoning** | Nhiễm độc bộ nhớ đệm | Dữ liệu cũ đọc từ node bị trễ bị lưu vào cache TTL dài, làm sai lệch trạng thái hệ thống kéo dài. |
| **Cross-Request RYOW** | Đọc lại dữ liệu vừa ghi xuyên yêu cầu | Request B đọc ngay kết quả vừa được Request A ghi trước đó (như thu hồi phiên xong request kế tiếp bị chặn ngay). |
| **Essential Complexity** | Độ phức tạp thiết yếu | Mức độ phức tạp tối thiểu bắt buộc phải có để bảo vệ tính đúng đắn và an toàn dữ liệu. |
| **Fail-Safe Default** | Mặc định an toàn khi chưa rõ | Đẩy truy vấn mơ hồ về Primary, không tự retry, và từ chối Auth khi trạng thái chưa xác minh được. |
| **Falsifiable Claim** | Khẳng định kiểm chứng được | Giả thuyết kỹ thuật được phát biểu rõ ràng để kiểm tra đúng/sai trực tiếp trên mã nguồn thực tế. |
| **Invariant** | Bất biến hệ thống | Quy tắc đúng đắn không bao giờ được vi phạm trong mọi kịch bản đồng thời hay lỗi mạng. |
| **Over-Engineering** | Kỹ thuật hóa quá mức | Đưa thêm lớp trừu tượng hoặc cơ chế phức tạp khi không thực sự cần thiết cho bài toán. |
| **Read-Modify-Write (RMW)** | Đọc - Sửa - Ghi | Luồng đọc trạng thái cũ để tính toán rồi ghi đè lại, dễ mất cập nhật nếu đọc từ Replica bị trễ. |
| **Static Stability** | Tính ổn định tĩnh | Khả năng Data-Plane tiếp tục phục vụ ổn định ngay cả khi Control-Plane gián đoạn. |
| **Writable CTE** | Biểu thức bảng tạm có ghi dữ liệu | Câu SQL mở đầu bằng `WITH` nhưng chứa `INSERT`/`UPDATE`/`DELETE`, bắt buộc chạy trên Primary. |
