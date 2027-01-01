"""Draws the picture that the film drops on the server: a green mug on a table. `python3 picture.py new-mug.png`"""
import sys
from PIL import Image, ImageDraw, ImageFilter

S = 2                                   # drawn at twice the size, then made smaller, for smooth edges
W, H = 1200 * S, 900 * S
img = Image.new('RGB', (W, H), '#f4eadb')
d = ImageDraw.Draw(img)
d.rectangle([0, 620 * S, W, H], fill='#d9b48a')
for y in range(660, 900, 48):
    d.line([0, y * S, W, y * S], fill='#cda57a', width=3 * S)
shadow = Image.new('L', (W, H), 0)
ImageDraw.Draw(shadow).ellipse([360 * S, 690 * S, 900 * S, 790 * S], fill=120)
img.paste('#7a5a3a', mask=shadow.filter(ImageFilter.GaussianBlur(22 * S)))
d.ellipse([700 * S, 340 * S, 940 * S, 620 * S], outline='#2f7d5b', width=44 * S)          # handle
d.rounded_rectangle([380 * S, 260 * S, 800 * S, 750 * S], radius=70 * S, fill='#3a9a70')   # body
d.rounded_rectangle([400 * S, 300 * S, 450 * S, 700 * S], radius=25 * S, fill='#5cb58d')   # light
d.ellipse([380 * S, 210 * S, 800 * S, 320 * S], fill='#2f7d5b')
d.ellipse([408 * S, 226 * S, 772 * S, 304 * S], fill='#4a2c1a')                            # coffee
d.polygon([(590 * S, 440 * S), (640 * S, 520 * S), (590 * S, 600 * S), (540 * S, 520 * S)], fill='#f4eadb')
img.resize((W // S, H // S), Image.LANCZOS).save(sys.argv[1], optimize=True)
