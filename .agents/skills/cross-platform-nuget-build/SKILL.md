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
2. **Phân Phối Qua NuGet (`.nupkg` + `.snupkg`)**:
   - Mọi gói `NpOn.*` được đóng gói thành NuGet package chuẩn kèm debug symbols (`.snupkg`) và SourceLink, bảo toàn đồ thị phụ thuộc chuyển tiếp qua `project.assets.json`.
   - **Immutable SemVer (Phiên bản bất biến)**:
     - Phát triển cục bộ: dùng suffix định danh duy nhất như `3.0.0-local.<timestamp>` hoặc `3.0.0-dev.<sha8>` để không bao giờ phải xóa thủ công `~/.nuget/packages`.
     - CI / GitHub Packages: dùng tag SemVer (`3.0.0`, `3.0.1-alpha.N`) phát hành lên `https://nuget.pkg.github.com/<ORG>/index.json` với `GITHUB_TOKEN` (qua biến môi trường `NPON_NUGET_USER` / `NPON_NUGET_TOKEN`, không commit secret).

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

# 3. Build/Test thủ công từng chế độ
dotnet test NpOn.Core/NpOn.Core.slnx -c Release
dotnet build NpOn.Net.V3/NpOn.Net.V3.slnx -p:UseLocalProjectReferences=true

# 4. Kiểm tra không có Version= trong .csproj
grep -rn '<PackageReference[^>]*Version=' NpOn.Core NpOn.Core.Infras NpOn.Platform NpOn.Net.V3 || echo "OK: CPM clean"
```

```powershell
# PowerShell (tương thích PS 5.1 và pwsh 7+)
./scripts/pack-feed.ps1
./scripts/verify-workspace.ps1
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
| **Cross-Platform Parity** | Tính tương thích đa nền tảng | Kịch bản build, pack và test chạy đồng nhất trên Linux, macOS, Windows và GitHub Actions CI. |
| **Dual-Compatible PowerShell** | Mã PowerShell tương thích kép | Script `.ps1` chạy sạch trên cả Windows PowerShell 5.1 lẫn `pwsh` 7+ đa nền tảng. |
| **Immutable SemVer** | Phiên bản ngữ nghĩa bất biến | Phiên bản gói duy nhất (local suffix hoặc tag CI) giúp không phải xóa thủ công global NuGet cache. |
| **LF Line Endings** | Ký tự xuống dòng chuẩn POSIX | Chuẩn `\n` bắt buộc cho `*.sh` và `.githooks/*` qua `.gitattributes` để tránh lỗi trên Linux/WSL. |
| **Package Source Mapping** | Ánh xạ nguồn gói NuGet | Quy tắc trong `NuGet.Config` định tuyến `NpOn.*` về local/GitHub feed và gói thứ ba về `nuget.org`. |
| **Transitive Consistency** | Tính nhất quán đồ thị chuyển tiếp | Bảo đảm mọi tầng repo đồng loạt dùng NuGet hoặc đồng loạt dùng `ProjectReference` để tránh xung đột `NU1105`. |
