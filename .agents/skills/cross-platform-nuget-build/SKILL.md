---
name: cross-platform-nuget-build
description: "Quy chuẩn đóng gói, quản lý gói tập trung (CPM), NuGet source mapping, SemVer bất biến, chuyển đổi UseLocalProjectReferences=true và kịch bản build/test đa nền tảng (bash + PowerShell 5.1/7+) trên Linux, macOS, Windows và CI."
---

# Kỹ Năng Build & Phân Phối NuGet Đa Nền Tảng (`Cross-Platform NuGet & Build Skill`)

Kỹ năng này chuẩn hóa cơ chế đóng gói, phân giải phụ thuộc và tự động hóa build/test đa nền tảng cho toàn bộ hệ sinh thái **NpOn.Net V3** (`NpOn.Core`, `NpOn.Core.Infras`, `NpOn.Platform`, `NpOn.Net.V3`).

---

## 1. Quy Chuẩn Quản Lý Gói Tập Trung (CPM) & Phiên Bản Bất Biến

1. **Central Package Management (`Directory.Packages.props`)**:
   - Mỗi repository sở hữu một file `Directory.Packages.props` độc lập với `<ManagePackageVersionsCentrally>true</ManagePackageVersionsCentrally>` và `<CentralPackageTransitivePinningEnabled>true</CentralPackageTransitivePinningEnabled>`.
   - **Cấm tuyệt đối** khai báo `Version="..."` bên trong `<PackageReference>` của bất kỳ file `.csproj` nào.
2. **Tách Bạch Output Version vs Upstream Consumption Version (`Version Decoupling`)**:
   - `<Version>` / `<PackageVersion>` trong `Directory.Build.props` **chỉ dành riêng cho đầu ra của repo hiện tại** (`$(NpOnPackageVersion)`, mặc định `3.0.0`); **cấm** để marker `.npon-feed-version` của monorepo làm đột biến `<Version>` đầu ra của repo hạ nguồn.
   - Các phiên bản tiêu thụ thượng nguồn được tách thành 3 thuộc tính độc lập trong `Directory.Packages.props` và CI workflows: **`NpOnCoreVersion`**, **`NpOnCoreInfrasVersion`**, **`NpOnPlatformVersion`** (hỗ trợ `NpOnUpstreamVersion` hoặc `.npon-feed-version` chỉ cho tiêu thụ nội bộ local).
   - CI (`ci-reusable-dotnet.yml`, `NpOn.Net.V3/.github/workflows/ci.yml`) truyền `-p:Version=${VERSION} -p:PackageVersion=${VERSION}` thẳng vào `dotnet build`, giữ 4 repo phát hành theo vòng đời độc lập.
3. **Standalone Per-Repo `NuGet.Config` & `<packageSourceMapping>` Invariant**:
   - Chạy `(cd NpOn.Net.V3 && dotnet restore NpOn.Net.V3.slnx)` (hoặc trong `NpOn.Core.Infras`, `NpOn.Platform`) **KHÔNG cần `--configfile ../NuGet.Config`** phải thành công (`exit 0`) ở cả hai bối cảnh:
     - **Standalone CI**: per-repo `NuGet.Config` không trỏ tới thư mục local không tồn tại (tránh `NU1301`), đồng thời bật `<packageSourceMapping>` khóa `NpOn.*` về `npon-github` / `npon-local` (chống dependency confusion — không rơi về `nuget.org`, trả `NU1100` nếu thiếu feed nội bộ). CI tạo file tạm `${RUNNER_TEMP}/npon-ci-nuget.config` đọc biến môi trường `%NPON_NUGET_USER%` / `%NPON_NUGET_TOKEN%`, **tuyệt đối cấm** ghi token plaintext vào `NuGet.Config` theo dõi bởi Git.
     - **Monorepo / Local Feed**: `Directory.Build.targets` tự định tuyến `<RestoreConfigFile>` tới `nuget.feed.config` (do `pack-feed.*` phát sinh kèm `<packageSourceMapping>`) hoặc `../NuGet.Config` khi tồn tại local feed và `UseLocalProjectReferences != true`.
