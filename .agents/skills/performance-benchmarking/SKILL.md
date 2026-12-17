---
name: performance-benchmarking
description: "Đo lường Throughput, Latency P95/P99, GC Gen0/1/2 collections và kiểm tra Zero GC Leak trên hot-path 10,000 iterations trong NpOn.Net V3, kèm chuẩn 3-Way Benchmark (UDAL vs Dapper vs EF Core) tại NpOn.OmsDapper."
---

# Kỹ Năng Đo Lường & Đánh Giá Hiệu Năng (`Performance Benchmarking Skill`)

Kỹ năng này hướng dẫn thực hiện đo đạc, benchmark đối chuẩn và giám sát bộ nhớ theo tiêu chuẩn hiệu năng của **NpOn.Net V3**.

---

## 1. Phương Pháp Đo Đạc Chuẩn (4 Bước)

1. **Giai đoạn Làm Nóng (`Warm-up Phase`)**:
   - Chạy trước 500 – 1,000 vòng lặp không đo đạc để JIT Compiler hoàn tất biên dịch mã máy native và JIT Tier 1 / Dynamic PGO.
2. **Giai đoạn Thu Gom Bộ Nhớ Ban Đầu (`Baseline Memory GC`)**:
   ```csharp
   GC.Collect();
   GC.WaitForPendingFinalizers();
   GC.Collect();
   long baselineMemory = GC.GetTotalMemory(true);
   int g0Before = GC.CollectionCount(0);
   int g1Before = GC.CollectionCount(1);
   int g2Before = GC.CollectionCount(2);
   ```
3. **Giai đoạn Đo Đạc (`Measurement Loop`)**:
   - Sử dụng `System.Diagnostics.Stopwatch.StartNew()` (`Stopwatch.IsHighResolution == true`), chạy tối thiểu 10,000 iterations trên hot-path.
4. **Giai đoạn Thu Thập Delta & Chỉ Số GC**:
   ```csharp
   sw.Stop();
   long finalMemory = GC.GetTotalMemory(false);
   int g0Delta = GC.CollectionCount(0) - g0Before;
   int g1Delta = GC.CollectionCount(1) - g1Before;
   int g2Delta = GC.CollectionCount(2) - g2Before;
   double elapsedMs = sw.Elapsed.TotalMilliseconds;
   double throughput = (iterations / elapsedMs) * 1000.0;
   ```

---

## 2. Tiêu Chuẩn Đạt Chuẩn (`Acceptance Criteria`)

- **Throughput Hot-path**: $\ge 10,000 \text{ ops/sec}$ (thực tế Unified UDAL đạt $200,000+ \text{ ops/sec}$).
- **Throughput Streaming Bulk**: $\ge 800,000 \text{ records/sec}$.
- **Gen0 / Gen1 / Gen2 Delta**: **Bắt buộc `Gen2 = 0` tuyệt đối** trong chu trình mapping vòng lặp (`Gen1 <= 2`).
- **RAM Delta**: $\le 3.0 \text{ MB}$ cho 10,000 iterations.

---

## 3. Quy Chuẩn Kiểm Thử Hiệu Năng Ánh Xạ Driver (`Mapping Benchmark Parity`)

Mọi DataProvider trọng yếu (`NpOn.Data.Postgres`, `NpOn.Data.Cassandra`, `NpOn.Data.Mssql`, `NpOn.Data.ClickHouse`) bắt buộc kiểm chứng hiệu năng ánh xạ **Dynamic IL Emit** (10,000 iterations):
1. **RowMapper Benchmark**: Đo thời gian và thông lượng chuyển đổi mảng dữ liệu phẳng sang RowWrapper.
2. **Object Mapper Benchmark**: Đo thời gian và thông lượng ánh xạ dữ liệu sang Strongly-Typed ReadModel.
3. **Ngưỡng bắt buộc**: Throughput $> 10,000 \text{ ops/sec}$, **GC Gen2 = 0** (Zero GC Leak).

---

## 4. Chuẩn Đo Đạc Đa Framework 3-Way (`NpOn.Net.V3/tests/NpOn.OmsDapper`)

1. **Kiến trúc so sánh**: So sánh trực tiếp **Unified UDAL** (Vectorized Pages + Dynamic IL Emit) vs **Dapper** vs **EF Core (`AsNoTracking`)**.
2. **Kỹ thuật xoay tua (`Rotated Execution`)**: Xoay vòng thứ tự thực thi (`RunTriadSequentialBenchmarkAsync` & `RunTriadConcurrentBenchmarkAsync`) giữa 3 framework qua $N$ lần lặp để khử định kiến cache.
3. **Chỉ số 4 chiều**: Throughput (rec/s), Latency (Mean/Min/Max/P95 ms), GC Collections (Gen0/1/2), và kích thước assembly (DLL Footprint).

### Lệnh Chạy Benchmark & Test Hiệu Năng Đa Nền Tảng

```bash
# POSIX Bash
dotnet test NpOn.Core/NpOn.Core.slnx -c Release
dotnet test NpOn.Core.Infras/NpOn.Core.Infras.slnx -c Release
dotnet run --project NpOn.Net.V3/tests/NpOn.OmsDapper/NpOn.OmsDapper.csproj -c Release
```

```powershell
# PowerShell (PS 5.1 & pwsh 7+)
dotnet test NpOn.Core/NpOn.Core.slnx -c Release
dotnet test NpOn.Core.Infras/NpOn.Core.Infras.slnx -c Release
dotnet run --project NpOn.Net.V3/tests/NpOn.OmsDapper/NpOn.OmsDapper.csproj -c Release
```

---

## 🇻🇳 Bảng Dịch & Mô Tả Thuật Ngữ (Tiếng Anh → Tiếng Việt → Mô Tả Tiếng Việt)

| Thuật ngữ Tiếng Anh | Dịch sang Tiếng Việt | Mô tả Tiếng Việt |
| :--- | :--- | :--- |
| **3-Way Benchmark** | Đo chuẩn đối chiếu 3 chiều | So sánh trực tiếp Unified UDAL, Dapper và EF Core trên 4 khía cạnh hiệu năng và kích thước thư viện. |
| **Dynamic PGO** | Tối ưu hóa theo hồ sơ chạy động | Cơ chế của .NET JIT tối ưu nhánh nóng sau giai đoạn warm-up để phản ánh đúng tốc độ thực tế. |
| **GC Gen0 / Gen1 / Gen2** | Các thế hệ thu gom rác | Phân tầng bộ nhớ của CLR; bắt buộc `Gen2 = 0` trên hot-path để tránh khựng ứng dụng (Full GC). |
| **Latency P95 / P99** | Độ trễ phân vị 95% / 99% | Ngưỡng thời gian phản hồi tối đa của 95% hoặc 99% yêu cầu nhanh nhất. |
| **Rotated Execution** | Thực thi xoay vòng khử định kiến | Thay đổi thứ tự chạy giữa các framework qua nhiều vòng lặp để kết quả benchmark hoàn toàn khách quan. |
| **Throughput** | Thông lượng xử lý | Số thao tác hoặc bản ghi hệ thống hoàn tất trong một giây (`ops/sec` hoặc `rec/sec`). |
| **Zero GC Leak** | Không rò rỉ thu gom rác | Trạng thái tái sử dụng hoàn toàn buffer/wrapper (`Gen2 = 0`) qua `ArrayPool` và `IObjectPoolStore`. |
