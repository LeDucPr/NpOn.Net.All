---
name: bilingual-glossary-documentation
description: "Chuẩn hóa và dịch song ngữ Anh-Việt toàn bộ thuật ngữ kỹ thuật trong NpOn.Net V3; tự động sinh mục đối chiếu Thuật ngữ Tiếng Anh -> Dịch Tiếng Việt -> Mô tả Tiếng Việt ở cuối mỗi tài liệu Markdown (README, GLOSSARY, ARCHITECTURE, SKILL.md, báo cáo)."
---

# Kỹ Năng Chuẩn Hóa & Dịch Thuật Ngữ Song Ngữ (`Bilingual Glossary & Documentation Skill`)

Kỹ năng này hướng dẫn AI Agent và Developer chuẩn hóa cách dịch thuật ngữ kỹ thuật sang **Tiếng Việt** trong toàn bộ hệ sinh thái 4-repo **NpOn.Net V3**, đồng thời bảo đảm mọi tài liệu kỹ thuật đều có **bảng đối chiếu Thuật ngữ Tiếng Anh → Dịch sang Tiếng Việt → Mô tả Tiếng Việt ở cuối file**.

---

## 1. Khi Nào Cần Kích Hoạt Kỹ Năng Này

1. Tạo mới hoặc cập nhật từ điển thuật ngữ [GLOSSARY.md](../../../GLOSSARY.md), [README.md](../../../README.md), [AGENTS.md](../../../AGENTS.md), hoặc các tài liệu `ARCHITECTURE.md` và `SKILL.md`.
2. Người dùng yêu cầu dịch các thuật ngữ kỹ thuật sang Tiếng Việt hoặc ánh xạ ngược thuật ngữ Tiếng Việt sang Tiếng Anh kèm giải thích.
3. Viết báo cáo kiểm định kiến trúc, rà soát bảo mật, tối ưu hiệu năng hoặc tài liệu vận hành DevOps cần phụ lục thuật ngữ ở cuối file.

---

## 2. Quy Chuẩn Trình Bày Thuật Ngữ Song Ngữ

### 2.1 Quy tắc dịch trong nội dung chính
- Ở lần xuất hiện đầu tiên hoặc tiêu đề mục, luôn viết theo mẫu:
  `**English Term** (*Dịch sang Tiếng Việt*)`
  *Ví dụ:* `**Thin Edge Gateway** (*Cổng biên mỏng*)`, `**Dynamic IL Emit** (*Sinh mã trung gian IL động lúc chạy*)`, `**Push Revocation** (*Thu hồi phiên tức thời dạng đẩy*)`.
- **Giữ nguyên tên định danh mã nguồn** (`ObjectPoolStore`, `SemaphoreSlim`, `EInterServiceIdentity`, `HttpEdgeProgram`, `GrpcWorkerProgram`) và **tên sản phẩm/giao thức chuẩn quốc tế** (`Envoy`, `YARP`, `gRPC`, `JWKS`, `PostgreSQL`, `ScyllaDB`, `SPIFFE`, `XFCC`) bên cạnh phần dịch nghĩa Tiếng Việt tự nhiên.
- Đối chiếu với nguồn sự thật thống nhất tại [GLOSSARY.md](../../../GLOSSARY.md) để giữ đồng bộ bản dịch giữa 4 repo.

### 2.2 Quy tắc bảng phụ lục ở cuối file Markdown
- **Tài liệu hướng người dùng / kiến trúc ngoài** (`README.md`, `AGENTS.md`, `ARCHITECTURE.md`, `GLOSSARY.md`, báo cáo kiểm toán): tạo mục phụ lục bảng 3 cột ở cuối file:
- **Tài liệu nội bộ của Agent** (`.agents/skills/*/SKILL.md` và `.agents/rules/*.md`): **chỉ chèn 1 dòng liên kết về [GLOSSARY.md](../../../GLOSSARY.md)** thay vì lặp lại bảng thuật ngữ (tiết kiệm ~67 KB token cho mỗi lần nạp ngữ cảnh).

```markdown
## 🇻🇳 Bảng Dịch & Mô Tả Thuật Ngữ (Tiếng Anh → Tiếng Việt → Mô Tả Tiếng Việt)

| Thuật ngữ Tiếng Anh | Dịch sang Tiếng Việt | Mô tả Tiếng Việt |
| :--- | :--- | :--- |
| **English Term** | Bản dịch Tiếng Việt chuẩn | Mô tả ngắn gọn vai trò và ngữ cảnh áp dụng trong NpOn.Net V3. |
```

---

## 3. Quy Trình Thực Thi 4 Bước

