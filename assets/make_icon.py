from PIL import Image, ImageDraw, ImageFilter

S = 1024
CORAL_TOP = (255, 166, 126)
CORAL_BOT = (255, 84, 44)
CREAM = (255, 246, 240, 255)


def grad(mask, top, bottom):
    g = Image.new("RGBA", (S, S))
    gd = ImageDraw.Draw(g)
    for y in range(S):
        t = y / (S - 1)
        c = tuple(int(top[i] + (bottom[i] - top[i]) * t) for i in range(3))
        gd.line([(0, y), (S, y)], fill=c + (255,))
    out = Image.new("RGBA", (S, S), (0, 0, 0, 0))
    out.paste(g, (0, 0), mask)
    return out


def shadow(mask, blur=26, offset=(0, 20), opacity=58):
    sh = Image.new("RGBA", (S, S), (0, 0, 0, 0))
    sh.paste((0, 0, 0, opacity), (0, 0), mask)
    sh = sh.filter(ImageFilter.GaussianBlur(blur))
    out = Image.new("RGBA", (S, S), (0, 0, 0, 0))
    out.alpha_composite(sh, offset)
    return out


positions = (0.30, 0.68, 0.46)

mask = Image.new("L", (S, S), 0)
md = ImageDraw.Draw(mask)
for i in range(3):
    cx = 512 + (i - 1) * 200
    md.rounded_rectangle([cx - 34, 214, cx + 34, 810], radius=34, fill=255)

img = Image.new("RGBA", (S, S), (0, 0, 0, 0))
img.alpha_composite(shadow(mask))
img.alpha_composite(grad(mask, CORAL_TOP, CORAL_BOT))

d = ImageDraw.Draw(img)
for i, t in enumerate(positions):
    cx = 512 + (i - 1) * 200
    cy = int(240 + t * 544)
    d.rounded_rectangle([cx - 62, cy - 62, cx + 62, cy + 62], radius=30, fill=CREAM)

img.save(r"D:\Projects\SoundPal\assets\icon.png")
img.save(
    r"D:\Projects\SoundPal\assets\app.ico",
    sizes=[(16, 16), (24, 24), (32, 32), (48, 48), (64, 64), (128, 128), (256, 256)],
)

# 各尺寸预览
sizes = [16, 24, 32, 48, 64, 128, 256]
pad = 24
width = sum(s + pad for s in sizes) + pad
preview = Image.new("RGBA", (width, 300), (243, 244, 246, 255))
pd = ImageDraw.Draw(preview)
for i, s in enumerate(sizes):
    x = pad + sum(sizes[:i]) + i * pad
    for cy in range(pad, 300 - pad, 20):
        for cx in range(x, x + s, 20):
            shade = 228 if ((cx // 20) + (cy // 20)) % 2 == 0 else 250
            pd.rectangle([cx, cy, cx + 19, cy + 19], fill=(shade, shade + 2, shade + 5, 255))
    preview.alpha_composite(img.resize((s, s), Image.LANCZOS), (x, 150 - s // 2))
preview.convert("RGB").save(r"D:\Projects\SoundPal\assets\icon_sizes.png")
print("icon v5 written")
