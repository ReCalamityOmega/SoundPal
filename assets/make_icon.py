from PIL import Image, ImageDraw

S = 1024
CORAL = (255, 112, 67, 255)
WHITE = (255, 255, 255, 255)

img = Image.new("RGBA", (S, S), (0, 0, 0, 0))
d = ImageDraw.Draw(img)

# 底板
d.rounded_rectangle([0, 0, S - 1, S - 1], radius=240, fill=CORAL)

# 气泡主体
d.rounded_rectangle([220, 250, 804, 660], radius=128, fill=WHITE)
# 气泡尾巴
d.polygon([(330, 640), (330, 806), (474, 640)], fill=WHITE)

# 三根声波
for i, h in enumerate((140, 232, 140)):
    cx = 384 + i * 128
    d.rounded_rectangle([cx - 28, 455 - h / 2, cx + 28, 455 + h / 2], radius=28, fill=CORAL)

img.save(r"D:\Projects\SoundPal\assets\icon.png")
img.save(
    r"D:\Projects\SoundPal\assets\app.ico",
    sizes=[(16, 16), (24, 24), (32, 32), (48, 48), (64, 64), (128, 128), (256, 256)],
)
print("icon v2 written")
