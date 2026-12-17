---
name: cross-review-governance
description: "Quy trình kiểm soát chéo đa tác nhân (Multi-Agent Cross-Review) cho NpOn.Net V3: quản lý quyền sở hữu tệp tách rời, cổng bàn giao song song, phương pháp kiểm toán bằng chứng file:line, đồng bộ NuGet feed đa nền tảng và bộ tiêu chí phê duyệt 10 điểm (CR-01 đến CR-10)."
---

# Kỹ Năng Kiểm Soát Chéo & Quản Trị Phê Duyệt (`Cross-Review Governance Skill`)

Kỹ năng này chuẩn hóa quy trình **Multi-Agent Cross-Review** (*Kiểm soát chéo đa tác nhân*), điều phối song song giữa các orchestrator/worker và bộ tiêu chí phê duyệt chuẩn kỹ thuật trong hệ sinh thái 4-repo **NpOn.Net V3**.

---

## 1. Quyền Sở Hữu Tệp Tách Rời & Cổng Bàn Giao Song Song (`Disjoint File Ownership`)

1. **Kiểm tra phạm vi trước khi chạm tệp:**
   - Trước khi chỉnh sửa bất kỳ đường dẫn nào, bắt buộc đọc `PEERS.md`, `SPEC.md` và kiểm tra `git status` để xác định ranh giới sở hữu tệp đang hoạt động.
2. **Cổng bàn giao phiên song song (`Parallel-Session Handoff Gate`):**
   - **TUYỆT ĐỐI KHÔNG** sửa đổi tệp thuộc quyền ghi của phiên đồng cấp khi phiên đó chưa hoàn tất hoặc chưa phát thông báo bàn giao (**Explicit Peer Handoff**).
   - Trong lúc chờ bàn giao, tác nhân kiểm soát chỉ thực hiện **Read-Only Audit** và xuất báo cáo vào thư mục trạng thái teamwork.
3. **Đồng bộ gói NuGet đa repo sau khi sửa tầng thượng nguồn:**
   - Khi thay đổi mã nguồn trong `NpOn.Core`, `NpOn.Core.Infras`, hoặc `NpOn.Platform`, **BẮT BUỘC** cập nhật local feed (`.npon/packages`) hoặc chạy chế độ `UseLocalProjectReferences=true` đồng bộ trên tất cả tầng trước khi kiểm chứng `NpOn.Net.V3`, tránh đọc nhầm `.nupkg` cũ:
     ```bash
     ./scripts/pack-feed.sh
     ./scripts/verify-workspace.sh
     ```
     ```powershell
     ./scripts/pack-feed.ps1
     ./scripts/verify-workspace.ps1
     ```

---

## 2. Phương Pháp Kiểm Toán Dựa Trên Bằng Chứng (`Evidence-First Audit Method`)

Mọi kết luận **PASS** hoặc **FAIL** phải kèm bằng chứng thực tế:

1. **Trích dẫn chính xác `file:line`:** Đọc trực tiếp file mục tiêu và ghi rõ đường dẫn + số dòng.
2. **Xác minh thực thi bắt buộc trên cây mã nguồn cuối (Đa Nền Tảng):**
   - **Kiểm chứng toàn workspace (cả NuGet feed mode & `UseLocalProjectReferences=true`)**:
     ```bash
     ./scripts/verify-workspace.sh
     ```
     ```powershell
     ./scripts/verify-workspace.ps1
     ```
   - **Kiểm định từng repo độc lập (`Release`)**:
     ```bash
     dotnet test NpOn.Core/NpOn.Core.slnx -c Release
     dotnet test NpOn.Core.Infras/NpOn.Core.Infras.slnx -c Release
     dotnet test NpOn.Platform/NpOn.Platform.slnx -c Release
     dotnet test NpOn.Net.V3/NpOn.Net.V3.slnx -c Release
     ```
   - **Kiểm định hiệu năng & 13-Engine Driver Parity (`NpOn.OmsDapper`)**: Xác nhận `OpsPerSec > 10,000` và `GC Gen2 == 0`; nếu fixture hạ tầng ngoài không khả dụng, ghi rõ log probe chẩn đoán — tuyệt đối không bỏ qua âm thầm.

