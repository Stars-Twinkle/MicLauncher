"""Generate original MicLauncher artwork: a voxel valley hero and app icon."""
from PIL import Image, ImageDraw, ImageFilter
import math
import random
import os

OUT = os.path.join(os.path.dirname(__file__), "..", "Assets")
os.makedirs(OUT, exist_ok=True)
random.seed(19)

W, H = 1600, 700
S = 2  # supersample
img = Image.new("RGB", (W * S, H * S), "#070c12")
d = ImageDraw.Draw(img, "RGBA")


def lerp(a, b, t):
    return tuple(int(a[i] + (b[i] - a[i]) * t) for i in range(3))


# --- sky -------------------------------------------------------------------
sky_stops = [
    (0.00, (5, 9, 16)),
    (0.28, (11, 24, 35)),
    (0.48, (27, 54, 64)),
    (0.60, (94, 79, 72)),
    (0.66, (204, 121, 80)),
    (0.72, (50, 60, 55)),
    (1.00, (7, 19, 15)),
]
for y in range(H * S):
    t = y / (H * S - 1)
    for i in range(len(sky_stops) - 1):
        a, ca = sky_stops[i]
        b, cb = sky_stops[i + 1]
        if a <= t <= b:
            c = lerp(ca, cb, (t - a) / (b - a))
            break
    else:
        c = sky_stops[-1][1]
    d.line([(0, y), (W * S, y)], fill=c)

# stars
for _ in range(260):
    x = random.randint(0, W * S)
    y = random.randint(0, int(H * S * 0.4))
    fade = 1 - y / (H * S * 0.45)
    a = int(random.randint(30, 150) * fade)
    sz = random.choice([1, 1, 1, 2]) * S
    d.rectangle([x, y, x + sz, y + sz], fill=(220, 238, 238, a))

# square sun with glow
sun = Image.new("RGBA", (W * S, H * S), (0, 0, 0, 0))
sd = ImageDraw.Draw(sun)
sx, sy, ss = 1250 * S, 330 * S, 58 * S
for i in range(14, 0, -1):
    a = int(5 + (14 - i) * 0.7)
    sd.rectangle([sx - ss - i * 9 * S, sy - ss - i * 9 * S, sx + ss + i * 9 * S, sy + ss + i * 9 * S],
                 fill=(255, 166, 98, a))
sun = sun.filter(ImageFilter.GaussianBlur(26 * S))
img = Image.alpha_composite(img.convert("RGBA"), sun)
d = ImageDraw.Draw(img, "RGBA")
d.rectangle([sx - ss, sy - ss, sx + ss, sy + ss], fill=(255, 197, 133, 255))
d.rectangle([sx - ss, sy - ss, sx + ss, sy - ss + 18 * S], fill=(255, 224, 177, 210))
# sun pixel bands
for i in range(5):
    yy = sy - ss + (18 + i * 15) * S
    d.rectangle([sx - ss + (i * 7) * S, yy, sx + ss, yy + 3 * S], fill=(240, 156, 100, 110))

# blocky clouds
for cx, cy, ww, hh, alpha in [
    (160, 170, 270, 26, 45), (410, 130, 180, 18, 30), (900, 220, 330, 22, 34),
    (1210, 150, 220, 18, 25), (660, 90, 150, 14, 20), (1380, 270, 180, 16, 30),
]:
    for row in range(3):
        off = row * 11
        d.rectangle([cx * S, (cy + off) * S, (cx + ww - row * 18) * S, (cy + off + hh - row * 6) * S],
                    fill=(198, 213, 218, max(8, alpha - row * 8)))

# --- distant mountains -----------------------------------------------------
def ridge(base_y, color, peaks, alpha=255):
    pts = [(0, H * S), (0, base_y * S)]
    x = 0
    for i, (px, py) in enumerate(peaks):
        pts.append((px * S, py * S))
        if i < len(peaks) - 1:
            nx = peaks[i + 1][0]
            valley = (py + peaks[i + 1][1]) / 2 + 50
            pts.append(((px + nx) / 2 * S, valley * S))
    pts.append((W * S, base_y * S))
    pts.append((W * S, H * S))
    d.polygon(pts, fill=color + (alpha,))


ridge(475, (25, 43, 49), [(0, 420), (90, 360), (190, 445), (300, 390), (420, 455), (540, 410),
                          (660, 470), (800, 420), (940, 465), (1080, 405), (1240, 455), (1400, 395),
                          (1510, 450), (1600, 415)])
