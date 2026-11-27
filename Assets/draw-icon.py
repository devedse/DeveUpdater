# Draws Assets/icon.png and Assets/icon.ico: python3 Assets/draw-icon.py Assets
# DeveUpdater's icon in "MS Paint" style: no anti-aliasing, flat colours, thick wobbly black outlines.
# A dark server tower (green/blue LEDs, like a block grid being filled) and a big green download arrow.
import math, random, struct, sys, zlib

N = 256
canvas = [[(0, 0, 0, 0)] * N for _ in range(N)]
rng = random.Random(7)

def wobble(points, closed=True, step=7.0, amount=1.3):
    """Densify a polyline and push each point a little sideways, smoothly, like a shaky hand."""
    pts = points + [points[0]] if closed else points
    out = []
    phase = rng.uniform(0, 6.28)
    for (x0, y0), (x1, y1) in zip(pts, pts[1:]):
        length = math.hypot(x1 - x0, y1 - y0)
        n = max(1, int(length / step))
        nx, ny = (-(y1 - y0) / length, (x1 - x0) / length) if length else (0, 0)
        for i in range(n):
            t = i / n
            phase += rng.uniform(0.3, 0.9)
            d = amount * math.sin(phase) if 0 < i else 0
            out.append((x0 + (x1 - x0) * t + nx * d, y0 + (y1 - y0) * t + ny * d))
    if not closed:
        out.append(pts[-1])
    return out

def fill(poly, color):
    ys = [p[1] for p in poly]
    for y in range(max(0, int(min(ys))), min(N, int(max(ys)) + 2)):
        yc = y + 0.5
        xs = []
        for (x0, y0), (x1, y1) in zip(poly, poly[1:] + poly[:1]):
            if (y0 <= yc < y1) or (y1 <= yc < y0):
                xs.append(x0 + (yc - y0) * (x1 - x0) / (y1 - y0))
        xs.sort()
        for a, b in zip(xs[::2], xs[1::2]):
            for x in range(max(0, int(round(a))), min(N, int(round(b)))):
                canvas[y][x] = color

def dot(cx, cy, r, color):
    for y in range(int(cy - r) - 1, int(cy + r) + 2):
        for x in range(int(cx - r) - 1, int(cx + r) + 2):
            if 0 <= x < N and 0 <= y < N and (x + 0.5 - cx) ** 2 + (y + 0.5 - cy) ** 2 <= r * r:
                canvas[y][x] = color

def stroke(points, width, color, closed=True):
    pts = points + [points[0]] if closed else points
    for (x0, y0), (x1, y1) in zip(pts, pts[1:]):
        n = max(1, int(math.hypot(x1 - x0, y1 - y0) * 2))
        for i in range(n + 1):
            t = i / n
            dot(x0 + (x1 - x0) * t, y0 + (y1 - y0) * t, width / 2, color)

def shape(points, color, outline=5, wob=1.3):
    p = wobble(points, amount=wob)
    fill(p, color)
    if outline:
        stroke(p, outline, BLACK)
    return p

BLACK = (12, 12, 12, 255)
GREEN = (66, 222, 40, 255)
GREEN_LIGHT = (160, 248, 120, 255)
LED_GREEN = (70, 255, 70, 255)
LED_DIM = (22, 70, 22, 255)
LED_BLUE = (40, 80, 255, 255)
BLUE_CABLE = (20, 40, 235, 255)

# The tower: front, top and right side, in perspective like the drawings.
front = [(40, 60), (118, 64), (116, 230), (38, 226)]
top = [(40, 60), (66, 40), (144, 44), (118, 64)]
side = [(118, 64), (144, 44), (142, 208), (116, 230)]
shape(side, (24, 24, 24, 255))
shape(top, (96, 96, 96, 255))
shape(front, (48, 48, 48, 255))

