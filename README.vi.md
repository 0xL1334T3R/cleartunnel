# ClearTunnel 2.3

**Tiếng Việt** | [English](README.md)

Proxy chống DPI cho Windows: giúp vào được các trang bị nhà mạng chặn bằng cách tách gói TLS/HTTP, kèm DNS mã hoá (DoH). Ý tưởng tham khảo từ GreenTunnel và PowerTunnel, nhưng toàn bộ mã được viết mới.

## Ngôn ngữ
Giao diện có **tiếng Việt và English**. Mặc định theo ngôn ngữ Windows; đổi trong **Cài đặt → Ngôn ngữ** (app hỏi khởi động lại để áp dụng). Chạy thử một lần bằng `--lang vi|en`. Mã nguồn viết tiếng Việt, mỗi chuỗi bọc trong `L.T("...")`, bản dịch nằm ở `src/Strings.cs`.

## Tải về
Tải bản dựng sẵn ở mục **[Releases](../../releases/latest)**: `ClearTunnel-<phiên bản>-win.zip` (chỉ cần Windows 10/11, đã có sẵn .NET Framework 4.8, không cần cài thêm).

1. Giải nén, mở `ClearTunnel.exe`. App tự bật bảo vệ và đặt proxy Windows sang `127.0.0.1:8881`.
2. **Kiểm tra file tải về** (khuyến nghị): so mã băm SHA-256 với file `SHA256SUMS.txt` trong cùng bản Release.
   ```powershell
   Get-FileHash .\ClearTunnel-2.3.0-win.zip -Algorithm SHA256
   ```
