"""Zeus Proxy logo: a gold lightning bolt on a dark rounded badge (the banner's colours)."""
import sys
from PIL import Image, ImageDraw, ImageFilter, ImageChops

NIGHT, DEEP = (15, 13, 9), (46, 36, 14)
GOLD, BRIGHT, AMBER, EDGE = (245, 197, 66), (255, 232, 110), (255, 150, 20), (60, 32, 0)


def vgrad(size, top, bottom):
    w, h = size
    g = Image.new('RGB', (1, h))
    for y in range(h):
        t = y / max(1, h - 1)
        g.putpixel((0, y), tuple(round(a + (b - a) * t) for a, b in zip(top, bottom)))
    return g.resize((w, h))


def radial(size, center, radius, color, alpha):
    w, h = size
    m = Image.new('L', (w, h), 0)
    d = ImageDraw.Draw(m)
    steps = 60
    for i in range(steps):
        r = radius * (1 - i / steps)
        a = round(alpha * (i / steps) ** 1.6)
        d.ellipse([center[0] - r, center[1] - r, center[0] + r, center[1] + r], fill=a)
    layer = Image.new('RGBA', (w, h), color + (0,))
    layer.putalpha(m.filter(ImageFilter.GaussianBlur(radius / 12)))
    return layer


def bolt(scale, cx, cy, simple):
    # The banner's bolt, made a little wider so it holds up as an icon.
    pts = [(118, 26), (62, 136), (104, 136), (74, 232), (170, 104), (124, 104), (160, 26)]
    bx = (62 + 170) / 2; by = (26 + 232) / 2
    wide = 1.32 if simple else 1.22
    return [(cx + (x - bx) * scale * wide, cy + (y - by) * scale) for x, y in pts]


def draw_z(img, n, simple):
    """A Z whose diagonal is a lightning strike: a thick polyline with a dark edge and a shadow."""
    u = n / 100
    line = [(27, 26), (73, 26), (43, 52), (58, 52), (27, 76), (73, 76)] if not simple else [(24, 24), (76, 24), (42, 52), (59, 52), (24, 78), (76, 78)]
    pts = [(x * u, y * u) for x, y in line]
    outer, inner = (15 * u, 9.5 * u) if not simple else (19 * u, 12 * u)
    sh = Image.new('L', (n, n), 0)
    ImageDraw.Draw(sh).line([(x + 1.4 * u, y + 2.0 * u) for x, y in pts], fill=170, width=round(outer), joint='curve')
    sh = sh.filter(ImageFilter.GaussianBlur(1.2 * u))
    black = Image.new('RGBA', (n, n), (0, 0, 0, 255)); black.putalpha(sh)
    img = Image.alpha_composite(img, black)
    ImageDraw.Draw(img).line(pts, fill=EDGE + (255,), width=round(outer), joint='curve')
    m = Image.new('L', (n, n), 0); ImageDraw.Draw(m).line(pts, fill=255, width=round(inner), joint='curve')
    img.paste(vgrad((n, n), BRIGHT, AMBER).convert('RGBA'), (0, 0), m)
    return img


