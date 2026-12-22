# Rule 10: Portability, Roslyn Dev Solution & Token Quota Guard

> Thuật ngữ chuẩn: xem [GLOSSARY.md](../../GLOSSARY.md).

## 1. Cấm đường dẫn tuyệt đối & IP cứng (Cross-Platform Portability)
- **Tuyệt đối cấm** ghi đường dẫn host tuyệt đối (`C:\`, `D:\`, `/Users/`, `/home/<user>`) hoặc IP máy dev (`192.168.*`, `10.*`, `172.16-31.*`) trong code, scripts, Kubernetes manifests, CI workflows, và tài liệu `.agents/`.
- Luôn dùng đường dẫn tương đối (`./scripts/...`, `.agents/skills/...`) và phân tách POSIX `/` trong `.csproj`, YAML, Dockerfile và `.sh`.
- Mọi `.sh`, `.githooks/*`, `Dockerfile` dùng chuẩn **LF (`\n`)**; mọi `.ps1` tương thích cả **Windows PowerShell 5.1** và **PowerShell 7+ (`pwsh`)**.

## 2. Roslyn / Rider Ergonomics mà không phá 4-Repo DAG
- **Không** đặt `Directory.Build.props`, `Directory.Build.targets`, hoặc `Directory.Packages.props` ở thư mục root (bảo vệ Standalone Per-Repo Restore Invariant trong `AGENTS.md §2`).
- Dùng **`NpOn.All.Dev.slnx`** ở root (liệt kê 57 `.csproj` của 4 repo) kèm MSBuild property `UseLocalProjectReferences=true` trong User Settings của Rider (hoặc CLI `-p:UseLocalProjectReferences=true`) để có Find Usages / Rename / Roslyn chính xác 100% xuyên 4 repo.
- CI và NuGet feed mode vẫn chạy độc lập trên từng `<Repo>.slnx` với `UseLocalProjectReferences=false`.

## 3. Token & Quota Guard
- Đọc file theo `StartLine`/`EndLine`; lọc output `dotnet build`/`test` chỉ giữ `error |warning |Passed!|Failed!`.
- Batch các lời gọi công cụ độc lập trong cùng 1 turn.
- Không tự dựng `/swarm` hoặc subagent khi người dùng không yêu cầu rõ trong lượt hiện tại; luôn dọn sạch tiến trình nền trước khi trả lời.
- Các file nội bộ trong `.agents/skills/` và `.agents/rules/` chỉ chèn 1 dòng link tới `GLOSSARY.md` (không lặp lại bảng thuật ngữ 3 cột).
