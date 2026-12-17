# NpOn.Net V3 Workspace (`NpOn.Net.All`)

Cross-platform multi-repository workspace orchestrating the **NpOn.Net V3** distributed `.NET 10` platform across 4 independent Git repositories arranged as a strict **Directed Acyclic Graph (DAG)** (*Đồ thị có hướng không chu trình*).

---

## 1. Repository Topology (4-Repo Acyclic DAG)

```text
                    +-------------------------------+
                    |       NpOn.Core (5 pkgs)      |
                    |  Pure CLR + IL Emit + Saga    |
                    +---------------+---------------+
                           ^                 ^
                           |                 |
        +------------------+--+           +--+------------------------+
        | NpOn.Core.Infras    |           |     NpOn.Platform         |
        | (21 provider pkgs)  |           |     (4 SDK pkgs)          |
        | 13 Data + 5 Msg     |           | AspNetCore/Grpc/Jwt/OTel  |
        | + 3 Saga Adapters   |           | (Zero DB/Broker Drivers!) |
        +------------------^--+           +--+------------------------+
                           |                 |
                           +--------+--------+
                                    |
                    +---------------+---------------+
                    |   NpOn.Net.V3 (Services)      |
                    | SSO Gateway + Account/Tracker |
                    | + Service Contracts & Tests   |
                    +-------------------------------+
```

| Repository | Solution | Role | Package Count |
|---|---|---|---|
| `NpOn.Core` | `NpOn.Core/NpOn.Core.slnx` | Pure CLR primitives, `DynamicObjectMapper` IL Emit, `ObjectPoolStore`, UDAL & Messaging abstractions, core `NpOn.Saga` | 5 NuGet packages + `tests/NpOn.Core.Tests` |
| `NpOn.Core.Infras` | `NpOn.Core.Infras/NpOn.Core.Infras.slnx` | 13 DataProviders (4 primary + 9 optional), 5 decoupled Messaging providers (3 primary + 2 optional), 3 Saga adapters | 21 NuGet packages + `tests/NpOn.Core.Infras.Tests` |
| `NpOn.Platform` | `NpOn.Platform/NpOn.Platform.slnx` | `NpOn.Grpc`, `NpOn.Hosting.AspNetCore`, `NpOn.Security.Jwt`, `NpOn.Observability.Tracker` (zero DB/broker drivers) | 4 NuGet packages + `tests/NpOn.Platform.Tests` |
| `NpOn.Net.V3` | `NpOn.Net.V3/NpOn.Net.V3.slnx` | Thin Edge Gateway (`NpOn.SSO`), `AccountService`, `TrackerService`, service contracts, architecture/parity tests | Services, Contracts, Tests |

> **Important MSBuild Isolation Rule**: Each of the 4 repositories owns its own standalone `Directory.Build.props`, `Directory.Build.targets`, `Directory.Packages.props`, `NuGet.Config`, and `.github/workflows/ci.yml`. No `Directory.Build.*` or `Directory.Packages.props` exists at `NpOn.Net.All` root so individual repositories behave identically in standalone CI and multi-repo local development.

---

## 2. Quick Start (Linux, macOS, Windows)

### 2.1 Pack Local NuGet Feed (`.npon/packages`)
Packs `NpOn.Core` first using an immutable content-hash (`3.0.0-dev.<sha8>`) or timestamped (`3.0.0-local.<utc>`) version, then restores and packs `NpOn.Core.Infras` and `NpOn.Platform` against the local feed (no `~/.nuget/packages` deletion needed):

- **Bash (Linux / macOS / WSL)**:
  ```bash
  ./scripts/pack-feed.sh
  # Optional explicit version or remote push:
  ./scripts/pack-feed.sh --version 3.0.0-alpha.1 --configuration Release
  ```
- **PowerShell (Windows PowerShell 5.1 & PowerShell 7+)**:
  ```powershell
  ./scripts/pack-feed.ps1
  # Optional explicit version:
  ./scripts/pack-feed.ps1 -Version 3.0.0-alpha.1 -Configuration Release
  ```
- **Make**:
  ```bash
  make pack
  ```