ridge(512, (17, 35, 34), [(0, 470), (120, 420), (230, 490), (330, 440), (470, 505), (620, 445),
                          (760, 510), (880, 460), (1010, 500), (1150, 445), (1300, 500), (1450, 450),
                          (1600, 480)])
ridge(548, (11, 28, 23), [(0, 520), (150, 470), (280, 530), (420, 480), (560, 540), (720, 490),
                          (870, 545), (1030, 485), (1160, 535), (1320, 480), (1480, 535), (1600, 505)])

# mist band
mist = Image.new("RGBA", (W * S, H * S), (0, 0, 0, 0))
md = ImageDraw.Draw(mist)
for y in range(480, 620):
    a = int(70 * (1 - abs(y - 545) / 75))
    md.line([(0, y * S), (W * S, y * S)], fill=(132, 174, 146, max(0, a)))
img = Image.alpha_composite(img, mist.filter(ImageFilter.GaussianBlur(10 * S)))
d = ImageDraw.Draw(img, "RGBA")


# --- voxel valley ----------------------------------------------------------
def shade(c, f):
    return tuple(max(0, min(255, int(v * f))) for v in c)


def cube(x, y, size, top, left, right, outline=None):
    # x,y is the center of the top diamond
    hw, hh = size, size * 0.5
    top_pts = [(x, y - hh), (x + hw, y), (x, y + hh), (x - hw, y)]
    d.polygon(top_pts, fill=top)
    d.polygon([(x - hw, y), (x, y + hh), (x, y + hh + size * 1.15), (x - hw, y + size * 1.15)], fill=left)
    d.polygon([(x + hw, y), (x, y + hh), (x, y + hh + size * 1.15), (x + hw, y + size * 1.15)], fill=right)
    if outline:
        d.line(top_pts + [top_pts[0]], fill=outline, width=max(1, S))


GRASS = (87, 141, 70)
GRASS_L = (62, 105, 54)
GRASS_R = (45, 79, 42)
DIRT = (102, 73, 48)
DIRT_L = (79, 56, 38)
DIRT_R = (66, 47, 33)
STONE = (73, 83, 77)

# map of top heights on a loose isometric grid, hand-tuned for composition
cx, cy = 960 * S, 520 * S
n = 13
step = 52 * S
heights = {}
for gx in range(-n, n + 1):
    for gy in range(-n, n + 1):
        # radial hill, gentler to the right
        r = math.sqrt((gx + 1) ** 2 + (gy - 1) ** 2)
        h = max(0, 4 - r * 0.6)
        h += 1.2 * math.sin(gx * 0.7) * math.cos(gy * 0.55)
        h += 2.2 * math.exp(-((gx + 4) ** 2 + (gy + 3) ** 2) / 12)
        h -= 1.7 * math.exp(-((gx - 2) ** 2 + (gy + 4) ** 2) / 7)
        heights[(gx, gy)] = int(round(h))

# water channel
for gx in range(-n, n + 1):
    for gy in range(-n, n + 1):
        if abs(gx + gy * 0.55 + 1) < 1.3 and gy > 0:
            heights[(gx, gy)] = -1