---

## 3. Bộ Tiêu Chí Kiểm Soát Chéo & Phê Duyệt 10 Điểm (`CR-01`–`CR-10`)

| Mã | Tiêu chí kiểm soát | Ngưỡng Đạt (Pass Threshold) & Phương pháp xác minh | Phân loại khi rớt |
|---|---|---|---|
| **CR-01** | **4-Repo Acyclic DAG Integrity** | `NpOn.Core` không tham chiếu tầng ngoài; `NpOn.Platform` không tham chiếu `NpOn.Core.Infras` hay `NpOn.Net.V3`; Messaging (`Kafka`, `RabbitMq`, `ZeroMq`, `Mqtt`, `Nats`) không kéo `NpOn.Data`. | **Blocker (`Critical`)** |
| **CR-02** | **Gateway Isolation, Database-per-Service & CPM** | `NpOn.SSO` có **0** DB driver; không dịch vụ nào phụ thuộc catalog SQL tập trung lúc chạy; **0** `Version="..."` trong `.csproj` (100% CPM). | **Blocker (`Critical`)** |
| **CR-03** | **Minimal Host & Pure Code-First gRPC** | Thư viện dùng `Microsoft.NET.Sdk` (0 `Sdk.Web`); gRPC microservices dùng `GrpcWorkerProgram`; 100% hợp đồng dùng `protobuf-net.Grpc` (`[ServiceContract]`/`[DataContract]`), 0 `.proto` thủ công. | **Blocker (`High`)** |
| **CR-04** | **DI Lifetime & Container Hygiene** | **0** `BuildServiceProvider()`, **0** `IServiceProvider` Service Locator trong nghiệp vụ, **0** **Captive Dependency** (`ValidateScopes` + `ValidateOnBuild` pass trên mọi host), **0** đăng ký singleton trùng lặp. | **Blocker (`High`)** |
| **CR-05** | **Stateless Edge Auth & No Global Mutable State** | `NpOn.Security.Jwt` xác thực JWKS bất đối xứng + Push Revocation (0 gRPC đồng bộ/request), **Fail-Closed** khi lỗi; **0** trạng thái tĩnh toàn cục; config đi qua `IOptions<T>` + `ValidateOnStart()`. | **Blocker (`Critical`)** |
| **CR-06** | **Fluent `.Method()` Ergonomics** | Extension theo chuẩn `AddNpOn*().With*()` / `UseNpOn*()` / `MapNpOn*()`, **0** tham số `out`, **0** tiền tố `Use*` trên `IServiceCollection`. | **Blocker (`High`)** / **Advisory (`Low`)** |
| **CR-07** | **Async/Await & Resource Safety** | **0** `.Result`, `.Wait()`, `.GetAwaiter().GetResult()` trên hot-path/DI; truyền `CancellationToken`; giải phóng chuẩn `IDisposable`, `SemaphoreSlim`, và pooled buffers. | **Blocker (`Critical`)** |
| **CR-08** | **Junior Readability & Error Hygiene** | Độ sâu lồng ghép $\le 3$, có Guard Clauses & Early Return, dùng `throw;` (cấm `throw e;`), **0** `Console.WriteLine`, XML `<summary>` trên public API, Strongly-Typed Enums (**0 Magic Numbers**). | **Blocker (`High`)** / **Advisory (`Low`)** |
| **CR-09** | **DTO Immutability & Cross-Platform Tooling** | Options/Result DTO mới dùng `record`; `*RModel` ánh xạ bởi IL Emit pass roundtrip; script `.sh`/`.githooks` dùng LF và `.ps1` tương thích PS 5.1 + `pwsh` 7+ không path/cmdlet riêng Windows. | **Blocker (`Critical`)** |
| **CR-10** | **IL Emit, Zero-Allocation & 13-Engine Parity** | Dynamic IL Emit nguyên vẹn (`OpsPerSec > 10,000`, `Gen2 == 0`); 22 kiểu CQL trên `NpOn.Data.Cassandra` đạt Null-Safety & parity với Postgres; `NpOn.OmsDapper` không suy giảm. | **Blocker (`Critical`)** |

