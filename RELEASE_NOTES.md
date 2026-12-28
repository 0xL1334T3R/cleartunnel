# ClearTunnel 2.2.0

## Mới
- **SOCKS5** trên cùng cổng với HTTP (CONNECT; IPv4, IPv6, tên miền; xác thực tên/mật khẩu ở chế độ LAN). Chưa hỗ trợ UDP và BIND.
- **Phân mảnh sâu**: chia ClientHello thành nhiều bản ghi TLS nhỏ, cắt đôi SNI. Có trong chuỗi thử của chế độ Tự động.
- **Đo tốc độ DoH** (`--dns-bench` hoặc nút trong Cài đặt) và tuỳ chọn tự chọn máy chủ nhanh nhất.
- Giao diện mới (thanh bên, thẻ thống kê, biểu đồ lưu lượng, danh sách trang đã học).

## Lưu ý
- Exe **chưa ký số**: Windows SmartScreen có thể cảnh báo. Kiểm tra SHA-256 trong `SHA256SUMS.txt`.
- Cài đặt cũ được giữ nguyên; nếu trước đó bạn đã lưu một chế độ cố định, hãy chọn lại **Tự động**.
