# Rule 09: Agent Heartbeat, Proof-of-Progress Watchdog & Quota Guard

- **Bắt buộc báo cáo tiến độ (`[heartbeat]`)**: Mọi subagent, swarm worker hoặc teamwork pipeline chạy tác vụ dài (> 90–120 giây) phải gửi nhịp tim tiến độ định kỳ kèm **bằng chứng thực tế** (file đã tạo/đọc, lệnh/test đã pass, hoặc điểm tắc nghẽn cụ thể) — cấm im lặng hoàn toàn.
- **Cấm hoàn tất trong im lặng (`Silent Completion`)**: Worker xong việc bắt buộc phát `[done]` kèm danh sách file đã chạm và kết quả xác thực về coordinator ngay lập tức.
- **Bằng chứng đa nền tảng khi chạy lâu**: Trích dẫn bằng chứng từ output lệnh hoặc 5–8 dòng cuối log (`tail -n 8` trên POSIX bash hoặc `Get-Content -Tail 8` trên PowerShell); nếu không có tiến triển mới sau 2 nhịp kiểm tra thì báo `[blocked]`.
- **Quota Guard (`AGENTS.md` §12)**: Cấm tự revive worker/subagent/schedule ngoài yêu cầu hiện tại, và bắt buộc dọn sạch toàn bộ subagent/background task trước khi kết thúc lượt.
- Chi tiết quy trình và mẫu lệnh xem tại: `.agents/skills/agent-heartbeat-watchdog/SKILL.md`.
