using System;
using System.Collections.Generic;
using System.Text;

namespace ClearTunnel
{
    // Tìm vị trí tên miền SNI trong gói TLS ClientHello đầu tiên.
    public struct SniInfo
    {
        public bool Found;
        public int Offset;   // vị trí byte đầu của hostname trong mảng dữ liệu
        public int Length;
        public string Host;
    }

    public static class TlsHello
    {
        public static bool LooksLikeHandshake(byte[] d, int count)
        {
            return count >= 1 && d[0] == 0x16;
        }

        public static int RecordLength(byte[] d, int count)
        {
            if (count < 5 || d[0] != 0x16 || d[1] != 0x03) return -1;
            return (d[3] << 8) | d[4];
        }

        public static SniInfo FindSni(byte[] d, int count)
        {
            var none = new SniInfo();
            try
            {
                if (count < 43 || d[0] != 0x16 || d[5] != 0x01) return none;
                int end = Math.Min(count, 5 + RecordLength(d, count));
                int p = 5 + 4 + 2 + 32;                 // record hdr + handshake hdr + version + random
                if (p >= end) return none;
                p += 1 + d[p];                           // session id
                if (p + 2 > end) return none;
                p += 2 + ((d[p] << 8) | d[p + 1]);       // cipher suites
                if (p + 1 > end) return none;
                p += 1 + d[p];                           // compression methods
                if (p + 2 > end) return none;
                int extEnd = Math.Min(end, p + 2 + ((d[p] << 8) | d[p + 1]));
                p += 2;
                while (p + 4 <= extEnd)
                {
                    int type = (d[p] << 8) | d[p + 1];
                    int len = (d[p + 2] << 8) | d[p + 3];
                    int body = p + 4;
                    if (type == 0 && body + 5 <= extEnd)
                    {
                        // server_name_list(2) + name_type(1) + name_len(2) + name
                        int nameLen = (d[body + 3] << 8) | d[body + 4];
                        int nameOff = body + 5;
                        if (d[body + 2] == 0 && nameLen > 0 && nameOff + nameLen <= extEnd)
                            return new SniInfo { Found = true, Offset = nameOff, Length = nameLen, Host = Encoding.ASCII.GetString(d, nameOff, nameLen) };
                        return none;
                    }
                    p = body + len;
                }
            }
            catch (IndexOutOfRangeException) { }
            return none;
        }
    }

