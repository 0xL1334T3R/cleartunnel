using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace ClearTunnel
{
    static class HttpUtil
    {
        // Latin-1 giữ nguyên từng byte (kể cả UTF-8 trong URL/header) khi đọc rồi ghi lại.
        public static readonly Encoding Latin1 = Encoding.GetEncoding(28591);

        public static string Get(List<KeyValuePair<string, string>> headers, string name)
        {
            foreach (var h in headers)
                if (string.Equals(h.Key, name, StringComparison.OrdinalIgnoreCase)) return h.Value;
            return null;
        }

        public static bool HasToken(string value, string token)
        {
            if (value == null) return false;
            foreach (string t in value.Split(','))
                if (string.Equals(t.Trim(), token, StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }
    }

    // Phần đầu phản hồi từ máy chủ đích.
    public sealed class ResponseHead
    {
        public string Version;
        public int Status;
        public long ContentLength = -1;
        public bool IsChunked;
        public List<KeyValuePair<string, string>> Headers = new List<KeyValuePair<string, string>>();

        public static ResponseHead Parse(byte[] head)
        {
            string text = HttpUtil.Latin1.GetString(head);
            string[] lines = text.Split(new[] { "\r\n" }, StringSplitOptions.None);
            string[] first = lines[0].Split(new[] { ' ' }, 3);
            int code;
            if (first.Length < 2 || !first[0].StartsWith("HTTP/1.") || !int.TryParse(first[1], out code)) return null;
            var r = new ResponseHead { Version = first[0], Status = code };
            for (int i = 1; i < lines.Length; i++)
            {
                if (lines[i].Length == 0) continue;
                int c = lines[i].IndexOf(':');
                if (c <= 0) continue;
                r.Headers.Add(new KeyValuePair<string, string>(lines[i].Substring(0, c).Trim(), lines[i].Substring(c + 1).Trim()));
            }
            if (HttpUtil.HasToken(HttpUtil.Get(r.Headers, "Transfer-Encoding"), "chunked")) r.IsChunked = true;
            else
            {
                string cl = HttpUtil.Get(r.Headers, "Content-Length");
                long v;
                // Giá trị lạ (danh sách "5, 5", số âm...) → coi như không rõ độ dài, đọc tới khi đóng cho an toàn.
                if (cl != null && long.TryParse(cl.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out v)) r.ContentLength = v;
            }
            return r;
        }

        public bool WantsKeepAlive()
        {
            string c = HttpUtil.Get(Headers, "Connection");
            if (Version == "HTTP/1.0") return HttpUtil.HasToken(c, "keep-alive");
            return !HttpUtil.HasToken(c, "close");
        }
    }

    // Bộ đọc có đệm: đọc phần đầu HTTP, rồi chép phần thân theo độ dài / chunked mà không đọc lố sang yêu cầu kế tiếp.
    sealed class BufReader
    {
        readonly NetworkStream _s;
        readonly byte[] _b = new byte[64 * 1024];
        readonly bool _upload, _count;
        int _pos, _len;

        public BufReader(NetworkStream s, bool upload, bool count)
        {
            _s = s; _upload = upload; _count = count;
        }

        public int Buffered { get { return _len - _pos; } }

        // Xem byte đầu tiên mà không lấy ra; -1 nếu bên kia đóng hoặc hết giờ.
        public async Task<int> PeekAsync(int timeoutMs)
        {
            if (_pos < _len) return _b[_pos];
            using (var guard = new CancellationTokenSource(timeoutMs))
            using (guard.Token.Register(() => { try { _s.Close(); } catch { } }))
            {
                try { int n = await FillAsync().ConfigureAwait(false); return n > 0 ? _b[_pos] : -1; }
                catch (IOException) { return -1; }
                catch (ObjectDisposedException) { return -1; }
            }
        }

        // Đọc đúng n byte (dùng cho SOCKS5). Hết giờ hoặc bên kia đóng → ném EndOfStreamException.
        public async Task<byte[]> ReadExactAsync(int n, int timeoutMs)
        {
            var r = new byte[n];
            int got = 0;
            using (var guard = new CancellationTokenSource(timeoutMs))
            using (guard.Token.Register(() => { try { _s.Close(); } catch { } }))
            {
                while (got < n)
                {
                    if (_pos < _len)
                    {
                        int c = Math.Min(n - got, _len - _pos);
                        Buffer.BlockCopy(_b, _pos, r, got, c);
                        _pos += c; got += c;
                        continue;
                    }
                    int k;
                    try { k = await FillAsync().ConfigureAwait(false); }
                    catch (ObjectDisposedException) { throw new EndOfStreamException(); }
                    if (k <= 0) throw new EndOfStreamException();
                }
            }
            return r;
        }

        public byte[] TakeBuffered()
        {
            var r = new byte[_len - _pos];
            Buffer.BlockCopy(_b, _pos, r, 0, r.Length);
            _pos = _len = 0;
            return r;
        }

        void Count(long n)
        {
            if (!_count) return;
            if (_upload) Interlocked.Add(ref Stats.BytesUp, n); else Interlocked.Add(ref Stats.BytesDown, n);
        }

        async Task<int> FillAsync()
        {
            if (_pos == _len) { _pos = _len = 0; }
            else if (_len == _b.Length) { Buffer.BlockCopy(_b, _pos, _b, 0, _len - _pos); _len -= _pos; _pos = 0; }
            int n = await _s.ReadAsync(_b, _len, _b.Length - _len).ConfigureAwait(false);
            if (n > 0) _len += n;
            return n;
        }

        int FindEnd(int from, int to)
        {
            for (int i = from; i + 3 < to; i++)
                if (_b[i] == 13 && _b[i + 1] == 10 && _b[i + 2] == 13 && _b[i + 3] == 10) return i + 4;
            return -1;
        }

        // Trả null nếu bên kia đóng kết nối sạch sẽ (chưa gửi byte nào). Hết giờ → đóng luồng.
        public async Task<byte[]> ReadHeadAsync(int maxLen, int timeoutMs)
        {
            using (var guard = new CancellationTokenSource(timeoutMs))
            using (guard.Token.Register(() => { try { _s.Close(); } catch { } }))
            {
                int scanned = 0;
                while (true)
                {
                    while (_pos < _len && (_b[_pos] == 13 || _b[_pos] == 10)) { _pos++; scanned = 0; }
                    int idx = FindEnd(_pos + scanned, _len);
                    if (idx >= 0)
                    {
                        var head = new byte[idx - _pos];
                        Buffer.BlockCopy(_b, _pos, head, 0, head.Length);
                        _pos = idx;
                        return head;
                    }
                    if (_len - _pos >= maxLen) throw new InvalidDataException(L.T("Header quá lớn"));
                    scanned = Math.Max(0, (_len - _pos) - 3);
                    int n = await FillAsync().ConfigureAwait(false);
                    if (n <= 0)
                    {
                        if (_len == _pos) return null;
                        throw new EndOfStreamException();
                    }
                }
            }
        }

        public async Task CopyExactAsync(Stream dst, long n)
        {
            while (n > 0)
            {
                if (_pos == _len && await FillAsync().ConfigureAwait(false) <= 0) throw new EndOfStreamException();
                int take = (int)Math.Min(n, _len - _pos);
                await dst.WriteAsync(_b, _pos, take).ConfigureAwait(false);
                _pos += take; n -= take;
                Count(take);
            }
        }

        public async Task CopyUntilCloseAsync(Stream dst)
        {
            while (true)
            {
                if (_pos < _len)
                {
                    int take = _len - _pos;
                    await dst.WriteAsync(_b, _pos, take).ConfigureAwait(false);
                    _pos += take;
                    Count(take);
                }
                if (await FillAsync().ConfigureAwait(false) <= 0) return;
            }
        }

        public async Task CopyChunkedAsync(Stream dst)
        {
            while (true)
            {
                byte[] line = await ReadLineAsync().ConfigureAwait(false);
                long size = ParseChunkSize(line);
                await dst.WriteAsync(line, 0, line.Length).ConfigureAwait(false);
                Count(line.Length);
                if (size == 0)
                {
                    // Phần trailer: các dòng tới khi gặp dòng trống.
                    while (true)
                    {
                        byte[] t = await ReadLineAsync().ConfigureAwait(false);
                        await dst.WriteAsync(t, 0, t.Length).ConfigureAwait(false);
                        Count(t.Length);
                        if (t.Length <= 2) return;
                    }
                }
                await CopyExactAsync(dst, size + 2).ConfigureAwait(false);   // dữ liệu + CRLF
            }
        }

        async Task<byte[]> ReadLineAsync()
        {
            int scanned = 0;
            while (true)
            {
                for (int i = _pos + scanned; i < _len; i++)
                {
                    if (_b[i] == 10)
                    {
                        var line = new byte[i + 1 - _pos];
                        Buffer.BlockCopy(_b, _pos, line, 0, line.Length);
                        _pos = i + 1;
                        return line;
                    }
                }
                if (_len - _pos > 8192) throw new InvalidDataException(L.T("Dòng chunk quá dài"));
                scanned = _len - _pos;
                if (await FillAsync().ConfigureAwait(false) <= 0) throw new EndOfStreamException();
            }
        }

        static long ParseChunkSize(byte[] line)
        {
            string s = HttpUtil.Latin1.GetString(line).Trim();
            int semi = s.IndexOf(';');
            if (semi >= 0) s = s.Substring(0, semi).Trim();
            long v;
            if (s.Length == 0 || s.Length > 15 || !long.TryParse(s, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out v))
                throw new InvalidDataException(L.T("Kích thước chunk không hợp lệ"));
            return v;
        }
    }
}
