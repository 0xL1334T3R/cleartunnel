# ClearTunnel 2.3.0

## Mới
- **Giao diện tiếng Anh**: chọn trong Cài đặt (Tự động / Tiếng Việt / English) hoặc `--lang en`.
- **Vào trang lần đầu nhanh hơn**: chế độ Tự động thử gối đầu nhiều cách thay vì chờ hết thời gian từng cách; DoH chạy song song và trả cache vừa hết hạn trong lúc làm mới.
- Hai cách vượt DPI **thử nghiệm**: đảo thứ tự bằng TTL và byte khẩn (OOB). Chưa chắc có tác dụng với mọi nhà mạng.
- Tiến trình canh khôi phục proxy Windows nếu app bị tắt ngang.

## Sửa
- Một số trang (chống DDoS) trả chứng chỉ sai khi bị chia bản ghi TLS: chế độ Tự động nay ưu tiên cách chỉ cắt gói TCP.
- Giao diện bị cắt chữ ở mức phóng to 125% và 150%.
- Gia cố proxy: giới hạn số kết nối, đóng kết nối nửa mở bỏ không, chặn thêm địa chỉ loopback, làm chậm khi sai mật khẩu, giới hạn cache DNS.

## Lưu ý
- Exe **chưa ký số**: Windows SmartScreen có thể cảnh báo. Kiểm tra SHA-256 trong `SHA256SUMS.txt`.
- Cài đặt cũ được giữ nguyên. Danh sách trang đã học được làm lại từ đầu.

---

**English:** adds an English UI, faster first visits in Auto mode, two experimental DPI bypass modes and a proxy-restore watchdog; fixes wrong certificates on some sites, clipped text at 125%/150% scaling, and hardens the proxy. The executable is unsigned; check its SHA-256.