3. **Windows SmartScreen** có thể cảnh báo "Windows protected your PC" vì exe chưa được ký số (ký số cần chứng chỉ trả phí). Bấm *More info → Run anyway* nếu bạn đã kiểm tra mã băm. Muốn chắc chắn nhất thì tự build từ mã nguồn (mục "Build lại" bên dưới, chỉ mất vài giây).
4. Gỡ cài đặt: thoát app từ khay hệ thống (proxy Windows được trả lại như cũ), rồi xoá thư mục. Dữ liệu còn lại ở `%APPDATA%\ClearTunnel\`.

## Chạy
- Mở `bin\ClearTunnel.exe`. App tự bật bảo vệ và tự đặt proxy Windows sang `127.0.0.1:8881`.
- Khi thoát (chuột phải vào biểu tượng ở khay → **Thoát**), proxy Windows được trả lại như cũ.
- App tắt đột ngột (Task Manager, lỗi): một tiến trình canh nhỏ (cũng tên `ClearTunnel.exe`) tự trả proxy Windows về như cũ.
- Nếu máy vẫn bị mất mạng: mở lại app (app tự sửa), hoặc chạy `ClearTunnel.exe --reset-proxy`.
- Nâng cấp từ bản cũ: thoát bản đang chạy rồi chép đè file exe. **Cài đặt cũ vẫn được giữ**, nên nếu trước đó bạn đã lưu một chế độ cố định thì hãy chọn lại **Tự động** ở tab Tổng quan.

| Tham số | Tác dụng |
|---|---|
| `--headless` | Chạy không có giao diện (Ctrl+C để dừng) |
| `--port 9000` | Dùng cổng khác |
| `--no-sys-proxy` | Không động vào proxy Windows. Kèm `--headless` thì chạy song song được với bản đang dùng và không đọc/ghi bộ nhớ chế độ |
| `--minimized` | Khởi động ẩn xuống khay |
| `--mode 0..8` | Chọn chế độ vượt DPI cho lần chạy này (không lưu) |
| `--probe` | Dò chế độ nào vào được các trang mẫu rồi in bảng kết quả (như nút trong app) |
| `--dns-bench` | Đo tốc độ các máy chủ DoH (Cloudflare, Google, Quad9) rồi in bảng kết quả |
| `--verbose` | Ghi log chi tiết |
| `--reset-proxy` | Tắt hẳn proxy Windows rồi thoát |

## Chế độ vượt DPI
| Chế độ | Cách làm | Khi nào dùng |
|---|---|---|
| **Tự động** (mặc định) | Với từng trang: thử đi thẳng trước; không thấy máy chủ trả lời thì thử các cách tách song song (ưu tiên cách chỉ cắt gói TCP, vì một số hệ chống DDoS hiểu sai khi chia bản ghi TLS), rồi **nhớ** cách nào chạy được | Hầu hết trường hợp |
| Chia bản ghi TLS | Tách ClientHello thành 2 bản ghi TLS và 3 gói TCP | Cố định, mạnh nhất; vào được Steam, Workshop |
| Tách SNI (TCP) | Cắt gói TCP ở byte đầu, trước SNI và giữa SNI | Dự phòng |
| Chia nhỏ nhiều mảnh | Chia phần đầu tới hết SNI thành nhiều mảnh N byte | Kiểu GreenTunnel; chập chờn với một số trang |
| Phân mảnh sâu | Chia ClientHello thành 5 bản ghi TLS nhỏ, mỗi bản ghi một gói TCP, SNI bị cắt đôi giữa hai bản ghi | Khi nhà mạng ghép được 2 mảnh. Vào được Steam rất nhanh |
| Tách byte đầu | Gửi 1 byte, rồi gửi phần còn lại | Nhẹ nhất |
| Đảo thứ tự (thử nghiệm) | Mảnh đầu gửi TTL = 1 nên tới sau | Thử khi các cách khác thất bại |
| Byte khẩn (thử nghiệm) | Chèn một byte OOB giữa tên miền | Thử khi các cách khác thất bại |
| Tắt | Chỉ dùng DNS mã hoá | Khi nhà mạng chỉ chặn bằng DNS |

Chỉ gói đầu tiên của mỗi kết nối bị tách. Phần còn lại được chuyển tiếp thẳng với bộ đệm 64 KB và tắt Nagle, nên tốc độ gần như không giảm.

### Chế độ Tự động hoạt động thế nào
1. Trang không bị chặn → đi thẳng, **không tách gói** (không lỗi với ngân hàng, nhanh hơn).
2. Trang bị chặn → sau tối đa 3 giây (`ProbeTimeoutMs`) không thấy ServerHello thì đóng kết nối, mở lại bằng cách tách kế tiếp. Trình duyệt chưa gửi thêm gì nên việc thử lại an toàn.
3. Cách chạy được lưu theo tên miền gốc (ví dụ `steampowered.com`) trong `%APPDATA%\ClearTunnel\strategies.v2.json`, giữ 24 giờ, và **xoá khi đổi mạng** (Wi-Fi khác, 4G...). Chỉ lần đầu vào một trang bị chặn mới chậm thêm vài giây.
4. Không cách nào được (máy chủ hỏng) → nhớ 60 giây rồi gửi kiểu mạnh nhất để khỏi thử lại liên tục.

Nút **Dò chế độ tốt nhất** chạy thử từng chế độ trên Steam Store, Steam Community, YouTube, Google và GitHub bằng proxy tạm (cổng ngẫu nhiên, không đụng proxy Windows), rồi đề xuất chế độ phù hợp. **Xoá bộ nhớ chế độ** buộc app học lại.

Chế độ tách gói chỉ áp dụng cho cổng TLS thường gặp (443, 8443). Cổng khác (SSH, SMTP...) được chuyển tiếp ngay.

### Vì sao không "chèn đệm" hay đổi chữ hoa/thường SNI
Proxy chỉ đổi ranh giới gói và bản ghi, **không sửa nội dung** ClientHello. Nếu sửa (chèn padding, đổi hoa/thường tên miền...) thì giá trị băm Finished của trình duyệt và máy chủ lệch nhau, kết nối hỏng (`SEC_E_DECRYPT_FAILURE`). Đã thử, nên bị loại.

## SOCKS5
Cùng cổng với HTTP (mặc định `127.0.0.1:8881`), app tự nhận ra qua byte đầu. Dùng cho phần mềm không hỗ trợ proxy HTTP: đặt proxy SOCKS5 `127.0.0.1:8881`. Chọn "SOCKS5 có DNS từ xa" (`socks5h`) để tên miền được phân giải bằng DoH và qua cùng chế độ vượt DPI.
- Hỗ trợ lệnh CONNECT với địa chỉ IPv4, IPv6, tên miền. **Chưa** hỗ trợ UDP ASSOCIATE và BIND.
- Chế độ LAN bắt buộc xác thực tên đăng nhập / mật khẩu (RFC 1929), giống HTTP.

## DNS: chọn máy chủ nhanh nhất
Nút **Đo tốc độ DoH** (Cài đặt) đo 6 truy vấn tới từng máy chủ, báo trung vị và thời gian lần đầu, rồi đề xuất máy nhanh nhất. Tuỳ chọn *Tự chọn máy chủ DoH nhanh nhất mỗi lần mở app* tự đo lúc khởi động và chỉ đổi khi hơn rõ rệt (nhanh hơn trên 25% cộng 8 ms, hoặc máy hiện tại trả lời kém hơn). Đổi nóng, không khởi động lại proxy.

## Tốc độ
- Kết nối song song kiểu Happy Eyeballs: nếu IP đầu chưa trả lời sau 250 ms, app thử IP kế tiếp cùng lúc.
- DNS có cache theo TTL và gộp các truy vấn trùng nhau.
- DoH gọi máy chủ bằng IP (`1.1.1.1`, `8.8.8.8`, `9.9.9.9`), có máy dự phòng, không cần DNS hệ thống.
- **HTTP thường giữ kết nối (keep-alive)**: nhiều yêu cầu dùng chung một kết nối tới máy chủ, hiểu đúng Content-Length và chunked, nên không phải mở lại kết nối cho từng yêu cầu. Đổi sang host khác thì mở kết nối mới.

## Bảo mật
- Mặc định chỉ nghe ở `127.0.0.1`, máy khác không dùng được.
- Chế độ LAN bắt buộc tên đăng nhập và mật khẩu từ 8 ký tự. Mật khẩu được mã hoá bằng DPAPI của Windows. Có tuỳ chọn chặn truy cập mạng nội bộ qua proxy.
- Không giải mã HTTPS (không MITM, không cài chứng chỉ lạ). App chỉ cắt gói, nội dung vẫn được mã hoá đầu-cuối.
- Chặn vòng lặp proxy, kiểm tra tên miền và cổng, giới hạn header 32 KB, ngắt kết nối treo, giới hạn 2048 kết nối cùng lúc, làm chậm việc dò mật khẩu.
- **Chống request smuggling**: từ chối yêu cầu có CR/LF lẻ, byte NUL, Content-Length sai hoặc mâu thuẫn, hoặc vừa có Content-Length vừa có Transfer-Encoding.

## Build lại
```powershell
powershell -ExecutionPolicy Bypass -File build.ps1
```
Dùng trình biên dịch C# có sẵn trong Windows (.NET Framework 4.8, ngôn ngữ C# 5), không cần cài thêm gì. Kết quả nằm ở `bin\ClearTunnel.exe`.

Dữ liệu lưu tại `%APPDATA%\ClearTunnel\`: `config.json` (cài đặt), `strategies.v2.json` (chế độ đã học), `proxy-backup.v2.json` (bản sao proxy Windows để khôi phục).

## Kiểm thử
```powershell
powershell -ExecutionPolicy Bypass -File tests\run.ps1          # offline, khoảng 30 giây
powershell -ExecutionPolicy Bypass -File tests\run.ps1 -Soak    # thêm bài tải khoảng 5 phút
```
Không cần internet và không đụng proxy Windows.

## Phát hành bản mới (cho người bảo trì)
```powershell
# 1. Đổi số phiên bản trong src\Program.cs (AssemblyVersion) và dòng tiêu đề README
# 2. Build bản sạch + đóng gói
powershell -ExecutionPolicy Bypass -File build.ps1 -OutDir "$PWD\dist\ClearTunnel"
Copy-Item README.md, README.vi.md, LICENSE dist\ClearTunnel\
Compress-Archive dist\ClearTunnel\* dist\ClearTunnel-2.3.0-win.zip -Force
Get-FileHash dist\ClearTunnel-2.3.0-win.zip -Algorithm SHA256 | ForEach-Object { "$($_.Hash.ToLower()) *ClearTunnel-2.3.0-win.zip" } | Set-Content dist\SHA256SUMS.txt
# 3. Gắn thẻ và đăng Release (cần GitHub CLI: gh auth login)
git tag v2.3.0 ; git push origin v2.3.0
gh release create v2.3.0 dist\ClearTunnel-2.3.0-win.zip dist\SHA256SUMS.txt --title "ClearTunnel 2.3.0" --notes-file RELEASE_NOTES.md
```
Mỗi Release nên ghi rõ: tính năng mới, lỗi đã sửa, mã băm SHA-256, và nhắc "bản chưa ký số". Không đưa file exe vào mã nguồn (đã có `.gitignore`).

## Giấy phép và lưu ý
Mã nguồn theo giấy phép MIT (xem `LICENSE`). Phần mềm cung cấp "nguyên trạng", không bảo hành. Chỉ dùng ở nơi pháp luật cho phép và với nội dung bạn được quyền truy cập. App không giải mã HTTPS và không gửi dữ liệu của bạn đi đâu ngoài máy chủ đích và máy chủ DoH bạn chọn.
