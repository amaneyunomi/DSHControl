from PIL import Image, ImageDraw


SIZE = 256
img = Image.new("RGBA", (SIZE, SIZE), (0, 0, 0, 0))

# rounded-square background with a vertical gradient
gradient = Image.new("RGBA", (SIZE, SIZE), (0, 0, 0, 0))
gpx = gradient.load()
top = (15, 23, 42)
bottom = (29, 78, 216)
for y in range(SIZE):
    t = y / (SIZE - 1)
    color = tuple(round(top[i] + (bottom[i] - top[i]) * t) for i in range(3)) + (255,)
    for x in range(SIZE):
        gpx[x, y] = color

mask = Image.new("L", (SIZE, SIZE), 0)
ImageDraw.Draw(mask).rounded_rectangle((12, 12, SIZE - 12, SIZE - 12), radius=56, fill=255)
img.paste(gradient, (0, 0), mask)

draw = ImageDraw.Draw(img)

# terminal prompt
draw.line([(66, 82), (112, 124), (66, 166)], fill=(255, 255, 255, 255), width=20, joint="curve")
draw.line([(132, 168), (190, 168)], fill=(103, 232, 249, 255), width=20)

# status dot
draw.ellipse((160, 40, 224, 104), fill=(255, 255, 255, 255))
draw.ellipse((170, 50, 214, 94), fill=(34, 197, 94, 255))

img.save(
    r"D:\doc\deepseek-harness\default-workspace\dsh-control\src\DshControl\app.ico",
    format="ICO",
    sizes=[(256, 256), (128, 128), (64, 64), (48, 48), (32, 32), (24, 24), (16, 16)],
)
print("icon written")