    public static class Desync
    {
        // Trả về danh sách mảnh sẽ được gửi thành các gói TCP riêng biệt.
        public static List<ArraySegment<byte>> SplitTls(byte[] d, int count, DesyncMode mode, int chunkSize)
        {
            var parts = new List<ArraySegment<byte>>();
            if (mode == DesyncMode.Off || count < 2) { parts.Add(new ArraySegment<byte>(d, 0, count)); return parts; }

            SniInfo sni = TlsHello.FindSni(d, count);
            int sniMid = sni.Found ? sni.Offset + Math.Max(1, sni.Length / 2) : Math.Min(count - 1, 1);

            switch (mode)
            {
                case DesyncMode.Disorder:
                case DesyncMode.Oob:
                    // Cắt đúng giữa tên miền; cách gửi (TTL thấp / byte khẩn) do ProxyServer lo.
                    Cut(parts, d, count, new[] { sniMid });
                    break;

                case DesyncMode.FirstByte:
                    Cut(parts, d, count, new[] { 1 });
                    break;

                case DesyncMode.SniSplit:
                    // Cắt trước SNI và giữa SNI: DPI không thấy tên miền đầy đủ trong một gói.
                    if (sni.Found) Cut(parts, d, count, new[] { 1, sni.Offset, sniMid });
                    else Cut(parts, d, count, new[] { 1 });
                    break;

                case DesyncMode.Chunked:
                {
                    // Chia nhỏ phần từ đầu tới hết SNI, phần còn lại gửi một lần cho nhanh.
                    int limit = sni.Found ? sni.Offset + sni.Length : Math.Min(count, 64);
                    int step = Math.Max(1, chunkSize);
                    if (limit / step > 96) step = (limit + 95) / 96;   // giới hạn số mảnh để giữ tốc độ
                    var cuts = new List<int>();
                    for (int i = step; i < limit && i < count; i += step) cuts.Add(i);
                    if (limit < count) cuts.Add(limit);
                    Cut(parts, d, count, cuts.ToArray());
                    break;
                }

                case DesyncMode.DeepSplit:
                {
                    // Chia ClientHello thành nhiều bản ghi TLS nhỏ, mỗi bản ghi một gói TCP: byte kiểu handshake đứng riêng,
                    // SNI bị cắt đôi giữa hai bản ghi. Chỉ đổi ranh giới bản ghi, nội dung handshake giữ nguyên nên
                    // giá trị băm Finished của client và máy chủ vẫn khớp (khác với việc sửa nội dung ClientHello).
                    int rl = TlsHello.RecordLength(d, count);
                    if (rl <= 2 || 5 + rl > count) { Cut(parts, d, count, new[] { 1 }); break; }
                    var cutSet = new SortedDictionary<int, bool>();
                    cutSet[1] = true;
                    if (sni.Found)
                    {
                        cutSet[sni.Offset - 5] = true;
                        cutSet[sniMid - 5] = true;
                        cutSet[sni.Offset + sni.Length - 5] = true;
                    }
                    else cutSet[Math.Min(rl - 1, 40)] = true;
                    var cb = new List<int>();
                    foreach (var k in cutSet.Keys) if (k > 0 && k < rl) cb.Add(k);
                    int prev = 0;
                    cb.Add(rl);
                    for (int i = 0; i < cb.Count; i++)
                    {
                        int len = cb[i] - prev;
                        bool last = i == cb.Count - 1;
                        int tail = last ? count - 5 - rl : 0;       // dữ liệu thừa sau bản ghi (hiếm) đi kèm mảnh cuối
                        var rec = new byte[5 + len + tail];
                        Header(rec, d, len);
                        Buffer.BlockCopy(d, 5 + prev, rec, 5, len);
                        if (tail > 0) Buffer.BlockCopy(d, 5 + rl, rec, 5 + len, tail);
                        parts.Add(new ArraySegment<byte>(rec));
                        prev = cb[i];
                    }
                    break;
                }

                case DesyncMode.TlsRecordSplit:
                {
                    int recLen = TlsHello.RecordLength(d, count);
                    if (recLen <= 1 || 5 + recLen > count) { Cut(parts, d, count, new[] { 1 }); break; }
                    int split = Math.Min(recLen - 1, Math.Max(1, sniMid - 5));
                    var rec1 = new byte[5 + split];
                    var rec2 = new byte[5 + (recLen - split) + (count - 5 - recLen)];
                    Header(rec1, d, split);
                    Buffer.BlockCopy(d, 5, rec1, 5, split);
                    Header(rec2, d, recLen - split);
                    Buffer.BlockCopy(d, 5 + split, rec2, 5, count - 5 - split);
                    parts.Add(new ArraySegment<byte>(rec1));
                    // Bản ghi thứ hai cũng được tách TCP ở đầu để DPI khó ghép lại.
                    parts.Add(new ArraySegment<byte>(rec2, 0, 1));
                    parts.Add(new ArraySegment<byte>(rec2, 1, rec2.Length - 1));
                    break;
                }

                default:
                    parts.Add(new ArraySegment<byte>(d, 0, count));
                    break;
            }
            return parts;
        }

        static void Header(byte[] rec, byte[] src, int len)
        {
            rec[0] = 0x16; rec[1] = src[1]; rec[2] = src[2];
            rec[3] = (byte)(len >> 8); rec[4] = (byte)len;
        }

        static void Cut(List<ArraySegment<byte>> parts, byte[] d, int count, int[] cuts)
        {
            int start = 0;
            foreach (int c in cuts)
            {
                if (c <= start || c >= count) continue;
                parts.Add(new ArraySegment<byte>(d, start, c - start));
                start = c;
            }
            parts.Add(new ArraySegment<byte>(d, start, count - start));
        }

        // HTTP thường: đảo chữ hoa "Host:" và cắt gói ngay giữa tên miền.
        public static List<ArraySegment<byte>> SplitHttp(byte[] header, bool mixCase, bool split)
        {
            var parts = new List<ArraySegment<byte>>();
            int hostIdx = IndexOfHost(header);
            if (hostIdx >= 0 && mixCase)
            {
                header[hostIdx] = (byte)'h'; header[hostIdx + 1] = (byte)'O';
                header[hostIdx + 2] = (byte)'s'; header[hostIdx + 3] = (byte)'T';
            }
            if (!split || hostIdx < 0) { parts.Add(new ArraySegment<byte>(header)); return parts; }
            int valStart = hostIdx + 5;
            while (valStart < header.Length && header[valStart] == (byte)' ') valStart++;
            int valEnd = valStart;
            while (valEnd < header.Length && header[valEnd] != (byte)'\r') valEnd++;
            int mid = valStart + Math.Max(1, (valEnd - valStart) / 2);
            Cut(parts, header, header.Length, new[] { hostIdx + 2, mid });
            return parts;
        }

        static int IndexOfHost(byte[] h)
        {
            for (int i = 2; i + 5 <= h.Length; i++)
            {
                if (h[i - 2] == '\r' && h[i - 1] == '\n' &&
                    (h[i] | 0x20) == 'h' && (h[i + 1] | 0x20) == 'o' && (h[i + 2] | 0x20) == 's' && (h[i + 3] | 0x20) == 't' && h[i + 4] == ':')
                    return i;
            }
            return -1;
        }
    }
}