### Điều kiện Tự Động Phê Duyệt (`Auto-Approval Conditions`)
1. Đạt **10/10 PASS** từ `CR-01` đến `CR-10` (**0 Blocker** `Critical`/`High`).
2. Có bằng chứng thực thi mới nhất (`verify-workspace` + `dotnet test`) trên đúng cây mã nguồn cuối.
3. Mọi điểm `Advisory (Low)` còn lại đã ghi nhận rõ phạm vi không ảnh hưởng an toàn hay kiến trúc.

---

## 4. Vòng Lặp Leo Thang & Khắc Phục (`Escalation & Remediation Loop`)

1. **Phản hồi có cấu trúc về chủ sở hữu tệp:** Gửi `CR-XX`, mức độ (`Blocker`/`Advisory`), vị trí `file:line`, và giải pháp chuẩn; không sửa đè tệp peer khi chưa bàn giao.
2. **Tái kiểm chứng trên trạng thái cuối:** Sau khi sửa, chạy lại `./scripts/pack-feed.*` + `./scripts/verify-workspace.*` trước khi đóng lỗi.
3. **Cổng Độc Lập Hai Tầng (`Gate 1 Reviewer` + `Gate 2 Challenger`):** Reviewer chấm điểm `CR-01`–`CR-10` bằng chứng thực; Challenger kiểm tra edge cases, concurrency, IL Emit / JWKS fail-closed trước khi ký chấp thuận.

---

## 🇻🇳 Bảng Dịch & Mô Tả Thuật Ngữ (Tiếng Anh → Tiếng Việt → Mô Tả Tiếng Việt)

| Thuật ngữ Tiếng Anh | Dịch sang Tiếng Việt | Mô tả Tiếng Việt |
| :--- | :--- | :--- |
| **Advisory** | Khuyến nghị cải thiện | Phát hiện mức thấp (`Low`) không chặn phê duyệt nếu đã kiểm chứng an toàn chức năng và kiến trúc. |
| **Auto-Approval Conditions** | Điều kiện tự động phê duyệt | Tập hợp điều kiện cứng (`10/10 PASS`, `0 Blocker`, bằng chứng mới nhất) cho phép chốt duyệt tự động. |
| **Blocker** | Lỗi chặn phê duyệt | Vi phạm mức `Critical` hoặc `High` bắt buộc phải sửa và kiểm chứng lại trước khi chấp thuận milestone. |
| **Disjoint File Ownership** | Quyền sở hữu tệp tách rời | Nguyên tắc chia vùng tệp ghi độc lập giữa các tác nhân/phiên song song để tránh xung đột ghi đè. |
| **Evidence-First Audit Method** | Phương pháp kiểm toán dựa trên bằng chứng | Quy trình review bắt buộc trích dẫn `file:line` thực tế và output lệnh build/test vừa chạy. |
| **Explicit Peer Handoff** | Bàn giao tường minh từ tác nhân đồng cấp | Thông điệp xác nhận chuyển quyền sở hữu tệp trước khi tác nhân khác được phép chỉnh sửa. |
| **Multi-Agent Cross-Review** | Kiểm soát chéo đa tác nhân | Cơ chế dùng các tác nhân độc lập (Reviewer & Challenger) thẩm định chéo thay đổi của tác nhân thực thi. |
| **Parallel-Session Handoff Gate** | Cổng kiểm soát bàn giao phiên song song | Rào chắn ngăn tác nhân sửa tệp của phiên song song đang chạy khi chưa có xác nhận bàn giao hoàn tất. |
| **Read-Only Audit** | Kiểm toán chỉ đọc | Trạng thái đánh giá mã nguồn và xuất báo cáo review mà không chỉnh sửa trực tiếp tệp trong repository. |
