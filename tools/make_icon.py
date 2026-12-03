"""Generates Assets/rackline.ico — the Rackline logo mark (gradient tile + white rounded square)."""
import struct, sys, zlib

def rr_inside(x, y, x0, y0, x1, y1, r):
    cx = min(max(x, x0 + r), x1 - r); cy = min(max(y, y0 + r), y1 - r)
    return (x - cx) ** 2 + (y - cy) ** 2 <= r * r and x0 <= x <= x1 and y0 <= y <= y1

def render(size, ss=4):
    a, b = (0x63, 0x66, 0xf1), (0x4f, 0x46, 0xe5)
    rows = []
    for py in range(size):
        row = bytearray([0])
        for px in range(size):
            cov = white = 0
            for sy in range(ss):
                for sx in range(ss):
                    u = (px + (sx + .5) / ss) / size; v = (py + (sy + .5) / ss) / size
                    if rr_inside(u, v, 0, 0, 1, 1, 0.3):
                        cov += 1
                        outer = rr_inside(u, v, 0.31, 0.31, 0.69, 0.69, 0.1)
                        inner = rr_inside(u, v, 0.4, 0.4, 0.6, 0.6, 0.03)
                        if outer and not inner: white += 1
            n = ss * ss
            t = ((px + py) / (2 * size))
            base = [a[i] + (b[i] - a[i]) * t for i in range(3)]
            if cov:
                w = white / cov
                col = [int(base[i] * (1 - w) + 255 * w) for i in range(3)]
            else:
                col = [0, 0, 0]
            row += bytes(col + [int(255 * cov / n)])
        rows.append(bytes(row))
    raw = b''.join(rows)
    def chunk(t, d): return struct.pack('>I', len(d)) + t + d + struct.pack('>I', zlib.crc32(t + d) & 0xffffffff)
    return b'\x89PNG\r\n\x1a\n' + chunk(b'IHDR', struct.pack('>IIBBBBB', size, size, 8, 6, 0, 0, 0)) + chunk(b'IDAT', zlib.compress(raw, 9)) + chunk(b'IEND', b'')

sizes = [16, 24, 32, 48, 64, 128, 256]
pngs = [render(s) for s in sizes]
out = struct.pack('<HHH', 0, 1, len(sizes)); off = 6 + 16 * len(sizes)
for s, p in zip(sizes, pngs):
    out += struct.pack('<BBBBHHII', s % 256, s % 256, 0, 0, 1, 32, len(p), off); off += len(p)
open(sys.argv[1], 'wb').write(out + b''.join(pngs))
open(sys.argv[2], 'wb').write(pngs[-1])
