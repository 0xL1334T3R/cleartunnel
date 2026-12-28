# ClearTunnel: ghi chú cho người và AI làm việc trong thư mục này

Đây là app Windows thường (C# 5 / .NET Framework 4.8), **không phải game Roblox**: bỏ qua luật Rojo, Studio MCP, lane, `tools/check.ps1`.

## Build và thử
- Build: `powershell -NoProfile -ExecutionPolicy Bypass -File build.ps1 [-OutDir <thư mục>]`. Chỉ dùng trình biên dịch có sẵn của Windows, **chỉ C# 5** (không `$""`, không `?.`, không `await` trong `catch`).
- Không build đè lên exe đang chạy: dùng `-OutDir bin-dev`.
- Thử an toàn, chạy song song và không đụng proxy Windows: `ClearTunnel.exe --headless --no-sys-proxy --port 188xx [--mode N] --verbose`.
- Kiểm thử tự động: `powershell -NoProfile -ExecutionPolicy Bypass -File tests\run.ps1` (thêm `-Soak` khi đụng tới kết nối). Phải PASS hết trước khi báo xong.
- Kiểm tra tay trên mạng thật (curl): giữ kết nối HTTP, SOCKS5 (`curl --socks5-hostname`), các chế độ `--mode 0..8`, `--probe`, `--dns-bench`.

## Điều cấm
- **Không `taskkill /IM ClearTunnel.exe`.** Chỉ dừng tiến trình do mình mở, theo PID.
- **Không sửa nội dung ClientHello** (padding, đổi hoa/thường SNI): làm lệch giá trị băm Finished, kết nối hỏng. Chỉ được đổi ranh giới gói TCP và bản ghi TLS.
- Không commit hay push khi chưa có đồng ý của chủ dự án.
- Không đưa `bin*/`, `config.json`, `strategies.json` vào git.

## Cấu trúc
- `src/ProxyServer.cs`: HTTP/CONNECT/SOCKS5, keep-alive, chế độ Tự động. `src/Desync.cs`: các kiểu tách gói. `src/DnsResolver.cs`, `src/DohBench.cs`: DoH. `src/StrategyStore.cs`: bộ nhớ chế độ theo trang. `src/MainForm.cs`, `src/Ui.cs`: giao diện tự vẽ GDI+.
- Cài đặt người dùng nằm ở `%APPDATA%\ClearTunnel\` (ngoài kho).
- Chuỗi giao diện: viết tiếng Việt trong `L.T("...")`, thêm bản English vào `src/Strings.cs` (khoá = đúng chuỗi Việt). Thử bằng `--lang en`.
- Giao diện: viết kích thước theo gốc 96 DPI rồi bọc `Theme.D()`; xem thử mức phóng to bằng biến môi trường `CLEARTUNNEL_SCALE=1.5`.
- Chế độ Tự động: cách chỉ cắt TCP được ưu tiên hơn chia bản ghi TLS (một số hệ chống DDoS trả chứng chỉ sai khi bị chia bản ghi).
