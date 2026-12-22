---
name: token-quota-efficiency
description: "Giảm tiêu hao token & quota cho AI Agent trong NpOn.Net V3 (4-repo, 57 .csproj): đọc file theo khoảng dòng, lọc output CLI, cấm tự bật swarm/subagent, thay glossary lặp bằng link, dùng NpOn.All.Dev.slnx + context graph tối giản."
---

# Token & Quota Efficiency Skill (`NpOn.Net V3`)

> Thuật ngữ chuẩn: xem [GLOSSARY.md](../../../GLOSSARY.md).

## 1. Read Budget (Đọc đúng đoạn cần thiết)
- Dùng `Select-String` / `rg` lấy số dòng trước khi gọi `read_file`.
- Luôn truyền `StartLine` / `EndLine` (mục tiêu 40–150 dòng/lần); không đọc trọn file >300 dòng nếu chỉ cần sửa 1 method.
- Gom mọi lệnh đọc độc lập vào **cùng 1 turn** để tránh gửi lặp toàn bộ lịch sử hội thoại.

## 2. CLI Output Budget (Nén log build/test)
- **PowerShell (5.1 & 7+):**
  ```powershell
  dotnet build NpOn.Net.V3/NpOn.Net.V3.slnx -c Release --nologo -v minimal 2>&1 | Select-String "error |warning |Build succeeded|Build FAILED"
  dotnet test <path.csproj> -c Release --no-build --nologo --logger "console;verbosity=minimal"
  ```
- **POSIX Bash:**
  ```bash
  dotnet build NpOn.Net.V3/NpOn.Net.V3.slnx -c Release --nologo -v minimal 2>&1 | grep -E "error |warning |Build succeeded|Build FAILED"
  dotnet test <path.csproj> -c Release --no-build --nologo --logger "console;verbosity=minimal"
  ```
- Cấm in toàn bộ log `dotnet restore`/`build`/`test` dài hàng nghìn dòng vào context.

## 3. Agent & Swarm Budget (`AGENTS.md §12`)
- **Không** tự khởi tạo `/swarm`, subagent, hoặc workflow nền khi người dùng không yêu cầu rõ trong tin nhắn hiện tại.
- Tác vụ gọn (<10 file): 1 agent sửa trực tiếp theo batch song song luôn rẻ hơn swarm gấp 5–10×.
- Nếu có dùng swarm/subagent: dọn sạch (`kill` / `kill_all`) ngay khi xong.

## 4. Glossary & Skill Budget
- Trong `.agents/skills/*/SKILL.md` và `.agents/rules/*.md`: dùng **1 dòng link** tới `GLOSSARY.md` thay vì chép lặp bảng 3 cột (tiết kiệm ~67 KB context).
- Chỉ giữ bảng 3 cột ở tài liệu ngoài (`README.md`, `AGENTS.md`, `GLOSSARY.md`, báo cáo người dùng).

## 5. Roslyn / Rider & Context Graph Stack tối giản
- **Solution dev hợp nhất (giữ nguyên standalone DAG):** Mở [NpOn.All.Dev.slnx](../../../NpOn.All.Dev.slnx) kèm `UseLocalProjectReferences=true` (trong User Settings của Rider hoặc CLI `-p:UseLocalProjectReferences=true`) — zero red references, full Find Usages / Rename xuyên 4 repo. Không tạo `Directory.Build.*` ở root.
- **Tối đa 1–2 MCP server hoạt động cùng lúc** (tránh schema JSON phình mọi turn):
  1. `mksglu/context-mode` — nén output CLI lớn vào SQLite FTS5/BM25 (~98% tiết kiệm log).
  2. `DeusData/codebase-memory-mcp` — đồ thị mã đa ngôn ngữ (C# + YAML + SQL + PS/sh) siêu nhẹ.
  3. *(Chỉ bật khi refactor C# lớn xuyên 57 project, chọn 1)*: `zachsaw/graphify-csharp` (CLI JSON, 0 tốn token MCP) **hoặc** `oraios/serena` (Roslyn LS .NET 10) trỏ vào `NpOn.All.Dev.slnx`.
