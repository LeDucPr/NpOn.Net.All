---
name: agent-heartbeat-watchdog
description: "Kỹ năng giám sát tiến độ Agent/Subagent/Swarm (Heartbeat & Proof-of-Progress Watchdog): ép buộc báo cáo nhịp tim định kỳ kèm bằng chứng thực tế khi tác vụ chạy lâu, phát hiện silent completion hoặc treo im lặng và thực thi escalated nudge / kill-replace đa nền tảng."
---

# Kỹ Năng Giám Sát Nhịp Tim & Thúc Đẩy Tiến Độ Agent (`Agent Heartbeat & Stall Watchdog`)

Kỹ năng này chống tình trạng subagent / swarm worker / teamwork chạy quá lâu trong im lặng, xong việc nhưng quên báo lại (`silent completion`), hoặc bị kẹt vòng lặp (`stall`) làm lãng phí thời gian và quota.

---

## 1. Giao Ước Nhịp Tim Bắt Buộc Cho Mọi Worker / Subagent (Heartbeat Contract)

Mỗi khi điều phối viên (`coordinator`) giao việc cho subagent, swarm worker, hoặc chuỗi nhiều bước kéo dài **> 60 giây**, **BẮT BUỘC** nhúng 4 điều khoản sau vào `brief` / `Prompt`:

1. **Báo cáo ngay khi hoàn thành (`[done]`)**: Ngay khi hoàn tất mục tiêu hoặc bị chặn (`[blocked]`), worker phải gửi tin nhắn báo ngay về `@coordinator` (hoặc peer kế tiếp) — tuyệt đối không tự dừng im lặng ở trạng thái `waiting`.
2. **Nhịp tim kèm Bằng Chứng Tiến Độ (`[heartbeat]`)**: Nếu một bước chạy quá **90–120 giây** mà chưa xong toàn bộ, worker **BẮT BUỘC** phát 1 dòng `[heartbeat]` ngắn gọn chứa **bằng chứng thực tế** (không được chỉ nói chung chung "đang xử lý"):
   ```text
   [heartbeat] <bước đang làm> | Bằng chứng: <file đã tạo/sửa + dung lượng hoặc số dòng | lệnh đang chạy/đã pass | container/test vừa xong> | Bước tiếp theo: <việc kế tiếp> | ETA: ~<số>s
   ```
3. **Bằng Chứng Bắt Buộc Khi Xử Lý Quá Lâu (> 3 phút)**:
   - Phải đính kèm ít nhất 1 bằng chứng kiểm chứng được:
     * Đường dẫn file đầu ra đã ghi dở / artifact / log task + timestamp mới nhất.
     * Output thực tế gần nhất (ví dụ: `3/4 repo tests passed: Core=OK, Core.Infras=OK, Platform=OK, đang test NpOn.Net.V3`).
     * Trạng thái lệnh (`dotnet build` 0 errors, container `Up`, số test vừa pass).
   - Nếu không có bằng chứng tiến triển mới sau 2 chu kỳ liên tiếp $\rightarrow$ tự báo `[blocked]` thay vì đốt thêm quota.
4. **Cấm Im Lặng Sau Khi Xong Việc**: Mọi worker khi xong tác vụ phải kết thúc bằng `[done] <tóm tắt ngắn> | Artifacts/Files: <danh sách>` rồi mới nghỉ.

---

## 2. Quy Trình Giám Sát Của Coordinator (Watchdog Escalation Ladder)