4. **Phân Phối Qua NuGet (`.nupkg` + `.snupkg`), V3 Contracts `[4/4]` & Immutable SemVer**:
   - Mọi gói `NpOn.*` (`5 Core + 21 Core.Infras + 6 Platform + 10 V3 Shared Contracts` = **`42` `.nupkg`**) được đóng gói chuẩn kèm `.snupkg` và SourceLink. Cả 4 repo dùng `<IsPackable Condition="'$(IsPackable)' == ''">true</IsPackable>` trong `Directory.Build.targets` để không bao giờ đóng gói project khai báo `<IsPackable>false</IsPackable>` (`*ServiceDomain`, `*StorageAdapter`, `NpOn.EdgeAuth.RabbitMq`, `NpOn.LocalQueryCatalog`, `NpOn.ProtoExporter`).
   - **`scripts/pack-feed.{sh,ps1}` `[4/4]`**: Tính **`V3_CONTRACT_VERSION`** cô lập (`3.0.0-dev.<v3sha8>` băm `configuration`, `README.md`, `Directory.Build.*`, `Directory.Packages.props`, và `Contract`/`Definitions`/`Service/NpOn.I*Service` loại trừ `*ServiceDomain`), ghi `.npon-v3-contracts-version`, giữ cả `${VERSION}` và `${V3_CONTRACT_VERSION}` khi pruning, rồi chạy headless `NpOn.ProtoExporter` xuất `.npon/protos/*.proto` + `proto-manifest.json` (tùy chọn `--skip-v3-contracts`/`-SkipV3Contracts`, `--skip-protos`/`-SkipProtos`).
   - **CI Auto-Pack & `.proto` Artifact**: `.github/workflows/ci-reusable-dotnet.yml` hỗ trợ `export_protos` + `proto_exporter_project` và upload artifact `${repo_name}-protos-${version}`. `NpOn.Net.V3/.github/workflows/ci.yml` có job `detect-contract-changes` (theo dõi `Contract/**`, `Definitions/**`, `Service/NpOn.I*Service/**` trừ `*ServiceDomain/**`), luôn bật `pack_packages: true` + `export_protos: true`, và tự động `push_packages` khi tag `v*`, push nhánh chính có thay đổi contract, hoặc `workflow_dispatch`.
   - **Immutable SemVer (Phiên bản bất biến)**:
     - Phát triển cục bộ (`pack-feed.{sh,ps1}` & `dev-up.{sh,ps1}`): hàm `compute_content_hash8` / `Get-ContentHash8` băm cả `configuration:<Debug|Release>` + `README.md` và **loại trừ `*/tests/*`** để bản `Debug` và `Release` không bao giờ đụng nhau trong `~/.nuget/packages` và sửa test không làm tăng version thừa.
     - Dockerfiles (`NpOn.SSO`, `NpOn.AccountService`, `NpOn.TrackerService`) chạy độc lập với BuildKit secret `npon_nuget_token`, layer caching theo `.csproj` và 3 build args `NPON_CORE_VERSION`, `NPON_INFRAS_VERSION`, `NPON_PLATFORM_VERSION`; `compose.yaml` giữ độc lập hoàn toàn (local feed monorepo tách riêng sang `compose.local-feed.yaml`).

---

## 2. Hai Chế Độ Tham Chiếu Nhất Quán (NuGet Feed vs Workspace Inner-Loop)