1. **Bước 1 — Quét & Trích xuất thuật ngữ:**
   - Rà soát thay đổi trong `NpOn.Core`, `NpOn.Core.Infras`, `NpOn.Platform`, `NpOn.Net.V3`, `scripts/`, `.github/` hoặc tài liệu mục tiêu.
   - Ghi nhận toàn bộ thuật ngữ mới về kiến trúc DAG, Code-First gRPC, Stateless Edge Auth (JWKS/Push Revocation), Database-per-Service, hiệu năng UDAL, Saga và DevOps đa nền tảng.
2. **Bước 2 — Chuẩn hóa ánh xạ Anh ↔ Việt:**
   - Ánh xạ về **thuật ngữ Tiếng Anh chuẩn quốc tế** trước, rồi chuẩn hóa cột `Dịch sang Tiếng Việt` và `Mô tả Tiếng Việt` khớp với [GLOSSARY.md](../../../GLOSSARY.md).
3. **Bước 3 — Cập nhật nội dung & Bảng cuối file:**
   - Bổ sung dạng `**English Term** (*Dịch sang Tiếng Việt*)` vào nội dung chính và điền đầy đủ bảng 3 cột ở cuối file.
4. **Bước 4 — Kiểm chứng (`Validation`):**
   - Kiểm tra bảng Markdown cuối file khớp chính xác 3 cột (`|`), không trùng lặp khóa thuật ngữ Tiếng Anh và mọi liên kết tương đối đều hợp lệ.

---

## 4. Bảng Quy Chuẩn Dịch Thuật Ngữ Cốt Lõi `NpOn.Net V3`

| Nhóm | Thuật ngữ Tiếng Anh | Dịch sang Tiếng Việt chuẩn |
|---|---|---|
| **Multi-Repo DAG** | Acyclic DAG | Đồ thị phụ thuộc có hướng không chu trình |
| **Multi-Repo DAG** | Database-per-Service Ownership | Quyền sở hữu cơ sở dữ liệu độc lập theo dịch vụ |
| **Gateway / Auth** | Thin Edge Gateway | Cổng biên mỏng ở rìa hệ thống |
| **Gateway / Auth** | Stateless Edge Auth (JWKS) | Xác thực không trạng thái tại cổng biên qua JWKS |
| **Gateway / Auth** | Push Revocation | Thu hồi phiên tức thời dạng đẩy |
| **Gateway / Auth** | Fail-Closed Policy | Chính sách từ chối an toàn khi lỗi |
| **Mạng & gRPC** | Code-First gRPC | Giao tiếp gRPC ưu tiên mã nguồn C# (`protobuf-net.Grpc`) |
| **Mạng & gRPC** | h2c (HTTP/2 Cleartext) | Giao thức HTTP/2 nội bộ không mã hóa TLS |
| **Hiệu năng / UDAL** | Dynamic IL Emit | Sinh mã trung gian IL động lúc chạy |
| **Hiệu năng / UDAL** | Zero-Allocation | Không cấp phát bộ nhớ rác trên hot-path |
| **Hiệu năng / UDAL** | Driver Parity | Tính đối xứng ngang hàng giữa các driver CSDL |
| **Saga / Data** | Optimistic Concurrency Control | Kiểm soát xung đột đồng thời lạc quan |
| **Saga / Data** | Transactional Outbox / Inbox | Hộp thư đi / đến gắn giao dịch CSDL |
| **DevOps & Build** | Central Package Management (CPM) | Quản lý gói NuGet tập trung |
| **DevOps & Build** | Immutable SemVer | Phiên bản ngữ nghĩa bất biến |

---

## 🇻🇳 Bảng Dịch & Mô Tả Thuật Ngữ (Tiếng Anh → Tiếng Việt → Mô Tả Tiếng Việt)

| Thuật ngữ Tiếng Anh | Dịch sang Tiếng Việt | Mô tả Tiếng Việt |
| :--- | :--- | :--- |
| **Bilingual Glossary** | Từ điển thuật ngữ song ngữ | Tài liệu đối chiếu chuẩn Anh–Việt giúp AI Agent và Developer thống nhất cách hiểu kỹ thuật. |
| **Cross-Reference Consistency** | Tính đồng nhất tham chiếu chéo | Bảo đảm cùng một thuật ngữ chỉ có một bản dịch chuẩn giữa `GLOSSARY.md`, `AGENTS.md` và các `SKILL.md`. |
| **Markdown Appendix Table** | Bảng phụ lục chuẩn cuối tài liệu | Mục 3 cột bắt buộc ở cuối mỗi tài liệu kỹ thuật (`Thuật ngữ Tiếng Anh`, `Dịch sang Tiếng Việt`, `Mô tả Tiếng Việt`). |
| **Single Source of Truth** | Nguồn sự thật duy nhất | Vai trò của `GLOSSARY.md` làm chuẩn mực chung cho mọi thuật ngữ trong toàn workspace. |
