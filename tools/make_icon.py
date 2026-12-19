"""Generate the WeldPointChecker application icon (run with the bundled Python + Pillow)."""
from pathlib import Path
from PIL import Image, ImageDraw, ImageFont
import math

OUT = Path(__file__).resolve().parents[1] / "src" / "WeldPointChecker.App" / "Assets" / "app.ico"
OUT.parent.mkdir(parents=True, exist_ok=True)
S = 1024

img = Image.new("RGBA", (S, S), (0, 0, 0, 0))
draw = ImageDraw.Draw(img)

# Deep graphite-teal tile
draw.rounded_rectangle((42, 42, S - 42, S - 42), radius=218, fill=(20, 51, 58, 255))
draw.rounded_rectangle((72, 72, S - 72, S - 72), radius=190, outline=(52, 98, 104, 255), width=10)

# Subtle amber glow in the upper-right corner
glow = Image.new("RGBA", (S, S), (0, 0, 0, 0))
gd = ImageDraw.Draw(glow)
gd.ellipse((560, 55, 1005, 500), fill=(244, 179, 64, 36))
glow = glow.filter(__import__("PIL.ImageFilter", fromlist=["GaussianBlur"]).GaussianBlur(52))
img = Image.alpha_composite(img, glow)
draw = ImageDraw.Draw(img)

# Welding sparks
for cx, cy, r, color in [
    (754, 248, 26, (255, 206, 95, 255)),
    (836, 324, 17, (255, 185, 72, 255)),
    (696, 344, 11, (255, 232, 170, 255)),
    (860, 228, 10, (255, 222, 139, 255)),
]:
    draw.ellipse((cx - r, cy - r, cx + r, cy + r), fill=color)
for angle, length in [(45, 48), (0, 34), (90, 34)]:
    x1 = 754 + math.cos(math.radians(angle)) * 52
    y1 = 248 - math.sin(math.radians(angle)) * 52
    x2 = 754 + math.cos(math.radians(angle)) * (52 + length)
    y2 = 248 - math.sin(math.radians(angle)) * (52 + length)
    draw.line((x1, y1, x2, y2), fill=(255, 205, 94, 255), width=11)

font = ImageFont.truetype(r"C:\Windows\Fonts\seguibl.ttf", 595)
draw.text((472, 578), "W", font=font, fill=(255, 249, 231, 255), anchor="mm", stroke_width=2)

# Amber base underline
draw.rounded_rectangle((230, 840, 794, 872), radius=16, fill=(255, 198, 87, 255))

final = img.resize((256, 256), Image.Resampling.LANCZOS)
final.save(OUT, format="ICO", sizes=[(16, 16), (24, 24), (32, 32), (48, 48), (64, 64), (128, 128), (256, 256)])
preview = Path(__file__).resolve().parents[1] / "docs" / "app-icon.png"
preview.parent.mkdir(parents=True, exist_ok=True)
final.save(preview)
print(f"wrote {OUT} ({OUT.stat().st_size} bytes)")