| Chế độ | Giá trị cờ MSBuild | Khi nào sử dụng | Cơ chế hoạt động |
|---|---|---|---|
| **NuGet Feed Mode** *(Mặc định)* | `-p:UseLocalProjectReferences=false` | CI độc lập từng repo, kiểm thử tích hợp thực tế qua `.npon/packages` hoặc GitHub Packages. | Mọi repo tiêu thụ package `NpOn.*` từ feed đã cấu hình trong `NuGet.Config` (`packageSourceMapping`). |
| **Workspace Inner-Loop** | `-p:UseLocalProjectReferences=true` | Chỉnh sửa đồng thời nhiều repo tại local (`Core` $\rightarrow$ `Platform` $\rightarrow$ `Net.V3`). | `Directory.Build.targets` trong mỗi repo hạ nguồn (`Core.Infras`, `Platform`, `Net.V3`) tự chuyển toàn bộ `<PackageReference Include="NpOn.*" />` thành `<ProjectReference>` khi repo anh em tồn tại. |

> [!IMPORTANT]
> **Quy tắc nhất quán chuyển tiếp (Transitive Consistency)**: Khi bật `UseLocalProjectReferences=true`, **mọi** tầng repo hạ nguồn đều phải dùng `UseLocalProjectReferences=true` đồng bộ để NuGet không trộn lẫn `<ProjectReference>` với `<PackageReference>` gây lỗi `NU1105` hoặc `NU1605`.

---

## 3. Quy Tắc Viết Script & Cấu Hình MSBuild Đa Nền Tảng

1. **Đường dẫn MSBuild chuẩn hóa**:
   - Luôn dùng dấu gạch chéo `/` hoặc `[MSBuild]::NormalizeDirectory(...)` / `$([System.IO.Path]::Combine(...))` trong `.props`/`.targets`.
   - **Cấm tuyệt đối** ghi cứng đường dẫn ổ đĩa cục bộ hay ký tự phân tách đường dẫn riêng của một hệ điều hành.
2. **Kịch bản Bash (`*.sh`, `.githooks/*`)**:
   - Bắt buộc dùng **LF (`\n`)** line endings (khóa cứng bằng `.gitattributes`: `*.sh text eol=lf`, `.githooks/* text eol=lf`).
   - Header chuẩn `#!/usr/bin/env bash` + `set -euo pipefail`.
   - Dùng `sha256sum` (hoặc `shasum -a 256` trên macOS) thay cho công cụ Windows riêng.
3. **Kịch bản PowerShell (`*.ps1`) — Tương thích kép PS 5.1 & `pwsh` 7+**:
   - **Cấm** cú pháp chỉ có ở PS 7+ (`??`, `?:`, `ForEach-Object -Parallel`).
   - **Cấm** biến chỉ có ở PS Core không có fallback (`$IsWindows`, `$IsLinux` chưa kiểm tra); hãy dùng `[System.Runtime.InteropServices.RuntimeInformation]::IsOSPlatform(...)`.
   - **Cấm** cmdlet mạng hay shell chỉ có trên một hệ điều hành (dùng `NetworkInterface.GetAllNetworkInterfaces()` hoặc `ip`/`ipconfig` và gọi `pwsh` đa nền tảng thay vì khóa cứng một binary riêng).
   - Dùng `[System.IO.Path]::Combine(...)` và `[System.Security.Cryptography.SHA256]::Create()`.

---

## 4. Lệnh Vận Hành Chuẩn Đa Nền Tảng

```bash
# 1. Đóng gói theo thứ tự topo vào local feed (.npon/packages)
./scripts/pack-feed.sh

# 2. Kiểm chứng toàn bộ workspace ở cả 2 chế độ (NuGet Feed + UseLocalProjectReferences=true)
./scripts/verify-workspace.sh

# 3. Kiểm chứng standalone per-repo restore (không cần --configfile ../NuGet.Config)
(cd NpOn.Net.V3 && dotnet restore NpOn.Net.V3.slnx)
(cd NpOn.Platform && dotnet restore NpOn.Platform.slnx)
(cd NpOn.Core.Infras && dotnet restore NpOn.Core.Infras.slnx)

# 4. Build/Test thủ công từng chế độ
dotnet test NpOn.Core/NpOn.Core.slnx -c Release
dotnet build NpOn.Net.V3/NpOn.Net.V3.slnx -p:UseLocalProjectReferences=true

# 5. Kiểm tra không có Version= trong .csproj
grep -rn '<PackageReference[^>]*Version=' NpOn.Core NpOn.Core.Infras NpOn.Platform NpOn.Net.V3 || echo "OK: CPM clean"
```