> Override the local feed directory anytime via `NPON_LOCAL_FEED` (forward-slash POSIX paths recommended).

### 2.2 Verify Entire Workspace (Both NuGet Feed Mode & ProjectReference Mode)
Runs static script/path hygiene checks AND executes `dotnet restore`, `dotnet build`, and `dotnet test` across all 4 repositories in both:
1. **NuGet Feed Mode (`UseLocalProjectReferences=false`)** — matches standalone CI behavior.
2. **Workspace Inner-Loop Mode (`UseLocalProjectReferences=true`)** — consistent transitive `<ProjectReference>` rewriting across all layers for simultaneous multi-repo editing.

- **Bash (Linux / macOS / WSL)**:
  ```bash
  ./scripts/verify-workspace.sh --mode all
  ```
- **PowerShell (Windows PowerShell 5.1 & PowerShell 7+)**:
  ```powershell
  ./scripts/verify-workspace.ps1 -Mode all
  ```
- **Make**:
  ```bash
  make verify
  ```

### 2.3 Install Local Git Hook
```bash
git config core.hooksPath .githooks
chmod +x .githooks/pre-push scripts/*.sh
```

---

## 3. Architecture & Governance Documentation

- **[docs/V3_ARCHITECTURE_AND_V2_AUDIT.md](docs/V3_ARCHITECTURE_AND_V2_AUDIT.md)** — Complete R1–R4 V3 multi-repo architecture specification, distribution trade-off matrix, `QueryService` (`tblmaster`) retirement & stateless JWKS/Push-Revocation design, and V2 doc-vs-code drift self-corrections (`D1`–`D10`).
- **[AGENTS.md](AGENTS.md)** — AI Agent & developer operating manifest for V3.
- **[GLOSSARY.md](GLOSSARY.md)** — Standardized bilingual English-Vietnamese technical glossary.
- **[.agents/SKILLS_AUDIT_MATRIX.md](.agents/SKILLS_AUDIT_MATRIX.md)** — Complete audit and migration matrix of `.agents/skills`.
- **[.github/workflows/ci-reusable-dotnet.yml](.github/workflows/ci-reusable-dotnet.yml)** — Reusable GitHub Actions workflow template for building, testing, packing, and publishing to GitHub Packages (`GITHUB_TOKEN`).

---

## 🇻🇳 Bảng Dịch & Mô Tả Thuật Ngữ (Tiếng Anh → Tiếng Việt → Mô Tả Tiếng Việt)

| Thuật ngữ Tiếng Anh | Dịch sang Tiếng Việt | Mô tả Tiếng Việt |
| :--- | :--- | :--- |
| **Directed Acyclic Graph (DAG)** | Đồ thị có hướng không chu trình | Kiến trúc phụ thuộc một chiều giữa 4 repository (`NpOn.Core` → `NpOn.Core.Infras` / `NpOn.Platform` → `NpOn.Net.V3`), không có phụ thuộc vòng. |
| **Local NuGet Feed** | Nguồn gói NuGet cục bộ | Thư mục `.npon/packages` dùng để đóng gói và kiểm thử phiên bản bất biến giữa các repository trên máy phát triển. |
| **Transitive ProjectReference Switch** | Công tắc chuyển tham chiếu dự án bắc cầu | Cờ MSBuild `UseLocalProjectReferences=true` chuyển đổi đồng bộ `<PackageReference>` của `NpOn.*` sang `<ProjectReference>` xuyên suốt các tầng khi phát triển song song. |
| **MSBuild Shadowing** | Che phủ cấu hình MSBuild | Hiện tượng file `Directory.Build.*` ở thư mục gốc vô tình ghi đè cấu hình độc lập của từng repository con (bị cấm tuyệt đối ở thư mục gốc `NpOn.Net.All`). |
| **Immutable SemVer** | Phiên bản ngữ nghĩa bất biến | Quy tắc gắn nhãn phiên bản duy nhất theo nội dung hoặc timestamp (`3.0.0-dev.<sha8>` / `3.0.0-local.<utc>`) để không phải xóa cache `~/.nuget/packages`. |
