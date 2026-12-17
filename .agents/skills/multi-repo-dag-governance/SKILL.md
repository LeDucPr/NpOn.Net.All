---
name: multi-repo-dag-governance
description: "Quản trị kiến trúc 4-Repo Acyclic DAG trong NpOn.Net V3 (NpOn.Core -> NpOn.Core.Infras & NpOn.Platform -> NpOn.Net.V3): phân bổ package, quy tắc tách biệt Core/Infras/Platform, cấm Sdk.Web trên thư viện, cấm ghép Messaging vào Data, và kiểm định DAG đa nền tảng."
---

# Kỹ Năng Quản Trị Kiến Trúc 4-Repo Acyclic DAG (`Multi-Repo DAG Governance Skill`)

Kỹ năng này quy định ranh giới cứng và quy tắc phụ thuộc một chiều (**Acyclic DAG** — *Đồ thị phụ thuộc có hướng không chu trình*) giữa 4 repository độc lập của hệ sinh thái **NpOn.Net V3**.

---

## 1. Cấu Trúc 4-Repository Acyclic DAG

```text
                    ┌───────────────────────────────────┐
                    │       NpOn.Core (5 packages)      │
                    └─────────────────┬─────────────────┘
                                      ▲
                 ┌────────────────────┴────────────────────┐
                 │                                         │
┌────────────────┴──────────────────┐    ┌─────────────────┴─────────────────┐
│   NpOn.Core.Infras (21 packages)  │    │     NpOn.Platform (4 packages)    │
│  13 DataProviders + 5 Messaging   │    │  Grpc, Hosting.AspNetCore,        │
│  + 3 Saga Concrete Adapters       │    │  Security.Jwt, Observability      │
└────────────────▲──────────────────┘    └─────────────────▲─────────────────┘
                 │   (Platform KHÔNG phụ thuộc Infras)     │
                 └────────────────────┬────────────────────┘
                                      │
                    ┌─────────────────┴─────────────────┐
                    │    NpOn.Net.V3 (Services/Apps)    │
                    │  NpOn.SSO, Account, Tracker, Tests│
                    └───────────────────────────────────┘
```

### 1.1 Quy Ước Từng Repository
1. **`NpOn.Core` (5 packages)**:
   - `NpOn.Core`, `NpOn.Data.Abstractions`, `NpOn.Data`, `NpOn.Messaging.Abstractions`, `NpOn.Saga`.
   - **Ràng buộc tuyệt đối**: Pure .NET CLR kernel. **Zero** DB/broker SDKs, **zero** `Microsoft.AspNetCore.App`, **zero** `Microsoft.NET.Sdk.Web`.
2. **`NpOn.Core.Infras` (21 packages)**:
   - **13 DataProviders**: Primary (`Postgres`, `Redis`, `ClickHouse`, `Cassandra`) + Specialized (`DuckDb`, `ElasticSearch`, `MinIo`, `MongoDb`, `Mssql`, `MySql`, `Neo4j`, `Sqlite`, `YugaByte`).
   - **5 Messaging Providers**: `Kafka`, `RabbitMq`, `ZeroMq`, `Mqtt`, `Nats`.
   - **3 Saga Concrete Adapters**: `NpOn.Saga.Postgres`, `NpOn.Saga.ClickHouse`, `NpOn.Saga.RabbitMq`.
   - **Ràng buộc tuyệt đối**: Chỉ phụ thuộc `NpOn.Core`. **Không** phụ thuộc `NpOn.Platform` hoặc `Microsoft.AspNetCore.App`. Các gói Messaging (`Kafka`, `RabbitMq`, `ZeroMq`, `Mqtt`, `Nats`) chỉ phụ thuộc `NpOn.Core` + `NpOn.Messaging.Abstractions` — **không** kéo `NpOn.Data` hay `NpOn.Data.Abstractions`.
3. **`NpOn.Platform` (4 packages)**:
   - `NpOn.Grpc`, `NpOn.Hosting.AspNetCore`, `NpOn.Security.Jwt`, `NpOn.Observability.Tracker`.
   - **Ràng buộc tuyệt đối**: Chỉ phụ thuộc `NpOn.Core` (tuyệt đối **không** phụ thuộc `NpOn.Core.Infras` hay `NpOn.Net.V3`). Bắt buộc dùng `<Project Sdk="Microsoft.NET.Sdk">` + `<FrameworkReference Include="Microsoft.AspNetCore.App" />` (**cấm** `Microsoft.NET.Sdk.Web`).
4. **`NpOn.Net.V3` (Gateways, Microservices, Shared Contracts, Tests)**:
   - `NpOn.SSO` (Thin Edge Gateway — zero DB drivers), `AccountService` + 5 shared contracts, `TrackerService` + 6 shared contracts (không kéo `NpOn.IAccountService`), cùng test suites (`NpOn.Architecture.Tests`, `NpOn.Integration.Tests`, `NpOn.OmsDapper`).

---