def render(px, simple=False, shape='bolt'):
    S = 4                      # supersampling
    n = px * S
    img = Image.new('RGBA', (n, n), (0, 0, 0, 0))
    margin = round(n * (0.02 if simple else 0.04))
    radius = round(n * 0.22)
    box = [margin, margin, n - margin - 1, n - margin - 1]

    badge = Image.new('L', (n, n), 0)
    ImageDraw.Draw(badge).rounded_rectangle(box, radius, fill=255)

    bg = vgrad((n, n), DEEP, NIGHT).convert('RGBA')
    if not simple:
        bg = Image.alpha_composite(bg, radial((n, n), (n * 0.5, n * 0.44), n * 0.52, AMBER, 120))
        rays = Image.new('RGBA', (n, n), (0, 0, 0, 0))
        rd = ImageDraw.Draw(rays)
        for x in range(-n, 2 * n, round(n / 11)):
            rd.line([(x, n), (x + n * 0.55, 0)], fill=GOLD + (16,), width=max(1, round(n / 160)))
        bg = Image.alpha_composite(bg, rays)
    img.paste(bg, (0, 0), badge)

    # Gold frame (gradient ring), thin amber line inside it.
    ring_w = round(n * (0.075 if simple else 0.045))
    ring = Image.new('L', (n, n), 0)
    rdraw = ImageDraw.Draw(ring)
    rdraw.rounded_rectangle(box, radius, fill=255)
    rdraw.rounded_rectangle([box[0] + ring_w, box[1] + ring_w, box[2] - ring_w, box[3] - ring_w], radius - ring_w, fill=0)
    img.paste(vgrad((n, n), BRIGHT, AMBER).convert('RGBA'), (0, 0), ring)
    if not simple:
        inset = ring_w + round(n * 0.028)
        ImageDraw.Draw(img).rounded_rectangle([box[0] + inset, box[1] + inset, box[2] - inset, box[3] - inset],
                                              radius - inset, outline=AMBER + (130,), width=max(1, round(n / 220)))

    # Bolt: blurred shadow, gradient fill, dark edge, a light streak on the left faces.
    scale = n / (232 - 26) * (0.70 if simple else 0.62)
    pts = bolt(scale, n * 0.5, n * 0.5, simple)
    if shape == 'z':
        zp = [(22, 18), (78, 18), (78, 29), (52, 50), (64, 50), (40, 71), (78, 71), (78, 82), (22, 82), (22, 71), (48, 50), (36, 50), (60, 29), (22, 29)]
        k = 1.12 if simple else 1.0
        pts = [(n / 2 + (x - 50) * n / 100 * k, n / 2 + (y - 50) * n / 100 * k) for x, y in zp]
    shadow = Image.new('L', (n, n), 0)
    off = n * 0.018
    ImageDraw.Draw(shadow).polygon([(x + off, y + off * 1.4) for x, y in pts], fill=170)
    shadow = shadow.filter(ImageFilter.GaussianBlur(n * 0.012))
    black = Image.new('RGBA', (n, n), (0, 0, 0, 255))
    black.putalpha(ImageChops.multiply(shadow, badge))
    img = Image.alpha_composite(img, black)

    edge_w = max(2, round(n * (0.03 if simple else 0.022)))
    d = ImageDraw.Draw(img)
    d.polygon(pts, fill=EDGE + (255,))
    d.line(pts + [pts[0]], fill=EDGE + (255,), width=edge_w * 2, joint='curve')
    fill = Image.new('L', (n, n), 0)
    ImageDraw.Draw(fill).polygon(pts, fill=255)
    ys = [y for _, y in pts]
    grad = Image.new('RGBA', (n, n), (0, 0, 0, 0))
    grad.paste(vgrad((n, round(max(ys) - min(ys))), BRIGHT, AMBER), (0, round(min(ys))))
    img.paste(grad, (0, 0), fill)
    if not simple and shape != 'z':
        # Highlight along the upper-left edges.
        hl = Image.new('RGBA', (n, n), (0, 0, 0, 0))
        ImageDraw.Draw(hl).line([pts[0], pts[1]], fill=(255, 250, 215, 150), width=round(n * 0.012))
        ImageDraw.Draw(hl).line([pts[2], pts[3]], fill=(255, 250, 215, 110), width=round(n * 0.010))
        hl = ImageChops.multiply(hl.split()[3], fill.filter(ImageFilter.MinFilter(3)))
        white = Image.new('RGBA', (n, n), (255, 250, 215, 255)); white.putalpha(hl)
        img = Image.alpha_composite(img, white)

    return img.resize((px, px), Image.LANCZOS)


if __name__ == '__main__':
    out = sys.argv[1]
    big = render(1024)
    big.save(out + '/zeus_logo.png')
    sizes = [256, 128, 64, 48, 32, 24, 16]
    frames = [render(s, simple=s <= 32) for s in sizes]
    frames[0].save(out + '/zeus.ico', format='ICO', sizes=[(s, s) for s in sizes], append_images=frames[1:])
    # Preview sheet.
    sheet = Image.new('RGBA', (1024 + 40 + 256 + 20, 1024), (40, 40, 44, 255))
    sheet.alpha_composite(big, (0, 0))
    y = 0
    for f in frames:
        sheet.alpha_composite(f, (1064, y)); y += f.height + 12
    sheet.save(out + '/logo_preview.png')
    print('ok')