order = sorted(heights.keys(), key=lambda p: (p[0] + p[1], p[1]))
for gx, gy in order:
    # isometric projection
    px = cx + (gx - gy) * step
    py = cy + (gx + gy) * step * 0.5 - heights[(gx, gy)] * step * 0.9
    if px < -150 * S or px > W * S + 150 * S or py < 380 * S:
        continue
    h = heights[(gx, gy)]
    if h < 0:
        # water top
        d.polygon([(px, py - step * 0.5), (px + step, py), (px, py + step * 0.5), (px - step, py)],
                  fill=(25, 55, 63, 255))
        d.polygon([(px - step, py), (px, py + step * 0.5), (px, py + step * 0.5 + 5 * S), (px - step, py + 5 * S)],
                  fill=(17, 39, 47, 255))
        d.polygon([(px + step, py), (px, py + step * 0.5), (px, py + step * 0.5 + 5 * S), (px + step, py + 5 * S)],
                  fill=(13, 31, 39, 255))
        if random.random() < 0.25:
            d.line([(px - step * 0.45, py - 2 * S), (px + step * 0.12, py + 5 * S)], fill=(89, 136, 139, 70), width=2 * S)
        continue
    # only draw exposed cubes to keep it blocky
    depth = max(1, int(2.8 + (px / (W * S)) * 2))
    size = step
    top_col = shade(GRASS, 0.72 + h * 0.035 + random.uniform(-0.035, 0.035))
    left_col = shade(DIRT_L, 0.86 + random.uniform(-0.04, 0.04))
    right_col = shade(DIRT_R, 0.92 + random.uniform(-0.04, 0.04))
    cube(px, py, size, top_col, left_col, right_col)
    # grass lip
    d.polygon([(px - size, py), (px, py + size * 0.5), (px, py + size * 0.5 + 8 * S), (px - size, py + 8 * S)],
              fill=shade(GRASS_L, 0.9 + h * 0.02))
    d.polygon([(px + size, py), (px, py + size * 0.5), (px, py + size * 0.5 + 8 * S), (px + size, py + 8 * S)],
              fill=shade(GRASS_R, 0.95 + h * 0.02))
    # pixel speckle
    for _ in range(5):
        ox = random.uniform(-0.55, 0.55) * size
        oy = random.uniform(-0.22, 0.22) * size
        if abs(ox) / size + abs(oy) / (size * 0.5) < 0.8:
            d.rectangle([px + ox, py + oy, px + ox + 3 * S, py + oy + 2 * S],
                        fill=shade(GRASS, random.uniform(0.8, 1.1)))

# --- trees -----------------------------------------------------------------
def tree(px, py, scale=1.0):
    trunk_w = 14 * S * scale
    trunk_h = 74 * S * scale
    d.rectangle([px - trunk_w / 2, py - trunk_h, px + trunk_w / 2, py + 8 * S], fill=(67, 46, 32))
    d.rectangle([px - trunk_w / 2, py - trunk_h, px - trunk_w / 2 + 4 * S, py + 8 * S], fill=(89, 62, 42))
    layers = [(0, 30, 70), (26, 32, 54), (52, 30, 40)]
    for ly, ww, hh in layers:
        cyy = py - trunk_h - 30 * S * scale + ly * S * scale
        w = ww * S * scale
        h = hh * S * scale
        d.polygon([(px, cyy - h), (px + w, cyy), (px, cyy + h * 0.35), (px - w, cyy)],
                  fill=(35, 79, 56))
        d.polygon([(px, cyy - h), (px - w, cyy), (px, cyy + h * 0.35)],
                  fill=(45, 96, 64))
        d.polygon([(px, cyy - h * 0.86), (px + w * 0.62, cyy - h * 0.06), (px - w * 0.24, cyy + h * 0.02)],
                  fill=(54, 113, 70))
        for _ in range(18):
            ox = random.uniform(-w * 0.7, w * 0.7)
            oy = random.uniform(-h * 0.55, h * 0.22)
            d.rectangle([px + ox, cyy + oy, px + ox + 3 * S, cyy + oy + 3 * S],
                        fill=random.choice([(38, 87, 59), (59, 121, 73), (29, 70, 49)]))


for (tx, ty, ts) in [(690, 585, 1.05), (778, 610, 0.8), (1170, 615, 1.15), (1330, 575, 0.9), (560, 635, 0.72)]:
    tree(tx * S, ty * S, ts)

# small cabin, glowing window
hx, hy = 1120 * S, 570 * S
d.polygon([(hx, hy - 120 * S), (hx + 105 * S, hy - 55 * S), (hx + 105 * S, hy + 35 * S), (hx, hy - 25 * S)],
          fill=(108, 76, 50))
d.polygon([(hx, hy - 120 * S), (hx - 105 * S, hy - 55 * S), (hx - 105 * S, hy + 35 * S), (hx, hy - 25 * S)],
          fill=(87, 60, 40))
d.polygon([(hx, hy - 175 * S), (hx + 135 * S, hy - 80 * S), (hx, hy - 110 * S), (hx - 135 * S, hy - 80 * S)],
          fill=(49, 62, 53))
d.rectangle([hx - 20 * S, hy - 85 * S, hx + 18 * S, hy - 15 * S], fill=(44, 31, 24))
d.rectangle([hx - 13 * S, hy - 78 * S, hx + 12 * S, hy - 44 * S], fill=(255, 178, 88))
d.rectangle([hx - 13 * S, hy - 78 * S, hx + 12 * S, hy - 70 * S], fill=(255, 221, 155))
glow = Image.new("RGBA", (W * S, H * S), (0, 0, 0, 0))
gd = ImageDraw.Draw(glow)
gd.ellipse([hx - 80 * S, hy - 130 * S, hx + 90 * S, hy + 25 * S], fill=(255, 168, 72, 45))
glow = glow.filter(ImageFilter.GaussianBlur(28 * S))
img = Image.alpha_composite(img, glow)
d = ImageDraw.Draw(img, "RGBA")