## 2. Quy Tắc Chống Chu Trình & Phát Hiện Rò Rỉ Ranh Giới

- **Chiều phụ thuộc duy nhất**: `NpOn.Net.V3` $\rightarrow$ (`NpOn.Core.Infras`, `NpOn.Platform`) $\rightarrow$ `NpOn.Core`.
- **Cấm tuyệt đối**:
  - `NpOn.Core` tham chiếu bất kỳ package nào từ `Core.Infras`, `Platform`, hoặc `Net.V3`.
  - `NpOn.Platform` tham chiếu bất kỳ concrete driver DB/broker nào trong `NpOn.Core.Infras` hoặc hợp đồng nghiệp vụ trong `NpOn.Net.V3`.
  - Messaging package kéo `NpOn.Data` vào đồ thị phụ thuộc (giữ nguyên tính tách rời giữa tầng truyền thông và tầng dữ liệu).
  - Bất kỳ library project nào (trừ executable host trong `NpOn.Net.V3`) khai báo `Microsoft.NET.Sdk.Web`.

### 2.1 Lệnh Kiểm Tra Ranh Giới Đa Nền Tảng

```bash
# POSIX Bash: Kiểm tra Sdk.Web trong thư viện và kiểm tra Messaging không kéo NpOn.Data
grep -rn "Microsoft.NET.Sdk.Web" NpOn.Core/ NpOn.Core.Infras/ NpOn.Platform/ || echo "OK: No Sdk.Web in libraries"
grep -rn "NpOn.Data" NpOn.Core.Infras/src/Messaging/ || echo "OK: Messaging decoupled from NpOn.Data"
```

```powershell
# PowerShell (PS 5.1 & pwsh 7+)
Get-ChildItem -Path NpOn.Core, NpOn.Core.Infras, NpOn.Platform -Recurse -Filter "*.csproj" |
    Select-String -Pattern "Microsoft\.NET\.Sdk\.Web"
Get-ChildItem -Path NpOn.Core.Infras/src/Messaging -Recurse -Filter "*.csproj" |
    Select-String -Pattern "NpOn\.Data"
```

---

## 3. Quy Trình Đưa Package Mới Vào DAG

1. **Xác định đúng tầng repo**:
   - Interface trừu tượng / primitive zero-allocation? $\rightarrow$ `NpOn.Core`.
   - Driver kết nối DB/Broker cụ thể hoặc Saga storage adapter? $\rightarrow$ `NpOn.Core.Infras`.
   - Middleware ASP.NET Core / Hosting / Security / Telemetry? $\rightarrow$ `NpOn.Platform`.
   - Endpoint / Service nghiệp vụ? $\rightarrow$ `NpOn.Net.V3`.
2. **Bảo đảm tính độc lập từng repo**: Mỗi repo phải restore, build, test và pack độc lập bằng file `<Repo>.slnx`, `Directory.Packages.props`, `Directory.Build.props`, `Directory.Build.targets` và `NuGet.Config` riêng.
3. **Kiểm chứng toàn bộ DAG** sau thay đổi bằng `./scripts/verify-workspace.sh` (hoặc `./scripts/verify-workspace.ps1`).

---

## 🇻🇳 Bảng Dịch & Mô Tả Thuật Ngữ (Tiếng Anh → Tiếng Việt → Mô Tả Tiếng Việt)

| Thuật ngữ Tiếng Anh | Dịch sang Tiếng Việt | Mô tả Tiếng Việt |
| :--- | :--- | :--- |
| **Acyclic DAG** | Đồ thị phụ thuộc không chu trình | Cấu trúc phụ thuộc một chiều giữa 4 repo, bảo đảm không có vòng lặp build hay tham chiếu ngược. |
| **Blast-Radius Isolation** | Cô lập bán kính ảnh hưởng | Tách riêng `Core`, `Core.Infras` và `Platform` để thay đổi một driver không làm phát hành lại toàn bộ lõi. |
| **Messaging Decoupling** | Tách rời tầng truyền thông khỏi dữ liệu | Bảo đảm `Kafka`/`RabbitMq`/`ZeroMq`/`Mqtt`/`Nats` không kéo theo `NpOn.Data`. |
| **Pay-for-Play Packaging** | Đóng gói dùng đến đâu nạp đến đó | Tách từng DataProvider và Messaging Provider thành NuGet package riêng lẻ, không kéo driver dư thừa. |
| **Pure CLR Kernel** | Nhân thuần .NET CLR | Tầng `NpOn.Core` không chứa tham chiếu `AspNetCore` hay driver bên ngoài. |
| **SDK Bloat** | Phình to SDK Web trong thư viện | Lỗi khai báo `Microsoft.NET.Sdk.Web` trên class library làm kéo thừa runtime web không cần thiết. |
| **Standalone Repo Integrity** | Tính tự chủ của từng kho mã | Mỗi repository tự chứa đủ cấu hình MSBuild/CPM/NuGet để chạy CI độc lập khi checkout riêng lẻ. |