| Mốc thời gian im lặng | Hành động bắt buộc của Coordinator |
|---|---|
| **Kiểm tra trạng thái thực (T+90s – T+120s)** | Gọi `manage_subagents { Action: "list" }` hoặc kiểm tra 8 dòng cuối của log/transcript bằng lệnh đa nền tảng (`tail -n 8` hoặc `Get-Content -Tail 8`). |
| **Cấp 1 — Nhắc nhẹ (`Nudge`)** | Nếu worker ở trạng thái `waiting` (đã xong nhưng quên báo!) hoặc im lặng > 2 phút: gửi tin nhắn `send_message` yêu cầu trả lời ngay với `[heartbeat]` + bằng chứng cụ thể. |
| **Cấp 2 — Ép xuất bằng chứng (`Hard Check`, > 4 phút)** | Yêu cầu worker xả ngay kết quả trung gian ra file/báo cáo những phần đã xong, liệt kê đúng điểm tắc nghẽn và dừng vòng lặp thăm dò dư thừa. |
| **Cấp 3 — Cắt & Thay thế (`Kill & Takeover`, > 6 phút không tiến triển)** | Nếu `lastStepTime` đứng im hoặc worker lặp lỗi cũ không có output mới: `kill` worker đó (theo Quota Guard) và tự xử lý trực tiếp phần còn lại hoặc giao worker mới với phạm vi hẹp hơn. |

---

## 3. Mẫu Chẩn Đoán Nhanh Bằng Chứng Hoạt Động (Đa Nền Tảng)

```bash
# POSIX Bash (Linux / macOS / WSL): Soi 8 dòng cuối transcript (giới hạn 240 ký tự để tiết kiệm token)
tail -n 8 "<transcript.jsonl>" | cut -c 1-240
```

```powershell
# PowerShell (PS 5.1 & pwsh 7+): Soi 8 dòng cuối transcript
Get-Content "<transcript.jsonl>" -Tail 8 | ForEach-Object {
    if ($_.Length -gt 240) { $_.Substring(0, 240) + "..." } else { $_ }
}
```

---

## 4. Ràng Buộc An Toàn Quota (Kết Hợp `AGENTS.md` §12)

- **Không poll vòng lặp vô hạn**: Chỉ kiểm tra khi người dùng hỏi, khi nhận wakeup từ hệ thống, hoặc khi đã qua ngưỡng thời gian rõ ràng.
- **Không tự bật cron/daemon nền** nếu người dùng không yêu cầu rõ trong tin nhắn hiện tại.
- **Dọn sạch 100% cuối phiên**: Khi hoàn tất mục tiêu, bắt buộc kill toàn bộ worker còn treo và xác minh `manage_subagents list` + `manage_task list` rỗng.

---

## 🇻🇳 Bảng Dịch & Mô Tả Thuật Ngữ (Tiếng Anh → Tiếng Việt → Mô Tả Tiếng Việt)

| Thuật ngữ Tiếng Anh | Dịch sang Tiếng Việt | Mô tả Tiếng Việt |
| :--- | :--- | :--- |
| **Escalation Ladder** | Nấc thang xử lý leo thang | Chuỗi hành động theo thời gian: Kiểm tra thực tế $\rightarrow$ Nhắc nhẹ (`Nudge`) $\rightarrow$ Ép xuất bằng chứng $\rightarrow$ Cắt & Thay thế. |
| **Heartbeat** | Nhịp tim báo cáo tiến độ | Tín hiệu cập nhật ngắn định kỳ từ agent đang chạy để chứng minh tác vụ vẫn sống và có tiến triển thực. |
| **Proof-of-Progress** | Bằng chứng tiến triển thực tế | Dữ liệu kiểm chứng được (file đã sinh, dòng log mới, số test đã pass) kèm trong mỗi heartbeat. |
| **Quota Guard** | Hàng rào bảo vệ hạn mức | Quy tắc cấm tự chạy tiến trình nền ngoài yêu cầu và bắt buộc dọn sạch cuối phiên. |
| **Silent Completion** | Hoàn tất trong im lặng | Lỗi worker đã chạy xong nhưng quên gửi thông báo `[done]` về coordinator khiến dây chuyền bị đứng chờ. |
| **Stall Watchdog** | Bộ giám sát phát hiện treo | Cơ chế đối chiếu thời điểm bước cuối, trạng thái `waiting/working` và tiến độ thực tế để xử lý worker bị kẹt. |