```powershell
# PowerShell (tương thích PS 5.1 và pwsh 7+)
./scripts/pack-feed.ps1
./scripts/verify-workspace.ps1
Push-Location NpOn.Net.V3; try { dotnet restore NpOn.Net.V3.slnx } finally { Pop-Location }
dotnet test NpOn.Core/NpOn.Core.slnx -c Release
dotnet build NpOn.Net.V3/NpOn.Net.V3.slnx -p:UseLocalProjectReferences=true

# Kiểm tra CPM
Get-ChildItem -Path NpOn.Core, NpOn.Core.Infras, NpOn.Platform, NpOn.Net.V3 -Recurse -Filter "*.csproj" |
    Select-String -Pattern '<PackageReference[^>]*Version='
```

---

## 🇻🇳 Bảng Dịch & Mô Tả Thuật Ngữ (Tiếng Anh → Tiếng Việt → Mô Tả Tiếng Việt)

| Thuật ngữ Tiếng Anh | Dịch sang Tiếng Việt | Mô tả Tiếng Việt |
| :--- | :--- | :--- |
| **Central Package Management (CPM)** | Quản lý gói NuGet tập trung | Kiểm soát toàn bộ phiên bản gói tại `Directory.Packages.props`, cấm ghi `Version=` trong `.csproj`. |
| **Contract Change Detection** | Phát hiện thay đổi hợp đồng gRPC | Job `detect-contract-changes` trong `NpOn.Net.V3/.github/workflows/ci.yml` tự bật `push_packages` khi tag `v*` hoặc đổi `Contract`/`Definitions`/`I*Service`. |
| **Cross-Platform Parity** | Tính tương thích đa nền tảng | Kịch bản build, pack và test chạy đồng nhất trên Linux, macOS, Windows và GitHub Actions CI. |
| **Dependency Confusion Guard** | Hàng rào chống nhầm lẫn gói phụ thuộc | Khóa `NpOn.*` qua `<packageSourceMapping>` vào feed nội bộ (`npon-github`/`npon-local`), chặn rơi về `nuget.org`. |
| **Dual-Compatible PowerShell** | Mã PowerShell tương thích kép | Script `.ps1` chạy sạch trên cả Windows PowerShell 5.1 lẫn `pwsh` 7+ đa nền tảng. |
| **Immutable SemVer** | Phiên bản ngữ nghĩa bất biến | Phiên bản gói duy nhất (gồm cả hash cấu hình Debug/Release) giúp không phải xóa thủ công global NuGet cache. |
| **LF Line Endings** | Ký tự xuống dòng chuẩn POSIX | Chuẩn `\n` bắt buộc cho `*.sh` và `.githooks/*` qua `.gitattributes` để tránh lỗi trên Linux/WSL. |
| **Package Source Mapping** | Ánh xạ nguồn gói NuGet | Quy tắc trong `NuGet.Config` định tuyến `NpOn.*` về local/GitHub feed và gói thứ ba về `nuget.org`. |
| **Standalone Per-Repo Restore** | Khôi phục gói độc lập theo từng kho | Khả năng chạy `cd <Repo> && dotnet restore` sạch mà không cần `--configfile ../NuGet.Config` từ monorepo. |
| **Transitive Consistency** | Tính nhất quán đồ thị chuyển tiếp | Bảo đảm mọi tầng repo đồng loạt dùng NuGet hoặc đồng loạt dùng `ProjectReference` để tránh xung đột `NU1105`. |
| **Version Decoupling** | Tách bạch phiên bản đầu ra và thượng nguồn | Tách `<Version>` xuất bản của repo khỏi 3 biến tiêu thụ `NpOnCoreVersion`, `NpOnCoreInfrasVersion`, `NpOnPlatformVersion`. |
