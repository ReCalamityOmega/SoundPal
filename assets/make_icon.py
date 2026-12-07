from PIL import Image, ImageDraw

BLUE = (37, 99, 235, 255)      # #2563EB
WHITE = (255, 255, 255, 255)
SIZE = 1024


def rounded_bar(draw, cx, cy, w, h, r, fill):
    draw.rounded_rectangle([cx - w / 2, cy - h / 2, cx + w / 2, cy + h / 2], radius=r, fill=fill)


def make_icon():
    img = Image.new("RGBA", (SIZE, SIZE), (0, 0, 0, 0))
    d = ImageDraw.Draw(img)

    # 圆角方块背景
    d.rounded_rectangle([0, 0, SIZE - 1, SIZE - 1], radius=230, fill=BLUE)

    # 五根波形柱，中间高两侧低
    heights = [300, 520, 680, 520, 300]
    w = 96
    gap = 62
    total = len(heights) * w + (len(heights) - 1) * gap
    x = (SIZE - total) / 2 + w / 2
    for h in heights:
        rounded_bar(d, x, SIZE / 2, w, h, 48, WHITE)
        x += w + gap

    return img


img = make_icon()
img.save(r"D:\Projects\SoundPal\assets\icon.png")
img.resize((256, 256), Image.LANCZOS).save(
    r"D:\Projects\SoundPal\assets\app.ico",
    sizes=[(16, 16), (24, 24), (32, 32), (48, 48), (64, 64), (128, 128), (256, 256)],
)
print("icon written")