# fireflies
for _ in range(45):
    fx = random.randint(600, 1450) * S
    fy = random.randint(500, 690) * S
    r = random.choice([1, 1, 2]) * S
    d.ellipse([fx - r * 2, fy - r * 2, fx + r * 2, fy + r * 2], fill=(201, 240, 133, 22))
    d.ellipse([fx - r, fy - r, fx + r, fy + r], fill=(206, 244, 146, random.randint(90, 200)))

# --- finishing -------------------------------------------------------------
img = img.resize((W, H), Image.Resampling.LANCZOS).convert("RGB")

# subtle grain
grain = Image.effect_noise((W, H), 13).convert("L")
grain_rgb = Image.merge("RGB", (grain, grain, grain))
img = Image.blend(img, grain_rgb, 0.035)

# left-side darkening (content scrim) and vignette
overlay = Image.new("RGBA", (W, H), (0, 0, 0, 0))
od = ImageDraw.Draw(overlay)
for x in range(W):
    a = int(155 * max(0, 1 - x / (W * 0.62)) ** 1.4)
    od.line([(x, 0), (x, H)], fill=(9, 13, 12, a))
for y in range(H):
    a = int(70 * max(0, (y - H * 0.62) / (H * 0.38)))
    od.line([(0, y), (W, y)], fill=(5, 12, 9, a))
img = Image.alpha_composite(img.convert("RGBA"), overlay).convert("RGB")
img.save(os.path.join(OUT, "hero.jpg"), quality=91, optimize=True)

# --- logo / icon -----------------------------------------------------------
def make_icon(size):
    ss = 4
    im = Image.new("RGBA", (size * ss, size * ss), (0, 0, 0, 0))
    dr = ImageDraw.Draw(im)
    r = int(size * 0.22) * ss
    dr.rounded_rectangle([0, 0, size * ss - 1, size * ss - 1], radius=r, fill=(24, 39, 28, 255))
    # inner subtle ring
    dr.rounded_rectangle([2 * ss, 2 * ss, (size - 2) * ss - 1, (size - 2) * ss - 1], radius=int(r * 0.92),
                         outline=(88, 139, 88, 110), width=ss)
    # isometric grass block
    cx = size * ss / 2
    cy = size * ss * 0.55
    s = size * ss * 0.30
    top = [(cx, cy - s * 0.55), (cx + s, cy), (cx, cy + s * 0.55), (cx - s, cy)]
    left = [(cx - s, cy), (cx, cy + s * 0.55), (cx, cy + s * 1.55), (cx - s, cy + s * 1.0)]
    right = [(cx + s, cy), (cx, cy + s * 0.55), (cx, cy + s * 1.55), (cx + s, cy + s * 1.0)]
    dr.polygon(top, fill=(127, 201, 105, 255))
    dr.polygon(left, fill=(73, 122, 67, 255))
    dr.polygon(right, fill=(54, 96, 53, 255))
    # grass fringe
    dr.polygon([(cx - s, cy), (cx, cy + s * 0.55), (cx, cy + s * 0.55 + s * 0.18), (cx - s, cy + s * 0.18)],
               fill=(103, 168, 87, 255))
    dr.polygon([(cx + s, cy), (cx, cy + s * 0.55), (cx, cy + s * 0.55 + s * 0.18), (cx + s, cy + s * 0.18)],
               fill=(84, 146, 73, 255))
    # pixel highlight
    dr.polygon([(cx - s * 0.46, cy - s * 0.18), (cx - s * 0.1, cy - s * 0.02),
                (cx - s * 0.1, cy + s * 0.18), (cx - s * 0.46, cy + s * 0.02)],
               fill=(171, 232, 137, 120))
    return im.resize((size, size), Image.Resampling.LANCZOS)


make_icon(512).save(os.path.join(OUT, "logo.png"))
icon = make_icon(256)
icon.save(os.path.join(OUT, "mic.ico"), sizes=[(16, 16), (24, 24), (32, 32), (48, 48), (64, 64), (128, 128), (256, 256)])
print("assets written to", os.path.abspath(OUT))
