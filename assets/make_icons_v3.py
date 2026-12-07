from PIL import Image, ImageDraw, ImageFilter, ImageChops

S = 1024
WHITE = (255, 255, 255, 255)


def shape_mask():
    m = Image.new("L", (S, S), 0)
    d = ImageDraw.Draw(m)
    d.rounded_rectangle([170, 240, 854, 700], radius=170, fill=255)
    d.polygon([(330, 640), (330, 880), (540, 640)], fill=255)
    return m


def grad_rgba(mask, top, bottom, alpha=255):
    grad = Image.new("RGBA", (S, S))
    gd = ImageDraw.Draw(grad)
    for y in range(S):
        t = y / (S - 1)
        c = tuple(int(top[i] + (bottom[i] - top[i]) * t) for i in range(3))
        gd.line([(0, y), (S, y)], fill=c + (alpha,))
    out = Image.new("RGBA", (S, S), (0, 0, 0, 0))
    out.paste(grad, (0, 0), mask)
    return out


def shadow(mask, blur=34, offset=(0, 28), opacity=80):
    sh = Image.new("RGBA", (S, S), (0, 0, 0, 0))
    sh.paste((0, 0, 0, opacity), (0, 0), mask)
    sh = sh.filter(ImageFilter.GaussianBlur(blur))
    out = Image.new("RGBA", (S, S), (0, 0, 0, 0))
    out.alpha_composite(sh, offset)
    return out


def draw_bars(d, color, cy=470):
    for i, h in enumerate((150, 264, 150)):
        x = 512 + (i - 1) * 130
        d.rounded_rectangle([x - 31, cy - h / 2, x + 31, cy + h / 2], radius=31, fill=color)


def glass_bubble():
    mask = shape_mask()
    img = Image.new("RGBA", (S, S), (0, 0, 0, 0))
    img.alpha_composite(shadow(mask))
    img.alpha_composite(grad_rgba(mask, (255, 160, 120), (255, 82, 42)))

    hl = Image.new("RGBA", (S, S), (0, 0, 0, 0))
    hd = ImageDraw.Draw(hl)
    hd.ellipse([210, 250, 814, 470], fill=(255, 255, 255, 78))
    hl = hl.filter(ImageFilter.GaussianBlur(46))
    hl.putalpha(ImageChops.multiply(hl.getchannel("A"), mask))
    img.alpha_composite(hl)

    draw_bars(ImageDraw.Draw(img), WHITE)
    return img


def outline_bubble():
    mask = shape_mask()
    inner = mask.filter(ImageFilter.MinFilter(13))
    ring = ImageChops.subtract(mask, inner)

    img = Image.new("RGBA", (S, S), (0, 0, 0, 0))
    img.alpha_composite(grad_rgba(ring, (255, 150, 106), (255, 80, 40)))
    draw_bars(ImageDraw.Draw(img), (255, 112, 67, 255))
    return img


def dual_glass():
    mask = shape_mask()
    img = Image.new("RGBA", (S, S), (0, 0, 0, 0))

    back = grad_rgba(mask, (120, 210, 255), (70, 130, 246), alpha=150)
    back.putalpha(Image.eval(back.getchannel("A"), lambda p: int(p * 0.62)))
    img.alpha_composite(back, (54, -18))

    img.alpha_composite(grad_rgba(mask, (255, 168, 128), (255, 88, 48), alpha=242))
    draw_bars(ImageDraw.Draw(img), WHITE)
    return img


designs = [("玻璃气泡", glass_bubble()), ("描边气泡", outline_bubble()), ("双层玻璃", dual_glass())]

cell = 40
sheet = Image.new("RGBA", (S * 3 + 320, S + 260), (243, 244, 246, 255))
sd = ImageDraw.Draw(sheet)
for i, (name, icon) in enumerate(designs):
    x = 80 + i * (S + 80)
    for cy in range(80, 80 + S, cell):
        for cx in range(x, x + S, cell):
            shade = 228 if ((cx // cell) + (cy // cell)) % 2 == 0 else 250
            sd.rectangle([cx, cy, cx + cell - 1, cy + cell - 1], fill=(shade, shade + 2, shade + 5, 255))
    sheet.alpha_composite(icon, (x, 80))
    icon.resize((256, 256), Image.LANCZOS).save(rf"D:\Projects\SoundPal\assets\design_{i + 1}.png")
    icon.resize((256, 256), Image.LANCZOS).save(rf"D:\Projects\SoundPal\assets\design_{i + 1}.ico",
                                                sizes=[(16, 16), (32, 32), (48, 48), (64, 64), (128, 128), (256, 256)])

sheet.convert("RGB").save(r"D:\Projects\SoundPal\assets\designs.png")
print("ok")

import os
APPLY = int(os.environ.get("APPLY", "0"))
_, chosen = designs[APPLY]
chosen.save(r"D:\Projects\SoundPal\assets\icon.png")
chosen.save(
    r"D:\Projects\SoundPal\assets\app.ico",
    sizes=[(16, 16), (24, 24), (32, 32), (48, 48), (64, 64), (128, 128), (256, 256)],
)
print("applied design", APPLY + 1)