# Two drive bays.
for y in (78, 98):
    shape([(52, y), (104, y + 1), (104, y + 12), (52, y + 11)], (78, 78, 78, 255), outline=3, wob=0.6)
    dot(96, y + 6.5, 2.6, LED_GREEN)

# A grid of lights: some lit green, some blue, some still dark (blocks arriving).
pattern = ["GGBG", "GBGG", "GGdB", "BdGd", "dGdd"]
for row, line in enumerate(pattern):
    for col, ch in enumerate(line):
        x, y = 54 + col * 13, 128 + row * 15
        color = {"G": LED_GREEN, "B": LED_BLUE, "d": LED_DIM}[ch]
        fill([(x, y), (x + 7, y), (x + 7, y + 7), (x, y + 7)], color)

# Power light.
dot(52, 212, 4, LED_GREEN)

# The big green download arrow.
arrow = [(160, 86), (206, 86), (206, 158), (238, 158), (183, 228), (128, 158), (160, 158)]
p = wobble(arrow, amount=1.4)
fill(p, GREEN)
fill(wobble([(167, 96), (178, 96), (178, 160), (167, 160)], amount=0.8), GREEN_LIGHT)
fill(wobble([(146, 166), (160, 166), (178, 196), (172, 202)], amount=0.6), GREEN_LIGHT)
stroke(p, 6, BLACK)

# A blue cable out of the back, wobbly as in the drawings.
cable = [(130, 214), (140, 232), (160, 244), (186, 240), (206, 248), (228, 242), (250, 247)]
stroke(wobble(cable, closed=False, step=5, amount=1.6), 4, BLUE_CABLE, closed=False)


# Centre the drawing on the canvas (a plain shift, so the Paint-style pixels stay as they are).
xs = [x for y in range(N) for x in range(N) if canvas[y][x][3]]
ys = [y for y in range(N) for x in range(N) if canvas[y][x][3]]
dx = (N - 1 - max(xs) - min(xs)) // 2
dy = (N - 1 - max(ys) - min(ys)) // 2
canvas = [[canvas[y - dy][x - dx] if 0 <= y - dy < N and 0 <= x - dx < N else (0, 0, 0, 0) for x in range(N)] for y in range(N)]

def png(size, px):
    raw = b"".join(b"\x00" + bytes(c for x in range(size) for c in px[y][x]) for y in range(size))
    def chunk(t, d): return struct.pack(">I", len(d)) + t + d + struct.pack(">I", zlib.crc32(t + d) & 0xFFFFFFFF)
    return b"\x89PNG\r\n\x1a\n" + chunk(b"IHDR", struct.pack(">IIBBBBB", size, size, 8, 6, 0, 0, 0)) + chunk(b"IDAT", zlib.compress(raw, 9)) + chunk(b"IEND", b"")

def scaled(size):
    """Area average (premultiplied), so small icons stay readable."""
    f = N / size
    out = []
    for y in range(size):
        row = []
        for x in range(size):
            r = g = b = a = 0.0
            cnt = 0
            for yy in range(int(y * f), int((y + 1) * f)):
                for xx in range(int(x * f), int((x + 1) * f)):
                    pr, pg, pb, pa = canvas[yy][xx]
                    r += pr * pa; g += pg * pa; b += pb * pa; a += pa; cnt += 1
            row.append((0, 0, 0, 0) if a == 0 else (round(r / a), round(g / a), round(b / a), round(a / cnt)))
        out.append(row)
    return out

out = sys.argv[1]
images = [(256, png(256, canvas))] + [(s, png(s, scaled(s))) for s in (64, 48, 32, 16)]
open(out + "/icon.png", "wb").write(images[0][1])
offset = 6 + 16 * len(images)
entries = b""; data = b""
for s, p in images:
    entries += struct.pack("<BBBBHHII", s % 256, s % 256, 0, 0, 1, 32, len(p), offset + len(data))
    data += p
open(out + "/icon.ico", "wb").write(struct.pack("<HHH", 0, 1, len(images)) + entries + data)

