# Rule 06: Standalone Central Package Management (CPM) & Multi-Repo NuGet Feed

## 1. Quy Tắc Độc Lập Từng Repository & Cấm MSBuild Shadowing Ở Root

- Mỗi repository trong 4 repo (`NpOn.Core`, `NpOn.Core.Infras`, `NpOn.Platform`, `NpOn.Net.V3`) tự sở hữu bộ cấu hình độc lập: `Directory.Build.props`, `Directory.Build.targets`, `Directory.Packages.props`, `NuGet.Config`, và `<Repo>.slnx`.
- **TUYỆT ĐỐI CẤM tạo `Directory.Build.props`, `Directory.Build.targets`, hoặc `Directory.Packages.props` tại thư mục gốc `NpOn.Net.All`** (ngăn ngừa MSBuild shadowing giữa môi trường local và CI độc lập từng repo).

---

## 2. Central Package Management (`Directory.Packages.props`)

- Tất cả 4 repo bật:
  ```xml
  <ManagePackageVersionsCentrally>true</ManagePackageVersionsCentrally>
  <CentralPackageTransitivePinningEnabled>true</CentralPackageTransitivePinningEnabled>
  ```
- **TUYỆT ĐỐI CẤM** khai báo thuộc tính `Version="..."` bên trong `<PackageReference>` của bất kỳ `.csproj` nào.
- Các repo hạ nguồn khai báo fallback version theo từng tầng trong `Directory.Packages.props`:
  - `$(NpOnCoreVersion)` cho 5 gói `NpOn.Core`.
  - `$(NpOnCoreInfrasVersion)` cho 21 gói `NpOn.Core.Infras`.
  - `$(NpOnPlatformVersion)` cho 4 gói `NpOn.Platform`.

---

## 3. Hai Chế Độ Build Nhất Quán & Immutable Local Feed

1. **NuGet Feed Mode (`UseLocalProjectReferences=false`, mặc định)**:
   - Chạy `./scripts/pack-feed.sh` (hoặc `./scripts/pack-feed.ps1`) để đóng gói theo thứ tự topo (`NpOn.Core` $\rightarrow$ `.npon/packages` $\rightarrow$ `NpOn.Core.Infras` & `NpOn.Platform`) với phiên bản bất biến SHA-256 `3.0.0-dev.<sha8>` (hoặc `--timestamp` `3.0.0-local.<utc>`).
   - **Không** dùng phiên bản tĩnh ghi đè và **không** xóa thủ công `~/.nuget/packages`.
2. **Workspace Inner-Loop Mode (`UseLocalProjectReferences=true`)**:
   - `Directory.Build.targets` ở các repo hạ nguồn chuyển đồng bộ toàn bộ `<PackageReference Include="NpOn.*" />` sang `<ProjectReference>` khi repo anh em tồn tại, tránh lỗi trộn đồ thị chuyển tiếp (`NU1105`/`NU1605`).

---

## 🇻🇳 Bảng Dịch & Mô Tả Thuật Ngữ (Tiếng Anh → Tiếng Việt → Mô Tả Tiếng Việt)

| Thuật ngữ Tiếng Anh | Dịch sang Tiếng Việt | Mô tả Tiếng Việt |
| :--- | :--- | :--- |
| **Central Package Management (CPM)** | Quản lý gói NuGet tập trung | Khai báo phiên bản tập trung trong `Directory.Packages.props` của từng repo, cấm `Version=` ở `.csproj`. |
| **Immutable SemVer** | Phiên bản ngữ nghĩa bất biến | Phiên bản gắn hậu tố SHA-256 (`3.0.0-dev.<sha8>`) hoặc timestamp giúp cache NuGet an toàn. |
| **Root MSBuild Shadowing** | Che phủ MSBuild tại thư mục gốc | Tình trạng đặt `Directory.Build.*` ở root làm sai lệch hành vi độc lập của từng repo con. |
| **Transitive Consistency** | Nhất quán đồ thị chuyển tiếp | Bật `UseLocalProjectReferences=true` đồng bộ ở mọi tầng để không trộn lẫn `ProjectReference` và `PackageReference`. |
