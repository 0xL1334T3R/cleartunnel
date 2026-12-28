"""Tạo icon ClearTunnel (vòm đường hầm trắng trên nền bo góc) — không cần thư viện ngoài."""
import struct, sys, zlib, os

def render(size, bg):
    ss = 4; n = size * ss; px = []
    r = n * 0.22                      # bán kính bo góc
    cx, cy = n / 2, n * 0.60          # tâm vòm
    ro, ri = n * 0.30, n * 0.17       # vòm ngoài / trong
    base = n * 0.80
    for y in range(size):
        row = []
        for x in range(size):
            acc = [0, 0, 0, 0]
            for sy in range(ss):
                for sx in range(ss):
                    X, Y = x * ss + sx + .5, y * ss + sy + .5
                    dx = max(r - X, X - (n - r), 0); dy = max(r - Y, Y - (n - r), 0)
                    if dx * dx + dy * dy > r * r: continue
                    d2 = (X - cx) ** 2 + (Y - cy) ** 2
                    arch = (Y <= cy and ri * ri <= d2 <= ro * ro) or (cy < Y <= base and ri <= abs(X - cx) <= ro)
                    c = (255, 255, 255) if arch else bg
                    acc[0] += c[0]; acc[1] += c[1]; acc[2] += c[2]; acc[3] += 255
            k = ss * ss
            a = acc[3] // k
            row.append((acc[0] // k * 255 // max(a, 1) if a else 0, acc[1] // k * 255 // max(a, 1) if a else 0, acc[2] // k * 255 // max(a, 1) if a else 0, a))
        px.append(row)
    return px

def png(px):
    h = len(px); w = len(px[0])
    raw = b''.join(b'\x00' + bytes(v for p in row for v in p) for row in px)
    chunk = lambda t, d: struct.pack('>I', len(d)) + t + d + struct.pack('>I', zlib.crc32(t + d) & 0xffffffff)
    return b'\x89PNG\r\n\x1a\n' + chunk(b'IHDR', struct.pack('>IIBBBBB', w, h, 8, 6, 0, 0, 0)) + chunk(b'IDAT', zlib.compress(raw, 9)) + chunk(b'IEND', b'')

def ico(path, bg, sizes=(16, 20, 24, 32, 48, 64, 256)):
    imgs = [png(render(s, bg)) for s in sizes]
    out = struct.pack('<HHH', 0, 1, len(sizes)); off = 6 + 16 * len(sizes)
    for s, d in zip(sizes, imgs):
        out += struct.pack('<BBBBHHII', s % 256, s % 256, 0, 0, 1, 32, len(d), off); off += len(d)
    open(path, 'wb').write(out + b''.join(imgs))

if __name__ == '__main__':
    out = sys.argv[1]
    ico(os.path.join(out, 'app.ico'), (20, 184, 166))
    ico(os.path.join(out, 'app_off.ico'), (107, 114, 128))
    print('ok')
